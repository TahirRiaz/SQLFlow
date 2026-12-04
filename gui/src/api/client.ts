import { runtimeConfig } from "../config/runtime";
import { followStream, type StreamOutcome } from "./followStream";
import { createRateLimitPause, type RateLimitListener } from "./rateLimit";

/** An RFC 7807 problem from the API, with the correlation id support needs to find the server log line. */
export class ApiError extends Error {
  readonly status: number;
  readonly title: string;
  readonly detail: string | null;
  readonly correlationId: string | null;
  /** The problem's `type`, a URI naming the kind of refusal, when the API gave one. */
  readonly type: string | null;
  /** The problem's extension members: every field beside type, title, status, detail, instance and correlationId. */
  readonly extensions: Readonly<Record<string, unknown>>;

  constructor(
    status: number,
    title: string,
    detail: string | null,
    correlationId: string | null,
    type: string | null = null,
    extensions: Readonly<Record<string, unknown>> = {},
  ) {
    super(detail ? `${title}: ${detail}` : title);
    this.name = "ApiError";
    this.status = status;
    this.title = title;
    this.detail = detail;
    this.correlationId = correlationId;
    this.type = type;
    this.extensions = extensions;
  }
}

export function isApiError(error: unknown): error is ApiError {
  return error instanceof ApiError;
}

// ---- Transport -----------------------------------------------------------------------------------------------------

/**
 * How a call reaches the control plane: the request as this client built it, answered with a Response. The browser's
 * fetch unless the page is hosted by something that carries its calls (embed/hostTransport.ts), where the page's own
 * origin is not one the control plane's CORS allows and the credential stays with the host.
 */
export type ApiTransport = (url: URL, init: RequestInit) => Promise<Response>;

const browserTransport: ApiTransport = (url, init) => fetch(url, init);

let transport: ApiTransport = browserTransport;

/** Carries every call through `next` from now on; null gives the calls back to the browser's fetch. */
export function setApiTransport(next: ApiTransport | null): void {
  transport = next ?? browserTransport;
}

// ---- Auth token wiring (owned by AuthContext) ---------------------------------------------------------------------

let currentToken: string | null = null;
let onUnauthorized: (() => void) | null = null;

export function setAuthToken(token: string | null): void {
  currentToken = token;
}

/** AuthContext registers the session-expiry handler: called when an authenticated call answers 401. */
export function setUnauthorizedHandler(handler: (() => void) | null): void {
  onUnauthorized = handler;
}

// ---- Headers the registered modules add (installed by the module registry) -----------------------------------------

/** The call a module's header or recovery is asked about: its method, and its path under the API's base without its query. */
export interface RequestCall {
  method: string;
  path: string;
}

/**
 * A header a module adds to the authenticated calls, read as each call is made, with the call it is for; null or blank
 * leaves it out of that call.
 */
export interface RequestHeaderSource {
  name: string;
  value: (call: RequestCall) => string | null;
}

let headerSources: readonly RequestHeaderSource[] = [];

/** The module registry installs the headers the registered modules add (modules/registry.ts), once, before the app renders. */
export function setModuleRequestHeaders(sources: readonly RequestHeaderSource[]): void {
  headerSources = sources;
}

/**
 * How a module answers a call the API refused with a problem it knows: the headers to send the call once more with (a
 * credential the problem asked for), or null to let the refusal stand. It may reject with an error of its own, which the
 * call rejects with instead (say, that the person must sign in somewhere first).
 */
export interface ProblemRecovery {
  recover: (error: ApiError, call: RequestCall) => Promise<Readonly<Record<string, string>> | null>;
}

let recoveries: readonly ProblemRecovery[] = [];

/** The module registry installs the recoveries the registered modules give, once, before the app renders. */
export function setProblemRecoveries(next: readonly ProblemRecovery[]): void {
  recoveries = next;
}

/** Characters an HTTP header value can carry: visible ASCII, space, tab and the obs-text range, never a line break. */
const HEADER_VALUE = /^[\t\x20-\x7e\x80-\xff]*$/;

/** The headers every call sets itself, which no module may give, not even to send a refused call once more. */
const CLIENT_HEADERS = new Set(["accept", "authorization", "content-type"]);

