import { type MouseEvent, useEffect, useMemo, useState } from "react";
import { Link as RouterLink, useNavigate } from "react-router-dom";
import { useMutation, useQuery, useQueryClient } from "@tanstack/react-query";
import { format, formatDistanceToNow } from "date-fns";
import { toast } from "sonner";
import { ChartGantt, CirclePlay, FileCode2, Link2, Loader2, Pause, Play, Plus, SlidersHorizontal, Trash2, X } from "lucide-react";
import { Badge } from "@/components/ui/badge";
import { Button } from "@/components/ui/button";
import { Input } from "@/components/ui/input";
import { Label } from "@/components/ui/label";
import { RadioGroup, RadioGroupItem } from "@/components/ui/radio-group";
import { Sheet, SheetContent, SheetDescription, SheetFooter, SheetHeader, SheetTitle } from "@/components/ui/sheet";
import { Switch } from "@/components/ui/switch";
import { Tooltip, TooltipContent, TooltipTrigger } from "@/components/ui/tooltip";
import { cn } from "@/lib/utils";
import { parseUtc } from "../../lib/time";
import { isApiError } from "../../api/client";
import { pipelineApi, repoApi, scheduleApi } from "../../api/endpoints";
import { useAuth } from "../../auth/AuthContext";
import type { RunGroupCounts, RunStatus, Schedule } from "../../api/types";
import { ComboBoxField } from "../../components/ComboBoxField";
import { ConfirmDialog } from "../../components/ConfirmDialog";
import { CorrelationError } from "../../components/CorrelationError";
import { ExplainTip } from "../../components/ExplainTip";
import { FilterBar } from "../../components/FilterBar";
import { Mono } from "../../components/Mono";
import { Page } from "../../components/Page";
import { PageHeader } from "../../components/PageHeader";
import { PagedTable, type Column } from "../../components/PagedTable";
import { RunDuration } from "../../components/RunDuration";
import { SearchInput } from "../../components/SearchInput";
import { IconBadge, RunStatusBadge, rollupStatus, ScheduleStateBadge } from "../../components/StatusBadge";
import { readLocalStorageState, useLocalStorageState } from "../../hooks/useLocalStorageState";
import { cronSummary, intervalSummary, shortZone } from "./cadence";
import { RunScheduleDialog } from "./RunScheduleDialog";
import { ScheduleDefinitionSheet } from "./ScheduleDefinitionSheet";
import { scheduleValueAssignments } from "./scheduleValues";
import { ScheduleValuesSheet } from "./ScheduleValuesSheet";

/** The toast line for a failed mutation (DESIGN.md 8.1): the API's own message when it is one. */
function errorMessage(error: unknown): string {
  return isApiError(error) ? error.detail ?? error.title : String(error);
}

/** The states the last fire's members ended in, as the list the group rollup reads: presence is all it needs, so one
 * entry per non-zero state is enough to get the same worst-wins headline a run group shows. */
function presentStatuses(counts: RunGroupCounts): RunStatus[] {
  const pairs: [RunStatus, number][] = [
    ["failed", counts.failed],
    ["running", counts.running],
    ["queued", counts.queued],
    ["succeeded", counts.succeeded],
    ["cancelled", counts.cancelled],
    ["skipped", counts.skipped],
  ];
  return pairs.filter(([, n]) => n > 0).map(([status]) => status);
}

/** How the last fire ended, in words, for the hover: every non-zero state of the set it ran. */
function describeLastFire(counts: RunGroupCounts): string {
  const parts = [
    counts.succeeded > 0 ? `${counts.succeeded} succeeded` : null,
    counts.failed > 0 ? `${counts.failed} failed` : null,
    counts.cancelled > 0 ? `${counts.cancelled} cancelled` : null,
    counts.skipped > 0 ? `${counts.skipped} skipped` : null,
    counts.running > 0 ? `${counts.running} running` : null,
    counts.queued > 0 ? `${counts.queued} queued` : null,
  ].filter((part): part is string => part !== null);
  return `Last fire ran ${counts.total} ${counts.total === 1 ? "flow" : "flows"}: ${parts.join(", ")}.`;
}

/** A fire time for the list face. Seconds are dropped here: they distinguish a run's phases, never two fires of
 * a schedule that ticks on a cron minute, and the two instant columns must read the same. Full precision stays
 * one hover away in {@link instantDetail}. */
function firedAt(utc: string): string {
  return format(parseUtc(utc), "MMM d, HH:mm");
}

