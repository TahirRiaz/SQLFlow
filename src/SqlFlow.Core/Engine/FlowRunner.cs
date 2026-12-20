using System.Data.Common;
using System.Diagnostics;
using System.Globalization;
using Microsoft.Extensions.Logging;
using SqlFlow.Core.Abstractions;
using SqlFlow.Core.Diagnostics;
using SqlFlow.Core.Events;
using SqlFlow.Core.Ingestion;
using SqlFlow.Core.Model;
using SqlFlow.Core.Runs;
using SqlFlow.Core.Secrets;
using SqlFlow.Core.SqlModules;

namespace SqlFlow.Core.Engine;

/// <summary>
/// Orchestrates a flow: infer source schema, introspect target, diff, generate DDL, then
/// (plan: stop and report / run: execute + bulk load). Stateless and reentrant: all per-run state
/// lives in a <see cref="RunContext"/> created per call, so any number of flows can run concurrently
/// without interfering. Every run has a unique RunId stamped on each event, log scope, and result,
/// so concurrent runs stay individually attributable.
/// </summary>
public sealed class FlowRunner
{
    private readonly IReadOnlyList<ISourceReader> _sources;
    private readonly ISqlTypeMapper _typeMapper;
    private readonly ISchemaProvider _schema;
    private readonly IColumnTypeReconciler _typeReconciler;
    private readonly IDdlGenerator _ddl;
    private readonly IBulkLoader _loader;
    private readonly IIndexManager _indexManager;
    private readonly IDesiredIndexManager _desiredIndexManager;
    private readonly ISqlModuleDeployer _sqlModules;
    private readonly IIncrementalProbe _incrementalProbe;
    private readonly IUnfinishedLoadStore _unfinishedLoads;
    private readonly IStateStore _state;
    private readonly IFlowEventSink _events;
    private readonly ISecretResolver _secrets;
    private readonly IInferenceService _inference;
    private readonly ILogger<FlowRunner> _logger;

    public FlowRunner(
        IEnumerable<ISourceReader> sources,
        ISqlTypeMapper typeMapper,
        ISchemaProvider schema,
        IColumnTypeReconciler typeReconciler,
        IDdlGenerator ddl,
        IBulkLoader loader,
        IIndexManager indexManager,
        IDesiredIndexManager desiredIndexManager,
        ISqlModuleDeployer sqlModules,
        IIncrementalProbe incrementalProbe,
        IUnfinishedLoadStore unfinishedLoads,
        IStateStore state,
        IFlowEventSink events,
        ISecretResolver secrets,
        IInferenceService inference,
        ILogger<FlowRunner> logger)
    {
        ArgumentNullException.ThrowIfNull(sources);
        _sources = sources.ToList();
        _typeMapper = typeMapper;
        _schema = schema;
        _typeReconciler = typeReconciler;
        _ddl = ddl;
        _loader = loader;
        _indexManager = indexManager;
        _desiredIndexManager = desiredIndexManager;
        _sqlModules = sqlModules;
        _incrementalProbe = incrementalProbe;
        _unfinishedLoads = unfinishedLoads;
        _state = state;
        _events = events;
        _secrets = secrets;
        _inference = inference;
        _logger = logger;
    }

    public async Task<FlowPlan> PlanAsync(FlowDefinition flow, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(flow);
        var context = new RunContext(Guid.CreateVersion7(), flow.FlowId, flow.Name, _events);
        using var scope = _logger.BeginScope("Flow {FlowName} ({RunId})", flow.Name, context.RunId);
        flow = AnnounceWatermarkOrder(flow);
        flow = await SourceLocations.ResolveAsync(flow, _secrets, ct).ConfigureAwait(false);
        return await PlanCoreAsync(flow, context, ct).ConfigureAwait(false);
    }

    public Task<FlowResult> RunAsync(FlowDefinition flow, CancellationToken ct = default)
        => RunAsync(flow, null, null, ct);

    public Task<FlowResult> RunAsync(FlowDefinition flow, Guid? runId, CancellationToken ct = default)
        => RunAsync(flow, runId, null, null, ct);

    public Task<FlowResult> RunAsync(FlowDefinition flow, Guid? runId, IRunStatementSink? statementSink, CancellationToken ct = default)
        => RunAsync(flow, runId, statementSink, null, null, null, null, false, ct);

    public Task<FlowResult> RunAsync(
        FlowDefinition flow, Guid? runId, IRunStatementSink? statementSink, string? runHistoryDirectory, CancellationToken ct = default)
        => RunAsync(flow, runId, statementSink, runHistoryDirectory, null, null, null, false, ct);

