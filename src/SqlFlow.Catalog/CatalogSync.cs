using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.EntityFrameworkCore;
using SqlFlow.Core.Identity;
using SqlFlow.Core.Lineage;
using SqlFlow.Core.Secrets;
using SqlFlow.Lineage;
using SqlFlow.Lineage.Collection;
using SqlFlow.Lineage.Extraction;
using SqlFlow.Yaml;

namespace SqlFlow.Catalog;

/// <summary>The tally of one sync pass.</summary>
public sealed record CatalogSyncResult
{
    public int PipelinesAdded { get; init; }
    public int PipelinesUpdated { get; init; }
    public int PipelinesUnchanged { get; init; }
    public int PipelinesDeactivated { get; init; }

    public int PipelinesDeleted { get; init; }
    public int RunsAdded { get; init; }
    public int RunsSkipped { get; init; }
    public int RunsFailed { get; init; }
    public int ObjectsUpserted { get; init; }

    /// <summary>Rows deleted as residue: database-less twin rows whose object now syncs under a database-qualified
    /// key (identity healing), and file or dataset nodes no declaration names any more, in both cases once no repo's
    /// edges reference them.</summary>
    public int ObjectsSuperseded { get; init; }

    /// <summary>Database objects forgotten after the pass committed because nothing knows them any more: no edge or
    /// relationship of any repo references them, and either this pass read their server's database in full without
    /// finding them, or no flow of any repo uses their server reference at all.</summary>
    public int ObjectsRemoved { get; init; }

    public int ObjectColumns { get; init; }
    public int LineageEdges { get; init; }

    /// <summary>Previously-derived edges this pass kept because it could not re-derive them (an offline
    /// recompute, or a connected pass whose derive failed for their server): degraded passes preserve
    /// knowledge, never wipe it.</summary>
    public int LineageEdgesPreserved { get; init; }

    public int FlowDependencies { get; init; }
    public int Waves { get; init; }
    public int RunFilesAdded { get; init; }
    public int RunAssertionsAdded { get; init; }
    public int RunStatementsAdded { get; init; }
    public int RunEventsAdded { get; init; }
    public int RunSurrogateKeysAdded { get; init; }
    public int RunHealthCheckMetricsAdded { get; init; }

    /// <summary>Schema differences recorded from source-control runs in this pass.</summary>
    public int SchemaChangesAdded { get; init; }

    /// <summary>Changes to existing columns' types recorded from the runs of this pass.</summary>
    public int TypeChangesAdded { get; init; }
    public bool LineageConnected { get; init; }

    /// <summary>The documents the registered sync extensions reconciled beside the flows, tallied across every
    /// extension; all zero when none is registered.</summary>
    public int DocumentsAdded { get; init; }
    public int DocumentsUpdated { get; init; }
    public int DocumentsUnchanged { get; init; }
    public int DocumentsRemoved { get; init; }
    public int DocumentsInvalid { get; init; }
    public IReadOnlyList<string> Warnings { get; init; } = [];
}

/// <summary>The per-pass tally of run artifacts and the drill-down detail rows projected from them.</summary>
internal readonly record struct RunSyncTally(
    int Added, int Skipped, int Failed, int Files, int Assertions, int Statements, int Events, int SurrogateKeys, int Metrics,
    int SchemaChanges, int TypeChanges);

/// <summary>The drill-down detail rows projected from one run, by table.</summary>
internal readonly record struct RunDetailTally(
    int Files, int Assertions, int Statements, int Events, int SurrogateKeys, int Metrics, int SchemaChanges,
    int TypeChanges);

/// <summary>What a per-run write-back did to the flow's pipeline row.</summary>
public enum PipelineChange
{
    None,
    Added,
    Updated,
    Unchanged,
}

/// <summary>The result of recording one just-completed run into the catalog (the self-maintaining write-back).</summary>
public sealed record RecordRunResult
{
    public PipelineChange PipelineChange { get; init; }
    public bool RunRecorded { get; init; }
    public int RunFilesAdded { get; init; }
    public int RunAssertionsAdded { get; init; }
    public int RunStatementsAdded { get; init; }
    public int RunEventsAdded { get; init; }
    public int RunSurrogateKeysAdded { get; init; }
    public int RunHealthCheckMetricsAdded { get; init; }

    /// <summary>Schema differences recorded from source-control runs in this pass.</summary>
    public int SchemaChangesAdded { get; init; }

    /// <summary>Changes to existing columns' types the run reported.</summary>
    public int TypeChangesAdded { get; init; }
    public IReadOnlyList<string> Warnings { get; init; } = [];
}

/// <summary>
/// Synchronizes the shadow catalog FROM the source of truth: the git/YAML estate (the pipeline registry, mapped
/// into rows with the full definition in queryable JSON) and the on-disk <c>run.json</c> history. One direction
/// only - the database mirrors the files, never the reverse - so the catalog can always be rebuilt by re-syncing,
/// and several repos sync into one catalog for cross-repo queries. Pipelines are upserted by their stable
/// identity (ones that have left the estate are deactivated, keeping their run history); runs are inserted by
/// their own id, so re-syncing the same folders, or aggregating many nodes' folders, is idempotent. A pass runs
/// in two phases: the estate is collected and every document parsed exactly once up front (pure computation, no
/// transaction held), then the reconciliation writes run in one serializable transaction so two syncs of the
/// same repo cannot lose each other's updates. Secrets never rest in the catalog: a flow document is detected
/// (and warned) when it embeds a credential, and the stored YAML / definition JSON are passed through the same
/// redactor used for connection-string error text.
/// </summary>
public sealed class CatalogSync
{
    // A flow document is kilobytes; a run.json is small. These caps stop a hostile or corrupt file from
    // exhausting memory or bloating the nvarchar(max) columns. Over-limit files are skipped with a warning.
    private const long MaxYamlBytes = 16L * 1024 * 1024;
    internal const long MaxRunJsonBytes = RunQueueStore.MaxArtifactBytes;

    /// <summary>The stored length of a subscriber query's translation problem (its column's length).</summary>
    internal const int TranslationProblemMaxLength = 1000;

    // SQL Server allows roughly 2100 parameters per command, and a keys.Contains(...) predicate can translate
    // to one parameter per key, so membership queries and deletes over report-sized key sets run in bounded
    // chunks whose results/effects are combined. 500 keys per round trip stays far under the limit.
    private const int KeyChunkSize = 500;

