import { useEffect, useState } from "react";
import { CircleCheck, CircleX } from "lucide-react";
import { Badge } from "@/components/ui/badge";
import { Select, SelectContent, SelectItem, SelectTrigger, SelectValue } from "@/components/ui/select";
import { readLocalStorageState, useLocalStorageState } from "@/hooks/useLocalStorageState";
import { accessAuditApi } from "../../api/endpoints";
import type { AccessAuditEvent } from "../../api/types";
import { FilterBar } from "../../components/FilterBar";
import { Page } from "../../components/Page";
import { PageHeader } from "../../components/PageHeader";
import { PagedTable, type Column } from "../../components/PagedTable";
import { RelativeTime } from "../../components/RelativeTime";
import { SearchInput } from "../../components/SearchInput";
import { IconBadge } from "../../components/StatusBadge";
import { TruncatedText } from "../../components/TruncatedText";
import {
  actionLabel, AUDIT_ACTIONS, AUDIT_WINDOWS, auditQuery, emptyMessage, isAuditWindow, WINDOW_LABELS, type AuditFilters,
  type AuditWindow,
} from "./accessAudit";

const ALL = "all";
const SEARCH_KEY = "sqlflow.filters.access-audit.search";

/** A text an event may lack: the value, or a quiet dash. */
function Value({ text, mono = false, maxWidth }: { text: string | null; mono?: boolean; maxWidth: number }) {
  return text === null
    ? <span className="text-muted-foreground">-</span>
    : <TruncatedText text={text} mono={mono} maxWidth={maxWidth} />;
}

const columns: Column<AccessAuditEvent>[] = [
  { id: "when", header: "When", render: (row) => <RelativeTime value={row.occurredUtc} absolute /> },
  {
    id: "action",
    header: "Action",
    // How it ended is the icon beside the action, in the outcome colours: a refused sign-in reads at a glance.
    render: (row) => (
      <span className="flex items-center gap-1.5 whitespace-nowrap">
        {row.outcome === "failed"
          ? <IconBadge tone="destructive" label="failed" icon={CircleX} testId="access-audit-outcome" />
          : <IconBadge tone="success" label="succeeded" icon={CircleCheck} testId="access-audit-outcome" />}
        <span title={row.action}>{actionLabel(row.action)}</span>
      </span>
    ),
  },
  {
    id: "actor",
    header: "By",
    render: (row) => (
      <span className="block max-w-[180px] @max-5xl/table:max-w-[104px]">
        <Value text={row.actor} mono maxWidth={1000} />
      </span>
    ),
  },
  {
    id: "subject",
    header: "On",
    render: (row) => (
      <span className="block max-w-[180px] @max-5xl/table:max-w-[104px]">
        <Value text={row.subject} mono maxWidth={1000} />
      </span>
    ),
  },
  {
    id: "method",
    header: "How",
    render: (row) => row.method === null
      ? <span className="text-muted-foreground">-</span>
      : <Badge variant="outline" className="font-mono text-[11px]">{row.method}</Badge>,
  },
  {
    id: "from",
    header: "From",
    // The address is what a review compares; the user agent, long and rarely read, waits on hover. An IPv6 address clips
    // with the whole of it on hover too.
    render: (row) => (
      <span className="block max-w-[140px] @max-5xl/table:max-w-[96px]" title={row.userAgent ?? undefined}>
        <Value text={row.clientIp} mono maxWidth={1000} />
      </span>
    ),
  },
  {
    id: "detail",
    header: "Detail",
    fill: true,
    floor: 100,
    render: (row) => <Value text={row.detail} maxWidth={1600} />,
  },
];

/**
 * The access audit: who signed in, from where and how, which sign-ins were refused and why, and who created or revoked
 * a token, approved a device or changed a user, newest first. The search, the action, the outcome and the time window
 * narrow the list on the server, so the pager's count is what they left; the search waits for a pause in typing.
 */
export default function AccessAuditPage() {
  const [searchInput, setSearchInput] = useLocalStorageState(SEARCH_KEY, "");
  // Seeded from the remembered text, so the first read is already narrowed.
  const [search, setSearch] = useState(() => readLocalStorageState(SEARCH_KEY, "").trim());
  const [action, setAction] = useLocalStorageState("sqlflow.filters.access-audit.action", ALL);
  const [outcome, setOutcome] = useLocalStorageState("sqlflow.filters.access-audit.outcome", ALL);
  const [storedWindow, setTimeWindow] = useLocalStorageState<string>("sqlflow.filters.access-audit.window", "7d");
  const timeWindow: AuditWindow = isAuditWindow(storedWindow) ? storedWindow : "7d";

  useEffect(() => {
    const timer = globalThis.setTimeout(() => setSearch(searchInput.trim()), 400);
    return () => globalThis.clearTimeout(timer);
  }, [searchInput]);

  const filters: AuditFilters = { search, action, outcome, window: timeWindow };

  return (
    <Page data-testid="page-access-audit">
      <PageHeader title="Access audit" subtitle="Sign-ins, tokens, devices and user changes, newest first." />
      <FilterBar>
        <SearchInput
          value={searchInput}
          onChange={setSearchInput}
          placeholder="Search people, addresses, details"
          label="Search the access audit"
          testId="access-audit-search"
        />
        <Select value={action} onValueChange={setAction}>
          <SelectTrigger size="sm" active={action !== ALL} className="h-8 w-44" aria-label="Action" data-testid="access-audit-action">
            <SelectValue />
          </SelectTrigger>
          <SelectContent>
            <SelectItem value={ALL}>All actions</SelectItem>
            {AUDIT_ACTIONS.map((option) => <SelectItem key={option.code} value={option.code}>{option.label}</SelectItem>)}
          </SelectContent>
        </Select>
        <Select value={outcome} onValueChange={setOutcome}>
          <SelectTrigger size="sm" active={outcome !== ALL} className="h-8 w-36" aria-label="Outcome" data-testid="access-audit-outcome-filter">
            <SelectValue />
          </SelectTrigger>
          <SelectContent>
            <SelectItem value={ALL}>All outcomes</SelectItem>
            <SelectItem value="succeeded">Succeeded</SelectItem>
            <SelectItem value="failed">Failed</SelectItem>
          </SelectContent>
        </Select>
        <Select value={timeWindow} onValueChange={setTimeWindow}>
          <SelectTrigger size="sm" active={timeWindow !== "7d"} className="h-8 w-40" aria-label="Time window" data-testid="access-audit-window">
            <SelectValue />
          </SelectTrigger>
          <SelectContent>
            {AUDIT_WINDOWS.map((value) => <SelectItem key={value} value={value}>{WINDOW_LABELS[value]}</SelectItem>)}
          </SelectContent>
        </Select>
      </FilterBar>
      <PagedTable
        queryKey={["access-audit", search, action, outcome, timeWindow]}
        fetchPage={(page, pageSize) => accessAuditApi.list(auditQuery(filters, page, pageSize, new Date()))}
        columns={columns}
        rowKey={(row) => row.id}
        emptyMessage={emptyMessage(filters)}
        data-testid="access-audit-table"
      />
    </Page>
  );
}