    /// <param name="flow">The validated flow to run.</param>
    /// <param name="runId">An orchestrator-assigned run id stamped on the run instead of minting one; the
    /// control-plane trigger supplies the id it already handed the caller so the recorded run resolves under it.
    /// Null mints a fresh time-ordered id, which is what every direct CLI run does.</param>
    /// <param name="statementSink">Receives each executed SQL statement as it runs, so the node can stream the
    /// trace into the catalog live (the Statements view updates while the run is in flight). Null (every CLI and
    /// library caller) records nothing live; the trace still rides the result and is projected at completion.</param>
    /// <param name="runHistoryDirectory">The directory this flow's on-disk run history is anchored to (the flow
    /// document's folder). Supplied so a file flow's incremental probe can read the durable last-processed
    /// watermark from prior runs when the target table is a transient landing table. Null skips that source and
    /// uses only the target-table probe.</param>
    /// <param name="watermarkTable">The next durable table downstream in the lineage graph (the ods/silver table
    /// this flow feeds), resolved by the control plane. When set, the incremental watermark is probed from THIS
    /// table instead of the flow's own target, so deleting rows there re-opens the read window (bronze is driven
    /// by what silver holds). Null (a direct CLI run, or no unambiguous downstream table) probes the flow's own
    /// target. The anchor is column-safe and reachability-safe: an absent table/column falls back to the target.</param>
    /// <param name="events">A per-run event sink attached ALONGSIDE the host-wide one (the executor's artifact
    /// collector, and through it the node's live catalog writer), so this run's canonical events reach the
    /// run.json <c>events</c> array and the control plane's Events view while the CLI console keeps its own
    /// stream. Null (a plain library caller) publishes to the host-wide sink only.</param>
    /// <param name="landingReset">The control plane's consolidation verdict for a chained landing target
    /// (<c>load.resetWhenConsolidated</c>): when authorized, the target is truncated after the source read finds
    /// files and before the load, so a landing table whose rows every direct consumer has already merged starts
    /// the run empty instead of growing forever. Null (a direct CLI run, or a flow with no lineage consumers)
    /// never resets.</param>
    /// <param name="narrowed">True when the run was given a narrower selection than the flow declares (a file pattern, a
    /// window): finishing it says nothing about the files it left out, so it does not settle what an earlier unfinished load
    /// still owes (<see cref="UnfinishedLoad"/>).</param>
    /// <param name="ct">Cancellation for the run.</param>
    public async Task<FlowResult> RunAsync(
        FlowDefinition flow, Guid? runId, IRunStatementSink? statementSink, string? runHistoryDirectory,
        RelationalObject? watermarkTable, IFlowEventSink? events = null, LandingReset? landingReset = null,
        bool narrowed = false, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(flow);
        flow = SettleFileDateReads(flow);
        flow = AnnounceWatermarkOrder(flow);

        var runEvents = events is null ? _events : new CompositeFlowEventSink(_events, events);
        var context = new RunContext(runId ?? Guid.CreateVersion7(), flow.FlowId, flow.Name, runEvents, runHistoryDirectory);
        var startedAt = Stopwatch.GetTimestamp();
        string? connectionString = null;
        IncrementalSummary? incrementalSummary = null;
        UnfinishedLoad? unfinished = null;
        var resumeTable = StagingConventions.WorkTable(
            UnfinishedLoad.TablePrefix, string.Empty, flow.Target.Schema, flow.Target.Table, flow.FlowId.ToString("N"));
        IReadOnlyList<string> disabledIndexes = [];

        // The run's ordered SQL trace: every statement executed against the target, captured as it runs and
        // streamed to the live sink so the node persists it during the run. On failure the offending statement
        // is stamped (executingSequence tracks which traced statement is mid-execution; 0 means the failure was
        // outside any traced statement, for example the bulk load, so no statement is falsely blamed).
        var statements = statementSink ?? NullRunStatementSink.Instance;
        var trace = new List<SqlTraceEntry>();
        var executingSequence = 0;
        void Trace(string step, string? sql)
        {
            if (string.IsNullOrWhiteSpace(sql))
            {
                return;
            }

            var entry = new SqlTraceEntry { Sequence = trace.Count + 1, Step = step, Sql = sql };
            trace.Add(entry);
            statements.Report(entry);
        }

        // Trace each statement in a DDL group, execute the group as one stage, and clear the in-flight marker on
        // success. A throw leaves executingSequence pointing at the group's last statement so the catch attributes
        // the failure (best-effort within a batched group, precise for single-statement stages like the view).
        async Task RunDdlAsync(string step, IReadOnlyList<string> ddl)
        {
            if (ddl.Count == 0)
            {
                return;
            }

            foreach (var statement in ddl)
            {
                Trace(step, statement);
            }

            executingSequence = trace.Count;
            await StageAsync(step, context, () => _schema.ExecuteDdlAsync(connectionString!, ddl, ct)).ConfigureAwait(false);
            executingSequence = 0;
        }

        // Deploy the flow's SQL modules (sqlModules) on the target, each only when the database lacks it or holds another
        // definition. The deployer traces every statement just before it runs, so a failure blames the statement in flight.
        async Task DeployModulesAsync(string cs)
        {
            var modules = SqlModuleFile.Loaded(flow.SqlModules);
            if (modules.Count == 0)
            {
                return;
            }

            void TraceModule(string step, string sql)
            {
                Trace(step, sql);
                executingSequence = step == SqlModuleDeployment.DeployStep ? trace.Count : 0;
            }

            var deployed = await StageAsync("target.modules", context,
                () => _sqlModules.DeployAsync(cs, null, modules, TraceModule, ct), d => d.Count).ConfigureAwait(false);
            executingSequence = 0;
            foreach (var deployment in deployed)
            {
                Emit(context, deployment.Message,
                    deployment.Outcome switch
                    {
                        SqlModuleOutcome.Replaced => FlowEventLevel.Warning,
                        SqlModuleOutcome.Created => FlowEventLevel.Info,
                        _ => FlowEventLevel.Debug,
                    },
                    "target.modules");
            }
        }

        // Rebuild the typed transformation view over the landed table (the V2 post-process downstream chained flows read
        // for correct data types): introspect, infer, resolve, then trace-then-execute so a failure stamps the exact view
        // statement and the live sink sees it before it runs.
        async Task<TransformViewResult> RefreshViewAsync(string cs)
        {
            var refreshed = await StageAsync("transform.view", context, async () =>
            {
                var built = await BuildTransformViewAsync(flow, cs, ct).ConfigureAwait(false);
                Trace("transform.view", built.Ddl);
                executingSequence = trace.Count;
                await _schema.ExecuteDdlAsync(cs, [built.Ddl], ct).ConfigureAwait(false);
                executingSequence = 0;
                return built;
            }, r => r.Columns.Count).ConfigureAwait(false);
            Emit(context,
                $"transformation view [{flow.Target.Schema}].[{refreshed.ViewName}] refreshed "
                + $"({refreshed.Columns.Count} column(s), {refreshed.Columns.Count(c => c.Converted)} typed)",
                stage: "transform.view");
            foreach (var change in refreshed.TypeChanges)
            {
                Emit(context, change.Message, change.IsWarning ? FlowEventLevel.Warning : FlowEventLevel.Info, "view.typechange");
            }

            foreach (var notice in refreshed.Notices)
            {
                Emit(context, notice, FlowEventLevel.Warning, "transform.view");
            }

            return refreshed;
        }

        using var scope = _logger.BeginScope("Flow {FlowName} {FlowId} ({RunId})", flow.Name, context.FlowId, context.RunId);
        using var activity = SqlFlowDiagnostics.ActivitySource.StartActivity("flow.run");

        // The failed result of the run, with the failure stamped onto the statement that was mid-execution (a DDL group
        // or the view refresh) and reported to the live sink, so both the artifact trace and the live rows mark which
        // one broke. A failure outside any traced statement (the bulk load) leaves executingSequence 0 and blames nothing.
        FlowResult Failure(Exception ex)
        {
            var totalMs = Stopwatch.GetElapsedTime(startedAt).TotalMilliseconds;
            activity?.SetStatus(ActivityStatusCode.Error, ex.Message);
            _logger.LogError(ex, "Flow '{Flow}' failed after {ElapsedMs:F0} ms.", flow.Name, totalMs);
            Emit(context, $"Flow '{flow.Name}' failed: {ex.Message}", FlowEventLevel.Error);

            if (executingSequence > 0)
            {
                trace[executingSequence - 1] = trace[executingSequence - 1] with { Error = SecretHygiene.RedactedMessage(ex) };
                statements.ReportFailure(executingSequence, ex.Message);
            }

            return new FlowResult
            {
                RunId = context.RunId,
                FlowId = context.FlowId,
                FlowName = flow.Name,
                Status = FlowStatus.Failed,
                SqlTrace = trace,
                Trace = context.Trace,
                TotalMs = totalMs,
                Error = SecretHygiene.RedactedMessage(ex),
                Incremental = incrementalSummary,
            };
        }
        activity?.SetTag("flow.name", flow.Name);
        activity?.SetTag("flow.id", context.FlowId);
        activity?.SetTag("flow.run_id", context.RunId);
        activity?.SetTag("flow.type", flow.Source.Type);
        Emit(context, $"Flow '{flow.Name}' started -> {flow.Target.QualifiedName}");

        try
        {
            connectionString = await _secrets.ResolveAsync(flow.Target.Connection, ct).ConfigureAwait(false);

            // A source location that names a reference reads the storage the run's values point at, resolved as the
            // target's connection is.
            flow = await SourceLocations.ResolveAsync(flow, _secrets, ct).ConfigureAwait(false);

            // Incremental: probe the target for the watermark and bound the source read to new files
            // only. Returns the original flow unchanged when there is no incremental spec or no watermark,
            // alongside the summary of which filter (if any) the read used.
            FlowDefinition effectiveFlow;
            (effectiveFlow, incrementalSummary) = await ApplyIncrementalAsync(flow, connectionString, watermarkTable, context, ct).ConfigureAwait(false);

            // An earlier run's load that stopped part way left batches it had committed, so the watermark may stand above rows
            // and files that never loaded: this run reads from where that one began. A reader that returns its rows in the
            // watermark's order leaves no such gap. A run that reads everything asks only once it has something to load, so
            // one that finds no files never opens the target.
            var reader = ResolveReader(effectiveFlow.Source.Type);
            var keepsStart = flow.Incremental is not null && !reader.ResumesAfterWatermark(flow.Source);
            var bounded = !ReferenceEquals(effectiveFlow, flow);
            if (keepsStart && bounded)
            {
                unfinished = await _unfinishedLoads.ReadAsync(connectionString, resumeTable, ct).ConfigureAwait(false);
            }

            if (unfinished is not null)
            {
                (effectiveFlow, incrementalSummary) = Resume(flow, effectiveFlow, incrementalSummary, unfinished);
                Emit(context, $"incremental: {unfinished.Describe()}, so this run reads again what that run read: {incrementalSummary?.Filter}");
            }

            var plan = await PlanCoreAsync(effectiveFlow, context, ct, connectionString).ConfigureAwait(false);

            // A table that did not exist before this run is created by the schema DDL below; that
            // distinction drives index handling: a new table gets its declared (desired) indexes built
            // after load, while an existing table has its current indexes disabled for the load and
            // rebuilt after. The two paths are mutually exclusive, so no index work is duplicated.
            var tableIsNew = plan.Actual is null;

            await RunDdlAsync("schema.apply-ddl", plan.DdlStatements).ConfigureAwait(false);

            // The target and its schema exist from here, so every module can be created (a view over the target too), and
            // the pre-process hook that follows can call them.
            await DeployModulesAsync(connectionString).ConfigureAwait(false);

            await RunDdlAsync("target.preprocess", flow.PreProcess).ConfigureAwait(false);

            // Disabling and rebuilding every nonclustered index costs O(table size), which pays off when the
            // load replaces or dwarfs the existing data but dominates wall-clock when a watermark-bounded
            // incremental run appends a small delta. An incremental bound (effectiveFlow differs from flow)
            // means only new data is read, so per-row index maintenance during the insert is the cheaper path
            // and the disable/rebuild pair is skipped for that run.
            var incrementallyBounded = !ReferenceEquals(effectiveFlow, flow);
            if (flow.Load.ManageIndexes && !tableIsNew && !incrementallyBounded)
            {
                disabledIndexes = await StageAsync("indexes.disable", context,
                    () => _indexManager.DisableNonClusteredAsync(connectionString, flow.Target.Schema, flow.Target.Table, ct)).ConfigureAwait(false);
            }
            else if (flow.Load.ManageIndexes && !tableIsNew)
            {
                Emit(context, "indexes: incremental run loads only the delta; keeping indexes online instead of disable/rebuild", stage: "indexes.disable");
            }

            // The load commits batch by batch, and a first batch can commit before a later one fails. Where its read began is
            // kept until the last one has: without it, the next run would take its watermark from whatever did arrive.
            if (keepsStart)
            {
                unfinished ??= bounded ? null : await _unfinishedLoads.ReadAsync(connectionString, resumeTable, ct).ConfigureAwait(false);
                await KeepUnfinishedAsync(context, connectionString, resumeTable, flow, effectiveFlow, unfinished, narrowed, ct).ConfigureAwait(false);
            }

            var read = await StageAsync("source.open", context, () => reader.OpenAsync(effectiveFlow.Source, plan.SourceColumns, ct)).ConfigureAwait(false);

            // Row-level incremental: drop any row not past the watermark before it reaches the bulk loader.
            // This is reader-agnostic (DuckDB also pushes the same bound into its scan; here it is a no-op
            // pass-through), so every source kind gets the same row-level filter from one place. The first row is
            // asked for here, before anything empties the table it would replace.
            await using var data = await StageAsync(
                "source.read", context, () => FirstRowDataReader.OpenAsync(WrapWatermarkFilter(effectiveFlow.Source, read.Reader), ct)).ConfigureAwait(false);

            if (flow.Load.Mode == LoadMode.TruncateLoad
                && await ReplacesTargetAsync(flow, incrementalSummary, data.HasRow, context, connectionString, ct).ConfigureAwait(false))
            {
                await StageAsync("target.truncate", context, () => _loader.TruncateAsync(connectionString, flow.Target, ct)).ConfigureAwait(false);
            }

            // Landing reset (load.resetWhenConsolidated): a chained landing (bronze) target is pure staging, so
            // once every direct consumer has merged its rows into the next phase (the control plane's verdict,
            // computed from lineage and the run ledger), this run starts the table empty instead of appending
            // forever. Deliberately AFTER source.open: a run that finds no files never reaches here (the no-op
            // catch below fires first), and one whose files hold no rows does not reset either, so a quiet day keeps
            // the landing rows and a downstream full-reload consumer never reloads from an emptied table. Only an append-mode flow that generates the typed
            // view participates (truncate-load already replaces; no view means no chained landing contract),
            // and only when the table existed before this run (a just-created table has nothing to reset).
            if (landingReset is not null && flow.Load is { Mode: LoadMode.Append, ResetWhenConsolidated: true }
                && flow.Inference.GeneratesView && !tableIsNew)
            {
                if (landingReset.Authorized && !data.HasRow)
                {
                    Emit(context, $"landing {flow.Target.QualifiedName} retained: the source holds no rows to land in its place", stage: "target.reset");
                }
                else if (landingReset.Authorized)
                {
                    await StageAsync("target.reset", context, () => _loader.TruncateAsync(connectionString, flow.Target, ct)).ConfigureAwait(false);
                    Emit(context, $"landing {flow.Target.QualifiedName} reset before load: {landingReset.Reason}", stage: "target.reset");
                }
                else
                {
                    Emit(context, $"landing {flow.Target.QualifiedName} retained: {landingReset.Reason}", stage: "target.reset");
                }
            }

            var rows = await StageAsync("target.load", context, () => _loader.LoadAsync(connectionString, flow.Target, data, flow.Load, ct), r => r).ConfigureAwait(false);

            if (keepsStart)
            {
                await SettleUnfinishedAsync(connectionString, resumeTable, unfinished, narrowed, ct).ConfigureAwait(false);
            }

            // The manifest is populated as the reader streams, so per-file row counts are known only
            // once the load has drained it. The modified time is the one the file-date watermark is compared with
            // (FileDate_DW keeps its whole second), so a reader of the trace can tell a changed file from a stale
            // copy of it without opening the table.
            foreach (var file in read.ProcessedFiles)
            {
                var modified = file.Modified is { } written
                    ? ", modified " + written.UtcDateTime.ToString("yyyy-MM-dd HH:mm:ss.fff", CultureInfo.InvariantCulture) + "Z"
                    : string.Empty;
                Emit(context, $"read '{file.Name}' ({file.Rows} row(s){modified})", stage: "source.open");
            }

            if (read.DeferredFiles > 0)
            {
                Emit(context, $"{read.DeferredFiles} file(s) modified after this run began listing the source, or dated ahead of "
                    + "its clock, wait for the next run, so no file written later in their second falls behind the watermark",
                    stage: "source.open");
            }

            if (disabledIndexes.Count > 0)
            {
                var toRebuild = disabledIndexes;
                disabledIndexes = [];
                await StageAsync("indexes.rebuild", context,
                    () => _indexManager.RebuildAsync(connectionString, flow.Target.Schema, flow.Target.Table, toRebuild, ct)).ConfigureAwait(false);
            }

            if (tableIsNew && !string.IsNullOrWhiteSpace(flow.DesiredIndexes))
            {
                var script = flow.DesiredIndexes;
                var actions = await StageAsync("indexes.desired", context,
                    () => _desiredIndexManager.ApplyAsync(connectionString, script, ct), a => a.Count).ConfigureAwait(false);
                foreach (var action in actions)
                {
                    if (action.Kind == IndexActionKind.Created)
                    {
                        Emit(context, $"created index [{action.IndexName}] on {action.Table}", stage: "indexes.desired");
                    }
                    else
                    {
                        Emit(context, $"index [{action.IndexName}] not created: {action.Detail}", FlowEventLevel.Warning, "indexes.desired");
                    }
                }
            }

            await RunDdlAsync("target.postprocess", flow.PostProcess).ConfigureAwait(false);

            await StageAsync("source.complete", context, () => reader.CompleteAsync(effectiveFlow.Source, ct)).ConfigureAwait(false);

            // Pre-ingestion transform view: refresh the typed view over the just-loaded table (the V2 post-process
            // that downstream chained flows read for correct data types). Runs after source.complete so a view
            // failure never leaves the files un-finalized: the load stands, the files are marked ingested, and a
            // re-run regenerates the view (CREATE OR ALTER is idempotent) without re-reading anything. A failure
            // here still fails the run - downstream flows read this view, so a stale one must be loud.
            TransformViewResult? transformView = null;
            if (flow.Inference.GeneratesView)
            {
                transformView = await RefreshViewAsync(connectionString).ConfigureAwait(false);
            }

            var totalMs = Stopwatch.GetElapsedTime(startedAt).TotalMilliseconds;
            activity?.SetTag("rows.loaded", rows);

            _logger.LogInformation(
                "Flow '{Flow}' succeeded: {Rows} row(s) into {Target} in {ElapsedMs:F0} ms.",
                flow.Name, rows, flow.Target.QualifiedName, totalMs);
            Emit(context, $"Flow '{flow.Name}' succeeded: {rows} row(s) in {totalMs:F0} ms");

            await _state.SaveAsync(
                new FlowState { FlowName = flow.Name, LastRunUtc = DateTimeOffset.UtcNow, LastStatus = "Success" },
                ct).ConfigureAwait(false);

            return new FlowResult
            {
                RunId = context.RunId,
                FlowId = context.FlowId,
                FlowName = flow.Name,
                Status = FlowStatus.Success,
                RowsLoaded = rows,
                // The file load is a straight SqlBulkCopy (no upsert on this path), so every loaded row is an
                // insert; report it as such so the run's inserted count is projected and shown in the GUI.
                RowsInserted = rows,
                DdlExecuted = plan.DdlStatements,
                SqlTrace = trace,
                ProcessedFiles = read.ProcessedFiles,
                Trace = context.Trace,
                TotalMs = totalMs,
                TransformView = transformView,
                TypeChanges = transformView?.TypeChanges ?? [],
                Incremental = incrementalSummary,
                DataSetConvention = read.DataSetConvention,
            };
        }
        catch (NoSourceFilesException ex)
        {
            // A read that selects no files is a clean no-op, never a failure: there was nothing to load, and the
            // selection runs before any target mutation, so there is nothing to roll back here. This holds for
            // every kind of run (incremental, full load, an explicit backfill window, a flow with no incremental
            // spec): the run did what it was asked and the answer was "nothing".

            // What separates the cases is how loudly the no-op is reported. An incremental run that found
            // candidate files and selected none of them (nothing newer than the watermark, within whatever window
            // or mask the flow declares) is in its expected resting state and stays at info. Everything else is a
            // warning, because it is indistinguishable from a mistake: a location holding no candidate file at all
            // looks like a wrong path or pattern, and a full load or a backfill window that selects nothing looks
            // like a window that does not match the files' dates. A flow that quietly loads nothing forever is the
            // failure mode the warning exists to catch.
            var incremental = flow.Incremental is { FullLoad: false };
            var warn = !incremental || ex.Reason == NoSourceFilesReason.NoCandidates;
            if (warn)
            {
                _logger.LogWarning("Flow '{Flow}' loaded nothing: {Reason}", flow.Name, ex.Message);
            }
            else
            {
                _logger.LogInformation("Flow '{Flow}': {Reason}", flow.Name, ex.Message);
            }

            Emit(context, $"Flow '{flow.Name}': {ex.Message}", warn ? FlowEventLevel.Warning : FlowEventLevel.Info);

            // Nothing is left of what an unfinished load read (its files were moved away), so nothing is owed.
            if (unfinished is not null && !narrowed && connectionString is not null)
            {
                await _unfinishedLoads.ClearAsync(connectionString, resumeTable, ct).ConfigureAwait(false);
            }

            // The typed view follows the flow's declaration as much as the landed files: a column declared, a type
            // changed or an expression written in transform.columns must reach the view on the next run, not on the run
            // after the next file lands, or every flow reading the view keeps the old shape (and an ingestion flow never
            // adds or re-types the column) for as long as no file arrives. So a run that found nothing new still rebuilds
            // the view over what earlier runs landed; CREATE OR ALTER makes that a no-op when nothing changed. A table
            // nothing has landed in yet has no columns to build a view over, and a view that cannot be built fails the
            // run, as it does after a load.
            TransformViewResult? refreshedView = null;
            if (flow.Inference.GeneratesView && connectionString is not null)
            {
                try
                {
                    if (await _schema.GetTableSchemaAsync(connectionString, flow.Target.Schema, flow.Target.Table, ct).ConfigureAwait(false) is not null)
                    {
                        refreshedView = await RefreshViewAsync(connectionString).ConfigureAwait(false);
                    }
                    else
                    {
                        Emit(context, $"transformation view not built: nothing has landed in {flow.Target.QualifiedName} yet", stage: "transform.view");
                    }
                }
                catch (Exception viewEx) when (viewEx is not OperationCanceledException)
                {
                    return Failure(viewEx);
                }
            }

            return new FlowResult
            {
                RunId = context.RunId,
                FlowId = context.FlowId,
                FlowName = flow.Name,
                Status = FlowStatus.Success,
                RowsLoaded = 0,
                SqlTrace = trace,
                Trace = context.Trace,
                TotalMs = Stopwatch.GetElapsedTime(startedAt).TotalMilliseconds,
                Incremental = incrementalSummary,
                TransformView = refreshedView,
                TypeChanges = refreshedView?.TypeChanges ?? [],
            };
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Best-effort: rebuild any indexes we disabled, so a failed load doesn't leave the table
            // with its indexes disabled.
            if (disabledIndexes.Count > 0 && connectionString is not null)
            {
                try
                {
                    await _indexManager.RebuildAsync(connectionString, flow.Target.Schema, flow.Target.Table, disabledIndexes, ct).ConfigureAwait(false);
                }
                catch (Exception restoreEx)
                {
                    _logger.LogError(restoreEx, "Failed to rebuild disabled indexes after a failed load on {Target}.", flow.Target.QualifiedName);
                }
            }

            return Failure(ex);
        }
    }

