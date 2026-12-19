import { useState } from "react";
import { Link as RouterLink, useNavigate, useParams, useSearchParams } from "react-router-dom";
import { useMutation, useQuery } from "@tanstack/react-query";
import { ChartColumn, CircleAlert, HeartPulse, ListChecks, Loader2, Network, Play } from "lucide-react";
import { toast } from "sonner";
import { Badge } from "@/components/ui/badge";
import { Button } from "@/components/ui/button";
import { Card } from "@/components/ui/card";
import { Input } from "@/components/ui/input";
import { Skeleton } from "@/components/ui/skeleton";
import { Tabs, TabsContent, TabsList, TabsTrigger } from "@/components/ui/tabs";
import { Tooltip, TooltipContent, TooltipTrigger } from "@/components/ui/tooltip";
import { isApiError } from "../../api/client";
import { pipelineApi, runApi, scheduleApi } from "../../api/endpoints";
import { useAuth } from "../../auth/AuthContext";
import type { PipelineColumn, PipelineFile, RunSummary, Schedule } from "../../api/types";
import { CodeView } from "../../components/CodeView";
import { ConnectionRef } from "../../components/ConnectionRef";
import { CorrelationError } from "../../components/CorrelationError";
import { DataTable } from "../../components/DataTable";
import { DetailHeaderCard } from "../../components/DetailHeaderCard";
import { IdChip } from "../../components/IdChip";
import { DetailPair } from "../../components/DetailPair";
import { EmptyState } from "../../components/EmptyState";
import { FlowKindTile } from "../../components/FlowKindBadge";
import { Mono } from "../../components/Mono";
import { Page } from "../../components/Page";
import { PagedTable, type Column } from "../../components/PagedTable";
import { RelativeTime } from "../../components/RelativeTime";
import { RunDuration } from "../../components/RunDuration";
import { ActiveBadge, RunStatusBadge, ScheduleStateBadge } from "../../components/StatusBadge";
import { TruncatedText } from "../../components/TruncatedText";
import { useTabFlowKind, useTabTitle } from "../../layout/workbench/TabsContext";
import { describedStepFacts, embeddedHealthCheckName } from "../../lib/definition";
import { formatBytes, formatDurationSeconds } from "../../lib/time";
import { flowKindIdentity, flowKindToneClasses } from "../../modules/flowKinds";
import { isLineageDescription } from "../../modules/lineageDescriptionKind";
import { isReport, reportPath } from "../../modules/reportKind";
import { kindContribution } from "../../modules/registry";
import { projectOf } from "../repos/project";
import { withKindCounts } from "../runs/runCountColumns";
import { TriggerRunDialog } from "../runs/TriggerRunDialog";
import { PipelineTypeChangeAttention } from "../runs/TypeChanges";
import { succeededWithWarnings, warningsLabel } from "../runs/typeChangeOutcome";
import { hasCensus } from "../../lib/lsp/sqlflowLsp";
import {
  DESCRIPTION_HIDDEN_FACTS, DESCRIPTION_HIDDEN_TABS, REPORT_HIDDEN_FACTS, REPORT_HIDDEN_TABS, orderPipelineTabs,
} from "./pipelineTabs";

/** Definition JSON arrives as one compact string; pretty-print it, falling back to the raw text if malformed. */
function prettyJson(raw: string): string {
  try {
    return JSON.stringify(JSON.parse(raw), null, 2);
  } catch {
    return raw;
  }
}

function scheduleTrigger(row: Schedule): string {
  if (row.cron !== null) {
    return row.cron;
  }

  return row.intervalSeconds !== null ? `every ${row.intervalSeconds}s` : "-";
}

const numeric = (value: number | null | undefined) => (
  <span className="font-mono tabular-nums">{value ?? "-"}</span>
);

const runColumns: Column<RunSummary>[] = [
  { id: "status", header: "Status", render: (row) => <RunStatusBadge status={row.status} warningCount={row.warningCount} /> },
  {
    id: "enqueued",
    header: "Enqueued",
    render: (row) => <RelativeTime value={row.enqueuedUtc ?? row.writtenUtc} />,
  },
  {
    id: "duration",
    header: "Duration",
    render: (row) => (
      <RunDuration
        durationSeconds={row.durationSeconds}
        startUtc={row.startUtc}
        endUtc={row.endUtc}
        enqueuedUtc={row.enqueuedUtc}
      />
    ),
  },
  { id: "rowsLoaded", header: "Rows loaded", align: "right", render: (row) => numeric(row.rowsLoaded) },
  { id: "rowsInserted", header: "Inserted", align: "right", render: (row) => numeric(row.rowsInserted) },
  { id: "rowsUpdated", header: "Updated", align: "right", render: (row) => numeric(row.rowsUpdated) },
  { id: "rowsDeleted", header: "Deleted", align: "right", render: (row) => numeric(row.rowsDeleted) },
  {
    id: "fileCount",
    header: "Files",
    align: "right",
    render: (row) => numeric(row.fileCount > 0 ? row.fileCount : null),
  },
  {
    id: "commit",
    header: "Commit",
    render: (row) => <Mono>{row.commitSha?.slice(0, 10) ?? "-"}</Mono>,
  },
];