/** Sets one header a module gives, refusing a value no header can carry, naming it, rather than leaving that to fetch. */
function setModuleHeader(headers: Record<string, string>, name: string, value: string): void {
  if (CLIENT_HEADERS.has(name.toLowerCase())) {
    throw new Error(`A module gave the header '${name}', which every call sets itself.`);
  }

  if (!HEADER_VALUE.test(value)) {
    throw new Error(`The header '${name}' a module adds to a call has a value no HTTP header can carry.`);
  }

  headers[name] = value;
}

/**
 * Adds the module headers to one authenticated call. A value no header can carry is refused here, naming the header, rather
 * than left to fetch, whose TypeError would read as an unreachable control plane.
 */
function addModuleHeaders(headers: Record<string, string>, call: RequestCall): void {
  for (const source of headerSources) {
    const value = source.value(call);
    if (value === null || value.trim() === "") {
      continue;
    }

    setModuleHeader(headers, source.name, value);
  }
}

/**
 * The headers a module gives to send a refused call once more with, from the first recovery that knows the refusal; null
 * when none does. A recovery that rejects makes the call reject with its error.
 */
async function recoveryHeaders(error: ApiError, call: RequestCall): Promise<Readonly<Record<string, string>> | null> {
  for (const recovery of recoveries) {
    const headers = await recovery.recover(error, call);
    if (headers !== null) {
      return headers;
    }
  }

  return null;
}

// ---- Rate-limit pause (the control plane's per-caller window) --------------------------------------------------------

/**
 * The page's one pause for calling too often (rateLimit.ts): every 429 any call is answered starts or moves it, for as long
 * as its Retry-After says, and the polling gate (queryClient.ts) holds every poll while it lasts.
 */
const rateLimit = createRateLimitPause({
  now: () => Date.now(),
  setTimeout: (callback, ms) => globalThis.setTimeout(callback, ms),
  clearTimeout: (handle) => globalThis.clearTimeout(handle as ReturnType<typeof globalThis.setTimeout>),
});

/** When the pause for calling too often ends, in epoch milliseconds; null while none holds. */
export function rateLimitPausedUntil(): number | null {
  return rateLimit.pausedUntil();
}

/** Hears the pause start, move and end (null). */
export function subscribeRateLimit(listener: RateLimitListener): () => void {
  return rateLimit.subscribe(listener);
}

/** Resolves once no pause for calling too often holds (at once when none does), or when `signal` aborts. */
export function rateLimitLifted(signal: AbortSignal): Promise<void> {
  return new Promise<void>((resolve) => {
    if (signal.aborted || rateLimit.pausedUntil() === null) {
      resolve();
      return;
    }

    const done = () => {
      stop();
      signal.removeEventListener("abort", done);
      resolve();
    };
    const stop = rateLimit.subscribe((until) => {
      if (until === null) {
        done();
      }
    });
    signal.addEventListener("abort", done, { once: true });
  });
}

/**
 * What every call does with its answer before reading it: a 401 to a signed-in call ends the session, and a 429 pauses
 * the page for as long as its Retry-After says (rateLimit.ts).
 */
function noteAnswer(response: Response, signedIn: boolean): void {
  if (response.status === 401 && signedIn && currentToken) {
    onUnauthorized?.();
  }

  if (response.status === 429) {
    rateLimit.pause(response.headers.get("Retry-After"));
  }
}

// ---- Requests ------------------------------------------------------------------------------------------------------------

export type QueryParams = Record<string, string | number | boolean | null | undefined>;

interface RequestOptions {
  method: string;
  path: string;
  query?: QueryParams;
  body?: unknown;
  signal?: AbortSignal;
  /** Sign-in calls set this: a 401 is the expected "wrong credentials" answer, not an expired session. */
  anonymous?: boolean;
}