    /// <summary>
    /// Whether a run of a flow that replaces its target (<see cref="LoadMode.TruncateLoad"/>) empties it. A run whose source
    /// holds a row does. One whose source holds none keeps the target, and warns: a file with no rows is more often a broken
    /// export than a source that emptied. Two cases are no fault of the source, as for a table-to-table load: a read past the
    /// target's own row watermark that finds nothing new keeps the rows without a warning, and a read past a downstream
    /// table's watermark empties a landing table, whose rows are downstream already.
    /// </summary>
    private async Task<bool> ReplacesTargetAsync(
        FlowDefinition flow, IncrementalSummary? incremental, bool hasRow, RunContext context, string connectionString, CancellationToken ct)
    {
        if (hasRow || flow.Load.AllowEmptySource
            || incremental?.WatermarkSource?.StartsWith(DownstreamWatermark, StringComparison.Ordinal) == true)
        {
            return true;
        }

        if (!string.IsNullOrWhiteSpace(flow.Incremental?.WatermarkColumn) && incremental is { Mode: IncrementalModes.Incremental })
        {
            Emit(context, $"the source holds nothing past the target's own watermark, so {flow.Target.QualifiedName} keeps the rows it holds", stage: "target.truncate");
            return false;
        }

        if (await _loader.HoldsRowsAsync(connectionString, flow.Target, ct).ConfigureAwait(false))
        {
            Emit(context,
                $"the source holds no rows, so {flow.Target.QualifiedName} was NOT truncated and keeps the rows it holds: a source that suddenly holds "
                + "nothing is more often a broken export than one that emptied. Check what the flow reads; if it may be empty, set load.allowEmptySource: "
                + "true, and such a run empties the target.",
                FlowEventLevel.Warning, "target.truncate");
        }

        return false;
    }