/** The run columns that count rows and files, which a kind that counts something else replaces with its own. */
const RUN_COUNT_COLUMNS: readonly string[] = ["rowsLoaded", "rowsInserted", "rowsUpdated", "rowsDeleted", "fileCount"];

const transformColumns: Column<PipelineColumn>[] = [
  {
    id: "kind",
    header: "Kind",
    render: (row) => (
      <Badge
        variant="outline"
        className={row.kind === "declared" ? "border-primary/50 text-primary" : undefined}
      >
        {row.kind}
      </Badge>
    ),
  },
  { id: "ordinal", header: "#", align: "right", render: (row) => numeric(row.ordinal) },
  { id: "column", header: "Column", render: (row) => <Mono>{row.columnName}</Mono> },
  { id: "source", header: "Source column", render: (row) => <Mono>{row.sourceColumn ?? "-"}</Mono> },
  { id: "type", header: "Data type", render: (row) => <Mono>{row.dataType ?? "-"}</Mono> },
  {
    id: "expression",
    header: "Expression",
    render: (row) => <TruncatedText text={row.expression} mono maxWidth={420} />,
  },
  {
    id: "flags",
    header: "Flags",
    render: (row) => (
      <span className="inline-flex flex-wrap items-center gap-1">
        {row.converted && <Badge variant="outline" className="border-success/50 text-success">typed</Badge>}
        {row.isVirtual && <Badge variant="outline">virtual</Badge>}
        {row.excludeFromView && <Badge variant="outline" className="border-warning/50 text-warning">excluded</Badge>}
      </span>
    ),
  },
];

/** The pre-ingestion transform columns of a pipeline: the declared (YAML) and detected (latest run) view
 * projection, fetched whole (a view's column count is bounded by the table it projects). */
function TransformsTab({ pipelineId }: { pipelineId: string }) {
  const columnsQuery = useQuery({
    queryKey: ["pipelines", "columns", pipelineId],
    queryFn: () => pipelineApi.columns(pipelineId),
  });

  if (columnsQuery.isError) {
    return isApiError(columnsQuery.error)
      ? <CorrelationError error={columnsQuery.error} />
      : <p className="text-[13px] text-destructive">{String(columnsQuery.error)}</p>;
  }

  const rows = columnsQuery.data;
  if (rows === undefined) {
    return <Skeleton className="h-60 w-full rounded-lg" data-testid="pipeline-transforms-loading" />;
  }

  if (rows.length === 0) {
    return (
      <Card className="gap-0 rounded-lg p-0">
        <EmptyState
          title="No transformations yet"
          description="Nothing is declared in this pipeline's YAML, and no run has detected any yet."
          data-testid="pipeline-transforms-empty"
        />
      </Card>
    );
  }

  return (
    <DataTable
      columns={transformColumns}
      rows={rows}
      rowKey={(row) => `${row.kind}-${row.ordinal}`}
      emptyMessage="No transformations yet."
      data-testid="pipeline-transforms"
    />
  );
}

const fileColumns: Column<PipelineFile>[] = [
  {
    id: "name",
    header: "Name",
    render: (row) => (
      <span className="inline-flex min-w-0 items-center gap-2">
        <Tooltip delayDuration={400}>
          <TooltipTrigger asChild>
            <span className="inline-block max-w-[360px] truncate align-bottom font-mono text-[12px]">
              {row.name}
            </span>
          </TooltipTrigger>
          <TooltipContent side="top" align="start" className="max-w-lg break-all">
            {row.path ?? row.name}
          </TooltipContent>
        </Tooltip>
        {row.lastRun && <Badge variant="outline" className="border-primary/50 text-primary">last run</Badge>}
      </span>
    ),
  },
  { id: "modified", header: "Modified", render: (row) => <RelativeTime value={row.modified} /> },
  {
    id: "rows",
    header: "Rows",
    align: "right",
    render: (row) => numeric(row.rows > 0 ? row.rows : null),
  },
  {
    id: "size",
    header: "Size",
    align: "right",
    render: (row) => <span className="font-mono tabular-nums">{formatBytes(row.sizeBytes)}</span>,
  },
  { id: "lastProcessed", header: "Last processed", render: (row) => <RelativeTime value={row.lastProcessedUtc} /> },
];