async function request<T>(options: RequestOptions): Promise<T> {
  const base = runtimeConfig().apiBaseUrl;
  const url = new URL(`${base}${options.path}`);
  if (options.query) {
    for (const [key, value] of Object.entries(options.query)) {
      if (value !== null && value !== undefined && value !== "") {
        url.searchParams.set(key, String(value));
      }
    }
  }

  const call: RequestCall = { method: options.method, path: callPath(options.path) };
  const send = async (recovered: Readonly<Record<string, string>> | null): Promise<Response> => {
    const headers: Record<string, string> = { Accept: "application/json" };
    if (!options.anonymous) {
      addModuleHeaders(headers, call);
      for (const [name, value] of Object.entries(recovered ?? {})) {
        setModuleHeader(headers, name, value);
      }
    }
    if (!options.anonymous && currentToken) {
      headers.Authorization = `Bearer ${currentToken}`;
    }
    if (options.body !== undefined) {
      headers["Content-Type"] = "application/json";
    }

    let answered: Response;
    try {
      answered = await transport(url, {
        method: options.method,
        headers,
        body: options.body !== undefined ? JSON.stringify(options.body) : undefined,
        signal: options.signal ?? null,
      });
    } catch (error) {
      if (error instanceof DOMException && error.name === "AbortError") {
        throw error;
      }

      throw new ApiError(0, "Control plane unreachable",
        "The API did not answer; check that the control plane is running and CORS allows this origin.", null);
    }

    noteAnswer(answered, !options.anonymous);
    return answered;
  };

  let response = await send(null);
  if (!response.ok) {
    const refused = await toApiError(response);
    const recovered = options.anonymous ? null : await recoveryHeaders(refused, call);
    if (recovered === null) {
      throw refused;
    }

    // Once more with what the module gave; a second refusal stands as the answer.
    response = await send(recovered);
    if (!response.ok) {
      throw await toApiError(response);
    }
  }

  if (response.status === 204) {
    return undefined as T;
  }

  // Action endpoints (restart/delete a node, and others) return 200 with an empty body. Read the payload as text and
  // only parse it when non-empty; calling response.json() on an empty body throws "Unexpected end of JSON input".
  const text = await response.text();
  return (text.length > 0 ? (JSON.parse(text) as T) : (undefined as T));
}

/** A call's path as a module is told it: under the API's base, without its query. */
function callPath(path: string): string {
  const query = path.indexOf("?");
  return query < 0 ? path : path.slice(0, query);
}

/** The members of an RFC 7807 problem the ApiError holds by name; every other member is an extension. */
const PROBLEM_MEMBERS = new Set(["type", "title", "status", "detail", "instance", "correlationId", "extensions"]);

async function toApiError(response: Response): Promise<ApiError> {
  let title = `HTTP ${response.status}`;
  let detail: string | null = null;
  let type: string | null = null;
  let extensions: Record<string, unknown> = {};
  let correlationId = response.headers.get("X-Correlation-ID");
  const contentType = response.headers.get("Content-Type") ?? "";
  if (contentType.includes("json")) {
    try {
      const problem = (await response.json()) as {
        type?: unknown;
        title?: string;
        detail?: string;
        correlationId?: string;
        extensions?: { correlationId?: string };
      } & Record<string, unknown>;
      title = problem.title ?? title;
      detail = problem.detail ?? null;
      type = typeof problem.type === "string" && problem.type !== "" ? problem.type : null;
      correlationId = problem.correlationId ?? problem.extensions?.correlationId ?? correlationId;
      extensions = Object.fromEntries(Object.entries(problem).filter(([name]) => !PROBLEM_MEMBERS.has(name)));
    } catch {
      // A non-JSON error body (proxy page, empty body): the status-derived title stands.
    }
  }

  return new ApiError(response.status, title, detail, correlationId, type, extensions);
}

export function get<T>(path: string, query?: QueryParams, signal?: AbortSignal): Promise<T> {
  return request<T>({ method: "GET", path, query, signal });
}

/** GET for a text/plain endpoint (the rendered run trace): same auth and error shaping, raw string body. */
export async function getText(path: string, signal?: AbortSignal): Promise<string> {
  return (await getRaw(path, "text/plain", undefined, signal)).text();
}

/**
 * GET for an endpoint that serves a file (a workbook, an archive): same auth and error shaping, the body as a Blob of the
 * type the server named. A refusal is an ApiError, as from every other call, never a file holding the problem.
 */