    // How a summary names a watermark read from the table downstream.
    private const string DownstreamWatermark = "downstream MAX";

    /// <summary>The source options the engine bounds an incremental read with: the file date, or the row watermark.</summary>
    private static readonly string[] BoundOptions =
        [AfterDateOption, WatermarkPredicate.ColumnOption, WatermarkPredicate.ValueOption, WatermarkPredicate.KindOption];

    private const string AfterDateOption = "incrementalAfterDate";

    private static List<string> MarkColumns(FlowDefinition flow)
        => flow.Incremental is { } incremental
            ? [string.IsNullOrWhiteSpace(incremental.WatermarkColumn) ? incremental.DateColumn : incremental.WatermarkColumn]
            : [];

    private static Dictionary<string, string> BoundOf(FlowDefinition flow)
        => BoundOptions
            .Where(o => !string.IsNullOrEmpty(flow.Source.Options.GetValueOrDefault(o)))
            .ToDictionary(o => o, o => flow.Source.Options[o]!, StringComparer.Ordinal);

    /// <summary>
    /// The run's read, widened to take in what an unfinished load read: bounded by the lower of the two marks (rows deleted
    /// from the probed table since may have moved its own below the earlier one), or unbounded when that load read everything,
    /// or bounded a column or a type the flow's watermark no longer is.
    /// </summary>
    private static (FlowDefinition Flow, IncrementalSummary? Summary) Resume(
        FlowDefinition flow, FlowDefinition bounded, IncrementalSummary? summary, UnfinishedLoad unfinished)
    {
        var mine = BoundOf(bounded);
        var theirs = unfinished.Bound;
        string? Both(string option) => mine.TryGetValue(option, out var a) && theirs.TryGetValue(option, out var b) && a == b ? a : null;

        bool? theirsIsLower = null;
        if (unfinished.IsOn(MarkColumns(flow)))
        {
            if (mine.TryGetValue(AfterDateOption, out var myDate) && theirs.TryGetValue(AfterDateOption, out var theirDate)
                && DateTimeOffset.TryParse(theirDate, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var began))
            {
                theirsIsLower = began < DateTimeOffset.Parse(myDate, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind);
            }
            else if (Both(WatermarkPredicate.KindOption) is { } kind && theirs.TryGetValue(WatermarkPredicate.ValueOption, out var theirValue))
            {
                theirsIsLower = WatermarkPredicate.IsAfter(mine[WatermarkPredicate.ValueOption], theirValue, WatermarkPredicate.ParseKind(kind));
            }
        }

        if (theirsIsLower is null)
        {
            return (flow, new IncrementalSummary { Mode = IncrementalModes.Full, Filter = "everything the flow selects" });
        }

        if (theirsIsLower is false)
        {
            return (bounded, summary);
        }

        var options = new Dictionary<string, string?>(bounded.Source.Options, StringComparer.OrdinalIgnoreCase);
        foreach (var (option, value) in theirs)
        {
            options[option] = value;
        }

        var mark = theirs.GetValueOrDefault(AfterDateOption) ?? theirs.GetValueOrDefault(WatermarkPredicate.ValueOption);
        return (bounded with { Source = bounded.Source with { Options = options } }, new IncrementalSummary
        {
            Mode = IncrementalModes.Incremental,
            Filter = $"{MarkColumns(flow)[0]} past {mark}",
            Watermark = mark,
            WatermarkSource = $"the unfinished load of run {unfinished.RunId}",
        });
    }

