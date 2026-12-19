// Thin, typed wrappers over the control plane's /api/v1 surface: one function per endpoint, nothing else.
// Auth, error shaping, and rate-limit handling live in client.ts; pages compose these with TanStack Query.

import { del, get, getAnonymous, getText, post, postAnonymous, postBinary, put, streamSse, type QueryParams, type SseFrame } from "./client";
import type {
  KeyMatchApprovalAccepted, KeyMatchApprovalPlan, KeyMatchApprovalRequest,
  RunExplained, RunParameterValues, RunValue, ScheduleParameters,
  AccessAuditEvent, AccessToken, AllSearchResult, Attention, AuthProviders,
  ChatAskRequest, ChatCapabilities, ChatConversation, ChatConversationsPurged, ChatDiagram, ChatMessage, ChatTranscription,
  ColumnHit, ComputeTask, ComputeTaskAccepted, ComputeTaskRequest,
  DataStream, DataStreams, DispatchSnapshot, EstateEnvironments, FlowActivity, FlowFires,
  ComputeTaskSummary, CreateAccessTokenRequest, CreateNotificationSubscriptionRequest, CreateScheduleRequest, CreatedAccessToken,
  CheckRepoAccessRequest, CreateUserRequest, Dashboard, Datasource, DefinitionHit, DiscoveredFlow,
  GitCredentialsStatus, GitHubAppCheck,
  FlowInsights, Recommendations, StepInsights,
  DiscoverRepoRequest, FileHit, FlowDependency, FlowColumnHit, FlowHit, StatementHit,
  FilePipelineMatch, FlowKindDescriptor, ProposalCreated, ProposeFilesRequest,
  LineageEdge, LineageObject, LineageObjectColumn, LineageObjectDetail, LineageProject, LineageSchema, ManagedWorkers, MyNotificationOptions, Node, NodePurgeResult, NodeScript,
  ObjectDossier, PipelineBatch, SchemaKindCount, FileNode, FileFlows, DatasetNode,
  ProjectGraph,
  GenerateNotificationDigestRequest, NotificationDelivery, NotificationDigest, NotificationDigestSummary,
  NotificationQueuedDelivery, NotificationSubscription, SendNotificationDigestRequest,
  ObjectHit, ObjectRepo, PagedResult,
  AiContextDetail, AiContextList, AiContextYaml,
  SemanticObjectAdmin, SemanticObjectCoverage, SemanticOverview, SemanticSchemaCoverage,
  ConfirmQuestionRequest, ConfirmedQuestion, SemanticExampleAdmin,
  SemanticReportCapabilities, SemanticReportSpec, SemanticReportSpecDetail, SemanticReportSubscriber,
  PrepareQueryRequest, PreparedQuery,
  Report, ReportRunAccepted, ReportSummary,
  FlowParameters,
  PipelineColumn, PipelineDetail, PipelineFile, PipelineFileStats, PipelineRunDurations, PipelineSummary, RegisterRepoSourceRequest, Repo, RepoAccess, RepoDeletionResult, RepoSource, RepoSourceRegistered, RepoFile, RepoSyncResult, RepoTree, Role,
  RunAssertion, RunDetail, RunFile, RunGroup, RunHealthCheckMetric, RunScope, RunScopePreview, RunStartedByKind, RunStatement,
  RunTraceEntry, RunSummary, RunSurrogateKey, SchemaChange, SchemaChangeDatabase, SchemaObjectCompare, ColumnTypeChange,
  RunTriggerAccepted, RunTriggerRequest, Schedule, ScheduleCreated, ScheduleDefinition, SchedulePlan, ScheduleRunAccepted, SessionResponse, TokenResponse,
  SearchHit, SourceDiscoverRequest, SourceDiscoverResult, StorageCleanup, StorageCleanupPreview, StorageDays, StorageReport,
  StorageRetention, Subscriber, SubscriberDossier, SubscriberHit,
  UpdateNotificationSubscriptionRequest, UpdateUserProfileRequest, User, Wave, WorkerPool, WorkerPoolScaleRequest,
  ExternalTrigger, ExternalTriggerSetup, ExternalTriggerWriteRequest, ExternalTriggerWritten, TriggerRequest, TriggerRequestQuery,
} from "./types";

export interface PageQuery {
  page?: number;
  pageSize?: number;
}

// ---- Authentication ------------------------------------------------------------------------------------------------

export const authApi = {
  providers: () => getAnonymous<AuthProviders>("/api/v1/auth/providers"),
  login: (username: string, password: string) =>
    postAnonymous<SessionResponse>("/api/v1/auth/login", { username, password }),
  exchange: (token: string) => postAnonymous<SessionResponse>("/api/v1/auth/exchange", { token }),
  bootstrapToken: (secret: string, scopes: string[]) =>
    postAnonymous<TokenResponse>("/api/v1/auth/token", { secret, subject: null, scopes }),
  /** Trade the live session token for a fresh one; authenticated by the token it replaces. AuthContext drives this
   * on a timer so a working session never lapses under the user. Answers 401/403 once the session may no longer
   * roll (past the absolute cap, account deactivated, or a credential that does not renew at all). An Entra session
   * passes a fresh Entra ID token of its account, so the roll takes the role its app roles map to now. */
  renew: (idToken?: string) => post<SessionResponse>("/api/v1/auth/renew", idToken === undefined ? undefined : { idToken }),
  /** Bind a pending device sign-in to this session: the client that shows the code signs in as this person. */
  approveDevice: (userCode: string) => post<void>("/api/v1/auth/device/approve", { userCode }),
  denyDevice: (userCode: string) => post<void>("/api/v1/auth/device/deny", { userCode }),
};

// ---- Environments (the estate's separate deployments, which the title bar names and opens) -------------------------

export const environmentApi = {
  get: () => get<EstateEnvironments>("/api/v1/environments"),
};

// ---- Dashboard ------------------------------------------------------------------------------------------------------

export const summaryApi = {
  get: () => get<Dashboard>("/api/v1/summary"),
};

// ---- Insights ------------------------------------------------------------------------------------------------------

export interface InsightsQuery {
  /** The analysis window in days (1-90; the server defaults flows/attention to 7). */
  days?: number;
  repoId?: string;
  batch?: string;
}

export const insightsApi = {
  /** Per-flow performance over the window, ordered by total processing time. */
  flows: (query: InsightsQuery & { limit?: number } = {}) =>
    get<FlowInsights>("/api/v1/insights/flows", query as QueryParams),
  /** The ranked "what needs attention" advisory list computed from the window's run history. */
  attention: (query: InsightsQuery & { limit?: number } = {}) =>
    get<Attention>("/api/v1/insights/attention", query as QueryParams),
  /** Run-history advisories merged with the newest warehouse DMV probe results. Compact by default;
   * includeSql=true carries the suggested statements (the GUI's expandable SQL). */
  recommendations: (query: InsightsQuery & { limit?: number; includeSql?: boolean } = {}) =>
    get<Recommendations>("/api/v1/insights/recommendations", query as QueryParams),
  /** One flow's step-level hotspots; includeSql=true adds one sample statement per step. */
  steps: (pipelineId: string, days?: number, includeSql?: boolean) =>
    get<StepInsights>(`/api/v1/insights/pipelines/${pipelineId}/steps`, { days, includeSql }),
};