/** The same instant in full for the hover: exact local time to the second, how long away it is, and the UTC it
 * is stored as. This is what the shared RelativeTime puts in its own tooltip; this page spells it out because
 * its two instant cells wrap it in more than a bare timestamp. */
function instantDetail(utc: string): string {
  const date = parseUtc(utc);
  const iso = date.toISOString().replace("T", " ").replace(/\.\d+Z$/, " UTC");
  return `${format(date, "MMM d, HH:mm:ss")} · ${formatDistanceToNow(date, { addSuffix: true })} · ${iso}`;
}

/**
 * What a schedule runs its flows with, as one mark: tinted when the schedule gives an operation or values, quiet when its
 * flows run with their own defaults. The values are on hover, where they can be copied, and a click opens what each flow
 * is given, read as a fire applies the schedule. A mark rather than the values themselves, because a schedule giving a
 * list widened the whole table past its panel.
 */
function RunsWithCell({ schedule, onOpen }: { schedule: Schedule; onOpen: () => void }) {
  const parts = [
    ...(schedule.operation !== null ? [`operation ${schedule.operation}`] : []),
    ...scheduleValueAssignments(schedule.values),
  ];
  const given = parts.length > 0;
  return (
    <ExplainTip
      title={given ? "Runs with" : "Runs with defaults"}
      text={given
        ? parts.join("\n")
        : "The schedule gives no operation and no values: each flow runs with its own defaults. Click for what each is given."}
      testId="schedule-runs-with"
      side="bottom"
    >
      <Button
        variant="ghost"
        size="icon-xs"
        aria-label={given ? `Runs with ${parts.join(", ")}` : "Runs with defaults"}
        className={given ? "text-primary hover:text-primary" : "text-muted-foreground"}
        onClick={(event) => {
          event.stopPropagation();
          onOpen();
        }}
        data-testid="schedule-runs-with"
      >
        <SlidersHorizontal />
      </Button>
    </ExplainTip>
  );
}

/** The schedules a chained schedule fires behind, as one phrase ("a" or "a, b"); null for a clock-driven schedule. */
function parentsOf(schedule: Schedule): string | null {
  const parents = schedule.afterSchedules ?? [];
  return parents.length === 0 ? null : parents.join(", ");
}

/**
 * When a schedule runs, in one cell. The cadence reads in words; the exact expression, the zone it is
 * evaluated in, and whether missed occurrences are backfilled live in the hover, because they answer a
 * question an operator asks about ONE schedule and never about the whole list at once. The zone in particular
 * was its own column that repeated the same value down every row, and printed a meaningless value on chained
 * links: a schedule with no cron of its own is never evaluated against a clock, so it has no zone to speak of.
 */
function TriggerCell({ schedule }: { schedule: Schedule }) {
  // A chained link has no cadence by design. Naming what fires it is the whole answer to "why does this run when
  // nobody asked"; a bare dash reads as a broken schedule.
  const parents = parentsOf(schedule);
  if (schedule.cron === null && schedule.intervalSeconds === null && parents !== null) {
    return (
      <Tooltip>
        <TooltipTrigger asChild>
          <span className="inline-flex min-w-0 items-center gap-1" data-testid="schedule-chained-after">
            <Link2 className="size-3.5 shrink-0 text-muted-foreground" aria-hidden />
            <span className="text-muted-foreground">after</span>
            <Mono>{parents}</Mono>
          </span>
        </TooltipTrigger>
        <TooltipContent className="max-w-xs">
          Chained, not clocked: no cron and no timezone of its own. It fires once each time {parents} has fired and
          finished, whether that fire came from a clock or from someone pressing Run now.
        </TooltipContent>
      </Tooltip>
    );
  }

  const summary = schedule.cron !== null
    ? cronSummary(schedule.cron)
    : schedule.intervalSeconds !== null ? intervalSummary(schedule.intervalSeconds) : null;

  if (schedule.cron === null && schedule.intervalSeconds === null) {
    return <span className="text-muted-foreground">-</span>;
  }

  // An interval fires every N seconds from the last fire, so no timezone applies to it. Only a cron is
  // evaluated against a wall clock, and only then is the zone worth showing.
  const zone = schedule.cron !== null ? shortZone(schedule.timezone) : null;
  const exact = schedule.cron !== null ? `cron: ${schedule.cron}` : `every ${schedule.intervalSeconds}s`;

  return (
    <Tooltip>
      <TooltipTrigger asChild>
        <span className="inline-flex items-baseline gap-1.5">
          {/* An unrecognised expression shows itself rather than a guess at what it means. */}
          {summary === null ? <Mono>{exact}</Mono> : <span>{summary}</span>}
          {zone !== null && <span className="text-[11px] text-muted-foreground">{zone}</span>}
        </span>
      </TooltipTrigger>
      <TooltipContent className="max-w-xs">
        <span className="font-mono">{exact}</span>
        {schedule.cron !== null && <> evaluated in {schedule.timezone}.</>}
        {schedule.catchup
          ? " Missed occurrences are backfilled, one per scheduler tick."
          : " Missed occurrences are skipped, not backfilled."}
      </TooltipContent>
    </Tooltip>
  );
}