export async function getBlob(path: string, query?: QueryParams, signal?: AbortSignal): Promise<Blob> {
  return (await getRaw(path, "*/*", query, signal)).blob();
}

/** A GET whose body is not JSON, answered: the module headers, the token, the session and rate-limit handling, and a refusal as an ApiError. */
async function getRaw(path: string, accept: string, query: QueryParams | undefined, signal: AbortSignal | undefined): Promise<Response> {
  const base = runtimeConfig().apiBaseUrl;
  const url = new URL(`${base}${path}`);
  if (query) {
    for (const [key, value] of Object.entries(query)) {
      if (value !== null && value !== undefined && value !== "") {
        url.searchParams.set(key, String(value));
      }
    }
  }

  const call: RequestCall = { method: "GET", path: callPath(path) };
  const send = async (recovered: Readonly<Record<string, string>> | null): Promise<Response> => {
    const headers: Record<string, string> = { Accept: accept };
    addModuleHeaders(headers, call);
    for (const [name, value] of Object.entries(recovered ?? {})) {
      setModuleHeader(headers, name, value);
    }
    if (currentToken) {
      headers.Authorization = `Bearer ${currentToken}`;
    }

    const answered = await transport(url, { method: "GET", headers, signal: signal ?? null });
    noteAnswer(answered, true);
    return answered;
  };

  let response = await send(null);
  if (!response.ok) {
    const refused = await toApiError(response);
    const recovered = await recoveryHeaders(refused, call);
    if (recovered === null) {
      throw refused;
    }

    response = await send(recovered);
    if (!response.ok) {
      throw await toApiError(response);
    }
  }

  return response;
}

// ---- Server-Sent Events ---------------------------------------------------------------------------------------------

/** One parsed SSE frame: the event name (default "message") and the joined data payload. */
export interface SseFrame {
  event: string;
  data: string;
}

/**
 * Opens an authenticated SSE stream and invokes `onFrame` for every frame until the server closes it or the
 * signal aborts. Built on fetch (not EventSource) so the bearer token travels in the Authorization header like
 * every other call, and a 429 pauses the page as any other call's does; the caller owns reconnect policy
 * (followStream.ts). Heartbeat comments are consumed silently. Resolves when the server ends the stream; rejects with
 * an AbortError on cancellation and an ApiError on a failed handshake.
 * An action stream (the chat assistant's answer) POSTs a JSON body via `init`; plain tails default to GET.
 */
export async function streamSse(
  path: string,
  query: QueryParams | undefined,
  onFrame: (frame: SseFrame) => void,
  signal: AbortSignal,
  onOpen?: () => void,
  init?: { method?: "GET" | "POST"; body?: unknown },
): Promise<void> {
  const base = runtimeConfig().apiBaseUrl;
  const url = new URL(`${base}${path}`);
  if (query) {
    for (const [key, value] of Object.entries(query)) {
      if (value !== null && value !== undefined && value !== "") {
        url.searchParams.set(key, String(value));
      }
    }
  }

  const headers: Record<string, string> = { Accept: "text/event-stream" };
  addModuleHeaders(headers, { method: init?.method ?? "GET", path: callPath(path) });
  if (currentToken) {
    headers.Authorization = `Bearer ${currentToken}`;
  }
  if (init?.body !== undefined) {
    headers["Content-Type"] = "application/json";
  }

  const response = await transport(url, {
    method: init?.method ?? "GET",
    headers,
    body: init?.body !== undefined ? JSON.stringify(init.body) : undefined,
    signal,
  });
  noteAnswer(response, true);
  if (!response.ok) {
    throw await toApiError(response);
  }

  if (!response.body) {
    throw new ApiError(0, "Streaming unsupported", "The response exposes no readable body.", null);
  }

  // The handshake succeeded and the body is readable: the stream is genuinely open (a "live" indicator
  // flipped here is honest, unlike one set before the request).
  onOpen?.();

  const reader = response.body.getReader();
  const decoder = new TextDecoder();
  let buffer = "";
  for (;;) {
    const { done, value } = await reader.read();
    if (done) {
      return;
    }

    // The server writes LF; normalizing CRLF too keeps the parser correct behind any proxy that rewrites lines.
    buffer += decoder.decode(value, { stream: true }).replaceAll("\r\n", "\n");
    for (;;) {
      const separator = buffer.indexOf("\n\n");
      if (separator < 0) {
        break;
      }

      const frame = parseSseFrame(buffer.slice(0, separator));
      buffer = buffer.slice(separator + 2);
      if (frame !== null) {
        onFrame(frame);
      }
    }
  }
}