// ---- DataStream anomaly detection -------------------------------------------------------------------------------------

export interface DataStreamQuery {
  /** The analysis window in days (1-180; the server defaults to 60). */
  days?: number;
  repoId?: string;
  batch?: string;
  /** Restrict to one verdict: stalled / degraded / watch / healthy / insufficient-history. */
  status?: string;
  /** Which side to analyse: "source" (vendor deliveries, the default), "internal" (our own processing),
   * or "all". They answer different questions and have different owners. */
  scope?: string;
  /** Count backfills as normal traffic. False by default: a history replay would otherwise redefine the
   * stream's normal and make every ordinary day after it look like a collapse. */
  includeBackfills?: boolean;
  /** Analyse streams that join no enabled schedule too. False by default: a flow nothing schedules has no
   * say in whether data is delivered, so holding it to a delivery expectation invents an incident. */
  includeUnscheduled?: boolean;
  limit?: number;
  /** Ask about these flows only, for a caller that already knows its population (the lineage graph asking for
   * the verdicts of the flows it has drawn). The other filters still apply on top, so such a caller normally
   * sends scope "all" and includeUnscheduled with it. At most 200; the server refuses more. */
  pipelineIds?: string[];
}

/** Flows named in a query string: repeated params, which the single-value query builder cannot express. */
function namedFlows(pipelineIds: readonly string[]): string {
  return pipelineIds.map((id) => `pipelineId=${encodeURIComponent(id)}`).join("&");
}

export const dataStreamApi = {
  /** The board: every stream's verdict, ranked most urgent first. No per-stream series (too large). */
  list: ({ pipelineIds, ...query }: DataStreamQuery = {}) => {
    // Repeated query params, which the single-value query builder cannot express, so they are folded into the
    // path the way the lineage graph's `expand` is.
    const named = namedFlows(pipelineIds ?? []);
    return get<DataStreams>(`/api/v1/datastreams${named === "" ? "" : `?${named}`}`, query as QueryParams);
  },
  /** One stream in full: the day-by-day series the chart draws, and every detector's reasoning. */
  get: (pipelineId: string, days?: number, includeBackfills?: boolean) =>
    get<DataStream>(`/api/v1/datastreams/${pipelineId}`, { days, includeBackfills }),
  /** What the named flows moved, day by day over the window: the totals the lineage graph's data view draws. */
  activity: (pipelineIds: readonly string[], days?: number) =>
    get<FlowActivity>(`/api/v1/datastreams/activity?${namedFlows(pipelineIds)}`, { days }),
  /** The fires of one UTC day (`2026-01-31`) through the named flows, each with its runs. */
  fires: (pipelineIds: readonly string[], day: string) =>
    get<FlowFires>(`/api/v1/datastreams/activity/fires?${namedFlows(pipelineIds)}`, { day }),
};

// ---- Repos and pipelines ----------------------------------------------------------------------------------------------

export const repoApi = {
  list: (query: PageQuery = {}) => get<PagedResult<Repo>>("/api/v1/repos", query as QueryParams),
  getById: (id: string) => get<Repo>(`/api/v1/repos/${id}`),
  // Everything the repository holds on its synced branch, not only the flows the catalog imported: the folder outline
  // the repo view lists its projects from. 400s for a repo with no git source and no reachable root path.
  tree: (id: string) => get<RepoTree>(`/api/v1/repos/${id}/tree`),
  // One file's text as the repository holds it, for the code window: refused (403) for a credential store or a file git
  // ignores, and a binary file comes back without its text.
  file: (id: string, path: string) => get<RepoFile>(`/api/v1/repos/${id}/file`, { path }),
  // Re-sync a CLI/local-path repo from its recorded root path (connected: reads the live database for the derived
  // lineage tier). Refused server-side for a git-source-managed repo, which syncs via its source instead.
  syncLocal: (id: string) => post<RepoSyncResult>(`/api/v1/repos/${id}/sync`),
  // Delete a repo and everything attributed to it (pipelines, runs, lineage, schedules), plus any managed git source
  // registered under the same name so the background sync cannot recreate it. Irreversible; returns the counts removed.
  delete: (id: string) => del<RepoDeletionResult>(`/api/v1/repos/${id}`),
};

export interface PipelineListQuery extends PageQuery {
  repoId?: string;
  kind?: string;
  active?: boolean;
  name?: string;
  /** Root folder within the repo (the first path segment, or "(root)"); narrows the list to one source. */
  project?: string;
  /** Batch (source-system grouping) label; "default" also matches flows that declare no batch. */
  batch?: string;
  /** A schedule's id; narrows the list to the flows that joined it, the members one fire runs. */
  scheduleId?: string;
}

export const pipelineApi = {
  list: (query: PipelineListQuery = {}) => get<PagedResult<PipelineSummary>>("/api/v1/pipelines", query as QueryParams),
  // The distinct projects (repo-root folders) for the list's project filter, optionally scoped to one repo.
  projects: (repoId?: string) =>
    get<string[]>("/api/v1/pipelines/projects", repoId ? { repoId } : {}),
  // The distinct batches (source-system groupings) with flow counts, optionally scoped to one repo; a flow
  // that declares no batch is coalesced into the "default" batch.
  batches: (repoId?: string) =>
    get<PipelineBatch[]>("/api/v1/pipelines/batches", repoId ? { repoId } : {}),
  getById: (id: string) => get<PipelineDetail>(`/api/v1/pipelines/${id}`),
  /** The run parameters that apply to this flow (kind + definition driven), for the dynamic trigger form. */
  parameters: (id: string) => get<FlowParameters>(`/api/v1/pipelines/${id}/parameters`),
  /** The values a parameter may take, from its document's choices or its kind's lookup; `values` are the run values the
   *  form holds (the partition, say), for a lookup that depends on them. */
  parameterValues: (id: string, name: string, body: { search?: string | null; values?: Record<string, RunValue> }) =>
    post<RunParameterValues>(`/api/v1/pipelines/${id}/parameters/${encodeURIComponent(name)}/values`, body),
  /** What a run of this flow with a form's operation, values and payload would take, and what would refuse it. */
  explain: (id: string, body: { operation?: string | null; values?: Record<string, RunValue>; payload?: Record<string, unknown> }) =>
    post<RunExplained>(`/api/v1/pipelines/${id}/parameters/explain`, body),
  columns: (id: string) => get<PipelineColumn[]>(`/api/v1/pipelines/${id}/columns`),
  files: (id: string, query: PipelineFilesQuery = {}) =>
    get<PagedResult<PipelineFile>>(`/api/v1/pipelines/${id}/files`, query as QueryParams),
  /** The size profile of this flow's file deliveries (average, median, spread, extremes), computed over its
   * whole run history: the header's "what does a delivery from here normally weigh". */
  fileStats: (id: string) => get<PipelineFileStats>(`/api/v1/pipelines/${id}/files/stats`),
  /** How long the pipeline's runs take: the typical figures, its last run and the run executing now. */
  runDurations: (id: string) => get<PipelineRunDurations>(`/api/v1/pipelines/${id}/runs/durations`),
};

