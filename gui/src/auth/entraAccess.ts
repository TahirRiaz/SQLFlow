// Access tokens for the APIs a module reaches on the signed-in person's behalf, with their own rights: how the GUI tells
// the answers Microsoft sends back apart, what a redirect for such a token carries through Entra and back,
// what each failure to get one means, and the one place a module asks for a token. Kept apart from MSAL, with nothing
// to import, so the unit suite reads it; msal.ts does the asking.

/** What a module asks for: a token for these scopes, from this authority (a tenant's), or from the sign-in's own. */
export interface EntraAccessRequest {
  /** The scopes the token is for, such as `api://<the API's application id>/.default`. */
  scopes: readonly string[];
  /** The authority to ask, `https://login.microsoftonline.com/<tenant>`; null asks the one the person signs in at. */
  authority: string | null;
  /** Asks Entra again rather than answering from the tokens already held: after the API refused the one it was sent. */
  forceRefresh?: boolean;
}

/** A token Entra issued for the signed-in person. */
export interface EntraAccessToken {
  accessToken: string;
  /** When the token stops being accepted, in epoch milliseconds. */
  expiresOnMs: number;
}

/**
 * Why no token could be had:
 * - `sign-in-needed`: Entra wants the person to sign in, or to consent, in a page of its own: nothing silent will do.
 * - `refused`: Entra will not issue the token at all (the app registration has no permission to the API, or the
 *   API is unknown in the tenant); only an administrator can change that.
 * - `unavailable`: this page has no Microsoft sign-in to ask with: a local account, or a page an editor hosts.
 * - `failed`: anything else, such as no network; asking again may work.
 */
export type EntraAccessReason = "sign-in-needed" | "refused" | "unavailable" | "failed";

/** A token that could not be had, with why and the MSAL or Entra code that said so. */
export class EntraAccessError extends Error {
  readonly reason: EntraAccessReason;
  readonly code: string | null;

  constructor(reason: EntraAccessReason, message: string, code: string | null = null) {
    super(message);
    this.name = "EntraAccessError";
    this.reason = reason;
    this.code = code;
  }
}

export function isEntraAccessError(error: unknown): error is EntraAccessError {
  return error instanceof EntraAccessError;
}

/** How a page asks for a token for the signed-in person, and how it sends the person to Microsoft when one needs them. */
export interface EntraAccess {
  /** A token for `request`, from what the browser holds or a silent ask; rejects with an EntraAccessError. */
  token(request: EntraAccessRequest): Promise<EntraAccessToken>;
  /**
   * Leaves for Microsoft in this tab to get a token for `request`, and comes back to `returnTo` with the session as it
   * was. The promise only ever rejects: when the page could not leave.
   */
  signIn(request: EntraAccessRequest, returnTo: string): Promise<never>;
}

let access: EntraAccess | null = null;

/** The browser session's sign-in installs this while a person is signed in, and takes it away when they sign out. */
export function setEntraAccess(next: EntraAccess | null): void {
  access = next;
}

/**
 * How this page asks for a token for the signed-in person; null when it has no Microsoft sign-in to ask with: nobody is
 * signed in, or an editor hosts the page and signs the person in itself.
 */
export function entraAccess(): EntraAccess | null {
  return access;
}

// ---- The answers Microsoft sends back ------------------------------------------------------------------------------------

/** How MSAL sent the request an answer belongs to: in this tab, in a popup, or in a hidden frame. */
export type EntraInteraction = "redirect" | "popup" | "silent";

/** What a redirect for a token carries through Entra and back, so the answer is told from a sign-in's. */
export interface EntraAccessState {
  purpose: "access";
  /** The GUI address the person left from, where the page goes once the token is held. */
  returnTo: string;
}

