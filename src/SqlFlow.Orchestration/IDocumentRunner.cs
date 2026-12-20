using SqlFlow.Core.Abstractions;
using SqlFlow.Core.Ingestion;
using SqlFlow.Core.Runs;
using SqlFlow.Core.Secrets;

namespace SqlFlow.Orchestration;

/// <summary>Run-time options threaded into a single document run, the subset that matters when a batch drives a
/// member (the rest of the CLI's run flags are presentation concerns).</summary>
public sealed record DocumentExecutionOptions
{
    public RunLogLevel LogLevel { get; init; } = RunLogLevel.Info;

    /// <summary>Force fresh health-check models (the hc <c>--retrain</c> switch).</summary>
    public bool Retrain { get; init; }

    /// <summary>Push a source-control snapshot to its remote (the scm default; false is <c>--no-push</c>).</summary>
    public bool ScmPush { get; init; } = true;

    /// <summary>Script and write a source-control snapshot without committing (the scm <c>--dry-run</c>).</summary>
    public bool ScmDryRun { get; init; }

    /// <summary>Where the live run log is echoed, line by line; null keeps it to the run-history file only. A
    /// single CLI run echoes to the console; a batch leaves this null so concurrent members do not interleave
    /// on the console (each member's log still lands in its own run folder).</summary>
    public Action<string>? Echo { get; init; }

    /// <summary>An orchestrator-assigned run id stamped on the run instead of the runner minting its own. The
    /// control-plane trigger hands this id back before the run executes, so the recorded run resolves at
    /// <c>GET /api/v1/runs/{id}</c>. Null mints a fresh id (every direct CLI run), so existing behavior is
    /// unchanged. Threaded into each kind's runner through the single execution path.</summary>
    public Guid? RunId { get; init; }

    /// <summary>Which flow of the document to execute, for documents that expand into more than one pipeline
    /// (an ingestion document with an embedded <c>healthCheck:</c> block derives a sibling hc flow). The node
    /// worker passes the claimed run's flow name and a batch passes each member's name, so the derived check
    /// executes from the same file as its parent load. Null (every plain CLI run) executes the document's
    /// primary flow. On an ingestion document a set name must match the flow or its derived check; anything
    /// else is refused rather than silently running the wrong flow.</summary>
    public string? FlowName { get; init; }

    /// <summary>Per-run substitution parameters (full load, backfill window, file pattern): trigger-time
    /// operational overrides applied by the engine for this run only. Defaults to
    /// <see cref="RunParameters.None"/>, which changes nothing.</summary>
    public RunParameters Parameters { get; init; } = RunParameters.None;

    /// <summary>The downstream (next) table the incremental watermark probe should read instead of the flow's
    /// own target, resolved from lineage by the control plane for a flow that opts in with
    /// <c>incremental.watermarkFromDownstream</c>. Null (the default, and every direct CLI run) leaves the probe
    /// on the flow's own target. Threaded into the ingestion runner through the single execution path.</summary>
    public RelationalObject? WatermarkSourceTable { get; init; }

    /// <summary>The control plane's consolidation verdict for a file flow's chained landing target
    /// (<c>load.resetWhenConsolidated</c>): whether every flow that directly reads the landing's typed view has
    /// completed a successful run since this flow's last successful load, so the engine may truncate the landing
    /// table before this run's load. Resolved from the catalog's lineage and run ledger by the node, which is
    /// the tier that has them; null (the default, and every direct CLI run) never resets. Threaded into the file
    /// flow runner through the single execution path.</summary>
    public LandingReset? LandingReset { get; init; }

    /// <summary>Receives each generated SQL statement as the run executes it, for live persistence (the node
    /// streams the trace into the catalog during the run). Null (the default) records nothing live, so a direct
    /// CLI run is unchanged; the trace is still written to the artifact and projected at completion.</summary>
    public IRunStatementSink? StatementSink { get; init; }

    /// <summary>Receives every canonical run event as it happens (file progress, resolved watermarks, engine
    /// decisions, stage summaries, warnings), for live persistence: the node streams them into the catalog so
    /// the run detail's Events view updates while the run executes. Null (the default, and every direct CLI run)
    /// records nothing live; the events are still collected into the run.json <c>events</c> array and projected
    /// at completion, so the artifact stays authoritative either way.</summary>
    public IFlowEventSink? EventSink { get; init; }

    /// <summary>Where the executed document came from, in words an operator reads (the commit and the folder it was
    /// checked out to, the catalog snapshot, or the synced copy the run read), set by the node worker for a run it
    /// executes. When set it is the first event of the run (see <see cref="CreateEventCollector"/>), so a trace says
    /// which version of the flow and its sibling files ran before it says anything else. Null (every direct CLI run,
    /// which runs the file it was given) adds nothing.</summary>
    public string? Origin { get; init; }