export interface PipelineFilesQuery extends PageQuery {
  search?: string;
}

// ---- Schema history ------------------------------------------------------------------------------------------------

export interface SchemaChangeQuery extends PageQuery {
  repoId?: string;
  database?: string;
  /** One catalog object's changes, by its key. */
  objectKey?: string;
  changeType?: string;
  /** ISO instant; only changes observed at or after it are returned. */
  since?: string;
  search?: string;
}

/** What the source-control snapshots and the catalog's own reads found changing in the managed databases. */
export const schemaChangeApi = {
  list: (query: SchemaChangeQuery = {}) =>
    get<PagedResult<SchemaChange>>("/api/v1/schema-changes", query as QueryParams),
  databases: (query: { repoId?: string; since?: string } = {}) =>
    get<SchemaChangeDatabase[]>("/api/v1/schema-changes/databases", query as QueryParams),
  /**
   * The DDL behind one change row, at both ends of the window: the object's whole script as it stood when the
   * window opened against how it stands now. The row's id carries the object's identity, so no repository path
   * is passed from the browser; omitting `since` compares against the start of the recorded history.
   */
  compare: (id: number, query: { since?: string } = {}) =>
    get<SchemaObjectCompare>(`/api/v1/schema-changes/${id}/compare`, query as QueryParams),
  /** A column's type history, newest first: every change to its type a run reported, by the object's catalog key and
   * the column's name (every column of the object without one). */
  columns: (query: ColumnTypeHistoryQuery) =>
    get<PagedResult<ColumnTypeChange>>("/api/v1/schema-changes/columns", query as unknown as QueryParams),
};

export interface ColumnTypeHistoryQuery extends PageQuery {
  /** The object's catalog key, as its columns and lineage are keyed. */
  objectKey: string;
  column?: string;
}

// ---- Runs ----------------------------------------------------------------------------------------------------------------

export interface RunListQuery extends PageQuery {
  repoId?: string;
  pipelineId?: string;
  flowKind?: string;
  status?: string;
  success?: boolean;
  flowName?: string;
  /** Exact batch (source-system grouping) label; the board's batch dropdown supplies a real label. */
  batch?: string;
  /** Keep only the runs of this schedule's member flows (the board's schedule dropdown), by membership. */
  scheduleId?: string;
  /** Keep only this run group's members (the group view), returned in wave order. */
  groupId?: string;
  /** Keep only the run with this id (the board's search box given a run id). */
  runId?: string;
  /** Keep only each pipeline's newest run (the batch status board); status filters apply to that latest run. */
  latest?: boolean;
  /** Keep only the runs started this way (the board's "Started by" filter), by the rules each row's label follows. */
  startedBy?: RunStartedByKind;
  /** Inclusive lower bound on WrittenUtc (ISO 8601, UTC): the schedules timeline reads runs by day. */
  from?: string;
  /** Inclusive upper bound on WrittenUtc (ISO 8601, UTC): the schedules timeline reads runs by day. */
  to?: string;
  /** Carry the counts each run's result reports (`RunSummary.resultCounts`), for a kind that shows its own counts. */
  resultCounts?: boolean;
}

export interface RunScopePreviewQuery {
  repoId: string;
  flowName?: string;
  scope: RunScope;
  batch?: string;
  /** Node scope's "find all": preview with mode: manual and mode: disabled descendants included. */
  includeAll?: boolean;
}

export const runApi = {
  list: (query: RunListQuery = {}) => get<PagedResult<RunSummary>>("/api/v1/runs", query as QueryParams),
  getById: (runId: string) => get<RunDetail>(`/api/v1/runs/${runId}`),
  files: (runId: string, query: PageQuery = {}) =>
    get<PagedResult<RunFile>>(`/api/v1/runs/${runId}/files`, query as QueryParams),
  assertions: (runId: string, query: PageQuery = {}) =>
    get<PagedResult<RunAssertion>>(`/api/v1/runs/${runId}/assertions`, query as QueryParams),
  statements: (runId: string, query: PageQuery = {}) =>
    get<PagedResult<RunStatement>>(`/api/v1/runs/${runId}/statements`, query as QueryParams),
  trace: (runId: string, query: PageQuery = {}) =>
    get<PagedResult<RunTraceEntry>>(`/api/v1/runs/${runId}/trace`, query as QueryParams),
  /** The whole trace rendered as one plain-text document (the Copy-trace surface; also handy for tickets). */
  traceText: (runId: string) => getText(`/api/v1/runs/${runId}/trace/text`),
  /** The live trace as SSE: `entry` frames while the run executes, one `end` frame at its terminal status.
   * The cursors resume a dropped connection without replaying entries the caller already holds. */
  streamTrace: (
    runId: string,
    cursors: { afterEventId?: number; afterStatementId?: number },
    onFrame: (frame: SseFrame) => void,
    signal: AbortSignal,
    onOpen?: () => void,
  ) => streamSse(`/api/v1/runs/${runId}/trace/stream`, cursors, onFrame, signal, onOpen),
  surrogateKeys: (runId: string, query: PageQuery = {}) =>
    get<PagedResult<RunSurrogateKey>>(`/api/v1/runs/${runId}/surrogate-keys`, query as QueryParams),
  healthMetrics: (runId: string, query: PageQuery = {}) =>
    get<PagedResult<RunHealthCheckMetric>>(`/api/v1/runs/${runId}/health-metrics`, query as QueryParams),
  /** What the run did about each change to an existing column's type it considered, in the order it reported them. */
  typeChanges: (runId: string, query: PageQuery = {}) =>
    get<PagedResult<ColumnTypeChange>>(`/api/v1/runs/${runId}/type-changes`, query as QueryParams),
  trigger: (request: RunTriggerRequest) => post<RunTriggerAccepted>("/api/v1/runs", request),
  cancel: (runId: string) => post<RunTriggerAccepted>(`/api/v1/runs/${runId}/cancel`),
  previewScope: (query: RunScopePreviewQuery) =>
    get<RunScopePreview>("/api/v1/runs/preview", query as unknown as QueryParams),
  group: (groupId: string) => get<RunGroup>(`/api/v1/runs/groups/${groupId}`),
  /** The live run group as SSE: a `member` frame (a RunSummary) whenever a member's summary changes (status,
   * last action, rows, timing), a full snapshot on connect, one `end` frame once every member is terminal. */
  streamGroup: (groupId: string, onFrame: (frame: SseFrame) => void, signal: AbortSignal, onOpen?: () => void) =>
    streamSse(`/api/v1/runs/groups/${groupId}/stream`, undefined, onFrame, signal, onOpen),
  cancelGroup: (groupId: string) => post<RunTriggerAccepted>(`/api/v1/runs/groups/${groupId}/cancel`),
  /** What approving the rows a run's key match withheld would run, or why it cannot be approved. */
  keyMatchApproval: (runId: string) => get<KeyMatchApprovalPlan>(`/api/v1/runs/${runId}/key-match-approval`),
  /** Queues the approval: the flow run again letting through the rows shown, then the flows that follow it. */
  approveKeyMatch: (runId: string, request: KeyMatchApprovalRequest) =>
    post<KeyMatchApprovalAccepted>(`/api/v1/runs/${runId}/key-match-approval`, request),
};