/** An answer from Entra in a page load: where in the address it came, how MSAL sent its request, and what it was for. */
export interface EntraAnswer {
  /** The answer as the address carried it, the fragment or the query, with its leading `#` or `?`. */
  text: string;
  /** Whether the answer came in the fragment (MSAL's default) or in the query. */
  inFragment: boolean;
  /** How MSAL sent the request, read from the state it wrote; null when the state cannot be read. */
  interaction: EntraInteraction | null;
  /** What a redirect of this GUI's asked for a token for; null for a sign-in's answer and for any other. */
  access: EntraAccessState | null;
}

/** The parameters of an address part that carries an answer: the request's state with a code or an error. */
function answerParams(text: string): URLSearchParams | null {
  const content = text.startsWith("#") || text.startsWith("?") ? text.slice(1) : text;
  if (content === "") {
    return null;
  }

  const params = new URLSearchParams(content);
  return params.has("state") && (params.has("code") || params.has("error")) ? params : null;
}

/** A base64 or base64url text decoded, or null when it is neither. */
function decodeBase64(text: string): string | null {
  try {
    const standard = text.replace(/-/g, "+").replace(/_/g, "/");
    const padded = standard + "=".repeat((4 - (standard.length % 4)) % 4);
    const bytes = Uint8Array.from(atob(padded), (c) => c.charCodeAt(0));
    return new TextDecoder("utf-8", { fatal: true }).decode(bytes);
  } catch {
    return null;
  }
}

/**
 * How MSAL sent the request a state belongs to. MSAL writes the state as its own part, base64 of `{ id, meta }`, then
 * `|` and the state the GUI gave it; `meta.interactionType` says how the request was sent.
 */
function interactionOf(state: string): EntraInteraction | null {
  const cut = state.indexOf("|");
  const decoded = decodeBase64(cut < 0 ? state : state.slice(0, cut));
  if (decoded === null) {
    return null;
  }

  try {
    const library = JSON.parse(decoded) as { meta?: { interactionType?: unknown } };
    const type = library?.meta?.interactionType;
    return type === "redirect" || type === "popup" || type === "silent" ? type : null;
  } catch {
    return null;
  }
}

/** The state the GUI gave a request for a token, read from the part after MSAL's own; null for any other. */
function accessStateOf(state: string): EntraAccessState | null {
  const cut = state.indexOf("|");
  if (cut < 0) {
    return null;
  }

  try {
    const parsed = JSON.parse(state.slice(cut + 1)) as Partial<Record<keyof EntraAccessState, unknown>>;
    return parsed?.purpose === "access" && typeof parsed.returnTo === "string"
      ? { purpose: "access", returnTo: sameAppPath(parsed.returnTo) }
      : null;
  } catch {
    return null;
  }
}

/**
 * The answer from Entra this page load carries, in its fragment or its query, or null for a visit. The GUI's own routes
 * use neither for a state with a code or an error, so no visit reads as one.
 */
export function readEntraAnswer(hash: string, search: string): EntraAnswer | null {
  for (const [text, inFragment] of [[hash, true], [search, false]] as const) {
    const params = answerParams(text);
    if (params === null) {
      continue;
    }

    const state = params.get("state") ?? "";
    return { text, inFragment, interaction: interactionOf(state), access: accessStateOf(state) };
  }

  return null;
}

/**
 * Whether this page load is Entra answering a request sent in a popup or a hidden frame, which the page waiting on it
 * reads through MSAL's relay (`broadcastResponseToMainFrame`) rather than this page starting the GUI. A load in a frame
 * whose state cannot be read is relayed too: only MSAL's hidden frame loads the GUI's origin with an answer in a frame.
 */
export function isRelayedEntraAnswer(answer: EntraAnswer | null, framed: boolean): boolean {
  if (answer === null) {
    return false;
  }

  return answer.interaction === "silent" || answer.interaction === "popup" || (answer.interaction === null && framed);
}

/** The state a redirect for a token sends to Entra, which Entra hands back unchanged with its answer. */
export function encodeEntraAccessState(returnTo: string): string {
  return JSON.stringify({ purpose: "access", returnTo: sameAppPath(returnTo) });
}

