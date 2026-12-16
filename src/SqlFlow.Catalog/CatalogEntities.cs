namespace SqlFlow.Catalog;

/// <summary>
/// The lifecycle states a <see cref="CatalogRun"/> moves through, stored as a short lowercase string so the value
/// is self-describing in the database and filterable with a plain equality predicate (no enum mapping). A
/// control-plane run is <c>queued</c> -> <c>running</c> -> <c>succeeded</c>/<c>failed</c>, or <c>cancelled</c> if
/// it is cancelled while still queued.
/// </summary>
public static class RunStatuses
{
    public const string Queued = "queued";
    public const string Running = "running";
    public const string Succeeded = "succeeded";
    public const string Failed = "failed";
    public const string Cancelled = "cancelled";

    /// <summary>A group member that was never run because a flow it depends on (transitively) failed or was
    /// cancelled earlier in the same run group. Terminal and unsuccessful, but distinct from <c>failed</c>: this
    /// run did not itself execute or error, it was passed over so a broken upstream is not fed downstream.</summary>
    public const string Skipped = "skipped";

    /// <summary>The terminal states; a run in one of these is finished and will not change.</summary>
    public static bool IsTerminal(string status)
        => status is Succeeded or Failed or Cancelled or Skipped;
}

/// <summary>The provenance of a <see cref="CatalogPipelineColumn"/>, stored as a short lowercase string (same
/// convention as <see cref="RunStatuses"/>) so the value is self-describing and filterable with plain equality.</summary>
public static class PipelineColumnKinds
{
    /// <summary>Authored in the flow YAML (the source of truth), projected on every pipeline sync.</summary>
    public const string Declared = "declared";

    /// <summary>Inferred by a run from the loaded raw data (a type-inference report), projected per run.</summary>
    public const string Detected = "detected";
}

/// <summary>
/// One source repository synced into the catalog. Several git repos can sync into one catalog database, so the
/// GUI and queries span repos: every pipeline and run is attributed to its repo. Identity is stable from the
/// repo name, so re-syncing the same repo updates its row rather than duplicating it.
/// </summary>
public class CatalogRepo
{
    public Guid Id { get; set; }

    public string Name { get; set; } = string.Empty;

    public string? RemoteUrl { get; set; }

    /// <summary>The local path that was synced (informational).</summary>
    public string? RootPath { get; set; }

    public DateTime FirstSeenUtc { get; set; }

    public DateTime LastSyncUtc { get; set; }

    /// <summary>The fingerprint of the subscriber libraries and report specifications the stored lineage was last
    /// computed from, or null before any sync recorded one. A sync whose fingerprint differs recomputes the graph even
    /// when no flow changed, which is what applies an edited <c>subscribers.yaml</c>, a newly committed report
    /// specification, or a report uploaded to the semantic layer.</summary>
    public string? SubscriberInputHash { get; set; }
}

/// <summary>
/// One pipeline in the shadow catalog: a YAML flow document from the git estate mapped into a row. Git/YAML is
/// the source of truth; this is a synchronized read-model for the GUI and for cross-file / cross-repo queries.
/// The hot dimensions (kind, batch, source/target server) are columns; the FULL definition is kept in
/// <c>DefinitionJson</c> (the parsed flow, normalized to JSON) so any field is queryable with SQL Server's
/// JSON functions across every file and repo, and in <c>Yaml</c> (the original text) for display. Both are
/// secret-redacted on the way in. <c>Id</c> is the flow's stable identity (the deterministic GUID the
/// engine derives from the name), so runs join to it with no run-time database round-trip.
/// </summary>
/// <summary>The catalog spellings of a flow's execution mode (the YAML <c>mode:</c>), stored as a string so the
/// column reads plainly in SQL. Mapped from <c>SqlFlow.Core.Runs.ExecutionMode</c> at sync time.</summary>
public static class PipelineExecutionModes
{
    public const string Auto = "auto";

    public const string Manual = "manual";

    /// <summary>Deactivated: a retired pipeline that automatic execution (schedule fires, node/batch group
    /// expansion) must never pick up; still runnable by a direct trigger.</summary>
    public const string Disabled = "disabled";

    /// <summary>The stored spelling of a core execution mode.</summary>
    public static string From(Core.Runs.ExecutionMode mode) => mode switch
    {
        Core.Runs.ExecutionMode.Manual => Manual,
        Core.Runs.ExecutionMode.Disabled => Disabled,
        _ => Auto,
    };
}

/// <summary>The catalog spellings of a flow's lifecycle (the YAML <c>lifecycle:</c>), stored as a string so the
/// column reads plainly in SQL. Mapped from <c>SqlFlow.Core.Runs.FlowLifecycle</c> at sync time.</summary>
public static class PipelineLifecycles
{
    public const string Production = "production";

    public const string Development = "development";

    /// <summary>The stored spelling of a core lifecycle.</summary>
    public static string From(Core.Runs.FlowLifecycle lifecycle)
        => lifecycle == Core.Runs.FlowLifecycle.Development ? Development : Production;
}

public class CatalogPipeline
{
    /// <summary>The batch label a flow reports under when its YAML declares no <c>batch</c>: every run belongs to
    /// a batch (a source executes jointly), so surfaces that group by batch coalesce a missing label to this
    /// value rather than leaving an ungroupable hole. Applied at query time; the row itself keeps the honest
    /// null so the catalog reflects exactly what the YAML says.</summary>
    public const string DefaultBatch = "default";

    public Guid Id { get; set; }

    public Guid RepoId { get; set; }

    public string Name { get; set; } = string.Empty;

    /// <summary>The flow kind: file / ing / exp / sp / inv / hc / scm / batch.</summary>
    public string Kind { get; set; } = string.Empty;

    /// <summary>The batch (source system) the flow's YAML declares, the label its runs group under; null when the
    /// document declares none (grouping surfaces then fall back to <see cref="DefaultBatch"/>).</summary>
    public string? Batch { get; set; }

    /// <summary>The flow document path relative to the repo root (forward-slashed).</summary>
    public string RelativePath { get; set; } = string.Empty;

    /// <summary>How the flow executes (see <see cref="PipelineExecutionModes"/>): <c>auto</c> (the default)
    /// participates in schedules and batch/node group runs; <c>manual</c> (a health-check flow's
    /// <c>mode: manual</c>) is excluded from every automatic dispatch and runs only when triggered directly.</summary>
    public string ExecutionMode { get; set; } = PipelineExecutionModes.Auto;

    /// <summary>The flow's declared lifecycle (see <see cref="PipelineLifecycles"/>): <c>production</c> (the
    /// default) generates notification events on failure; <c>development</c> runs identically but never alerts,
    /// so a pipeline being built cannot page its subscribers.</summary>
    public string Lifecycle { get; set; } = PipelineLifecycles.Production;

    /// <summary>The source connection/server reference, for display and grouping; null when not applicable.</summary>
    public string? SourceServer { get; set; }

    /// <summary>The target connection/server reference, for display and grouping; null when not applicable.</summary>
    public string? TargetServer { get; set; }

    /// <summary>SHA-256 of the YAML text, so a sync can tell whether a flow changed; for a flow that lists SQL module
    /// files (<c>sqlModules:</c>), of the YAML text followed by each file's path and the digest of its bytes, since
    /// editing only a module file changes the flow too.</summary>
    public string ContentHash { get; set; } = string.Empty;

    /// <summary>The original YAML document text (secret-redacted), for display and full-text search.</summary>
    public string Yaml { get; set; } = string.Empty;

    /// <summary>The parsed flow normalized to JSON (secret-redacted): the queryable form of the whole definition,
    /// reachable field-by-field through SQL Server's JSON_VALUE / OPENJSON across all files and repos.</summary>
    public string DefinitionJson { get; set; } = string.Empty;

    /// <summary>True when the flow was present in the estate on the last sync; false once it leaves git (soft
    /// deactivation, so its run history stays attributable).</summary>
    public bool Active { get; set; }

    /// <summary>
    /// The flow's execution wave within its repo, computed by lineage: pipelines in the same wave have no
    /// dependency between them and can run together (a concurrency batch); a later wave runs only after every
    /// earlier wave finishes. -1 until lineage has been computed for the repo. This is lineage's primary output:
    /// the batches and the order pipelines run in.
    /// </summary>
    public int Wave { get; set; } = -1;

    public DateTime FirstSeenUtc { get; set; }

    public DateTime LastSeenUtc { get; set; }
}

/// <summary>
/// One execution in the shadow catalog: an on-disk <c>run.json</c> artifact mapped into a row, attributed to its
/// repo so run history aggregates across nodes and repos. Header fields follow the stable run.json contract;
/// metric fields are best-effort from the kind-specific result. Keyed by the run's own id, so re-syncing the same
/// folders (or many nodes' folders) is idempotent.
/// </summary>
public class CatalogRun
{
    public Guid RunId { get; set; }

    /// <summary>The owning pipeline's stable id (FlowIdentity of the flow name); a soft link (no FK), so a run can
    /// outlive its pipeline leaving the estate.</summary>
    public Guid PipelineId { get; set; }

    public Guid? RepoId { get; set; }

    public string FlowName { get; set; } = string.Empty;

    public string FlowKind { get; set; } = string.Empty;

    public bool Success { get; set; }

    /// <summary>
    /// The run's lifecycle state (see <see cref="RunStatuses"/>): a control-plane trigger inserts the run as
    /// <c>queued</c>; the worker atomically claims it (<c>running</c>) and completes it (<c>succeeded</c> /
    /// <c>failed</c>); a queued run can be <c>cancelled</c> before it is claimed. A run recorded straight from an
    /// on-disk artifact (a CLI run synced later) is born <c>succeeded</c> / <c>failed</c> from its result.
    /// </summary>
    public string Status { get; set; } = RunStatuses.Succeeded;

    /// <summary>When the control plane enqueued the run; null for a run recorded straight from its artifact.</summary>
    public DateTime? EnqueuedUtc { get; set; }

    /// <summary>The worker/node that claimed the run for execution; null until claimed (and for an artifact-sourced
    /// run). The basis for crash recovery: a run left <c>running</c> by a node that died is requeued by the
    /// control plane's orphan reaper (or failed once <see cref="Attempt"/> reaches the retry cap), so losing a
    /// worker mid-run is recoverable rather than terminal.</summary>
    public string? ClaimedByNode { get; set; }

    /// <summary>How many times this run has been claimed for execution, incremented atomically by the claim itself.
    /// Serves two roles at once. As a retry counter it bounds crash recovery: an orphaned <c>running</c> run is
    /// requeued only while this is under the cap, so a poison run that kills its node cannot crash-loop the fleet
    /// forever. As a fencing token it guards every outcome write: the claim returns the incremented value to the
    /// claiming node, and the node's completion/failure/cancel writes are conditional on the row still carrying
    /// that exact value, so a zombie node (presumed dead, actually alive) can never overwrite the outcome of a
    /// requeued and re-claimed execution with its own stale result.</summary>
    public int Attempt { get; set; }

    /// <summary>When an operator asked to cancel this run while it was already <c>running</c> (a queued run is
    /// cancelled outright, so this stays null for that path). It is a durable request, not the outcome: the owning
    /// node observes it on its next poll, trips the run's cancellation token to abort the in-flight statement, and
    /// records the run <c>cancelled</c>. Null means no cancel was requested.</summary>
    public DateTime? CancelRequestedUtc { get; set; }

    /// <summary>The pool this run is routed to: only a worker that serves this pool may claim it. Null means
    /// "any node" (untargeted) - any worker claims it. Routing keeps a flow on a node that can actually reach its
    /// database and resolve its secrets (least privilege), so an on-prem flow runs on an on-prem node and a cloud
    /// flow on a cloud node.</summary>
    public string? TargetPool { get; set; }

    /// <summary>The git commit the run should execute, when it is pinned to one: the node materializes the repo at
    /// this exact SHA and runs the flow from there, so the run is reproducible and a node can run a flow it has no
    /// local copy of. Null runs the flow from the node's locally synced repo path (the default).</summary>
    public string? CommitSha { get; set; }

    /// <summary>The content hash of the exact YAML this run executes, snapshotted from the pipeline row at enqueue
    /// time into <see cref="CatalogFlowVersion"/>. This is the primary delivery path: the executing node loads the
    /// YAML from the catalog by this hash instead of cloning the repo, so a schedule fanning out a whole batch
    /// never storms the git remote. Null when no snapshot could be taken at enqueue (the pipeline row was missing
    /// or empty); the node then falls back to git materialization via <see cref="CommitSha"/>.</summary>
    public string? FlowVersionHash { get; set; }

    /// <summary>Per-run substitution: ignore the watermark and read everything the definition selects (the
    /// built-in backfill's force-full). Recorded on the run, so every backfill is auditable from the history.</summary>
    public bool FullLoad { get; set; }

    /// <summary>Per-run substitution: the externally-bounded window's low bound (inclusive, UTC). File flows
    /// bound file dates; ingestion flows bound the incremental date column; exports re-window their chunk plan.</summary>
    public DateTime? BackfillFrom { get; set; }

    /// <summary>Per-run substitution: the window's high bound (UTC); null leaves the definition's own upper
    /// bound in effect.</summary>
    public DateTime? BackfillTo { get; set; }

    /// <summary>Per-run substitution: a glob narrowing which files a file flow reads this run.</summary>
    public string? FilePattern { get; set; }

    /// <summary>The raw source-read predicate this run was triggered with (<c>RunParameters.SourceFilter</c>), or
    /// null. Persisted so an operational backfill states on the run record exactly which slice it read.</summary>
    public string? SourceFilter { get; set; }

    /// <summary>Per-run substitution: evaluate the flow's data-quality assertions against the current target
    /// and load nothing (the on-demand path for <c>mode: manual</c> assertions). Recorded on the run so an
    /// assertions-only execution is distinguishable from a load in the history.</summary>
    public bool AssertionsOnly { get; set; }

    /// <summary>Per-run substitution: read MIN from the source instead of MAX from the target, so back-dated rows
    /// left in the source by an upstream backfill are re-pulled rather than filtered out below the target's
    /// high-water mark. Set on a group backfill's downstream members. Recorded on the run so the reprocess is
    /// auditable from the history.</summary>
    public bool ReprocessFromSourceMin { get; set; }

    /// <summary>Per-run substitution: the share of the target, 0 to 100, an ingestion flow's key match was allowed to mark or
    /// delete on this run in place of the document's <c>matchKeys.thresholdPercent</c>
    /// (<c>RunParameters.MatchKeysThresholdPercent</c>); null for a run held to the document's. Kept on the run with
    /// <see cref="RequestedBy"/>, so who loosened (or tightened) a key match, and to what, is read from the history.</summary>
    public int? MatchKeysThresholdPercent { get; set; }

    /// <summary>Per-run substitution: the most rows an ingestion flow's key match was allowed to mark or delete on this run,
    /// whatever their share (<c>RunParameters.MatchKeysThresholdRows</c>); null for a run given no such bound. An approval of a
    /// withheld key match sets it to the rows the person was shown, beside <see cref="MatchKeysThresholdPercent"/> 100, and
    /// <see cref="RequestedBy"/> names who approved.</summary>
    public long? MatchKeysThresholdRows { get; set; }

    /// <summary>The run group this run belongs to when it was enqueued as one member of a multi-flow execution
    /// (a Node run: a flow and its descendants; or a Batch run: a whole data source), or null for a standalone
    /// single-flow run. Members of a group share this id and are ordered by <see cref="GroupWave"/>: the queue
    /// claim only makes a member claimable once every same-group member in a lower wave is terminal, so a
    /// dependency never runs before what it depends on.</summary>
    public Guid? GroupId { get; set; }

    /// <summary>This member's execution wave within its <see cref="GroupId"/> (the flow's topological level from
    /// lineage). Lower waves run first; members in the same wave run concurrently. Ignored for a standalone run
    /// (<see cref="GroupId"/> null), where it stays 0.</summary>
    public int GroupWave { get; set; }

    /// <summary>
    /// The cap on how many members of this run's <see cref="GroupId"/> may execute at once, or null for unbounded.
    /// Copied from the firing schedule's <see cref="CatalogSchedule.MaxConcurrency"/> at enqueue rather than joined
    /// at claim time, for two reasons: the claim predicate stays a single-table read on the queue's hot path, and a
    /// group already in flight keeps the bound it was queued under, so editing the schedule never retunes a wave
    /// that is already running. Null on a standalone run, which has no group to bound.
    /// </summary>
    public int? GroupMaxConcurrency { get; set; }

    /// <summary>
    /// What asked for this run (see <see cref="RunTriggerSources"/>): a schedule firing, a person or API call,
    /// or a local CLI execution synced in from its artifact. Null on every run recorded before this column
    /// existed, which is the only reason a reader must treat it as unknown rather than as "not a schedule".
    /// <para>
    /// It exists because nothing else on the row answers the question. A schedule fire and someone clicking
    /// Run in the GUI both go through the same enqueue and produce byte-identical rows, so monitoring that
    /// wants to judge a stream against its declared cadence could previously only approximate it by asking
    /// whether the flow is a member of a schedule at all.
    /// </para>
    /// </summary>
    public string? TriggerSource { get; set; }

    /// <summary>The schedule whose member set this run is one of: set for every fire of a schedule, whether the
    /// schedule fired on its own (<see cref="RunTriggerSources.Schedule"/>, <see cref="RunTriggerSources.Chain"/>) or
    /// someone asked for it (a run-now, an external trigger's request: <see cref="RunTriggerSources.Manual"/>); null
    /// for a run asked for directly. A soft link (no FK), so a run outlives the schedule being renamed out of the
    /// catalog by a later sync.</summary>
    public Guid? TriggerScheduleId { get; set; }

    /// <summary>The run whose fire set this one off: for a run a schedule fired behind its parents
    /// (<see cref="RunTriggerSources.Chain"/>), the first run of the parent fire it followed, so the chain can be
    /// walked back to whoever or whatever started its first link. Null for every other run, and for a chained fire
    /// whose newest parent fire enqueued nothing. A soft link (no FK), like <see cref="TriggerScheduleId"/>. A fan-out
    /// member carries its root's.</summary>
    public Guid? TriggerRunId { get; set; }

    /// <summary>The operation a flow of a registered kind performs this run (<c>RunParameters.Operation</c>); null for
    /// the kind's default operation and for every built-in kind.</summary>
    public string? Operation { get; set; }

    /// <summary>The run's parameter values as a JSON object ordered by name (<c>RunParameters.ValuesToJson</c>), or
    /// null for none.</summary>
    public string? ValuesJson { get; set; }

    /// <summary>The run's kind-owned arguments, the compact text of one JSON object (<c>RunParameters.Payload</c>), or
    /// null. Recorded on the run so the history says exactly what was asked.</summary>
    public string? Payload { get; set; }

    /// <summary>The values the control plane supplied for the run's <c>${env:NAME}</c> references
    /// (<c>RunParameters.References</c>), as a JSON object ordered by name, or null for none. Held on the run so every
    /// attempt of it, on whichever node, resolves with exactly what it was queued with; never a written-out credential,
    /// which the run's validation refuses.</summary>
    public string? ReferencesJson { get; set; }

    /// <summary>Who asked for the run: the caller's subject for a trigger through the API or a schedule's run-now, the
    /// external trigger (<c>trigger:&lt;name&gt;</c>) for a trigger request's fire, the schedule
    /// (<c>schedule:&lt;name&gt;</c>, see <see cref="SqlFlow.Core.Runs.RunActors"/>) for a fire of its own, on its clock
    /// or behind its parents; null for a run recorded from its artifact and every run enqueued before either was
    /// recorded.</summary>
    public string? RequestedBy { get; set; }

    /// <summary>The run this run is a fan-out member of: a running run of the same flow that spread part of its work
    /// across member runs through the node protocol. A root and its members form one execution family, and the
    /// dispatcher's one-execution-per-pipeline gate compares families, so members execute beside their root while any
    /// other run of the flow waits. Null for every run that is not a fan-out member.</summary>
    public Guid? FanOutRoot { get; set; }

    /// <summary>The member's slot within its fan-out, from 1; null for a run that is not a fan-out member.</summary>
    public int? FanOutSlot { get; set; }

    /// <summary>How many members the member's fan-out has; null for a run that is not a fan-out member.</summary>
    public int? FanOutCount { get; set; }

    /// <summary>Whether the run takes a node to itself: a fan-out member whose root asked for it. The dispatcher hands
    /// such a run only to a node executing nothing else and puts nothing beside it, and the replica target counts it as a
    /// node of its own. False for every other run.</summary>
    public bool WholeNode { get; set; }

    /// <summary>The run artifact's <c>result</c> object as compact JSON, recorded for runs of a flow kind a host
    /// registered: a fan-out root reads its members' outcomes from it, and the run page shows it. Null for built-in
    /// kinds (their results are projected into the typed columns), for an artifact without a result object, and for a
    /// result over <see cref="CatalogProjection.MaxResultJsonChars"/>, which stays in the artifact only.</summary>
    public string? ResultJson { get; set; }

    public int SchemaVersion { get; set; }

    public DateTime WrittenUtc { get; set; }

    public DateTime? StartUtc { get; set; }

    public DateTime? EndUtc { get; set; }

    public double? DurationSeconds { get; set; }

    public long? RowsLoaded { get; set; }

    public long? RowsInserted { get; set; }

    public long? RowsUpdated { get; set; }

    public long? RowsDeleted { get; set; }

    public string? Error { get; set; }

    /// <summary>How many warnings the run raised: the events of its artifact's <c>events</c> array at level
    /// <c>warning</c> (see RunEventLevels in SqlFlow.Core), counted when the run is recorded from its artifact. A run
    /// that succeeded with warnings keeps <see cref="Status"/> <c>succeeded</c>, which every reader compares against; the
    /// count is what tells it apart: it finished, and something in it needs an operator (a change to a column's type
    /// left pending an opt-in, refused, or left to be made by hand). Zero for a run without warnings, a run still
    /// executing, and a run recorded before the count was kept.</summary>
    public int WarningCount { get; set; }

    /// <summary>The host that produced the run, when the artifact records it (null until run.json carries it).</summary>
    public string? Host { get; set; }

    /// <summary>The incremental read scope the run computed and applied (full / incremental / backfill / init-load):
    /// the engine-derived counterpart to the operator's backfill parameters above, projected from
    /// <c>result.incremental</c>. Null when the flow has no incremental surface (sp/hc flows).</summary>
    public string? IncrementalMode { get; set; }

    /// <summary>The filter that bounded the read this run: the source <c>WHERE</c> fragment for a relational flow,
    /// or the "files newer than ..." window for a file flow. Null for a full read.</summary>
    public string? IncrementalFilter { get; set; }

    /// <summary>The resolved watermark value the filter was built from (the result of the MAX/MIN probe), null on a
    /// full read or when no prior watermark existed.</summary>
    public string? IncrementalWatermark { get; set; }

    /// <summary>Where the watermark came from, including the probed object: e.g. <c>target MAX [dbo].[Orders]</c>,
    /// <c>run log</c>, or <c>source MIN [dbo].[Orders]</c>. Null when there is no watermark.</summary>
    public string? IncrementalWatermarkSource { get; set; }

    /// <summary>How <c>DataSet_DW</c> was derived for a file run (e.g. <c>filename dates; month-first (inferred from
    /// file set)</c> or <c>last-modified</c>), projected from <c>result.dataSetConvention</c>. Null for a flow that
    /// emits no <c>DataSet_DW</c> (relational ingestion, sp/hc flows).</summary>
    public string? DataSetConvention { get; set; }

    /// <summary>What the run's key match (deleted-row detection) came to, as compact JSON of the artifact's
    /// <c>result.matchKeys</c>: the rows it weighed, found gone and marked, or withheld and why. Projected for a run of any
    /// kind whose result holds one, the built-in ingestion kind above all, whose whole result the row does not keep: a
    /// withheld key match is approved from it, and the run's page says it from it. Null when the run ran no key match or
    /// ended before it, and for an outcome over <see cref="CatalogProjection.MaxMatchKeysJsonChars"/>.</summary>
    public string? MatchKeysJson { get; set; }
}