// ---- Activity trace (generic operation trace: repo sync, lineage, ...) ------------------------------------------

export const activityApi = {
  /** The live trace of one operation as SSE: `entry` frames per new log line for the given (kind, subject), then a
   * single `end` frame once the newest line is terminal (or "idle" when the subject has no trace yet). The `afterId`
   * cursor resumes a dropped connection without replaying lines the caller already holds. One stream serves every
   * operation kind, so the bottom trace panel tails a sync, a lineage compute, and so on through the same call. */
  streamTrace: (
    kind: string,
    subject: string,
    cursor: { afterId?: number },
    onFrame: (frame: SseFrame) => void,
    signal: AbortSignal,
    onOpen?: () => void,
  ) => streamSse("/api/v1/activities/stream", { kind, subject, ...cursor }, onFrame, signal, onOpen),
};

// ---- Schedules ---------------------------------------------------------------------------------------------------------------

export interface ScheduleListQuery extends PageQuery {
  repoId?: string;
  pipelineId?: string;
  source?: string;
  enabled?: boolean;
  /** Free-text substring of the schedule name, matched server-side so it spans every page, not just the one shown. */
  search?: string;
}

export const scheduleApi = {
  list: (query: ScheduleListQuery = {}) => get<PagedResult<Schedule>>("/api/v1/schedules", query as QueryParams),
  getById: (id: string) => get<Schedule>(`/api/v1/schedules/${id}`),
  // The cadence plus the flows a fire runs, in wave order, from the same expander the fire uses: the pre-flight
  // run board reads this to show "what runs, in which order" before Start is pressed.
  plan: (id: string) => get<SchedulePlan>(`/api/v1/schedules/${id}/plan`),
  // The YAML that defines the cadence: the declaring flow's document, or the schedules.yaml library file.
  definition: (id: string) => get<ScheduleDefinition>(`/api/v1/schedules/${id}/definition`),
  // What every flow a fire runs is given: its operation, each parameter's value and where it comes from, its document's
  // run settings, and what would refuse its run, read as a fire applies the schedule.
  parameters: (id: string) => get<ScheduleParameters>(`/api/v1/schedules/${id}/parameters`),
  create: (request: CreateScheduleRequest) => post<ScheduleCreated>("/api/v1/schedules", request),
  // Fire the schedule now, on demand (to test it): enqueues a run of its flow without moving the next scheduled fire.
  // Fire the schedule now. Optional batches narrow the fire to members carrying those batch: tags ("run the
  // nightly, but only the small and medium tables"); repeated as ?batch=a&batch=b. An empty/omitted list runs
  // every member. A filter can only ever select a subset of the schedule's own members.
  // An optional from/to window turns the fire into a backfill: the schedule re-processes the source for that date
  // range (its integration roots re-land the slice, its silver flows re-pull from the source minimum).
  // chain=false keeps the fire to this schedule alone; the schedules chained behind it do not follow. Omitted means
  // the chain runs, matching what a clock-driven fire does.
  runNow: (
    id: string,
    batches?: string[],
    from?: string | null,
    to?: string | null,
    chain?: boolean,
  ) => {
    const params = new URLSearchParams();
    for (const b of batches ?? []) {
      params.append("batch", b);
    }
    if (from) {
      params.set("from", from);
    }
    if (to) {
      params.set("to", to);
    }
    if (chain === false) {
      params.set("chain", "false");
    }
    const query = params.toString() === "" ? "" : `?${params.toString()}`;
    return post<ScheduleRunAccepted>(`/api/v1/schedules/${id}/run${query}`);
  },
  pause: (id: string) => post<Schedule>(`/api/v1/schedules/${id}/pause`),
  resume: (id: string) => post<Schedule>(`/api/v1/schedules/${id}/resume`),
  remove: (id: string) => del<void>(`/api/v1/schedules/${id}`),
};

// ---- Nodes --------------------------------------------------------------------------------------------------------------------

export const nodeApi = {
  list: (query: PageQuery = {}) => get<PagedResult<Node>>("/api/v1/nodes", query as QueryParams),
  /** Every worker pool's desired state and resolved replica target. */
  listPools: () => get<WorkerPool[]>("/api/v1/nodes/pools"),
  /** Set a pool's always-on floor and/or bounded manual override; returns the pool's new resolved state. */
  scalePool: (request: WorkerPoolScaleRequest) => put<WorkerPool>("/api/v1/nodes/pools/scale", request),
  /** Ask a node to drain and restart; the orchestrator recreates it. */
  restart: (name: string) => post<void>(`/api/v1/nodes/${encodeURIComponent(name)}/restart`),
  /** Remove a node from the fleet registry (a dead entry); a live node re-registers on its next heartbeat. */
  delete: (name: string) => del<void>(`/api/v1/nodes/${encodeURIComponent(name)}`),
  /** Drop every offline node from the fleet registry at once; returns how many entries were removed. */
  purgeOffline: () => del<NodePurgeResult>("/api/v1/nodes/offline"),
  /** Managed workers: whether the control plane starts its own workers, and the fleet's state and recent actions. */
  managed: () => get<ManagedWorkers>("/api/v1/nodes/managed"),
};

// ---- Dispatch -----------------------------------------------------------------------------------------------------------------

export const dispatchApi = {
  /** The dispatcher's own view of the queue: every queued run with the gate holding it back, every lease, the fleet,
   *  ownership and the last housekeeping passes. */
  snapshot: () => get<DispatchSnapshot>("/api/v1/dispatch"),
};

// ---- Datasources and ad-hoc compute ---------------------------------------------------------------------------------

export interface ComputeTaskListQuery extends PageQuery {
  status?: string;
  reference?: string;
  operation?: string;
}

export const datasourceApi = {
  list: () => get<Datasource[]>("/api/v1/datasources"),
  tasks: (query: ComputeTaskListQuery = {}) =>
    get<PagedResult<ComputeTaskSummary>>("/api/v1/datasources/tasks", query as QueryParams),
  /** One task; waitMs long-polls the server (capped at 20s) so a result arrives in one round trip. */
  task: (taskId: string, waitMs?: number, signal?: AbortSignal) =>
    get<ComputeTask>(`/api/v1/datasources/tasks/${taskId}`, { waitMs }, signal),
  createTask: (request: ComputeTaskRequest) => post<ComputeTaskAccepted>("/api/v1/datasources/tasks", request),
  cancelTask: (taskId: string) => post<ComputeTaskAccepted>(`/api/v1/datasources/tasks/${taskId}/cancel`),
};