/** Every file this pipeline has processed across its run history, newest-modified first and searchable. Files
 * touched by the pipeline's most recent file-bearing run carry a "last run" badge, so the last run's inputs stand
 * out from everything ever seen. The universe is recorded run history, not a live listing of the source. */
function FilesTab({ pipelineId }: { pipelineId: string }) {
  const [search, setSearch] = useState("");
  return (
    <div className="flex flex-col gap-3">
      <Input
        placeholder="Search files by name or path"
        aria-label="Search files"
        value={search}
        onChange={(event) => setSearch(event.target.value)}
        data-testid="pipeline-files-search"
        className="h-8 max-w-sm"
      />
      <PagedTable
        queryKey={["pipelines", "files", pipelineId, search]}
        fetchPage={(page, pageSize) =>
          pipelineApi.files(pipelineId, { search: search.trim() || undefined, page, pageSize })}
        columns={fileColumns}
        rowKey={(row) => `${row.path ?? ""}|${row.name}`}
        emptyMessage="This pipeline has processed no files yet."
        data-testid="pipeline-files-table"
      />
    </div>
  );
}

/**
 * The header's file-size profile: the average size of the files this flow delivers, over its whole recorded run
 * history, with the rest of the profile (count, total, median, spread, extremes, and the newest files' window) in
 * the tooltip. It answers "what does a delivery from here normally weigh" at a glance, so an operator can tell an
 * ordinary load from an outsized or suspiciously thin one without opening the Files tab. A flow that has processed
 * no files (a stored procedure, an export with no recorded output) shows a dash.
 */
function AvgFileSize({ pipelineId }: { pipelineId: string }) {
  const statsQuery = useQuery({
    queryKey: ["pipelines", "file-stats", pipelineId],
    queryFn: () => pipelineApi.fileStats(pipelineId),
    enabled: pipelineId !== "",
  });

  if (statsQuery.isError) {
    return <>-</>;
  }

  const stats = statsQuery.data;
  if (stats === undefined) {
    return <Skeleton className="h-4 w-20" />;
  }

  if (stats.fileCount === 0) {
    return <>-</>;
  }

  return (
    <Tooltip>
      <TooltipTrigger asChild>
        <span className="font-mono tabular-nums" data-testid="pipeline-avg-file-size">
          {formatBytes(stats.avgBytes)}
        </span>
      </TooltipTrigger>
      <TooltipContent className="max-w-sm">
        <div className="flex flex-col gap-0.5">
          <span>{`${stats.fileCount.toLocaleString()} file(s), ${formatBytes(stats.totalBytes)} in total`}</span>
          <span>{`Median ${formatBytes(stats.medianBytes)}, spread ±${formatBytes(stats.stdDevBytes)}`}</span>
          <span>{`Smallest ${formatBytes(stats.minBytes)}, largest ${formatBytes(stats.maxBytes)}`}</span>
          {stats.recent !== null && (
            <span>{`Newest ${stats.recent.fileCount} average ${formatBytes(stats.recent.avgBytes)}`}</span>
          )}
          <span>{`${stats.avgRows.toLocaleString()} row(s) per file on average`}</span>
        </div>
      </TooltipContent>
    </Tooltip>
  );
}

/**
 * The header's run-time facts: how long the last run took (or, while one executes, how long it has run, counting up),
 * and how long a run usually takes, the median of the newest successful runs, with the rest of the profile (average,
 * fastest, slowest, how many runs) in the hover. Together they answer "is this run slow" at a glance: a run going on
 * three times its usual is visible without opening the run history. A failed run says when it failed, not how long the
 * work takes, so the usual figure reads successful runs only.
 */