/// <summary>
/// What asked for a run, stored as a short lowercase string (same convention as <see cref="RunStatuses"/>).
/// Recorded at enqueue, so it says what actually happened rather than what can be inferred afterwards.
/// </summary>
public static class RunTriggerSources
{
    /// <summary>A schedule fired on its own clock (its cron or interval) and enqueued it
    /// (<see cref="CatalogRun.TriggerScheduleId"/> names which).</summary>
    public const string Schedule = "schedule";

    /// <summary>A schedule fired on its own behind its parents' fire (<c>after:</c>) and enqueued it:
    /// <see cref="CatalogRun.TriggerScheduleId"/> names the schedule and <see cref="CatalogRun.TriggerRunId"/> the
    /// parent fire it followed. Kept apart from <see cref="Schedule"/> because a chained fire happens when its parents
    /// fire, whoever started them, not when a clock says.</summary>
    public const string Chain = "chain";

    /// <summary>A person or an API client asked for it: the GUI's Run button, a schedule's run-now, an external
    /// trigger's request, a run trigger call, an MCP tool; <see cref="CatalogRun.RequestedBy"/> says who. Deliberately
    /// one value and not several, because the distinction that matters to a reader is "the estate ran this on its own"
    /// versus "somebody asked for it".</summary>
    public const string Manual = "manual";

    /// <summary>Recorded from an on-disk artifact rather than enqueued: a local <c>sqlflow run</c> synced in.</summary>
    public const string Cli = "cli";

    /// <summary>Every source, in display order.</summary>
    public static readonly IReadOnlyList<string> All = [Schedule, Chain, Manual, Cli];
}

/// <summary>The modes a run group can be launched in, stored as a short lowercase string (same convention as
/// <see cref="RunStatuses"/>).</summary>
public static class RunGroupModes
{
    /// <summary>A flow and all of its transitive descendants (the legacy "Node" execution), run in wave order.</summary>
    public const string Node = "node";

    /// <summary>A schedule's fire: the schedule's member set (the legacy "Batch" execution of a data source), run in
    /// wave order.</summary>
    public const string Batch = "batch";

    /// <summary>The member runs a running run spread part of its work across (<see cref="CatalogRun.FanOutRoot"/>),
    /// executing beside it.</summary>
    public const string FanOut = "fan-out";

    /// <summary>An approval of what a key match withheld: the ingestion flow run again letting through the rows a person was
    /// shown, then the flows a host module runs after it (a flow that reads its marks), in wave order. Once only: it is
    /// not re-run, since what it approved was a count a person saw.</summary>
    public const string Approval = "approval";
}

/// <summary>
/// The header of one multi-flow execution: a Node run (a flow plus its descendants) or a Batch run (a whole data
/// source), enqueued as a set of <see cref="CatalogRun"/> members that share this row's <see cref="GroupId"/>. The
/// members carry the ordering (<see cref="CatalogRun.GroupWave"/>) and the live per-flow state; this row is the
/// durable header the GUI shows and cancels as a unit, and the record of what was asked for (mode, anchor, size).
/// </summary>
public class CatalogRunGroup
{
    public Guid GroupId { get; set; }

    public Guid RepoId { get; set; }

    /// <summary>The group mode (see <see cref="RunGroupModes"/>): whether the set was derived from a flow's
    /// descendants (<c>node</c>) or a whole batch (<c>batch</c>).</summary>
    public string Mode { get; set; } = string.Empty;

    /// <summary>What the set was expanded from: the anchor flow name for a Node run, the batch label for a Batch
    /// run. Kept for display and audit ("Node run of Orders", "Batch run of Boatbooking").</summary>
    public string Anchor { get; set; } = string.Empty;

    /// <summary>How many flow members were enqueued in this group.</summary>
    public int MemberCount { get; set; }

    /// <summary>The git commit every member was pinned to at enqueue time (as resolved by the queue), or null when
    /// the members run unpinned from the node's local copy.</summary>
    public string? CommitSha { get; set; }

    public DateTime EnqueuedUtc { get; set; }
}

/// <summary>
/// One executable YAML version, content-addressed by its hash: the exact document text a run executes, snapshotted
/// from the pipeline row when the run is enqueued. This is how flow content reaches a compute node: the enqueue
/// stamps <see cref="CatalogRun.FlowVersionHash"/> and inserts this row if the version is new, and the node loads
/// the YAML from here instead of materializing the repo from its git remote, so a schedule fanning out a whole
/// batch costs zero clones. Rows are immutable (same hash = same bytes) and deduplicated: a hundred runs at one
/// commit share one row. The text is the same secret-redacted form the pipeline row stores; redaction is a no-op
/// for compliant (reference-only) flows, and a flow that embeds a literal credential is never snapshotted (the
/// enqueue leaves the hash null and the node keeps the git path for it).
/// </summary>
public class CatalogFlowVersion
{
    /// <summary>The pipeline's content hash (<see cref="CatalogPipeline.ContentHash"/>): the SHA-256 (hex) of
    /// <see cref="Yaml"/>, or of it and the SQL module files the flow lists. It is the content address, and the value runs
    /// reference through <see cref="CatalogRun.FlowVersionHash"/>. A flow that lists module files needs them beside it,
    /// so a node runs it from the commit's checkout rather than from this snapshot.</summary>
    public string ContentHash { get; set; } = string.Empty;

    /// <summary>The full YAML document text this version executes (secret-redacted, like the pipeline row's copy;
    /// identical to the committed bytes for reference-only flows).</summary>
    public string Yaml { get; set; } = string.Empty;

    /// <summary>When this version was first snapshotted (the first enqueue that referenced it).</summary>
    public DateTime FirstSeenUtc { get; set; }
}

/// <summary>
/// One object in the lineage graph: a table/view/procedure/function or a file endpoint. GLOBAL, not repo-scoped:
/// the key is the canonical identity (server reference + database + schema + name), so the SAME physical object
/// referenced by flows in different repos is ONE row. That shared identity is the join point for multi-repo
/// traceability - "what touches dbo.Customer" spans every repo. With the derived tier (a connected sync) the
/// <see cref="Kind"/> and metadata come from the live catalog; offline it is what the YAML declares.
/// </summary>
public class CatalogObject
{
    public string Key { get; set; } = string.Empty;

    /// <summary>A database-generated integer surrogate whose only purpose is to be the single-column,
    /// non-nullable, unique KEY INDEX a SQL Server full-text index requires: <see cref="Key"/> itself is too wide
    /// (nvarchar(900)) to be a full-text key. Not used by the application; the canonical identity is still
    /// <see cref="Key"/>.</summary>
    public long FullTextKey { get; set; }

    /// <summary>The connection reference the object was reached through (a ${env:..}/@alias/redacted identity).</summary>
    public string ServerRef { get; set; } = string.Empty;

    public string? Database { get; set; }

    public string? Schema { get; set; }

    public string Name { get; set; } = string.Empty;

    /// <summary>Table / View / Procedure / Function / Trigger / Synonym / File / Unknown.</summary>
    public string Kind { get; set; } = string.Empty;

    /// <summary>The module body (the <c>sys.sql_modules</c> definition) for a view/procedure/function/trigger,
    /// captured by the derived (connected) tier so the catalog is searchable code: "the proc whose body
    /// references dbo.Orders". Null for plain tables, an unconnected sync, or an encrypted module.</summary>
    public string? Definition { get; set; }

    /// <summary>The generating DDL the engine emitted for this object (the <c>CREATE TABLE</c> or
    /// <c>CREATE OR ALTER VIEW</c>), captured from the run trace or a declared hook so the catalog holds the
    /// object's script even offline. Distinct from <see cref="Definition"/>: that is the live module body read
    /// from the database, this is the script we ran. Null for a pre-existing source table no tier saw created.</summary>
    public string? Script { get; set; }

    /// <summary>Which tier supplied <see cref="Script"/>: Declared / Observed / Derived. Null when there is no
    /// script.</summary>
    public string? ScriptTier { get; set; }

    /// <summary>When <see cref="Script"/> was last refreshed. Null when there is no script.</summary>
    public DateTime? ScriptUpdatedUtc { get; set; }

    /// <summary>The object's depth in the estate-wide data-movement graph, computed by the lineage sync: 0 for
    /// a source nothing produces (a file, a pre-existing table), and one more than the deepest object it is
    /// derived from (through a flow's read-to-write movement or a view's base-table derivation). Global across
    /// repos, so a table produced in one repo keeps its depth when another repo only reads it. Null when the
    /// object takes part in no data movement (a procedure a flow requires, or lineage not computed yet).</summary>
    public int? Level { get; set; }

    /// <summary>The object's interpreted key columns (its primary/business key), comma-joined in key order.
    /// Interpreted from the CODEBASE, not the live system catalog (warehouses rarely declare physical keys):
    /// an explicit PRIMARY KEY clause in parsed DDL, the loading flow's YAML key columns, or the ON clause of
    /// the MERGE that loads it. Null when nothing in the codebase names a key.</summary>
    public string? KeyColumns { get; set; }

    /// <summary>How <see cref="KeyColumns"/> was interpreted: Constraint / Declared / Merge. Null with no key.</summary>
    public string? KeyOrigin { get; set; }

    public DateTime FirstSeenUtc { get; set; }

    public DateTime LastSeenUtc { get; set; }
}

/// <summary>
/// One interpreted data-model relationship between two catalog objects: how the tables JOIN, distinct from
/// the flow/module lineage in <see cref="CatalogLineageEdge"/>. Parsed from the codebase's SQL (explicit
/// FOREIGN KEY clauses, plus the equality predicates the code actually joins on), both ends resolved to
/// global object keys, column lists comma-joined and positionally paired. Repo-scoped and fully replaced for
/// a repo on each sync, like the lineage edges; a dossier deduplicates across repos at read time.
/// </summary>
public class CatalogObjectRelationship
{
    public long Id { get; set; }

    public Guid RepoId { get; set; }

    /// <summary>The constraint name, when parsed from an explicit FOREIGN KEY clause; null for an inferred join.</summary>
    public string? Name { get; set; }

    /// <summary>The referencing side's global object key.</summary>
    public string FromObjectKey { get; set; } = string.Empty;

    /// <summary>The referencing columns, comma-joined in predicate/constraint order.</summary>
    public string FromColumns { get; set; } = string.Empty;

    /// <summary>The referenced side's global object key.</summary>
    public string ToObjectKey { get; set; } = string.Empty;

    public string ToColumns { get; set; } = string.Empty;

    /// <summary>The comparison operator per column pair, comma-joined in the same order as the columns. Empty
    /// means every pair is an equality, which is the overwhelmingly common case and is stored as empty rather
    /// than as a run of "=" so the column stays cheap. Anything else is a range join: an interval containment
    /// such as a temporal dimension lookup, which a consumer must NOT treat as a key match.</summary>
    public string Operators { get; set; } = string.Empty;

    /// <summary>The distinct join types the codebase uses for this relationship, comma-joined (Inner, Left,
    /// Right, Full, Where). More than one means different scripts disagree, which a caller composing a new
    /// query needs to see: writing INNER where the estate writes LEFT silently drops rows.</summary>
    public string JoinTypes { get; set; } = string.Empty;

    /// <summary>Constraint / Join: how the relationship was interpreted.</summary>
    public string Origin { get; set; } = string.Empty;

    /// <summary>Declared / Observed / Derived: the provenance of the strongest observation.</summary>
    public string Tier { get; set; } = string.Empty;

    /// <summary>How many distinct scripts exhibited the relationship (1 for an explicit constraint).</summary>
    public int Occurrences { get; set; }
}

/// <summary>
/// One attributed lineage fact: a flow (or, in the derived tier, a module body) relating to an object. Repo-scoped
/// and fully replaced for a repo on each sync, so removed edges do not linger. The <see cref="ObjectKey"/> links
/// to a global <see cref="CatalogObject"/>; a GUI answers "what reads/writes object X across all repos" by
/// querying edges on that key, and "what does flow Y touch" by querying on <see cref="PipelineId"/>.
/// </summary>
public class CatalogLineageEdge
{
    public long Id { get; set; }

    public Guid RepoId { get; set; }

    /// <summary>The flow the fact belongs to (null for a module-derived fact).</summary>
    public string? Flow { get; set; }

    /// <summary>The repo-scoped pipeline id for <see cref="Flow"/> (null for a module-derived fact), for joining.</summary>
    public Guid? PipelineId { get; set; }

    /// <summary>The module (view/proc/function key) whose body produced this fact (derived tier; null otherwise).</summary>
    public string? ViaModule { get; set; }

    /// <summary>Reads / Writes / Creates / Requires / Destroys / Registers for the lineage SQLFlow computes, and
    /// DescribedReads / DescribedWrites for what a lineage description (flowType: lin) says of a step SQLFlow does not
    /// run. The described relations are values of their own on purpose: every reader that asks for Reads or Writes
    /// (waves, dependencies, object levels, data streams, run context) leaves them out without knowing of them, and a
    /// reader that wants the described lineage asks for it by name.</summary>
    public string Relation { get; set; } = string.Empty;

    public string ObjectKey { get; set; } = string.Empty;

    /// <summary>The object's display name, denormalized for listing without a join. For an object only a lineage
    /// description names (a key starting with <c>described:</c>) this is its only record: such an object has no row in
    /// the object registry.</summary>
    public string ObjectName { get; set; } = string.Empty;

    /// <summary>Declared / Observed / Derived: the provenance of the fact.</summary>
    public string Tier { get; set; } = string.Empty;
}

/// <summary>
/// One source column of one mapped column of an object a lineage description (flowType: lin) writes: the optional
/// column level of described lineage, kept beside the edges and never part of them. Repo-scoped and fully replaced for
/// a repo on each sync, like the edges. A mapped column with several sources is several rows sharing
/// <see cref="Ordinal"/>; one the step makes itself is a single row with no source. Read on request only (a column
/// mapping between two objects, the sources of one column): no lineage computation and no object list reads this table.
/// </summary>
public class CatalogLineageColumnMapping
{
    public long Id { get; set; }

    public Guid RepoId { get; set; }

    /// <summary>The describing pipeline (<see cref="CatalogPipeline.Kind"/> <c>lin</c>).</summary>
    public Guid PipelineId { get; set; }

    /// <summary>The description's name.</summary>
    public string Flow { get; set; } = string.Empty;

    /// <summary>The written object's key: a registry object's, or a described object's.</summary>
    public string TargetObjectKey { get; set; } = string.Empty;

    public string TargetObjectName { get; set; } = string.Empty;

    /// <summary>The mapped column. A <c>*</c> stands for every column not listed by name.</summary>
    public string TargetColumn { get; set; } = string.Empty;

    /// <summary>The mapped column's position among its object's mapped columns, 1-based, in declaration order.</summary>
    public int Ordinal { get; set; }

    /// <summary>The source's position among the column's sources, 1-based; 0 on the single row of a column that has
    /// none.</summary>
    public int SourceOrdinal { get; set; }

    /// <summary>The read object's key; null for a column the step makes itself.</summary>
    public string? SourceObjectKey { get; set; }

    public string? SourceObjectName { get; set; }

    /// <summary>The source column. A <c>*</c> stands for the column of the same name.</summary>
    public string? SourceColumn { get; set; }

    /// <summary>How the value is made, as the description says it; repeated on each row of the column.</summary>
    public string? Note { get; set; }
}

/// <summary>
/// One data subscriber: a report, workbook, notebook, or application that CONSUMES the warehouse. The V3 form
/// of a legacy <c>flw.DataSubscriber</c> row, declared in a repo's <c>subscribers.yaml</c> and synced like any
/// other repo knowledge (repo-scoped, fully replaced on each sync). Its consumption itself is NOT stored here:
/// the queries are parsed into ordinary <see cref="CatalogLineageEdge"/> rows carrying <see cref="ObjectKey"/>
/// as <c>ViaModule</c>, so "what consumes table X" is the same edge query as "what writes table X" and needs no
/// second graph. This row holds only what a person needs about the consumer itself: what it is, who owns it,
/// and where to find it.
/// </summary>
public class CatalogSubscriber
{
    /// <summary>Whether a sync generates business questions for this subscriber's report visuals, as its subscriber
    /// library declares (<c>generateQuestions: true</c>). Off unless the library turns it on, and only acted on where
    /// the deployment has an Anthropic key to generate with.</summary>
    public bool GenerateQuestions { get; set; }

    public long Id { get; set; }

    public Guid RepoId { get; set; }

    /// <summary>The subscriber's name (legacy <c>SubscriberName</c>); its identity across the estate.</summary>
    public string Name { get; set; } = string.Empty;

    /// <summary>What consumes the data (legacy <c>SubscriberType</c>): PowerBI, Tableau, Excel, and so on.</summary>
    public string Type { get; set; } = string.Empty;

    /// <summary>The subscriber's lineage node key: the <see cref="CatalogLineageEdge.ViaModule"/> of every edge
    /// its queries produced, and the <see cref="CatalogObject.Key"/> of its node in the object registry.</summary>
    public string ObjectKey { get; set; } = string.Empty;

    /// <summary>The repo-relative path of the subscriber library file that declares it.</summary>
    public string File { get; set; } = string.Empty;

    /// <summary>Who to contact before a breaking change to a table it reads (legacy <c>CreatedBy</c>).</summary>
    public string? Owner { get; set; }

    public string? Description { get; set; }

    /// <summary>Remarks about the subscriber's STATE rather than its purpose: last refreshed long ago, looks
    /// superseded, could not be opened, an open question. Separate from <see cref="Description"/> because a
    /// description holds for as long as the report exists while a remark is a review finding meant to be
    /// resolved and removed.</summary>
    public string? Notes { get; set; }

    /// <summary>Where the subscriber lives: report URL, workbook path, repository.</summary>
    public string? Url { get; set; }

    public DateTime FirstSeenUtc { get; set; }

    public DateTime LastSeenUtc { get; set; }
}

/// <summary>
/// One query a subscriber runs against the warehouse: the V3 form of a legacy <c>flw.DataSubscriberQuery</c>
/// row. It is the EVIDENCE behind the subscriber's edges, kept so the catalog can answer "why is this report
/// linked to that table" with the query that links them rather than an assertion. The queryable index of what
/// reads what remains <see cref="CatalogLineageEdge"/>; <see cref="ObjectKeys"/> is the per-query breakdown for
/// display, newline-joined in the order the parser resolved them.
/// </summary>
public class CatalogSubscriberQuery
{
    public long Id { get; set; }

    public Guid RepoId { get; set; }

    /// <summary>The owning subscriber's <see cref="CatalogSubscriber.ObjectKey"/>. Keyed by the node key rather
    /// than by a surrogate id, matching how every other catalog table references the graph: a repo's subscriber
    /// rows and their queries are then written and replaced independently, in one pass, with no identity
    /// round-trip between them.</summary>
    public string SubscriberKey { get; set; } = string.Empty;

    /// <summary>The query's position within its subscriber, 1-based: the declaration order in the YAML, so the
    /// catalog lists a report's datasets the way its author wrote them.</summary>
    public int Ordinal { get; set; }

    /// <summary>The query's label within its subscriber (legacy <c>QueryName</c>).</summary>
    public string Name { get; set; } = string.Empty;

    /// <summary>The server identity the query runs against (legacy <c>srcServer</c>, resolved to a reference).</summary>
    public string ServerRef { get; set; } = string.Empty;

    /// <summary>The query text as declared (legacy <c>FullyQualifiedQuery</c>).</summary>
    public string Sql { get; set; } = string.Empty;

    /// <summary>The object keys this one query reads, newline-joined. Empty when the query named nothing
    /// lineage could resolve.</summary>
    public string ObjectKeys { get; set; } = string.Empty;

    /// <summary>For a report visual's query: the same question as T-SQL over the source tables the report's model
    /// loads from, runnable on <see cref="ServerRef"/>. Null for a declared query, and for a visual whose query could
    /// not be translated (see <see cref="TranslationProblem"/>).</summary>
    public string? SourceSql { get; set; }

    /// <summary>Why a visual's query has no <see cref="SourceSql"/>; null otherwise.</summary>
    public string? TranslationProblem { get; set; }
}

/// <summary>
/// One page of a PowerBI subscriber's report, nested one level under its <see cref="CatalogSubscriber"/>.
/// Repo-scoped and replaced wholesale alongside its owning subscriber on each sync.
/// <para>
/// Children are linked by STRING KEY, never by a surrogate id, for the same reason
/// <see cref="CatalogSubscriberQuery"/> keys off <see cref="CatalogSubscriber.ObjectKey"/>: a sync stages every
/// row of the pass and commits them in ONE <c>SaveChanges</c>, so an identity value does not exist while the
/// children are being staged. A key computed from what the row already is (its subscriber and its ordinal)
/// needs no identity round-trip, and a repo's pages, visuals, and fields can be written in a single pass.
/// </para>
/// </summary>
public class CatalogSubscriberReportPage
{
    public long Id { get; set; }

    public Guid RepoId { get; set; }

    /// <summary>The owning subscriber's <see cref="CatalogSubscriber.ObjectKey"/>.</summary>
    public string SubscriberKey { get; set; } = string.Empty;

    /// <summary>This page's key within the estate: the subscriber's key, its report file, and this page's
    /// ordinal, joined with '#'. The value a visual carries as its
    /// <see cref="CatalogSubscriberReportVisual.PageKey"/>. The report file is part of the key, not just a
    /// display column, because a subscriber backed by a directory of reports commonly has two files that each
    /// declare a "Page 1"; without the file in the key those two pages would collide onto the same row.</summary>
    public string PageKey { get; set; } = string.Empty;

    /// <summary>The report file this page came from: the <c>.pbix</c> file name when the subscriber's
    /// <c>pbix:</c> names one file directly, or that file's name relative to the declared directory when it
    /// names a folder of reports.</summary>
    public string ReportFile { get; set; } = string.Empty;

    /// <summary>The page's position within its report, 1-based: the order PowerBI lists it in.</summary>
    public int Ordinal { get; set; }

    /// <summary>The page's internal name (PowerBI's <c>section.name</c>, a generated identifier).</summary>
    public string Name { get; set; } = string.Empty;

    /// <summary>The page's title as a person sees it in the report (PowerBI's <c>section.displayName</c>).</summary>
    public string DisplayName { get; set; } = string.Empty;
}

/// <summary>
/// One visual on a PowerBI report page: a chart, table, or slicer, and the KIND of business question it answers
/// (its chart type). This is the row the extractor keeps only for visuals that project at least one field: a
/// shape or textbox with no <see cref="CatalogSubscriberReportField"/> children is decoration, not a question,
/// and is never stored. A visual's own filters and any page-level filters that apply to it are not stored here;
/// they are folded into the WHERE clause of the <see cref="CatalogSubscriberQuery"/> this visual produces, so a
/// filtered question is captured as one real, parseable query rather than a filter condition nothing can act on.
/// </summary>
public class CatalogSubscriberReportVisual
{
    public long Id { get; set; }

    public Guid RepoId { get; set; }

    /// <summary>The owning page's <see cref="CatalogSubscriberReportPage.PageKey"/>.</summary>
    public string PageKey { get; set; } = string.Empty;

    /// <summary>This visual's key within the estate: its page's key and this visual's ordinal, joined with '#'.
    /// The value a field carries as its <see cref="CatalogSubscriberReportField.VisualKey"/>.</summary>
    public string VisualKey { get; set; } = string.Empty;

    /// <summary>The visual's position within its page, 1-based: the order PowerBI lists it in.</summary>
    public int Ordinal { get; set; }

    /// <summary>PowerBI's visual type (<c>areaChart</c>, <c>pivotTable</c>, <c>slicer</c>, and so on), taken
    /// verbatim from the layout JSON's <c>singleVisual.visualType</c>.</summary>
    public string VisualType { get; set; } = string.Empty;