/** The create-schedule form as a right-side sheet (DESIGN.md 7.4); the old dialog's testid stays on the
 * sheet content so e2e keeps passing. */
function CreateScheduleSheet({ onClose }: { onClose: () => void }) {
  const queryClient = useQueryClient();
  const [repoId, setRepoId] = useState<string | null>(null);
  // Membership is the only selector: a schedule runs the flows that joined it, in lineage wave order.
  const [members, setMembers] = useState<string[]>([]);
  const [name, setName] = useState("");
  const [triggerKind, setTriggerKind] = useState<"cron" | "interval">("cron");
  const [cron, setCron] = useState("");
  const [intervalText, setIntervalText] = useState("");
  const [timezone, setTimezone] = useState("UTC");
  const [enabled, setEnabled] = useState(true);
  const [catchup, setCatchup] = useState(false);

  const repos = useQuery({
    queryKey: ["repos", "all-for-schedule"],
    queryFn: () => repoApi.list({ page: 1, pageSize: 200 }),
  });
  const pipelines = useQuery({
    queryKey: ["pipelines", "for-schedule", repoId],
    queryFn: () => pipelineApi.list({ repoId: repoId!, active: true, page: 1, pageSize: 200 }),
    enabled: repoId !== null,
  });

  const create = useMutation({
    mutationFn: scheduleApi.create,
    onSuccess: (_created, request) => {
      toast.success(`Schedule "${request.name ?? request.members[0]}" created`);
      void queryClient.invalidateQueries({ queryKey: ["schedules"] });
      onClose();
    },
    onError: (error) => toast.error(errorMessage(error)),
  });

  const repoOptions = useMemo(() => repos.data?.items ?? [], [repos.data]);
  const flowOptions = useMemo(() => pipelines.data?.items.map((p) => p.name) ?? [], [pipelines.data]);

  const intervalValid = /^\d+$/.test(intervalText.trim()) && Number.parseInt(intervalText.trim(), 10) > 0;
  const triggerValid = triggerKind === "cron" ? cron.trim() !== "" : intervalValid;
  const canSubmit = repoId !== null && members.length > 0 && triggerValid && !create.isPending;

  const submit = () => {
    create.mutate({
      repoId: repoId!,
      members,
      // Blank falls back to the first member's flow name, matching how an unnamed inline block is named after its flow.
      name: name.trim() === "" ? null : name.trim(),
      cron: triggerKind === "cron" ? cron.trim() : null,
      intervalSeconds: triggerKind === "interval" ? Number.parseInt(intervalText.trim(), 10) : null,
      timezone: timezone.trim() === "" ? "UTC" : timezone.trim(),
      enabled,
      catchup,
    });
  };

  return (
    <Sheet
      open
      onOpenChange={(next) => {
        if (!next && !create.isPending) {
          onClose();
        }
      }}
    >
      <SheetContent className="w-full gap-0 sm:max-w-xl" data-testid="create-schedule-dialog">
        <SheetHeader className="border-b">
          <SheetTitle>Create schedule</SheetTitle>
          <SheetDescription>
            Flows join by name; one fire runs the whole member set as a wave-ordered group.
          </SheetDescription>
        </SheetHeader>

        <div className="flex flex-1 flex-col gap-4 overflow-y-auto p-4">
          {create.isError && (
            isApiError(create.error)
              ? <CorrelationError error={create.error} />
              : <p className="text-[13px] text-destructive">{String(create.error)}</p>
          )}

          <ComboBoxField
            label="Repo"
            options={repoOptions}
            optionValue={(repo) => repo.id}
            optionLabel={(repo) => repo.name}
            value={repoId}
            onChange={(value) => {
              setRepoId(value);
              setMembers([]);
            }}
            loading={repos.isLoading}
            placeholder={repos.isLoading ? "Loading repos..." : "Select a repo"}
            loadingMessage="Loading repos..."
            emptyMessage="No repo matches."
            testId="schedule-repo"
          />

          <div className="flex flex-col gap-1.5">
            <ComboBoxField
              label="Flows this schedule runs"
              multiple
              options={flowOptions}
              optionValue={(flow) => flow}
              renderOption={(flow) => <span className="font-mono text-[12px]">{flow}</span>}
              values={members}
              onToggle={(flow) =>
                setMembers((prev) => (prev.includes(flow) ? prev.filter((f) => f !== flow) : [...prev, flow]))}
              disabled={repoId === null}
              loading={pipelines.isLoading}
              placeholder={members.length === 0
                ? repoId === null ? "Pick a repo first" : "Select flows"
                : `${members.length} ${members.length === 1 ? "flow" : "flows"} selected`}
              loadingMessage="Loading flows..."
              emptyMessage="No flow matches."
              testId="schedule-flow"
            />
            {members.length > 0 && (
              <div className="flex flex-wrap gap-1">
                {members.map((member) => (
                  <Badge key={member} variant="secondary" className="gap-1 font-mono">
                    {member}
                    <button
                      type="button"
                      aria-label={`Remove ${member}`}
                      onClick={() => setMembers((prev) => prev.filter((f) => f !== member))}
                      className="rounded-full hover:text-destructive"
                    >
                      <X className="size-3.5" />
                    </button>
                  </Badge>
                ))}
              </div>
            )}
            <p className="text-xs text-muted-foreground">
              One fire enqueues every flow here as a single wave-ordered group, so a flow never runs before what it
              depends on.
            </p>
          </div>

          <div className="flex flex-col gap-1.5">
            <Label htmlFor="schedule-name">Name (optional)</Label>
            <Input
              id="schedule-name"
              value={name}
              onChange={(e) => setName(e.target.value)}
              className="h-8"
              data-testid="schedule-name"
            />
            <p className="text-xs text-muted-foreground">
              What flows would join with 'schedule: &lt;name&gt;'. Defaults to the first flow's name.
            </p>
          </div>

          <div className="flex flex-col gap-1.5">
            <Label>Trigger</Label>
            <RadioGroup
              value={triggerKind}
              onValueChange={(value) => setTriggerKind(value === "interval" ? "interval" : "cron")}
              className="flex items-center gap-4"
              data-testid="schedule-trigger-kind"
            >
              <Label className="flex items-center gap-2 text-[13px] font-normal">
                <RadioGroupItem value="cron" data-testid="schedule-trigger-cron" />
                Cron
              </Label>
              <Label className="flex items-center gap-2 text-[13px] font-normal">
                <RadioGroupItem value="interval" data-testid="schedule-trigger-interval" />
                Interval
              </Label>
            </RadioGroup>
          </div>

          {triggerKind === "cron" ? (
            <div className="flex flex-col gap-1.5">
              <Label htmlFor="schedule-cron">Cron expression</Label>
              <Input
                id="schedule-cron"
                placeholder="0 8 * * *"
                value={cron}
                onChange={(e) => setCron(e.target.value)}
                className="h-8 font-mono"
                data-testid="schedule-cron"
              />
            </div>
          ) : (
            <div className="flex flex-col gap-1.5">
              <Label htmlFor="schedule-interval">Interval (seconds)</Label>
              <Input
                id="schedule-interval"
                type="number"
                min={1}
                value={intervalText}
                onChange={(e) => setIntervalText(e.target.value)}
                aria-invalid={intervalText.trim() !== "" && !intervalValid}
                className="h-8 font-mono"
                data-testid="schedule-interval"
              />
              <p
                className={cn(
                  "text-xs",
                  intervalText.trim() !== "" && !intervalValid ? "text-destructive" : "text-muted-foreground",
                )}
              >
                A positive whole number of seconds between fires.
              </p>
            </div>
          )}

          <div className="flex flex-col gap-1.5">
            <Label htmlFor="schedule-timezone">Timezone</Label>
            <Input
              id="schedule-timezone"
              value={timezone}
              onChange={(e) => setTimezone(e.target.value)}
              className="h-8 font-mono"
              data-testid="schedule-timezone"
            />
            <p className="text-xs text-muted-foreground">IANA timezone the cron expression is evaluated in.</p>
          </div>

          <Label className="flex items-center gap-2 text-[13px] font-normal">
            <Switch checked={enabled} onCheckedChange={setEnabled} data-testid="schedule-enabled" />
            Enabled
          </Label>
          <Label className="flex items-center gap-2 text-[13px] font-normal">
            <Switch checked={catchup} onCheckedChange={setCatchup} data-testid="schedule-catchup" />
            Catch up missed occurrences
          </Label>
        </div>

        <SheetFooter className="flex-row justify-end border-t">
          <Button variant="ghost" size="sm" onClick={onClose} disabled={create.isPending} data-testid="create-schedule-cancel">
            Cancel
          </Button>
          <Button size="sm" onClick={submit} disabled={!canSubmit} data-testid="create-schedule-submit">
            {create.isPending && <Loader2 className="animate-spin" />}
            Create
          </Button>
        </SheetFooter>
      </SheetContent>
    </Sheet>
  );
}