    /// <summary>What the executed document says that the run will not do (<c>FlowDocument.Notices</c>): each is a warning at
    /// the head of the run's trace, so a key its loader reads past is seen on the run it did nothing for. Set by the document
    /// executor from the document it runs.</summary>
    public IReadOnlyList<string> Notices { get; init; } = [];

    /// <summary>The git commit of the repository the executed document was read at, when the run is pinned to one: set by
    /// the node worker from the run's pin, whether it ran the catalog's snapshot of that commit's flow file or a checkout
    /// of the commit. An executor that records what a run did can name the version of the estate it did it under without
    /// reading <see cref="Origin"/>'s words. Null for an unpinned run, which reads the node's synced copy as it stands, and
    /// for every direct CLI run, which runs the file it was given.</summary>
    public string? Commit { get; init; }

    /// <summary>
    /// The collector that gathers this run's events into the <c>run.json</c> <c>events</c> array and forwards each to
    /// <see cref="EventSink"/>, with <see cref="Origin"/> already published as its first event. Every executor builds
    /// its run's collector here, so the origin line leads every kind's trace, and the live feed and the artifact count
    /// the same events in the same order (the completion projection appends the artifact's events past the live
    /// feed's last ordinal, so the two must agree).
    /// </summary>
    public RunEventCollector CreateEventCollector()
    {
        var events = new RunEventCollector(EventSink);
        if (!string.IsNullOrWhiteSpace(Origin))
        {
            events.Publish(new SqlFlow.Core.Model.FlowEvent { RunId = RunId ?? Guid.Empty, FlowName = FlowName, Message = Origin, Stage = "run.origin" });
        }

        foreach (var notice in Notices)
        {
            events.Publish(new SqlFlow.Core.Model.FlowEvent
            {
                RunId = RunId ?? Guid.Empty, FlowName = FlowName, Message = notice, Stage = NoticeStage,
                Level = SqlFlow.Core.Model.FlowEventLevel.Warning,
            });
        }

        // A run that carries supplied references says on its trace where each reference it resolves takes its value: the
        // configuration the control plane supplied, or the node's own environment. Names only, once each, bounded.
        SuppliedReferences.ReportTo(use => events.Publish(new SqlFlow.Core.Model.FlowEvent
        {
            RunId = RunId ?? Guid.Empty, FlowName = FlowName, Message = use.Describe(), Stage = ReferenceStage,
        }));

        return events;
    }

    /// <summary>The stage of the trace lines that say what the document asks for and the run will not do.</summary>
    public const string NoticeStage = "run.document";

    /// <summary>The stage of the trace lines that say where a run's references take their values.</summary>
    public const string ReferenceStage = "run.reference";

    /// <summary>Who asked for this run, so an executor can attribute what the run does: as the catalog recorded it for a
    /// node run (the caller's subject for a trigger, <c>schedule:&lt;name&gt;</c> for a schedule's fire), and the local
    /// account (<see cref="RunActors.LocalAccount"/>) for a direct CLI run and its batch members. Null only for a run
    /// enqueued before its requester was recorded.</summary>
    public string? Actor { get; init; }

    /// <summary>Spreads part of the run's work across member runs of the same flow executing beside it (see
    /// <see cref="IRunFanOut"/>). Null when the run has no dispatcher to enqueue members through: every direct CLI run
    /// and every batch member.</summary>
    public IRunFanOut? FanOut { get; init; }
}

/// <summary>The uniform outcome of running one flow document, whatever its kind. The batch needs only the
/// terminal facts; the kind-specific detail already lives in the member's own run-history folder.</summary>
public sealed record DocumentRunOutcome
{
    public required string FlowName { get; init; }

    public required string FlowKind { get; init; }

    public required bool Success { get; init; }

    public string? Error { get; init; }

    public Guid RunId { get; init; }

    public string? RunDirectory { get; init; }

    public double DurationSeconds { get; init; }
}

/// <summary>
/// Runs one flow document end to end (build the runner, execute, write the run-history artifacts) and returns a
/// uniform outcome. This is the single execution pathway shared by the CLI's <c>run</c> verb and the batch
/// orchestrator, so a batch member runs through exactly the same code as a directly-invoked flow.
/// </summary>
public interface IDocumentRunner
{
    /// <param name="flowFile">The absolute path to the member flow document.</param>
    /// <param name="options">Run-time options threaded into the run (log level, retrain, scm push/dry-run).</param>
    /// <param name="ct">Cancellation for the run.</param>
    Task<DocumentRunOutcome> RunAsync(string flowFile, DocumentExecutionOptions options, CancellationToken ct = default);
}