/**
 * Runs one compute task end to end: enqueue, then long-poll until it reaches a terminal state. Resolves with
 * the terminal task (the caller inspects status/result/error); rejects only on transport/auth errors or when
 * the signal aborts. The abort signal also best-effort cancels the server-side task so an abandoned browse
 * never keeps a worker busy.
 */
export async function executeComputeTask(request: ComputeTaskRequest, signal?: AbortSignal): Promise<ComputeTask> {
  const accepted = await datasourceApi.createTask(request);
  return awaitComputeTask(accepted.taskId, signal);
}

/**
 * Long-polls a queued compute task until it reaches a terminal state, and resolves with it. Rejects only on a
 * transport or auth error, or when the signal aborts; an abort also best-effort cancels the server-side task, so
 * work nobody is waiting for never keeps a worker busy. Every way the GUI waits on a compute task waits here.
 */
export async function awaitComputeTask(taskId: string, signal?: AbortSignal): Promise<ComputeTask> {
  try {
    for (;;) {
      const task = await datasourceApi.task(taskId, 10_000, signal);
      if (task.status === "succeeded" || task.status === "failed" || task.status === "cancelled" || task.status === "skipped") {
        return task;
      }
    }
  } catch (error) {
    if (error instanceof DOMException && error.name === "AbortError") {
      // The caller walked away (unmounted, changed scope): stop the server-side work too, best-effort.
      datasourceApi.cancelTask(taskId).catch(() => undefined);
    }

    throw error;
  }
}

// ---- DataOps ad-hoc queries ---------------------------------------------------------------------------------------

export const dataOpsApi = {
  /** Validates a SELECT and mints a short-lived, single-use token; runs nothing. */
  prepare: (request: PrepareQueryRequest) => post<PreparedQuery>("/api/v1/dataops/queries/prepare", request),
  /** Redeems a plan token, queuing the compute task the prepared SQL runs as. */
  run: (planId: string) => post<ComputeTaskAccepted>(`/api/v1/dataops/queries/${planId}/run`),
};

/**
 * Runs one ad-hoc SELECT end to end: prepare (mints the token), run (redeems it and enqueues the compute
 * task), then long-poll until the task reaches a terminal state: the same three-call sequence
 * prepare_query/run_query/task-polling perform over MCP, so a GUI "Run" click is exactly that sequence, not a
 * second execution path. There is no one-step variant: a plan is redeemed as-is, so the caller always shows the
 * prepared SQL (identical to what it sent, since the control plane echoes back what it parsed) before redeeming.
 * PrepareQueryRequest.reference may be omitted, in which case the control plane infers the datasource from the
 * tables the query reads and rejects the prepare with a 422 when it cannot tell; the resolved datasource comes
 * back on the task's sourceRef.
 */
export async function executeQueryRun(request: PrepareQueryRequest, signal?: AbortSignal): Promise<ComputeTask> {
  const prepared = await dataOpsApi.prepare(request);
  const accepted = await dataOpsApi.run(prepared.planId);
  return awaitComputeTask(accepted.taskId, signal);
}

// ---- Reports (flowType: rpt) --------------------------------------------------------------------------------------

/** The values a person set for one run of a report's query, by parameter name; null or "" is a cleared parameter. */
export type ReportValues = Record<string, string | null>;

export const reportsApi = {
  /** The estate's reports, by batch and title. */
  list: (repoId?: string) => get<ReportSummary[]>("/api/v1/reports", { repoId }),
  /** One report as its page reads it: its parameters and its queries, with how each answer is shown. */
  get: (reportId: string) => get<Report>(`/api/v1/reports/${reportId}`),
  /** Queues one query of the report. The statement is the report's own; the request gives only values. */
  run: (reportId: string, query: string, values: ReportValues) =>
    post<ReportRunAccepted>(`/api/v1/reports/${reportId}/queries/${encodeURIComponent(query)}/run`, { values }),
};

/** One query of a report, run: what it was bound with and the terminal compute task that holds its answer. */
export interface ReportQueryRun {
  accepted: ReportRunAccepted;
  task: ComputeTask;
}

/**
 * Runs one query of a report end to end: queue it, then wait for the worker to answer (awaitComputeTask, so the
 * signal cancels the server-side query too). The answer is the task's result, a RunQueryResult, when it succeeded.
 */
export async function executeReportQuery(
  reportId: string, query: string, values: ReportValues, signal?: AbortSignal,
): Promise<ReportQueryRun> {
  const accepted = await reportsApi.run(reportId, query, values);
  return { accepted, task: await awaitComputeTask(accepted.taskId, signal) };
}

// ---- Repo sources -------------------------------------------------------------------------------------------------------------

export const repoSourceApi = {
  list: (query: PageQuery = {}) => get<PagedResult<RepoSource>>("/api/v1/repos/sources", query as QueryParams),
  register: (request: RegisterRepoSourceRequest) => post<RepoSourceRegistered>("/api/v1/repos/sources", request),
  syncNow: (id: string) => post<RepoSource>(`/api/v1/repos/sources/${id}/sync`),
  // An administrator's: whether the source syncs on its own, or only when a trigger request or a sync-now asks.
  setAutoSync: (id: string, autoSync: boolean) => put<RepoSource>(`/api/v1/repos/sources/${id}/auto-sync`, { autoSync }),
  // Preview-first scan: list a repo's flows without importing (nothing reaches the catalog until a sync).
  discover: (request: DiscoverRepoRequest) => post<DiscoveredFlow[]>("/api/v1/repos/discover", request),
  // Remove a source-only registration (one registered but not yet synced, so no repo exists to delete through).
  // Once a sync has produced the repo, deleting the repo removes the source instead.
  remove: (id: string) => del<void>(`/api/v1/repos/sources/${id}`),
  // Propose files to the source's repository as a pull request: the control plane pushes a branch with the source's own
  // credential and opens the pull request against the tracked branch. Nothing reaches the catalog until it merges and syncs.
  propose: (id: string, request: ProposeFilesRequest) =>
    post<ProposalCreated>(`/api/v1/repos/sources/${id}/proposals`, request),
  // The git credentials this control plane supplies to a source naming none (its GitHub App, its token); never a secret.
  credentials: () => get<GitCredentialsStatus>("/api/v1/repos/credentials"),
  // Asks GitHub, as the host's App, for its name, owner and installations: proof its ID and key belong together.
  checkGitHubApp: () => post<GitHubAppCheck>("/api/v1/repos/credentials/github-app/check"),
  // Reads a remote's branch tip with the credential a source naming this reference would use, through the sync's path.
  checkAccess: (request: CheckRepoAccessRequest) => post<RepoAccess>("/api/v1/repos/check", request),
};

// ---- Flow kinds ---------------------------------------------------------------------------------------------------------------

export const kindApi = {
  /** The flow kinds a host's modules register, each with the operations its runs perform. SQLFlow's own kinds are not listed. */
  list: () => get<FlowKindDescriptor[]>("/api/v1/kinds"),
};

// ---- Source discovery (JSON/XML flatten formula) -------------------------------------------------------------------------------