function RunTimes({ pipelineId }: { pipelineId: string }) {
  const durationsQuery = useQuery({
    queryKey: ["pipelines", "run-durations", pipelineId],
    queryFn: () => pipelineApi.runDurations(pipelineId),
    enabled: pipelineId !== "",
    refetchInterval: 15000,
  });

  const profile = durationsQuery.data;
  if (durationsQuery.isError) {
    return (
      <>
        <DetailPair label="Last run">-</DetailPair>
        <DetailPair label="Usually takes">-</DetailPair>
      </>
    );
  }

  if (profile === undefined) {
    return (
      <>
        <DetailPair label="Last run"><Skeleton className="h-4 w-16" /></DetailPair>
        <DetailPair label="Usually takes"><Skeleton className="h-4 w-16" /></DetailPair>
      </>
    );
  }

  // The run executing now takes the place of the last finished one: how long it has run is the live question.
  const current = profile.running ?? profile.last;
  const usual = profile.medianSeconds;

  return (
    <>
      <DetailPair label={profile.running !== null ? "Running for" : "Last run"}>
        {current === null
          ? <span className="text-muted-foreground">-</span>
          : (
            <span className="inline-flex items-baseline gap-1.5">
              <RunDuration
                durationSeconds={current.durationSeconds}
                startUtc={current.startUtc}
                endUtc={current.endUtc}
                testId="pipeline-last-run-duration"
              />
              {current.status !== "succeeded" && current.status !== "running" && (
                <span className="text-[11px] text-muted-foreground">{current.status}</span>
              )}
              {/* A run that succeeded with warnings is still succeeded: the count, in the warning tone with its glyph,
                  says something in it needs an operator. */}
              {succeededWithWarnings(current.status, current.warningCount) && (
                <span className="inline-flex items-center gap-1 text-[11px] text-warning" data-testid="pipeline-last-run-warnings">
                  <CircleAlert className="size-3.5 shrink-0" />
                  {warningsLabel(current.warningCount)}
                </span>
              )}
            </span>
          )}
      </DetailPair>
      <DetailPair label="Usually takes">
        {usual === null
          ? (
            <Tooltip>
              <TooltipTrigger asChild>
                <span className="cursor-help text-muted-foreground" data-testid="pipeline-usual-run">-</span>
              </TooltipTrigger>
              <TooltipContent>No successful run has been timed yet.</TooltipContent>
            </Tooltip>
          )
          : (
            <Tooltip>
              <TooltipTrigger asChild>
                <span className="font-mono tabular-nums" data-testid="pipeline-usual-run">{formatDurationSeconds(usual)}</span>
              </TooltipTrigger>
              <TooltipContent className="max-w-sm">
                <div className="flex flex-col gap-0.5">
                  <span>{`The median of the last ${profile.runs} successful run${profile.runs === 1 ? "" : "s"}.`}</span>
                  {profile.averageSeconds !== null && <span>{`Average ${formatDurationSeconds(profile.averageSeconds)}`}</span>}
                  {profile.fastestSeconds !== null && profile.slowestSeconds !== null && (
                    <span>{`Fastest ${formatDurationSeconds(profile.fastestSeconds)}, slowest ${formatDurationSeconds(profile.slowestSeconds)}`}</span>
                  )}
                </div>
              </TooltipContent>
            </Tooltip>
          )}
      </DetailPair>
    </>
  );
}

/** The page's own tabs, in the order they stand when a flow kind asks for none. */
const BUILT_IN_TABS: readonly { value: string; label: string; testId: string }[] = [
  { value: "yaml", label: "YAML", testId: "pipeline-tab-yaml" },
  { value: "transforms", label: "Transforms", testId: "pipeline-tab-transforms" },
  { value: "runs", label: "Runs", testId: "pipeline-tab-runs" },
  { value: "files", label: "Files", testId: "pipeline-tab-files" },
  { value: "schedules", label: "Schedules", testId: "pipeline-tab-schedules" },
  { value: "definition", label: "Definition", testId: "pipeline-tab-definition" },
];

const scheduleColumns: Column<Schedule>[] = [
  { id: "trigger", header: "Trigger", render: (row) => <Mono>{scheduleTrigger(row)}</Mono> },
  { id: "timezone", header: "Timezone", render: (row) => row.timezone },
  {
    id: "state",
    header: "State",
    render: (row) => (
      <span className="inline-flex items-center gap-1">
        <ScheduleStateBadge enabled={row.enabled} paused={row.paused} />
        {row.catchup && <Badge variant="outline">catchup</Badge>}
      </span>
    ),
  },
  { id: "source", header: "Source", render: (row) => <Badge variant="outline">{row.source}</Badge> },
  { id: "nextFire", header: "Next fire", render: (row) => <RelativeTime value={row.nextFireUtc} /> },
  { id: "lastFire", header: "Last fire", render: (row) => <RelativeTime value={row.lastFireUtc} /> },
];