/** Where the list's search term is remembered, so it survives navigating away and reloading. */
const SEARCH_KEY = "sqlflow.filters.schedules.name";

/** All schedules: state at a glance, pause/resume/delete inline, and creation of API-sourced schedules. */
export default function SchedulesPage() {
  const navigate = useNavigate();
  const queryClient = useQueryClient();
  const [createOpen, setCreateOpen] = useState(false);
  const [deleteTarget, setDeleteTarget] = useState<Schedule | null>(null);
  // The schedule whose pre-flight run board is open: Run-now opens it rather than firing blind, so an operator sees
  // the waves it will run and presses Start.
  const [runTarget, setRunTarget] = useState<Schedule | null>(null);
  // The schedule whose defining YAML is open: the cadence is declared in git, so the list can show the document
  // behind it rather than sending an operator to the repo to find out why a schedule fires when it does.
  const [definitionTarget, setDefinitionTarget] = useState<Schedule | null>(null);
  const [valuesTarget, setValuesTarget] = useState<Schedule | null>(null);
  // Firing, pausing, resuming, deleting and creating a schedule take the operate scope; a viewer reads the schedules and
  // opens a fire's preview without them.
  const canOperate = useAuth().hasScope("operate");
  // Free-text search over the schedule name, remembered like every other list filter. An estate runs hundreds of
  // schedules, so typing a fragment of the name is the only practical way to reach one.
  const [searchInput, setSearchInput] = useLocalStorageState(SEARCH_KEY, "");
  // The term the query actually uses, debounced so a keystroke is not a request. Seeded from the same remembered
  // text so the first fetch is already filtered, with no flash of the whole list.
  const [search, setSearch] = useState(() => readLocalStorageState(SEARCH_KEY, "").trim());

  useEffect(() => {
    const handle = window.setTimeout(() => setSearch(searchInput.trim()), 300);
    return () => window.clearTimeout(handle);
  }, [searchInput]);

  const pauseResume = useMutation({
    mutationFn: (row: Schedule) => (row.paused ? scheduleApi.resume(row.id) : scheduleApi.pause(row.id)),
    onSuccess: (updated) => {
      toast.success(updated.paused ? `Schedule "${updated.name}" paused` : `Schedule "${updated.name}" resumed`);
      void queryClient.invalidateQueries({ queryKey: ["schedules"] });
    },
    onError: (error) => toast.error(errorMessage(error)),
  });

  const remove = useMutation({
    mutationFn: (row: Schedule) => scheduleApi.remove(row.id),
    onSuccess: (_result, row) => {
      toast.success(`Schedule "${row.name}" deleted`);
      void queryClient.invalidateQueries({ queryKey: ["schedules"] });
      setDeleteTarget(null);
    },
    onError: (error) => {
      toast.error(errorMessage(error));
      setDeleteTarget(null);
    },
  });

  const columns: Column<Schedule>[] = [
    {
      id: "name",
      header: "Schedule",
      render: (row) => (
        <Tooltip>
          <TooltipTrigger asChild>
            {/* The name opens the run board, the same one Run now opens: what one fire runs, wave by wave, with Start
              * under it, so reaching for a schedule by its name is reaching for running it. */}
            <button
              type="button"
              onClick={(event) => {
                event.stopPropagation();
                setRunTarget(row);
              }}
              className="text-left font-mono text-[12px] font-medium text-primary hover:underline"
              data-testid="schedule-name-run"
            >
              {row.name}
            </button>
          </TooltipTrigger>
          {/* Where the schedule comes from used to be its own column, identical on nearly every row. It only
            * matters when a reader asks why a cadence cannot be edited here, which is a hover, not a column. */}
          <TooltipContent className="max-w-xs">
            Run this schedule: see what one fire runs, wave by wave, then start it.
            <span className="mt-1 block">
              {row.source === "yaml"
                ? "Declared in git. Change the cadence in the YAML; this list shows what the repo says."
                : `Created through the ${row.source} surface, not git.`}
            </span>
          </TooltipContent>
        </Tooltip>
      ),
    },
    {
      id: "members",
      header: "Flows",
      render: (row) => {
        const count = row.memberPipelineIds.length;
        if (count === 0) {
          // Nothing joined it, so there is no list to open: the count says so and the hover says how to fix it.
          return (
            <Tooltip>
              <TooltipTrigger asChild>
                <span className="inline-flex">
                  <Badge variant="outline" className="text-warning" data-testid="schedule-members-chip">0 flows</Badge>
                </span>
              </TooltipTrigger>
              <TooltipContent>
                {"No flow joins this schedule, so a fire runs nothing. Join one with 'schedule: <name>'."}
              </TooltipContent>
            </Tooltip>
          );
        }

        // The count opens the Pipelines page on this schedule's flows, in the schedule's repo, as a tab of its own
        // beside this list: a schedule of one flow and one of forty open the same way.
        const target = `/pipelines?${new URLSearchParams({ repo: row.repoId, schedule: row.id }).toString()}`;
        return (
          <Tooltip>
            <TooltipTrigger asChild>
              <RouterLink
                to={target}
                onClick={(event) => event.stopPropagation()}
                className="text-[13px] text-primary hover:underline"
                data-testid="schedule-flows-link"
              >
                {count} {count === 1 ? "flow" : "flows"}
              </RouterLink>
            </TooltipTrigger>
            <TooltipContent className="max-w-xs">
              Open the {count === 1 ? "flow" : "flows"} that joined this schedule on the Pipelines page. One fire
              enqueues them all as a single wave-ordered group.
            </TooltipContent>
          </Tooltip>
        );
      },
    },
    {
      id: "runsWith",
      header: "Runs with",
      render: (row) => <RunsWithCell schedule={row} onOpen={() => setValuesTarget(row)} />,
    },
    {
      id: "trigger",
      header: "Trigger",
      render: (row) => <TriggerCell schedule={row} />,
    },
    {
      id: "state",
      header: "State",
      render: (row) => (
        <div className="flex items-center gap-1">
          <ScheduleStateBadge enabled={row.enabled} paused={row.paused} />
          {/* Through the same pill as every other status, so the two icons in this cell read as one language. */}
          {row.lastGroupActive && (
            <IconBadge tone="info" label="running now" icon={Loader2} spin testId="schedule-running" />
          )}
        </div>
      ),
    },
    {
      id: "nextFire",
      header: "Next fire",
      render: (row) => {
        // A chained link has no clock, so there is no instant to print. The Trigger cell one column left already
        // names the parent, so repeating it here would just be the same string twice; the dash carries the
        // explanation on hover instead, marked as hoverable so it does not read as a broken schedule.
        const parents = parentsOf(row);
        if (row.nextFireUtc === null && parents !== null) {
          return (
            <Tooltip>
              <TooltipTrigger asChild>
                <span className="cursor-help text-muted-foreground">-</span>
              </TooltipTrigger>
              <TooltipContent className="max-w-xs">
                Not on a clock: this becomes due the moment {parents} finishes, so there is no next
                instant to predict.
              </TooltipContent>
            </Tooltip>
          );
        }

        // A cron with no next fire names a date that never comes (31 February) or cannot be read: the schedule is
        // parked, and fires only when someone runs it now. Saying "never" keeps that from reading as a schedule
        // about to fire, or a broken one.
        if (row.nextFireUtc === null && row.cron !== null) {
          return (
            <Tooltip>
              <TooltipTrigger asChild>
                <span className="cursor-help text-muted-foreground" data-testid="schedule-parked">never</span>
              </TooltipTrigger>
              <TooltipContent className="max-w-xs">
                Its cron ({row.cron}) names no date that comes, so it never fires on its own. Run now still fires it,
                and the schedules chained behind it follow that run.
              </TooltipContent>
            </Tooltip>
          );
        }

        if (row.nextFireUtc === null) {
          return <span className="text-muted-foreground">-</span>;
        }

        // Same clock format as Last run, to the minute: a schedule fires on a cron minute, so the seconds are
        // always noise, and two adjacent columns printing the same kind of instant must read the same.
        return (
          <Tooltip>
            <TooltipTrigger asChild>
              <span className="font-mono text-[12px] tabular-nums">{firedAt(row.nextFireUtc)}</span>
            </TooltipTrigger>
            <TooltipContent className="font-mono text-[11px]">{instantDetail(row.nextFireUtc)}</TooltipContent>
          </Tooltip>
        );
      },
    },
    {
      id: "lastRun",
      // The moment of the last fire and how that fire ended were two columns saying one thing. Together they are
      // the answer to "did the last run work, and when": outcome on the face, the clock beside it.
      header: "Last run",
      render: (row) => {
        if (row.lastGroupId === null && row.lastRunId === null) {
          return <span className="text-muted-foreground">never</span>;
        }

        // How the last fire ended, worst-wins over its members, exactly as a run group's own header rolls up. Without
        // it the list showed only that a fire happened, never whether it worked.
        const counts = row.lastCounts;
        const outcome = counts !== null && counts.total > 0 ? rollupStatus(presentStatuses(counts)) : null;
        // A scoped fire is a set, so its "last run" is the whole group, not one member. While that group is still
        // executing, this is the durable way back to the live run board (the pre-flight sheet is ephemeral; closing
        // it or switching tabs must not strand the run), so it reads as an active link.
        const isGroup = row.lastGroupId !== null;
        const target = isGroup ? `/runs/groups/${row.lastGroupId}` : `/runs/${row.lastRunId}`;
        const testId = isGroup ? "schedule-last-group" : "schedule-last-run";
        const open = (e: MouseEvent) => {
          e.stopPropagation();
          navigate(target);
        };

        const outcomeText = counts !== null && counts.total > 0
          ? describeLastFire(counts)
          : "The runs this fire enqueued are no longer in the catalog.";

        return (
          <div className="flex items-center gap-1.5">
            {outcome !== null && <RunStatusBadge status={outcome} testId="schedule-last-outcome" />}
            <Tooltip>
              <TooltipTrigger asChild>
                {/* Still executing: the durable way back to the live run board (the pre-flight sheet is
                  * ephemeral, so closing it or switching tabs must not strand the run) stays a real button. */}
                {row.lastGroupActive ? (
                  <Button
                    variant="outline"
                    size="xs"
                    className="border-info/40 text-info hover:text-info"
                    onClick={open}
                    data-testid={testId}
                  >
                    <Loader2 className="animate-spin" />
                    view running
                  </Button>
                ) : (
                  // Finished: the time it fired IS the link to what it did, which is one cell instead of a
                  // timestamp column plus a "view" button that repeated the same destination on every row.
                  <button
                    type="button"
                    onClick={open}
                    className="font-mono text-[12px] tabular-nums hover:text-primary hover:underline"
                    data-testid={testId}
                  >
                    {row.lastFireUtc === null ? "view" : firedAt(row.lastFireUtc)}
                  </button>
                )}
              </TooltipTrigger>
              <TooltipContent className="max-w-xs">
                {outcomeText}
                {row.lastFireUtc !== null && (
                  <span className="mt-1 block font-mono text-[11px]">{instantDetail(row.lastFireUtc)}</span>
                )}
              </TooltipContent>
            </Tooltip>
          </div>
        );
      },
    },
    {
      id: "lastDuration",
      // How long the last fire took, from its first flow's start to its last flow's end: the wall-clock time of the set,
      // which is what an operator plans a window around. While the fire runs it counts up.
      header: "Duration",
      render: (row) => (
        <RunDuration
          durationSeconds={row.lastDurationSeconds}
          startUtc={row.lastStartedUtc}
          endUtc={row.lastEndedUtc}
          enqueuedUtc={row.lastFireUtc}
          testId="schedule-last-duration"
        />
      ),
    },
    {
      id: "actions",
      header: "Actions",
      align: "right",
      render: (row) => {
        const pausePending = pauseResume.isPending && pauseResume.variables?.id === row.id;
        return (
          <div className="flex items-center justify-end gap-0.5">
            {canOperate && (
            <Tooltip>
              <TooltipTrigger asChild>
                <Button
                  variant="ghost"
                  size="icon-xs"
                  aria-label="Run now"
                  className="text-primary hover:text-primary"
                  onClick={(e) => {
                    e.stopPropagation();
                    setRunTarget(row);
                  }}
                  data-testid="schedule-run-now"
                >
                  <CirclePlay />
                </Button>
              </TooltipTrigger>
              <TooltipContent>Run now (preview the waves, then start)</TooltipContent>
            </Tooltip>
            )}
            <Tooltip>
              <TooltipTrigger asChild>
                <Button
                  variant="ghost"
                  size="icon-xs"
                  aria-label="View definition"
                  onClick={(e) => {
                    e.stopPropagation();
                    setDefinitionTarget(row);
                  }}
                  data-testid="schedule-definition"
                >
                  <FileCode2 />
                </Button>
              </TooltipTrigger>
              <TooltipContent>View the YAML that defines this schedule</TooltipContent>
            </Tooltip>
            {!canOperate ? null : row.paused ? (
              <Tooltip>
                <TooltipTrigger asChild>
                  <Button
                    variant="ghost"
                    size="icon-xs"
                    aria-label="Resume schedule"
                    disabled={pauseResume.isPending}
                    onClick={(e) => {
                      e.stopPropagation();
                      pauseResume.mutate(row);
                    }}
                    data-testid="schedule-resume"
                  >
                    {pausePending ? <Loader2 className="animate-spin" /> : <Play />}
                  </Button>
                </TooltipTrigger>
                <TooltipContent>Resume schedule</TooltipContent>
              </Tooltip>
            ) : (
              <Tooltip>
                <TooltipTrigger asChild>
                  <Button
                    variant="ghost"
                    size="icon-xs"
                    aria-label="Pause schedule"
                    disabled={pauseResume.isPending}
                    onClick={(e) => {
                      e.stopPropagation();
                      pauseResume.mutate(row);
                    }}
                    data-testid="schedule-pause"
                  >
                    {pausePending ? <Loader2 className="animate-spin" /> : <Pause />}
                  </Button>
                </TooltipTrigger>
                <TooltipContent>Pause schedule</TooltipContent>
              </Tooltip>
            )}
            {canOperate && (
            <Tooltip>
              <TooltipTrigger asChild>
                <Button
                  variant="ghost"
                  size="icon-xs"
                  aria-label="Delete schedule"
                  disabled={remove.isPending}
                  onClick={(e) => {
                    e.stopPropagation();
                    setDeleteTarget(row);
                  }}
                  data-testid="schedule-delete"
                >
                  <Trash2 />
                </Button>
              </TooltipTrigger>
              <TooltipContent>Delete schedule</TooltipContent>
            </Tooltip>
            )}
          </div>
        );
      },
    },
  ];

  return (
    <Page data-testid="page-schedules">
      <PageHeader
        title="Schedules"
        actions={(
          <>
            <Button variant="outline" size="sm" asChild data-testid="open-schedule-timeline">
              <RouterLink to="/schedules/timeline">
                <ChartGantt />
                Timeline
              </RouterLink>
            </Button>
            {canOperate && (
              <Button size="sm" onClick={() => setCreateOpen(true)} data-testid="open-create-schedule">
                <Plus />
                Create schedule
              </Button>
            )}
          </>
        )}
      />

      <FilterBar>
        <SearchInput
          value={searchInput}
          onChange={setSearchInput}
          placeholder="Search schedules by name"
          label="Search schedules"
          testId="filter-schedule-name"
        />
      </FilterBar>

      <PagedTable
        queryKey={["schedules", "list", search]}
        fetchPage={(page, pageSize) =>
          scheduleApi.list({ search: search === "" ? undefined : search, page, pageSize })}
        columns={columns}
        rowKey={(row) => row.id}
        pollMs={15000}
        emptyMessage={search === "" ? "No schedules exist yet." : `No schedule name contains "${search}".`}
      />

      {createOpen && <CreateScheduleSheet onClose={() => setCreateOpen(false)} />}

      {runTarget && <RunScheduleDialog schedule={runTarget} onClose={() => setRunTarget(null)} />}

      {definitionTarget && (
        <ScheduleDefinitionSheet schedule={definitionTarget} onClose={() => setDefinitionTarget(null)} />
      )}

      {valuesTarget && <ScheduleValuesSheet schedule={valuesTarget} onClose={() => setValuesTarget(null)} />}

      <ConfirmDialog
        open={deleteTarget !== null}
        title="Delete schedule"
        message={`Delete the schedule "${deleteTarget?.name ?? ""}"? This cannot be undone.`}
        confirmLabel="Delete"
        danger
        busy={remove.isPending}
        onConfirm={() => {
          if (deleteTarget !== null) {
            remove.mutate(deleteTarget);
          }
        }}
        onClose={() => setDeleteTarget(null)}
      />
    </Page>
  );
}