    /// <summary>The visual's title as authored, when it has one. Many visuals (a slicer, a KPI tile) carry no
    /// title and are still worth keeping for their field projections.</summary>
    public string? Title { get; set; }

    /// <summary>The name of the <see cref="CatalogSubscriberQuery"/> this visual was synthesized as, so a
    /// caller can go from a field's role straight to the rendered SQL that answers it without matching text.
    /// Matches <c>Core.Lineage.LineageSubscriberVisual.QueryName</c>, the in-memory value this is persisted
    /// from.</summary>
    public string QueryName { get; set; } = string.Empty;

    /// <summary>The lowercase-hex SHA-256 (<see cref="CatalogProjection.Hash"/>) of this visual's
    /// question-relevant content: its title, visual type, and each field's role/table/column-or-measure/
    /// isMeasure. Compared across syncs to decide whether its <see cref="CatalogSubscriberReportVisualQuestion"/>
    /// rows can be carried forward unchanged or need regenerating, exactly as <c>Pipeline.ContentHash</c>
    /// decides whether a flow document changed.</summary>
    public string ContentHash { get; set; } = string.Empty;
}

/// <summary>
/// One field or measure a <see cref="CatalogSubscriberReportVisual"/> projects: the fact that makes a visual a
/// business question rather than an empty chart. The <see cref="Role"/> is what a flattened column list from
/// SQL-derived lineage cannot express: that a field is the axis a chart is broken down BY versus the measure
/// being plotted (PowerBI's own projection buckets, e.g. <c>Category</c>/<c>Y</c> for a chart or
/// <c>Rows</c>/<c>Values</c> for a pivot table). This is the one new fact this extraction phase exists to
/// capture; the object/column identities it names are also what the visual's synthesized query reads.
/// </summary>
public class CatalogSubscriberReportField
{
    public long Id { get; set; }

    public Guid RepoId { get; set; }

    /// <summary>The owning visual's <see cref="CatalogSubscriberReportVisual.VisualKey"/>.</summary>
    public string VisualKey { get; set; } = string.Empty;

    /// <summary>The projection bucket PowerBI placed this field in (<c>Category</c>, <c>Y</c>, <c>Values</c>,
    /// <c>Rows</c>, <c>Size</c>, and so on), taken verbatim from the layout JSON's <c>projections</c> keys.</summary>
    public string Role { get; set; } = string.Empty;

    /// <summary>The table or entity the field/measure belongs to, as the <c>prototypeQuery</c> named it (may be
    /// an old-production compatibility name; resolved the same way other lineage identities are).</summary>
    public string TableName { get; set; } = string.Empty;

    /// <summary>The column or measure name within <see cref="TableName"/>.</summary>
    public string ColumnOrMeasure { get; set; } = string.Empty;

    /// <summary>True when the <c>prototypeQuery</c> node was a <c>Measure</c> (DAX-backed business logic) rather
    /// than a <c>Column</c>/<c>HierarchyLevel</c> (a plain warehouse field).</summary>
    public bool IsMeasure { get; set; }
}

/// <summary>
/// One table of the semantic model behind a PowerBI subscriber's report file: the entity its visuals and DAX name,
/// the Power Query (M) expression that loads it, and the warehouse object that expression resolved to. Repo-scoped
/// and replaced wholesale alongside its owning subscriber on each sync, keyed by string (subscriber key, report file,
/// table name) for the same one-SaveChanges reason as <see cref="CatalogSubscriberReportPage"/>.
/// </summary>
public class CatalogSubscriberModelTable
{
    public long Id { get; set; }

    public Guid RepoId { get; set; }

    /// <summary>The owning subscriber's <see cref="CatalogSubscriber.ObjectKey"/>.</summary>
    public string SubscriberKey { get; set; } = string.Empty;

    /// <summary>The report file the model came from, the same value its pages carry.</summary>
    public string ReportFile { get; set; } = string.Empty;

    /// <summary>The model entity name (empty for fields the model declared without a home table).</summary>
    public string Name { get; set; } = string.Empty;

    /// <summary>The Power Query (M) expression that loads the table, redacted on the same path subscriber SQL takes
    /// since an M source can embed a literal connection string. Null when the model declares none.</summary>
    public string? PowerQuery { get; set; }

    /// <summary>The warehouse database the expression resolved to, when it resolved.</summary>
    public string? SourceDatabase { get; set; }

    /// <summary>The warehouse schema the expression resolved to, when it resolved.</summary>
    public string? SourceSchema { get; set; }

    /// <summary>The warehouse table the expression resolved to, when it resolved.</summary>
    public string? SourceName { get; set; }

    /// <summary>The node key of the warehouse object the table loads from (a <see cref="CatalogObject.Key"/>), resolved
    /// at sync through lineage's identity resolution. This is what the semantic layer serves the model on: the table's
    /// measures, calculated columns, and relationships appear in that object's bundle. Null when the source did not
    /// resolve.</summary>
    public string? ObjectKey { get; set; }
}

/// <summary>
/// One column, calculated column, or measure defined on a <see cref="CatalogSubscriberModelTable"/>: how a report
/// computes its numbers (a measure's DAX), which its visuals only name. Keyed to its table by (subscriber key, report
/// file, table name).
/// </summary>
public class CatalogSubscriberModelField
{
    public long Id { get; set; }

    public Guid RepoId { get; set; }

    /// <summary>The owning subscriber's <see cref="CatalogSubscriber.ObjectKey"/>.</summary>
    public string SubscriberKey { get; set; } = string.Empty;

    /// <summary>The report file the model came from.</summary>
    public string ReportFile { get; set; } = string.Empty;

    /// <summary>The owning table's <see cref="CatalogSubscriberModelTable.Name"/>.</summary>
    public string TableName { get; set; } = string.Empty;

    /// <summary>The field's name within its table.</summary>
    public string Name { get; set; } = string.Empty;

    /// <summary><c>column</c>, <c>calculatedColumn</c>, or <c>measure</c>.</summary>
    public string Kind { get; set; } = string.Empty;

    /// <summary>A column's data type as the model declares it (<c>string</c>, <c>int64</c>, and so on).</summary>
    public string? DataType { get; set; }

    /// <summary>A calculated column's or measure's DAX expression, redacted on the same path subscriber SQL takes.
    /// Stored verbatim otherwise: nothing evaluates or type-checks it.</summary>
    public string? Expression { get; set; }

    /// <summary>A measure's author-written description.</summary>
    public string? Description { get; set; }
}

/// <summary>
/// One relationship between two tables of a report's semantic model, with its cardinality and whether it is active.
/// Kept apart from <see cref="CatalogObjectRelationship"/>, which records joins the warehouse's own code exhibits:
/// these join MODEL entities, and an inactive one applies only where a measure invokes it.
/// </summary>
public class CatalogSubscriberModelRelationship
{
    public long Id { get; set; }

    public Guid RepoId { get; set; }

    /// <summary>The owning subscriber's <see cref="CatalogSubscriber.ObjectKey"/>.</summary>
    public string SubscriberKey { get; set; } = string.Empty;

    /// <summary>The report file the model came from.</summary>
    public string ReportFile { get; set; } = string.Empty;

    /// <summary>The table on the many (or first) side.</summary>
    public string FromTable { get; set; } = string.Empty;

    /// <summary>Its joining column.</summary>
    public string? FromColumn { get; set; }

    /// <summary>The other table.</summary>
    public string ToTable { get; set; } = string.Empty;

    /// <summary>Its joining column.</summary>
    public string? ToColumn { get; set; }

    /// <summary><c>1:1</c>, <c>M:1</c>, <c>1:M</c>, or <c>M:M</c>.</summary>
    public string? Cardinality { get; set; }

    /// <summary>False when the relationship applies only where a measure invokes it with USERELATIONSHIP.</summary>
    public bool IsActive { get; set; }
}

/// <summary>
/// Computes <see cref="CatalogSubscriberReportVisual.ContentHash"/> from a visual's question-relevant content, so
/// both the writer (<c>CatalogSync</c>, hashing from the freshly extracted <c>LineageSubscriberVisual</c>/
/// <c>LineageSubscriberField</c>) and the control-plane question-generation enrichment step (hashing from the
/// <see cref="CatalogSubscriberReportVisual"/>/<see cref="CatalogSubscriberReportField"/> rows a prior sync wrote)
/// compute the identical value from the identical shape, so a sync that reproduces the same content is
/// detected as unchanged regardless of which side computes the hash.
/// </summary>
public static class SubscriberReportVisualHash
{
    /// <summary>One field's contribution to the hash input, in extraction order: role, table, column/measure,
    /// and whether it is a measure.</summary>
    public readonly record struct FieldContent(string Role, string TableName, string ColumnOrMeasure, bool IsMeasure);

    /// <summary>The lowercase-hex SHA-256 of the visual's title, visual type, and its fields (in the order
    /// given), each on its own line so no field's content can be mistaken for a concatenation of two others.
    /// </summary>
    public static string Compute(string? title, string visualType, IEnumerable<FieldContent> fields)
    {
        var builder = new System.Text.StringBuilder();
        builder.Append(title ?? string.Empty).Append('\n');
        builder.Append(visualType).Append('\n');
        foreach (var field in fields)
        {
            builder.Append(field.Role).Append('|')
                .Append(field.TableName).Append('|')
                .Append(field.ColumnOrMeasure).Append('|')
                .Append(field.IsMeasure).Append('\n');
        }
        return CatalogProjection.Hash(builder.ToString());
    }
}

/// <summary>
/// One natural-language business question a <see cref="CatalogSubscriberReportVisual"/> answers, generated from
/// its title, chart type, and projected fields. A visual carries 1-3 of these: a figure can be broad enough, or
/// specific enough, to read as more than one question a person would actually type, which is why this is not a
/// single column on the visual row. Generated and stored by a control-plane-only enrichment step that runs after
/// a sync, never by <c>tools/pbix-extract</c> or <see cref="CatalogSync"/> itself; regenerated only when the
/// owning visual's <see cref="CatalogSubscriberReportVisual.ContentHash"/> changes, so an unchanged visual keeps
/// its previously generated questions across syncs instead of calling the LLM again. A person can also add, edit, and
/// delete questions from the semantic layer page (<see cref="SubscriberQuestionOrigin.Manual"/>); generation never
/// replaces those.
/// </summary>
public class CatalogSubscriberReportVisualQuestion
{
    /// <summary>The longest question stored: the column's width, which generation and a person's edit both respect.</summary>
    public const int MaxQuestionLength = 400;

    public long Id { get; set; }

    public Guid RepoId { get; set; }

    /// <summary>The owning visual's <see cref="CatalogSubscriberReportVisual.VisualKey"/>.</summary>
    public string VisualKey { get; set; } = string.Empty;

    /// <summary>This question's position among its visual's 1-3 questions, 1-based.</summary>
    public int Ordinal { get; set; }

    /// <summary>The question text, as a person would actually type it.</summary>
    public string Question { get; set; } = string.Empty;

    /// <summary><see cref="SubscriberQuestionOrigin.Generated"/> (a sync wrote it) or
    /// <see cref="SubscriberQuestionOrigin.Manual"/> (a person added or edited it).</summary>
    public string Origin { get; set; } = SubscriberQuestionOrigin.Generated;

    /// <summary>Who last added or edited it; null for a generated question.</summary>
    public string? UpdatedBy { get; set; }

    /// <summary>When it was last added or edited by a person; null for a generated question.</summary>
    public DateTime? UpdatedUtc { get; set; }

    /// <summary>For a generated question, the model that wrote it, so a stored question says what generated it; null for
    /// a person's question and for one generated before questions recorded it.</summary>
    public string? Model { get; set; }
}

/// <summary>Where a <see cref="CatalogSubscriberReportVisualQuestion"/> came from, named once so the generator, the
/// editor, and the API cannot drift into spelling the same value differently.</summary>
public static class SubscriberQuestionOrigin
{
    /// <summary>Written by sync-time generation, and replaced by it when the visual changes.</summary>
    public const string Generated = "generated";

    /// <summary>Added or edited by a person. Generation never replaces it; it goes only with its visual.</summary>
    public const string Manual = "manual";
}

/// <summary>
/// One question/query pair the estate is willing to stand behind: the confirmed-example store POWERAI.md
/// Sections 6 and 8 specify. A row records that a question was answered by a particular query and that the
/// answer was CONFIRMED, either by having been derived from a report a team already runs in production
/// (<see cref="SemanticExampleProvenance.PowerBi"/>) or by a person accepting or correcting a generated answer
/// (<see cref="SemanticExampleProvenance.UserConfirmed"/>). It is what makes retrieval self-improving under
/// real usage: an answer confirmed today is an example the next similar question is matched against.
/// <para>
/// Unlike <see cref="CatalogSubscriberReportVisualQuestion"/>, which is repo-scoped and deleted and reinserted
/// wholesale on every sync, this table is APPEND-ONLY across syncs and never replaced by one. A human
/// confirmation is not a fact about the current contents of a repository, so a sync that no longer finds the
/// report a question came from must not erase the knowledge that the question was answered correctly. That is
/// also why <see cref="RepoId"/> is nullable: an example is attributed to a repo when one is known, and stays
/// estate-wide when it is not.
/// </para>
/// <para>
/// A rejection is NOT stored: POWERAI.md Section 6 is explicit that only correct, verified answers become
/// precedent. A query a person told us was wrong is not knowledge the estate should keep, and storing it would
/// risk a mistake resurfacing as if it were checked.
/// </para>
/// </summary>
public class CatalogSemanticExample
{
    public long Id { get; set; }

    /// <summary>The repo this example is attributed to, or null when it belongs to no single repo. Nullable
    /// because a confirmation is a fact about the estate rather than about one repository's contents, and
    /// because the question a person confirms may have been answered from objects several repos populate.</summary>
    public Guid? RepoId { get; set; }

    /// <summary>The question as a person would type it.</summary>
    public string Question { get; set; } = string.Empty;

    /// <summary>The query that answers it. Stored verbatim: this is the text a later answer is adapted from,
    /// so normalizing or reformatting it would change what a caller is shown as precedent.</summary>
    public string Sql { get; set; } = string.Empty;

    /// <summary>The warehouse objects <see cref="Sql"/> reads, newline-joined in the order they were resolved,
    /// exactly as <see cref="CatalogSubscriberQuery.ObjectKeys"/> stores them. Empty when the caller named
    /// none.</summary>
    public string ObjectKeys { get; set; } = string.Empty;

    /// <summary>Where the example came from: <see cref="SemanticExampleProvenance.PowerBi"/> or
    /// <see cref="SemanticExampleProvenance.UserConfirmed"/>. Kept as a value rather than inferred from which
    /// table a row came from, so a caller weighing two matches can tell "a dashboard asks this" from "a person
    /// checked this" without knowing how the store is laid out.</summary>
    public string Provenance { get; set; } = string.Empty;

    /// <summary>The retrieval score the confirmed answer was built from, or null when it was composed without
    /// a prior match. This is the similarity that was actually observed, never a model's self-rating: POWERAI.md
    /// Section 6 rests on the difference, because a wrong query can sound exactly as confident as a right one.</summary>
    public int? Confidence { get; set; }

    /// <summary>When the example was confirmed.</summary>
    public DateTime ConfirmedUtc { get; set; }

    /// <summary>Who confirmed it (the subject claim, falling back to the principal's name), or null for an
    /// example that no interactive user stands behind.</summary>
    public string? ConfirmedBy { get; set; }

    /// <summary>The lowercase-hex SHA-256 of the normalized question and SQL, carrying a UNIQUE index. Confirming
    /// the same pair twice is a person reaffirming an answer, not a second piece of knowledge, so the existing
    /// row is refreshed instead of the store filling with duplicates that would each score identically and crowd
    /// out every other match.</summary>
    public string ContentHash { get; set; } = string.Empty;

    /// <summary>The datasource this example's <see cref="Sql"/> runs against, in the same whole-reference shape
    /// the DataOps query surface requires (a <c>${env:...}</c>/<c>${keyvault:...}</c> token or an <c>@alias</c>,
    /// never an inline connection string): see <c>ComputeTaskPayload.IsWholeReference</c> and
    /// <c>PrepareQueryRequest.Reference</c>. Null for an example confirmed before a datasource was chosen for it
    /// (including every row extracted from a PowerBI visual, which names a model entity rather than a live
    /// connection). Auto-running a trusted match needs this: it is what tells the DataOps prepare step which
    /// connection to run <see cref="Sql"/> against, the same way a person picks a datasource from the GUI before
    /// asking a question.</summary>
    public string? SourceRef { get; set; }

    /// <summary>The AI context whose approved version wrote this example (<see cref="SemanticExampleProvenance.AiContext"/>),
    /// or null for one a person confirmed or a report gave. A context's examples go with its approval: revoking it, or
    /// a file that no longer gives the question, removes them.</summary>
    public string? AiContext { get; set; }
}

/// <summary>
/// One Power BI report specification held by the semantic layer for a subscriber: the canonical YAML
/// <c>tools/pbix-extract</c> writes, which a sync reads exactly as it reads a specification committed to the
/// repository. This is what lets a report's pages, visuals and semantic model reach the catalog on a machine that
/// cannot extract the report itself, above all the control plane, which by design carries no extractor and syncs
/// clones whose <c>.pbix</c> files are usually git-ignored.
/// <para>
/// Two origins share the row shape (<see cref="SqlFlow.Lineage.Collection.ReportSpecOrigin"/>). An <c>upload</c> is
/// a person's: it was extracted in the isolated extractor or published from the CLI, and it stays until someone
/// deletes it. An <c>extracted</c> row is a sync's own copy of a <c>.pbix</c> the repository declares, refreshed
/// whenever a sync can extract that report and dropped once the repository stops declaring it. Neither is part of
/// the repo-scoped subscriber rows a sync deletes and rebuilds, which is the point: the rows derived from these
/// are rebuilt from them on every pass instead of vanishing when a pass cannot extract.
/// </para>
/// </summary>
public class CatalogSemanticReportSpec
{
    public long Id { get; set; }

    /// <summary>The repo whose subscriber the report belongs to.</summary>
    public Guid RepoId { get; set; }

    /// <summary>The subscriber's <see cref="CatalogSubscriber.ObjectKey"/>. A soft link: an upload for a subscriber
    /// the repository no longer declares is kept (and listed as such) rather than silently deleted.</summary>
    public string SubscriberKey { get; set; } = string.Empty;

    /// <summary>The report label its pages carry (<c>Sales.pbix</c>, or a path under a directory of reports).</summary>
    public string ReportFile { get; set; } = string.Empty;

    /// <summary><c>upload</c> or <c>extracted</c>.</summary>
    public string Origin { get; set; } = string.Empty;

    /// <summary>The canonical, credential-redacted specification.</summary>
    public string Spec { get; set; } = string.Empty;

    /// <summary>The lowercase-hex SHA-256 of <see cref="Spec"/>, so a sync can tell an unchanged copy from a new one
    /// without comparing the text.</summary>
    public string ContentHash { get; set; } = string.Empty;

    /// <summary>The lowercase-hex SHA-256 of the row's identity (repo, subscriber, origin, report), carrying a UNIQUE
    /// index: the identity columns together are wider than an index key may be.</summary>
    public string IdentityHash { get; set; } = string.Empty;

    /// <summary>How many pages the report has, counted when the row was written.</summary>
    public int Pages { get; set; }

    /// <summary>How many question-asking visuals the report has.</summary>
    public int Visuals { get; set; }

    /// <summary>How many tables its semantic model has.</summary>
    public int Tables { get; set; }

    /// <summary>How many measures its semantic model defines.</summary>
    public int Measures { get; set; }

    /// <summary>Who wrote the row: the uploading user, or null for a sync's own copy.</summary>
    public string? UpdatedBy { get; set; }

    public DateTime UpdatedUtc { get; set; }
}

/// <summary>Computes <see cref="CatalogSemanticReportSpec.IdentityHash"/>, so every writer derives the same identity.</summary>
public static class SemanticReportSpecIdentity
{
    /// <summary>The identity of one stored specification. Each part is on its own line so no part can run into the
    /// next and hash alike.</summary>
    public static string Compute(Guid repoId, string subscriberKey, string origin, string reportFile)
    {
        ArgumentNullException.ThrowIfNull(subscriberKey);
        ArgumentNullException.ThrowIfNull(origin);
        ArgumentNullException.ThrowIfNull(reportFile);
        return CatalogProjection.Hash(
            string.Join('\n', repoId.ToString("D"), subscriberKey, origin, reportFile));
    }
}

/// <summary>The provenances a <see cref="CatalogSemanticExample"/> can carry, named once so the writer, the
/// search, and the API surface cannot drift into spelling the same value differently.</summary>
public static class SemanticExampleProvenance
{
    /// <summary>Derived from an extracted PowerBI report visual: a question a dashboard already asks in
    /// production.</summary>
    public const string PowerBi = "powerbi";

    /// <summary>Accepted or corrected by a person: a question this estate has answered and checked.</summary>
    public const string UserConfirmed = "user-confirmed";

    /// <summary>Given by an AI context file and approved, with the rest of its context, by an admin.</summary>
    public const string AiContext = "ai-context";

    /// <summary>Whether <paramref name="value"/> is one of the provenances above.</summary>
    public static bool IsKnown(string? value)
        => string.Equals(value, PowerBi, StringComparison.Ordinal)
            || string.Equals(value, UserConfirmed, StringComparison.Ordinal)
            || string.Equals(value, AiContext, StringComparison.Ordinal);
}

/// <summary>
/// Computes <see cref="CatalogSemanticExample.ContentHash"/> from a question and its query, so the writer and
/// any later reader agree on when two confirmations are the same fact. Whitespace and case are normalized away
/// because "What is our revenue?" retyped with a different capital letter or a stray double space is the same
/// question a person confirmed before, and storing it twice would double its weight in every future search.
/// </summary>
public static class SemanticExampleHash
{
    /// <summary>The lowercase-hex SHA-256 of the whitespace-collapsed, lowercased question and SQL, separated
    /// by a newline so no question's text can run into a query's and hash alike.</summary>
    public static string Compute(string question, string sql)
        => CatalogProjection.Hash($"{Collapse(question)}\n{Collapse(sql)}");