/** The address a redirect may send the page to: a path of the GUI's own, never another origin. */
function sameAppPath(path: string): string {
  return path.startsWith("/") && !path.startsWith("//") ? path : "/";
}

/** Entra's answer to a redirect for a token, held from the page load that brought it until the session finishes it. */
let heldAccessAnswer: string | null = null;

/** Holds Entra's answer to a redirect for a token, for the browser session to finish once it starts. */
export function holdEntraAccessAnswer(text: string): void {
  heldAccessAnswer = text;
}

/** Hands over the held answer to a redirect for a token, once. */
export function takeEntraAccessAnswer(): string | null {
  const answer = heldAccessAnswer;
  heldAccessAnswer = null;
  return answer;
}

/** How the last redirect for a token ended when it ended in no token: what the page the person came back to says. */
let lastFailure: EntraAccessError | null = null;

/** Keeps how a redirect for a token failed (the person declined, or Entra refused), for the page to say once. */
export function noteEntraAccessFailure(error: unknown): void {
  lastFailure = error instanceof EntraAccessError
    ? error
    : new EntraAccessError("failed", error instanceof Error ? error.message : String(error));
}

/** How the last redirect for a token failed, handed over once; null when it did not, or was already said. */
export function takeEntraAccessFailure(): EntraAccessError | null {
  const failure = lastFailure;
  lastFailure = null;
  return failure;
}

// ---- What a failure to get a token means ---------------------------------------------------------------------------------

/** MSAL's codes for "Entra wants the person in a page of its own": signing in, consenting, or a session gone stale. */
const SIGN_IN_NEEDED = new Set([
  "interaction_required",
  "consent_required",
  "login_required",
  "no_tokens_found",
  "refresh_token_expired",
  "bad_token",
  "no_account_error",
  // A hidden frame that never heard back: the browser keeps Microsoft's session cookie from frames, as Safari does.
  "monitor_window_timeout",
  "timed_out",
]);

/** Entra's codes for "the app may not have this token at all", which no sign-in changes. */
const REFUSED = new Set(["invalid_resource", "invalid_scope", "unauthorized_client", "invalid_client"]);

/**
 * Entra's own error numbers (AADSTS) that mean an administrator must act: the API's application is not in the tenant
 * (500011), the app registration lists no permission to it (650057), the app is disabled (7000112), the tenant has not
 * subscribed to the API (65005), or only an administrator may consent (90094).
 */
const REFUSED_AADSTS = ["AADSTS500011", "AADSTS650057", "AADSTS7000112", "AADSTS65005", "AADSTS90094"];

/** Entra's error numbers that a page of its own can settle: consent the person may give, or a fresh sign-in. */
const SIGN_IN_AADSTS = ["AADSTS65001", "AADSTS50058", "AADSTS50076", "AADSTS50079", "AADSTS50173", "AADSTS700082", "AADSTS70043"];

/** Why a failure to get a token happened, from MSAL's code and the message carrying Entra's AADSTS number. */
export function entraAccessReason(code: string, message: string): EntraAccessReason {
  if (REFUSED_AADSTS.some((number) => message.includes(number)) || REFUSED.has(code)) {
    return "refused";
  }

  if (SIGN_IN_NEEDED.has(code) || SIGN_IN_AADSTS.some((number) => message.includes(number))) {
    return "sign-in-needed";
  }

  return "failed";
}

/** What a person reads for a token that could not be had, by why. */
export function entraAccessMessage(reason: EntraAccessReason, code: string | null, detail: string): string {
  const said = code === null ? detail : `${code}: ${detail}`;
  switch (reason) {
    case "sign-in-needed":
      return "Microsoft needs you to sign in again (or to agree to what this page asks for) before it gives this page a token.";
    case "refused":
      return `Microsoft will not give this page a token for that service (${said}). An Entra administrator must grant the app registration the permission, and consent to it.`;
    case "unavailable":
      return detail;
    case "failed":
      return `No token could be had from Microsoft (${said}). Try again.`;
  }
}