    private static readonly JsonSerializerOptions DefinitionJsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters = { new JsonStringEnumConverter() },
    };

    private readonly FlowSetCollector _estate;
    private readonly IReadOnlyList<ICatalogSyncExtension> _extensions;
    private readonly IReadOnlyList<Modules.ModuleDatabase> _moduleDatabases;

    private readonly YamlDocumentLoader _documents;

    /// <summary>A sync over the built-in flow kinds only.</summary>
    public CatalogSync()
        : this(YamlDocumentLoader.CreateDefault())
    {
    }

    /// <summary>A sync that parses with <paramref name="documents"/>, so the flow kinds a host registered become
    /// pipelines as well.</summary>
    public CatalogSync(YamlDocumentLoader documents)
        : this(documents, [])
    {
    }

    /// <summary>A sync that parses with <paramref name="documents"/> and reconciles the document families
    /// <paramref name="extensions"/> add, in its own transaction.</summary>
    public CatalogSync(YamlDocumentLoader documents, IEnumerable<ICatalogSyncExtension> extensions)
        : this(documents, extensions, [])
    {
    }

    /// <summary>A sync that parses with <paramref name="documents"/>, reconciles the document families
    /// <paramref name="extensions"/> add, and leaves the tables of <paramref name="moduleDatabases"/>, like the catalog's
    /// own, out of what a connected pass inventories wherever it finds them: they are the platform's, not the estate's.</summary>
    public CatalogSync(
        YamlDocumentLoader documents, IEnumerable<ICatalogSyncExtension> extensions, IEnumerable<Modules.ModuleDatabase> moduleDatabases)
    {
        ArgumentNullException.ThrowIfNull(documents);
        ArgumentNullException.ThrowIfNull(extensions);
        ArgumentNullException.ThrowIfNull(moduleDatabases);
        _documents = documents;
        _estate = new FlowSetCollector(documents);
        _extensions = [.. extensions];
        _moduleDatabases = [.. moduleDatabases];
    }

    /// <summary>
    /// Whether a run of <paramref name="flowKind"/> keeps its result object on its row (<see cref="CatalogRun.ResultJson"/>)
    /// when it is recorded from its artifact: a kind a host registered, whose run page and run lists read what it did from
    /// there, as for a run the queue completed (the control plane's dispatch ledger asks the same of its loader). A
    /// built-in kind's result is projected into the run's typed columns and detail rows instead.
    /// </summary>
    private bool RecordsResult(string flowKind) => _documents.FindKind(flowKind) is not null;

    /// <summary>Whether any sync extension is registered, so a caller reports the document tally only when there is one.</summary>
    public bool HasExtensions => _extensions.Count > 0;

    /// <summary>One estate flow prepared for the reconciliation transaction: its redacted text, content hash,
    /// serialized definition, and the parsed document (null when it failed to parse after the scan) that the
    /// declared-column projection reads. Prepared once per pass; the transaction (and any retry of it) stages
    /// fresh rows from this data.</summary>
    private sealed record PreparedPipeline
    {
        public required CollectedFlow Flow { get; init; }

        public required Guid Id { get; init; }

        public required string Yaml { get; init; }

        public required string ContentHash { get; init; }

        public required string DefinitionJson { get; init; }

        public required FlowDocument? Document { get; init; }
    }

    /// <summary>One validated git-declared schedule, with the flows that joined it and where git declares it, ready
    /// to stage into the schedule and schedule-member tables. <see cref="NextFireUtc"/> is null when the schedule has
    /// no computable next fire: a chained one, or a cron whose date never comes.</summary>
    private sealed record PreparedSchedule(
        string Name, IReadOnlyList<string> Members, Core.ScheduleSpec Spec, DateTime? NextFireUtc,
        ScheduleDefinitionSource Definition);

    /// <summary>One run artifact awaiting insertion: the projected header row (client-keyed, so re-adding it on
    /// a transaction retry is safe) and the parsed document its detail rows project from inside the transaction,
    /// retained so the file is read and parsed exactly once per pass.</summary>
    private sealed record PreparedRun(CatalogRun Run, JsonDocument Document) : IDisposable
    {
        public void Dispose() => Document.Dispose();
    }

    public async Task<CatalogSyncResult> SyncAsync(
        CatalogDbContext context, string estateDirectory, string repoName, string? repoRemoteUrl, DateTime nowUtc,
        bool includeDerived = false, ISecretResolver? secrets = null, IReadOnlySet<string>? excludedFlowPaths = null,
        bool forceLineage = false, Func<string, CancellationToken, Task>? lineageProgress = null, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentException.ThrowIfNullOrWhiteSpace(estateDirectory);
        ArgumentException.ThrowIfNullOrWhiteSpace(repoName);
        var root = Path.GetFullPath(estateDirectory);
        var repoId = FlowIdentity.FromName(repoName);
        var warnings = new List<string>();

        // ---- Phase one: pure computation and reads, before any transaction. The estate is collected once and
        // each present document read and parsed once; the parsed artifacts (the collected flow set, the loaded
        // documents, the redacted text) flow into every consumer below, including the lineage computation. The
        // report specifications the semantic layer holds for this repo go in with it, so a report this machine
        // cannot extract (or that was uploaded rather than committed) is read like any other.
        var storedSpecs = await context.SemanticReportSpecs.AsNoTracking()
            .Where(s => s.RepoId == repoId)
            .Select(s => new StoredReportSpec(s.SubscriberKey, s.ReportFile, s.Origin, s.Spec))
            .ToListAsync(ct).ConfigureAwait(false);
        var collected = _estate.Collect(root, storedSpecs);
        warnings.AddRange(collected.Warnings);

        // Preview-first selection: flows the source deliberately excludes are not projected as pipelines (and, being
        // absent from the present set, are deactivated below if a previous sync had imported them, keeping their
        // history). The selection is the ONLY gate; everything else stays the same one sync path.
        var flows = excludedFlowPaths is { Count: > 0 }
            ? collected.Flows.Where(f => !excludedFlowPaths.Contains(Normalize(f.Node.File))).ToList()
            : collected.Flows;

        var (pipelines, presentIds, schedules, anyUnreadable) =
            PreparePipelines(root, repoId, flows, collected.Schedules, nowUtc, warnings, ct);

        // A flow document that is still in the repo but does not load (the scan already warned, naming the file and the
        // error) has not left the estate: the pipeline it last synced as, its memberships and the schedules it declares
        // are held as recorded rather than retired, the way an unreadable file's row is, until the file loads again.
        var brokenPaths = collected.BrokenFlows.Select(b => Normalize(b.File)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (brokenPaths.Count > 0)
        {
            var brokenList = brokenPaths.ToList();
            var held = await context.Pipelines.AsNoTracking()
                .Where(p => p.RepoId == repoId && brokenList.Contains(p.RelativePath))
                .Select(p => new { p.Name, p.RelativePath })
                .ToListAsync(ct).ConfigureAwait(false);
            foreach (var pipeline in held.OrderBy(p => p.RelativePath, StringComparer.Ordinal))
            {
                warnings.Add(
                    $"'{pipeline.Name}' ({pipeline.RelativePath}) does not load, so this sync holds its pipeline, schedules and " +
                    "schedule memberships as the last sync recorded them and leaves it out of lineage until the file is fixed.");
            }
        }

        // The stored state this pass reconciles against, read outside the transaction: the known run ids (so only
        // new artifacts are parsed and retained) and the active pipelines' content hashes (the lineage gate).
        var knownRunIds = (await context.Runs.Where(r => r.RepoId == repoId).Select(r => r.RunId)
            .ToListAsync(ct).ConfigureAwait(false)).ToHashSet();
        var storedActiveHashes = await context.Pipelines.AsNoTracking()
            .Where(p => p.RepoId == repoId && p.Active)
            .Select(p => new { p.Id, p.ContentHash })
            .ToDictionaryAsync(p => p.Id, p => p.ContentHash, ct).ConfigureAwait(false);
        var storedSubscriberHash = await context.Repos.AsNoTracking()
            .Where(r => r.Id == repoId)
            .Select(r => r.SubscriberInputHash)
            .FirstOrDefaultAsync(ct).ConfigureAwait(false);

        var (runs, runsSkipped, runsFailed) = await PrepareRunsAsync(root, repoId, knownRunIds, RecordsResult, warnings, ct).ConfigureAwait(false);
        try
        {
            // The lineage recompute gate: recompute only when an input of the graph could have changed. The
            // declared tier's input is the flow set (content hashes, additions, removals); the observed tier's
            // input is the run history (any newly discovered artifact); the derived tier reads the live
            // catalogs, which can change on their own, so a connected sync always recomputes. An excluded flow
            // still contributes lineage (the graph spans the whole estate) but has no stored hash to compare,
            // so a selection-scoped sync recomputes too. When nothing changed, the stored lineage IS current.
            // A manual "sync now" forces a full recompute (the operator asked for a fresh result, including the
            // offline object-body/column enrichment), so the unchanged-estate shortcut is bypassed. The consumption
            // side is an input too: an edited subscribers.yaml, a committed report specification, or a report
            // uploaded to the semantic layer changes the fingerprint without touching any flow.
            var anyExcluded = collected.Flows.Count != flows.Count;

            // A lineage description left out of the flow set (it has the name of a flow that runs, or of another
            // description) is no pipeline, so no content hash speaks for it. While the estate holds one, lineage is
            // computed, so the finding that says why it was left out is reported until the document is renamed.
            var descriptionLeftOut = collected.Descriptions.Count != collected.Flows.Count(f => f.IsLineageDescription);
            var lineageNeeded = forceLineage || includeDerived || anyExcluded || descriptionLeftOut || runs.Count > 0
                || !string.Equals(storedSubscriberHash, collected.SubscriberInputHash, StringComparison.Ordinal)
                || LineageInputsChanged(pipelines, anyUnreadable, storedActiveHashes)
                || await ExtensionLineageInputsChangedAsync(context, repoId, root, ct).ConfigureAwait(false);

            LineageReport? report = null;
            string? lineageFailure = null;
            if (lineageNeeded)
            {
                try
                {
                    // Reuses the flow set collected above, so the estate is never scanned or parsed a second time.
                    collected.PriorRegistrations.AddRange(
                        await LoadPriorRegistrationsAsync(context, repoId, ct).ConfigureAwait(false));
                    report = await LineageService.ComputeAsync(
                        new LineageOptions
                        {
                            FlowDirectory = root,
                            IncludeObserved = true,
                            IncludeDerived = includeDerived,
                            PlatformSchemas = includeDerived ? PlatformSchemas(context) : [],
                            Secrets = secrets,
                            Progress = lineageProgress,
                            Documents = _documents,
                        },
                        collected, ct).ConfigureAwait(false);
                    foreach (var warning in report.Warnings)
                    {
                        warnings.Add($"lineage: {warning}");
                    }

                    // What a lineage description says that could not be used. Reported apart from the lineage above,
                    // which no description can change.
                    foreach (var finding in report.Described.Warnings)
                    {
                        warnings.Add($"described lineage: {finding}");
                    }
                }
                catch (Exception ex) when (ex is SqlFlow.Core.SqlFlowException or IOException or InvalidOperationException)
                {
                    // Lineage is an enrichment: a failure to compute it (e.g. a connect-tier timeout) must not
                    // fail the whole sync. The pipeline registry and run history still land; the write phase
                    // resets the stale waves so they never read as a real execution order.
                    lineageFailure = SecretHygiene.RedactedMessage(ex);
                    warnings.Add($"lineage was not computed for this sync ({lineageFailure}); objects and edges left unchanged, waves reset to not-computed.");
                }
            }

            // ---- Phase two: one serializable transaction for the reconciliation writes only (so concurrent
            // syncs of the same repo serialize instead of racing), run through the context's execution strategy
            // so it is a single retriable unit. The control plane enables connection resiliency
            // (EnableRetryOnFailure); EF then forbids a user-initiated transaction unless wrapped this way. A
            // retried attempt re-stages its rows from the phase-one artifacts, never from half-tracked state.
            EstateFollowUp? followUp = null;
            var synced = await CatalogTransaction.InSerializableAsync(context, async () =>
            {
                // The repo's schedule-name lock comes first, before this transaction takes any other lock, so the
                // name check below and the schedule writes later in this transaction are one step against an API
                // create (which takes the same lock first): neither can land between the other's check and write.
                await ScheduleStore.LockScheduleNamesAsync(context, repoId, ct).ConfigureAwait(false);

                // One schedule per name per repo, whichever way it was made: a git schedule whose name an API-created
                // schedule holds is not synced (the API schedule is the operator's and a sync never touches it), and
                // the collision is reported naming both, rather than failing the whole sync on the unique name. Read
                // afresh on every attempt, so a retried attempt warns once and sees what the last one committed.
                var scheduleWarnings = new List<string>();
                var stageable = await DropSchedulesNamedByApiAsync(context, repoId, schedules, scheduleWarnings, ct).ConfigureAwait(false);

                var repoSyncedBefore = await UpsertRepoAsync(context, repoId, repoName, repoRemoteUrl, root, nowUtc, ct).ConfigureAwait(false);
                var pipelineTally = await ApplyPipelinesAsync(context, repoId, nowUtc, pipelines, presentIds, stageable, excludedFlowPaths, brokenPaths, ct).ConfigureAwait(false);
                var runTally = await ApplyRunsAsync(context, repoId, runs, runsSkipped, runsFailed, report, nowUtc, ct).ConfigureAwait(false);

                (int Objects, int Columns, int Edges, int FlowDeps, int Waves, bool Connected, int PreservedDerived, EstateFollowUp? FollowUp) lineage;
                if (report is not null)
                {
                    lineage = await ApplyLineageAsync(
                        context, repoId, report, includeDerived,
                        collected.SchemaRegistrations.Select(r => r.Flow).ToHashSet(StringComparer.OrdinalIgnoreCase),
                        repoSyncedBefore, nowUtc, ct).ConfigureAwait(false);
                    await ApplyExtractedReportSpecsAsync(context, repoId, collected, nowUtc, ct).ConfigureAwait(false);
                    RecordSubscriberInputs(context, repoId, collected.SubscriberInputHash);
                }
                else
                {
                    if (lineageFailure is not null)
                    {
                        // A wave from an earlier successful sync no longer provably reflects this estate, so reset
                        // every active pipeline in this repo to the -1 "not computed" sentinel rather than leaving
                        // a stale wave that reads as a real execution order. The pipelines are already tracked
                        // (loaded in ApplyPipelinesAsync), so mutating them here is persisted by the single
                        // SaveChangesAsync at the end of the pass.
                        foreach (var pipeline in context.Pipelines.Local)
                        {
                            if (pipeline.RepoId == repoId && pipeline.Active)
                            {
                                pipeline.Wave = -1;
                            }
                        }
                    }

                    // else: no lineage input changed since the stored state (same content hashes, no additions or
                    // removals, no new runs, offline): the stored objects, edges, waves, and dependencies are
                    // already current, so the recompute is skipped and nothing lineage-related is written.
                    lineage = (0, 0, 0, 0, 0, false, 0, null);
                }

                followUp = lineage.FollowUp;

                // The document families registered modules add reconcile in the same transaction, so a sync is one
                // atomic view of the repository. Their warnings are collected per attempt, so a retried transaction
                // does not repeat them.
                var documentTally = CatalogSyncExtensionResult.Empty;
                var extensionWarnings = new List<string>();
                foreach (var extension in _extensions)
                {
                    var tally = await extension.SyncAsync(context, repoId, root, nowUtc, extensionWarnings, ct).ConfigureAwait(false)
                        ?? throw new InvalidOperationException($"The catalog sync extension {extension.GetType().Name} returned no result.");
                    documentTally = documentTally.Add(tally);
                }

                return new CatalogSyncResult
                {
                    DocumentsAdded = documentTally.Added,
                    DocumentsUpdated = documentTally.Updated,
                    DocumentsUnchanged = documentTally.Unchanged,
                    DocumentsRemoved = documentTally.Removed,
                    DocumentsInvalid = documentTally.Invalid,
                    PipelinesAdded = pipelineTally.Added,
                    PipelinesUpdated = pipelineTally.Updated,
                    PipelinesUnchanged = pipelineTally.Unchanged,
                    PipelinesDeactivated = pipelineTally.Deactivated,
                    PipelinesDeleted = pipelineTally.Deleted,
                    RunsAdded = runTally.Added,
                    RunsSkipped = runTally.Skipped,
                    RunsFailed = runTally.Failed,
                    RunFilesAdded = runTally.Files,
                    RunAssertionsAdded = runTally.Assertions,
                    RunStatementsAdded = runTally.Statements,
                    RunEventsAdded = runTally.Events,
                    RunSurrogateKeysAdded = runTally.SurrogateKeys,
                    RunHealthCheckMetricsAdded = runTally.Metrics,
                    SchemaChangesAdded = runTally.SchemaChanges,
                    TypeChangesAdded = runTally.TypeChanges,
                    ObjectsUpserted = lineage.Objects,
                    ObjectColumns = lineage.Columns,
                    LineageEdges = lineage.Edges,
                    LineageEdgesPreserved = lineage.PreservedDerived,
                    FlowDependencies = lineage.FlowDeps,
                    Waves = lineage.Waves,
                    LineageConnected = lineage.Connected,
                    Warnings = [.. warnings, .. scheduleWarnings, .. extensionWarnings],
                };
            }, ct).ConfigureAwait(false);

            // ---- Phase three, once the pass has committed: settle what every repository shares (the objects' order in the
            // estate, the objects this pass superseded), and forget the database objects nothing knows any more. It
            // reads the whole registry, so it runs outside the serializable transaction rather than hold range locks
            // over every object and edge while other repositories sync; each of its statements re-checks what it
            // deletes, so a reference committed meanwhile keeps its object. It reports its own failure as a warning,
            // so the extensions' committed work below runs whatever it found.
            var settled = followUp is null ? synced : await SettleEstateAsync(context, followUp, synced, ct).ConfigureAwait(false);
            var result = report is null ? settled : await ForgetUnknownObjectsAsync(context, report, nowUtc, settled, ct).ConfigureAwait(false);
            return await CommittedAsync(context, repoId, root, nowUtc, result, ct).ConfigureAwait(false);
        }
        finally
        {
            foreach (var run in runs)
            {
                run.Dispose();
            }
        }
    }

    // The retriable serializable-transaction wrapper lives in CatalogTransaction so the run-queue lifecycle shares
    // the exact same execution-strategy + change-tracker-reset semantics as the sync/write-back.

    /// <summary>
    /// Keeps this pass's own extractions in the semantic layer (<see cref="ReportSpecOrigin.Extracted"/>), so a later
    /// pass that cannot run the extractor, or cannot see the <c>.pbix</c>, serves the same reports instead of dropping
    /// them. A kept extraction is removed once its subscriber is no longer declared, or once a pass that could tell
    /// finds the repository no longer declares that report. Uploaded specifications are a person's and are never
    /// touched here. Runs inside the sync's transaction, reading the rows it changes there.
    /// </summary>
    private static async Task ApplyExtractedReportSpecsAsync(
        CatalogDbContext context, Guid repoId, CollectionResult collected, DateTime nowUtc, CancellationToken ct)
    {
        var existing = await context.SemanticReportSpecs.AsTracking()
            .Where(s => s.RepoId == repoId && s.Origin == ReportSpecOrigin.Extracted)
            .ToListAsync(ct).ConfigureAwait(false);
        var subscribers = collected.Subscribers.ToDictionary(s => s.NodeKey, StringComparer.Ordinal);

        var live = new Dictionary<(string Subscriber, string Report), CatalogSemanticReportSpec>();
        foreach (var row in existing)
        {
            var stale = !subscribers.TryGetValue(row.SubscriberKey, out var subscriber)
                || (subscriber.RetainedExtractedReports is { } retained && !retained.Contains(row.ReportFile));
            if (stale || !live.TryAdd((row.SubscriberKey, row.ReportFile), row))
            {
                context.SemanticReportSpecs.Remove(row);
            }
        }

        foreach (var subscriber in collected.Subscribers)
        {
            foreach (var spec in subscriber.ExtractedSpecs)
            {
                var hash = ReportSpecs.Hash(spec.Yaml);
                if (live.TryGetValue((subscriber.NodeKey, spec.ReportFile), out var row)
                    && string.Equals(row.ContentHash, hash, StringComparison.Ordinal))
                {
                    continue;
                }

                // The specification was produced and validated by this pass, so reading it again cannot fail.
                var summary = ReportSpecs.Inspect(spec.Yaml, $"report '{spec.ReportFile}'");
                if (row is null)
                {
                    row = new CatalogSemanticReportSpec
                    {
                        RepoId = repoId,
                        SubscriberKey = subscriber.NodeKey,
                        ReportFile = spec.ReportFile,
                        Origin = ReportSpecOrigin.Extracted,
                        IdentityHash = SemanticReportSpecIdentity.Compute(
                            repoId, subscriber.NodeKey, ReportSpecOrigin.Extracted, spec.ReportFile),
                    };
                    context.SemanticReportSpecs.Add(row);
                }

                row.Spec = spec.Yaml;
                row.ContentHash = hash;
                row.Pages = summary.Pages;
                row.Visuals = summary.Visuals;
                row.Tables = summary.Tables;
                row.Measures = summary.Measures;
                row.UpdatedBy = null;
                row.UpdatedUtc = nowUtc;
            }
        }
    }

    /// <summary>Records the consumption-side fingerprint the stored lineage now reflects, on the repo row
    /// <see cref="UpsertRepoAsync"/> already staged in this transaction.</summary>
    private static void RecordSubscriberInputs(CatalogDbContext context, Guid repoId, string fingerprint)
    {
        var repo = context.Repos.Local.First(r => r.Id == repoId);
        repo.SubscriberInputHash = fingerprint;
    }

    /// <summary>
    /// The folder a recorded run's flow path is relative to, so the pipeline keeps the path the repository sync gives it
    /// rather than moving to the repository's top level until the next sync: the repo's recorded root when the flow lies
    /// inside it, else the root of the repository the flow is checked out in (the nearest folder holding <c>.git</c>, a
    /// folder in a clone or a file in a worktree), else, outside any repository, the flow's own folder.
    /// </summary>
    internal static string RunRecordRoot(string fullFlowPath, string flowFolder, string? recordedRoot)
    {
        if (!string.IsNullOrWhiteSpace(recordedRoot) && IsWithin(fullFlowPath, recordedRoot))
        {
            return Path.GetFullPath(recordedRoot);
        }

        for (var folder = new DirectoryInfo(flowFolder); folder is not null; folder = folder.Parent)
        {
            var git = Path.Combine(folder.FullName, ".git");
            if (Directory.Exists(git) || File.Exists(git))
            {
                return folder.FullName;
            }
        }

        return flowFolder;
    }

    private static bool IsWithin(string path, string folder)
    {
        var root = Path.GetFullPath(folder).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        return Path.GetFullPath(path).StartsWith(root, comparison);
    }

    /// <summary>Records the repository and this pass's sighting of it. Returns whether the catalog already held it: false
    /// for its first sync, whose objects are all new to the catalog without being new to their databases.</summary>
    private static async Task<bool> UpsertRepoAsync(
        CatalogDbContext context, Guid repoId, string repoName, string? remoteUrl, string root, DateTime nowUtc, CancellationToken ct)
    {
        // Tracked explicitly: the control plane's context defaults to no-tracking, and the updates below (and the
        // subscriber fingerprint recorded later in the same transaction) must persist. Read under an update lock, since this
        // transaction goes on to write the row: with a shared one, two syncs each wait for the other to let go of it.
        var repo = await context.Repos
            .FromSql($"SELECT * FROM [catalog].[Repo] WITH (UPDLOCK, FORCESEEK) WHERE [Id] = {repoId}")
            .AsTracking().FirstOrDefaultAsync(ct).ConfigureAwait(false);
        if (repo is null)
        {
            context.Repos.Add(new CatalogRepo
            {
                Id = repoId,
                Name = repoName,
                RemoteUrl = NullIfBlank(remoteUrl),
                RootPath = root,
                FirstSeenUtc = nowUtc,
                LastSyncUtc = nowUtc,
            });
            return false;
        }

        repo.Name = repoName;
        repo.RemoteUrl = NullIfBlank(remoteUrl) ?? repo.RemoteUrl;
        repo.RootPath = root;
        repo.LastSyncUtc = nowUtc;
        return true;
    }

    /// <summary>
    /// Phase-one preparation of this repo's pipeline projections: reads and parses each present flow document
    /// exactly once, producing everything the reconciliation transaction stages (the redacted YAML, its hash,
    /// the definition JSON, the parsed document for the declared-column projection) plus the validated schedule
    /// mirror entries. File IO and pure computation only; nothing here touches the database.
    /// </summary>
    private (List<PreparedPipeline> Pipelines, HashSet<Guid> PresentIds, List<PreparedSchedule> Schedules, bool AnyUnreadable) PreparePipelines(
        string root, Guid repoId, IReadOnlyList<CollectedFlow> flows, IReadOnlyList<CollectedSchedule> collectedSchedules,
        DateTime nowUtc, List<string> warnings, CancellationToken ct)
    {
        var pipelines = new List<PreparedPipeline>();
        var present = new HashSet<Guid>();
        var anyUnreadable = false;

        foreach (var flow in flows)
        {
            ct.ThrowIfCancellationRequested();
            var id = CatalogIdentity.Pipeline(repoId, flow.Node.Name);
            if (!present.Add(id))
            {
                continue; // a duplicate flow name (already warned by the estate scan); the first wins.
            }

            var fullPath = Path.GetFullPath(Path.Combine(root, flow.Node.File));
            var rawYaml = ReadYaml(fullPath, flow.Node.File, warnings);
            if (rawYaml is null)
            {
                // The file vanished or was unreadable since the estate scan: leave any existing row untouched (it
                // stays in 'present' so it is not deactivated) rather than overwriting it with empty content.
                anyUnreadable = true;
                continue;
            }

            if (SecretHygiene.LooksLikeEmbeddedSecret(rawYaml))
            {
                warnings.Add($"'{flow.Node.Name}' ({flow.Node.File}) appears to embed a credential; it is redacted in the catalog, but secrets must be ${{env:...}}/${{keyvault:...}} references in the YAML, not literals.");
            }

            // Redact before anything is stored or hashed, so no credential ever rests in the catalog and change
            // detection runs on the safe form. Clean reference-only YAML passes through unchanged.
            var yaml = SecretHygiene.RedactedMessage(rawYaml);

            // ONE parse serves both the queryable definition JSON and the declared-column projection. A document
            // that fails to parse still lands as a pipeline row (the YAML text is the source of truth), just
            // without those enrichments; that is never a reason to fail the sync.
            FlowDocument? document = null;
            var definitionJson = string.Empty;
            try
            {
                document = _documents.Parse(rawYaml, fullPath);
                definitionJson = SerializeDefinition(document, fullPath, warnings);
            }
            catch (SqlFlow.Core.SqlFlowException ex)
            {
                // FlowValidationException derives from SqlFlowException, so a malformed document is caught here too.
                warnings.Add($"'{fullPath}' could not be parsed for the catalog definition ({SecretHygiene.RedactedMessage(ex)}); stored without it.");
            }

            var hash = PipelineContentHash(yaml, document, fullPath, warnings);

            pipelines.Add(new PreparedPipeline
            {
                Flow = flow,
                Id = id,
                Yaml = yaml,
                ContentHash = hash,
                DefinitionJson = definitionJson,
                Document = document,
            });
        }

        // Mirror git-declared schedules. A schedule is defined once by NAME (a schedules.yaml entry, or an inline
        // block on a flow) and flows JOIN it by name; the estate scan has already resolved both shapes, and every
        // reference, into a named schedule with its member set. Validated here (pure); the staging into the schedule
        // and member tables happens inside the sync's transaction.
        var presentNames = flows.Select(f => f.Node.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var schedules = new List<PreparedSchedule>();
        foreach (var schedule in collectedSchedules)
        {
            var spec = schedule.Spec;
            // A CHAINED schedule is driven by its parent's completion, not by the clock, so it carries neither a cron
            // nor an interval. The clock validation demands exactly one of those, so applying it to a chained schedule
            // would reject every one of them and silently drop it from the catalog: registered nowhere, invisible in
            // the GUI, and impossible to run by hand. Only clock-driven schedules are validated here.
            if (!spec.IsChained
                && !ScheduleClock.TryValidate(spec.Cron, spec.IntervalSeconds, spec.Timezone, out var scheduleError))
            {
                warnings.Add($"schedule '{schedule.Name}' ({schedule.Origin}) is invalid: {scheduleError}");
                continue;
            }

            // A member the selection excluded from this sync has no pipeline row to enqueue, so it is not stored as a
            // member. The expansion would skip it anyway (it joins only active pipelines), and leaving it out keeps
            // the stored member set an honest answer to "what does this fire run".
            var members = schedule.Members.Where(presentNames.Contains).ToList();
            // A cron with no next occurrence (a date that never comes, such as 31 February) keeps no next fire, so the
            // schedule stays parked: it never fires on its own, while a run-now still fires it. Arming it at the sync
            // time instead would make every sync fire it once, and set off every schedule chained behind it.
            var nextFire = ScheduleClock.NextFire(spec.Cron, spec.IntervalSeconds, spec.Timezone, nowUtc);
            schedules.Add(new PreparedSchedule(
                schedule.Name, members, spec, nextFire,
                new ScheduleDefinitionSource(schedule.OriginFile, schedule.OriginFlow, schedule.LibraryYaml)));
        }

        return (pipelines, present, schedules, anyUnreadable);
    }

    /// <summary>
    /// Leaves out every git schedule whose name an API-created schedule of the same repo already holds, matched
    /// case-insensitively as names are everywhere else, with a warning naming both. A repo holds one schedule per name
    /// (a unique index covers both sources), the API refuses a name git already uses, and a sync never touches an API
    /// schedule, so the git one is the one that cannot land; staging it anyway would fail the whole sync on the index.
    /// Read inside the sync's transaction under the repo's schedule-name lock
    /// (<see cref="ScheduleStore.LockScheduleNamesAsync"/>), so no API create can take a name between this read and
    /// the sync's write of it.
    /// </summary>
    private static async Task<List<PreparedSchedule>> DropSchedulesNamedByApiAsync(
        CatalogDbContext context, Guid repoId, List<PreparedSchedule> schedules, List<string> warnings, CancellationToken ct)
    {
        if (schedules.Count == 0)
        {
            return schedules;
        }

        var apiSchedules = await context.Schedules.AsNoTracking()
            .Where(s => s.RepoId == repoId && s.Source == "api")
            .Select(s => new { s.Id, s.Name })
            .ToListAsync(ct).ConfigureAwait(false);
        if (apiSchedules.Count == 0)
        {
            return schedules;
        }

        var apiByName = apiSchedules
            .GroupBy(s => s.Name, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
        var kept = new List<PreparedSchedule>(schedules.Count);
        foreach (var schedule in schedules)
        {
            if (apiByName.TryGetValue(schedule.Name, out var api))
            {
                var origin = schedule.Definition.Flow is { } flow
                    ? $"'{flow}' ({schedule.Definition.Path})"
                    : schedule.Definition.Path;
                warnings.Add(
                    $"schedule '{schedule.Name}' ({origin}) is not synced: the repo already has an API-created schedule " +
                    $"named '{api.Name}' (id {api.Id}), and a repo holds one schedule per name. Rename the one in git, or " +
                    "delete the API schedule, and sync again.");
                continue;
            }

            kept.Add(schedule);
        }

        return kept;
    }

    /// <summary>
    /// Lets every extension do its work for the repository now that the sync's transaction has committed
    /// (<see cref="ICatalogSyncExtension.CommittedAsync"/>), and joins what they report to the result's warnings.
    /// </summary>
    private async Task<CatalogSyncResult> CommittedAsync(
        CatalogDbContext context, Guid repoId, string root, DateTime nowUtc, CatalogSyncResult result, CancellationToken ct)
    {
        var committedWarnings = new List<string>();
        foreach (var extension in _extensions)
        {
            await extension.CommittedAsync(context, repoId, root, nowUtc, committedWarnings, ct).ConfigureAwait(false);
        }

        return committedWarnings.Count == 0 ? result : result with { Warnings = [.. result.Warnings, .. committedWarnings] };
    }

    /// <summary>Whether any extension reports that a document it owns changed in a way the lineage of the flows depends
    /// on (a companion document a registered flow reads while describing its lineage). Asked only when nothing else
    /// already requires a recompute.</summary>
    private async Task<bool> ExtensionLineageInputsChangedAsync(
        CatalogDbContext context, Guid repoId, string root, CancellationToken ct)
    {
        foreach (var extension in _extensions)
        {
            if (await extension.LineageInputsChangedAsync(context, repoId, root, ct).ConfigureAwait(false))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>Whether the declared tier's lineage inputs differ from what the stored catalog reflects: any
    /// pipeline added, removed, or with changed content since the stored state. Doubt (a file unreadable during
    /// this pass, a stored hash that is blank) counts as changed, so the caller recomputes.</summary>
    private static bool LineageInputsChanged(
        IReadOnlyList<PreparedPipeline> pipelines, bool anyUnreadable, IReadOnlyDictionary<Guid, string> storedActiveHashes)
    {
        if (anyUnreadable || pipelines.Count != storedActiveHashes.Count)
        {
            return true; // uncertain state, or a pipeline was added/removed/deactivated/reactivated.
        }

        foreach (var pipeline in pipelines)
        {
            if (!storedActiveHashes.TryGetValue(pipeline.Id, out var storedHash)
                || string.IsNullOrEmpty(storedHash)
                || !string.Equals(storedHash, pipeline.ContentHash, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>Reconciles this repo's pipeline rows, git-declared schedules, and declared pipeline-column rows
    /// from the phase-one preparation. Runs inside the sync's transaction and performs only database work.</summary>
    private static async Task<(int Added, int Updated, int Unchanged, int Deactivated, int Deleted)> ApplyPipelinesAsync(
        CatalogDbContext context, Guid repoId, DateTime nowUtc,
        IReadOnlyList<PreparedPipeline> pipelines, IReadOnlySet<Guid> presentIds,
        IReadOnlyList<PreparedSchedule> schedules, IReadOnlySet<string>? excludedFlowPaths, IReadOnlySet<string> brokenPaths,
        CancellationToken ct)
    {
        // Only this repo's pipelines: another repo's flows in the same catalog must not be touched by this sync.
        // AsTracking so the update/deactivate mutations below persist even when the host's context defaults to
        // NoTracking (the control plane pools its context that way); on a tracking context this is a no-op.
        // A seek, and an update lock: the transaction is serializable, so a scan would lock every repo's pipelines against
        // the insert of a sync that runs beside this one, and a shared lock would let two syncs each wait for the other's.
        var existing = await context.Pipelines
            .FromSql($"SELECT * FROM [catalog].[Pipeline] WITH (UPDLOCK, FORCESEEK) WHERE [RepoId] = {repoId}")
            .AsTracking().ToDictionaryAsync(p => p.Id, ct).ConfigureAwait(false);
        var added = 0;
        var updated = 0;
        var unchanged = 0;

        foreach (var prepared in pipelines)
        {
            ct.ThrowIfCancellationRequested();
            if (existing.TryGetValue(prepared.Id, out var row) && string.Equals(row.ContentHash, prepared.ContentHash, StringComparison.Ordinal))
            {
                // Unchanged content (derived fields cannot have changed either): re-affirm presence only.
                row.Active = true;
                row.LastSeenUtc = nowUtc;
                row.RelativePath = Normalize(prepared.Flow.Node.File);
                unchanged++;
                continue;
            }

            var flow = prepared.Flow;
            var projected = CatalogProjection.Pipeline(
                repoId, flow.Node.Name, flow.Node.Kind, flow.Node.Batch, Normalize(flow.Node.File),
                flow.SourceServerRef, flow.TargetServerRef, prepared.ContentHash, prepared.Yaml, prepared.DefinitionJson, nowUtc,
                flow.Node.Mode, flow.Node.Lifecycle);

            if (row is not null)
            {
                row.Name = projected.Name;
                row.Kind = projected.Kind;
                row.Batch = projected.Batch;
                row.RelativePath = projected.RelativePath;
                row.ExecutionMode = projected.ExecutionMode;
                row.Lifecycle = projected.Lifecycle;
                row.SourceServer = projected.SourceServer;
                row.TargetServer = projected.TargetServer;
                row.ContentHash = projected.ContentHash;
                row.Yaml = projected.Yaml;
                row.DefinitionJson = projected.DefinitionJson;
                row.Active = true;
                row.LastSeenUtc = nowUtc;
                if (YamlDocumentLoader.NeverRunReason(projected.Kind) is not null)
                {
                    // A lineage description and a report are in no wave. A document rewritten as one keeps nothing of
                    // the place the flow it replaced had in the plan, which nothing else would reset: a wave is stamped
                    // only on the flows the plan holds.
                    row.Wave = -1;
                }

                updated++;
            }
            else
            {
                context.Pipelines.Add(projected);
                added++;
            }
        }

        // A flow excluded from a selection-scoped sync is still in the repo, so it is deactivated and reactivates
        // when it is re-included. A flow that has genuinely left the repo is deleted, so it stops appearing in the
        // catalog instead of piling up as an inactive tombstone across renames. Its run history is KEPT (each run
        // carries the flow name, so the traces stand on their own), but its schedule is removed so nothing fires for
        // a flow that is gone. Lineage edges/objects/dependencies are repo-scoped and rebuilt later in this pass.
        // A flow whose file is still in the repo but does not load is held: its row is left exactly as the last sync
        // recorded it (neither refreshed nor removed), and so are its memberships below.
        var deactivated = 0;
        var removedIds = new List<Guid>();
        var heldIds = new HashSet<Guid>();
        foreach (var (id, row) in existing)
        {
            if (presentIds.Contains(id))
            {
                continue;
            }

            if (excludedFlowPaths is { Count: > 0 } && excludedFlowPaths.Contains(row.RelativePath))
            {
                if (row.Active)
                {
                    row.Active = false;
                    deactivated++;
                }
            }
            else if (brokenPaths.Contains(row.RelativePath))
            {
                heldIds.Add(id);
            }
            else
            {
                removedIds.Add(id);
            }
        }

        // The schedules a held flow had joined keep it as a member: git cannot say this pass what the flow joins, so
        // what the last sync recorded stands.
        var heldMemberships = new List<(Guid ScheduleId, string FlowName)>();
        if (heldIds.Count > 0)
        {
            var heldList = heldIds.ToList();
            heldMemberships.AddRange((await context.ScheduleMembers.AsNoTracking()
                    .Where(m => heldList.Contains(m.PipelineId))
                    .Select(m => new { m.ScheduleId, m.FlowName })
                    .ToListAsync(ct).ConfigureAwait(false))
                .Select(m => (m.ScheduleId, m.FlowName)));
        }

        var deleted = removedIds.Count;
        if (deleted > 0)
        {
            // A pipeline that left the estate takes its memberships with it, so no schedule tries to enqueue a flow
            // that no longer exists. The schedule itself survives: it belongs to a name, not to any one flow.
            await context.ScheduleMembers.Where(m => removedIds.Contains(m.PipelineId)).ExecuteDeleteAsync(ct).ConfigureAwait(false);
            context.Pipelines.RemoveRange(removedIds.Select(id => existing[id]));
        }

        // Stage the validated yaml schedule mirror, each schedule with the member set git says joined it: an
        // operator's API pause is preserved and API-created schedules are never touched; a schedule that left git is
        // removed with its memberships. Staged on this context so the changes commit inside the sync's own
        // transaction (the store's transaction-free variants).
        var scheduleKeep = new HashSet<Guid>();
        foreach (var schedule in schedules)
        {
            var yamlId = CatalogIdentity.YamlSchedule(repoId, schedule.Name);
            var members = schedule.Members
                .Concat(heldMemberships.Where(m => m.ScheduleId == yamlId).Select(m => m.FlowName))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
            var scheduleId = await ScheduleStore.StageYamlUpsertAsync(
                context, repoId, schedule.Name, members, schedule.Spec.Cron, schedule.Spec.IntervalSeconds,
                schedule.Spec.Timezone, schedule.Spec.Enabled, schedule.Spec.Catchup, schedule.Spec.MaxConcurrency,
                schedule.NextFireUtc, nowUtc, schedule.Definition, schedule.Spec.After,
                schedule.Spec.ParentFreshnessHours, schedule.Spec.Operation, schedule.Spec.Values, ct).ConfigureAwait(false);
            scheduleKeep.Add(scheduleId);
        }

        // A schedule a held flow declares inline cannot be read from it this pass, so it is kept, with its members, as
        // the last sync recorded it rather than removed as though git had dropped it.
        if (brokenPaths.Count > 0)
        {
            var brokenList = brokenPaths.ToList();
            scheduleKeep.UnionWith(await context.Schedules.AsNoTracking()
                .Where(s => s.RepoId == repoId && s.Source == "yaml" && s.DefinitionPath != null
                            && brokenList.Contains(s.DefinitionPath))
                .Select(s => s.Id)
                .ToListAsync(ct).ConfigureAwait(false));
        }

        await ScheduleStore.StageRemoveYamlSchedulesNotInAsync(context, repoId, scheduleKeep, ct).ConfigureAwait(false);

        // Replace this repo's declared pipeline-column rows from the authored YAML transforms of every present
        // flow (the source of truth for "which transforms are set"). Rebuilt wholesale for this repo so a removed
        // or edited transform does not linger; detected rows (from runs) are a different kind and are left
        // untouched. The rows project from the documents parsed in phase one, fresh per attempt.
        // It locks no more than DeleteOwnAsync does, and for its reason.
        await context.Database.ExecuteSqlAsync(
            $"""
             DELETE c FROM [catalog].[PipelineColumn] AS c WITH (READCOMMITTEDLOCK, FORCESEEK)
             WHERE c.[RepoId] = {repoId} AND c.[Kind] = {PipelineColumnKinds.Declared}
             """,
            ct).ConfigureAwait(false);
        foreach (var prepared in pipelines)
        {
            foreach (var column in ProjectDeclaredColumns(prepared.Document, prepared.Flow.Node.Kind, repoId, prepared.Id))
            {
                context.PipelineColumns.Add(column);
            }
        }

        return (added, updated, unchanged, deactivated, deleted);
    }

    /// <summary>Projects a flow document's authored transform policy into declared column rows. File and
    /// relational (ing) flows carry the shared transform block; any other kind, or a document that failed to
    /// parse (null), contributes none (the pipeline projection already warned about a parse failure; declared
    /// columns are an enrichment, never a reason to fail the sync). The pipeline's kind gates the projection:
    /// the transform belongs to the load, so a derived hc pipeline sharing the ing document gets no columns.</summary>
    private static IReadOnlyList<CatalogPipelineColumn> ProjectDeclaredColumns(
        FlowDocument? document, string pipelineKind, Guid repoId, Guid pipelineId)
    {
        var policy = document switch
        {
            FileFlowDocument file => file.Flow.Inference,
            IngestionFlowDocument ing when !string.Equals(pipelineKind, "hc", StringComparison.OrdinalIgnoreCase)
                => ing.Document.Flow.Transform,
            _ => null,
        };

        return policy is { Columns.Count: > 0 }
            ? CatalogProjection.PipelineColumnsDeclared(repoId, pipelineId, policy)
            : [];
    }

    /// <summary>Phase-one scan of the estate's run artifacts: parses each <c>run.json</c> once and keeps ONLY the
    /// runs the catalog does not already know, so nothing is read or parsed twice per pass. Known and duplicate
    /// runs count as skipped; unreadable, malformed, or over-limit artifacts as failed. A run of a kind
    /// <paramref name="recordsResult"/> names keeps its result object on the row (<see cref="RecordsResult"/>). The
    /// caller owns disposing the returned documents once the write phase is done with them.</summary>
    private static async Task<(List<PreparedRun> Runs, int Skipped, int Failed)> PrepareRunsAsync(
        string root, Guid repoId, HashSet<Guid> knownRunIds, Func<string, bool> recordsResult, List<string> warnings, CancellationToken ct)
    {
        var prepared = new List<PreparedRun>();
        var seen = new HashSet<Guid>();
        var skipped = 0;
        var failed = 0;

        foreach (var file in EnumerateRunArtifacts(root))
        {
            ct.ThrowIfCancellationRequested();
            JsonDocument? document = null;
            try
            {
                var length = new FileInfo(file).Length;
                if (length > MaxRunJsonBytes)
                {
                    warnings.Add($"run artifact '{file}' is {length} bytes, over the {MaxRunJsonBytes}-byte limit; skipped.");
                    failed++;
                    continue;
                }

                document = JsonDocument.Parse(await File.ReadAllTextAsync(file, ct).ConfigureAwait(false));
                var run = CatalogProjection.RunFromJson(document.RootElement, repoId);
                if (run is null)
                {
                    warnings.Add($"run artifact '{file}' is missing required fields; skipped.");
                    failed++;
                    continue;
                }

                if (knownRunIds.Contains(run.RunId) || !seen.Add(run.RunId))
                {
                    skipped++; // immutable and already recorded (or seen earlier this pass).
                    continue;
                }

                run.ResultJson = recordsResult(run.FlowKind) ? CatalogProjection.RunResultJson(document.RootElement) : null;
                prepared.Add(new PreparedRun(run, document));
                document = null; // ownership handed to the prepared list.
            }
            catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
            {
                warnings.Add($"run artifact '{file}' could not be read ({SecretHygiene.RedactedMessage(ex)}); skipped.");
                failed++;
            }
            finally
            {
                document?.Dispose();
            }
        }

        return (prepared, skipped, failed);
    }

    /// <summary>Inserts the phase-one runs and their drill-down detail, and applies the newest detected
    /// transform-view projection per pipeline. Runs inside the sync's transaction. <paramref name="report"/> is the
    /// lineage this pass computed (null when it computed none): what it says each pipeline writes keys the runs' type
    /// changes beside the catalog's stored lineage, so a run synced with its pipeline's first lineage is keyed as the
    /// object it changed.</summary>
    private static async Task<RunSyncTally> ApplyRunsAsync(
        CatalogDbContext context, Guid repoId, IReadOnlyList<PreparedRun> runs, int skippedInScan, int failedInScan,
        LineageReport? report, DateTime nowUtc, CancellationToken ct)
    {
        var skipped = skippedInScan;
        var added = 0;
        var files = 0;
        var assertions = 0;
        var statements = 0;
        var events = 0;
        var surrogateKeys = 0;
        var metrics = 0;
        var schemaChanges = 0;
        var typeChanges = 0;
        var writtenByPipeline = WrittenByPipeline(report, repoId);

        // The pre-transaction scan already dropped every run the catalog knew then; re-verify the survivors
        // INSIDE the transaction (in bounded chunks) so a run another node recorded in the meantime is skipped,
        // keeping the insert idempotent under concurrency.
        var alreadyKnown = (await SelectByKeysAsync(
                runs.Select(r => r.Run.RunId).ToList(),
                chunk => context.Runs.Where(r => chunk.Contains(r.RunId)).Select(r => r.RunId).ToListAsync(ct))
            .ConfigureAwait(false)).ToHashSet();

        // The newest transform-view projection seen per pipeline this pass: the detected pipeline columns are a
        // "latest run wins" snapshot, so only the most recent run's view columns are applied after the loop.
        var detectedCandidates = new Dictionary<Guid, (DateTime WrittenUtc, IReadOnlyList<CatalogPipelineColumn> Rows)>();

        foreach (var prepared in runs)
        {
            ct.ThrowIfCancellationRequested();
            if (alreadyKnown.Contains(prepared.Run.RunId))
            {
                skipped++; // recorded by a concurrent sync/write-back since the scan; a run is immutable.
                continue;
            }

            // A run is immutable, so its drill-down detail is inserted exactly once, with the run itself.
            context.Runs.Add(prepared.Run);
            added++;
            var detail = await AddRunDetailAsync(
                    context, prepared.Document.RootElement, prepared.Run,
                    written: writtenByPipeline.GetValueOrDefault(prepared.Run.PipelineId), ct: ct)
                .ConfigureAwait(false);

            // A registration run's objects: this sync's own lineage pass owns the repo's edges, so only the objects
            // and their dictionary are recorded here.
            await ApplySchemaRegistrationAsync(
                    context, prepared.Document.RootElement, repoId, prepared.Run.RunId, prepared.Run.PipelineId, replaceEdges: false,
                    nowUtc, ct)
                .ConfigureAwait(false);
            files += detail.Files;
            assertions += detail.Assertions;
            statements += detail.Statements;
            events += detail.Events;
            surrogateKeys += detail.SurrogateKeys;
            metrics += detail.Metrics;
            schemaChanges += detail.SchemaChanges;
            typeChanges += detail.TypeChanges;

            var detected = CatalogProjection.PipelineColumnsDetected(prepared.Document.RootElement, repoId, prepared.Run.PipelineId);
            if (detected.Count > 0
                && (!detectedCandidates.TryGetValue(prepared.Run.PipelineId, out var current) || prepared.Run.WrittenUtc > current.WrittenUtc))
            {
                detectedCandidates[prepared.Run.PipelineId] = (prepared.Run.WrittenUtc, detected);
            }
        }

        // Apply the newest detected view projection per pipeline, but never over a run the catalog already knows
        // that is newer than this pass's candidate (an old artifact synced late must not regress the snapshot).
        foreach (var (pipelineId, candidate) in detectedCandidates)
        {
            var newerKnown = await context.Runs
                .AnyAsync(r => r.PipelineId == pipelineId && r.WrittenUtc > candidate.WrittenUtc, ct).ConfigureAwait(false);
            if (newerKnown)
            {
                continue;
            }

            await context.PipelineColumns
                .Where(c => c.PipelineId == pipelineId && c.Kind == PipelineColumnKinds.Detected)
                .ExecuteDeleteAsync(ct).ConfigureAwait(false);
            foreach (var row in candidate.Rows)
            {
                context.PipelineColumns.Add(row);
            }
        }

        return new RunSyncTally(
            added, skipped, failedInScan, files, assertions, statements, events, surrogateKeys, metrics, schemaChanges,
            typeChanges);
    }

    /// <summary>Adds the immutable drill-down detail of one run (files, assertions, generated SQL, canonical
    /// events, surrogate keys, health-check metrics, schema differences, and the changes to existing columns' types)
    /// projected from its run.json root. Shared by the full estate sync, the per-run write-back and the run queue's
    /// completion, so the detail projection is wired in exactly one place.</summary>
    /// <param name="context">The catalog context the detail rows are added to.</param>
    /// <param name="root">The run.json root element the detail is projected from.</param>
    /// <param name="run">The run the detail belongs to, with its outcome already projected: its id, repo and pipeline
    /// key every row, and its end and who asked for it date and attribute its type changes.</param>
    /// <param name="existingMaxEventOrdinal">The highest event ordinal already present as a live-streamed row (the
    /// node writes canonical events into the catalog as the run executes). Events at or below it are skipped so
    /// only the missing tail is appended, leaving the live rows - and the stable ids the trace stream already
    /// delivered - untouched. 0 for the CLI and full-sync paths, which have no live rows, so the whole event
    /// timeline is inserted.</param>
    /// <param name="existingMaxStatementOrdinal">The same for the generated-SQL stream: the highest statement
    /// ordinal already present as a live-streamed row, so only the missing tail is appended.</param>
    /// <param name="written">What the lineage a full sync computed in this pass says the run's pipeline writes or creates,
    /// read beside the catalog's stored lineage to key the run's type changes; null on the paths that compute no lineage.</param>
    /// <param name="ct">Cancels the reads and writes the type changes need.</param>
    internal static async Task<RunDetailTally> AddRunDetailAsync(
        CatalogDbContext context, JsonElement root, CatalogRun run,
        int existingMaxEventOrdinal = 0, int existingMaxStatementOrdinal = 0,
        IReadOnlyList<CatalogProjection.WrittenObject>? written = null, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(run);
        var runId = run.RunId;
        var repoId = run.RepoId ?? Guid.Empty;
        var pipelineId = run.PipelineId;
        var files = 0;
        var assertions = 0;
        var statements = 0;
        var events = 0;
        var surrogateKeys = 0;
        var metrics = 0;
        var schemaChanges = 0;

        foreach (var runFile in CatalogProjection.RunFiles(root, runId, repoId))
        {
            context.RunFiles.Add(runFile);
            files++;
        }

        foreach (var assertion in CatalogProjection.RunAssertions(root, runId, repoId))
        {
            context.RunAssertions.Add(assertion);
            assertions++;
        }

        foreach (var statement in CatalogProjection.RunStatements(root, runId, repoId))
        {
            if (statement.Ordinal <= existingMaxStatementOrdinal)
            {
                continue; // already written live under a stable id; do not re-issue it
            }

            context.RunStatements.Add(statement);
            statements++;
        }

        foreach (var runEvent in CatalogProjection.RunEvents(root, runId, repoId))
        {
            if (runEvent.Ordinal <= existingMaxEventOrdinal)
            {
                continue; // already written live under a stable id; do not re-issue it
            }

            context.RunEvents.Add(runEvent);
            events++;
        }

        foreach (var surrogateKey in CatalogProjection.RunSurrogateKeys(root, runId, repoId))
        {
            context.RunSurrogateKeys.Add(surrogateKey);
            surrogateKeys++;
        }

        foreach (var metric in CatalogProjection.RunHealthCheckMetrics(root, runId, repoId))
        {
            context.RunHealthCheckMetrics.Add(metric);
            metrics++;
        }

        // A source-control run's differences: the schema history of the managed estate, written by the same
        // one-run-one-insert path as every other drill-down so the CLI, the full sync, and the live queue all
        // record it identically. Non-scm runs project nothing here.
        foreach (var change in CatalogProjection.SchemaChanges(root, runId, repoId, pipelineId))
        {
            context.SchemaChanges.Add(change);
            schemaChanges++;
        }

        var typeChanges = await AddTypeChangesAsync(context, root, run, repoId, written ?? [], ct).ConfigureAwait(false);
        return new RunDetailTally(files, assertions, statements, events, surrogateKeys, metrics, schemaChanges, typeChanges);
    }

    /// <summary>
    /// Records the changes to existing columns' types a run reported (<see cref="CatalogProjection.TypeChanges"/>), one
    /// row each, and makes the catalog's column dictionary follow the ones the run made. Each reported table is keyed as
    /// the catalog keys the object (<see cref="CatalogProjection.TypeChangeObjectKey"/>), from the objects the run's
    /// pipeline writes or creates and the pipeline's target server. Rows a projection of the same run already wrote are
    /// replaced, so projecting a run twice never doubles its history. A change applied to a target column (made by this
    /// run, or a rewrite an earlier run started and this one finished) sets that column's type in
    /// <see cref="CatalogObjectColumn"/>, unless the catalog records a later change of the same column made by another
    /// run, so a run recorded late never moves a column back. Returns how many rows were written.
    /// </summary>
    private static async Task<int> AddTypeChangesAsync(
        CatalogDbContext context, JsonElement root, CatalogRun run, Guid repoId,
        IReadOnlyList<CatalogProjection.WrittenObject> computed, CancellationToken ct)
    {
        var tables = CatalogProjection.TypeChangeTables(root);
        if (tables.Count == 0)
        {
            return 0;
        }

        // What the catalog knows of the run's pipeline: the server its statements run against, and the objects it writes
        // or creates, as the stored lineage holds them and as this pass's lineage computed them (where the two key one
        // object apart, the database-qualified key an earlier sync settled it under is the one taken). A pipeline this
        // pass added is found in the change tracker; one recorded earlier is read.
        var pipelineId = run.PipelineId;
        var targetServer = (await context.Pipelines.FindAsync([pipelineId], ct).ConfigureAwait(false))?.TargetServer;
        var writes = nameof(LineageRelation.Writes);
        var creates = nameof(LineageRelation.Creates);
        var written = (await (
                    from edge in context.LineageEdges.AsNoTracking()
                    where edge.PipelineId == pipelineId && (edge.Relation == writes || edge.Relation == creates)
                    join item in context.Objects.AsNoTracking() on edge.ObjectKey equals item.Key
                    select new { item.Key, item.Database, item.Schema, item.Name })
                .Distinct()
                .ToListAsync(ct).ConfigureAwait(false))
            .Select(o => new CatalogProjection.WrittenObject(o.Key, o.Database, o.Schema, o.Name))
            .Concat(computed)
            .ToList();
        var keys = tables.ToDictionary(
            table => table,
            table => CatalogProjection.TypeChangeObjectKey(table, targetServer, written),
            StringComparer.Ordinal);

        var occurredUtc = run.EndUtc ?? run.WrittenUtc;
        var rows = CatalogProjection.TypeChanges(
            root, run.RunId, repoId, pipelineId, occurredUtc, run.RequestedBy, table => keys[table]);

        var runId = run.RunId;
        await context.ColumnTypeChanges.Where(c => c.RunId == runId).ExecuteDeleteAsync(ct).ConfigureAwait(false);
        foreach (var row in rows)
        {
            context.ColumnTypeChanges.Add(row);
        }

        var applied = rows
            .Where(r => r.Layer == Core.Model.TypeChangeReport.TargetLayer
                        && (r.Status == nameof(Core.Model.TypeChangeStatus.Applied) || r.Status == nameof(Core.Model.TypeChangeStatus.Resumed)))
            .ToList();
        foreach (var change in applied)
        {
            if (await LaterChangeRecordedAsync(context, change, ct).ConfigureAwait(false))
            {
                continue;
            }

            var objectKey = change.ObjectKey;
            var column = change.ColumnName;
            var toType = change.ToType;
            await context.ObjectColumns
                .Where(c => c.ObjectKey == objectKey && c.Name == column)
                .ExecuteUpdateAsync(s => s.SetProperty(c => c.DataType, toType), ct)
                .ConfigureAwait(false);
        }

        return rows.Count;
    }

    /// <summary>What a lineage report says each pipeline of <paramref name="repoId"/> writes or creates, with each
    /// object's identity, by pipeline; empty without a report.</summary>
    private static Dictionary<Guid, IReadOnlyList<CatalogProjection.WrittenObject>> WrittenByPipeline(
        LineageReport? report, Guid repoId)
    {
        if (report is null)
        {
            return [];
        }

        var objects = report.Objects
            .GroupBy(o => o.Key, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
        return report.Edges
            .Where(e => e.Relation is LineageRelation.Writes or LineageRelation.Creates && e.Flow is not null)
            .Select(e => (PipelineId: CatalogIdentity.Pipeline(repoId, e.Flow!), Node: objects.GetValueOrDefault(e.ObjectKey)))
            .Where(x => x.Node is not null)
            .GroupBy(x => x.PipelineId)
            .ToDictionary(
                g => g.Key,
                g => (IReadOnlyList<CatalogProjection.WrittenObject>)g
                    .Select(x => new CatalogProjection.WrittenObject(x.Node!.Key, x.Node.Database, x.Node.Schema, x.Node.Name))
                    .Distinct()
                    .ToList());
    }

    /// <summary>Whether the catalog records a change of the same column made by another run after
    /// <paramref name="change"/>: one already stored, or one this pass added and has not saved yet.</summary>
    private static async Task<bool> LaterChangeRecordedAsync(
        CatalogDbContext context, CatalogColumnTypeChange change, CancellationToken ct)
    {
        static bool Made(string status)
            => status == nameof(Core.Model.TypeChangeStatus.Applied) || status == nameof(Core.Model.TypeChangeStatus.Resumed);

        if (context.ColumnTypeChanges.Local.Any(c => c.RunId != change.RunId && c.OccurredUtc > change.OccurredUtc
                && Made(c.Status) && c.Layer == Core.Model.TypeChangeReport.TargetLayer
                && string.Equals(c.ObjectKey, change.ObjectKey, StringComparison.Ordinal)
                && string.Equals(c.ColumnName, change.ColumnName, StringComparison.OrdinalIgnoreCase)))
        {
            return true;
        }

        var applied = nameof(Core.Model.TypeChangeStatus.Applied);
        var resumed = nameof(Core.Model.TypeChangeStatus.Resumed);
        var target = Core.Model.TypeChangeReport.TargetLayer;
        var objectKey = change.ObjectKey;
        var column = change.ColumnName;
        var runId = change.RunId;
        var occurredUtc = change.OccurredUtc;
        return await context.ColumnTypeChanges.AsNoTracking()
            .AnyAsync(c => c.ObjectKey == objectKey && c.ColumnName == column && c.OccurredUtc > occurredUtc
                           && c.RunId != runId && c.Layer == target && (c.Status == applied || c.Status == resumed), ct)
            .ConfigureAwait(false);
    }

    /// <summary>The serializer shape of a schema registration run's <c>result</c> (camelCase, enums as names).</summary>
    private static readonly JsonSerializerOptions RegistrationJson = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Converters = { new JsonStringEnumConverter() },
    };

    /// <summary>
    /// Records what a successful schema registration run (flowType: sch) read: its tables and views go into the
    /// global object registry and data dictionary through the same write a lineage sync uses, and, when
    /// <paramref name="replaceEdges"/>, the run's pipeline's <c>Registers</c> edges are replaced by the objects it
    /// registered now. The full sync passes false because its own lineage pass owns the repo's edges. The columns it read
    /// that differ from the ones the catalog held are recorded as schema changes of run <paramref name="runId"/>; an
    /// object it registers for the first time is recorded as added only when its flow had registered before. Returns
    /// whether the registered set changed, which is what makes subscriber links worth recomputing. Any other run, a
    /// failed registration, or a dry run records nothing.
    /// </summary>
    internal static async Task<bool> ApplySchemaRegistrationAsync(
        CatalogDbContext context, JsonElement root, Guid repoId, Guid runId, Guid? pipelineId, bool replaceEdges,
        DateTime nowUtc, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(context);
        if (!root.TryGetProperty("flowKind", out var kind) || kind.ValueKind != JsonValueKind.String
            || !string.Equals(kind.GetString(), "sch", StringComparison.Ordinal)
            || !root.TryGetProperty("result", out var resultElement) || resultElement.ValueKind != JsonValueKind.Object)
        {
            return false;
        }

        var result = resultElement.Deserialize<Core.SchemaRegistration.SchemaRegistrationResult>(RegistrationJson);
        if (result is not { Success: true, Database: { } database } || pipelineId is not { } pipeline)
        {
            return false;
        }

        // The objects are keyed under the registering pipeline's source server: the identity the flow header
        // projected from its connection, which is also what a lineage sync keys the same registration under.
        var serverRef = (await context.Pipelines.FindAsync([pipeline], ct).ConfigureAwait(false))?.SourceServer;
        if (string.IsNullOrWhiteSpace(serverRef))
        {
            return false;
        }

        var nodes = result.Objects
            .Select(o => new LineageObjectNode
            {
                Key = NodeKey.For(serverRef, database, o.Schema, o.Name),
                ServerRef = serverRef,
                Database = database,
                Schema = o.Schema,
                Name = o.Name,
                Kind = o.Kind,
                Definition = o.Kind == LineageNodeKind.View ? o.Script : null,
                Script = o.Kind == LineageNodeKind.Table ? o.Script : null,
                ScriptTier = o.Kind == LineageNodeKind.Table && o.Script is not null ? LineageTier.Derived : null,
                Columns = o.Columns,
                ColumnsTier = o.Columns.Count > 0 ? LineageTier.Derived : null,
                KeyColumns = o.KeyColumns,
                KeyOrigin = o.KeyColumns.Count > 0 ? LineageModelOrigin.Constraint : null,
            })
            .ToList();
        // A flow that has registered before has a database the catalog knows, so an object new to the catalog is new to
        // the database; a first registration only introduces what was already there.
        var registersRelation = nameof(LineageRelation.Registers);
        var registeredBefore = await context.LineageEdges.AsNoTracking()
            .AnyAsync(e => e.RepoId == repoId && e.PipelineId == pipeline && e.Relation == registersRelation, ct)
            .ConfigureAwait(false);
        var passColumns = new PassColumns();
        var changes = new SchemaChangeRecorder(new SchemaChangeScope(repoId, runId, pipeline, registeredBefore), nowUtc);

        // A registration reads its database live, so its spelling of every name is the database's own.
        var touched = await UpsertObjectsAsync(context, nodes, static _ => true, nowUtc, passColumns, changes, ct).ConfigureAwait(false);
        await WriteObjectColumnsAsync(context, passColumns, touched, changes, ct).ConfigureAwait(false);
        changes.Stage(context, touched);

        if (!replaceEdges)
        {
            return false;
        }

        var previous = (await context.LineageEdges.AsNoTracking()
                .Where(e => e.RepoId == repoId && e.PipelineId == pipeline && e.Relation == registersRelation)
                .Select(e => e.ObjectKey)
                .ToListAsync(ct).ConfigureAwait(false))
            .ToHashSet(StringComparer.Ordinal);
        var current = nodes.Select(n => n.Key).ToHashSet(StringComparer.Ordinal);

        await context.LineageEdges
            .Where(e => e.RepoId == repoId && e.PipelineId == pipeline && e.Relation == registersRelation)
            .ExecuteDeleteAsync(ct).ConfigureAwait(false);
        foreach (var node in nodes)
        {
            context.LineageEdges.Add(CatalogProjection.Edge(
                new LineageEdge
                {
                    Flow = result.FlowName,
                    Relation = LineageRelation.Registers,
                    ObjectKey = node.Key,
                    Tier = LineageTier.Derived,
                },
                repoId,
                node.Name));
        }

        return !previous.SetEquals(current);
    }

    /// <summary>
    /// The registrations the catalog already holds, from every repository: each <c>Registers</c> edge joined to its
    /// object. A lineage build resolves registered-source subscribers against these when it cannot (or need not)
    /// read the registered databases itself.
    /// </summary>
    private static async Task<List<CollectedRegisteredObject>> LoadPriorRegistrationsAsync(
        CatalogDbContext context, Guid repoId, CancellationToken ct)
    {
        var registersRelation = nameof(LineageRelation.Registers);
        var rows = await (
                from edge in context.LineageEdges.AsNoTracking()
                where edge.Relation == registersRelation && edge.Flow != null
                join item in context.Objects.AsNoTracking() on edge.ObjectKey equals item.Key
                where item.Database != null && item.Schema != null
                select new { edge.RepoId, edge.Flow, item.ServerRef, item.Database, item.Schema, item.Name })
            .ToListAsync(ct).ConfigureAwait(false);

        return rows
            .Select(r => new CollectedRegisteredObject
            {
                Flow = r.Flow!,
                ServerRef = r.ServerRef,
                Database = r.Database!,
                Schema = r.Schema!,
                Name = r.Name,
                FromCurrentRepo = r.RepoId == repoId,
            })
            .ToList();
    }

    /// <summary>
    /// The self-maintaining write-back: records ONE just-completed run (and ensures its pipeline row) into the
    /// catalog, so a configured database stays current without a manual full <see cref="SyncAsync"/>. It upserts
    /// the repo, the single flow that produced the run, and that flow's YAML schedule mirror, then inserts the run
    /// and its detail (idempotent: a run already recorded is left untouched, since a run is immutable). It
    /// deliberately does NOT recompute lineage
    /// or scan sibling flows: the execution plan and the cross-repo graph stay the full sync's responsibility, so
    /// the per-run cost is bounded. Runs in one serializable transaction; the caller treats any failure as
    /// non-fatal to the run itself.
    /// </summary>
    public async Task<RecordRunResult> RecordRunAsync(
        CatalogDbContext context, string flowFilePath, string runJsonPath, string repoName, string? repoRemoteUrl,
        DateTime nowUtc, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentException.ThrowIfNullOrWhiteSpace(flowFilePath);
        ArgumentException.ThrowIfNullOrWhiteSpace(runJsonPath);
        ArgumentException.ThrowIfNullOrWhiteSpace(repoName);

        var fullFlowPath = Path.GetFullPath(flowFilePath);
        var folder = Path.GetDirectoryName(fullFlowPath)
            ?? throw new SqlFlow.Core.SqlFlowException($"'{flowFilePath}' has no parent directory.");
        var repoId = FlowIdentity.FromName(repoName);
        var recordedRoot = await context.Repos.AsNoTracking()
            .Where(r => r.Id == repoId)
            .Select(r => r.RootPath)
            .FirstOrDefaultAsync(ct).ConfigureAwait(false);
        var root = RunRecordRoot(fullFlowPath, folder, recordedRoot);
        // One serializable transaction, run through the context's execution strategy so it is a single retriable
        // unit. The control plane enables connection resiliency (EnableRetryOnFailure); EF then forbids a
        // user-initiated transaction unless it is wrapped this way. The work rebuilds all its state from the flow
        // document and run.json each attempt, so a retry is safe. See InSerializableTransactionAsync.
        return await CatalogTransaction.InSerializableAsync(context, async () =>
        {
            var warnings = new List<string>();
            await UpsertRepoAsync(context, repoId, repoName, repoRemoteUrl, root, nowUtc, ct).ConfigureAwait(false);
            var pipelineChange = await UpsertSinglePipelineAsync(context, root, fullFlowPath, repoId, nowUtc, warnings, ct).ConfigureAwait(false);

            var runRecorded = false;
            var detail = default(RunDetailTally);

            // A corrupt, oversized, or unreadable run.json is reported as a warning and the run is simply not
            // recorded; the pipeline upsert above still commits (consistent with how the full sync treats a bad
            // artifact, and with the method's non-fatal contract).
            try
            {
                var length = new FileInfo(runJsonPath).Length;
                if (length > MaxRunJsonBytes)
                {
                    warnings.Add($"run artifact '{runJsonPath}' is {length} bytes, over the {MaxRunJsonBytes}-byte limit; not recorded.");
                }
                else
                {
                    using var document = JsonDocument.Parse(await File.ReadAllTextAsync(runJsonPath, ct).ConfigureAwait(false));
                    var run = CatalogProjection.RunFromJson(document.RootElement, repoId);
                    if (run is null)
                    {
                        warnings.Add($"run artifact '{runJsonPath}' is missing required fields; not recorded.");
                    }
                    else if (await context.Runs.FindAsync([run.RunId], ct).ConfigureAwait(false) is null)
                    {
                        run.ResultJson = RecordsResult(run.FlowKind) ? CatalogProjection.RunResultJson(document.RootElement) : null;
                        context.Runs.Add(run);
                        runRecorded = true;
                        detail = await AddRunDetailAsync(context, document.RootElement, run, ct: ct).ConfigureAwait(false);
                        await ApplySchemaRegistrationAsync(
                                context, document.RootElement, repoId, run.RunId, run.PipelineId, replaceEdges: true, nowUtc, ct)
                            .ConfigureAwait(false);

                        // Refresh the pipeline's detected view projection from this run ("latest run wins"),
                        // unless the catalog already knows a newer run for the pipeline (a stale artifact
                        // recorded late must not regress the snapshot).
                        var detected = CatalogProjection.PipelineColumnsDetected(document.RootElement, repoId, run.PipelineId);
                        if (detected.Count > 0)
                        {
                            var newerKnown = await context.Runs
                                .AnyAsync(r => r.PipelineId == run.PipelineId && r.WrittenUtc > run.WrittenUtc, ct).ConfigureAwait(false);
                            if (!newerKnown)
                            {
                                await context.PipelineColumns
                                    .Where(c => c.PipelineId == run.PipelineId && c.Kind == PipelineColumnKinds.Detected)
                                    .ExecuteDeleteAsync(ct).ConfigureAwait(false);
                                foreach (var row in detected)
                                {
                                    context.PipelineColumns.Add(row);
                                }
                            }
                        }
                    }

                    // else: already recorded (a prior full sync or write-back); a run is immutable, so nothing to do.
                }
            }
            catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
            {
                warnings.Add($"run artifact '{runJsonPath}' could not be read ({SecretHygiene.RedactedMessage(ex)}); not recorded.");
            }

            return new RecordRunResult
            {
                PipelineChange = pipelineChange,
                RunRecorded = runRecorded,
                RunFilesAdded = detail.Files,
                RunAssertionsAdded = detail.Assertions,
                RunStatementsAdded = detail.Statements,
                RunEventsAdded = detail.Events,
                RunSurrogateKeysAdded = detail.SurrogateKeys,
                RunHealthCheckMetricsAdded = detail.Metrics,
                SchemaChangesAdded = detail.SchemaChanges,
                TypeChangesAdded = detail.TypeChanges,
                Warnings = warnings,
            };
        }, ct).ConfigureAwait(false);
    }

    /// <summary>Upserts the single flow that produced a run by loading and parsing JUST that document (a targeted
    /// read, never an estate scan), reusing the same redaction, hashing, and projection as the full pipeline
    /// sync. Lineage-derived fields (Wave) are left to the full sync; an unchanged flow only re-affirms its
    /// presence. A missing, unreadable, or unparseable document is a warning and the run is recorded without a
    /// pipeline row.</summary>
    private async Task<PipelineChange> UpsertSinglePipelineAsync(
        CatalogDbContext context, string root, string fullFlowPath, Guid repoId, DateTime nowUtc, List<string> warnings, CancellationToken ct)
    {
        var relativePath = Path.GetRelativePath(root, fullFlowPath);
        var rawYaml = ReadYaml(fullFlowPath, relativePath, warnings);
        if (rawYaml is null)
        {
            return PipelineChange.None;
        }

        FlowDocument document;
        IReadOnlyList<DocumentFlowHeader> headers;
        try
        {
            document = _documents.Parse(rawYaml, fullFlowPath);
            headers = FlowDocumentHeaders.Project(document);
        }
        catch (SqlFlow.Core.SqlFlowException ex)
        {
            warnings.Add($"'{fullFlowPath}' could not be parsed as a flow ({SecretHygiene.RedactedMessage(ex)}); its run is recorded without a pipeline row.");
            return PipelineChange.None;
        }
        if (headers.Count == 0)
        {
            warnings.Add($"'{fullFlowPath}' is an orchestration document, not a runnable flow; its run is recorded without a pipeline row.");
            return PipelineChange.None;
        }

        if (SecretHygiene.LooksLikeEmbeddedSecret(rawYaml))
        {
            warnings.Add($"'{headers[0].Name}' ({relativePath}) appears to embed a credential; it is redacted in the catalog, but secrets must be ${{env:...}}/${{keyvault:...}} references in the YAML, not literals.");
        }

        var yaml = SecretHygiene.RedactedMessage(rawYaml);
        var hash = CatalogProjection.Hash(yaml);

        // A document can expand into more than one pipeline (an ingestion flow with an embedded healthCheck:
        // block derives a sibling hc flow); every header upserts so both rows stay current, and the primary
        // flow's change is what the write-back reports.
        var primaryChange = PipelineChange.None;
        for (var i = 0; i < headers.Count; i++)
        {
            var change = await UpsertPipelineRowAsync(
                context, document, headers[i], repoId, relativePath, fullFlowPath, yaml, hash, nowUtc, warnings, ct).ConfigureAwait(false);
            if (i == 0)
            {
                primaryChange = change;
            }
        }

        // Schedules are deliberately NOT mirrored here. A schedule belongs to a name and owns a MEMBER SET, and
        // membership is a repo-wide fact: this flow's document cannot say who else joined the name, so writing the
        // schedule from one file would either invent an empty member set or clobber the one the full estate scan
        // established. The full sync owns schedules; a run-only write-back leaves them exactly as it found them.
        return primaryChange;
    }

    /// <summary>Upserts one pipeline row from an already-read document, one header at a time (shared by the
    /// primary flow and any derived sibling). Declared columns refresh alongside, gated by the header's kind so
    /// the load's transform columns are never attributed to a derived hc pipeline.</summary>
    private static async Task<PipelineChange> UpsertPipelineRowAsync(
        CatalogDbContext context, FlowDocument document, DocumentFlowHeader header, Guid repoId,
        string relativePath, string fullFlowPath, string yaml, string hash, DateTime nowUtc,
        List<string> warnings, CancellationToken ct)
    {
        var id = CatalogIdentity.Pipeline(repoId, header.Name);
        var row = await context.Pipelines.FindAsync([id], ct).ConfigureAwait(false);

        // Refresh this one pipeline's declared columns from its YAML on every write-back: declared columns are the
        // source-of-truth projection, cheap to rebuild for a single flow, and this keeps a run-only node's catalog
        // current with authored transforms without waiting for a full sync. Replaced by (pipeline, declared).
        await context.PipelineColumns
            .Where(c => c.PipelineId == id && c.Kind == PipelineColumnKinds.Declared)
            .ExecuteDeleteAsync(ct).ConfigureAwait(false);
        foreach (var column in ProjectDeclaredColumns(document, header.Kind, repoId, id))
        {
            context.PipelineColumns.Add(column);
        }

        if (row is not null && string.Equals(row.ContentHash, hash, StringComparison.Ordinal))
        {
            row.Active = true;
            row.LastSeenUtc = nowUtc;
            row.RelativePath = Normalize(relativePath);
            return PipelineChange.Unchanged;
        }

        var definitionJson = SerializeDefinition(document, fullFlowPath, warnings);
        var projected = CatalogProjection.Pipeline(
            repoId, header.Name, header.Kind, header.Batch, Normalize(relativePath),
            header.SourceServerRef, header.TargetServerRef, hash, yaml, definitionJson, nowUtc,
            header.Mode, header.Lifecycle);

        if (row is not null)
        {
            row.Name = projected.Name;
            row.Kind = projected.Kind;
            row.Batch = projected.Batch;
            row.RelativePath = projected.RelativePath;
            row.ExecutionMode = projected.ExecutionMode;
            row.Lifecycle = projected.Lifecycle;
            row.SourceServer = projected.SourceServer;
            row.TargetServer = projected.TargetServer;
            row.ContentHash = projected.ContentHash;
            row.Yaml = projected.Yaml;
            row.DefinitionJson = projected.DefinitionJson;
            row.Active = true;
            row.LastSeenUtc = nowUtc;
            return PipelineChange.Updated;
        }

        context.Pipelines.Add(projected);
        return PipelineChange.Added;
    }

    /// <summary>The object registry for a read whose rows the pass does not go on to write: each row as committed, and let go of
    /// at once. The pass's transaction is serializable, so a plain read would hold every object it looked at, other
    /// repositories' among them, against the syncs that write them.</summary>
    private static IQueryable<CatalogObject> CommittedObjects(CatalogDbContext context)
        => context.Objects.FromSqlRaw("SELECT * FROM [catalog].[Object] WITH (READCOMMITTEDLOCK)").AsNoTracking();

    /// <summary>
    /// The offline half of identity healing: rewrites a report so each database-less object identity adopts the
    /// registry's database-qualified row when exactly one candidate exists for the same server reference and
    /// schema/name. A connected sync taught the catalog the object's default database; an offline re-sync must
    /// land on that identity (objects, edges, data-model relationships, and dependency via-keys rewritten
    /// together) instead of re-creating a weak twin row. An ambiguous candidate set (the same schema.name under
    /// two databases of one server) leaves the weak identity untouched: a wrong merge would silently corrupt
    /// lineage, while a split only clutters the explorer until connectivity resolves it.
    /// </summary>
    private static async Task<LineageReport> AdoptResolvedIdentitiesAsync(
        CatalogDbContext context, LineageReport report, CancellationToken ct)
    {
        var weakNodes = report.Objects
            .Where(o => string.IsNullOrWhiteSpace(o.Database) && o.Kind != Core.Lineage.LineageNodeKind.File)
            .ToList();
        if (weakNodes.Count == 0)
        {
            return report;
        }

        // The resolved rows these weak identities could adopt: one bounded read per involved server reference.
        var serverRefs = weakNodes.Select(o => o.ServerRef).Distinct(StringComparer.Ordinal).ToList();
        var candidates = await SelectByKeysAsync(
                serverRefs,
                chunk => CommittedObjects(context)
                    .Where(o => chunk.Contains(o.ServerRef) && o.Database != null)
                    .Select(o => new { o.Key, o.ServerRef, o.Database, o.Schema, o.Name })
                    .ToListAsync(ct))
            .ConfigureAwait(false);
        if (candidates.Count == 0)
        {
            return report;
        }

        var adopted = new Dictionary<string, (string Key, string Database)>(StringComparer.Ordinal);
        foreach (var node in weakNodes)
        {
            var matches = candidates
                .Where(c => string.Equals(c.ServerRef, node.ServerRef, StringComparison.OrdinalIgnoreCase)
                    && string.Equals(c.Schema, node.Schema, StringComparison.OrdinalIgnoreCase)
                    && string.Equals(c.Name, node.Name, StringComparison.OrdinalIgnoreCase))
                .ToList();
            if (matches.Count == 1)
            {
                adopted[node.Key] = (matches[0].Key, matches[0].Database!);
            }
        }

        if (adopted.Count == 0)
        {
            return report;
        }

        string MapKey(string key) => adopted.TryGetValue(key, out var target) ? target.Key : key;

        // Non-adopted nodes first, so a weak node whose adopted key collides with a resolved node ALSO in this
        // report simply drops (the stronger node carries the metadata); order is then restored by key.
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var objects = new List<LineageObjectNode>(report.Objects.Count);
        foreach (var node in report.Objects.OrderBy(o => adopted.ContainsKey(o.Key) ? 1 : 0))
        {
            var mapped = adopted.TryGetValue(node.Key, out var target)
                ? node with { Key = target.Key, Database = target.Database }
                : node;
            if (seen.Add(mapped.Key))
            {
                objects.Add(mapped);
            }
        }

        objects.Sort((a, b) => string.CompareOrdinal(a.Key, b.Key));

        return report with
        {
            Objects = objects,
            // Edge records are value-equal, so a weak and a resolved spelling of the same fact collapse.
            Edges = report.Edges.Select(e => e with { ObjectKey = MapKey(e.ObjectKey) }).Distinct().ToList(),
            Relationships = report.Relationships
                .Select(r => r with { FromObjectKey = MapKey(r.FromObjectKey), ToObjectKey = MapKey(r.ToObjectKey) })
                .ToList(),
            FlowDependencies = report.FlowDependencies
                .Select(d => d with { ViaObjects = d.ViaObjects.Select(MapKey).ToList() })
                .ToList(),
            // A lineage description that named a flow is connected to that flow's object, so it follows the object
            // to the identity adopted here.
            Described = report.Described.Rekey(MapKey),
        };
    }

    /// <summary>
    /// Upserts <paramref name="nodes"/> into the global object registry and offers the columns each node carries to the
    /// pass's data dictionary (<paramref name="columns"/>, written by <see cref="WriteObjectColumnsAsync"/>): the one
    /// object write shared by a lineage sync and a schema registration run. Every object this inserts is named to
    /// <paramref name="changes"/>, which records it as added when its pass records new objects. Returns every row
    /// touched (updated or inserted).
    /// </summary>
    /// <param name="context">The catalog.</param>
    /// <param name="nodes">The objects to record.</param>
    /// <param name="readLive">Whether this pass read a server reference's database live, which makes its spelling of the
    /// object's database, schema and name the one kept: a pass that did not keeps the stored spelling of a name it only
    /// spells differently in case, so the spelling does not change with each kind of pass.</param>
    /// <param name="nowUtc">The pass's time, stamped as each touched object's last sighting.</param>
    /// <param name="columns">The pass's column sets, which each node's columns are offered to.</param>
    /// <param name="changes">The pass's schema changes, told of each object this inserts.</param>
    /// <param name="ct">Cancels the reads.</param>
    private static async Task<Dictionary<string, CatalogObject>> UpsertObjectsAsync(
        CatalogDbContext context, IReadOnlyList<Core.Lineage.LineageObjectNode> nodes, Func<string, bool> readLive, DateTime nowUtc,
        PassColumns columns, SchemaChangeRecorder changes, CancellationToken ct)
    {
        // Objects are GLOBAL (shared across repos by their canonical key): upserted here, and forgotten only once
        // nothing knows them (RemoveUnknownObjectsAsync, after the pass commits). Load only the keys this report
        // mentions, so the working set scales with the report, not the whole catalog.
        var keys = nodes.Select(o => o.Key).Distinct().Order(StringComparer.Ordinal).ToList();
        // AsTracking so the object-metadata updates below persist under a NoTracking host context (see the pipeline
        // query in ApplyPipelinesAsync); harmless on a tracking context. Read under update locks, and every pass in the same
        // order, because the pass goes on to write these rows: under shared ones two passes over the same objects each wait
        // for the other to let go.
        var existingObjects = (await SelectByKeysAsync(
                keys,
                chunk => context.Objects
                    .FromSql($"""
                        SELECT * FROM [catalog].[Object] WITH (UPDLOCK, FORCESEEK)
                        WHERE [Key] IN (SELECT [value] FROM OPENJSON({JsonSerializer.Serialize(chunk)}) WITH ([value] nvarchar(900) '$'))
                        """)
                    .AsTracking().ToListAsync(ct))
            .ConfigureAwait(false)).ToDictionary(o => o.Key);
        // Every row this report touches (updated or inserted), so the level stamping below reaches both.
        var touchedObjects = new Dictionary<string, CatalogObject>(StringComparer.Ordinal);
        foreach (var node in nodes)
        {
            if (existingObjects.TryGetValue(node.Key, out var row))
            {
                var live = readLive(node.ServerRef);
                row.ServerRef = node.ServerRef;
                row.Database = Respelled(row.Database, NullIfBlank(node.Database), live);
                row.Schema = Respelled(row.Schema, NullIfBlank(node.Schema), live);
                row.Name = Respelled(row.Name, node.Name, live)!;
                // A node whose kind this pass could not tell (a read no inventory matched) never downgrades the kind
                // a connected pass or a schema registration recorded.
                if (node.Kind != Core.Lineage.LineageNodeKind.Unknown || string.IsNullOrEmpty(row.Kind))
                {
                    row.Kind = node.Kind.ToString();
                }
                // Only the derived tier reads a module body; an offline sync must not null a stored definition.
                // When present it is redacted (a body can embed a literal credential) and normalized the same way
                // as a freshly-inserted object (blank -> null).
                if (node.Definition is not null)
                {
                    row.Definition = NullIfBlank(SecretHygiene.RedactedMessage(node.Definition));
                }

                // The generating DDL, likewise: only overwrite when this sync captured a script, so an offline
                // sync that saw no run trace never wipes a script an earlier sync stored.
                if (node.Script is not null)
                {
                    row.Script = NullIfBlank(SecretHygiene.RedactedMessage(node.Script));
                    row.ScriptTier = node.ScriptTier?.ToString();
                    row.ScriptUpdatedUtc = nowUtc;
                }

                // The interpreted key, likewise: only overwrite when this sync's codebase named one, so a repo
                // that never loads the object cannot wipe the key its loading repo declared.
                if (node.KeyColumns.Count > 0)
                {
                    row.KeyColumns = string.Join(",", node.KeyColumns);
                    row.KeyOrigin = node.KeyOrigin?.ToString();
                }

                row.LastSeenUtc = nowUtc;
                touchedObjects[node.Key] = row;
            }
            else
            {
                var added = CatalogProjection.MapObject(node, nowUtc);
                context.Objects.Add(added);
                touchedObjects[node.Key] = added;
                changes.Inserted(node.Key);
            }
        }

        // Only the objects a tier supplied columns for are offered (the node carries columns), so a failed or offline
        // collection (no columns) never wipes a previously collected dictionary.
        foreach (var node in nodes)
        {
            columns.Offer(node.Key, (node.ColumnsTier ?? Core.Lineage.LineageTier.Observed).ToString(), node.Columns);
        }

        return touchedObjects;
    }

    /// <summary>
    /// The column sets one pass read, at most one per object, which <see cref="WriteObjectColumnsAsync"/> writes. One
    /// object can be read more than once in a pass: a generated view is DECLARED by its pre flow (transform.generateView)
    /// and READ as the source of the flow after it, so the report holds two nodes with the same key, each numbering its
    /// columns from 1; and the run trace's generating DDL gives a column set of its own. Staging two would break the
    /// dictionary's (ObjectKey, Ordinal) unique index and roll back the whole sync over one object, and comparing two with
    /// the catalog would record one change twice. So the pass keeps one: the most authoritative tier, then the richest.
    /// </summary>
    private sealed class PassColumns
    {
        private readonly Dictionary<string, ObjectColumnSet> _sets = new(StringComparer.OrdinalIgnoreCase);

        /// <summary>The sets the pass keeps, one per object.</summary>
        public IReadOnlyCollection<ObjectColumnSet> Sets => _sets.Values;

        /// <summary>Offers one read of an object's columns. It replaces the set the pass holds for the object only when
        /// it is more authoritative, or as authoritative with more columns; an empty read is no read.</summary>
        public void Offer(string key, string tier, IReadOnlyList<Core.Lineage.LineageColumn> columns)
        {
            if (columns.Count == 0)
            {
                return;
            }

            if (_sets.TryGetValue(key, out var held)
                && (TierRank(held.Tier) > TierRank(tier)
                    || (TierRank(held.Tier) == TierRank(tier) && held.Columns.Count >= columns.Count)))
            {
                return;
            }

            _sets[key] = new ObjectColumnSet(held?.Key ?? key, tier, columns);
        }
    }

    /// <summary>One read of one object's columns, and the tier it was read at.</summary>
    private sealed record ObjectColumnSet(string Key, string Tier, IReadOnlyList<Core.Lineage.LineageColumn> Columns);

    /// <summary>
    /// What a pass's schema changes are recorded under (<see cref="CatalogSchemaChange"/>, origin
    /// <see cref="SchemaChangeOrigins.Sync"/>): the repository, the schema registration run and its flow (none for a
    /// repository sync), and whether an object new to the catalog is recorded as added. A repository's first sync and a
    /// flow's first registration record no object as added: everything they find is new to the catalog without being new
    /// to its database.
    /// </summary>
    private sealed record SchemaChangeScope(Guid RepoId, Guid? RunId, Guid? PipelineId, bool RecordsNewObjects);

    /// <summary>
    /// The schema changes one pass finds, at most one per object, staged once the pass has written its columns. Only a
    /// database object is recorded (a table, a view, a function: one with a database), never a file, a dataset or a
    /// subscriber, whose columns are what a flow reads of them rather than a schema.
    /// </summary>
    private sealed class SchemaChangeRecorder(SchemaChangeScope scope, DateTime nowUtc)
    {
        private readonly HashSet<string> _inserted = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, CatalogSchemaChange> _changes = new(StringComparer.OrdinalIgnoreCase);

        /// <summary>The pass inserted this object into the registry: the catalog had never seen it.</summary>
        public void Inserted(string key) => _inserted.Add(key);

        /// <summary>The pass read the columns of an object the catalog held none for: added with them when the pass
        /// inserted the object and records new objects, else the first read of it, which is no change.</summary>
        public void FirstRead(CatalogObject item, IReadOnlyList<SchemaColumnState> columns)
        {
            if (scope.RecordsNewObjects && _inserted.Contains(item.Key))
            {
                Record(item, SchemaChangeKinds.Added, SchemaColumnDiff.AllAdded(columns));
            }
        }

        /// <summary>The pass read an object's columns differently from the columns the catalog held of it.</summary>
        public void Changed(CatalogObject item, IReadOnlyList<CatalogSchemaChangeColumn> columns)
            => Record(item, SchemaChangeKinds.Changed, columns);

        /// <summary>Stages every change the pass found, with an object the pass inserted whose columns no read gave
        /// recorded as added on its own. Returns how many it staged.</summary>
        public int Stage(CatalogDbContext context, IReadOnlyDictionary<string, CatalogObject> objects)
        {
            if (scope.RecordsNewObjects)
            {
                foreach (var key in _inserted)
                {
                    if (!_changes.ContainsKey(key) && objects.TryGetValue(key, out var item))
                    {
                        Record(item, SchemaChangeKinds.Added, []);
                    }
                }
            }

            foreach (var change in _changes.Values)
            {
                context.SchemaChanges.Add(change);
            }

            return _changes.Count;
        }

        private void Record(CatalogObject item, string changeType, IReadOnlyList<CatalogSchemaChangeColumn> columns)
        {
            if (string.IsNullOrWhiteSpace(item.Database) || NonDatabaseKinds.Contains(item.Kind, StringComparer.Ordinal))
            {
                return;
            }

            _changes[item.Key] = new CatalogSchemaChange
            {
                RepoId = scope.RepoId,
                RunId = scope.RunId,
                PipelineId = scope.PipelineId,
                Origin = SchemaChangeOrigins.Sync,
                ObjectKey = item.Key,
                Database = item.Database,
                Category = string.IsNullOrWhiteSpace(item.Kind) ? nameof(Core.Lineage.LineageNodeKind.Unknown) : item.Kind,
                Schema = item.Schema,
                Name = item.Name,
                ChangeType = changeType,
                OccurredUtc = nowUtc,
                Columns = [.. columns],
            };
        }
    }

    /// <summary>
    /// Writes the pass's column sets into the data dictionary and records what moved. A set is written only when its tier
    /// is at least as authoritative as what the catalog holds of the object (an offline read never overwrites a live one),
    /// and only when it differs from it, so a re-read that finds the same columns writes nothing. Each set's types are first
    /// brought up to the type changes runs have applied since (<see cref="ReplayAppliedTypeChangesAsync"/>), as the stored
    /// columns were, so a re-read of the script a table was created with is not taken for a change back. A set read at the
    /// same tier as the one held is compared with it column by column (<see cref="SchemaColumnDiff"/>) and a difference is
    /// recorded as a change; a set read at another tier is a new baseline, since a live read and a parsed script describe
    /// the same columns in their own words. A dropped object's columns are NOT cleaned up here: they go with the object
    /// when a pass forgets it (RemoveUnknownObjectsAsync), and until then the dictionary keeps what it last read. Returns
    /// how many columns the written and unchanged sets hold.
    /// </summary>
    private static async Task<int> WriteObjectColumnsAsync(
        CatalogDbContext context, PassColumns pass, IReadOnlyDictionary<string, CatalogObject> objects, SchemaChangeRecorder changes,
        CancellationToken ct)
    {
        var sets = pass.Sets.ToList();
        if (sets.Count == 0)
        {
            return 0;
        }

        var keys = sets.Select(s => s.Key).ToList();
        var stored = (await SelectByKeysAsync(
                    keys,
                    chunk => context.ObjectColumns.AsNoTracking().Where(c => chunk.Contains(c.ObjectKey)).ToListAsync(ct))
                .ConfigureAwait(false))
            .GroupBy(c => c.ObjectKey, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.OrderBy(c => c.Ordinal).ToList(), StringComparer.OrdinalIgnoreCase);

        // Another write in this transaction (a schema registration run recorded by the same sync) may already have staged
        // an object's columns: what it staged stands, unless this set outranks it, and the change was its to record.
        var staged = context.ChangeTracker.Entries<CatalogObjectColumn>()
            .Where(e => e.State == EntityState.Added)
            .GroupBy(e => e.Entity.ObjectKey, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.Max(e => TierRank(e.Entity.Tier)), StringComparer.OrdinalIgnoreCase);

        // The rows each set would write, one per position (a read that numbered two columns alike keeps the first, as the
        // unique index demands), for the sets the tier precedence lets through.
        var candidates = new List<(ObjectColumnSet Set, List<CatalogObjectColumn> Rows, List<CatalogObjectColumn>? Held)>();
        foreach (var set in sets)
        {
            stored.TryGetValue(set.Key, out var held);
            if (held is not null && TierRank(set.Tier) < held.Max(c => TierRank(c.Tier)))
            {
                continue;
            }

            var rows = set.Columns
                .GroupBy(c => c.Ordinal)
                .Select(g => g.First())
                .OrderBy(c => c.Ordinal)
                .Select(c => new CatalogObjectColumn
                {
                    ObjectKey = set.Key,
                    Ordinal = c.Ordinal,
                    Name = c.Name,
                    DataType = c.DataType,
                    Nullable = c.Nullable,
                    Tier = set.Tier,
                })
                .ToList();
            candidates.Add((set, rows, held));
        }

        await ReplayAppliedTypeChangesAsync(context, [.. candidates.SelectMany(c => c.Rows)], ct).ConfigureAwait(false);

        var columns = 0;
        var rewrite = new List<(string Key, List<CatalogObjectColumn> Rows)>();
        foreach (var (set, rows, held) in candidates)
        {
            if (staged.TryGetValue(set.Key, out var stagedRank))
            {
                if (TierRank(set.Tier) > stagedRank)
                {
                    rewrite.Add((set.Key, rows));
                    columns += rows.Count;
                }

                continue;
            }

            columns += rows.Count;
            if (held is not null && Identical(held, rows))
            {
                continue;
            }

            rewrite.Add((set.Key, rows));
            if (!objects.TryGetValue(set.Key, out var item))
            {
                continue;
            }

            var after = rows.Select(c => new SchemaColumnState(c.Name, c.DataType, c.Nullable, c.Ordinal)).ToList();
            if (held is null)
            {
                changes.FirstRead(item, after);
            }
            else if (held.All(c => string.Equals(c.Tier, set.Tier, StringComparison.Ordinal)))
            {
                var before = held.Select(c => new SchemaColumnState(c.Name, c.DataType, c.Nullable, c.Ordinal)).ToList();
                var moved = SchemaColumnDiff.Compare(before, after);
                if (moved.Count > 0)
                {
                    changes.Changed(item, moved);
                }
            }
        }

        if (rewrite.Count == 0)
        {
            return columns;
        }

        await ExecuteByKeysAsync(
                rewrite.Select(r => r.Key).ToList(),
                // A seek on the object's index, so it holds these objects' columns and not every object's.
                chunk => context.Database.ExecuteSqlAsync(
                    $"""
                     DELETE c FROM [catalog].[ObjectColumn] AS c WITH (FORCESEEK)
                     WHERE c.[ObjectKey] IN (SELECT [value] FROM OPENJSON({JsonSerializer.Serialize(chunk)}) WITH ([value] nvarchar(900) '$'))
                     """,
                    ct))
            .ConfigureAwait(false);
        context.ObjectColumns.AddRange(rewrite.SelectMany(r => r.Rows));
        return columns;
    }

    /// <summary>Whether the catalog already holds exactly these rows: the same columns at the same places with the same
    /// spelling, type, nullability and tier. Only then is the write skipped; any other difference is written, whether or
    /// not it is a schema change.</summary>
    private static bool Identical(IReadOnlyList<CatalogObjectColumn> held, IReadOnlyList<CatalogObjectColumn> rows)
    {
        if (held.Count != rows.Count)
        {
            return false;
        }

        for (var i = 0; i < held.Count; i++)
        {
            var (was, now) = (held[i], rows[i]);
            if (was.Ordinal != now.Ordinal
                || !string.Equals(was.Name, now.Name, StringComparison.Ordinal)
                || !string.Equals(was.DataType, now.DataType, StringComparison.Ordinal)
                || was.Nullable != now.Nullable
                || !string.Equals(was.Tier, now.Tier, StringComparison.Ordinal))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>The stored kinds of the nodes a flow declaration alone creates, which the endpoint sweep removes once no
    /// declaration names them.</summary>
    private const string EndpointFileKind = nameof(Core.Lineage.LineageNodeKind.File);

    private const string EndpointDatasetKind = nameof(Core.Lineage.LineageNodeKind.Dataset);

    /// <summary>Writes a precomputed lineage report into the catalog: the global object registry, the data
    /// dictionary, this repo's edges and flow dependencies, and the execution waves. Runs inside the sync's transaction and
    /// performs only database work; the report itself was computed before the transaction opened. What reads or changes the
    /// rows of other repositories is left for <see cref="SettleEstateAsync"/>, once this has committed.</summary>
    private static async Task<(int Objects, int Columns, int Edges, int FlowDeps, int Waves, bool Connected, int PreservedDerived, EstateFollowUp? FollowUp)> ApplyLineageAsync(
        CatalogDbContext context, Guid repoId, LineageReport report, bool includeDerived,
        IReadOnlySet<string> registrationFlows, bool repoSyncedBefore, DateTime nowUtc, CancellationToken ct)
    {
        // Identity adoption, the offline half of identity healing: a database-less identity in this report
        // adopts the registry's database-qualified row when exactly one exists for the same server reference
        // and schema/name. A connected sync taught the catalog the object's default database; an offline
        // re-sync (or one whose derived tier degraded to a warning) must not split the object back into a
        // weak twin row with its edges pointing at the weak key. Ambiguity (the same schema.name under two
        // databases of one server) keeps the weak identity, mirroring the builder's unification rule.
        report = await AdoptResolvedIdentitiesAsync(context, report, ct).ConfigureAwait(false);

        var readLive = report.InventoriedServers.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var passColumns = new PassColumns();
        // A repository sync is no run: its changes name the repository alone. Its first sync records no object as added.
        var changes = new SchemaChangeRecorder(new SchemaChangeScope(repoId, null, null, repoSyncedBefore), nowUtc);
        var touchedObjects = await UpsertObjectsAsync(context, report.Objects, readLive.Contains, nowUtc, passColumns, changes, ct).ConfigureAwait(false);

        // Offline object-body enrichment: fill each resolved object's generating script and interpreted column
        // dictionary from the run-statement trace already persisted in the catalog, so an offline sync (no live
        // catalog to read, no run.json on disk) still shows an object's code and columns, parsed from the exact
        // T-SQL the engine ran. Offered beside the tier-supplied columns above; a live (Derived) set is never
        // downgraded.
        await ApplyObservedObjectScriptsAsync(context, repoId, report, touchedObjects, nowUtc, passColumns, ct).ConfigureAwait(false);
        var columns = await WriteObjectColumnsAsync(context, passColumns, touchedObjects, changes, ct).ConfigureAwait(false);
        changes.Stage(context, touchedObjects);

        // Final safety net for the data dictionary: this pass writes each object's columns once, but a schema
        // registration run recorded by the same sync stages its objects' columns first, in the same transaction, and
        // delete-by-key runs against the DATABASE, not against still-pending inserts. If two writes stage the same
        // (ObjectKey, Ordinal), the unique index throws at SaveChanges and rolls back the WHOLE repo sync (every
        // pipeline, run, and edge) over a single object. Collapse any duplicate staged column to the most
        // authoritative tier so one object can never abort the sync. This runs on the change tracker just before the
        // pass commits, so it catches collisions regardless of which write produced them.
        var stagedDuplicates = context.ChangeTracker.Entries<CatalogObjectColumn>()
            .Where(e => e.State == EntityState.Added)
            .Select(e => e.Entity)
            .GroupBy(c => (Key: c.ObjectKey.ToLowerInvariant(), c.Ordinal))
            .Where(g => g.Count() > 1)
            .ToList();
        foreach (var group in stagedDuplicates)
        {
            var keep = group.OrderByDescending(c => TierRank(c.Tier)).First();
            foreach (var drop in group)
            {
                if (!ReferenceEquals(drop, keep))
                {
                    context.Entry(drop).State = EntityState.Detached;
                    columns--;
                }
            }
        }

        // Edges are this repo's view of the graph: replace them wholesale so a removed flow's edges do not
        // linger. EXCEPT the derived knowledge this pass could not re-derive: module-body lineage exists only
        // when the connected tier reaches its server, and a recompute that ran offline (or whose connect failed
        // for a server) must not wipe what an earlier connected pass learned - the same additive principle the
        // object registry applies to definitions and columns. Offline recompute preserves every stored Derived
        // edge; a connected pass preserves the Derived edges of exactly its degraded servers (keys are
        // case-folded, so the server-reference prefix identifies them on either end of the fact).
        // What a flow inherits through a derived dataset is the exception: a dataset is described by the documents
        // alone and never harvested from a live catalog, so this pass re-derived everything there is to know of it, and
        // an inherited edge it did not produce is one the documents let go of, not knowledge to keep.
        var preserve = new List<CatalogLineageEdge>();
        if (!includeDerived)
        {
            preserve = await context.LineageEdges.AsNoTracking()
                .Where(e => e.RepoId == repoId && e.Tier == "Derived"
                    && (e.ViaModule == null || !e.ViaModule.StartsWith(ServerIdentity.DatasetPrefix)))
                .ToListAsync(ct).ConfigureAwait(false);
        }
        else if (report.DegradedDerivedServers.Count > 0)
        {
            var prefixes = report.DegradedDerivedServers
                .Select(s => s.ToLowerInvariant() + "|")
                .ToList();
            var storedDerived = await context.LineageEdges.AsNoTracking()
                .Where(e => e.RepoId == repoId && e.Tier == "Derived")
                .ToListAsync(ct).ConfigureAwait(false);
            preserve = storedDerived
                .Where(e => prefixes.Any(p => e.ObjectKey.StartsWith(p, StringComparison.Ordinal)
                    || (e.ViaModule != null && e.ViaModule.StartsWith(p, StringComparison.Ordinal))))
                .ToList();
        }

        // A registration the repository no longer declares registers nothing, even when this pass could not read.
        var registersRelation = nameof(LineageRelation.Registers);
        preserve = preserve
            .Where(e => e.Relation != registersRelation || (e.Flow is not null && registrationFlows.Contains(e.Flow)))
            .ToList();

        // The file and dataset nodes this repository's edges named before this pass, for the endpoint sweep below.
        var previousEndpoints = await context.LineageEdges.AsNoTracking()
            .Where(e => e.RepoId == repoId)
            .Join(
                CommittedObjects(context).Where(o => o.Kind == EndpointFileKind || o.Kind == EndpointDatasetKind),
                e => e.ObjectKey, o => o.Key, (e, o) => o.Key)
            .Distinct()
            .ToListAsync(ct).ConfigureAwait(false);

        await DeleteOwnAsync(context, context.LineageEdges, repoId, ct).ConfigureAwait(false);
        var objectNames = report.Objects.ToDictionary(o => o.Key, o => o.Name, StringComparer.Ordinal);
        var edges = 0;
        var freshIdentities = new HashSet<(string, string, string, string)>();
        foreach (var edge in report.Edges)
        {
            var name = objectNames.TryGetValue(edge.ObjectKey, out var n) ? n : edge.ObjectKey;
            context.LineageEdges.Add(CatalogProjection.Edge(edge, repoId, name));
            freshIdentities.Add((edge.Flow ?? string.Empty, edge.ViaModule ?? string.Empty, edge.Relation.ToString(), edge.ObjectKey));
            edges++;
        }

        var preservedEdges = 0;
        foreach (var edge in preserve)
        {
            if (freshIdentities.Contains((edge.Flow ?? string.Empty, edge.ViaModule ?? string.Empty, edge.Relation, edge.ObjectKey)))
            {
                continue; // this pass re-derived the same fact; the fresh row carries it.
            }

            context.LineageEdges.Add(new CatalogLineageEdge
            {
                RepoId = repoId,
                Flow = edge.Flow,
                PipelineId = edge.PipelineId,
                ViaModule = edge.ViaModule,
                Relation = edge.Relation,
                ObjectKey = edge.ObjectKey,
                ObjectName = edge.ObjectName,
                Tier = edge.Tier,
            });
            preservedEdges++;
            edges++;
        }

        // The described lineage: what this repository's lineage descriptions (flowType: lin) say of steps SQLFlow does
        // not run. It is stored in the same table so one walk can cross both, under relations of its own
        // (DescribedReads, DescribedWrites) so that everything reading Reads and Writes, in this pass and in every
        // other reader, is as it would be without it. The repository's rows were deleted with its other edges above; a
        // described object has no registry row, so its name is stored on the edge.
        var describedNames = report.Described.Objects.ToDictionary(o => o.Key, o => o.Name, StringComparer.Ordinal);
        foreach (var edge in report.Described.Edges)
        {
            var name = describedNames.TryGetValue(edge.ObjectKey, out var described)
                ? described
                : objectNames.TryGetValue(edge.ObjectKey, out var registered) ? registered : edge.ObjectKey;
            context.LineageEdges.Add(CatalogProjection.Edge(edge, repoId, CatalogProjection.ShownName(name)));
        }

        // The optional column level of the described lineage, replaced per repository like the edges.
        await DeleteOwnAsync(context, context.LineageColumnMappings, repoId, ct).ConfigureAwait(false);
        foreach (var mapping in report.Described.Columns)
        {
            foreach (var row in CatalogProjection.ColumnMappings(mapping, repoId))
            {
                context.LineageColumnMappings.Add(row);
            }
        }

        // The interpreted data model is this repo's view too (its code exhibited the joins), so it is
        // replaced per repo the same way; a dossier deduplicates the same relationship across repos at read.
        await DeleteOwnAsync(context, context.ObjectRelationships, repoId, ct).ConfigureAwait(false);
        foreach (var relationship in report.Relationships)
        {
            context.ObjectRelationships.Add(CatalogProjection.Relationship(relationship, repoId));
        }

        // The consumption side. Repo-scoped and replaced wholesale like the edges above: a subscriber deleted from
        // subscribers.yaml must stop being listed as a consumer, and its stale queries must go with it. FirstSeenUtc
        // survives the replacement, so the catalog can still say how long a report has been reading the warehouse.
        var subscriberFirstSeen = await context.Subscribers.AsNoTracking()
            .Where(s => s.RepoId == repoId)
            .Select(s => new { s.ObjectKey, s.FirstSeenUtc })
            .ToListAsync(ct).ConfigureAwait(false);
        var firstSeenByKey = subscriberFirstSeen.ToDictionary(s => s.ObjectKey, s => s.FirstSeenUtc, StringComparer.Ordinal);

        await DeleteOwnAsync(context, context.SubscriberQueries, repoId, ct).ConfigureAwait(false);
        // The report structure goes with the subscriber for the same reason its queries do: a page or visual
        // deleted from the report must stop being listed. Deleted deepest-first so no row outlives its parent.
        await DeleteOwnAsync(context, context.SubscriberReportFields, repoId, ct).ConfigureAwait(false);
        await DeleteOwnAsync(context, context.SubscriberReportVisuals, repoId, ct).ConfigureAwait(false);
        await DeleteOwnAsync(context, context.SubscriberReportPages, repoId, ct).ConfigureAwait(false);
        // The semantic model behind each report goes the same way: a measure or relationship removed from the report
        // must stop being served.
        await DeleteOwnAsync(context, context.SubscriberModelFields, repoId, ct).ConfigureAwait(false);
        await DeleteOwnAsync(context, context.SubscriberModelRelationships, repoId, ct).ConfigureAwait(false);
        await DeleteOwnAsync(context, context.SubscriberModelTables, repoId, ct).ConfigureAwait(false);
        await DeleteOwnAsync(context, context.Subscribers, repoId, ct).ConfigureAwait(false);
        foreach (var subscriber in report.Subscribers)
        {
            context.Subscribers.Add(new CatalogSubscriber
            {
                RepoId = repoId,
                Name = subscriber.Name,
                Type = subscriber.Type,
                ObjectKey = subscriber.ObjectKey,
                File = subscriber.File,
                Owner = subscriber.Owner,
                Description = subscriber.Description,
                Notes = subscriber.Notes,
                Url = subscriber.Url,
                GenerateQuestions = subscriber.GenerateQuestions,
                FirstSeenUtc = firstSeenByKey.TryGetValue(subscriber.ObjectKey, out var seen) ? seen : nowUtc,
                LastSeenUtc = nowUtc,
            });

            var ordinal = 0;
            foreach (var query in subscriber.Queries)
            {
                ordinal++;
                context.SubscriberQueries.Add(new CatalogSubscriberQuery
                {
                    RepoId = repoId,
                    SubscriberKey = subscriber.ObjectKey,
                    Ordinal = ordinal,
                    Name = query.Name,
                    ServerRef = query.ServerRef,
                    // A subscriber query is authored SQL and can embed a literal credential exactly as a module
                    // body can, so it is redacted on the same path the object definitions take.
                    Sql = SecretHygiene.RedactedMessage(query.Sql),
                    ObjectKeys = string.Join('\n', query.ObjectKeys),
                    SourceSql = query.SourceSql is null ? null : SecretHygiene.RedactedMessage(query.SourceSql),
                    TranslationProblem = query.TranslationProblem is { Length: > TranslationProblemMaxLength } problem
                        ? problem[..(TranslationProblemMaxLength - 3)] + "..."
                        : query.TranslationProblem,
                });
            }

            // The report's own structure, for a subscriber whose file the collector could read. Children are
            // keyed by a value derived from their position (subscriber key, page ordinal, visual ordinal), not
            // by a database identity: the whole sync commits in ONE SaveChanges, so no identity value exists
            // while these rows are staged, and a derived key needs no round-trip to link them.
            foreach (var page in subscriber.Pages)
            {
                // The report file is part of the key, not just a stored column: a subscriber backed by a
                // directory of reports commonly has two files that each declare a "Page 1", and without the
                // file in the key those two pages would collide onto the same row.
                var pageKey = $"{subscriber.ObjectKey}#{page.ReportFile}#{page.Ordinal}";
                context.SubscriberReportPages.Add(new CatalogSubscriberReportPage
                {
                    RepoId = repoId,
                    SubscriberKey = subscriber.ObjectKey,
                    PageKey = pageKey,
                    ReportFile = page.ReportFile,
                    Ordinal = page.Ordinal,
                    Name = page.Name,
                    DisplayName = page.DisplayName,
                });

                foreach (var visual in page.Visuals)
                {
                    var visualKey = $"{pageKey}#{visual.Ordinal}";
                    var contentHash = SubscriberReportVisualHash.Compute(
                        visual.Title,
                        visual.VisualType,
                        visual.Fields.Select(f => new SubscriberReportVisualHash.FieldContent(
                            f.Role, f.TableName, f.ColumnOrMeasure, f.IsMeasure)));
                    context.SubscriberReportVisuals.Add(new CatalogSubscriberReportVisual
                    {
                        RepoId = repoId,
                        PageKey = pageKey,
                        VisualKey = visualKey,
                        Ordinal = visual.Ordinal,
                        VisualType = visual.VisualType,
                        Title = visual.Title,
                        QueryName = visual.QueryName,
                        ContentHash = contentHash,
                    });

                    foreach (var field in visual.Fields)
                    {
                        context.SubscriberReportFields.Add(new CatalogSubscriberReportField
                        {
                            RepoId = repoId,
                            VisualKey = visualKey,
                            Role = field.Role,
                            TableName = field.TableName,
                            ColumnOrMeasure = field.ColumnOrMeasure,
                            IsMeasure = field.IsMeasure,
                        });
                    }
                }
            }

            // The semantic model behind each report file: how the report computes its numbers, which its visuals only
            // name. Flat rows keyed by (subscriber key, report file, table name), for the same one-SaveChanges reason
            // as the pages above.
            foreach (var model in subscriber.Models)
            {
                foreach (var table in model.Tables)
                {
                    context.SubscriberModelTables.Add(new CatalogSubscriberModelTable
                    {
                        RepoId = repoId,
                        SubscriberKey = subscriber.ObjectKey,
                        ReportFile = model.ReportFile,
                        Name = table.Name,
                        // An M source can embed a literal connection string exactly as authored SQL can, so it is
                        // redacted on the same path subscriber queries take.
                        PowerQuery = table.PowerQuery is null ? null : SecretHygiene.RedactedMessage(table.PowerQuery),
                        SourceDatabase = table.SourceDatabase,
                        SourceSchema = table.SourceSchema,
                        SourceName = table.SourceName,
                        ObjectKey = table.ObjectKey,
                    });

                    foreach (var field in table.Fields)
                    {
                        context.SubscriberModelFields.Add(new CatalogSubscriberModelField
                        {
                            RepoId = repoId,
                            SubscriberKey = subscriber.ObjectKey,
                            ReportFile = model.ReportFile,
                            TableName = table.Name,
                            Name = field.Name,
                            Kind = field.Kind,
                            DataType = field.DataType,
                            Expression = field.Expression is null ? null : SecretHygiene.RedactedMessage(field.Expression),
                            Description = field.Description,
                        });
                    }
                }

                foreach (var relationship in model.Relationships)
                {
                    context.SubscriberModelRelationships.Add(new CatalogSubscriberModelRelationship
                    {
                        RepoId = repoId,
                        SubscriberKey = subscriber.ObjectKey,
                        ReportFile = model.ReportFile,
                        FromTable = relationship.FromTable,
                        FromColumn = relationship.FromColumn,
                        ToTable = relationship.ToTable,
                        ToColumn = relationship.ToColumn,
                        Cardinality = relationship.Cardinality,
                        IsActive = relationship.IsActive,
                    });
                }
            }
        }

        // The execution plan - lineage's primary output. Stamp each pipeline with its wave (its batch and order)
        // and replace this repo's flow-level dependency edges, so a GUI/orchestrator reads the runnable order.
        foreach (var wave in report.ExecutionPlan.Waves)
        {
            foreach (var flow in wave.Flows)
            {
                var pipeline = await context.Pipelines.FindAsync([CatalogIdentity.Pipeline(repoId, flow)], ct).ConfigureAwait(false);
                if (pipeline is not null)
                {
                    pipeline.Wave = wave.Wave;
                }
            }
        }

        await DeleteOwnAsync(context, context.FlowDependencies, repoId, ct).ConfigureAwait(false);
        var dependencies = 0;
        foreach (var dependency in report.FlowDependencies)
        {
            var via = string.Join(", ", dependency.ViaObjects.Select(k => objectNames.TryGetValue(k, out var n) ? n : k));
            context.FlowDependencies.Add(CatalogProjection.FlowDependency(dependency, repoId, via));
            dependencies++;
        }

        var followUp = new EstateFollowUp(
            report.Objects, previousEndpoints.Except(preserve.Select(e => e.ObjectKey), StringComparer.Ordinal).ToList());
        return (report.Objects.Count, columns, edges, dependencies, report.ExecutionPlan.Waves.Count, includeDerived, preservedEdges, followUp);
    }

    /// <summary>What a committed pass leaves to do on rows every repository shares.</summary>
    /// <param name="Objects">The objects the pass recorded, under the identities it adopted.</param>
    /// <param name="DroppedEndpoints">The file and dataset nodes the repository's edges named before the pass, less those an
    /// edge it preserved still names.</param>
    private sealed record EstateFollowUp(IReadOnlyList<Core.Lineage.LineageObjectNode> Objects, IReadOnlyList<string> DroppedEndpoints);

    /// <summary>Deletes a repository's own rows of one table, locking no others. The transaction is serializable, under which a
    /// delete also holds the space beside its rows, all of it when the repository has none, and so every other sync's insert
    /// there. Nothing needs that: one sync of a repository runs at a time (its schedule-name lock). It is written as a seek, so
    /// a table without an index on the repository fails here rather than being scanned.</summary>
    private static Task<int> DeleteOwnAsync<T>(CatalogDbContext context, DbSet<T> rows, Guid repoId, CancellationToken ct)
        where T : class
    {
        var table = rows.EntityType.GetTableName()
            ?? throw new InvalidOperationException($"{typeof(T).Name} is not stored in a table.");
#pragma warning disable EF1002 // The table is the model's own name; the repository is a parameter.
        return context.Database.ExecuteSqlRawAsync(
            $"DELETE t FROM [{CatalogDbContext.SchemaName}].[{table}] AS t WITH (READCOMMITTEDLOCK, FORCESEEK) WHERE t.[RepoId] = @repoId",
            [new Microsoft.Data.SqlClient.SqlParameter("@repoId", repoId)], ct);
#pragma warning restore EF1002
    }

    /// <summary>
    /// The half of a pass that works on what every repository shares, once the pass has committed: the depth of each object in
    /// the estate's data movement, and the objects this pass superseded. Both read the edges of every repository, which inside
    /// the pass's transaction meant waiting for each sync that had written its own, while that one waited for this. Out here
    /// each statement holds its locks no longer than it runs, and each delete re-checks what it deletes, so a reference
    /// committed meanwhile keeps its object. A failure is a warning: the pass itself stands.
    /// </summary>
    private static async Task<CatalogSyncResult> SettleEstateAsync(
        CatalogDbContext context, EstateFollowUp followUp, CatalogSyncResult synced, CancellationToken ct)
    {
        try
        {
            var superseded = await RemoveSupersededObjectsAsync(context, followUp, ct).ConfigureAwait(false);
            await StampObjectLevelsAsync(context, followUp, ct).ConfigureAwait(false);
            return synced with { ObjectsSuperseded = superseded };
        }
        catch (Exception ex) when (ex is System.Data.Common.DbException or DbUpdateException
                                       or Microsoft.EntityFrameworkCore.Storage.RetryLimitExceededException or TimeoutException)
        {
            return synced with
            {
                Warnings =
                [
                    .. synced.Warnings,
                    $"the objects' order in the estate was not settled this time ({SecretHygiene.RedactedMessage(ex)}); the next sync that reads the lineage again settles it.",
                ],
            };
        }
    }

    /// <summary>The lock <see cref="StampObjectLevelsAsync"/> runs under, and how long it waits for it.</summary>
    private const string ObjectLevelsLock = "sqlflow/catalog/object-levels";

    private const int ObjectLevelsLockTimeoutMs = 60_000;

    /// <summary>
    /// Stamps each object with its depth in the ESTATE-WIDE data-movement graph, so the explorer lists and sorts objects in
    /// dependency order (sources first, then everything derived from them, row by row). The graph is every repository's stored
    /// edges, so a table produced in one repository keeps its depth when another only reads it. An object this pass recorded
    /// that is not in the graph has no depth; one another repository recorded that left the graph keeps its last until its own
    /// repository syncs, or until a pass forgets it once nothing references it. One pass stamps at a time, so the last to
    /// commit its edges is the last to read them all, and no pass writes a depth worked out before another's edges.
    /// </summary>
    private static Task StampObjectLevelsAsync(CatalogDbContext context, EstateFollowUp followUp, CancellationToken ct)
        => context.Database.CreateExecutionStrategy().ExecuteAsync(async () =>
        {
            await using var transaction = await context.Database.BeginTransactionAsync(System.Data.IsolationLevel.ReadCommitted, ct).ConfigureAwait(false);
            var granted = new Microsoft.Data.SqlClient.SqlParameter("@granted", System.Data.SqlDbType.Int) { Direction = System.Data.ParameterDirection.Output };
            await context.Database.ExecuteSqlRawAsync(
                "EXEC @granted = sys.sp_getapplock @Resource = @resource, @LockMode = N'Exclusive', @LockOwner = N'Transaction', @LockTimeout = @timeout;",
                [
                    granted,
                    new Microsoft.Data.SqlClient.SqlParameter("@resource", ObjectLevelsLock),
                    new Microsoft.Data.SqlClient.SqlParameter("@timeout", ObjectLevelsLockTimeoutMs),
                ],
                ct).ConfigureAwait(false);
            if ((int)granted.Value! < 0)
            {
                throw new TimeoutException($"another sync was still ordering the objects after {ObjectLevelsLockTimeoutMs / 1000} seconds");
            }

            var levels = ComputeObjectLevels(await context.LineageEdges.AsNoTracking()
                .Select(e => new MovementFact(e.RepoId, e.Flow, e.ViaModule, e.Relation, e.ObjectKey))
                .ToListAsync(ct).ConfigureAwait(false));
            await ExecuteByKeysAsync(
                    followUp.Objects.Select(o => o.Key).Distinct(StringComparer.Ordinal).Where(key => !levels.ContainsKey(key)).ToList(),
                    chunk => context.Objects
                        .Where(o => chunk.Contains(o.Key) && o.Level != null)
                        .ExecuteUpdateAsync(s => s.SetProperty(o => o.Level, (int?)null), ct))
                .ConfigureAwait(false);

            // Grouped by level: there are few distinct ones, and an object whose depth did not change is not written.
            foreach (var group in levels.GroupBy(kv => kv.Value))
            {
                var levelValue = group.Key;
                await ExecuteByKeysAsync(
                        group.Select(kv => kv.Key).ToList(),
                        chunk => context.Objects
                            .Where(o => chunk.Contains(o.Key) && o.Level != levelValue)
                            .ExecuteUpdateAsync(s => s.SetProperty(o => o.Level, levelValue), ct))
                    .ConfigureAwait(false);
            }

            await transaction.CommitAsync(ct).ConfigureAwait(false);
        });


    /// <summary>Removes the objects a pass superseded: the weaker spelling of one it recorded under its full identity, one
    /// left under a server reference nothing spells any more, and a file or dataset node its repository let go of. Each goes
    /// only when no repository's edges name it. Returns how many went.</summary>
    private static async Task<int> RemoveSupersededObjectsAsync(CatalogDbContext context, EstateFollowUp followUp, CancellationToken ct)
    {
        var recorded = followUp.Objects.Select(o => o.Key).ToHashSet(StringComparer.Ordinal);

        // Identity healing: a key that now carries its database (or schema) supersedes the weaker key an
        // earlier sync recorded for the SAME object (a file-flow target keyed '<server>||<schema>|<name>'
        // before default-database resolution, for example). Objects are global and upsert-only for
        // cross-repo identity, but a weaker twin is not another repo's object, it is this object under a
        // partial key; delete it once no repo's edges reference it, so the explorer stops listing a
        // columnless duplicate. This pass's own edges only reference the keys it recorded, which are
        // excluded here, so a twin still live in THIS report is never deleted.
        var weakerTwins = followUp.Objects
            .SelectMany(o => new[]
            {
                string.IsNullOrWhiteSpace(o.Database) ? null : NodeKey.For(o.ServerRef, null, o.Schema, o.Name),
                string.IsNullOrWhiteSpace(o.Schema) ? null : NodeKey.For(o.ServerRef, o.Database, null, o.Name),
            })
            .OfType<string>()
            .Where(twin => !recorded.Contains(twin))
            .Distinct(StringComparer.Ordinal)
            .ToList();
        var superseded = 0;
        if (weakerTwins.Count > 0)
        {
            var stillReferenced = await SelectByKeysAsync(
                    weakerTwins,
                    chunk => context.LineageEdges
                        .Where(e => chunk.Contains(e.ObjectKey))
                        .Select(e => e.ObjectKey)
                        .Distinct()
                        .ToListAsync(ct))
                .ConfigureAwait(false);
            var deletable = weakerTwins.Except(stillReferenced, StringComparer.Ordinal).ToList();
            if (deletable.Count > 0)
            {
                superseded = await ExecuteByKeysAsync(
                        deletable, chunk => context.Objects
                            .Where(o => chunk.Contains(o.Key) && !context.LineageEdges.Any(e => e.ObjectKey == o.Key))
                            .ExecuteDeleteAsync(ct))
                    .ConfigureAwait(false);
                await ExecuteByKeysAsync(
                        deletable, chunk => context.ObjectColumns
                            .Where(c => chunk.Contains(c.ObjectKey) && !context.Objects.Any(o => o.Key == c.ObjectKey))
                            .ExecuteDeleteAsync(ct))
                    .ConfigureAwait(false);
            }
        }

        // The stale-spelling sweep, the second half of the twin cleanup: a weak (database-less) row recorded
        // under a server reference the estate no longer spells (a keyvault ref replaced by an env ref) can
        // never be derived as a twin of THIS report's keys, so the pass above cannot see it. Any non-file
        // database-less row that this report did not touch and that no repo's edges and no data-model
        // relationship reference anymore is residue of an older spelling, not an object: delete it, or the
        // explorer lists it under "(unresolved)" forever. Files stay: a file identity has no database by
        // design. The weak-row set is naturally small (identities pending resolution), so one unchunked read
        // of the keys is bounded.
        var staleWeakKeys = (await context.Objects
                .Where(o => o.Database == null && o.Kind != "File")
                .Select(o => o.Key)
                .ToListAsync(ct).ConfigureAwait(false))
            .Where(key => !recorded.Contains(key))
            .ToList();
        if (staleWeakKeys.Count > 0)
        {
            var edgeReferenced = await SelectByKeysAsync(
                    staleWeakKeys,
                    chunk => context.LineageEdges
                        .Where(e => chunk.Contains(e.ObjectKey))
                        .Select(e => e.ObjectKey)
                        .Distinct()
                        .ToListAsync(ct))
                .ConfigureAwait(false);
            // Two simple membership queries (per direction) instead of one SelectMany over both columns,
            // which EF cannot translate to SQL.
            var referencedAsFrom = await SelectByKeysAsync(
                    staleWeakKeys,
                    chunk => context.ObjectRelationships
                        .Where(r => chunk.Contains(r.FromObjectKey))
                        .Select(r => r.FromObjectKey)
                        .Distinct()
                        .ToListAsync(ct))
                .ConfigureAwait(false);
            var referencedAsTo = await SelectByKeysAsync(
                    staleWeakKeys,
                    chunk => context.ObjectRelationships
                        .Where(r => chunk.Contains(r.ToObjectKey))
                        .Select(r => r.ToObjectKey)
                        .Distinct()
                        .ToListAsync(ct))
                .ConfigureAwait(false);
            var relationshipReferenced = referencedAsFrom.Concat(referencedAsTo).ToList();
            var sweepable = staleWeakKeys
                .Except(edgeReferenced, StringComparer.Ordinal)
                .Except(relationshipReferenced, StringComparer.Ordinal)
                .ToList();
            if (sweepable.Count > 0)
            {
                superseded += await ExecuteByKeysAsync(
                        sweepable, chunk => context.Objects
                            .Where(o => chunk.Contains(o.Key) && !context.LineageEdges.Any(e => e.ObjectKey == o.Key))
                            .ExecuteDeleteAsync(ct))
                    .ConfigureAwait(false);
                await ExecuteByKeysAsync(
                        sweepable, chunk => context.ObjectColumns
                            .Where(c => chunk.Contains(c.ObjectKey) && !context.Objects.Any(o => o.Key == c.ObjectKey))
                            .ExecuteDeleteAsync(ct))
                    .ConfigureAwait(false);
            }
        }

        // The endpoint sweep: a file or dataset node exists only because a flow declares it (a folder a flow reads or
        // lands, a type a flow reads or writes). One this repository's edges named before, that this pass no longer
        // produces, and that no repository's edges reference any more, is residue of a declaration that changed (a folder
        // renamed, a location anchored differently, a mapping that fills another type): delete it, or the explorer keeps
        // listing a source nothing uses. Only nodes this repository let go of are considered, so a node another sync is
        // writing concurrently is never touched; an edge this pass preserved keeps its node.
        var droppedEndpoints = followUp.DroppedEndpoints.Where(key => !recorded.Contains(key)).ToList();
        if (droppedEndpoints.Count > 0)
        {
            var stillReferenced = await SelectByKeysAsync(
                    droppedEndpoints,
                    chunk => context.LineageEdges
                        .Where(e => chunk.Contains(e.ObjectKey))
                        .Select(e => e.ObjectKey)
                        .Distinct()
                        .ToListAsync(ct))
                .ConfigureAwait(false);
            var sweepable = droppedEndpoints.Except(stillReferenced, StringComparer.Ordinal).ToList();
            if (sweepable.Count > 0)
            {
                superseded += await ExecuteByKeysAsync(
                        sweepable, chunk => context.Objects
                            .Where(o => chunk.Contains(o.Key) && !context.LineageEdges.Any(e => e.ObjectKey == o.Key))
                            .ExecuteDeleteAsync(ct))
                    .ConfigureAwait(false);
                await ExecuteByKeysAsync(
                        sweepable, chunk => context.ObjectColumns
                            .Where(c => chunk.Contains(c.ObjectKey) && !context.Objects.Any(o => o.Key == c.ObjectKey))
                            .ExecuteDeleteAsync(ct))
                    .ConfigureAwait(false);
            }
        }

        return superseded;
    }

    /// <summary>The object kinds the forgetting pass never touches: file and dataset nodes have the endpoint sweep, and a
    /// subscriber is replaced with its repository's consumption side.</summary>
    private static readonly string[] NonDatabaseKinds =
        [EndpointFileKind, EndpointDatasetKind, nameof(Core.Lineage.LineageNodeKind.Subscriber)];

    /// <summary>
    /// The schemas the platform keeps its own tables in, which a connected pass leaves out of every database it
    /// inventories: the catalog's schema, which is SQLFlow's alone (no module may take it), so every object in it; and
    /// the model of each module database the host registered, whose schema may also hold data the module publishes.
    /// </summary>
    private IReadOnlyList<LineagePlatformSchema> PlatformSchemas(CatalogDbContext context)
    {
        var schemas = new List<LineagePlatformSchema>
        {
            new() { Schema = CatalogDbContext.SchemaName, HistoryTable = CatalogDatabase.MigrationsHistoryTable },
        };
        if (_moduleDatabases.Count > 0)
        {
            var connection = context.Database.GetDbConnection();
            schemas.AddRange(_moduleDatabases.Select(module => Modules.ModuleDatabases.PlatformSchema(module, connection)));
        }

        return schemas;
    }

    /// <summary>
    /// Runs <see cref="RemoveUnknownObjectsAsync"/> after a pass committed and adds its count to the pass's tally. It is
    /// housekeeping over a committed sync, so a failure (a deadlock past its retries, a timeout) is reported as a warning
    /// of the pass and left for the next sync, which removes the same objects.
    /// </summary>
    private static async Task<CatalogSyncResult> ForgetUnknownObjectsAsync(
        CatalogDbContext context, LineageReport report, DateTime nowUtc, CatalogSyncResult synced, CancellationToken ct)
    {
        try
        {
            return synced with { ObjectsRemoved = await RemoveUnknownObjectsAsync(context, report, nowUtc, ct).ConfigureAwait(false) };
        }
        catch (Exception ex) when (ex is System.Data.Common.DbException or DbUpdateException
                                       or Microsoft.EntityFrameworkCore.Storage.RetryLimitExceededException or TimeoutException)
        {
            return synced with
            {
                Warnings =
                [
                    .. synced.Warnings,
                    $"the objects nothing references any more were not removed this time ({SecretHygiene.RedactedMessage(ex)}); the next sync removes them.",
                ],
            };
        }
    }

    /// <summary>
    /// How long after it was last seen an object of a retired server reference is kept: long enough that nothing is raced
    /// while a repository or a person is midway through putting objects under a new reference, short enough that a renamed
    /// reference's objects leave with the first sync after that.
    /// </summary>
    internal static readonly TimeSpan RetiredServerGrace = TimeSpan.FromHours(1);

    /// <summary>
    /// Forgets the database objects nothing knows any more (docs/reference/concepts/shadow-catalog.md). Objects are global
    /// and outlive the pass that recorded them, so a table renamed, a view dropped, or a database no flow names any more
    /// would otherwise stay listed for good. An object goes when this pass did not record it, nothing in the catalog
    /// references it (an edge or a relationship of any repository, a report model's table, or what a person curated on it:
    /// a column approval, its AI context, a measure or a declared relationship), and either:
    /// <list type="bullet">
    /// <item>this pass read its server's database in full without finding it (<see cref="LineageReport.InventoriedServers"/>), or</item>
    /// <item>its server reference is retired: no active pipeline and no subscriber query of any repository names it, no edge
    /// touches any object of it, this pass's documents do not name it, and the object was last seen more than
    /// <see cref="RetiredServerGrace"/> ago.</item>
    /// </list>
    /// A server this pass could not read and that something still names keeps every object it had. Runs at read committed
    /// once the pass has committed, so this repository's new edges count as references; every delete re-checks its
    /// conditions, so a reference another sync commits meanwhile keeps its object. Returns how many objects went.
    /// </summary>
    internal static async Task<int> RemoveUnknownObjectsAsync(
        CatalogDbContext context, LineageReport report, DateTime nowUtc, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(report);

        var inventoried = report.InventoriedServers.ToHashSet(StringComparer.OrdinalIgnoreCase);

        // The server references something still names: this pass's documents, an active pipeline of any repository, a
        // subscriber query, or an edge onto one of the reference's objects.
        var named = report.Objects.Select(o => o.ServerRef).ToHashSet(StringComparer.OrdinalIgnoreCase);
        named.UnionWith(await context.Pipelines.AsNoTracking()
            .Where(p => p.Active && p.SourceServer != null)
            .Select(p => p.SourceServer!)
            .Distinct()
            .ToListAsync(ct).ConfigureAwait(false));
        named.UnionWith(await context.Pipelines.AsNoTracking()
            .Where(p => p.Active && p.TargetServer != null)
            .Select(p => p.TargetServer!)
            .Distinct()
            .ToListAsync(ct).ConfigureAwait(false));
        named.UnionWith(await context.SubscriberQueries.AsNoTracking()
            .Select(q => q.ServerRef)
            .Distinct()
            .ToListAsync(ct).ConfigureAwait(false));
        // A key begins with its server reference (NodeKey), so the edges alone say it, from their index. Asking the objects
        // whether an edge names them held one table while reading the other, in the opposite order to a pass's writes.
        named.UnionWith(await context.LineageEdges.AsNoTracking()
            .Select(e => e.ObjectKey.Substring(0, e.ObjectKey.IndexOf('|')))
            .Distinct()
            .ToListAsync(ct).ConfigureAwait(false));

        var retiredBefore = nowUtc - RetiredServerGrace;
        var candidates = await Unreferenced(context, nowUtc)
            .AsNoTracking()
            .Select(o => new { o.Key, o.ServerRef, o.LastSeenUtc })
            .ToListAsync(ct).ConfigureAwait(false);
        var forgotten = candidates
            .Where(o => inventoried.Contains(o.ServerRef) || (!named.Contains(o.ServerRef) && o.LastSeenUtc < retiredBefore))
            .Select(o => o.Key)
            .ToList();
        if (forgotten.Count == 0)
        {
            return 0;
        }

        var removed = await ExecuteByKeysAsync(
                forgotten, chunk => Unreferenced(context, nowUtc).Where(o => chunk.Contains(o.Key)).ExecuteDeleteAsync(ct))
            .ConfigureAwait(false);
        // A column row goes with its object; one whose object a reference kept above stays.
        await ExecuteByKeysAsync(
                forgotten,
                chunk => context.ObjectColumns
                    .Where(c => chunk.Contains(c.ObjectKey) && !context.Objects.Any(o => o.Key == c.ObjectKey))
                    .ExecuteDeleteAsync(ct))
            .ConfigureAwait(false);
        return removed;
    }

    /// <summary>The database objects a pass at <paramref name="nowUtc"/> did not record that nothing in the catalog
    /// references: no edge or relationship of any repository, no report model table, and nothing a person curated on it.</summary>
    private static IQueryable<CatalogObject> Unreferenced(CatalogDbContext context, DateTime nowUtc)
        => context.Objects.Where(o => !NonDatabaseKinds.Contains(o.Kind)
            && o.LastSeenUtc < nowUtc
            && !context.LineageEdges.Any(e => e.ObjectKey == o.Key)
            && !context.ObjectRelationships.Any(r => r.FromObjectKey == o.Key || r.ToObjectKey == o.Key)
            && !context.SubscriberModelTables.Any(t => t.ObjectKey == o.Key)
            && !context.ColumnPolicies.Any(p => p.ObjectKey == o.Key)
            && !context.SemanticObjects.Any(s => s.ObjectKey == o.Key)
            && !context.SemanticMeasures.Any(m => m.ObjectKey == o.Key)
            && !context.SemanticRelationships.Any(r => r.FromObjectKey == o.Key || r.ToObjectKey == o.Key));

    /// <summary>
    /// The offline object-body enrichment. A warehouse's engine-created objects (a transform view, a pre/arc
    /// table) never appear as authored CREATE DDL in the YAML, and their bodies are not read from a live
    /// catalog offline, so an offline sync would leave them identity-only skeletons: no code, no columns. But
    /// the exact T-SQL the engine ran was captured in each run's statement trace and persists in
    /// <see cref="CatalogRunStatement"/>. This pass re-parses the latest run's trace per active pipeline through
    /// the SAME extractor the lineage tiers use, and stamps each created object's generating script (the CREATE
    /// text) and interpreted column dictionary (parsed from the view's SELECT projection or the table's column
    /// definitions) onto its catalog row. Identity-first: only objects THIS report resolved are enriched, matched
    /// to the two-part names the generated DDL uses by an unambiguous (server reference, schema, name) key.
    /// Tier precedence is honored throughout: an Observed script or column set never overwrites a Derived one an
    /// earlier connected sync stored. Returns the number of column rows written.
    /// </summary>
    /// <summary>
    /// Groups a report's non-file objects by the database-less location key the engine's generated two-part DDL
    /// (`[schema].[name]`) resolves to, mapping each location to every object key that shares it. Several report
    /// objects legitimately share one location: identity resolution leaves both a database-qualified row and a
    /// database-less "unresolved" twin of the SAME physical table (one server reference, one schema, one name),
    /// and both must receive the enrichment. Genuine ambiguity, the same schema.name under two DIFFERENT databases
    /// on one server, cannot be resolved from a two-part name and is dropped (a wrong body is worse than a missing
    /// one); a qualified-plus-null pair is not that and is kept.
    /// </summary>
    internal static IReadOnlyDictionary<string, IReadOnlyList<string>> EnrichableLocations(
        IEnumerable<LineageObjectNode> objects)
    {
        ArgumentNullException.ThrowIfNull(objects);
        var result = new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal);
        foreach (var group in objects
                     .Where(o => o.Kind is not (Core.Lineage.LineageNodeKind.File or Core.Lineage.LineageNodeKind.Dataset))
                     .GroupBy(o => NodeKey.For(o.ServerRef, null, o.Schema, o.Name), StringComparer.Ordinal))
        {
            var distinctDatabases = group
                .Select(o => o.Database)
                .Where(d => !string.IsNullOrWhiteSpace(d))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Count();
            if (distinctDatabases > 1)
            {
                continue; // the same schema.name under two databases: not resolvable from a two-part name.
            }

            result[group.Key] = group.Select(o => o.Key).Distinct(StringComparer.Ordinal).ToList();
        }

        return result;
    }

    private static async Task ApplyObservedObjectScriptsAsync(
        CatalogDbContext context, Guid repoId, LineageReport report,
        IReadOnlyDictionary<string, CatalogObject> touchedObjects, DateTime nowUtc, PassColumns passColumns, CancellationToken ct)
    {
        // Index this report's non-file objects by the database-less location key the generated two-part DDL
        // (`[schema].[name]`) resolves to, one location to all the object keys that share it (see EnrichableLocations).
        var keysByLocation = EnrichableLocations(report.Objects);
        if (keysByLocation.Count == 0)
        {
            return;
        }

        // The objects still awaiting a generating script. Only an object some flow WRITES or CREATES can have a
        // generating statement in the trace, so a read-only source table is not sought (that both bounds the scan
        // and stops a never-created object from forcing a walk of the whole history). The scan below removes a
        // key once its creating statement is found, so it stops as soon as every written object is covered.
        var writtenKeys = report.Edges
            .Where(e => e.Relation is Core.Lineage.LineageRelation.Writes or Core.Lineage.LineageRelation.Creates)
            .Select(e => e.ObjectKey)
            .ToHashSet(StringComparer.Ordinal);
        var remaining = new HashSet<string>(
            keysByLocation.Values.SelectMany(keys => keys).Where(writtenKeys.Contains),
            StringComparer.Ordinal);
        if (remaining.Count == 0)
        {
            return;
        }

        // The active pipelines and the server each side of their generated SQL ran against (the target by
        // default; source-step statements ran on the source), so an artifact is attributed to the right server.
        // Read from the change tracker, not a fresh query: ApplyPipelinesAsync tracked this repo's whole
        // pipeline set (existing rows loaded, new rows added) but has not committed it yet, so a database query
        // inside this transaction would miss a pipeline added this pass.
        var pipelines = context.Pipelines.Local
            .Where(p => p.RepoId == repoId && p.Active)
            .GroupBy(p => p.Id)
            .ToDictionary(g => g.Key, g => (g.First().TargetServer, g.First().SourceServer));
        if (pipelines.Count == 0)
        {
            return;
        }

        // Every committed run of this repo, newest first: an object's generating statement is taken from the most
        // recent run that emitted it. This matters because the engine re-emits a `CREATE OR ALTER VIEW` on every
        // run but a `CREATE TABLE` only when the table is first created or its schema drifts, so a table's DDL
        // lives in an OLDER run than the latest one. Walking newest-first and stopping once every object is
        // covered captures both without reading more history than needed. Only committed runs are read (a run
        // discovered on disk THIS pass already contributed its artifacts through the lineage graph; this pass
        // serves the runs recorded by earlier write-backs, whose run.json is not on disk when the control plane
        // syncs a git checkout).
        var runs = (await context.Runs.AsNoTracking()
                .Where(r => r.RepoId == repoId)
                .Select(r => new { r.RunId, r.PipelineId, r.WrittenUtc })
                .ToListAsync(ct).ConfigureAwait(false))
            .Where(r => pipelines.ContainsKey(r.PipelineId))
            .OrderByDescending(r => r.WrittenUtc).ThenByDescending(r => r.RunId)
            .ToList();
        if (runs.Count == 0)
        {
            return;
        }

        var runIds = runs.Select(r => r.RunId).ToList();
        var statementsByRun = (await SelectByKeysAsync(
                    runIds,
                    chunk => context.RunStatements.AsNoTracking()
                        .Where(s => chunk.Contains(s.RunId))
                        .Select(s => new { s.RunId, s.Ordinal, s.Step, s.Sql })
                        .ToListAsync(ct))
                .ConfigureAwait(false))
            .GroupBy(s => s.RunId)
            .ToDictionary(g => g.Key, g => g.OrderBy(s => s.Ordinal).ToList());
        if (statementsByRun.Count == 0)
        {
            return;
        }

        // The generating script and column set discovered per resolved object key. First observation wins, and
        // the scan is newest-first, so the newest emission of each object's DDL is the one kept.
        var scripts = new Dictionary<string, CollectedObjectArtifact>(StringComparer.Ordinal);
        var columnsByKey = new Dictionary<string, IReadOnlyList<Core.Lineage.LineageColumn>>(StringComparer.Ordinal);

        void Fold(string? serverRef, IReadOnlyList<string> sql, string label)
        {
            if (string.IsNullOrWhiteSpace(serverRef) || sql.Count == 0)
            {
                return;
            }

            // GO-joined into one script so the engine's created-then-read-then-dropped staging dissolves across
            // statements exactly as it executed, mirroring the observed run-trace collector.
            var script = string.Join($"{Environment.NewLine}GO{Environment.NewLine}", sql);
            var deps = TSqlLineageExtractor.Extract(script, label);
            foreach (var artifact in ScriptFactBuilder.ObjectArtifacts(deps, serverRef, Core.Lineage.LineageTier.Observed, minimumParts: 2))
            {
                var location = NodeKey.For(artifact.ServerRef, null, artifact.Schema, artifact.Name);
                if (string.IsNullOrWhiteSpace(artifact.Script) || !keysByLocation.TryGetValue(location, out var objectKeys))
                {
                    continue;
                }

                // Every object at this location is the same physical table (a resolved row and its database-less
                // twin), so the one generating statement enriches all of them. Capture only those still awaiting
                // it, so the newest emission wins and the scan can stop once all are covered.
                foreach (var objectKey in objectKeys)
                {
                    if (!remaining.Remove(objectKey))
                    {
                        continue;
                    }

                    scripts[objectKey] = artifact;
                    if (artifact.Columns.Count > 0)
                    {
                        columnsByKey[objectKey] = artifact.Columns;
                    }
                }
            }
        }

        foreach (var run in runs)
        {
            if (remaining.Count == 0)
            {
                break;
            }

            if (!statementsByRun.TryGetValue(run.RunId, out var runStatements))
            {
                continue;
            }

            var pipeline = pipelines[run.PipelineId];
            var sourceSql = new List<string>();
            var targetSql = new List<string>();
            foreach (var statement in runStatements)
            {
                if (string.IsNullOrWhiteSpace(statement.Sql))
                {
                    continue;
                }

                (statement.Step.StartsWith("source.", StringComparison.OrdinalIgnoreCase) ? sourceSql : targetSql)
                    .Add(statement.Sql);
            }

            Fold(pipeline.TargetServer, targetSql, $"{run.PipelineId}/trace/target");
            Fold(pipeline.SourceServer ?? pipeline.TargetServer, sourceSql, $"{run.PipelineId}/trace/source");
        }

        // Stamp the generating script onto each resolved object, redacted (a generated statement can embed a
        // literal credential) and never over a higher-tier script an earlier connected sync stored.
        foreach (var (objectKey, artifact) in scripts)
        {
            if (!touchedObjects.TryGetValue(objectKey, out var row)
                || TierRank(nameof(Core.Lineage.LineageTier.Observed)) < TierRank(row.ScriptTier))
            {
                continue;
            }

            row.Script = NullIfBlank(SecretHygiene.RedactedMessage(artifact.Script!));
            row.ScriptTier = nameof(Core.Lineage.LineageTier.Observed);
            row.ScriptUpdatedUtc = nowUtc;
        }

        // Offer each resolved object's parsed columns to the pass, which writes them under the same tier precedence as
        // the report's own: an Observed set never overwrites a Derived one.
        foreach (var (objectKey, columns) in columnsByKey)
        {
            passColumns.Offer(objectKey, nameof(Core.Lineage.LineageTier.Observed), columns);
        }
    }

    /// <summary>One type change a run made to a target column, as the column dictionary replays it.</summary>
    private sealed record AppliedTypeChange(string ObjectKey, string Column, string FromType, string ToType, DateTime OccurredUtc, long Id);

    /// <summary>
    /// Brings a column dictionary read from what a run once executed (a CREATE TABLE in its trace, or what a flow
    /// declares) up to the type changes runs have made since (<see cref="CatalogColumnTypeChange"/>): each change made to a
    /// target column, oldest first, turns a column whose type is still the one the change was from into the one it was to,
    /// so a re-read never moves a column back to the type it was created with. A column read live (Derived) is the
    /// database's own type and is left as read; a column whose type no change starts from (the table was created again
    /// since, say) keeps the type it was read with. The changes are the catalog's and this pass's own, not yet saved.
    /// </summary>
    private static async Task ReplayAppliedTypeChangesAsync(
        CatalogDbContext context, IReadOnlyList<CatalogObjectColumn> rows, CancellationToken ct)
    {
        var derived = nameof(Core.Lineage.LineageTier.Derived);
        var keys = rows
            .Where(r => r.Tier != derived && r.DataType is not null)
            .Select(r => r.ObjectKey)
            .Distinct(StringComparer.Ordinal)
            .ToList();
        if (keys.Count == 0)
        {
            return;
        }

        var target = Core.Model.TypeChangeReport.TargetLayer;
        var applied = nameof(Core.Model.TypeChangeStatus.Applied);
        var resumed = nameof(Core.Model.TypeChangeStatus.Resumed);
        var stored = await SelectByKeysAsync(
                keys,
                chunk => context.ColumnTypeChanges.AsNoTracking()
                    .Where(c => chunk.Contains(c.ObjectKey) && c.Layer == target && (c.Status == applied || c.Status == resumed))
                    .Select(c => new AppliedTypeChange(c.ObjectKey, c.ColumnName, c.FromType, c.ToType, c.OccurredUtc, c.Id))
                    .ToListAsync(ct))
            .ConfigureAwait(false);
        var keySet = keys.ToHashSet(StringComparer.Ordinal);
        var pending = context.ColumnTypeChanges.Local
            .Where(c => keySet.Contains(c.ObjectKey) && c.Layer == target && (c.Status == applied || c.Status == resumed))
            .Select(c => new AppliedTypeChange(c.ObjectKey, c.ColumnName, c.FromType, c.ToType, c.OccurredUtc, long.MaxValue));
        if (stored.Count == 0 && !pending.Any())
        {
            return;
        }

        var byColumn = stored.Concat(pending)
            .GroupBy(c => (c.ObjectKey, Column: c.Column.ToUpperInvariant()))
            .ToDictionary(g => g.Key, g => g.OrderBy(c => c.OccurredUtc).ThenBy(c => c.Id).ToList());
        foreach (var row in rows)
        {
            if (row.Tier == derived || row.DataType is null
                || !byColumn.TryGetValue((row.ObjectKey, row.Name.ToUpperInvariant()), out var changes))
            {
                continue;
            }

            foreach (var change in changes)
            {
                if (SameType(row.DataType, change.FromType))
                {
                    row.DataType = change.ToType;
                }
            }
        }
    }

    /// <summary>Whether two renderings name the same type: case and spacing aside (<c>DECIMAL(18, 2)</c> is
    /// <c>decimal(18,2)</c>).</summary>
    private static bool SameType(string left, string right)
        => string.Equals(
            string.Concat(left.Where(c => !char.IsWhiteSpace(c))),
            string.Concat(right.Where(c => !char.IsWhiteSpace(c))),
            StringComparison.OrdinalIgnoreCase);

    /// <summary>The authority ordering of a column/definition tier: Derived (live) beats Observed (parsed from
    /// a run) beats Declared. An unknown or blank tier ranks below all, so it never blocks a real refresh.</summary>
    private static int TierRank(string? tier) => tier switch
    {
        nameof(Core.Lineage.LineageTier.Derived) => 2,
        nameof(Core.Lineage.LineageTier.Observed) => 1,
        nameof(Core.Lineage.LineageTier.Declared) => 0,
        _ => -1,
    };

    /// <summary>One lineage fact reduced to what the object-level computation needs: which flow (repo-scoped)
    /// or module related to which object, and how. Flows are grouped by (repo, flow) because flow names are
    /// only unique within a repo.</summary>
    private sealed record MovementFact(Guid RepoId, string? Flow, string? ViaModule, string Relation, string ObjectKey);

    /// <summary>
    /// Computes every object's depth in the data-movement graph the facts describe, mirroring how the GUI's
    /// object lineage graph is built: data moves from each object a flow reads to each table it writes, a
    /// module-derived read connects a VIEW to its base table (a view target is fed by its base, never by the
    /// file the flow read) and a derived dataset to what it is derived from (the flow reading the dataset is fed
    /// by the dataset, never by its sources directly), and a <c>Requires</c> fact is a code dependency that moves
    /// no data. Levels are a
    /// longest-path layering with cycles broken first (a DFS drops the edges that close a cycle, so a flow that
    /// reads a view derived from its own output still levels cleanly): 0 for a source nothing produces, and one
    /// more than the deepest producer otherwise. Objects that take part in no movement get no entry.
    /// </summary>
    private static Dictionary<string, int> ComputeObjectLevels(IEnumerable<MovementFact> facts)
    {
        var byFlow = new Dictionary<(Guid RepoId, string Flow), (List<string> Reads, List<string> Writes)>();
        var moduleReads = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        var writtenKeys = new HashSet<string>(StringComparer.Ordinal);
        foreach (var fact in facts)
        {
            if (!string.IsNullOrEmpty(fact.Flow))
            {
                if (!byFlow.TryGetValue((fact.RepoId, fact.Flow), out var group))
                {
                    group = (new List<string>(), new List<string>());
                    byFlow[(fact.RepoId, fact.Flow)] = group;
                }

                if (fact.Relation == nameof(Core.Lineage.LineageRelation.Reads))
                {
                    // What a flow inherits through a derived dataset moves through that dataset, which the flow reads
                    // in its own right, so the source is not also a direct input of the flow.
                    if (fact.ViaModule is null || !fact.ViaModule.StartsWith(ServerIdentity.DatasetPrefix, StringComparison.Ordinal))
                    {
                        group.Reads.Add(fact.ObjectKey);
                    }
                }
                else if (fact.Relation is nameof(Core.Lineage.LineageRelation.Writes)
                         or nameof(Core.Lineage.LineageRelation.Creates))
                {
                    group.Writes.Add(fact.ObjectKey);
                    writtenKeys.Add(fact.ObjectKey);
                }
            }
            else if (fact.ViaModule is { Length: > 0 } module
                     && fact.Relation == nameof(Core.Lineage.LineageRelation.Reads))
            {
                if (!moduleReads.TryGetValue(module, out var bases))
                {
                    bases = new HashSet<string>(StringComparer.Ordinal);
                    moduleReads[module] = bases;
                }

                bases.Add(fact.ObjectKey);
            }
        }

        // A view is a module a flow also writes/creates; a procedure is only required, so it stays out. A derived
        // dataset is fed by what it is derived from exactly as a view is by its base, with no flow writing it.
        var viewKeys = new HashSet<string>(
            moduleReads.Keys.Where(key => writtenKeys.Contains(key) || key.StartsWith(ServerIdentity.DatasetPrefix, StringComparison.Ordinal)),
            StringComparer.Ordinal);

        var outgoing = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        var inDegree = new Dictionary<string, int>(StringComparer.Ordinal);
        var seenPairs = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        void AddMovement(string source, string target)
        {
            if (source == target)
            {
                return;
            }

            if (!seenPairs.TryGetValue(source, out var targets))
            {
                targets = new HashSet<string>(StringComparer.Ordinal);
                seenPairs[source] = targets;
            }

            if (!targets.Add(target))
            {
                return;
            }

            if (!outgoing.TryGetValue(source, out var list))
            {
                list = new List<string>();
                outgoing[source] = list;
            }

            list.Add(target);
            outgoing.TryAdd(target, new List<string>());
            inDegree[source] = inDegree.TryGetValue(source, out var s) ? s : 0;
            inDegree[target] = inDegree.TryGetValue(target, out var t) ? t + 1 : 1;
        }

        foreach (var group in byFlow.Values)
        {
            foreach (var read in group.Reads)
            {
                foreach (var write in group.Writes)
                {
                    if (!viewKeys.Contains(write))
                    {
                        AddMovement(read, write);
                    }
                }
            }
        }

        foreach (var (view, bases) in moduleReads)
        {
            if (viewKeys.Contains(view))
            {
                foreach (var baseKey in bases)
                {
                    AddMovement(baseKey, view);
                }
            }
        }

        // Break cycles: an iterative DFS marks every edge that closes back onto its own stack; those edges are
        // excluded below, so the remainder is a DAG. Nodes with the fewest inbound edges root the DFS first so
        // cycles break in the natural flow direction, and the ordering is deterministic (ordinal key tiebreak).
        var backTargets = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        var state = new Dictionary<string, int>(StringComparer.Ordinal); // 1 = on the DFS stack, 2 = finished
        var roots = outgoing.Keys
            .OrderBy(id => inDegree[id])
            .ThenBy(id => id, StringComparer.Ordinal)
            .ToList();
        foreach (var root in roots)
        {
            if (state.ContainsKey(root))
            {
                continue;
            }

            var stack = new List<(string Id, int Next)> { (root, 0) };
            state[root] = 1;
            while (stack.Count > 0)
            {
                var (id, next) = stack[^1];
                var children = outgoing[id];
                if (next < children.Count)
                {
                    stack[^1] = (id, next + 1);
                    var child = children[next];
                    if (state.TryGetValue(child, out var childState))
                    {
                        if (childState == 1)
                        {
                            if (!backTargets.TryGetValue(id, out var targets))
                            {
                                targets = new HashSet<string>(StringComparer.Ordinal);
                                backTargets[id] = targets;
                            }

                            targets.Add(child);
                            inDegree[child]--;
                        }
                    }
                    else
                    {
                        state[child] = 1;
                        stack.Add((child, 0));
                    }
                }
                else
                {
                    state[id] = 2;
                    stack.RemoveAt(stack.Count - 1);
                }
            }
        }

        // Longest-path layering over the acyclic remainder: a node sits one level below its deepest producer.
        var levels = new Dictionary<string, int>(StringComparer.Ordinal);
        var queue = new List<string>();
        foreach (var id in outgoing.Keys)
        {
            if (inDegree[id] == 0)
            {
                levels[id] = 0;
                queue.Add(id);
            }
        }

        for (var head = 0; head < queue.Count; head++)
        {
            var id = queue[head];
            var level = levels[id];
            foreach (var child in outgoing[id])
            {
                if (backTargets.TryGetValue(id, out var backs) && backs.Contains(child))
                {
                    continue;
                }

                levels[child] = Math.Max(levels.TryGetValue(child, out var existing) ? existing : 0, level + 1);
                if (--inDegree[child] == 0)
                {
                    queue.Add(child);
                }
            }
        }

        return levels;
    }

    /// <summary>Runs a keyed membership query per <see cref="KeyChunkSize"/> chunk and unions the rows, so a
    /// large key set never approaches SQL Server's per-command parameter limit. The chunks partition the keys,
    /// so per-chunk results combine without cross-chunk duplicates.</summary>
    private static async Task<List<TRow>> SelectByKeysAsync<TKey, TRow>(
        IReadOnlyList<TKey> keys, Func<TKey[], Task<List<TRow>>> query)
    {
        var rows = new List<TRow>();
        foreach (var chunk in keys.Chunk(KeyChunkSize))
        {
            rows.AddRange(await query(chunk).ConfigureAwait(false));
        }

        return rows;
    }

    /// <summary>Runs a keyed bulk write per <see cref="KeyChunkSize"/> chunk and sums the affected row counts.</summary>
    private static async Task<int> ExecuteByKeysAsync<TKey>(IReadOnlyList<TKey> keys, Func<TKey[], Task<int>> write)
    {
        var affected = 0;
        foreach (var chunk in keys.Chunk(KeyChunkSize))
        {
            affected += await write(chunk).ConfigureAwait(false);
        }

        return affected;
    }

    /// <summary>Serializes an already-parsed flow document into the queryable, secret-redacted definition JSON.
    /// A serialization failure degrades to an empty definition with a warning (the definition is an enrichment,
    /// never a reason to fail the sync).</summary>
    /// <summary>
    /// The content hash a pipeline row keeps to tell whether its flow changed: the SHA-256 of the (redacted) YAML, or, for
    /// a flow that lists SQL module files (<c>sqlModules:</c>), of the YAML followed by each file's path and the digest of
    /// its bytes. A module file is part of the flow, so editing only the <c>.sql</c> changes the flow; a flow that lists
    /// none keeps the hash it always had. A file that is missing or unreadable enters the hash as such (and is warned),
    /// so the flow changes again once it is there.
    /// </summary>
    internal static string PipelineContentHash(string yaml, FlowDocument? document, string fullPath, List<string> warnings)
    {
        if (document is null || document.SqlModules.Count == 0)
        {
            return CatalogProjection.Hash(yaml);
        }

        var content = new System.Text.StringBuilder(yaml);
        foreach (var module in document.SqlModules)
        {
            string digest;
            try
            {
                digest = SqlFlow.SqlServer.SqlModules.SqlModuleFiles.Digest(fullPath, module.Path);
                if (digest == "missing")
                {
                    warnings.Add($"'{fullPath}': sqlModules names '{module.Path}', which is not there; a run of the flow will refuse it.");
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                warnings.Add($"'{fullPath}': sqlModules file '{module.Path}' could not be read ({SecretHygiene.RedactedMessage(ex)}).");
                digest = "unreadable";
            }

            content.Append('\n').Append("sqlModule ").Append(module.Path).Append(' ').Append(digest);
        }

        return CatalogProjection.Hash(content.ToString());
    }

    private static string SerializeDefinition(FlowDocument document, string fullPath, List<string> warnings)
    {
        try
        {
            var json = JsonSerializer.Serialize(document, document.GetType(), DefinitionJsonOptions);
            return SecretHygiene.RedactedMessage(json);
        }
        catch (Exception ex) when (ex is JsonException or NotSupportedException)
        {
            warnings.Add($"'{fullPath}' could not be serialized for the catalog definition ({SecretHygiene.RedactedMessage(ex)}); stored without it.");
            return string.Empty;
        }
    }

    /// <summary>Reads a flow document's text, or null when it is gone, too large, or unreadable (the caller skips
    /// it without overwriting any existing row). A removed-since-scan file is reported clearly.</summary>
    private static string? ReadYaml(string fullPath, string relativePath, List<string> warnings)
    {
        try
        {
            if (!File.Exists(fullPath))
            {
                warnings.Add($"'{relativePath}' was not found when reading its text (removed during the sync?); left unchanged.");
                return null;
            }

            var length = new FileInfo(fullPath).Length;
            if (length > MaxYamlBytes)
            {
                warnings.Add($"'{relativePath}' is {length} bytes, over the {MaxYamlBytes}-byte limit; skipped.");
                return null;
            }

            return File.ReadAllText(fullPath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            warnings.Add($"'{relativePath}' could not be read ({SecretHygiene.RedactedMessage(ex)}); left unchanged.");
            return null;
        }
    }

    /// <summary>Every <c>run.json</c> under a <c>.sqlflow/runs</c> tree in the estate.</summary>
    private static IEnumerable<string> EnumerateRunArtifacts(string root)
    {
        if (!Directory.Exists(root))
        {
            return [];
        }

        return Directory.EnumerateFiles(root, "run.json", SearchOption.AllDirectories)
            .Where(f => f.Replace('\\', '/').Contains("/.sqlflow/runs/", StringComparison.OrdinalIgnoreCase));
    }

    private static string Normalize(string path) => path.Replace('\\', '/');

    private static string? NullIfBlank(string? value) => string.IsNullOrWhiteSpace(value) ? null : value;

    /// <summary>
    /// The spelling a stored name keeps: <paramref name="incoming"/>, unless it only spells <paramref name="stored"/> in
    /// another case and this pass did not read the object's database live. The key folds case, so both spellings name one
    /// object; the live database is the authority on how it spells its names, and any other pass (an offline one, or one
    /// spelling a two-part name from a connection string) keeps what is stored rather than flip it each sync.
    /// </summary>
    internal static string? Respelled(string? stored, string? incoming, bool readLive)
        => !readLive && stored is not null && incoming is not null && string.Equals(stored, incoming, StringComparison.OrdinalIgnoreCase)
            ? stored
            : incoming;
}