/** One pipeline: its definition facts, the YAML and parsed definition, its run history, and its schedules. */
export default function PipelineDetailPage() {
  const { pipelineId = "" } = useParams();
  const navigate = useNavigate();
  const { hasScope } = useAuth();
  // Starting a run of any sort takes the operate scope; a viewer reads the pipeline without the buttons that start one.
  const canOperate = hasScope("operate");
  const [triggerOpen, setTriggerOpen] = useState(false);
  // The open tab lives in the URL (?tab=), so a link can land on a tab and the workbench tab reopens where it was left.
  const [searchParams, setSearchParams] = useSearchParams();

  const detailQuery = useQuery({
    queryKey: ["pipelines", "detail", pipelineId],
    queryFn: () => pipelineApi.getById(pipelineId),
    enabled: pipelineId !== "",
  });

  // The workbench tab reads the pipeline's name once it is known, instead of the generic route title, and wears the
  // icon of its kind.
  useTabTitle(detailQuery.data?.name);
  useTabFlowKind(detailQuery.data?.kind);

  // The one-click on-demand executions next to the general trigger dialog: "Run assertions" (ingestion flows;
  // evaluates the flow's declared assertions, manual-mode ones included, against the current target and loads
  // nothing) and "Run health check" (hc flows, or an ing flow's embedded healthCheck: block via its derived
  // flow name; a plain single-flow run, which is also the only way a mode: manual check executes). The new
  // execution is a new run; the button navigates there.
  const triggerFlow = useMutation({
    mutationFn: (parameters: { assertionsOnly?: boolean; flowName?: string }) => {
      const d = detailQuery.data;
      if (!d) {
        throw new Error("The pipeline has not loaded yet.");
      }

      return runApi.trigger({
        repoId: d.repoId,
        flowName: parameters.flowName ?? d.name,
        scope: "flow",
        assertionsOnly: parameters.assertionsOnly,
      });
    },
    onSuccess: (accepted, parameters) => {
      toast.success(parameters.assertionsOnly ? "Assertion run enqueued." : "Health check enqueued.");
      if (accepted.runId) {
        navigate(`/runs/${accepted.runId}`);
      }
    },
    onError: (error) => {
      toast.error(isApiError(error) ? error.detail ?? error.title : String(error));
    },
  });

  if (detailQuery.isError) {
    return isApiError(detailQuery.error)
      ? <CorrelationError error={detailQuery.error} />
      : <p className="text-[13px] text-destructive">{String(detailQuery.error)}</p>;
  }

  const detail = detailQuery.data;
  if (detail === undefined) {
    return (
      <Page data-testid="page-pipeline-detail">
        <Card className="gap-0 rounded-lg p-4">
          <div className="flex flex-col gap-2">
            <Skeleton className="h-7 w-80" />
            <Skeleton className="h-4 w-[70%]" />
            <Skeleton className="h-4 w-1/2" />
          </div>
        </Card>
        <Skeleton className="h-80 w-full rounded-lg" />
      </Page>
    );
  }

  // An ing document's embedded healthCheck: block derives a sibling hc pipeline; the button triggers it by name.
  const embeddedCheck = detail.kind === "ing" ? embeddedHealthCheckName(detail.definitionJson) : null;

  // What a GUI module adds for this pipeline's kind: tabs of its own ahead of the built-in ones, the tab a pipeline of
  // the kind opens on, the built-in tabs that say nothing about it, and extra run columns.
  const kind = kindContribution(detail.kind);
  // What kind of flow this is leads the header: its glyph, its name under the pipeline's, and the card's top edge in its
  // colour, so two flows of different kinds open side by side never read as the same page.
  const identity = flowKindIdentity(detail.kind);
  // A lineage description is a document and nothing that runs: the tabs and facts of a run say nothing of it, and the
  // step it describes (who runs it, where, who to ask) is what its header says in their place.
  const described = isLineageDescription(detail.kind);
  const step = described ? describedStepFacts(detail.definitionJson) : null;
  // A report is a document too: its queries are run from the report's own page, which this page links to, and
  // nothing here runs it as a flow.
  const report = isReport(detail.kind);
  // Either way the page is a document's, not a flow's: nothing to trigger, no run times, no mode to speak of.
  const documentOnly = described || report;
  const shows = (builtInTab: string) => !(kind?.hiddenPipelineTabs ?? []).includes(builtInTab)
    && !(described && DESCRIPTION_HIDDEN_TABS.includes(builtInTab))
    && !(report && REPORT_HIDDEN_TABS.includes(builtInTab));
  const showsFact = (builtInFact: string) => !(kind?.hiddenPipelineFacts ?? []).includes(builtInFact)
    && !(described && DESCRIPTION_HIDDEN_FACTS.includes(builtInFact))
    && !(report && REPORT_HIDDEN_FACTS.includes(builtInFact));
  // The kind's own tabs, then the built-in ones it shows, in the order the kind asks for.
  const tabs = orderPipelineTabs([
    ...(kind?.pipelineTabs ?? []).map((contributed) => ({ value: contributed.value, label: contributed.label, testId: contributed.testId })),
    ...BUILT_IN_TABS.filter((tab) => shows(tab.value)),
  ], kind?.pipelineTabOrder);
  const tabValues = tabs.map((tab) => tab.value);
  const defaultTab = kind?.defaultPipelineTab !== undefined && tabValues.includes(kind.defaultPipelineTab)
    ? kind.defaultPipelineTab
    : tabValues[0] ?? "yaml";
  const requestedTab = searchParams.get("tab");
  const activeTab = requestedTab !== null && tabValues.includes(requestedTab) ? requestedTab : defaultTab;
  const selectTab = (value: string) => setSearchParams((current) => {
    const next = new URLSearchParams(current);
    next.set("tab", value);
    return next;
  }, { replace: true });

  // Which one-click action is in flight, so only the clicked button wears the spinner.
  const pendingAssertions = triggerFlow.isPending && triggerFlow.variables?.assertionsOnly === true;
  const pendingEmbedded = triggerFlow.isPending && triggerFlow.variables?.flowName !== undefined;
  const pendingHealthCheck = triggerFlow.isPending && !pendingAssertions && !pendingEmbedded;

  return (
    <Page data-testid="page-pipeline-detail">
      <DetailHeaderCard
        title={detail.name}
        leading={<FlowKindTile kind={detail.kind} testId="pipeline-kind" />}
        subtitle={<span data-testid="pipeline-kind-label">{documentOnly ? identity.label : `${identity.label} flow`}</span>}
        edgeClassName={flowKindToneClasses(identity.tone).edge}
        badges={(
          <>
            <ActiveBadge active={detail.active} />
            {detail.executionMode === "manual" && (
              <Tooltip>
                <TooltipTrigger asChild>
                  <span>
                    <Badge
                      variant="secondary"
                      className="bg-warning/15 text-warning"
                      data-testid="pipeline-manual-mode"
                    >
                      manual
                    </Badge>
                  </span>
                </TooltipTrigger>
                <TooltipContent className="max-w-sm">
                  mode: manual - excluded from schedules and batch/node group runs; executes only when
                  triggered directly.
                </TooltipContent>
              </Tooltip>
            )}
            {described && (
              <Tooltip>
                <TooltipTrigger asChild>
                  <span>
                    <Badge variant="outline" data-testid="pipeline-never-run">never run here</Badge>
                  </span>
                </TooltipTrigger>
                <TooltipContent className="max-w-sm">
                  A lineage description says what a step another system runs reads and writes. It is read for
                  lineage only: nothing here runs, schedules or triggers it, and it is in no wave.
                </TooltipContent>
              </Tooltip>
            )}
            {report && (
              <Tooltip>
                <TooltipTrigger asChild>
                  <span>
                    <Badge variant="outline" data-testid="pipeline-never-run">run from its page</Badge>
                  </span>
                </TooltipTrigger>
                <TooltipContent className="max-w-sm">
                  A report is a set of read-only queries a person runs from the report's own page. Nothing here
                  runs, schedules or triggers it as a flow, and it is in no wave.
                </TooltipContent>
              </Tooltip>
            )}
            {!documentOnly && detail.executionMode === "disabled" && (
              <Tooltip>
                <TooltipTrigger asChild>
                  <span>
                    <Badge
                      variant="secondary"
                      className="bg-destructive/15 text-destructive"
                      data-testid="pipeline-disabled-mode"
                    >
                      disabled
                    </Badge>
                  </span>
                </TooltipTrigger>
                <TooltipContent className="max-w-sm">
                  mode: disabled - deactivated: never part of schedules or batch/node group runs (unless the
                  group opts into &quot;find all&quot;); still runnable by a direct trigger.
                </TooltipContent>
              </Tooltip>
            )}
          </>
        )}
        actions={(
          <>
            {/* A report moves no data, so the lineage graph holds nothing of it to show. */}
            {!report && (
              <Button variant="outline" size="sm" asChild data-testid="pipeline-view-lineage">
                <RouterLink
                  // A description is in the graph only with the described lineage on, so its link turns it on.
                  to={`/lineage?repoId=${encodeURIComponent(detail.repoId)}&focus=${encodeURIComponent(pipelineId)}${described ? "&described=on" : ""}`}
                >
                  <Network />
                  View in lineage
                </RouterLink>
              </Button>
            )}
            {canOperate && detail.kind === "ing" && (
              <Tooltip>
                <TooltipTrigger asChild>
                  <span>
                    <Button
                      variant="outline"
                      size="sm"
                      onClick={() => triggerFlow.mutate({ assertionsOnly: true })}
                      disabled={triggerFlow.isPending || !detail.active}
                      data-testid="pipeline-run-assertions"
                    >
                      {pendingAssertions ? <Loader2 className="animate-spin" /> : <ListChecks />}
                      Run assertions
                    </Button>
                  </span>
                </TooltipTrigger>
                <TooltipContent className="max-w-sm">
                  Evaluate the flow's declared assertions (mode: manual ones included) against the current
                  target; nothing is loaded.
                </TooltipContent>
              </Tooltip>
            )}
            {canOperate && detail.kind === "hc" && (
              <Tooltip>
                <TooltipTrigger asChild>
                  <span>
                    <Button
                      variant="outline"
                      size="sm"
                      onClick={() => triggerFlow.mutate({})}
                      disabled={triggerFlow.isPending || !detail.active}
                      data-testid="pipeline-run-health-check"
                    >
                      {pendingHealthCheck ? <Loader2 className="animate-spin" /> : <HeartPulse />}
                      Run health check
                    </Button>
                  </span>
                </TooltipTrigger>
                <TooltipContent className="max-w-sm">
                  Run this health check now. A mode: manual health check executes only from here or a direct
                  trigger.
                </TooltipContent>
              </Tooltip>
            )}
            {canOperate && embeddedCheck !== null && (
              <Tooltip>
                <TooltipTrigger asChild>
                  <span>
                    <Button
                      variant="outline"
                      size="sm"
                      onClick={() => triggerFlow.mutate({ flowName: embeddedCheck })}
                      disabled={triggerFlow.isPending || !detail.active}
                      data-testid="pipeline-run-embedded-health-check"
                    >
                      {pendingEmbedded ? <Loader2 className="animate-spin" /> : <HeartPulse />}
                      Run health check
                    </Button>
                  </span>
                </TooltipTrigger>
                <TooltipContent className="max-w-sm">
                  {`Run this flow's embedded health check ('${embeddedCheck}') against the target now. `
                    + "Embedded checks default to mode: manual, so this button (or a direct trigger) is how "
                    + "they execute."}
                </TooltipContent>
              </Tooltip>
            )}
            {/* A lineage description is a step another system runs, and a report's queries run from its own page:
                there is nothing here to trigger. A report's page is one click away instead. */}
            {canOperate && !documentOnly && (
              <Button size="sm" onClick={() => setTriggerOpen(true)} data-testid="open-trigger-run">
                <Play />
                Trigger run
              </Button>
            )}
            {report && (
              <Button size="sm" asChild data-testid="pipeline-open-report">
                <RouterLink to={reportPath(pipelineId)}>
                  <ChartColumn />
                  Open report
                </RouterLink>
              </Button>
            )}
          </>
        )}
        meta={(
          <>
            <IdChip
              label="repo"
              value={detail.repoId}
              to={`/repos/${detail.repoId}`}
              testId="pipeline-repo-link"
              copyTestId="copy-pipeline-repo"
            />
            <IdChip
              label="hash"
              value={detail.contentHash}
              display={detail.contentHash.slice(0, 10)}
              testId="pipeline-content-hash"
              copyTestId="copy-pipeline-hash"
            />
          </>
        )}
      >
        {/* The repo chip above is the way to the repository; the project is the folder of it the flow sits in. */}
        <DetailPair label="Project"><span data-testid="pipeline-project">{projectOf(detail.relativePath)}</span></DetailPair>
        {showsFact("batch") && <DetailPair label="Batch">{detail.batch ?? "-"}</DetailPair>}
        {showsFact("wave") && <DetailPair label="Wave">{detail.wave === -1 ? "-" : String(detail.wave)}</DetailPair>}
        {showsFact("sourceServer") && (
          <DetailPair label="Source server"><ConnectionRef value={detail.sourceServer} copyTestId="copy-pipeline-source" /></DetailPair>
        )}
        {showsFact("targetServer") && (
          <DetailPair label="Target server"><ConnectionRef value={detail.targetServer} copyTestId="copy-pipeline-target" /></DetailPair>
        )}
        {step !== null && (
          <>
            {step.system !== null && <DetailPair label="System"><span data-testid="pipeline-described-system">{step.system}</span></DetailPair>}
            {step.unit !== null && (
              <DetailPair label="Step">
                <TruncatedText text={step.unit} maxWidth={320} />
              </DetailPair>
            )}
            {step.owner !== null && <DetailPair label="Owner">{step.owner}</DetailPair>}
            <DetailPair label="Connects">
              <span data-testid="pipeline-described-connects">
                {`${step.reads} read, ${step.writes} written`}{step.mappedColumns > 0 ? `, ${step.mappedColumns} mapped column${step.mappedColumns === 1 ? "" : "s"}` : ""}
              </span>
            </DetailPair>
          </>
        )}
        {kind?.pipelineFacts?.(detail)}
        <DetailPair label="Path">
          <TruncatedText text={detail.relativePath} mono maxWidth={240} copy copyTestId="copy-pipeline-path" />
        </DetailPair>
        {!documentOnly && <RunTimes pipelineId={pipelineId} />}
        {shows("files") && <DetailPair label="Avg file size"><AvgFileSize pipelineId={pipelineId} /></DetailPair>}
        <DetailPair label="First seen"><RelativeTime value={detail.firstSeenUtc} absolute /></DetailPair>
        <DetailPair label="Last seen"><RelativeTime value={detail.lastSeenUtc} absolute /></DetailPair>
      </DetailHeaderCard>

      {/* The column type changes the latest run left for an operator, above everything else on the page; nothing shows
          while the latest run left none. */}
      {!documentOnly && <PipelineTypeChangeAttention pipelineId={pipelineId} />}

      <Tabs value={activeTab} onValueChange={selectTab}>
        <TabsList data-testid="pipeline-tabs">
          {tabs.map((tab) => (
            <TabsTrigger key={tab.value} value={tab.value} data-testid={tab.testId}>
              {tab.label}
            </TabsTrigger>
          ))}
        </TabsList>

        {(kind?.pipelineTabs ?? []).map((contributed) => (
          <TabsContent key={contributed.value} value={contributed.value}>
            {contributed.render(detail)}
          </TabsContent>
        ))}
        <TabsContent value="yaml">
          {/* Flow-YAML intelligence knows SQLFlow's own kinds; a module kind's document is not one of them. */}
          <CodeView value={detail.yaml} language="yaml" height={560} lsp={kind === undefined || hasCensus({ flowType: detail.kind })} data-testid="pipeline-yaml" />
        </TabsContent>
        <TabsContent value="transforms">
          <TransformsTab pipelineId={pipelineId} />
        </TabsContent>
        <TabsContent value="runs">
          <PagedTable
            queryKey={["runs", "by-pipeline", pipelineId]}
            fetchPage={(page, pageSize) => runApi.list({
              pipelineId,
              page,
              pageSize,
              resultCounts: kind?.runCountColumns !== undefined || undefined,
            })}
            columns={[...withKindCounts(runColumns, RUN_COUNT_COLUMNS, kind?.runCountColumns), ...(kind?.runColumns ?? [])]}
            rowKey={(row) => row.runId}
            onRowClick={(row) => navigate(`/runs/${row.runId}`)}
            pollMs={5000}
            emptyMessage="This pipeline has not run yet."
          />
        </TabsContent>
        <TabsContent value="files">
          <FilesTab pipelineId={pipelineId} />
        </TabsContent>
        <TabsContent value="schedules">
          <PagedTable
            queryKey={["schedules", "by-pipeline", pipelineId]}
            fetchPage={(page, pageSize) => scheduleApi.list({ pipelineId, page, pageSize })}
            columns={scheduleColumns}
            rowKey={(row) => row.id}
            emptyMessage="This pipeline has no schedules."
          />
        </TabsContent>
        <TabsContent value="definition">
          <CodeView
            value={prettyJson(detail.definitionJson)}
            language="json"
            height={560}
            data-testid="pipeline-definition"
          />
        </TabsContent>
      </Tabs>

      {triggerOpen && (
        <TriggerRunDialog
          open
          onClose={() => setTriggerOpen(false)}
          repoId={detail.repoId}
          flowName={detail.name}
          flowId={detail.id}
          flowKind={detail.kind}
        />
      )}
    </Page>
  );
}