export const sourceApi = {
  /** Scan a JSON/XML file or folder, report its path structure, and generate the ingestion (flatten) YAML. */
  discover: (request: SourceDiscoverRequest) => post<SourceDiscoverResult>("/api/v1/sources/discover", request),
};

// ---- Lineage -------------------------------------------------------------------------------------------------------------------

/** The catalog-browse filters. Names compare without regard to case; `databaseUnknown` and `schemaUnknown` select the
 * objects whose database or schema a sync could not work out, and exclude naming one at the same time. */
export interface CatalogBrowseQuery {
  serverRef?: string;
  database?: string;
  databaseUnknown?: boolean;
  schema?: string;
  schemaUnknown?: boolean;
}

export interface LineageObjectQuery extends PageQuery, CatalogBrowseQuery {
  name?: string;
  kind?: string;
}

export interface FlowDependencyQuery extends PageQuery {
  /** Keep only the dependency edges touching this flow, in either direction (its "waits for" and "unblocks"). */
  pipelineId?: string;
}

export interface LineageEdgeQuery extends PageQuery {
  pipelineId?: string;
  objectKey?: string;
  relation?: string;
  tier?: string;
}

export const lineageApi = {
  // The whole (server, database, schema) hierarchy with object counts in one response, for tree skeletons.
  schemas: (query: Omit<CatalogBrowseQuery, "schema" | "schemaUnknown"> = {}) =>
    get<LineageSchema[]>("/api/v1/lineage/schemas", query as QueryParams),
  // The same hierarchy broken down by object kind (Tables/Views/Procedures/...), also unpaged and bounded.
  schemaKinds: (query: CatalogBrowseQuery = {}) =>
    get<SchemaKindCount[]>("/api/v1/lineage/schemas/kinds", query as QueryParams),
  // Every file endpoint decomposed to its canonical parent (origin/container/folder/leaf), for the source
  // tree. Unpaged and bounded: file nodes are the distinct declared locations, not physical blobs.
  fileTree: () => get<FileNode[]>("/api/v1/lineage/file-tree"),
  // A file's or a dataset's provenance: the pipelines that produce it and consume it, with where consumers land data.
  fileFlows: (key: string) => get<FileFlows>("/api/v1/lineage/file-flows", { key }),
  // Every dataset of an external system the flows read or write (system > namespace > group > dataset), for the
  // Datasets branch. Unpaged and bounded: dataset nodes are the declared types and collections, not their data.
  datasets: (query: { system?: string; search?: string } = {}) =>
    get<DatasetNode[]>("/api/v1/lineage/datasets", query as QueryParams),
  objects: (query: LineageObjectQuery = {}) =>
    get<PagedResult<LineageObject>>("/api/v1/lineage/objects", query as QueryParams),
  objectDetail: (key: string) => get<LineageObjectDetail>("/api/v1/lineage/objects/detail", { key }),
  // Everything known about one object in a single payload: identity, columns, and its lineage edges.
  dossier: (key: string) => get<ObjectDossier>("/api/v1/lineage/objects/dossier", { key }),
  // The code behind a node: an object's SQL or a flow's YAML; view "object" resolves a flow key to the SQL of
  // the database object it executes (an sp flow's procedure) instead of its YAML.
  script: (key: string, view?: "object") =>
    get<NodeScript>("/api/v1/lineage/script", view === undefined ? { key } : { key, view }),
  objectColumns: (key: string, query: PageQuery = {}) =>
    get<PagedResult<LineageObjectColumn>>("/api/v1/lineage/objects/columns", { key, ...query } as QueryParams),
  objectRepos: (key: string) => get<ObjectRepo[]>("/api/v1/lineage/objects/repos", { key }),
  // Who consumes the warehouse: the reports, workbooks, and applications declared in a subscribers.yaml.
  subscribers: (query: { type?: string; search?: string } = {}) =>
    get<Subscriber[]>("/api/v1/lineage/subscribers", query as QueryParams),
  // What one subscriber consumes: its queries, and every object those queries read.
  subscriberDossier: (key: string) =>
    get<SubscriberDossier>("/api/v1/lineage/subscribers/dossier", { key }),
  filePipelines: (file: string) => get<FilePipelineMatch[]>("/api/v1/lineage/file-pipelines", { file }),
  edges: (repoId: string, query: LineageEdgeQuery = {}) =>
    get<PagedResult<LineageEdge>>(`/api/v1/repos/${repoId}/lineage/edges`, query as QueryParams),
  waves: (repoId: string) => get<Wave[]>(`/api/v1/repos/${repoId}/waves`),
  dependencies: (repoId: string, query: FlowDependencyQuery = {}) =>
    get<PagedResult<FlowDependency>>(`/api/v1/repos/${repoId}/dependencies`, query as QueryParams),
  // Every selectable (repo, project) pair the lineage graph can be scoped to, for the searchable scope picker.
  projects: () => get<LineageProject[]>("/api/v1/lineage/projects"),
  // A project's cross-repo downstream lineage closure. `expand` re-seeds the walk from frontier nodes (an object
  // key or a pipeline id) and is sent as repeated query params, which the single-value query builder cannot do, so
  // it is folded into the path here; the rest ride the normal query object.
  // `described` asks for the described lineage as well (what lineage descriptions say of steps other systems run);
  // it is left out of the request when off, so the graph asked for is the one the estate computed.
  projectGraph: (params: { repoId?: string; project?: string; depth?: number; expand?: string[]; described?: boolean }) => {
    const expand = params.expand ?? [];
    const suffix = expand.length > 0
      ? `?${expand.map((token) => `expand=${encodeURIComponent(token)}`).join("&")}`
      : "";
    return get<ProjectGraph>(
      `/api/v1/lineage/project-graph${suffix}`,
      {
        repoId: params.repoId, project: params.project, depth: params.depth,
        described: params.described === true ? "true" : undefined,
      } as QueryParams,
    );
  },
};

// ---- Search --------------------------------------------------------------------------------------------------------------------

export const searchApi = {
  all: (q: string) => get<AllSearchResult>("/api/v1/search/all", { q }),
  objects: (name: string, query: PageQuery = {}) =>
    get<PagedResult<ObjectHit>>("/api/v1/search/objects", { name, ...query } as QueryParams),
  columns: (name: string, query: PageQuery = {}) =>
    get<PagedResult<ColumnHit>>("/api/v1/search/columns", { name, ...query } as QueryParams),
  definitions: (q: string, query: PageQuery = {}) =>
    get<PagedResult<DefinitionHit>>("/api/v1/search/definitions", { q, ...query } as QueryParams),
  files: (name: string, query: PageQuery = {}) =>
    get<PagedResult<FileHit>>("/api/v1/search/files", { name, ...query } as QueryParams),
  flows: (q: string, query: PageQuery = {}) =>
    get<PagedResult<FlowHit>>("/api/v1/search/flows", { q, ...query } as QueryParams),
  flowColumns: (name: string, query: PageQuery = {}) =>
    get<PagedResult<FlowColumnHit>>("/api/v1/search/flow-columns", { name, ...query } as QueryParams),
  statements: (q: string, query: PageQuery = {}) =>
    get<PagedResult<StatementHit>>("/api/v1/search/statements", { q, ...query } as QueryParams),
  subscribers: (q: string, query: PageQuery = {}) =>
    get<PagedResult<SubscriberHit>>("/api/v1/search/subscribers", { q, ...query } as QueryParams),
  // A category a control plane module contributes, paged; the combined search previews it under the same key.
  category: (key: string, q: string, query: PageQuery = {}) =>
    get<PagedResult<SearchHit>>(`/api/v1/search/categories/${encodeURIComponent(key)}`, { q, ...query } as QueryParams),
};

