/**
 * The Access audit page's rules, apart from its rendering so they are unit-tested: the action codes the control plane
 * records and how the page names them, the time windows it offers, and the query a choice of filters asks the API for.
 * The codes are the control plane's (`AccessAuditActions`); a code this build does not know is shown as it is.
 */

/** One action code the access audit records, as the page names it. */
export interface AuditActionOption {
  code: string;
  label: string;
}

/** Every action code, in the order the filter lists them, grouped as sign-ins, tokens and devices, users, and the rest. */
export const AUDIT_ACTIONS: readonly AuditActionOption[] = [
  { code: "signin.succeeded", label: "Signed in" },
  { code: "signin.failed", label: "Sign-in refused" },
  { code: "signin.locked", label: "Sign-in locked out" },
  { code: "token.created", label: "Token created" },
  { code: "token.revoked", label: "Token revoked" },
  { code: "device.approved", label: "Device approved" },
  { code: "device.denied", label: "Device denied" },
  { code: "user.created", label: "User created" },
  { code: "user.role-changed", label: "Role changed" },
  { code: "user.activated", label: "User activated" },
  { code: "user.deactivated", label: "User deactivated" },
  { code: "user.password-set", label: "Password set" },
  { code: "user.profile-changed", label: "Profile changed" },
  { code: "user.deleted", label: "User deleted" },
  { code: "node-credential.provisioned", label: "Node credential set" },
  { code: "trigger.exchanged", label: "Trigger signed in" },
];

/** How the page names an action code: its label, or the code itself for one this build does not know. */
export function actionLabel(code: string): string {
  return AUDIT_ACTIONS.find((action) => action.code === code)?.label ?? code;
}

/** The time windows the page offers, the newest events first in each. */
export const AUDIT_WINDOWS = ["24h", "7d", "30d", "90d", "all"] as const;

export type AuditWindow = (typeof AUDIT_WINDOWS)[number];

const WINDOW_HOURS: Record<Exclude<AuditWindow, "all">, number> = { "24h": 24, "7d": 24 * 7, "30d": 24 * 30, "90d": 24 * 90 };

/** How the window picker names each window. */
export const WINDOW_LABELS: Record<AuditWindow, string> = {
  "24h": "Last 24 hours",
  "7d": "Last 7 days",
  "30d": "Last 30 days",
  "90d": "Last 90 days",
  all: "Everything kept",
};

/** Whether a remembered value is one of the windows, so a value an older build stored falls back to the default. */
export function isAuditWindow(value: string): value is AuditWindow {
  return (AUDIT_WINDOWS as readonly string[]).includes(value);
}

/** Where a window starts, as an ISO instant, at `now`; none for everything kept. */
export function windowStart(window: AuditWindow, now: Date): string | undefined {
  return window === "all" ? undefined : new Date(now.getTime() - WINDOW_HOURS[window] * 3_600_000).toISOString();
}

/** The page's choice of filters: a search, an action code or "all", an outcome or "all", and a time window. */
export interface AuditFilters {
  search: string;
  action: string;
  outcome: string;
  window: AuditWindow;
}

/** What the page asks the API for, one page of it: only the filters chosen, the search trimmed. */
export interface AuditQuery {
  page: number;
  pageSize: number;
  from?: string;
  action?: string;
  outcome?: string;
  q?: string;
}

/** The query for one page of the events `filters` choose, read at `now`. */
export function auditQuery(filters: AuditFilters, page: number, pageSize: number, now: Date): AuditQuery {
  const query: AuditQuery = { page, pageSize };
  const from = windowStart(filters.window, now);
  if (from !== undefined) {
    query.from = from;
  }

  if (filters.action !== "all" && filters.action !== "") {
    query.action = filters.action;
  }

  if (filters.outcome !== "all" && filters.outcome !== "") {
    query.outcome = filters.outcome;
  }

  const search = filters.search.trim();
  if (search !== "") {
    query.q = search;
  }

  return query;
}

/** Where the events a window holds come from, as a sentence names it. */
const WINDOW_SCOPE: Record<AuditWindow, string> = {
  "24h": "the last 24 hours",
  "7d": "the last 7 days",
  "30d": "the last 30 days",
  "90d": "the last 90 days",
  all: "the audit",
};

/** What the table says when nothing matches: how the search matches when one is typed, else that the window is empty. */
export function emptyMessage(filters: AuditFilters): string {
  const scope = WINDOW_SCOPE[filters.window];
  const search = filters.search.trim();
  if (search !== "") {
    return `No event in ${scope} holds "${search}". The search finds the text anywhere in the action, the person, the account, the method, the address, the user agent or the detail.`;
  }

  return filters.action !== "all" || filters.outcome !== "all"
    ? `No event of this kind in ${scope}.`
    : `No event in ${scope}.`;
}