/**
 * Follows a live stream (a run's trace, a run group, an activity's trace) until the server sends its end, `signal` aborts,
 * or a refusal says asking again cannot help, connecting again as followStream.ts rules: after a wait that grows while
 * connecting keeps failing, and after the page's pause when it was refused for calling too often. `attempt` opens the
 * stream once (streamSse) and reads it until it closes, answering true when the end frame came.
 */
export function followLiveStream(
  attempt: (signal: AbortSignal, onOpen: () => void) => Promise<boolean>,
  signal: AbortSignal,
  connected: (open: boolean) => void,
): Promise<StreamOutcome> {
  return followStream({
    attempt,
    connected,
    // A call that never reached the control plane is an ApiError of status 0: no status answered it.
    statusOf: (error) => (isApiError(error) && error.status > 0 ? error.status : null),
    pauseEnded: rateLimitLifted,
    sleep: (ms, aborted) => new Promise<void>((resolve) => {
      const done = () => {
        globalThis.clearTimeout(timer);
        aborted.removeEventListener("abort", done);
        resolve();
      };
      const timer = globalThis.setTimeout(done, ms);
      aborted.addEventListener("abort", done, { once: true });
    }),
  }, signal);
}

/** Parses one raw SSE frame; returns null for comment-only frames (heartbeats). */
function parseSseFrame(raw: string): SseFrame | null {
  let event = "message";
  const data: string[] = [];
  for (const line of raw.split("\n")) {
    if (line.startsWith(":")) {
      continue;
    }

    if (line.startsWith("event:")) {
      event = line.slice("event:".length).trim();
    } else if (line.startsWith("data:")) {
      data.push(line.slice("data:".length).trimStart());
    }
  }

  return data.length === 0 ? null : { event, data: data.join("\n") };
}

export function post<T>(path: string, body?: unknown): Promise<T> {
  return request<T>({ method: "POST", path, body });
}

/**
 * POST for a raw binary body (the chat voice recording): same auth and error shaping as every other
 * call, but the payload travels as-is under its own content type instead of JSON.
 */
export async function postBinary<T>(
  path: string,
  body: Blob,
  contentType: string,
  query?: QueryParams,
  signal?: AbortSignal,
): Promise<T> {
  const base = runtimeConfig().apiBaseUrl;
  const url = new URL(`${base}${path}`);
  if (query) {
    for (const [key, value] of Object.entries(query)) {
      if (value !== null && value !== undefined && value !== "") {
        url.searchParams.set(key, String(value));
      }
    }
  }

  const headers: Record<string, string> = { Accept: "application/json", "Content-Type": contentType };
  addModuleHeaders(headers, { method: "POST", path: callPath(path) });
  if (currentToken) {
    headers.Authorization = `Bearer ${currentToken}`;
  }

  const response = await transport(url, { method: "POST", headers, body, signal: signal ?? null });
  noteAnswer(response, true);
  if (!response.ok) {
    throw await toApiError(response);
  }

  const text = await response.text();
  return (text.length > 0 ? (JSON.parse(text) as T) : (undefined as T));
}

export function put<T>(path: string, body?: unknown): Promise<T> {
  return request<T>({ method: "PUT", path, body });
}

export function del<T>(path: string): Promise<T> {
  return request<T>({ method: "DELETE", path });
}

export function postAnonymous<T>(path: string, body: unknown): Promise<T> {
  return request<T>({ method: "POST", path, body, anonymous: true });
}

export function getAnonymous<T>(path: string): Promise<T> {
  return request<T>({ method: "GET", path, anonymous: true });
}