// ---- Users ---------------------------------------------------------------------------------------------------------------------

export interface UserListQuery extends PageQuery {
  username?: string;
  role?: string;
  provider?: string;
  active?: boolean;
}

export const userApi = {
  list: (query: UserListQuery = {}) => get<PagedResult<User>>("/api/v1/users", query as QueryParams),
  getById: (id: string) => get<User>(`/api/v1/users/${id}`),
  create: (request: CreateUserRequest) => post<User>("/api/v1/users", request),
  updateProfile: (id: string, request: UpdateUserProfileRequest) =>
    post<User>(`/api/v1/users/${id}/profile`, request),
  remove: (id: string) => del<void>(`/api/v1/users/${id}`),
  setRole: (id: string, role: string) => post<User>(`/api/v1/users/${id}/role`, { role }),
  activate: (id: string) => post<User>(`/api/v1/users/${id}/activate`),
  deactivate: (id: string) => post<User>(`/api/v1/users/${id}/deactivate`),
  setPassword: (id: string, password: string) => post<User>(`/api/v1/users/${id}/password`, { password }),
  roles: () => get<Role[]>("/api/v1/roles"),
};

// ---- Access audit (admin scope: who signed in, from where, and who changed whose access) -------------------------------

export interface AccessAuditQuery extends PageQuery {
  /** Events at or after this instant (ISO). */
  from?: string;
  /** Events before this instant (ISO). */
  to?: string;
  actor?: string;
  subject?: string;
  action?: string;
  outcome?: string;
  /** Text anywhere in the action, actor, subject, method, address, user agent or detail. */
  q?: string;
}

export const accessAuditApi = {
  /** One page of events, newest first. */
  list: (query: AccessAuditQuery = {}) => get<PagedResult<AccessAuditEvent>>("/api/v1/access-audit", query as QueryParams),
};

// ---- AI contexts (admin scope: what the assistant may use, and the approval that lets it) ---------------------------

export const aiContextApi = {
  /** Every AI context a file proposes and where it stands, and whether earlier GUI content waits to be exported. */
  list: () => get<AiContextList>("/api/v1/powerai/ai-contexts"),
  /** One context in full: both versions, what approving the proposed one would change, and its problems. */
  get: (name: string) => get<AiContextDetail>(`/api/v1/powerai/ai-contexts/${encodeURIComponent(name)}`),
  /** The context's file as text: as the last sync read it, and as it was approved. */
  yaml: (name: string) => get<AiContextYaml>(`/api/v1/powerai/ai-contexts/${encodeURIComponent(name)}/yaml`),
  /** Approves the version reviewed, which must still be the one the file proposes; 409 when it is not, or when the
   * version has problems. */
  approve: (name: string, version: string) =>
    post<AiContextDetail>(`/api/v1/powerai/ai-contexts/${encodeURIComponent(name)}/approve`, { version }),
  /** Stops serving the context at once; its file stays, and approving it again serves it again. */
  revoke: (name: string) => post<AiContextDetail>(`/api/v1/powerai/ai-contexts/${encodeURIComponent(name)}/revoke`, {}),
  /** What an admin typed in the GUI before contexts were files, as one context file to review and commit; 404 when
   * there is none. */
  earlierContent: () => getText("/api/v1/powerai/ai-contexts/earlier-content"),
};

// ---- Semantic layer (the served schema and its business context, read-only) ---------------------------------------

export interface SemanticObjectQuery extends PageQuery, Omit<CatalogBrowseQuery, "serverRef"> {
  name?: string;
  inLayer?: boolean;
}

export interface SemanticExampleQuery extends PageQuery {
  search?: string;
}

export const semanticLayerApi = {
  /** The saved answers (the layer's example queries), newest first, narrowed to those whose question or query
   * contains every search word. */
  examples: (query: SemanticExampleQuery = {}) =>
    get<PagedResult<SemanticExampleAdmin>>("/api/v1/powerai/semantic-layer/examples", query as QueryParams),
  /** Removes a saved answer a person confirmed or a report gave: later questions stop finding it and it can no longer
   * be auto-run. 409 for one an AI context gives, which is removed from its file instead. */
  deleteExample: (id: number) => del<void>(`/api/v1/powerai/semantic-layer/examples/${id}`),
  /** The layer as an assistant reads it (read scope): the approved contexts, their instructions, where the tables
   * live, servable measures. */
  overview: () => get<SemanticOverview>("/api/v1/semantic-layer"),
  /** Coverage per (database, schema), for the explorer's tree skeleton. */
  schemas: () => get<SemanticSchemaCoverage[]>("/api/v1/powerai/semantic-layer/schemas"),
  /** Objects with catalogued columns and their coverage, filterable, paged. */
  objects: ({ inLayer, ...query }: SemanticObjectQuery = {}) =>
    get<PagedResult<SemanticObjectCoverage>>("/api/v1/powerai/semantic-layer/objects", {
      ...query,
      inLayer: inLayer === true ? "true" : undefined,
    } as QueryParams),
  /** Everything the page shows for one object. */
  object: (key: string) => get<SemanticObjectAdmin>("/api/v1/powerai/semantic-layer/objects/detail", { key }),
  /** Whether business questions can be generated on this deployment, and the report size limits. */
  reportCapabilities: () => get<SemanticReportCapabilities>("/api/v1/powerai/semantic-layer/reports/capabilities"),
  /** Removes one business question from a report visual; a visual left with none gets fresh ones at the next sync
   * while its subscriber's library asks for generation. */
  deleteReportQuestion: (id: number) => del<void>(`/api/v1/powerai/semantic-layer/reports/questions/${id}`),
  /** The Power BI subscribers the repositories declare, with whether each asks for generated questions. */
  reportSubscribers: () => get<SemanticReportSubscriber[]>("/api/v1/powerai/semantic-layer/reports/subscribers"),
  /** The Power BI reports the layer holds, uploads first. */
  reports: () => get<SemanticReportSpec[]>("/api/v1/powerai/semantic-layer/reports"),
  report: (id: number) => get<SemanticReportSpecDetail>(`/api/v1/powerai/semantic-layer/reports/${id}`),
};

// ---- PowerAI confirmed examples (the learning loop's write half) ---------------------------------------------------