    /// <summary>
    /// Keeps where this run's read began, before its load commits anything. A run given a narrower selection reads past files an
    /// earlier unfinished load still owes, so while one is owed its record says everything. A record that cannot be written is a
    /// warning, not a failure: the load is sound as long as it finishes.
    /// </summary>
    private async Task KeepUnfinishedAsync(
        RunContext context, string connectionString, RelationalObject resumeTable, FlowDefinition flow, FlowDefinition effectiveFlow,
        UnfinishedLoad? unfinished, bool narrowed, CancellationToken ct)
    {
        try
        {
            await _unfinishedLoads.WriteAsync(connectionString, resumeTable, new UnfinishedLoad
            {
                RunId = context.RunId,
                AtUtc = DateTime.UtcNow,
                Columns = MarkColumns(flow),
                Bound = narrowed && unfinished is not null ? new Dictionary<string, string>(StringComparer.Ordinal) : BoundOf(effectiveFlow),
            }, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Emit(context,
                $"where this load began could not be kept in [{resumeTable.Schema}].[{resumeTable.Name}] ({SecretHygiene.RedactedMessage(ex)}): if the load stops "
                + "part way, the next incremental run reads past the rows that did not arrive, and needs a full load (--full). Grant the target's login "
                + $"CREATE TABLE in schema [{resumeTable.Schema}].",
                FlowEventLevel.Warning, "target.load");
        }
    }

    /// <summary>The load is whole: nothing is owed, unless the run was given a narrower selection than the flow declares while an
    /// earlier load still owed some, whose record then stands again.</summary>
    private Task SettleUnfinishedAsync(
        string connectionString, RelationalObject resumeTable, UnfinishedLoad? unfinished, bool narrowed, CancellationToken ct)
        => narrowed && unfinished is not null
            ? _unfinishedLoads.WriteAsync(connectionString, resumeTable, unfinished, ct)
            : _unfinishedLoads.ClearAsync(connectionString, resumeTable, ct);

    /// <summary>
    /// Makes the read of a flow whose incremental watermark is the file date settled-only
    /// (<see cref="SourceOptions.SettledFilesOnly"/>), on every run of it. A backfill or a forced full load writes the
    /// <c>FileDate_DW</c> the next incremental run takes its watermark from, so it must not load a file whose second has
    /// not ended any more than an incremental run may. A row-level watermark, or a flow with no incremental block,
    /// keeps its read as it is.
    /// </summary>
    private static FlowDefinition SettleFileDateReads(FlowDefinition flow)
    {
        if (flow.Incremental is not { } incremental || !string.IsNullOrWhiteSpace(incremental.WatermarkColumn))
        {
            return flow;
        }

        var options = new Dictionary<string, string?>(flow.Source.Options, StringComparer.OrdinalIgnoreCase)
        {
            [SourceOptions.SettledFilesOnly] = "true",
        };
        return flow with { Source = flow.Source with { Options = options } };
    }

    /// <summary>
    /// Names the flow's declared row-level watermark column to its reader (<see cref="WatermarkPredicate.OrderColumnOption"/>)
    /// on every run that declares one, bounded or not. The bound itself is injected only when a prior watermark exists,
    /// but the order matters most on the run that has none: a first run into an empty target that fails part way must
    /// have committed the lowest watermarks, or the next run's <c>MAX</c> skips the rows below it that never loaded. A
    /// flow without a row-level watermark keeps its source as it is.
    /// </summary>
    private static FlowDefinition AnnounceWatermarkOrder(FlowDefinition flow)
    {
        if (flow.Incremental is not { } incremental || string.IsNullOrWhiteSpace(incremental.WatermarkColumn))
        {
            return flow;
        }

        var options = new Dictionary<string, string?>(flow.Source.Options, StringComparer.OrdinalIgnoreCase)
        {
            [WatermarkPredicate.OrderColumnOption] = incremental.WatermarkColumn,
        };
        return flow with { Source = flow.Source with { Options = options } };
    }

    /// <summary>
    /// Probes the target for the incremental watermark and returns a flow whose source is bounded to new data.
    /// In file-date mode the source is bounded to files newer than the watermark; in row-level mode the bound
    /// is injected as reader options that DuckDB pushes into its scan and the engine enforces row by row.
    /// Returns the flow unchanged when there is no incremental spec, a forced full load, or no prior watermark
    /// (empty/missing target).
    /// </summary>
    private async Task<(FlowDefinition Flow, IncrementalSummary? Summary)> ApplyIncrementalAsync(
        FlowDefinition flow, string connectionString, RelationalObject? watermarkTable, RunContext context, CancellationToken ct)
    {
        if (flow.Incremental is not { FullLoad: false } incremental)
        {
            // No incremental spec at all: no incremental surface to report. A declared/forced full load still has
            // one, so the detail can state the watermark was bypassed rather than showing nothing.
            var summary = flow.Incremental is null
                ? null
                : new IncrementalSummary { Mode = IncrementalModes.Full, Filter = "full load (watermark bypassed)" };
            return (flow, summary);
        }

        var probeTable = string.IsNullOrWhiteSpace(incremental.Table) ? flow.Target.QualifiedName : incremental.Table!;

        // Downstream anchoring (the default) applies only when the flow did not explicitly pin a probe table with
        // incremental.table: an explicit override is a deliberate operator choice and wins over the lineage-derived
        // silver table.
        var downstream = string.IsNullOrWhiteSpace(incremental.Table) ? watermarkTable : null;

        if (!string.IsNullOrWhiteSpace(incremental.WatermarkColumn))
        {
            return await ApplyRowWatermarkAsync(flow, connectionString, probeTable, downstream, incremental, context, ct).ConfigureAwait(false);
        }

        // Probe the silver table's file-date watermark first. Its MAX is the end-to-end high-water mark; the
        // run-history floor below is deliberately NOT applied to it, so deleting rows from silver lets the mark
        // regress and the source is re-pulled. A missing/empty silver table or a renamed/absent date column returns
        // null and falls through to the flow's own target + run-history path.
        if (downstream is not null)
        {
            var anchored = await TryDownstreamFileWatermarkAsync(flow, connectionString, downstream, incremental, context, ct).ConfigureAwait(false);
            if (anchored is not null)
            {
                return anchored.Value;
            }
        }

        var probed = await StageAsync("incremental.probe", context,
            () => _incrementalProbe.GetWatermarkAsync(connectionString, probeTable, incremental.DateColumn, incremental.OverlapDays, ct))
            .ConfigureAwait(false);

        // The durable, database-free floor: the newest file this flow has already processed, read from its own
        // on-disk run history. A file flow's target is often a transient landing table (append-mode, truncated
        // between stages), so probing it for MAX(DateColumn) returns null and the run would re-fetch every file;
        // the run log survives that. The same overlap the probe applies server-side is applied here, then the
        // higher (more recent) of the two marks wins, so the watermark never regresses below either source.
        DateTimeOffset? logged = null;
        if (!string.IsNullOrWhiteSpace(context.RunHistoryDirectory)
            && RunHistoryReader.LastProcessedFileDate(context.RunHistoryDirectory!, flow.Name) is { } lastProcessed)
        {
            logged = lastProcessed.AddDays(-incremental.OverlapDays);
        }

        var best = MostRecent(probed, logged);
        if (best is not { } mark)
        {
            Emit(context, "incremental: no prior watermark (target empty and no run history); loading all available files");
            return (flow, new IncrementalSummary { Mode = IncrementalModes.Full, Filter = "all files (no prior watermark)" });
        }

        var source = probed is { } p && mark == p ? "target" : "run log";
        Emit(context, $"incremental: watermark {mark:u} (from {source}); reading files newer than it (overlap {incremental.OverlapDays}d)");

        var options = new Dictionary<string, string?>(flow.Source.Options, StringComparer.OrdinalIgnoreCase)
        {
            [AfterDateOption] = mark.UtcDateTime.ToString("o"),
        };

        var dateSummary = new IncrementalSummary
        {
            Mode = IncrementalModes.Incremental,
            Filter = $"files newer than {mark:u} (overlap {incremental.OverlapDays}d)",
            Watermark = mark.UtcDateTime.ToString("u", CultureInfo.InvariantCulture),
            WatermarkSource = source == "target" ? $"target MAX {probeTable}" : "run log",
        };

        return (flow with { Source = flow.Source with { Options = options } }, dateSummary);
    }

    // The more recent of two optional watermarks: the "best" incremental floor. Null only when both are null.
    private static DateTimeOffset? MostRecent(DateTimeOffset? a, DateTimeOffset? b)
        => a is null ? b : b is null ? a : (a.Value >= b.Value ? a : b);

    /// <summary>
    /// Probes the downstream (silver) table's file-date watermark for the default downstream anchoring. Its MAX is
    /// authoritative and, unlike the target probe, is NOT floored by the run history: the whole point is that the
    /// watermark tracks the silver table and regresses with it, so deleting rows from silver re-opens the read
    /// window and the source is re-pulled. Returns null (so the caller falls back to the flow's own target +
    /// run-history path) when the silver table is missing or empty, or when its date column is renamed/absent or an
    /// unsuitable type (the probe throws, caught here) - never failing the run or forcing a blind full reload.
    /// </summary>
    private async Task<(FlowDefinition Flow, IncrementalSummary? Summary)?> TryDownstreamFileWatermarkAsync(
        FlowDefinition flow, string connectionString, RelationalObject watermarkTable, IncrementalSpec incremental, RunContext context, CancellationToken ct)
    {
        DateTimeOffset? probed;
        try
        {
            probed = await _incrementalProbe
                .GetWatermarkAsync(connectionString, watermarkTable.QualifiedName, incremental.DateColumn, incremental.OverlapDays, ct)
                .ConfigureAwait(false);
        }
        catch (SqlFlowException)
        {
            return null;
        }

        if (probed is not { } mark)
        {
            return null;
        }

        Emit(context, $"incremental: downstream watermark {mark:u} (from {watermarkTable.QualifiedName}); reading files newer than it (overlap {incremental.OverlapDays}d)");

        var options = new Dictionary<string, string?>(flow.Source.Options, StringComparer.OrdinalIgnoreCase)
        {
            [AfterDateOption] = mark.UtcDateTime.ToString("o"),
        };

        var summary = new IncrementalSummary
        {
            Mode = IncrementalModes.Incremental,
            Filter = $"files newer than {mark:u} (overlap {incremental.OverlapDays}d)",
            Watermark = mark.UtcDateTime.ToString("u", CultureInfo.InvariantCulture),
            WatermarkSource = $"{DownstreamWatermark} {watermarkTable.QualifiedName}",
        };

        return (flow with { Source = flow.Source with { Options = options } }, summary);
    }

    /// <summary>
    /// Row-level incremental: probe <c>MAX(WatermarkColumn)</c> on the target, then inject the typed bound as
    /// source options. DuckDB renders them into a pushdown predicate (so it reads almost nothing past the bound
    /// on a large dataset); every reader is then filtered row by row against the same bound by the engine.
    /// </summary>
    private async Task<(FlowDefinition Flow, IncrementalSummary? Summary)> ApplyRowWatermarkAsync(
        FlowDefinition flow, string connectionString, string probeTable, RelationalObject? watermarkTable, IncrementalSpec incremental, RunContext context, CancellationToken ct)
    {
        var column = incremental.WatermarkColumn!;

        // Downstream anchoring (the default): probe the silver table's row-level MAX. A missing/empty table or a
        // renamed/absent column falls back to the flow's own target probe below.
        if (watermarkTable is not null)
        {
            WatermarkValue? downstreamBound;
            try
            {
                downstreamBound = await _incrementalProbe
                    .GetRowWatermarkAsync(connectionString, watermarkTable.QualifiedName, column, incremental.WatermarkOverlap, ct)
                    .ConfigureAwait(false);
            }
            catch (SqlFlowException)
            {
                downstreamBound = null;
            }

            if (downstreamBound is { } dwn)
            {
                var canonicalDownstream = WatermarkPredicate.Format(dwn);
                Emit(context, $"incremental: downstream watermark {column} > {canonicalDownstream} (from {watermarkTable.QualifiedName}); reading only rows past it");

                var downstreamOptions = new Dictionary<string, string?>(flow.Source.Options, StringComparer.OrdinalIgnoreCase)
                {
                    [WatermarkPredicate.ColumnOption] = column,
                    [WatermarkPredicate.ValueOption] = canonicalDownstream,
                    [WatermarkPredicate.KindOption] = dwn.Kind.ToString(),
                };

                var downstreamSummary = new IncrementalSummary
                {
                    Mode = IncrementalModes.Incremental,
                    Filter = $"rows where {column} > {canonicalDownstream}",
                    Watermark = canonicalDownstream,
                    WatermarkSource = $"{DownstreamWatermark} {watermarkTable.QualifiedName}",
                };

                return (flow with { Source = flow.Source with { Options = downstreamOptions } }, downstreamSummary);
            }
        }

        var bound = await StageAsync("incremental.probe", context,
            () => _incrementalProbe.GetRowWatermarkAsync(connectionString, probeTable, column, incremental.WatermarkOverlap, ct))
            .ConfigureAwait(false);

        if (bound is null)
        {
            Emit(context, $"incremental: no prior watermark on the target for column '{column}'; loading all available rows");
            return (flow, new IncrementalSummary { Mode = IncrementalModes.Full, Filter = "all rows (no prior watermark)" });
        }

        var canonical = WatermarkPredicate.Format(bound);
        Emit(context, $"incremental: target watermark {column} > {canonical}; reading only rows past it");

        var options = new Dictionary<string, string?>(flow.Source.Options, StringComparer.OrdinalIgnoreCase)
        {
            [WatermarkPredicate.ColumnOption] = column,
            [WatermarkPredicate.ValueOption] = canonical,
            [WatermarkPredicate.KindOption] = bound.Kind.ToString(),
        };

        var summary = new IncrementalSummary
        {
            Mode = IncrementalModes.Incremental,
            Filter = $"rows where {column} > {canonical}",
            Watermark = canonical,
            WatermarkSource = $"target MAX {probeTable}",
        };

        return (flow with { Source = flow.Source with { Options = options } }, summary);
    }

    /// <summary>
    /// Wraps the source reader with the row-level watermark filter when the engine injected a row-level bound
    /// (see <see cref="ApplyRowWatermarkAsync"/>); otherwise returns the reader unchanged.
    /// </summary>
    private static DbDataReader WrapWatermarkFilter(SourceSpec source, DbDataReader reader)
    {
        if (!source.Options.TryGetValue(WatermarkPredicate.ColumnOption, out var column) || string.IsNullOrWhiteSpace(column))
        {
            return reader;
        }

        var value = source.Options.TryGetValue(WatermarkPredicate.ValueOption, out var v) ? v ?? string.Empty : string.Empty;
        var kindName = source.Options.TryGetValue(WatermarkPredicate.KindOption, out var k) ? k : null;
        var kind = WatermarkPredicate.ParseKind(kindName!);
        return new WatermarkFilteringDataReader(reader, column, value, kind);
    }

    /// <summary>
    /// The pre-ingestion transform post-process: introspects the just-loaded table (fresh, so evolved columns are
    /// included), profiles it when inference is on, merges the authored transforms over the inferred columns, and
    /// refreshes <c>[schema].[v_&lt;Table&gt;]</c> with the resolved projection. The view is what the downstream
    /// chained flow reads, so the resolved columns ride back on the result for the run log and the catalog.
    /// </summary>
    /// <summary>Builds the transformation view's <c>CREATE OR ALTER VIEW</c> DDL and resolved projection without
    /// executing it; the caller traces the statement and runs it (trace-then-execute) so a failure is attributed
    /// to the exact view statement and the live sink observes it before it runs.</summary>
    private async Task<TransformViewResult> BuildTransformViewAsync(FlowDefinition flow, string connectionString, CancellationToken ct)
    {
        var table = await _schema.GetTableSchemaAsync(connectionString, flow.Target.Schema, flow.Target.Table, ct).ConfigureAwait(false)
            ?? throw new SqlFlowException(
                $"The transformation view cannot be generated: {flow.Target.QualifiedName} was not found after the load.");
        var tableColumns = table.Columns.Select(c => c.Name).ToList();
        var viewName = $"v_{flow.Target.Table}";

        // The view as the previous run left it: each column's type there is what downstream flows read today.
        var live = await _schema.GetTableSchemaAsync(connectionString, flow.Target.Schema, viewName, ct).ConfigureAwait(false);
        var liveTypes = (live?.Columns ?? []).ToDictionary(c => c.Name, c => c.SqlType, StringComparer.OrdinalIgnoreCase);

        // A declared type that changes an existing view column is checked against the landed values first, so the
        // view never casts a value it would round, cut or read by the session's language. A refused declaration leaves
        // the column as it was (its old type, or the raw text) and is reported until the author fixes the values with
        // an expression or declares a type that holds them.
        var (policy, typeChanges) = await CheckDeclaredTypesAsync(flow, connectionString, viewName, table, liveTypes, ct).ConfigureAwait(false);

        IReadOnlyList<InferredColumn> inferred = [];
        IReadOnlyList<string> notices = [];
        if (policy.Enabled)
        {
            // Inference never re-types a column the view already has: only a declared type changes it. The types the
            // view gives the undeclared columns today go along, and each such column keeps its type (text stays text).
            var declaredOutputs = policy.Columns
                .Select(t => string.IsNullOrWhiteSpace(t.Alias) ? t.Name : t.Alias!)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            var existing = liveTypes
                .Where(kv => !declaredOutputs.Contains(kv.Key))
                .ToDictionary(kv => kv.Key, kv => kv.Value, StringComparer.OrdinalIgnoreCase);

            // The inference service resolves the connection reference itself (same secret path as the load).
            var report = await _inference.InferAsync(new InferenceRequest
            {
                Connection = flow.Target.Connection,
                Schema = flow.Target.Schema,
                Table = flow.Target.Table,
                Policy = policy,
                ExistingTypes = existing,
                View = viewName,
            }, ct).ConfigureAwait(false);
            notices = TransformViewResult.NoticesOf(flow.Target.Schema, viewName, report.Columns, policy);

            inferred = report.Columns.Select(c => new InferredColumn
            {
                ColumnName = c.ColumnName,
                DataType = c.DataType,
                SelectExpression = c.SelectExpression,
                Converted = c.Converted,
                Style = c.Style,
                NumericFormat = Enum.TryParse<NumericFormat>(c.NumericFormat, out var format) ? format : null,
            }).ToList();
        }

        var resolved = ColumnTransformResolver.Resolve(
            tableColumns, policy, inferred, table.Columns.ToDictionary(c => c.Name, c => c.SqlType, StringComparer.OrdinalIgnoreCase));
        var ddl = TransformViewBuilder.Build(flow.Target.Schema, viewName, flow.Target.Schema, flow.Target.Table, resolved);

        return new TransformViewResult { ViewName = viewName, Ddl = ddl, Columns = resolved, TypeChanges = typeChanges, Notices = notices };
    }

    /// <summary>
    /// Checks every declared type-only transform (a <c>type</c> with no <c>expr</c>) that changes the type an existing
    /// view column has, against the values the raw table holds. Returns the policy to build the view with (a refused
    /// declaration replaced by the column's current type, or dropped when that is the raw text) and a report per change.
    /// A declared expression is the author's own conversion: SQL Server raises its errors when the view is read.
    /// </summary>
    private async Task<(TypeInferencePolicy Policy, IReadOnlyList<TypeChangeReport> Reports)> CheckDeclaredTypesAsync(
        FlowDefinition flow, string connectionString, string viewName, TableSchema table, IReadOnlyDictionary<string, string> liveTypes,
        CancellationToken ct)
    {
        var rawTypes = table.Columns.ToDictionary(c => c.Name, c => c.SqlType, StringComparer.OrdinalIgnoreCase);
        var changed = flow.Inference.Columns
            .Where(t => !t.Virtual && !t.ExcludeFromView && t.Expression is null && !string.IsNullOrWhiteSpace(t.Type)
                        && rawTypes.ContainsKey(t.Name)
                        && liveTypes.TryGetValue(string.IsNullOrWhiteSpace(t.Alias) ? t.Name : t.Alias!, out var current)
                        && !SameSqlType(current, t.Type!))
            .ToList();
        if (changed.Count == 0)
        {
            return (flow.Inference, []);
        }

        var findings = await _schema.FindLossyConversionsAsync(
            connectionString, flow.Target.Schema, flow.Target.Table,
            changed.Select(t => new LossCheck(t.Name, rawTypes[t.Name], t.Type!)).ToList(), SampleSize, ct).ConfigureAwait(false);
        var byColumn = findings.ToDictionary(f => f.Column, StringComparer.OrdinalIgnoreCase);

        var view = $"[{flow.Target.Schema}].[{viewName}]";
        var reports = new List<TypeChangeReport>();
        var replaced = new Dictionary<string, ColumnTransform?>(StringComparer.OrdinalIgnoreCase);
        foreach (var transform in changed)
        {
            var output = string.IsNullOrWhiteSpace(transform.Alias) ? transform.Name : transform.Alias!;
            var current = liveTypes[output];
            var finding = byColumn.TryGetValue(transform.Name, out var f) ? f : new LossFinding(transform.Name, 0, 0, []);
            if (finding.Failing == 0)
            {
                reports.Add(new TypeChangeReport
                {
                    Layer = TypeChangeReport.ViewLayer,
                    Table = view,
                    Column = output,
                    FromType = current,
                    ToType = transform.Type!,
                    Tier = TypeChangeTier.CheckedConversion,
                    Status = TypeChangeStatus.Applied,
                    Rows = finding.Rows,
                    Message = $"{view}.[{output}] {current} -> {transform.Type}: applied, every landed value of [{flow.Target.Table}].[{transform.Name}] " +
                              "converts to the declared type without loss. " + TypeChangeReport.Downstream,
                });
                continue;
            }

            // Keep the column as the view has it: its current type cast from the raw value, or the raw text itself.
            replaced[transform.Name] = IsTextType(current) ? null : transform with { Type = current };
            var sample = string.Join(", ", finding.Sample.Select(s => $"'{s.Value}' in {s.Rows.ToString(CultureInfo.InvariantCulture)} row(s)"));
            reports.Add(new TypeChangeReport
            {
                Layer = TypeChangeReport.ViewLayer,
                Table = view,
                Column = output,
                FromType = current,
                ToType = transform.Type!,
                Tier = TypeChangeTier.CheckedConversion,
                Status = TypeChangeStatus.Refused,
                Rows = finding.Rows,
                FailingValues = finding.Failing,
                Sample = finding.Sample,
                Message = $"{view}.[{output}] {current} -> {transform.Type}: refused, the view keeps {current}. " +
                          $"{finding.Failing.ToString(CultureInfo.InvariantCulture)} of {finding.Rows.ToString(CultureInfo.InvariantCulture)} landed value(s) of " +
                          $"[{flow.Target.Table}].[{transform.Name}] do not convert to {transform.Type} without loss (for example {sample}). Map them in the " +
                          "declaration with an expression (an expr such as NULLIF(@ColName, 'NA') beside the type, or a CONVERT with the style the text is written in), " +
                          "or declare a type that holds them.",
            });
        }

        var columns = flow.Inference.Columns
            .Select(t => replaced.TryGetValue(t.Name, out var swap) ? swap : t)
            .OfType<ColumnTransform>()
            .ToList();
        return (flow.Inference with { Columns = columns }, reports);
    }

    private const int SampleSize = 5;

    // The view's reported type and a declared type name the same SQL type: case, spacing and numeric/decimal aside, and
    // a fractional-second type reported without its scale (the catalog renders datetime2 bare) counts as declared.
    private static bool SameSqlType(string live, string declared)
    {
        static string Normal(string type) => type.Replace(" ", string.Empty, StringComparison.Ordinal).ToLowerInvariant()
            .Replace("numeric", "decimal", StringComparison.Ordinal);

        var a = Normal(live);
        var b = Normal(declared);
        if (a == b)
        {
            return true;
        }

        var baseB = b.Split('(')[0];
        return !a.Contains('(', StringComparison.Ordinal) && a == baseB && baseB is "datetime2" or "time" or "datetimeoffset" or "float";
    }

    private static bool IsTextType(string type)
        => type.Split('(')[0].Trim().ToLowerInvariant() is "char" or "varchar" or "nchar" or "nvarchar" or "text" or "ntext";

    /// <param name="flow">The flow to plan.</param>
    /// <param name="context">Per-run state for events and tracing.</param>
    /// <param name="ct">Cancellation for the plan.</param>
    /// <param name="resolvedConnection">The already-resolved target connection string when the caller resolved
    /// it (the run path does, so one run never resolves the same secret twice); null resolves it here.</param>
    private async Task<FlowPlan> PlanCoreAsync(FlowDefinition flow, RunContext context, CancellationToken ct, string? resolvedConnection = null)
    {
        using var activity = SqlFlowDiagnostics.ActivitySource.StartActivity("flow.plan");
        activity?.SetTag("flow.name", flow.Name);
        activity?.SetTag("flow.id", context.FlowId);
        activity?.SetTag("flow.run_id", context.RunId);

        var connectionString = resolvedConnection ?? await _secrets.ResolveAsync(flow.Target.Connection, ct).ConfigureAwait(false);
        var reader = ResolveReader(flow.Source.Type);

        // A read that selects no files is a no-op, not a failure: RunAsync turns it into a clean zero-row success
        // (with a warning where the empty selection looks like a mistake), so the stage reports it as an outcome.
        var sourceColumns = await StageAsync(
            "source.columns",
            context,
            () => reader.GetColumnsAsync(flow.Source, ct),
            benign: ex => ex is NoSourceFilesException).ConfigureAwait(false);
        var desired = DesiredSchemaBuilder.Build(flow.Target, sourceColumns, flow.Schema, _typeMapper);
        var actual = await StageAsync("target.introspect", context, () => _schema.GetTableSchemaAsync(connectionString, flow.Target.Schema, flow.Target.Table, ct)).ConfigureAwait(false);
        var delta = SchemaDiffer.Diff(desired, actual, flow.Schema.Evolve, _typeReconciler);
        var statements = _ddl.Generate(flow.Target, delta);

        _logger.LogInformation(
            "Planned '{Flow}': {Action}; {Adds} column(s) to add; {Widenings} column(s) to widen; {Ddl} DDL statement(s).",
            flow.Name, actual is null ? "create table" : "table exists", delta.ColumnsToAdd.Count, delta.ColumnsToAlter.Count, statements.Count);

        return new FlowPlan
        {
            Flow = flow,
            SourceColumns = sourceColumns,
            Desired = desired,
            Actual = actual,
            Delta = delta,
            DdlStatements = statements,
            Trace = context.Trace,
        };
    }

    /// <summary>
    /// Runs one stage of a flow and reports it to both the trace and the live event stream: start, elapsed time,
    /// optional row count, and outcome. <paramref name="benign"/> recognizes an exception that is a normal
    /// outcome the caller converts into a clean result rather than a stage failure (an incremental read finding
    /// nothing new). A benign throw still propagates and only its reporting changes, so a healthy run shows no
    /// failed stage for work that did exactly what it should.
    /// </summary>
    private async Task<T> StageAsync<T>(
        string operation,
        RunContext context,
        Func<Task<T>> action,
        Func<T, long?>? rows = null,
        Func<Exception, bool>? benign = null)
    {
        using var activity = SqlFlowDiagnostics.ActivitySource.StartActivity(operation);
        Emit(context, $"{operation} started", FlowEventLevel.Trace, operation);
        var startedAt = Stopwatch.GetTimestamp();
        try
        {
            var result = await action().ConfigureAwait(false);
            var elapsedMs = Stopwatch.GetElapsedTime(startedAt).TotalMilliseconds;
            var rowCount = rows?.Invoke(result);
            activity?.SetTag("rows", rowCount);
            context.Trace.Add(new TraceEntry { Operation = operation, ElapsedMs = elapsedMs, Succeeded = true, Rows = rowCount });
            _logger.LogDebug("Stage '{Stage}' ok in {ElapsedMs:F1} ms.", operation, elapsedMs);
            context.Events.Publish(new FlowEvent
            {
                RunId = context.RunId,
                FlowId = context.FlowId,
                FlowName = context.FlowName,
                Stage = operation,
                Rows = rowCount,
                ElapsedMs = elapsedMs,
                Message = $"{operation} ({elapsedMs:F0} ms{(rowCount is { } r ? $", {r} rows" : string.Empty)})",
            });
            return result;
        }
        catch (Exception ex)
        {
            var elapsedMs = Stopwatch.GetElapsedTime(startedAt).TotalMilliseconds;

            // The stage ran to a definite, correct answer and the caller turns that answer into a clean result.
            // It is reported as the outcome it is, not as a failure: an operator scanning the trace of a
            // successful run must not find an error row explaining why the run was fine.
            if (benign?.Invoke(ex) == true)
            {
                context.Trace.Add(new TraceEntry { Operation = operation, ElapsedMs = elapsedMs, Succeeded = true, Detail = ex.Message });
                context.Events.Publish(new FlowEvent
                {
                    RunId = context.RunId,
                    FlowId = context.FlowId,
                    FlowName = context.FlowName,
                    Stage = operation,
                    ElapsedMs = elapsedMs,
                    Message = $"{operation}: {ex.Message}",
                });
                throw;
            }

            activity?.SetStatus(ActivityStatusCode.Error, ex.Message);
            context.Trace.Add(new TraceEntry { Operation = operation, ElapsedMs = elapsedMs, Succeeded = false, Detail = ex.Message });
            context.Events.Publish(new FlowEvent
            {
                RunId = context.RunId,
                FlowId = context.FlowId,
                FlowName = context.FlowName,
                Level = FlowEventLevel.Error,
                Stage = operation,
                ElapsedMs = elapsedMs,
                Message = $"{operation} failed: {ex.Message}",
            });
            throw;
        }
    }

    private Task StageAsync(string operation, RunContext context, Func<Task> action)
        => StageAsync(operation, context, async () =>
        {
            await action().ConfigureAwait(false);
            return true;
        });

    private static void Emit(RunContext context, string message, FlowEventLevel level = FlowEventLevel.Info, string? stage = null)
        => context.Events.Publish(new FlowEvent
        {
            RunId = context.RunId,
            FlowId = context.FlowId,
            FlowName = context.FlowName,
            Level = level,
            Stage = stage,
            Message = message,
        });

    private ISourceReader ResolveReader(string sourceType)
        => _sources.FirstOrDefault(s => s.CanHandle(sourceType))
           ?? throw new SqlFlowException($"No source reader is registered for source type '{sourceType}'.");

    /// <summary>Per-run state. A fresh instance per run/plan call keeps concurrent runs isolated.</summary>
    private sealed class RunContext(
        Guid runId, Guid flowId, string flowName, IFlowEventSink events, string? runHistoryDirectory = null)
    {
        public Guid RunId { get; } = runId;
        public Guid FlowId { get; } = flowId;
        public string FlowName { get; } = flowName;

        /// <summary>This run's event sink: the host-wide sink plus any per-run sink the caller attached (the
        /// executor's artifact collector, the node's live catalog writer). Carried on the context so concurrent
        /// runs on the singleton runner never see each other's sinks.</summary>
        public IFlowEventSink Events { get; } = events;

        /// <summary>The directory this flow's on-disk run history is anchored to (the flow document's folder),
        /// so the incremental probe can read the durable last-processed watermark from prior runs. Null when the
        /// caller has no on-disk history (a pure in-memory run), which falls back to the target-table probe.</summary>
        public string? RunHistoryDirectory { get; } = runHistoryDirectory;

        public List<TraceEntry> Trace { get; } = [];
    }
}