    /// <summary>Collapses every run of whitespace to one space, trims, and lowercases.</summary>
    private static string Collapse(string value)
        => string.Join(' ', value.Split(
            (char[]?)null, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            .ToLowerInvariant();
}

/// <summary>
/// One flow-level dependency in a repo's execution plan: <see cref="ToFlow"/> must wait for <see cref="FromFlow"/>
/// because of the objects one writes and the other reads. This is the edge set behind the waves; together with
/// <see cref="CatalogPipeline.Wave"/> it is the executable order of the estate's pipelines. Repo-scoped and fully
/// replaced on each sync.
/// </summary>
public class CatalogFlowDependency
{
    public long Id { get; set; }

    public Guid RepoId { get; set; }

    public string FromFlow { get; set; } = string.Empty;

    public string ToFlow { get; set; } = string.Empty;

    public Guid FromPipelineId { get; set; }

    public Guid ToPipelineId { get; set; }

    /// <summary>The object names that mediate the dependency, comma-joined for display.</summary>
    public string ViaObjects { get; set; } = string.Empty;
}

/// <summary>One file a run processed (file flows): the drill-down detail under a <see cref="CatalogRun"/>.</summary>
public class CatalogRunFile
{
    public long Id { get; set; }

    public Guid RunId { get; set; }

    public Guid? RepoId { get; set; }

    public string Name { get; set; } = string.Empty;

    public string? Path { get; set; }

    /// <summary>The source file's last-modified timestamp (a file flow's <c>processedFiles[].modified</c>); null
    /// for an export output or a file whose store did not report one. Persisted so the pipeline-level file view
    /// can sort by it and answer "what is the newest file this pipeline has seen".</summary>
    public DateTimeOffset? Modified { get; set; }

    public long Rows { get; set; }

    public int Columns { get; set; }

    public long SizeBytes { get; set; }

    /// <summary>The content hash (lowercase hex MD5) of the file's bytes, when the producing flow records one (a copy
    /// flow does). Null for a flow that reports no hash. Lets the file view show whether a re-run actually changed the
    /// file, and a downstream reader compare byte-identity without re-reading the file.</summary>
    public string? Hash { get; set; }
}

/// <summary>
/// One database object found added, changed, or dropped: the schema history of the managed estate as a queryable
/// table instead of a git log. Two things write it (<see cref="Origin"/>). A source-control snapshot (an scm run)
/// writes one row per object file its commit added, changed or deleted. The catalog itself writes one row per object
/// whose columns a pass read differently from the columns it last read (a repository sync's connected read, the run
/// trace's generating DDL, or a schema registration run), with the columns that moved in <see cref="Columns"/>. So
/// "what changed in the warehouse this week" is a date-ordered read whether or not a snapshot flow watches the
/// database. A pass that finds nothing writes no rows, which is the honest answer.
/// </summary>
public class CatalogSchemaChange
{
    public long Id { get; set; }

    public Guid RepoId { get; set; }

    /// <summary>The run that observed the difference: the scm run of a <see cref="SchemaChangeOrigins.Snapshot"/>
    /// row, or the schema registration run whose live read found a <see cref="SchemaChangeOrigins.Sync"/> row. Null
    /// when a repository sync found it, which is no run.</summary>
    public Guid? RunId { get; set; }

    /// <summary>The flow behind <see cref="RunId"/>, so the change can be traced back to the document that found it.
    /// Null when the run predates its pipeline row (a run recorded before the estate was synced), and for a change a
    /// repository sync found.</summary>
    public Guid? PipelineId { get; set; }

    /// <summary>What recorded the row: <see cref="SchemaChangeOrigins.Snapshot"/> (an scm run's commit, whose diff
    /// holds the DDL) or <see cref="SchemaChangeOrigins.Sync"/> (the catalog's own reads of the object's columns,
    /// whose difference is <see cref="Columns"/>).</summary>
    public string Origin { get; set; } = SchemaChangeOrigins.Snapshot;

    /// <summary>The catalog object a <see cref="SchemaChangeOrigins.Sync"/> row is about (server reference + database +
    /// schema + name), so its columns then can be set against the ones the catalog holds now. Null on a snapshot row,
    /// whose object is named by its file in the snapshot repository.</summary>
    public string? ObjectKey { get; set; }

    /// <summary>The database the object lives in, as the snapshot resolved it (the repository folder name), or as the
    /// catalog holds it.</summary>
    public string Database { get; set; } = string.Empty;

    /// <summary>The object category: on a snapshot row its repository folder (Table, View, StoredProcedure, and so on),
    /// on a sync row the catalog's kind of the object (Table, View, Function, and so on).</summary>
    public string Category { get; set; } = string.Empty;

    /// <summary>The object's schema, or null for a schema-less object (a database DDL trigger, a schema itself).</summary>
    public string? Schema { get; set; }

    public string Name { get; set; } = string.Empty;

    /// <summary>What happened: <c>Added</c>, <c>Changed</c>, or <c>Deleted</c> (see <see cref="SchemaChangeKinds"/>).</summary>
    public string ChangeType { get; set; } = string.Empty;

    /// <summary>The commit the snapshot landed on, so a row links straight to the diff that proves it. Null when
    /// the run committed nothing (a dry run) or pushed no remote.</summary>
    public string? CommitSha { get; set; }

    /// <summary>When the snapshot ran, or when the pass that read the difference ran, in UTC: the resolution at which
    /// the change is dated. A change is dated to the pass that first SAW it, which is not necessarily when the DDL
    /// ran: a daily snapshot dates it to the day, a sync to its own sync.</summary>
    public DateTime OccurredUtc { get; set; }

    /// <summary>The columns that moved, on a <see cref="SchemaChangeOrigins.Sync"/> row: each one added, dropped, or
    /// changed in type, nullability or place. An object the catalog saw for the first time lists every column it read
    /// as added. Empty on a snapshot row.</summary>
    public List<CatalogSchemaChangeColumn> Columns { get; set; } = [];
}

/// <summary>The three differences a schema change can record, for an object and for one of its columns. Compared
/// ordinally; stored as written here.</summary>
public static class SchemaChangeKinds
{
    public const string Added = "Added";
    public const string Changed = "Changed";
    public const string Deleted = "Deleted";
}

/// <summary>
/// One change to the type of a column that already exists, as one run reported it (TypeChangeReport in SqlFlow.Core,
/// read from run.json's <c>result.typeChanges</c>): where the column is, from which type to which, the change's tier
/// and outcome, and what the run found. Read by object and column, newest first, it is the column's type history;
/// read by run, it is what the run did about each change. A run that considered no change writes no rows. Written by
/// the same one-run-one-insert path as every other run detail, replaced whole when a run is projected again, and kept
/// like <see cref="CatalogSchemaChange"/>: removed only with its repository, since a history that forgets is not one.
/// </summary>
public class CatalogColumnTypeChange
{
    public long Id { get; set; }

    public Guid RepoId { get; set; }

    /// <summary>The run that reported the change.</summary>
    public Guid RunId { get; set; }

    /// <summary>The run's pipeline (a soft link, like every pipeline id on a run detail).</summary>
    public Guid PipelineId { get; set; }

    /// <summary>The changed object's catalog key (server reference, database, schema and name, as
    /// <see cref="CatalogObject.Key"/> and <see cref="CatalogObjectColumn.ObjectKey"/> hold it): the object the run's
    /// pipeline writes under that name, or the key composed from the pipeline's target server when lineage names none.</summary>
    public string ObjectKey { get; set; } = string.Empty;

    /// <summary>The table or view as the run named it (<c>[database].[schema].[name]</c> for a target,
    /// <c>[schema].[name]</c> for a typed view).</summary>
    public string TableName { get; set; } = string.Empty;

    /// <summary>The flow layer the change is in: <c>target</c> (an ingestion flow's target) or <c>view</c> (a file
    /// flow's typed view).</summary>
    public string Layer { get; set; } = string.Empty;

    public string ColumnName { get; set; } = string.Empty;

    /// <summary>The column's type before the change, rendered with its length or precision.</summary>
    public string FromType { get; set; } = string.Empty;

    /// <summary>The type the change is to.</summary>
    public string ToType { get; set; } = string.Empty;

    /// <summary><c>Widening</c>, <c>CheckedConversion</c> or <c>Manual</c> (TypeChangeTier in SqlFlow.Core).</summary>
    public string Tier { get; set; } = string.Empty;

    /// <summary>What became of the change (TypeChangeStatus in SqlFlow.Core): <c>Applied</c>, <c>Pending</c>,
    /// <c>Refused</c>, <c>Manual</c>, <c>KeptWider</c>, <c>Planned</c>, <c>Resumed</c> or <c>RolledBack</c>.</summary>
    public string Status { get; set; } = string.Empty;

    /// <summary>True when the change rewrites every row rather than being recorded in metadata only.</summary>
    public bool RewritesTable { get; set; }

    /// <summary>True for a key, hash, identity or primary-key column.</summary>
    public bool IsKey { get; set; }

    /// <summary>The flow setting the change needs (<c>schema.convertTypes</c>, say), or null when it needs none.</summary>
    public string? RequiresOptIn { get; set; }

    /// <summary>The rows the table held when the change was considered; null when they were not counted.</summary>
    public long? Rows { get; set; }

    /// <summary>For a refusal, how many stored values do not convert without loss.</summary>
    public long? FailingValues { get; set; }

    /// <summary>For a refusal, a sample of the values that do not convert, as a JSON array of
    /// <c>{"value": ..., "rows": ...}</c>; null when there is none.</summary>
    public string? SampleJson { get; set; }

    /// <summary>The full explanation: why, what the engine did, and what to do next (redacted).</summary>
    public string Message { get; set; } = string.Empty;

    /// <summary>The steps to make the change by hand, as a JSON array of strings; null when there are none.</summary>
    public string? ManualStepsJson { get; set; }

    /// <summary>When the run reported the change: its end, or when it was recorded for a run that names no end.</summary>
    public DateTime OccurredUtc { get; set; }

    /// <summary>Who asked for the run (<see cref="CatalogRun.RequestedBy"/>); null for a run recorded from its artifact
    /// alone.</summary>
    public string? RequestedBy { get; set; }
}

/// <summary>What writes a <see cref="CatalogSchemaChange"/> row. Compared ordinally; stored as written here.</summary>
public static class SchemaChangeOrigins
{
    /// <summary>A source-control (scm) run's snapshot commit.</summary>
    public const string Snapshot = "Snapshot";

    /// <summary>The catalog's own reads of an object's columns, compared with the columns it read before.</summary>
    public const string Sync = "Sync";
}

/// <summary>
/// One column of a <see cref="CatalogSchemaChange"/> that the catalog read differently from the time before: added
/// (only the <c>To</c> side), dropped (only the <c>From</c> side), or changed (both sides; its type, its nullability, or
/// its place among the columns both reads hold). Types are as the catalog renders them, with length and precision
/// (<c>nvarchar(100)</c>, <c>decimal(18,2)</c>).
/// </summary>
public class CatalogSchemaChangeColumn
{
    public long Id { get; set; }

    /// <summary>The change this column is part of (<see cref="CatalogSchemaChange.Id"/>).</summary>
    public long SchemaChangeId { get; set; }

    public string Name { get; set; } = string.Empty;

    /// <summary><see cref="SchemaChangeKinds.Added"/>, <see cref="SchemaChangeKinds.Changed"/> or
    /// <see cref="SchemaChangeKinds.Deleted"/>.</summary>
    public string ChangeType { get; set; } = string.Empty;

    /// <summary>The type it had before; null for an added column, or one whose type the earlier read did not say.</summary>
    public string? FromType { get; set; }

    /// <summary>The type it has now; null for a dropped column, or one whose type this read did not say.</summary>
    public string? ToType { get; set; }

    public bool? FromNullable { get; set; }

    public bool? ToNullable { get; set; }

    /// <summary>Its 1-based position before; null for an added column.</summary>
    public int? FromOrdinal { get; set; }

    /// <summary>Its 1-based position now; null for a dropped column.</summary>
    public int? ToOrdinal { get; set; }

    /// <summary>The change this column is part of.</summary>
    public CatalogSchemaChange? SchemaChange { get; set; }
}

/// <summary>One data-quality assertion a run evaluated: the drill-down detail under a <see cref="CatalogRun"/>.</summary>
public class CatalogRunAssertion
{
    public long Id { get; set; }

    public Guid RunId { get; set; }

    public Guid? RepoId { get; set; }

    public string Name { get; set; } = string.Empty;

    /// <summary>The assertion's first-column result string ("" / a value / "0" on error).</summary>
    public string Result { get; set; } = string.Empty;

    public string AssertedValue { get; set; } = string.Empty;

    /// <summary>True when the assertion ran without an evaluation error.</summary>
    public bool Evaluated { get; set; }

    public string? Error { get; set; }
}

/// <summary>
/// One generated SQL statement a run executed, in execution order: the central, queryable trace log. Every
/// statement the engine produced for a run (the kind-specific <c>sqlTrace</c>, a file flow's <c>ddlExecuted</c>,
/// and surrogate-key statements) is projected here from the on-disk run.json, so a run's exact SQL can be read,
/// searched, and diffed from the database instead of the file. Drill-down under a <see cref="CatalogRun"/>; this
/// is the V3 equivalent of the legacy flw.SysLog.TraceLog.
/// </summary>
public class CatalogRunStatement
{
    public long Id { get; set; }

    public Guid RunId { get; set; }

    public Guid? RepoId { get; set; }

    /// <summary>1-based position in the run's execution order (across every source, in projection order).</summary>
    public int Ordinal { get; set; }

    /// <summary>When the statement was generated (UTC): the interleave key that places it at its point in the
    /// run's event timeline (the Events view merges statements and <see cref="CatalogRunEvent"/> rows by this
    /// instant). Null on rows projected from an artifact that predates the timestamped trace.</summary>
    public DateTime? TimestampUtc { get; set; }

    /// <summary>The run step that produced the statement (for example staging.create, target.evolve, schema.ddl,
    /// surrogateKey).</summary>
    public string Step { get; set; } = string.Empty;

    public string Sql { get; set; } = string.Empty;

    /// <summary>The error this exact statement raised, or null when it succeeded (or was never reached). Exactly
    /// one statement per failed run carries this: the one whose execution threw. It lets the Statements view flag
    /// the culprit instead of leaving every row looking identical.</summary>
    public string? Error { get; set; }
}

/// <summary>
/// One canonical run event: a progress, decision, or warning event the engine published while the run executed
/// (a file it started reading, the watermark it resolved, a stage summary with rows and timing, an engine
/// decision, a warning). Projected from the run.json <c>events</c> array at completion; while a run is live the
/// node streams these rows in as the events happen, so the run detail's Events view updates in flight. Generated
/// SQL is deliberately not duplicated here: statements live in <see cref="CatalogRunStatement"/> and the two
/// streams are interleaved by timestamp when the timeline is shown. Drill-down under a <see cref="CatalogRun"/>.
/// </summary>
public class CatalogRunEvent
{
    public long Id { get; set; }

    public Guid RunId { get; set; }

    public Guid? RepoId { get; set; }

    /// <summary>1-based position in the run's event order (publication order).</summary>
    public int Ordinal { get; set; }

    /// <summary>When the event happened (UTC).</summary>
    public DateTime TimestampUtc { get; set; }

    /// <summary>The event's level: trace, debug, info, warning, or error (see RunEventLevels in SqlFlow.Core).</summary>
    public string Level { get; set; } = string.Empty;

    /// <summary>The run step or stage the event belongs to (for example source.open, incremental,
    /// target.evolve); null for flow-level events that have no stage.</summary>
    public string? Step { get; set; }

    public string Message { get; set; } = string.Empty;

    /// <summary>Row count attached to the event (a stage summary, a file read), when the emitter measured one.</summary>
    public long? Rows { get; set; }

    /// <summary>Elapsed milliseconds attached to the event (a stage summary), when the emitter measured one.</summary>
    public double? ElapsedMs { get; set; }
}

/// <summary>How long one storage area's data stays (an area of the Maintenance page: SQLFlow's own, or one a host module
/// describes), as an admin set it from the GUI so the automatic cleanup can apply it without a redeploy. No row, or a null
/// <see cref="Days"/>, means the area's data stays until something else removes it, which is where every area starts.</summary>
public class CatalogRetentionSetting
{
    /// <summary>The storage area's stable id (<c>sqlflow.run-statements</c>, say).</summary>
    public string AreaId { get; set; } = string.Empty;

    /// <summary>How many days the area's data stays before the automatic cleanup removes it; null when no limit is set.
    /// What the area always keeps (each flow's latest run, say) is kept whatever the days.</summary>
    public int? Days { get; set; }

    /// <summary>When the setting was last changed (UTC).</summary>
    public DateTime UpdatedUtc { get; set; }

    /// <summary>Who last changed the setting (the caller's username); null when no caller was named.</summary>
    public string? UpdatedBy { get; set; }
}

/// <summary>One cleanup of a storage area: an admin's "clean up now", or an automatic pass that removed something or failed.
/// It records who asked, at which cut-off, how many rows went and how it ended, so what maintenance removed is never a
/// mystery. A row with no <see cref="CompletedUtc"/> is a cleanup still running.</summary>
public class CatalogMaintenanceCleanup
{
    public long Id { get; set; }

    /// <summary>The storage area cleaned.</summary>
    public string AreaId { get; set; } = string.Empty;

    /// <summary><c>manual</c> (an admin's "clean up now") or <c>automatic</c> (the retention an admin set, applied by the
    /// control plane's cleanup pass).</summary>
    public string Trigger { get; set; } = string.Empty;

    /// <summary>Who asked for a manual cleanup, or who set the retention an automatic one applied; null when unknown.</summary>
    public string? Actor { get; set; }

    /// <summary>The control-plane host that ran the cleanup, so a host that restarts closes the cleanups it was running and
    /// leaves another replica's alone.</summary>
    public string Host { get; set; } = string.Empty;

    /// <summary>The days the cleanup kept.</summary>
    public int Days { get; set; }

    /// <summary>The cut-off: data older than this went, apart from what the area always keeps.</summary>
    public DateTime OlderThanUtc { get; set; }

    public DateTime StartedUtc { get; set; }

    /// <summary>When the cleanup ended; null while it runs.</summary>
    public DateTime? CompletedUtc { get; set; }

    /// <summary>How many rows (or, for an area of one column, values) it removed.</summary>
    public long Removed { get; set; }

    /// <summary>Why it failed or stopped, redacted; null when it finished.</summary>
    public string? Error { get; set; }
}

/// <summary>One surrogate-key generation outcome of a run (ingestion flows): the IDENTITY-backed lookup-table
/// assignment, log-only (a failure never rolled back the load). Drill-down under a <see cref="CatalogRun"/>; the
/// statements it ran are in <see cref="CatalogRunStatement"/>.</summary>
public class CatalogRunSurrogateKey
{
    public long Id { get; set; }

    public Guid RunId { get; set; }

    public Guid? RepoId { get; set; }

    public int SurrogateKeyId { get; set; }

    public string SurrogateTable { get; set; } = string.Empty;

    public string SurrogateColumn { get; set; } = string.Empty;

    /// <summary>True when the surrogate was generated on a different server than the flow's target.</summary>
    public bool IsRemote { get; set; }

    /// <summary>New distinct business keys inserted into the lookup table.</summary>
    public long KeysGenerated { get; set; }

    /// <summary>Base/target rows stamped with a surrogate value.</summary>
    public long RowsStamped { get; set; }

    /// <summary>True when the spec ran without an error.</summary>
    public bool Executed { get; set; }

    public string? Error { get; set; }
}

/// <summary>One per-metric health-check summary of a run (hc flows): the anomaly and model-provenance counts, so
/// a GUI can show data-quality dashboards straight from the database (the full scored series stays in the on-disk
/// healthcheck.json report). Drill-down under a <see cref="CatalogRun"/>.</summary>
public class CatalogRunHealthCheckMetric
{
    public long Id { get; set; }

    public Guid RunId { get; set; }

    public Guid? RepoId { get; set; }

    public string Name { get; set; } = string.Empty;

    /// <summary>Dates in the scored series (observed plus imputed).</summary>
    public int SeriesPoints { get; set; }

    /// <summary>Dates absent from the source whose value was imputed.</summary>
    public int ImputedPoints { get; set; }

    /// <summary>Trailing points excluded from anomaly counting (data may still be arriving).</summary>
    public int ImmaturePoints { get; set; }

    public int Anomalies { get; set; }

    /// <summary>Regime changes PELT reported in this metric's residuals.</summary>
    public int LevelShifts { get; set; }

    /// <summary>True when this run trained the metric's model; false when it scored with the stored one.</summary>
    public bool ModelTrained { get; set; }

    public string? ModelTrainer { get; set; }

    /// <summary>Why the metric could not be scored, when it failed; null when it scored.</summary>
    public string? Error { get; set; }
}

/// <summary>
/// One column of a catalog object, captured by the derived (connected) lineage tier from the live database, so the
/// catalog is a cross-repo data dictionary: a GUI answers "every table/view with a column named X" across all
/// repos. Keyed to its global <see cref="CatalogObject"/> by <see cref="ObjectKey"/> (a soft link, no FK, since
/// objects are upserted globally). Only populated by a <c>--connect</c> sync.
/// </summary>
public class CatalogObjectColumn
{
    public long Id { get; set; }

    /// <summary>The owning object's global key (server reference + database + schema + name).</summary>
    public string ObjectKey { get; set; } = string.Empty;

    /// <summary>1-based column position in the object.</summary>
    public int Ordinal { get; set; }

    public string Name { get; set; } = string.Empty;

    /// <summary>The SQL Server type rendered with length/precision (for example <c>nvarchar(100)</c>, <c>decimal(18,2)</c>).</summary>
    public string? DataType { get; set; }

    public bool Nullable { get; set; }

    /// <summary>Which tier supplied this column set: <c>Derived</c> (read live from the database),
    /// <c>Observed</c> (parsed from the CREATE TABLE the run executed), or <c>Declared</c>. The sync keeps a
    /// live (derived) dictionary from being overwritten by an offline (observed) one.</summary>
    public string Tier { get; set; } = string.Empty;
}

/// <summary>
/// An allow-list entry for one column of a catalog object: whether an AI assistant's queries may read it, and what it
/// means. Rows are written only when an admin approves an AI context (<see cref="CatalogAiContext"/>) listing the
/// column, and removed when that approval is revoked or the context stops listing it. The model is default-deny: a
/// column with no row here at all, or a row with <see cref="IsAllowed"/> false, cannot be read; only a row with
/// <see cref="IsAllowed"/> true opens it up. This closes the gap a blacklist cannot: an object the catalog has no
/// record of (a synonym, or anything else not harvested into the catalog) has no allow-list entry either, so it is
/// refused by the same rule rather than passing unchecked.
///
/// Deliberately its own table, not a flag on <see cref="CatalogObjectColumn"/>, because that table is fully
/// replaced (delete-by-key + re-insert) on every connected sync; a flag living there would be silently lost the
/// next time the object's columns are re-read from the live database. Keyed to the column by
/// <see cref="ObjectKey"/> + <see cref="ColumnName"/> (a soft link, no FK, matching the rest of the catalog), so
/// the policy survives a sync even for a column the sync has not (yet) seen - and a column a future sync
/// discovers for the first time starts out with no row, so it starts out denied until an admin reviews it.
/// </summary>
public class CatalogColumnPolicy
{
    public long Id { get; set; }

    /// <summary>The owning object's global key (server reference + database + schema + name).</summary>
    public string ObjectKey { get; set; } = string.Empty;

    public string ColumnName { get; set; } = string.Empty;

    /// <summary>True to let AI-facing search/describe results and ad-hoc queries read the column. Stored
    /// (rather than the row's mere presence meaning "allowed") so a column can be explicitly denied again
    /// without deleting the row's audit trail. Absent entirely, the column defaults to denied.</summary>
    public bool IsAllowed { get; set; }

    /// <summary>Why the column is restricted, shown alongside the flag in the management UI (for example
    /// "PII" or "compensation data"). Optional context, not enforced.</summary>
    public string? Reason { get; set; }

    /// <summary>The column's business meaning as the semantic layer states it (for example "Line amount in the
    /// reporting currency, excluding tax"). Lives on the policy row because this row already IS the semantic layer's per-column
    /// record: the allow-list decides whether the column is in the layer at all, and this says what it means
    /// once it is. Only served to an assistant while <see cref="IsAllowed"/> is true.</summary>
    public string? Description { get; set; }

    /// <summary>Other words a person uses for this column (for example "turnover" for <c>NetRevenue</c>),
    /// newline-joined, matched by the semantic layer search so a business term finds the physical column.</summary>
    public string? Synonyms { get; set; }

    /// <summary>The identity (subject claim) that last changed this row, for an audit trail on a restriction
    /// that gates what an AI assistant may read: the admin who approved the context that wrote it.</summary>
    public string? UpdatedBy { get; set; }

    public DateTime UpdatedUtc { get; set; }

    /// <summary>The AI context whose approved version wrote this row, or null for a row written before contexts were
    /// files (kept only so it can be exported). Only the context's own approval and revocation write or remove it.</summary>
    public string? AiContext { get; set; }
}

/// <summary>
/// The semantic layer's table-level business context for one catalog object: what the table means, what people
/// call it, and which columns identify one of its rows. Whether the object is IN the layer is not stored here: an
/// object is in the layer exactly when at least one of its columns is allow-listed (<see cref="CatalogColumnPolicy"/>),
/// so the allow-list stays the single decision about what an assistant may see, and this row only annotates it.
/// Its own table, keyed by <see cref="ObjectKey"/> (a soft link, no FK), for the same reason the column policy is:
/// <see cref="CatalogObject"/> rows are upserted by every sync and must not carry admin-authored state.
/// </summary>
public class CatalogSemanticObject
{
    public long Id { get; set; }

    /// <summary>The annotated object's global key (server reference + database + schema + name).</summary>
    public string ObjectKey { get; set; } = string.Empty;

    /// <summary>The name a business reader knows the table by (for example "Order lines"), or null.</summary>
    public string? BusinessName { get; set; }

    /// <summary>What one row of the table represents and anything a query author must know about it.</summary>
    public string? Description { get; set; }

    /// <summary>Other words a person uses for the table, newline-joined, matched by the semantic layer search.</summary>
    public string? Synonyms { get; set; }

    /// <summary>The curated key: the columns identifying one row, comma-joined in key order. Outranks the key the
    /// lineage sync interprets from the codebase (<see cref="CatalogObject.KeyColumns"/>) because a person stated
    /// it. Every column must be allow-listed when it is saved, and it is only served while all of them still are.</summary>
    public string? KeyColumns { get; set; }

    public string? UpdatedBy { get; set; }

    public DateTime UpdatedUtc { get; set; }

    /// <summary>The AI context whose approved version wrote this row, or null for a row written before contexts were
    /// files (kept only so it can be exported). Only the context's own approval and revocation write or remove it.</summary>
    public string? AiContext { get; set; }
}

/// <summary>
/// An admin-declared join between two semantic layer tables: the relationship a person vouches for, served to an
/// assistant beside the ones the lineage sync infers from the codebase (<see cref="CatalogObjectRelationship"/>).
/// Declared because a warehouse often has joins nothing in its code exhibits yet, or several inferred joins of
/// which only one is correct. Column lists are comma-joined and positionally paired. Every column must be
/// allow-listed when the row is saved, and the row is only served while all of them still are.
/// </summary>
public class CatalogSemanticRelationship
{
    public long Id { get; set; }

    /// <summary>The referencing (typically fact) side's global object key.</summary>
    public string FromObjectKey { get; set; } = string.Empty;

    public string FromColumns { get; set; } = string.Empty;

    /// <summary>The referenced (typically dimension) side's global object key.</summary>
    public string ToObjectKey { get; set; } = string.Empty;

    public string ToColumns { get; set; } = string.Empty;

    /// <summary>The join a query should use: <see cref="SemanticJoinType.Inner"/> or <see cref="SemanticJoinType.Left"/>.</summary>
    public string JoinType { get; set; } = SemanticJoinType.Inner;

    /// <summary>When to use this join, or what it means, in a sentence.</summary>
    public string? Description { get; set; }

    /// <summary>The lowercase-hex SHA-256 of the normalized endpoints, carrying a UNIQUE index: the four identity
    /// columns together are far wider than an index key may be, and declaring the same join twice is one fact.</summary>
    public string IdentityHash { get; set; } = string.Empty;

    public string? UpdatedBy { get; set; }

    public DateTime UpdatedUtc { get; set; }

    /// <summary>The AI context whose approved version wrote this row, or null for a row written before contexts were
    /// files (kept only so it can be exported). Only the context's own approval and revocation write or remove it.</summary>
    public string? AiContext { get; set; }
}

/// <summary>The join types a <see cref="CatalogSemanticRelationship"/> may declare, named once so the writer, the
/// validation, and the served payload cannot drift into spelling them differently.</summary>
public static class SemanticJoinType
{
    public const string Inner = "Inner";

    public const string Left = "Left";

    /// <summary>The canonical spelling of <paramref name="value"/> when it names a known join type, else null.</summary>
    public static string? Normalize(string? value)
        => string.Equals(value?.Trim(), Inner, StringComparison.OrdinalIgnoreCase) ? Inner
            : string.Equals(value?.Trim(), Left, StringComparison.OrdinalIgnoreCase) ? Left
            : null;
}

/// <summary>
/// A named, reusable SQL expression of the semantic layer (a measure such as <c>net_revenue</c> =
/// <c>SUM(Amount) - SUM(RefundAmount)</c>), anchored to the one table whose columns it reads, so an assistant reuses
/// the estate's own definition verbatim instead of re-deriving it. Anchoring is what makes it checkable: the
/// expression is validated as <c>SELECT expression FROM anchor</c> through the same read-only and column allow-list
/// guards an ad-hoc query passes, when saved and again before it is served.
/// </summary>
public class CatalogSemanticMeasure
{
    public long Id { get; set; }

    /// <summary>The measure's identifier, unique across the layer (for example <c>net_revenue</c>).</summary>
    public string Name { get; set; } = string.Empty;

    /// <summary>The object whose columns <see cref="Expression"/> reads.</summary>
    public string ObjectKey { get; set; } = string.Empty;

    /// <summary>The SQL expression, stored verbatim as its context file wrote it.</summary>
    public string Expression { get; set; } = string.Empty;

    public string? Description { get; set; }

    public string? UpdatedBy { get; set; }

    public DateTime UpdatedUtc { get; set; }

    /// <summary>The AI context whose approved version wrote this row, or null for a row written before contexts were
    /// files (kept only so it can be exported). Only the context's own approval and revocation write or remove it.</summary>
    public string? AiContext { get; set; }
}

/// <summary>
/// The semantic layer's layer-wide settings: a single row (<see cref="SingletonId"/>). It held the general
/// instructions an admin typed in the GUI before AI contexts were files. Those are no longer served (each approved
/// context carries its own), and are kept only so they can be exported into a context file.
/// </summary>
public class CatalogSemanticLayerSettings
{
    /// <summary>The one row's id; the table never holds another.</summary>
    public const int SingletonId = 1;

    public int Id { get; set; }

    /// <summary>The instructions typed in the GUI before contexts were files, or null. Exported, never served.</summary>
    public string? Instructions { get; set; }

    public string? UpdatedBy { get; set; }

    public DateTime UpdatedUtc { get; set; }
}

/// <summary>
/// One AI context: what an AI assistant may use when it answers a question from warehouse data, as an AI context file
/// in a synced repository proposes it and an admin approves it. A file only proposes: every sync records the version
/// it finds (<see cref="CurrentJson"/>), and nothing of it reaches an assistant until an admin approves that exact
/// version (<see cref="ApprovedJson"/>). The approved version is then what is served, narrowed by the file as it stands:
/// a table, column, measure, join or example the file no longer gives stops being served at the next sync, while
/// anything it adds or changes waits for the next approval.
/// <para>
/// What the approved version serves lives in the semantic layer's own tables, each row marked with this context's
/// name (<c>AiContext</c>), so the assistant-facing reads and the query guards are unchanged and only an approval, a
/// revocation or a sync's narrowing writes them.
/// </para>
/// </summary>
public class CatalogAiContext
{
    public long Id { get; set; }

    /// <summary>The context's name, from its file's root <c>aiContext:</c> key, unique across the estate.</summary>
    public string Name { get; set; } = string.Empty;

    /// <summary>The repository whose file defines the context. A file in another repository naming the same context
    /// is reported and ignored while this one exists.</summary>
    public Guid RepoId { get; set; }

    /// <summary>The file's path within the repository, forward-slashed.</summary>
    public string Path { get; set; } = string.Empty;

    /// <summary>The context's description as the file currently gives it.</summary>
    public string? Description { get; set; }

    /// <summary>The version the file currently proposes, resolved against the catalog, as JSON; null while the file
    /// does not read (its problems say why).</summary>
    public string? CurrentJson { get; set; }

    /// <summary>The lowercase-hex SHA-256 of <see cref="CurrentJson"/>: the version an admin approves.</summary>
    public string? CurrentHash { get; set; }

    /// <summary>Why the current version cannot be approved, as a JSON array of messages, or null when it can.</summary>
    public string? Problems { get; set; }

    /// <summary>When a sync last read the file.</summary>
    public DateTime SyncedUtc { get; set; }

    /// <summary>The version an admin approved, as JSON, or null while none is.</summary>
    public string? ApprovedJson { get; set; }

    /// <summary>The SHA-256 of <see cref="ApprovedJson"/>.</summary>
    public string? ApprovedHash { get; set; }

    /// <summary>Who approved it (the subject claim, falling back to the principal's name).</summary>
    public string? ApprovedBy { get; set; }

    /// <summary>When it was approved.</summary>
    public DateTime? ApprovedUtc { get; set; }

    /// <summary>The instructions the context serves: the approved version's, while the file still gives instructions;
    /// null otherwise. Kept beside the served rows by the same writer, so a read needs no version JSON.</summary>
    public string? Instructions { get; set; }

    /// <summary>The file's text as the last sync read it, credential-redacted as a flow's YAML is, so an admin reviews
    /// the file itself and not only what was made of it; null when the file could not be read.</summary>
    public string? CurrentYaml { get; set; }

    /// <summary>The file's text when the approved version was approved, so a changed file can be compared with the one
    /// approved; null while none is approved.</summary>
    public string? ApprovedYaml { get; set; }
}

/// <summary>
/// One resolved column of a pipeline's pre-ingestion transformation view: the modernized, central form of a
/// legacy <c>flw.PreIngestionTransform</c> row, so the estate can be queried for "which transformations are set
/// or detected on a pipeline". Two provenances share the row shape, distinguished by <see cref="Kind"/>:
/// <c>declared</c> rows are projected from the flow YAML (the source of truth, refreshed on every pipeline sync),
/// and <c>detected</c> rows are projected from a type-inference report produced by a run against the loaded raw
/// data. Repo-scoped and keyed to its pipeline by <see cref="PipelineId"/> (a soft link, no FK, matching the rest
/// of the catalog). Replaced by (pipeline, kind) so a re-sync or a fresh run reflects the current transforms.
/// </summary>
public class CatalogPipelineColumn
{
    public long Id { get; set; }

    public Guid RepoId { get; set; }

    /// <summary>The owning pipeline's stable id (FlowIdentity of the flow name); a soft link (no FK).</summary>
    public Guid PipelineId { get; set; }

    /// <summary><c>declared</c> (authored in YAML) or <c>detected</c> (inferred by a run from the raw data).</summary>
    public string Kind { get; set; } = string.Empty;

    /// <summary>1-based position of the column in the resolved transformation view.</summary>
    public int Ordinal { get; set; }

    /// <summary>The output column name in the view (the alias when the transform renames, else the source name).</summary>
    public string ColumnName { get; set; } = string.Empty;

    /// <summary>The raw source column the transform reads (legacy ColumnName); null for a virtual/computed column.</summary>
    public string? SourceColumn { get; set; }

    /// <summary>The SQL expression producing the value, with <c>@ColName</c> already resolved to the source column
    /// reference; null when the column is a straight pass-through with no transform.</summary>
    public string? Expression { get; set; }

    /// <summary>The column's SQL type (declared in YAML, or inferred); null when a plain expression's type is not
    /// declared.</summary>
    public string? DataType { get; set; }

    /// <summary>The authored sort order (legacy ColumnSortOrder); null when the column keeps its natural position.</summary>
    public int? SortOrder { get; set; }

    /// <summary>A computed column with no raw source counterpart (legacy Virtual indicator).</summary>
    public bool IsVirtual { get; set; }

    /// <summary>Computed but dropped from the view's final projection (legacy ExcludeFromView).</summary>
    public bool ExcludeFromView { get; set; }

    /// <summary>True when a real conversion/expression was applied (as opposed to a raw string pass-through).</summary>
    public bool Converted { get; set; }
}

/// <summary>
/// A git repository the control plane keeps the catalog synced from: it periodically pulls the branch HEAD and
/// runs the catalog sync, so the shadow catalog stays current with git without anyone running <c>sqlflow db sync</c>
/// by hand (git stays the source of truth; this is the managed shadow). The credential to pull a private remote is
/// named by <see cref="CredentialReference"/> (a <c>${keyvault:...}</c>/<c>${env:...}</c> reference resolved at
/// clone time); the secret value itself is created and maintained in the vault, never stored here.
/// <see cref="NextSyncUtc"/> is advanced atomically when a sync is claimed, so several control-plane nodes never
/// sync the same source at once.
/// </summary>
public class CatalogRepoSource
{
    public Guid Id { get; set; }

    /// <summary>The repo's name in the catalog (the synced pipelines/runs are attributed to it). Unique.</summary>
    public string Name { get; set; } = string.Empty;

    /// <summary>The git remote this source clones and pulls from. Null for a local-path source
    /// (<see cref="LocalPath"/> set instead): exactly one of the two is ever set, enforced where a source is
    /// registered.</summary>
    public string? RemoteUrl { get; set; }

    /// <summary>The directory a local-path source is read live from, with no git step: the control-plane host's own
    /// filesystem, so a working copy that has never been committed (or not yet pushed) still syncs on this source's
    /// own schedule, exactly as a git source does. Null for a git source (<see cref="RemoteUrl"/> set instead).
    /// Only reachable where the control plane runs on the machine that holds the directory.</summary>
    public string? LocalPath { get; set; }

    public string Branch { get; set; } = "main";

    /// <summary>A secret reference (<c>${keyvault:vault/secret}</c> or <c>${env:NAME}</c>) for the token used to
    /// pull a private remote, resolved through the SqlFlow secret resolver at clone time. Only the reference is
    /// stored; the secret value lives in the vault and is created/maintained there. Null falls back to the host's
    /// own environment (<c>SQLFLOW_GIT_TOKEN</c>), which covers public remotes.</summary>
    public string? CredentialReference { get; set; }

    /// <summary>The git username paired with the resolved token. Optional and not a secret; required by hosts that
    /// authenticate the username too (Bitbucket app passwords). Null uses the token-only placeholder GitHub accepts.</summary>
    public string? CredentialUsername { get; set; }

    /// <summary>The flow files this source deliberately does NOT import, from a preview-first scan: a JSON array of
    /// repo-relative, forward-slashed paths. Null or empty imports every <c>*.flow.yaml</c> (the default, and
    /// backward-compatible). Applied on every sync, so a previously-imported flow that becomes excluded is
    /// deactivated on the next sync (its run history is kept), and a newly-included flow is imported then. The
    /// selection lives here, but nothing reaches the catalog until a sync runs, which is what the scheduler reads.</summary>
    public string? ExcludedFlowPaths { get; set; }

    /// <summary>Whether the control plane syncs this source at all. A disabled source is kept but never pulled, whoever
    /// asks; <see cref="AutoSync"/> decides when an enabled one syncs.</summary>
    public bool Enabled { get; set; } = true;

    public int SyncIntervalSeconds { get; set; } = 300;

    /// <summary>
    /// Whether the control plane syncs this source on its own, every <see cref="SyncIntervalSeconds"/>, reading the tip of
    /// its branch each time, so a merge reaches the catalog within one interval (the default). Off, the source syncs only
    /// when asked and holds the commit it last synced until then: a trigger request moves it to the commit the request
    /// names (or the branch's tip when it names none), a sync-now moves it to the tip, and a change that only needs the
    /// catalog recomputed (a registration run, an uploaded report, a host module's own) syncs the commit it holds again.
    /// A move goes forward only (<see cref="MoveToCommit"/>). A source that has never synced retries on its interval until
    /// its first sync succeeds, so a deployment comes up from its configuration alone. Applies to a git source; a
    /// local-path source has no commits to hold, so off it only stops syncing on its interval.
    /// </summary>
    public bool AutoSync { get; set; } = true;

    /// <summary>The control-plane setting that sets <see cref="AutoSync"/>
    /// (<c>ControlPlane:Bootstrap:Repositories:&lt;name&gt;:AutoSync</c>), or null when an administrator sets it, as for every
    /// source whose configuration does not say. The API refuses to change a value the configuration sets, naming this.</summary>
    public string? AutoSyncConfiguredBy { get; set; }

    /// <summary>Who last turned <see cref="AutoSync"/> on or off through the API; null until someone has.</summary>
    public string? AutoSyncUpdatedBy { get; set; }

    /// <summary>When <see cref="AutoSyncUpdatedBy"/> turned it on or off (UTC).</summary>
    public DateTime? AutoSyncUpdatedUtc { get; set; }

    /// <summary>When a sync that moves the source to a newer commit was last asked for (UTC): by a trigger request or a
    /// sync-now. It decides what a sync reads only while <see cref="AutoSync"/> is off. The attempt that starts at or after
    /// it answers it, and the outcome that attempt records clears it; one asked for while an attempt runs stays for the
    /// next attempt.</summary>
    public DateTime? MoveRequestedUtc { get; set; }

    /// <summary>The commit the move asks for (as the request named it, full or abbreviated), or null for the tip of the
    /// branch. The sync checks it is on the branch, stays on the commit it holds when that already contains it, and
    /// refuses a commit that would drop what the held commit has (one on a separate line of history).</summary>
    public string? MoveToCommit { get; set; }

    /// <summary>The control-plane setting that names this source (<c>ControlPlane:Bootstrap:Repositories:&lt;name&gt;</c>), or null
    /// for a source registered through the API. The control plane writes a configured source at every start, and the API
    /// refuses to change or remove it, naming this setting instead. A source the configuration stops naming is released
    /// (this goes null) and kept, an ordinary source from then on; nothing is deleted.</summary>
    public string? ConfiguredBy { get; set; }

    /// <summary>When the source is next due to sync (UTC); the sync loop claims it by advancing this atomically.</summary>
    public DateTime? NextSyncUtc { get; set; }

    public DateTime? LastSyncUtc { get; set; }

    /// <summary>The commit the last successful sync pulled, so a synced estate is attributable to an exact commit.</summary>
    public string? LastSyncedSha { get; set; }

    /// <summary>The last sync's error (secret-redacted), or null when the last sync succeeded.</summary>
    public string? LastError { get; set; }

    /// <summary>Set when an operator triggers a manual "sync now": the next sync recomputes lineage in full
    /// (objects, edges, waves, and the offline object-body/column enrichment) instead of taking the cheap
    /// unchanged-estate shortcut, then clears the flag on success. The periodic auto-sync leaves it false, so
    /// it keeps skipping the recompute when nothing changed. A durable, cross-replica signal, since the API
    /// request and the sync worker can run on different control-plane nodes.</summary>
    public bool ForceLineageOnNextSync { get; set; }

    /// <summary>When an operator last asked for a sync now (UTC), set by the sync-now action. The request is answered
    /// once an attempt that started at or after it has recorded an outcome (<see cref="SyncStartedUtc"/> at or after
    /// this, and <see cref="LastSyncUtc"/> at or after that start), which is what the sync-now action waits for before
    /// it answers, so the commit it reports is the one runs are pinned to from then on.</summary>
    public DateTime? SyncRequestedUtc { get; set; }

    /// <summary>When the latest sync attempt started (UTC), set as the sync loop claims the source. The attempt is
    /// running while this is later than <see cref="LastSyncUtc"/>; an attempt whose host stopped before it recorded an
    /// outcome clears it.</summary>
    public DateTime? SyncStartedUtc { get; set; }

    /// <summary>The activity trace of the attempt that recorded the last outcome (<see cref="CatalogActivityEvent.ActivityId"/>),
    /// so whatever waited for that attempt (a trigger request) can read exactly its lines. Null until an attempt records
    /// one.</summary>
    public Guid? LastSyncActivityId { get; set; }

    public DateTime CreatedUtc { get; set; }

    public DateTime UpdatedUtc { get; set; }
}

/// <summary>
/// One entry of a control-plane <em>activity</em> trace: an append-only log row a long-running operation writes as
/// it progresses, so the GUI can surface live insight into what is happening. It is the general-purpose twin of
/// <see cref="CatalogRunEvent"/> (which is specific to a flow run): the same append-only-log-tailed-by-a-monotonic
/// <see cref="Id"/> mechanism the run trace uses, but keyed by a free-form <see cref="Kind"/> (the operation type,
/// e.g. <c>repo-sync</c>, <c>lineage</c>) and <see cref="SubjectKey"/> (the thing it acts on, e.g. a repo source
/// id) rather than a run id, so any operation can stream a trace without inventing its own table and endpoint. A
/// repository sync writes claimed / credentials / clone / checkout / reconcile / result / warnings / outcome; a
/// lineage computation or any other operation writes its own phases the same way. The GUI's bottom trace panel
/// tails these rows for one (kind, subject). Rows are kept for a handful of recent activities per subject and
/// pruned as new ones begin.
/// </summary>
public class CatalogActivityEvent
{
    /// <summary>The append-only, monotonically increasing id the trace stream tails on (its cursor).</summary>
    public long Id { get; set; }

    /// <summary>One run of one operation (its correlation id): every event of a single sync attempt / lineage
    /// computation shares it, so the panel can group and the pruning can keep only the newest few per subject.</summary>
    public Guid ActivityId { get; set; }

    /// <summary>The operation type, so one subject's unrelated activities do not intermix (e.g. <c>repo-sync</c>,
    /// <c>lineage</c>). The (kind, subject) pair is what a panel streams.</summary>
    public string Kind { get; set; } = string.Empty;

    /// <summary>The entity the activity acts on, as a string key (a repo source id, a repo id, a project key). Paired
    /// with <see cref="Kind"/> it identifies the trace a panel follows.</summary>
    public string SubjectKey { get; set; } = string.Empty;

    /// <summary>1-based position within the activity (emission order).</summary>
    public int Ordinal { get; set; }

    /// <summary>When the event happened (UTC).</summary>
    public DateTime TimestampUtc { get; set; }

    /// <summary>The event's level: info, warning, or error (see RunEventLevels in SqlFlow.Core).</summary>
    public string Level { get; set; } = string.Empty;

    /// <summary>The phase the event belongs to (operation-defined, e.g. start, clone, sync, result, done); null for a
    /// free-standing line.</summary>
    public string? Step { get; set; }

    public string Message { get; set; } = string.Empty;

    /// <summary>True on the activity's final event, which carries the terminal <see cref="Status"/>. The trace stream
    /// ends once the newest event for the (kind, subject) is terminal.</summary>
    public bool Terminal { get; set; }

    /// <summary>On the terminal event, the outcome ("succeeded" or "failed"); null on every other row.</summary>
    public string? Status { get; set; }
}

/// <summary>
/// One compute node in the fleet: a worker (the control-plane in-process worker, or a standalone <c>sqlflow
/// worker</c>) that drains the run queue. A node upserts a heartbeat as it polls, so the control plane and GUI can
/// see which nodes are alive and when each was last heard from. Identity is the node's name (its machine name), so
/// a restarted node re-registers in place rather than duplicating. Liveness is derived (last-seen within a recent
/// window), not stored, so it is always current at read time.
/// </summary>
public class CatalogNode
{
    /// <summary>The node's name (its machine name); the stable identity a heartbeat upserts on.</summary>
    public string Name { get; set; } = string.Empty;

    public DateTime FirstSeenUtc { get; set; }

    public DateTime LastSeenUtc { get; set; }

    /// <summary>The SQLFlow build the node is running, for spotting version skew across the fleet; null if unknown.</summary>
    public string? Version { get; set; }

    /// <summary>The pool this node serves, so the fleet view can count how many workers are online per pool (and show
    /// a pool that is still spinning one up). The empty string is the default (untargeted) pool; null is a node that
    /// registered before pools were recorded and is treated as the default pool.</summary>
    public string? Pool { get; set; }

    /// <summary>How many runs this node was executing at its last heartbeat. The autoscaler's scale-in signal: the
    /// replica target counts nodes that are busy (this &gt; 0 and recently heartbeated) alongside the queued
    /// backlog, so occupied workers hold their replicas while idle ones remain the reclaimable surplus. Refreshed
    /// on every heartbeat; a stale row is excluded by the liveness window, so a dead node's last busy count can
    /// never pin a replica.</summary>
    public int BusyRuns { get; set; }

    /// <summary>How many runs this node executes at once, as it reported on its last heartbeat. The replica target
    /// divides a pool's eligible backlog by this, so the fleet is sized by what its nodes actually offer rather
    /// than by a deployment parameter that had to be kept in step with the node's constant by hand. Zero on a row
    /// written before nodes reported it; the resolver then falls back to the node runtime's default.</summary>
    public int RunSlots { get; set; }

    /// <summary>When set, an operator has asked this node to restart. The worker observes it on its heartbeat cadence,
    /// stops claiming, drains its in-flight work, and exits, after which the orchestrator (Container Apps / K8s)
    /// recreates the replica. A worker honors a request only if it is newer than its own process start, so a stale
    /// request left on a row never bounces the replacement (and a restart never loops); the request is not explicitly
    /// cleared because the recreated replica comes up either under a new node identity, whose row is fresh, or under
    /// the same identity but with a later start time that makes the old request inert.</summary>
    public DateTime? RestartRequestedUtc { get; set; }
}

/// <summary>
/// The single dispatch ownership lease: which control-plane replica runs the in-memory dispatcher right now. One
/// row per lease name (only <c>dispatch</c> exists today). <see cref="Owner"/> identifies the process holding it,
/// <see cref="ExpiresUtc"/> is when the hold lapses unless renewed, and <see cref="Epoch"/> advances on every
/// takeover so a log line can tell one ownership period from the next. Acquired and renewed by one conditional
/// update (see <c>DispatchLeaseStore</c>), never by a locking hint.
/// </summary>
public class CatalogDispatchLease
{
    /// <summary>The lease name; <c>dispatch</c> is the dispatcher's.</summary>
    public string Name { get; set; } = string.Empty;

    /// <summary>The process holding the lease (host name, process id and a random suffix).</summary>
    public string Owner { get; set; } = string.Empty;

    /// <summary>Advances on every change of owner; a renewal by the same owner keeps it.</summary>
    public long Epoch { get; set; }

    /// <summary>When the current owner first took the lease.</summary>
    public DateTime AcquiredUtc { get; set; }

    /// <summary>When the hold lapses unless renewed; a successor acquires at or after this moment.</summary>
    public DateTime ExpiresUtc { get; set; }
}

/// <summary>
/// The desired compute state for one worker pool, written by the control plane (the GUI's fleet controls) and read
/// by the autoscaler. The pool autoscales on queue depth, but that alone cannot express "keep at least one worker
/// warm" or "bring a worker up now even though nothing is queued", so this row carries those intents: the scaler's
/// replica target is the greatest of the pool's queued-run count, <see cref="MinReplicas"/> (an always-on floor), and
/// <see cref="ManualReplicas"/> while <see cref="ManualUntilUtc"/> has not passed (a bounded manual override, so a
/// one-off spawn or scale-up reverts to pure autoscaling on its own rather than pinning the pool warm forever). The
/// control plane never talks to the orchestrator: it only writes this row, and the autoscaler (which already queries
/// the catalog) reads it, so influencing compute needs no infrastructure credentials. One row per pool; the default
/// untargeted pool is keyed by the empty string.
/// </summary>
public class CatalogWorkerPoolDesired
{
    /// <summary>The pool name this desired state governs; the empty string is the default (untargeted) pool, whose
    /// runs carry a null <c>TargetPool</c>.</summary>
    public string Pool { get; set; } = string.Empty;

    /// <summary>The always-on floor: the pool is kept at at least this many replicas regardless of queue depth, so a
    /// warm worker is always present (0, the default, restores pure autoscaling including scale-to-zero).</summary>
    public int MinReplicas { get; set; }

    /// <summary>A manual replica target that applies only while <see cref="ManualUntilUtc"/> is in the future: it
    /// forces the pool up to this size even with nothing queued (a spawn-from-zero or a temporary scale-up), then
    /// lapses back to autoscaling when the window ends.</summary>
    public int ManualReplicas { get; set; }

    /// <summary>When the <see cref="ManualReplicas"/> override stops applying; null or in the past means no override
    /// is active. Bounding it in time is deliberate, so a manual spawn cannot silently keep a pool warm indefinitely.</summary>
    public DateTime? ManualUntilUtc { get; set; }

    /// <summary>When this desired state was last changed, for the fleet view's audit line.</summary>
    public DateTime UpdatedUtc { get; set; }

    /// <summary>Who last changed it (the operator's user name), for the same audit line; null if unattributed.</summary>
    public string? UpdatedBy { get; set; }
}

/// <summary>
/// One queued ad-hoc datasource compute task: an interactive inspection (list databases/schemas/tables, search,
/// introspect an object, test connectivity, detect a unique key) requested through the control plane and executed
/// by whichever worker node can reach the source. The row IS the queue entry, the live status, and the durable
/// result, mirroring how <see cref="CatalogRun"/> works for flow runs: references only travel through it (the
/// node resolves credentials from its own environment), the claim is atomic across concurrent workers, and the
/// result/error is recorded on the same row the trigger returned, so <c>GET /datasources/tasks/{id}</c> reflects
/// the task from queued to terminal. Lifecycle states reuse <see cref="RunStatuses"/>.
/// </summary>
public class CatalogComputeTask
{
    public Guid TaskId { get; set; }

    /// <summary>The operation (one of the closed ComputeOperations set, e.g. <c>listObjects</c>).</summary>
    public string Operation { get; set; } = string.Empty;

    /// <summary>The connection reference the task runs against: a whole <c>${...}</c> reference or an
    /// <c>@alias</c>, never an inline connection string and never a secret.</summary>
    public string SourceRef { get; set; } = string.Empty;

    /// <summary>The provider kind for a <c>${...}</c> reference (MSSQL / AZDB / MySQL / PostgreSQL / Oracle);
    /// null defaults to SQL Server, and an <c>@alias</c> takes its kind from the registry regardless.</summary>
    public string? ProviderKind { get; set; }

    /// <summary>The full validated payload (operation arguments) as compact JSON: the single contract the
    /// worker deserializes and executes, so the queue row is self-contained.</summary>
    public string ArgumentsJson { get; set; } = string.Empty;

    /// <summary>The pool this task is routed to (a node that can reach the source); null means any node.</summary>
    public string? TargetPool { get; set; }

    /// <summary>The task's lifecycle state (see <see cref="RunStatuses"/>).</summary>
    public string Status { get; set; } = RunStatuses.Queued;

    /// <summary>Who asked (the token subject), recorded so ad-hoc compute against live sources is auditable.</summary>
    public string? RequestedBy { get; set; }

    public DateTime EnqueuedUtc { get; set; }

    public DateTime? StartUtc { get; set; }

    public DateTime? EndUtc { get; set; }

    /// <summary>The node that claimed the task; the basis for orphan recovery after a node restart.</summary>
    public string? ClaimedByNode { get; set; }

    /// <summary>When an operator asked to cancel the task while it was running (a queued task cancels
    /// outright); the owning node observes it on its next poll and aborts the in-flight query.</summary>
    public DateTime? CancelRequestedUtc { get; set; }

    /// <summary>The failure message (secret-redacted); null unless the task failed.</summary>
    public string? Error { get; set; }

    /// <summary>The operation's result as JSON (shape depends on the operation); null until succeeded.</summary>
    public string? ResultJson { get; set; }
}

/// <summary>
/// One prepared ad-hoc query, awaiting a human's approval to run.
///
/// This row IS the confirmation gate. An agent composing a business question calls prepare, which validates
/// the statement and writes this row; the row's id is the only thing that can later be executed. Nothing can
/// run SQL that was not first prepared and shown, because the run endpoint takes a token and never a
/// statement. The row is single-use (<see cref="ConsumedUtc"/>) and short-lived
/// (<see cref="ExpiresUtc"/>), so an approval cannot be replayed later or left lying around, and it records
/// who prepared it beside the exact text, which makes the whole surface auditable after the fact.
/// </summary>
public class CatalogQueryPlan
{
    /// <summary>The token. Minted server-side, and the only handle the run endpoint accepts.</summary>
    public Guid PlanId { get; set; }

    /// <summary>The validated statement, exactly as it will be executed and exactly as it was shown.</summary>
    public string Sql { get; set; } = string.Empty;

    /// <summary>The datasource reference the query will run against; never a secret.</summary>
    public string SourceRef { get; set; } = string.Empty;

    public string? ProviderKind { get; set; }

    public string? Database { get; set; }

    /// <summary>The pool the run should be routed to, carried from prepare so the approved plan runs where it
    /// was planned to.</summary>
    public string? TargetPool { get; set; }

    public int MaxRows { get; set; }

    public int TimeoutSeconds { get; set; }

    /// <summary>Who prepared it (the token subject), recorded so an executed query is attributable.</summary>
    public string? PreparedBy { get; set; }

    public DateTime PreparedUtc { get; set; }

    /// <summary>When the plan stops being runnable. An approval is a decision about a moment, not a standing
    /// permission.</summary>
    public DateTime ExpiresUtc { get; set; }

    /// <summary>When the plan was spent. Non-null means it has already run and cannot run again.</summary>
    public DateTime? ConsumedUtc { get; set; }

    /// <summary>The compute task the run created, so a plan links to its result.</summary>
    public Guid? TaskId { get; set; }
}

/// <summary>The identity providers a <see cref="CatalogUser"/> can come from, stored as a short lowercase string
/// (same convention as <see cref="RunStatuses"/>).</summary>
public static class UserProviders
{
    /// <summary>A regular SQLFlow user: username + password hash held in the catalog.</summary>
    public const string Local = "local";

    /// <summary>A Microsoft Entra ID user provisioned just-in-time from a validated Entra token.</summary>
    public const string Entra = "entra";
}

/// <summary>The built-in role names. Roles live in <see cref="CatalogRole"/> rows (seeded at bootstrap) so their
/// scope grants are visible and queryable in the database; these constants exist so code never scatters string
/// literals.</summary>
public static class RoleNames
{
    /// <summary>Full control: read, operate, and user/role administration.</summary>
    public const string Admin = "admin";

    /// <summary>Day-to-day operations: read everything, trigger/cancel runs, manage schedules and repo sources.</summary>
    public const string Operator = "operator";

    /// <summary>Read-only access to the whole API surface.</summary>
    public const string Viewer = "viewer";

    /// <summary>Every built-in role, for validation messages and seeding.</summary>
    public static readonly string[] All = [Admin, Operator, Viewer];
}

/// <summary>
/// One role: a named set of API scopes. The built-in roles (admin / operator / viewer) are seeded by the control
/// plane's bootstrap provisioning; a user's effective scopes at login are read from their role's row, so a grant
/// change takes effect on the next token without a redeploy.
/// </summary>
public class CatalogRole
{
    /// <summary>The role name (the stable identity users reference).</summary>
    public string Name { get; set; } = string.Empty;

    /// <summary>The scopes the role grants, space-delimited exactly as they appear in the token's <c>scope</c>
    /// claim (for example <c>read operate admin</c>).</summary>
    public string Scopes { get; set; } = string.Empty;

    public string Description { get; set; } = string.Empty;

    public DateTime CreatedUtc { get; set; }
}

/// <summary>
/// One user of the control plane. Two kinds share the row shape: a regular SQLFlow user
/// (<see cref="UserProviders.Local"/>, authenticated by <see cref="PasswordHash"/>) and a Microsoft Entra ID user
/// (<see cref="UserProviders.Entra"/>, authenticated by Entra and provisioned just-in-time on first sign-in, keyed
/// by <see cref="ExternalObjectId"/>). Either way the control plane issues its own token; this row supplies the
/// subject and the role the token's scopes come from. Users are deactivated rather than deleted so audit history
/// stays attributable.
/// </summary>
public class CatalogUser
{
    public Guid Id { get; set; }

    /// <summary>The sign-in name (for an Entra user, the account's UPN/email). Unique across providers.</summary>
    public string Username { get; set; } = string.Empty;

    public string? Email { get; set; }

    public string? DisplayName { get; set; }

    /// <summary>The PBKDF2 password hash for a local user; null for an SSO user (they have no local password).</summary>
    public string? PasswordHash { get; set; }

    /// <summary>The role granting this user's scopes; references <see cref="CatalogRole.Name"/> (soft link).</summary>
    public string Role { get; set; } = RoleNames.Viewer;

    /// <summary>Where the user authenticates: <see cref="UserProviders.Local"/> or <see cref="UserProviders.Entra"/>.</summary>
    public string Provider { get; set; } = UserProviders.Local;

    /// <summary>The Entra object id (<c>oid</c> claim) for an SSO user: the immutable identity JIT provisioning
    /// keys on, so a UPN rename never creates a duplicate. Null for local users.</summary>
    public string? ExternalObjectId { get; set; }

    /// <summary>An inactive user cannot sign in (local) or exchange a token (SSO). Deactivation is the delete.</summary>
    public bool Active { get; set; } = true;

    public DateTime CreatedUtc { get; set; }

    public DateTime UpdatedUtc { get; set; }

    public DateTime? LastLoginUtc { get; set; }
}

/// <summary>
/// One personal access token: a long-lived, per-user bearer credential for headless clients (the VSCode extension,
/// the CLI, scripted automation) that cannot sit in the browser's short session. The secret is shown once at
/// creation and never stored; only its <see cref="TokenHash"/> (SHA-256 of the secret) is kept, so a leaked
/// database row cannot be replayed as a credential. <see cref="Scopes"/> is the cap chosen at creation (always a
/// subset of the owner's own scopes); the effective grant at authentication time is this cap intersected with the
/// owner's current role scopes, so demoting or deactivating the user shrinks or kills every token they hold without
/// touching the token rows. A token is revoked (<see cref="RevokedUtc"/> set) rather than deleted so its last-used
/// history stays attributable; expiry (<see cref="ExpiresUtc"/>) is optional.
/// </summary>
public class CatalogAccessToken
{
    public Guid Id { get; set; }

    /// <summary>The owning user (<see cref="CatalogUser.Id"/>); a soft link, matching the rest of the catalog.</summary>
    public Guid UserId { get; set; }

    /// <summary>A human label the owner gives the token so they can tell their tokens apart (for example
    /// "vscode-laptop"). Not unique.</summary>
    public string Name { get; set; } = string.Empty;

    /// <summary>The lowercase-hex SHA-256 of the full secret: what a presented token is hashed to and looked up by.
    /// The secret itself is high-entropy (256 bits), so a plain unsalted hash is both safe and required for the
    /// O(1) lookup; no per-token salt or slow KDF is needed or wanted here.</summary>
    public string TokenHash { get; set; } = string.Empty;

    /// <summary>The token's leading, non-secret characters (for example <c>sqlf_a1b2c3</c>), stored for display so
    /// the owner can recognize a token in the list without the (unrecoverable) full secret.</summary>
    public string Prefix { get; set; } = string.Empty;

    /// <summary>The scopes granted at creation, space-delimited exactly as they appear in a token's <c>scope</c>
    /// claim. Always a subset of the creator's own scopes; further intersected with the owner's live role scopes at
    /// authentication time.</summary>
    public string Scopes { get; set; } = string.Empty;

    public DateTime CreatedUtc { get; set; }

    /// <summary>When the token stops being accepted; null for a token that never expires.</summary>
    public DateTime? ExpiresUtc { get; set; }

    /// <summary>When the token last authenticated a request; null until first use. Updated at most periodically (not
    /// on every request) so a busy token does not write on every call.</summary>
    public DateTime? LastUsedUtc { get; set; }

    /// <summary>When the token was revoked; null while active. Revocation is the delete, so history stays.</summary>
    public DateTime? RevokedUtc { get; set; }

    /// <summary>The control-plane setting this token is the credential of (<c>ControlPlane:Bootstrap:NodeTokenReference</c>), or
    /// null for a token someone minted. The control plane keeps exactly one configured token active, revokes it when the
    /// configured secret changes or stops being configured, and the API refuses to revoke it, naming this setting, since the
    /// next start would only issue it again.</summary>
    public string? ConfiguredBy { get; set; }
}

/// <summary>
/// One identity or access event: a sign-in (succeeded, refused or locked out), a token created or revoked, a device
/// approved or denied, a user created, changed or removed, a node credential the configuration set, or an external
/// trigger's exchange. The access audit is append-only and kept apart from the activity traces, which hold only a
/// subject's last few attempts: every event stays until the access audit's retention removes it, so the question "who
/// signed in, from where, and who changed whose access" is answerable for the whole retention. A row never holds a secret:
/// <see cref="Detail"/> is redacted before it is stored.
/// </summary>
public class CatalogAccessAuditEvent
{
    /// <summary>The append-only identity, the clustered key: events are written in the order they happen.</summary>
    public long Id { get; set; }

    /// <summary>When the event happened (UTC).</summary>
    public DateTime OccurredUtc { get; set; }

    /// <summary>What happened, as a short stable code (<see cref="AccessAuditActions"/>), such as <c>signin.failed</c>.</summary>
    public string Action { get; set; } = string.Empty;

    /// <summary>How it ended: <see cref="AccessAuditOutcomes.Succeeded"/> or <see cref="AccessAuditOutcomes.Failed"/>.</summary>
    public string Outcome { get; set; } = string.Empty;

    /// <summary>Who did it: the caller's subject, the username a sign-in attempted, <c>trigger:&lt;name&gt;</c> for an
    /// external trigger, or <c>configuration</c> for what the control plane's configuration set. Null when nobody could be
    /// named (an identity token that did not validate).</summary>
    public string? Actor { get; set; }

    /// <summary>What it acted on: the account a sign-in or a user change concerns, a personal access token's id, a node
    /// credential's display prefix, or a trigger's name. Null when the event concerns nothing nameable.</summary>
    public string? Subject { get; set; }

    /// <summary>How the actor proved who they are (<see cref="AccessAuditMethods"/>): a password, Entra ID, the bootstrap
    /// secret, a device grant, a personal access token, a session, a trigger's proof, or the configuration.</summary>
    public string? Method { get; set; }

    /// <summary>The address the request came from (as forwarded by a trusted proxy); null for an event with no request.</summary>
    public string? ClientIp { get; set; }

    /// <summary>The request's user agent, cut to the column's width; null for an event with no request.</summary>
    public string? UserAgent { get; set; }

    /// <summary>A short, redacted description: the scopes granted, the role before and after, why a sign-in was refused.</summary>
    public string? Detail { get; set; }
}

/// <summary>The codes <see cref="CatalogAccessAuditEvent.Action"/> takes. Stable: a stored row and a filter name them.</summary>
public static class AccessAuditActions
{
    /// <summary>A sign-in that issued a session or token (password, Entra ID, the bootstrap secret, a device grant).</summary>
    public const string SignInSucceeded = "signin.succeeded";

    /// <summary>A sign-in refused: a wrong password, an unknown or deactivated account, a token that did not validate.</summary>
    public const string SignInFailed = "signin.failed";

    /// <summary>A sign-in refused unheard because the account and address had failed too often.</summary>
    public const string SignInLocked = "signin.locked";

    /// <summary>A personal access token minted.</summary>
    public const string TokenCreated = "token.created";

    /// <summary>A personal access token, or a node credential the configuration no longer sets, revoked.</summary>
    public const string TokenRevoked = "token.revoked";

    /// <summary>A device's sign-in approved from a browser session.</summary>
    public const string DeviceApproved = "device.approved";

    /// <summary>A device's sign-in denied from a browser session.</summary>
    public const string DeviceDenied = "device.denied";

    /// <summary>A user created by an admin, or provisioned at a first single sign-on.</summary>
    public const string UserCreated = "user.created";

    /// <summary>A user deleted.</summary>
    public const string UserDeleted = "user.deleted";

    /// <summary>A user's role changed.</summary>
    public const string UserRoleChanged = "user.role-changed";

    /// <summary>A user activated.</summary>
    public const string UserActivated = "user.activated";

    /// <summary>A user deactivated.</summary>
    public const string UserDeactivated = "user.deactivated";

    /// <summary>A local user's password set by an admin.</summary>
    public const string UserPasswordSet = "user.password-set";

    /// <summary>A user's sign-in name, display name or email changed.</summary>
    public const string UserProfileChanged = "user.profile-changed";

    /// <summary>The node credential the configuration names issued, taken back into service or rotated.</summary>
    public const string NodeCredentialProvisioned = "node-credential.provisioned";

    /// <summary>An external trigger's proof exchanged for its credential.</summary>
    public const string TriggerExchanged = "trigger.exchanged";

    /// <summary>Every code, in the order a filter lists them.</summary>
    public static readonly IReadOnlyList<string> All =
    [
        SignInSucceeded, SignInFailed, SignInLocked, TokenCreated, TokenRevoked, DeviceApproved, DeviceDenied, UserCreated,
        UserDeleted, UserRoleChanged, UserActivated, UserDeactivated, UserPasswordSet, UserProfileChanged,
        NodeCredentialProvisioned, TriggerExchanged,
    ];
}

/// <summary>The values <see cref="CatalogAccessAuditEvent.Outcome"/> takes.</summary>
public static class AccessAuditOutcomes
{
    /// <summary>The action took effect.</summary>
    public const string Succeeded = "succeeded";

    /// <summary>The action was refused or did not take effect; the event's detail says why.</summary>
    public const string Failed = "failed";
}

/// <summary>The <see cref="CatalogAccessAuditEvent.Actor"/> of what no person did.</summary>
public static class AccessAuditActors
{
    /// <summary>The control plane's configuration, applied as it starts (a node credential it sets, say).</summary>
    public const string Configuration = "configuration";
}

/// <summary>The values <see cref="CatalogAccessAuditEvent.Method"/> takes: how the actor proved who they are.</summary>
public static class AccessAuditMethods
{
    /// <summary>A local user's password.</summary>
    public const string Password = "password";

    /// <summary>A Microsoft Entra ID token exchanged for a session.</summary>
    public const string Entra = "entra";

    /// <summary>The break-glass bootstrap secret, or a token minted with it.</summary>
    public const string Bootstrap = "bootstrap";

    /// <summary>A device grant a person approved.</summary>
    public const string Device = "device";

    /// <summary>A personal access token.</summary>
    public const string PersonalAccessToken = "pat";

    /// <summary>A session token a sign-in issued (password, Entra ID or a device grant).</summary>
    public const string Session = "session";

    /// <summary>An external trigger's proof (a GitHub job's token, or its key) or the credential it was exchanged for.</summary>
    public const string Trigger = "trigger";

    /// <summary>The control plane's configuration, applied as it starts.</summary>
    public const string Configuration = "configuration";
}

/// <summary>How an <see cref="CatalogExternalTrigger"/> proves who it is, stored as a short lowercase string.</summary>
public static class ExternalTriggerKinds
{
    /// <summary>A GitHub Actions workflow, by the OpenID Connect token GitHub mints for each job: nothing is stored on
    /// either side, and the trigger names the repository, branch, workflow and environment the token must state.</summary>
    public const string GitHub = "github";

    /// <summary>A caller that presents a key the control plane minted (or the configuration names), for a system that
    /// cannot present an OpenID Connect token. Only the key's hash is stored.</summary>
    public const string Key = "key";

    /// <summary>Every kind, in display order.</summary>
    public static readonly IReadOnlyList<string> All = [GitHub, Key];

    public static bool IsKnown(string? kind) => kind is GitHub or Key;
}

/// <summary>
/// A caller outside SQLFlow that may sync one repository and fire the schedules it is allowed: a GitHub Actions workflow
/// after a merge, or another system holding a key. A trigger is not a person and holds no role: it exchanges its proof
/// (<see cref="Kind"/>) for a short-lived credential that may create trigger requests for <see cref="RepoName"/> and read
/// the requests it made, and nothing else. An administrator manages triggers; the configuration may name some
/// (<see cref="ConfiguredBy"/>), which the API then refuses to change.
/// </summary>
public class CatalogExternalTrigger
{
    public Guid Id { get; set; }

    /// <summary>The trigger's name, unique: what an administrator calls it, what a caller may name when several triggers
    /// trust it, and what its runs record as the one that asked for them (<c>trigger:&lt;name&gt;</c>).</summary>
    public string Name { get; set; } = string.Empty;

    /// <summary>What the trigger is for, in a person's words; optional.</summary>
    public string? Description { get; set; }

    /// <summary>How the trigger proves who it is (<see cref="ExternalTriggerKinds"/>).</summary>
    public string Kind { get; set; } = ExternalTriggerKinds.GitHub;

    /// <summary>The repository it acts on: the name of its repo source, which is also the catalog repo's name. A request
    /// always syncs this repository, and may fire only its schedules.</summary>
    public string RepoName { get; set; } = string.Empty;

    /// <summary>Whether the trigger may fire every schedule of <see cref="RepoName"/>, present and future. False limits it
    /// to <see cref="Schedules"/>.</summary>
    public bool AllSchedules { get; set; }

    /// <summary>The schedules it may fire, by name, as a JSON array; ignored when <see cref="AllSchedules"/> is set. Names,
    /// not ids, because git is the source of truth for schedules and a sync rewrites their rows: a name survives that, and
    /// it is what a workflow writes. A name no schedule carries is allowed (a merge may add it); a request naming it is
    /// told so once its sync has run.</summary>
    public string? Schedules { get; set; }

    /// <summary>For a GitHub trigger, the repository whose workflows it trusts, <c>owner/name</c>, compared without regard
    /// to case as GitHub compares it.</summary>
    public string? GitHubRepository { get; set; }

    /// <summary>For a GitHub trigger, the repository's numeric id when it is pinned: a token must then carry exactly this
    /// <c>repository_id</c>, so a repository deleted and recreated under the same name by someone else is not trusted.
    /// Null trusts the name alone.</summary>
    public string? GitHubRepositoryId { get; set; }

    /// <summary>For a GitHub trigger, the git ref the workflow must run on (the token's <c>ref</c> claim), for example
    /// <c>refs/heads/main</c>; <c>*</c> matches any run of characters, so <c>refs/heads/release/*</c> trusts every release
    /// branch and <c>*</c> any ref.</summary>
    public string? GitHubRef { get; set; }

    /// <summary>For a GitHub trigger, the workflow file it trusts, as a repository-relative path such as
    /// <c>.github/workflows/deliver.yml</c>, matched against the token's <c>workflow_ref</c>. Null trusts every workflow
    /// of the repository.</summary>
    public string? GitHubWorkflow { get; set; }

    /// <summary>For a GitHub trigger, the deployment environment the job must run in (the token's <c>environment</c>
    /// claim), so the environment's protection rules (required reviewers, branch rules) apply before the job gets a token
    /// this trigger accepts. Null does not ask for one.</summary>
    public string? GitHubEnvironment { get; set; }

    /// <summary>For a key trigger, the lowercase-hex SHA-256 of the key, the only form of it stored. The key carries 256
    /// bits of randomness, so a plain hash is safe and keeps the exchange one indexed lookup.</summary>
    public string? KeyHash { get; set; }

    /// <summary>For a key trigger, the key's leading, non-secret characters, so an administrator can tell which key a
    /// caller holds without the key itself.</summary>
    public string? KeyPrefix { get; set; }

    /// <summary>For a key trigger, when the key stops being accepted; null for a key that does not expire.</summary>
    public DateTime? KeyExpiresUtc { get; set; }

    /// <summary>Whether the trigger is accepted. A disabled trigger keeps its history and is refused at its next
    /// exchange and its next request.</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>The control-plane setting that names this trigger (<c>ControlPlane:Bootstrap:ExternalTriggers:&lt;name&gt;</c>),
    /// or null for one an administrator created. The control plane writes a configured trigger at every start, and the API
    /// refuses to change or remove it, naming this setting instead. A trigger the configuration stops naming is disabled
    /// and released (this goes null), never deleted, so its requests stay attributable.</summary>
    public string? ConfiguredBy { get; set; }

    /// <summary>Who created the trigger: the administrator's name, or the setting for a configured one.</summary>
    public string? CreatedBy { get; set; }

    public DateTime CreatedUtc { get; set; }

    public DateTime UpdatedUtc { get; set; }

    /// <summary>When the trigger last exchanged its proof for a credential; null until it first does.</summary>
    public DateTime? LastUsedUtc { get; set; }

    /// <summary>Who used it last, as the proof stated it: for GitHub the repository (and its id), the workflow, the ref,
    /// the run and the actor, so an administrator can pin the repository id or see which run is calling.</summary>
    public string? LastUsedDetail { get; set; }
}

/// <summary>Where a <see cref="CatalogTriggerRequest"/> stands, stored as a short lowercase string.</summary>
public static class TriggerRequestStates
{
    /// <summary>Waiting for the repository sync that answers the request (or deciding it needs none).</summary>
    public const string Syncing = "syncing";

    /// <summary>The sync is done; the requested schedules are being fired.</summary>
    public const string Firing = "firing";

    /// <summary>Every requested schedule has fired or been refused; waiting for the fired runs to finish.</summary>
    public const string Running = "running";

    /// <summary>The sync succeeded, every requested schedule fired, and every run they started succeeded.</summary>
    public const string Succeeded = "succeeded";

    /// <summary>The sync failed or timed out, a requested schedule could not fire, or a run it started did not succeed.</summary>
    public const string Failed = "failed";

    /// <summary>Someone cancelled the request before it finished.</summary>
    public const string Cancelled = "cancelled";

    /// <summary>Every state, in the order a request moves through them.</summary>
    public static readonly IReadOnlyList<string> All = [Syncing, Firing, Running, Succeeded, Failed, Cancelled];

    /// <summary>The states a request ends in; a request in one of them changes no more.</summary>
    public static bool IsTerminal(string? state) => state is Succeeded or Failed or Cancelled;
}

/// <summary>Where one requested schedule of a <see cref="CatalogTriggerRequest"/> stands, stored as a short lowercase string.</summary>
public static class TriggerScheduleStates
{
    /// <summary>Waiting for the request's sync.</summary>
    public const string Pending = "pending";

    /// <summary>Being fired right now; a control plane that stopped part way looks for the runs it may have queued
    /// before it fires again.</summary>
    public const string Firing = "firing";

    /// <summary>Fired; its runs are queued or running.</summary>
    public const string Running = "running";

    /// <summary>Every run the fire started succeeded.</summary>
    public const string Succeeded = "succeeded";

    /// <summary>A run the fire started failed, was skipped, or was cancelled.</summary>
    public const string Failed = "failed";

    /// <summary>The request was cancelled; its runs were cancelled with it.</summary>
    public const string Cancelled = "cancelled";

    /// <summary>The schedule did not fire: it does not exist after the sync, is disabled or paused, has nothing to run,
    /// or the request's sync failed. <see cref="CatalogTriggerRequestSchedule.Detail"/> says which.</summary>
    public const string NotFired = "not-fired";

    /// <summary>The states a requested schedule ends in.</summary>
    public static bool IsTerminal(string? state) => state is Succeeded or Failed or Cancelled or NotFired;
}

/// <summary>How the sync of a <see cref="CatalogTriggerRequest"/> went, stored as a short lowercase string.</summary>
public static class TriggerSyncOutcomes
{
    /// <summary>The repository was already synced at the requested commit, so no sync was needed.</summary>
    public const string Current = "current";

    /// <summary>A sync that started after the request succeeded.</summary>
    public const string Succeeded = "succeeded";

    /// <summary>The sync that answered the request failed; the request records its error.</summary>
    public const string Failed = "failed";

    /// <summary>No sync answered the request within the configured wait.</summary>
    public const string TimedOut = "timed-out";

    /// <summary>The request asked for no sync: it fires on the commit the repository is already synced at.</summary>
    public const string Skipped = "skipped";
}

/// <summary>
/// One request to sync a repository and, optionally, fire a selection of its schedules: what a GitHub workflow sends
/// after a merge, what a system holding a trigger key sends, or what a person asks for. The request is durable, so a
/// control plane that restarts while the sync runs carries on where it was, and it is the record of what happened: who
/// asked (and from which workflow run), the commit asked for and the commit synced, the sync's own trace, each schedule's
/// fire and the runs it started, and its own trace (<see cref="ActivityId"/>), which a caller streams into its job log.
/// </summary>
public class CatalogTriggerRequest
{
    public Guid Id { get; set; }

    /// <summary>The repository the request syncs and whose schedules it fires (its repo source's name).</summary>
    public string RepoName { get; set; } = string.Empty;

    /// <summary>The repo source synced, as it was found when the request was made.</summary>
    public Guid? RepoSourceId { get; set; }

    /// <summary>The external trigger that made the request; null when a person did.</summary>
    public Guid? TriggerId { get; set; }

    /// <summary>The trigger's name when the request was made, kept so the request reads on its own after a rename.</summary>
    public string? TriggerName { get; set; }

    /// <summary>Who asked: <c>trigger:&lt;name&gt;</c> for an external trigger, the person's name otherwise. The runs the
    /// request fires record the same.</summary>
    public string RequestedBy { get; set; } = string.Empty;

    /// <summary>The caller's own key for the request, unique per <see cref="RequestedBy"/>: asking again with the same key
    /// answers with the request already made instead of making another, so a retried call or a re-run job never fires a
    /// schedule twice. Null when the caller gave none.</summary>
    public string? RequestKey { get; set; }

    /// <summary>Where the request came from, as its proof stated it: for GitHub the repository, workflow, ref, commit,
    /// run, attempt and actor. Null for a person or a key, whose name says it.</summary>
    public string? Origin { get; set; }

    /// <summary>A link back to the job that made the request (the GitHub workflow run), so the request and the job each
    /// lead to the other. Null when there is none.</summary>
    public string? OriginUrl { get; set; }

    /// <summary>The commit the caller expects the repository to be synced at: the merge it is reporting. The request
    /// fires its schedules only once the repository is synced at this commit or one that contains it. Null takes
    /// whatever the sync pulls.</summary>
    public string? ExpectedCommit { get; set; }

    /// <summary>Whether the request syncs the repository before it fires. False fires on the commit already synced.</summary>
    public bool Sync { get; set; } = true;

    /// <summary>The <c>batch:</c> tags every fire is narrowed to, as a JSON array; null fires every member.</summary>
    public string? Batch { get; set; }

    /// <summary>Whether each fire carries the schedules chained behind it, as a fire of the schedule's own clock does.</summary>
    public bool Chain { get; set; } = true;

    /// <summary>Where the request stands (<see cref="TriggerRequestStates"/>).</summary>
    public string State { get; set; } = TriggerRequestStates.Syncing;

    /// <summary>Why the request ended as it did, in one sentence a person can act on; null while it runs.</summary>
    public string? Detail { get; set; }

    /// <summary>When the request asked for its sync; null until it does, and for a request that needed none.</summary>
    public DateTime? SyncRequestedUtc { get; set; }

    /// <summary>How the sync went (<see cref="TriggerSyncOutcomes"/>); null until it is known.</summary>
    public string? SyncOutcome { get; set; }

    /// <summary>The commit the repository was synced at when the request fired its schedules.</summary>
    public string? SyncedCommit { get; set; }

    /// <summary>The sync's error, secret-redacted, when it failed.</summary>
    public string? SyncError { get; set; }

    /// <summary>The activity trace of the sync attempt that answered the request, whose lines the request's own trace
    /// copies, so they outlive the sync trace's short scrollback.</summary>
    public Guid? SyncActivityId { get; set; }

    /// <summary>The last line of the sync attempt's trace already copied into the request's own
    /// (<see cref="CatalogActivityEvent.Id"/>), so the attempt's lines reach the request's trace while the sync runs, each
    /// exactly once.</summary>
    public long? SyncCopiedThroughId { get; set; }

    /// <summary>The request's own trace (<see cref="CatalogActivityEvent"/>, kind <c>trigger-request</c>, subject this
    /// request's id): every step it took, the sync's lines and each run as it finishes.</summary>
    public Guid ActivityId { get; set; }

    /// <summary>The control-plane replica working on the request, while it holds the lease.</summary>
    public string? LeaseOwner { get; set; }

    /// <summary>Until when <see cref="LeaseOwner"/> holds the request; another replica may take it over after this.</summary>
    public DateTime? LeaseUntilUtc { get; set; }

    /// <summary>When someone asked to cancel the request; null while nobody has.</summary>
    public DateTime? CancelRequestedUtc { get; set; }

    /// <summary>Who asked to cancel the request.</summary>
    public string? CancelRequestedBy { get; set; }

    public DateTime CreatedUtc { get; set; }

    public DateTime UpdatedUtc { get; set; }

    /// <summary>When the request reached a terminal state; null while it runs.</summary>
    public DateTime? CompletedUtc { get; set; }
}

/// <summary>One schedule a <see cref="CatalogTriggerRequest"/> asked to fire, in the order the request named them.</summary>
public class CatalogTriggerRequestSchedule
{
    public Guid RequestId { get; set; }

    /// <summary>The schedule's position in the request, from 1.</summary>
    public int Ordinal { get; set; }

    /// <summary>The schedule's name, as the request wrote it.</summary>
    public string ScheduleName { get; set; } = string.Empty;

    /// <summary>The schedule the name resolved to after the sync; null until it is resolved, and when it resolves to none.</summary>
    public Guid? ScheduleId { get; set; }

    /// <summary>Where it stands (<see cref="TriggerScheduleStates"/>).</summary>
    public string State { get; set; } = TriggerScheduleStates.Pending;

    /// <summary>Why it did not fire, or how its runs ended, in one sentence; null while it runs.</summary>
    public string? Detail { get; set; }

    /// <summary>The run the fire queued: its single run, or the first member of its group.</summary>
    public Guid? RunId { get; set; }

    /// <summary>The run group the fire queued, when the schedule has more than one member.</summary>
    public Guid? GroupId { get; set; }

    /// <summary>How many flows the fire queued.</summary>
    public int? MemberCount { get; set; }

    /// <summary>The commit the fire's runs are pinned to.</summary>
    public string? CommitSha { get; set; }

    /// <summary>When the fire began; a request found firing past this looks for runs it may already have queued.</summary>
    public DateTime? FiringUtc { get; set; }

    /// <summary>When the fire queued its runs.</summary>
    public DateTime? FiredUtc { get; set; }

    /// <summary>When the last of its runs ended, or when it was refused.</summary>
    public DateTime? CompletedUtc { get; set; }

    /// <summary>How many of its runs succeeded, failed, were cancelled and were skipped, counted when the last ended, so
    /// the request still says how its schedules went after the runs themselves are cleaned up.</summary>
    public int Succeeded { get; set; }

    public int Failed { get; set; }

    public int Cancelled { get; set; }

    public int Skipped { get; set; }
}

/// <summary>
/// One run a <see cref="CatalogTriggerRequest"/>'s fire started: the link from a run back to the request (and so to the
/// workflow run that asked for it), and the last state the request's trace reported for it, so each start and end is
/// written to the trace exactly once whichever replica sees it.
/// </summary>
public class CatalogTriggerRequestRun
{
    public Guid RequestId { get; set; }

    public Guid RunId { get; set; }

    /// <summary>The <see cref="CatalogTriggerRequestSchedule.Ordinal"/> of the schedule whose fire started the run.</summary>
    public int ScheduleOrdinal { get; set; }

    public string FlowName { get; set; } = string.Empty;

    /// <summary>The run's state the request's trace last reported (<see cref="RunStatuses"/>).</summary>
    public string ReportedStatus { get; set; } = RunStatuses.Queued;
}

/// <summary>
/// One named schedule of a repo: on a cron expression, a fixed interval, or behind the schedules it chains after, it
/// enqueues its member set (<see cref="CatalogScheduleMember"/>, the flows that joined it) onto the durable queue, the
/// same path a manual trigger takes, as one run or one wave-gated run group. A schedule is either declared in git and
/// synced (<see cref="Source"/> = <c>yaml</c>, the version-controlled source of truth) or created through the
/// control-plane API (<c>api</c>, ad-hoc); one name per repo whichever its source. <see cref="Paused"/> is an
/// operational override applied through the API that survives a git re-sync, so pausing a git schedule from the GUI is
/// not undone the next time the estate syncs. The scheduler fires a clock schedule when it is <see cref="Enabled"/>,
/// not <see cref="Paused"/>, and <see cref="NextFireUtc"/> has arrived; firing advances <see cref="NextFireUtc"/> to the
/// next occurrence, after now or, with <see cref="Catchup"/>, after the occurrence just fired.
/// </summary>
public class CatalogSchedule
{
    public Guid Id { get; set; }

    public Guid RepoId { get; set; }

    /// <summary>
    /// The schedule's name: what a flow joins with <c>schedule: &lt;name&gt;</c>, and this row's identity within the
    /// repo. Every schedule is named (an unnamed inline block takes its declaring flow's name), so a fire always
    /// resolves to a member set. Unique per repo.
    /// </summary>
    public string Name { get; set; } = string.Empty;

    /// <summary>A standard cron expression (5 fields, or 6 with seconds), evaluated in <see cref="Timezone"/>. Null
    /// when the schedule is interval-based.</summary>
    public string? Cron { get; set; }

    /// <summary>A fixed interval in seconds between fires. Null when the schedule is cron-based. Exactly one of
    /// <see cref="Cron"/> / <see cref="IntervalSeconds"/> / <see cref="Parents"/> drives a schedule.</summary>
    public int? IntervalSeconds { get; set; }

    /// <summary>
    /// The schedules this one chains behind, within the same repo; empty for a clock-driven schedule. When any exist
    /// this is a SHADOW schedule: it has no cadence, <see cref="NextFireUtc"/> stays null so the clock scan never
    /// sees it, and it fires once its parents' fires complete. One parent is a chain link; several is a FAN-IN, where
    /// the fire waits for all of them.
    /// <para>
    /// Parents are stored by NAME rather than by id because git is the source of truth and a sync rewrites rows: a
    /// name survives a parent being deleted and re-created, and it is what the YAML actually said. A named parent
    /// that does not exist simply never becomes ready, which is the same quiet stall a mis-declared cycle produces.
    /// </para>
    /// </summary>
    public ICollection<CatalogScheduleParent> Parents { get; set; } = [];

    /// <summary>
    /// How recently every parent must have fired for the fire to count as fed by current data, in hours; 0 disables
    /// the check. Staleness never blocks: it is recorded on <see cref="LastStaleParents"/> and logged. See
    /// <c>ScheduleSpec.ParentFreshnessHours</c> for why reporting beats blocking here.
    /// </summary>
    public int ParentFreshnessHours { get; set; } = 24;

    /// <summary>
    /// The parents that were older than <see cref="ParentFreshnessHours"/> at the most recent fire, comma separated,
    /// or null when the last fire found all of them current. Purely diagnostic, and rewritten on every fire, so it
    /// answers "was this rebuild fed by everything" without reading the run history of four other schedules.
    /// </summary>
    public string? LastStaleParents { get; set; }

    /// <summary>
    /// The newest parent <see cref="LastFireUtc"/> this chained schedule has already reacted to, or null if it has
    /// never fired behind its current parents. This is the idempotence key of the chain: the scheduler fires only
    /// when the OLDEST of the parents' last fires is newer than this value, then stamps the NEWEST of them.
    /// <para>
    /// Those two ends are deliberately different, and a fan-in is wrong with either alone. Requiring the oldest to
    /// have advanced is what makes the fire wait for every parent rather than react to whichever fired first;
    /// stamping the newest is what stops the next tick seeing the same completed set as new. With a single parent
    /// both reduce to that parent's last fire, so the original chain semantics are unchanged.
    /// </para>
    /// Null on a clock-driven schedule.
    /// </summary>
    public DateTime? LastParentFireUtc { get; set; }

    /// <summary>The IANA time zone the cron expression is evaluated in (for example <c>Europe/Oslo</c>); <c>UTC</c>
    /// by default. Ignored for interval schedules.</summary>
    public string Timezone { get; set; } = "UTC";

    /// <summary>Whether the schedule is active per its definition (the YAML <c>enabled</c> flag or the API create).</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>Whether missed occurrences are replayed. An overdue occurrence fires once either way; false (the
    /// default) then computes the next fire after now, dropping any further missed occurrences, and true computes it
    /// after the occurrence just fired, so each missed one fires in turn, one per scheduler tick, until current.
    /// Applied by the scheduler when it advances <see cref="NextFireUtc"/>.</summary>
    public bool Catchup { get; set; }

    /// <summary>
    /// How many of this schedule's members may EXECUTE concurrently, or null for unbounded (a schedule declared
    /// without the key stores its product's default, <see cref="Core.ScheduleFireDefaults"/>, which is
    /// <see cref="Core.ScheduleDefaults.MaxConcurrency"/> in SQLFlow; a row stored before the column existed stays null). Because a group's waves are gated, this is the width of the running wave:
    /// 1 makes a fire strictly serial. It bounds the FIRE rather than the estate, so one fragile upstream can be
    /// protected without throttling every other source's throughput. Stamped onto each member run at enqueue
    /// (<see cref="CatalogRun.GroupMaxConcurrency"/>) and applied by the control plane's dispatcher, which hands out no
    /// member while that many of its group are reserved or running.
    /// </summary>
    public int? MaxConcurrency { get; set; }

    /// <summary>The operation every fire runs on the members whose registered flow kind declares it; null runs each
    /// member's default. A member of a kind that does not declare it runs as defined.</summary>
    public string? Operation { get; set; }

    /// <summary>The parameter values every fire passes to the members of a registered flow kind, as a JSON object, or
    /// null for none.</summary>
    public string? ValuesJson { get; set; }

    /// <summary>An API-applied operational pause that is independent of <see cref="Enabled"/>, so a git re-sync of a
    /// <c>yaml</c> schedule does not clear a pause an operator set through the GUI.</summary>
    public bool Paused { get; set; }

    /// <summary><c>yaml</c> (declared in git, overwritten on sync) or <c>api</c> (created through the control plane).</summary>
    public string Source { get; set; } = "api";

    /// <summary>The repo-relative path of the file this cadence is written in (a flow document with an inline
    /// <c>schedule:</c> block, or a <c>schedules.yaml</c> library file). Null for an API-created schedule, which has
    /// no file behind it. Refreshed by every sync, so it always names the file git currently defines it in.</summary>
    public string? DefinitionPath { get; set; }

    /// <summary>The flow whose inline <c>schedule:</c> block declares this schedule; null when a library file (or the
    /// API) does. The definition read resolves this flow's pipeline row and serves its stored, secret-redacted YAML,
    /// so the document text is never duplicated here.</summary>
    public string? DefinitionFlow { get; set; }

    /// <summary>The declaring library file's text, stored ONLY for a schedule a <c>schedules.yaml</c> defines: a flow
    /// document already lives (redacted) on its pipeline row, but nothing else in the catalog holds a library file,
    /// and without it "show me the YAML behind this schedule" would have no answer. Null otherwise.</summary>
    public string? DefinitionYaml { get; set; }

    /// <summary>When the schedule next fires (UTC). The scheduler claims a schedule by advancing this atomically.</summary>
    public DateTime? NextFireUtc { get; set; }

    public DateTime? LastFireUtc { get; set; }

    /// <summary>The run id the most recent fire enqueued, for tracing a scheduled run back to its schedule. When the
    /// fire ran a whole member set this is the group's first member; <see cref="LastGroupId"/> carries the set.</summary>
    public Guid? LastRunId { get; set; }

    /// <summary>The run group the most recent fire enqueued, when the schedule has more than one member; null for a
    /// single-member schedule (which enqueues a single run) or a schedule that has never fired.</summary>
    public Guid? LastGroupId { get; set; }

    public DateTime CreatedUtc { get; set; }

    public DateTime UpdatedUtc { get; set; }
}

/// <summary>
/// One schedule this schedule chains behind: a single row of a <c>after:</c> declaration. A table rather than a
/// column because a fan-in step names several parents, and because the readiness rule is a set operation over them
/// (every parent complete, oldest fire newer than what was consumed) which a delimited string could not express in
/// the database. Soft links, no FKs, like the rest of the catalog: reconciled from git on every sync.
/// </summary>
public class CatalogScheduleParent
{
    /// <summary>The chained (child) schedule (<see cref="CatalogSchedule.Id"/>).</summary>
    public Guid ScheduleId { get; set; }

    /// <summary>The repo both schedules live in. Parents resolve within one repo only, so this is part of the join
    /// key rather than a convenience column.</summary>
    public Guid RepoId { get; set; }

    /// <summary>The parent schedule's <see cref="CatalogSchedule.Name"/>, as the YAML wrote it.</summary>
    public string ParentName { get; set; } = string.Empty;

    /// <summary>The parent's position in the declaration, preserved so the API and GUI can render the list the way
    /// the author wrote it rather than in whatever order the database returns.</summary>
    public int Ordinal { get; set; }

    /// <summary>The chained schedule this row belongs to.</summary>
    public CatalogSchedule? Schedule { get; set; }
}

/// <summary>
/// One flow's membership of one schedule: the join a flow makes by writing <c>schedule: &lt;name&gt;</c>. This is
/// the ONLY selector for what a fire runs. A schedule fires once and enqueues every member as a single wave-ordered
/// run group, so a member never starts before the flows it depends on; a flow may join several schedules (a nightly
/// full refresh and an hourly subset, say), which is why this is a table and not a column. Soft links, no FKs, like
/// the rest of the catalog: the rows are reconciled from git on every sync.
/// </summary>
public class CatalogScheduleMember
{
    /// <summary>The schedule joined (<see cref="CatalogSchedule.Id"/>).</summary>
    public Guid ScheduleId { get; set; }

    /// <summary>The member flow's stable, repo-scoped pipeline id.</summary>
    public Guid PipelineId { get; set; }

    public Guid RepoId { get; set; }

    /// <summary>The member's flow name, carried so a membership reads on its own without joining the pipeline
    /// table (and survives a flow that has not synced yet).</summary>
    public string FlowName { get; set; } = string.Empty;
}

/// <summary>
/// The kinds of catalog happenings the notification pipeline turns into <see cref="CatalogNotificationEvent"/>
/// rows, stored as short lowercase strings (same convention as <see cref="RunStatuses"/>) so a subscription's kind
/// filter is a plain string match.
/// </summary>
public static class NotificationEventKinds
{
    /// <summary>A run reached <c>failed</c>: it executed and errored, or could not execute at all.</summary>
    public const string RunFailed = "run_failed";

    /// <summary>A run was cancelled by an operator (while queued or while executing).</summary>
    public const string RunCancelled = "run_cancelled";

    /// <summary>A group member was skipped because an upstream dependency did not succeed. Distinct from
    /// <see cref="RunFailed"/> so subscribers can mute the (often numerous) downstream echoes of one failure.</summary>
    public const string RunSkipped = "run_skipped";

    /// <summary>A run succeeded but at least one of its data-quality assertions failed to evaluate. Assertions are
    /// log-only (a failure never fails the load), so this is the only signal that a "green" run needs attention.</summary>
    public const string AssertionFailed = "assertion_failed";

    /// <summary>Every kind, in display order.</summary>
    public static readonly IReadOnlyList<string> All = [RunFailed, RunCancelled, RunSkipped, AssertionFailed];

    /// <summary>The kinds a new subscription starts with: real failures, without the skipped-run echoes.</summary>
    public const string DefaultKinds = RunFailed + "," + AssertionFailed;

    public static bool IsKnown(string kind)
        => kind is RunFailed or RunCancelled or RunSkipped or AssertionFailed;
}

/// <summary>The channels a notification subscription can deliver over, stored as short lowercase strings.</summary>
public static class NotificationChannels
{
    public const string Email = "email";
    public const string Slack = "slack";

    public static bool IsKnown(string channel) => channel is Email or Slack;
}

/// <summary>How a subscription paces its messages, stored as short lowercase strings.</summary>
public static class NotificationModes
{
    /// <summary>Send as soon as a matching event exists, then hold further sends for the subscription's cooldown;
    /// everything that arrives during the cooldown is coalesced into the next message. The first failure after a
    /// quiet period alerts within one poll tick, while a failure storm caps out at one message per cooldown.</summary>
    public const string Immediate = "immediate";

    /// <summary>Send one combined summary per fixed interval (six hours by default). Windows with no matching
    /// events send nothing.</summary>
    public const string Digest = "digest";

    public static bool IsKnown(string mode) => mode is Immediate or Digest;
}

/// <summary>
/// One notification-worthy happening, detected from the run history by the control plane's notification service:
/// a run that reached a non-success terminal state, or a succeeded run whose assertions failed. Events are the
/// durable, deduplicated middle of the pipeline: detection inserts each (run, kind) at most once (unique index),
/// and every subscription consumes the stream through its own cursor
/// (<see cref="CatalogNotificationSubscription.LastEventId"/>), so a burst of failures is batched per subscriber
/// rather than sent per event, and re-scanning the detection window never duplicates anything.
/// </summary>
public class CatalogNotificationEvent
{
    /// <summary>Monotonic identity (SQL Server IDENTITY): the cursor subscriptions page the stream by.</summary>
    public long Id { get; set; }

    /// <summary>What happened (see <see cref="NotificationEventKinds"/>).</summary>
    public string Kind { get; set; } = string.Empty;

    public Guid RunId { get; set; }

    public Guid? RepoId { get; set; }

    /// <summary>The run's pipeline (soft link, like <see cref="CatalogRun.PipelineId"/>).</summary>
    public Guid PipelineId { get; set; }

    /// <summary>The run group the run belonged to when it was part of a Node/Batch execution; null standalone.</summary>
    public Guid? GroupId { get; set; }

    public string FlowName { get; set; } = string.Empty;

    public string FlowKind { get; set; } = string.Empty;

    /// <summary>When the happening occurred (the run's end instant, falling back to when its row was written).</summary>
    public DateTime OccurredUtc { get; set; }

    /// <summary>When detection wrote this event.</summary>
    public DateTime DetectedUtc { get; set; }

    /// <summary>The run's error text, or the failed-assertion summary for <see cref="NotificationEventKinds.AssertionFailed"/>;
    /// secret-redacted upstream (the catalog only ever stores redacted errors). Null when none was recorded.</summary>
    public string? Error { get; set; }
}

/// <summary>
/// One user's opt-in to be notified: the channel (email / Slack), the pacing (immediate with a cooldown, or a
/// fixed-interval digest), and what to hear about (event kinds, an optional flow-name pattern). A user can hold
/// several subscriptions (say, an immediate Slack DM for their own flows plus a six-hour email digest of
/// everything). <see cref="LastEventId"/> is the subscription's private cursor over the event stream: it starts at
/// the newest event at creation time, so opting in never replays history, and every message advances it, so no
/// event is ever reported twice to the same subscription.
/// </summary>
public class CatalogNotificationSubscription
{
    public Guid Id { get; set; }

    /// <summary>The owning user (<see cref="CatalogUser.Id"/>); a soft link, matching the rest of the catalog.</summary>
    public Guid UserId { get; set; }

    /// <summary>Where messages go (see <see cref="NotificationChannels"/>).</summary>
    public string Channel { get; set; } = NotificationChannels.Email;

    /// <summary>How messages are paced (see <see cref="NotificationModes"/>).</summary>
    public string Mode { get; set; } = NotificationModes.Immediate;

    /// <summary>The subscribed event kinds, comma-separated (see <see cref="NotificationEventKinds"/>).</summary>
    public string Kinds { get; set; } = NotificationEventKinds.DefaultKinds;

    /// <summary>An optional flow-name filter: one or more comma-separated wildcard patterns (<c>*</c> matches any
    /// run of characters, <c>?</c> one character), matched case-insensitively. Null subscribes to every flow.</summary>
    public string? FlowPattern { get; set; }

    /// <summary>The destination address for an email subscription; null uses the owning user's account email at
    /// send time (so a directory-driven address change is picked up without touching subscriptions).</summary>
    public string? EmailAddress { get; set; }

    /// <summary>The destination for a Slack subscription: a channel id (for example <c>C0123ABCD</c>) to post into
    /// a shared channel, or null to direct-message the user (their Slack account is resolved by email).</summary>
    public string? SlackTarget { get; set; }

    /// <summary>The digest window in minutes (360 = every six hours). Used only in digest mode.</summary>
    public int DigestIntervalMinutes { get; set; } = 360;

    /// <summary>The minimum minutes between immediate messages: the anti-spam floor. Events arriving inside the
    /// cooldown are coalesced into the next message, never dropped. 0 sends every poll tick. Immediate mode only.</summary>
    public int CooldownMinutes { get; set; } = 5;

    /// <summary>A disabled subscription is kept (with its cursor) but never claimed for dispatch. Re-enabling
    /// fast-forwards the cursor past everything that happened while disabled, so it never floods on resume.</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>The cursor: the highest <see cref="CatalogNotificationEvent.Id"/> this subscription has considered
    /// (matched or not). Events above it are pending.</summary>
    public long LastEventId { get; set; }

    /// <summary>When this subscription may next produce a message. Digest mode: the end of the current window,
    /// advanced by the interval on every claim. Immediate mode: null (or past) means "as soon as an event exists";
    /// each send sets it to now + cooldown. The dispatcher claims a due subscription by advancing this atomically
    /// (compare-and-swap), so multiple control-plane nodes never double-send a window.</summary>
    public DateTime? NextDueUtc { get; set; }

    /// <summary>When this subscription last produced a message; null until the first send.</summary>
    public DateTime? LastSentUtc { get; set; }

    public DateTime CreatedUtc { get; set; }

    public DateTime UpdatedUtc { get; set; }
}

/// <summary>The lifecycle states of a <see cref="CatalogNotificationDelivery"/>, stored as short lowercase strings.</summary>
public static class NotificationDeliveryStatuses
{
    public const string Queued = "queued";
    public const string Sending = "sending";
    public const string Sent = "sent";
    public const string Failed = "failed";
}

/// <summary>
/// One composed message on its way out (or already out): the notification outbox. Dispatch composes the full
/// content up front (subject, plain text, HTML for email, Block Kit JSON for Slack) and the send loop claims rows
/// atomically, so a message survives restarts, retries transient channel failures with backoff, and is auditable
/// afterwards: what was sent, where, covering which events, and what went wrong if it never made it.
/// </summary>
public class CatalogNotificationDelivery
{
    public Guid Id { get; set; }

    /// <summary>The subscription that produced this message (soft link; the row outlives a deleted subscription).</summary>
    public Guid SubscriptionId { get; set; }

    /// <summary>The owning user, denormalized so the self-service history list is a single-table seek.</summary>
    public Guid UserId { get; set; }

    /// <summary>The channel this message goes out on (see <see cref="NotificationChannels"/>).</summary>
    public string Channel { get; set; } = string.Empty;

    /// <summary>The resolved destination: an email address, a Slack channel id, or <c>dm:{email}</c> for a Slack
    /// direct message the sender resolves to the user's Slack account at send time.</summary>
    public string Target { get; set; } = string.Empty;

    /// <summary>The email subject / Slack fallback headline.</summary>
    public string Subject { get; set; } = string.Empty;

    /// <summary>The plain-text rendering: the email text alternative and the Slack fallback text.</summary>
    public string TextBody { get; set; } = string.Empty;

    /// <summary>The HTML rendering for an email delivery; null for Slack.</summary>
    public string? HtmlBody { get; set; }

    /// <summary>The Block Kit JSON (an array of blocks) for a Slack delivery; null for email.</summary>
    public string? SlackBlocksJson { get; set; }

    /// <summary>How many events this message covers (after the subscription's filters).</summary>
    public int EventCount { get; set; }

    /// <summary>The event-id range this message advanced the subscription's cursor over (audit).</summary>
    public long FirstEventId { get; set; }

    public long LastEventId { get; set; }

    /// <summary>The lifecycle state (see <see cref="NotificationDeliveryStatuses"/>).</summary>
    public string Status { get; set; } = NotificationDeliveryStatuses.Queued;

    /// <summary>How many send attempts have been made (claimed counts as attempted).</summary>
    public int Attempts { get; set; }

    /// <summary>When the next attempt may run; null means immediately. Set by the retry backoff.</summary>
    public DateTime? NextAttemptUtc { get; set; }

    /// <summary>When the current <c>sending</c> claim was taken; the recovery sweep requeues rows whose claim is
    /// older than the stuck threshold (the claiming node died mid-send).</summary>
    public DateTime? ClaimedUtc { get; set; }

    /// <summary>The most recent send error, secret-redacted; null once sent (or never attempted).</summary>
    public string? LastError { get; set; }

    public DateTime CreatedUtc { get; set; }

    /// <summary>When the message was accepted by the channel; null until sent.</summary>
    public DateTime? SentUtc { get; set; }
}

/// <summary>
/// The notification detector's single-row high-water mark over <see cref="CatalogRun.WrittenUtc"/> (every terminal
/// transition stamps that column with the writer's now). Each detection tick scans the window from a little before
/// the watermark (an overlap that absorbs writer clock skew and in-flight writes) up to now, inserts the events
/// that are not already recorded, and advances the mark: the row's lock is what serializes detection across
/// control-plane replicas, and the event table's (run, kind) unique index is what makes the overlap re-scan free.
/// </summary>
public class CatalogNotificationWatermark
{
    /// <summary>Always <see cref="WellKnownId"/>: the table holds exactly one row.</summary>
    public int Id { get; set; }

    public const int WellKnownId = 1;

    /// <summary>The high-water mark: runs written at or before this instant have been scanned.</summary>
    public DateTime RunsWatermarkUtc { get; set; }

    /// <summary>When the estate digest generator may next produce a scheduled digest: the end of the current
    /// digest window, advanced to the next boundary on every claim. Null until the first tick observes the row
    /// (which arms it without generating, so a fresh deployment never emits a digest over unknown history). The
    /// generator claims a due window by compare-and-swapping this instant, exactly as a subscription window is
    /// claimed, so several control-plane replicas never generate the same digest twice.</summary>
    public DateTime? DigestDueUtc { get; set; }

    /// <summary>The start of the window currently accumulating: the previous scheduled digest's period end.
    /// Stamped with "now" on every claim, so the periods of consecutive scheduled digests chain without a gap.</summary>
    public DateTime? DigestPeriodStartUtc { get; set; }

    /// <summary>The scheduled generator's cursor over the event stream: the highest
    /// <see cref="CatalogNotificationEvent.Id"/> a scheduled digest has covered. Events above it are pending for
    /// the next one, so a window is never skipped and never reported twice, whatever the detection latency.</summary>
    public long DigestCursorEventId { get; set; }

    public DateTime UpdatedUtc { get; set; }
}


/// <summary>What produced a <see cref="CatalogNotificationDigest"/>, stored as a short lowercase string.</summary>
public static class NotificationDigestOrigins
{
    /// <summary>The control plane's own periodic generation: one digest per configured interval, produced whether
    /// or not anybody subscribes, so the estate always has a standing record of what went wrong in each window.</summary>
    public const string Scheduled = "scheduled";

    /// <summary>Generated on demand by a person from the GUI over a window they chose. Manual digests are reports
    /// only: they never move the scheduled cursor, so asking for one never robs the next scheduled digest.</summary>
    public const string Manual = "manual";

    public static bool IsKnown(string origin) => origin is Scheduled or Manual;
}

/// <summary>
/// One estate digest: a composed, persisted summary of every notification event in a window, produced
/// independently of any subscription. The control plane generates one per configured interval, and a person can
/// generate one on demand over any window, so "what failed yesterday" is answerable in the GUI on a deployment
/// with no channel configured and nobody subscribed. The rendered bodies are stored (text, HTML and Block Kit),
/// which is what makes a digest both readable in the GUI and sendable to a channel later without recomposing it
/// from events that retention may since have pruned.
/// </summary>
public class CatalogNotificationDigest
{
    public Guid Id { get; set; }

    /// <summary>What produced it (see <see cref="NotificationDigestOrigins"/>).</summary>
    public string Origin { get; set; } = NotificationDigestOrigins.Scheduled;

    /// <summary>The window's start; for a scheduled digest, the previous scheduled digest's period end, so
    /// consecutive periods chain without a gap.</summary>
    public DateTime PeriodStartUtc { get; set; }

    /// <summary>The window's end: the instant the digest was generated at.</summary>
    public DateTime PeriodEndUtc { get; set; }

    /// <summary>When the digest row was written (equal to <see cref="PeriodEndUtc"/> for both origins today, kept
    /// separate because it is the retention and list-ordering column).</summary>
    public DateTime GeneratedUtc { get; set; }

    /// <summary>The user who asked for a manual digest (<see cref="CatalogUser.Id"/>, a soft link); null for a
    /// scheduled one.</summary>
    public Guid? GeneratedByUserId { get; set; }

    /// <summary>How many events the digest covers.</summary>
    public int EventCount { get; set; }

    /// <summary>How many distinct flows those events came from.</summary>
    public int FlowCount { get; set; }

    /// <summary>Per-kind counts, so the digest list reads without parsing a body.</summary>
    public int FailedCount { get; set; }

    public int CancelledCount { get; set; }

    public int SkippedCount { get; set; }

    public int AssertionFailedCount { get; set; }

    /// <summary>The event-id range covered; both 0 when the window held no events.</summary>
    public long FirstEventId { get; set; }

    public long LastEventId { get; set; }

    /// <summary>Whether the window held more events than one digest renders; the remainder is covered by the next
    /// scheduled digest (the cursor advanced only over what was taken).</summary>
    public bool Truncated { get; set; }

    /// <summary>The headline, identical to the subject a delivery of this digest would carry.</summary>
    public string Subject { get; set; } = string.Empty;

    /// <summary>The plain-text rendering (the GUI's copy view, and an email's text alternative).</summary>
    public string TextBody { get; set; } = string.Empty;

    /// <summary>The HTML rendering: what the GUI displays, and what an email delivery of this digest carries.</summary>
    public string HtmlBody { get; set; } = string.Empty;

    /// <summary>The Block Kit JSON (an array of blocks) a Slack delivery of this digest carries.</summary>
    public string SlackBlocksJson { get; set; } = string.Empty;

    /// <summary>
    /// The window's events grouped per flow, as a JSON array: what the GUI renders as the digest's table. Stored
    /// rather than recomputed because a digest outlives the events behind it (events are pruned in weeks, digests
    /// kept for a year), so a digest read later still shows which flows failed and why, not just a total.
    /// </summary>
    public string GroupsJson { get; set; } = string.Empty;
}
/// <summary>
/// One GUI chat conversation with the SQLFlow assistant: the durable transcript the assistant's
/// provider-side state is only a cache of (exactly as a Slack thread is for the Slack bot). Owned
/// by one user; a conversation is never visible to anyone else. The title is derived from the
/// first question and rename-able. Deleting a conversation deletes its messages.
/// </summary>
public class CatalogChatConversation
{
    public Guid Id { get; set; }

    /// <summary>The owning user (<see cref="CatalogUser.Id"/>); a soft link, matching the rest of the catalog.</summary>
    public Guid UserId { get; set; }

    /// <summary>The conversation's display title: the first question's opening words until renamed.</summary>
    public string Title { get; set; } = string.Empty;

    public DateTime CreatedUtc { get; set; }

    /// <summary>When the conversation last gained a message; what the conversation list orders by.</summary>
    public DateTime UpdatedUtc { get; set; }
}

/// <summary>
/// A diagram the assistant drew in a chat conversation: the SVG the MCP server's <c>render_diagram</c> drew from the
/// Mermaid the model wrote. The model's provider runs the tool, so the chat never sees the tool's answer; the server
/// stores the drawing here instead, and the answer places it with a <c>diagram</c> fenced block holding
/// <see cref="DiagramId"/>, which the chat draws from this row. It goes with its conversation.
/// </summary>
public class CatalogChatDiagram
{
    /// <summary>The longest title kept: the one line shown above the diagram.</summary>
    public const int MaxTitleLength = 200;

    /// <summary>The longest diagram type kept (<c>flowchart</c>, <c>sequence</c>, ...).</summary>
    public const int MaxKindLength = 64;

    /// <summary>The largest SVG stored, in characters: far beyond a drawn diagram (a large one is tens of kilobytes),
    /// small enough that a runaway caller cannot park megabytes per answer.</summary>
    public const int MaxSvgLength = 4 * 1024 * 1024;

    /// <summary>The clustered, monotonically increasing key (SQL Server IDENTITY).</summary>
    public long Id { get; set; }

    /// <summary>The id an answer names the diagram by, in its <c>diagram</c> block.</summary>
    public Guid DiagramId { get; set; }

    /// <summary>The conversation it was drawn in (<see cref="CatalogChatConversation.Id"/>, a soft link).</summary>
    public Guid ConversationId { get; set; }

    /// <summary>The title the model gave it; null when it gave none.</summary>
    public string? Title { get; set; }

    /// <summary>The diagram's type, as the renderer names it.</summary>
    public string Kind { get; set; } = string.Empty;

    /// <summary>The drawn SVG.</summary>
    public string Svg { get; set; } = string.Empty;

    public DateTime CreatedUtc { get; set; }
}

/// <summary>The two author roles a <see cref="CatalogChatMessage"/> can carry, stored as short lowercase strings.</summary>
public static class ChatMessageRoles
{
    public const string User = "user";
    public const string Assistant = "assistant";
}

/// <summary>
/// One message of a GUI chat conversation, append-only in <see cref="Ordinal"/> order: the user's
/// questions (with their image attachments) and the assistant's answers (with the tool calls the
/// answer made, for the transcript's tool-activity display). The persisted transcript is what
/// rebuilds the model conversation when the provider-side chain is lost, so a control-plane
/// restart or a re-opened browser loses nothing.
/// </summary>
public class CatalogChatMessage
{
    /// <summary>The longest model name stored, here and with a generated question: a deployment's or a model's name is
    /// far shorter, and a longer one is cut rather than refused, since the answer it marks is already written.</summary>
    public const int MaxModelLength = 128;

    /// <summary>The append-only, monotonically increasing id (SQL Server IDENTITY).</summary>
    public long Id { get; set; }

    /// <summary>The conversation this message belongs to (soft link, like every catalog reference).</summary>
    public Guid ConversationId { get; set; }

    /// <summary>1-based position within the conversation (emission order).</summary>
    public int Ordinal { get; set; }

    /// <summary>Who authored the message (see <see cref="ChatMessageRoles"/>).</summary>
    public string Role { get; set; } = string.Empty;

    /// <summary>The message text: the user's question, or the assistant's answer as Markdown.</summary>
    public string Text { get; set; } = string.Empty;

    /// <summary>A JSON array of <c>data:&lt;mime&gt;;base64,...</c> image URIs attached to a user
    /// question; null when the message carries no images.</summary>
    public string? ImagesJson { get; set; }

    /// <summary>A JSON array of the tool calls an assistant answer made (name and final status, in
    /// call order), so a re-opened transcript still shows what the assistant looked at; null when
    /// the answer used no tools (or for user messages).</summary>
    public string? ToolCallsJson { get; set; }

    /// <summary>For an assistant answer, the mode the conversation was in when it was given (<c>data</c> or
    /// <c>estate</c>), so the next message starts from it even when the assistant switched without a command; null for
    /// a person's message and for an answer recorded before modes were.</summary>
    public string? AssistantMode { get; set; }

    /// <summary>For an assistant answer, the provider of the model that wrote it (an <c>AssistantProvider</c> name, such
    /// as <c>AzureFoundry</c>), so a stored answer says it was generated and by what; null for a person's message and
    /// for an answer stored before answers recorded it.</summary>
    public string? ModelProvider { get; set; }

    /// <summary>For an assistant answer, the model that wrote it (the Foundry deployment's name, or the OpenAI or
    /// Anthropic model id); null for a person's message and for an answer stored before answers recorded it.</summary>
    public string? Model { get; set; }

    public DateTime CreatedUtc { get; set; }
}