export const questionExampleApi = {
  /** Records what a person decided about an answer, storing the question/query pair as a confirmed example on
   * "accepted" and "corrected". Answers 501 when retrieval is not enabled on the deployment, which is the
   * signal to hide the affordance rather than an error worth toasting. */
  confirm: (request: ConfirmQuestionRequest) =>
    post<ConfirmedQuestion>("/api/v1/powerai/questions/confirm", request),
};

// ---- Personal access tokens (self-service: the caller's own tokens) ----------------------------------------------

// ---- External triggers (admin) and their requests ----------------------------------------------------------------

export const externalTriggerApi = {
  list: () => get<ExternalTrigger[]>("/api/v1/external-triggers"),
  setup: () => get<ExternalTriggerSetup>("/api/v1/external-triggers/setup"),
  create: (request: ExternalTriggerWriteRequest) => post<ExternalTriggerWritten>("/api/v1/external-triggers", request),
  update: (id: string, request: ExternalTriggerWriteRequest) => put<ExternalTriggerWritten>(`/api/v1/external-triggers/${id}`, request),
  enable: (id: string) => post<ExternalTrigger>(`/api/v1/external-triggers/${id}/enable`),
  disable: (id: string) => post<ExternalTrigger>(`/api/v1/external-triggers/${id}/disable`),
  // A key trigger's new key, shown once; the old key stops working at once.
  rotateKey: (id: string, expiresInDays: number | null) =>
    post<ExternalTriggerWritten>(`/api/v1/external-triggers/${id}/key`, { expiresInDays }),
  remove: (id: string) => del<void>(`/api/v1/external-triggers/${id}`),
};

export const triggerRequestApi = {
  list: (query: TriggerRequestQuery = {}) => get<PagedResult<TriggerRequest>>("/api/v1/trigger-requests", query as QueryParams),
  // The request as Markdown: what a GitHub job writes to its summary.
  summary: (id: string) => getText(`/api/v1/trigger-requests/${id}/summary`),
  cancel: (id: string) => post<TriggerRequest>(`/api/v1/trigger-requests/${id}/cancel`),
};

export const tokenApi = {
  list: () => get<AccessToken[]>("/api/v1/me/tokens"),
  create: (request: CreateAccessTokenRequest) => post<CreatedAccessToken>("/api/v1/me/tokens", request),
  revoke: (id: string) => del<void>(`/api/v1/me/tokens/${id}`),
};

// ---- Notifications (self-service: the caller's own subscriptions and deliveries) ---------------------------------

export const notificationApi = {
  options: () => get<MyNotificationOptions>("/api/v1/me/notifications/options"),
  listSubscriptions: () => get<NotificationSubscription[]>("/api/v1/me/notifications/subscriptions"),
  createSubscription: (request: CreateNotificationSubscriptionRequest) =>
    post<NotificationSubscription>("/api/v1/me/notifications/subscriptions", request),
  updateSubscription: (id: string, request: UpdateNotificationSubscriptionRequest) =>
    put<NotificationSubscription>(`/api/v1/me/notifications/subscriptions/${id}`, request),
  deleteSubscription: (id: string) => del<void>(`/api/v1/me/notifications/subscriptions/${id}`),
  testSubscription: (id: string) =>
    post<NotificationQueuedDelivery>(`/api/v1/me/notifications/subscriptions/${id}/test`),
  listDeliveries: (take = 50) => get<NotificationDelivery[]>("/api/v1/me/notifications/deliveries", { take }),
  // Estate digests are not per-user: one record of what the estate did in each window, readable by anyone.
  listDigests: (take = 50) => get<NotificationDigestSummary[]>("/api/v1/notifications/digests", { take }),
  getDigest: (id: string) => get<NotificationDigest>(`/api/v1/notifications/digests/${id}`),
  generateDigest: (request: GenerateNotificationDigestRequest) =>
    post<NotificationDigest>("/api/v1/notifications/digests", request),
  sendDigest: (id: string, request: SendNotificationDigestRequest) =>
    post<NotificationQueuedDelivery>(`/api/v1/notifications/digests/${id}/send`, request),
};

// ---- Maintenance (run-trace storage retention) ------------------------------------------------------------------

// ---- Chat assistant (per-user conversations, streamed answers) ---------------------------------------------------

export const chatApi = {
  capabilities: () => get<ChatCapabilities>("/api/v1/chat/capabilities"),
  listConversations: () => get<ChatConversation[]>("/api/v1/chat/conversations"),
  renameConversation: (id: string, title: string) =>
    put<ChatConversation>(`/api/v1/chat/conversations/${id}`, { title }),
  deleteConversation: (id: string) => del<void>(`/api/v1/chat/conversations/${id}`),
  /** Deletes every conversation of the signed-in user and returns how much was removed. */
  deleteAllConversations: () => del<ChatConversationsPurged>("/api/v1/chat/conversations"),
  messages: (id: string) => get<ChatMessage[]>(`/api/v1/chat/conversations/${id}/messages`),
  /** A diagram the assistant drew in one of the signed-in user's conversations, by the id its answer's `diagram` block names. */
  diagram: (diagramId: string) => get<ChatDiagram>(`/api/v1/chat/diagrams/${encodeURIComponent(diagramId)}`),
  /** One question, answered as SSE: a `conversation` frame, then `tool`/`delta` frames, then `done` (or `error`). */
  ask: (request: ChatAskRequest, onFrame: (frame: SseFrame) => void, signal: AbortSignal, onOpen?: () => void) =>
    streamSse("/api/v1/chat/ask", undefined, onFrame, signal, onOpen, { method: "POST", body: request }),
  /** Sends a voice recording (as recorded by MediaRecorder) and returns its transcription. */
  transcribe: (audio: Blob, fileName: string, signal?: AbortSignal) =>
    postBinary<ChatTranscription>("/api/v1/chat/transcribe", audio, audio.type || "audio/webm", { fileName }, signal),
};

export const maintenanceApi = {
  /** What the database holds, area by area, with each area's verdict, size, retention and latest cleanup. */
  storage: () => get<StorageReport>("/api/v1/maintenance/storage"),
  /** An area's cleanups, newest first. */
  cleanups: (areaId: string, take = 50) =>
    get<StorageCleanup[]>(`/api/v1/maintenance/areas/${encodeURIComponent(areaId)}/cleanups`, { take }),
  /** What a cleanup keeping `days` would remove now; changes nothing. */
  preview: (areaId: string, days: number) =>
    post<StorageCleanupPreview>(`/api/v1/maintenance/areas/${encodeURIComponent(areaId)}/preview`, { days } satisfies StorageDays),
  /** Sets how many days an area's data stays, or null for no limit (admin). */
  setRetention: (areaId: string, days: number | null) =>
    put<StorageRetention>(`/api/v1/maintenance/areas/${encodeURIComponent(areaId)}/retention`, { days } satisfies StorageDays),
  /** Starts a cleanup keeping `days` (admin); answers its open entry, which closes when the cleanup ends. */
  cleanUp: (areaId: string, days: number) =>
    post<StorageCleanup>(`/api/v1/maintenance/areas/${encodeURIComponent(areaId)}/cleanup`, { days } satisfies StorageDays),
};
