import { createContext, useCallback, useContext, useEffect, useMemo, useRef, useState, type ReactNode } from "react";
import { isApiError, setAuthToken, setUnauthorizedHandler } from "../api/client";
import { authApi } from "../api/endpoints";
import type { EntraProviderInfo } from "../api/types";
import { EntraAccessError, noteEntraAccessFailure, setEntraAccess, takeEntraAccessAnswer } from "./entraAccess";
import type { EntraSignInState } from "./entraSignIn";
import { saveLoginPrefs } from "./loginPrefs";
import { holdsScope } from "./scopes";
import {
  acquireEntraAccess,
  finishEntraAccessSignIn,
  finishEntraSignIn,
  forgetEntraAccounts,
  refreshEntraIdToken,
  startEntraAccessSignIn,
  startEntraSignIn,
} from "./msal";

/** The signed-in session as the GUI holds it. The token also lives in the API client for request headers. */
export interface Session {
  token: string;
  subject: string;
  /** The user's role; null for a bootstrap-secret session (which has scopes but no user behind it). */
  role: string | null;
  scopes: string[];
  expiresAtMs: number;
  /** Where the account signs in (`local` or `entra`); null for the bootstrap session and a session stored before the
   * control plane said. An Entra session renews with a fresh Entra ID token, so a role change in Entra lands at the roll. */
  provider: string | null;
  /** Which storage backer holds this session, and so whether it outlives the tab. Derived from where it was found
   * on restore rather than trusted from the stored payload. */
  remember: boolean;
  /** Whether this session may roll onto a fresh token. True for a user-backed sign-in; false for the break-glass
   * bootstrap session, which the server refuses to renew and which is meant to lapse. */
  renewable: boolean;
}

/** A session as the sign-in paths build it, before the provider stamps on how it is stored and whether it rolls. */
type NewSession = Omit<Session, "remember" | "renewable">;

// The token is rolled well before it lapses, so a working session never dies under the user. The server caps the
// total rolling age (30 days from the actual sign-in by default); past that, renewal is refused and a real sign-in
// is the only way back in.
const RENEW_LEAD_MS = 5 * 60_000;
/** A renewal that failed on transport (offline, a server blip) retries this often: the token in hand still works,
 * so there is time to keep trying rather than throwing the user out over one bad request. */
const RENEW_RETRY_MS = 60_000;
/** This close to expiry the session is treated as gone: too little runway left to trust a renewal round trip. */
const RENEW_FLOOR_MS = 30_000;
/** No scheduled roll ever lands sooner than this. Only bites when a deployment configures an access-token life
 * shorter than the renew lead, where the lead alone would want to roll immediately and every fresh token would want
 * the same again: this turns that spin into a steady cadence. */
const RENEW_MIN_DELAY_MS = 60_000;

interface AuthContextValue {
  session: Session | null;
  /** Set when the previous session ended involuntarily (expiry or a 401), so the login page can say why. */
  sessionEndedReason: string | null;
  hasScope: (scope: string) => boolean;
  loginLocal: (username: string, password: string, remember: boolean) => Promise<void>;
  /** Leaves for Microsoft's sign-in in this tab; the promise only ever rejects (see startEntraSignIn). */
  loginEntra: (entra: EntraProviderInfo, loginHint: string | undefined, state: EntraSignInState) => Promise<never>;
  /** Finishes the sign-in Entra answered and begins its session; resolves to where the sign-in was asked for from. */
  completeLoginEntra: (entra: EntraProviderInfo, answer: string) => Promise<string>;
  loginBootstrap: (secret: string) => Promise<void>;
  logout: () => void;
}

const AuthContext = createContext<AuthContextValue | null>(null);

const STORAGE_KEY = "sqlflow.session";

// The token lives in memory plus one web-storage backer, chosen at login time:
//   - sessionStorage (default): an F5 keeps the session, but closing the tab ends it.
//   - localStorage ("Keep me signed in on this device"): the session survives a browser restart, and rolls onto a
//     fresh token whenever SQLFlow is opened, so the device stays signed in up to the server's absolute cap. This
//     is the more exposed posture (readable across restarts by any script on the origin), so it is opt-in per
//     sign-in rather than the default.
// The bootstrap secret / password never persists anywhere. Whichever backer is not in use is always cleared, so a
// session never lingers in both.
// Each backer paired with the "remember" posture it represents. Built on call, never at module scope: web storage is
// only reachable once there is a document, and touching it at import time would fault before the app can render.
function backerPairs(): ReadonlyArray<readonly [Storage, boolean]> {
  return [
    [window.localStorage, true],
    [window.sessionStorage, false],
  ];
}

function backers(): Storage[] {
  return backerPairs().map(([store]) => store);
}

function restoreSession(): Session | null {
  for (const [store, remember] of backerPairs()) {
    try {
      const raw = store.getItem(STORAGE_KEY);
      if (!raw) {
        continue;
      }

      const parsed = JSON.parse(raw) as Session;
      if (!parsed.token || typeof parsed.expiresAtMs !== "number" || parsed.expiresAtMs <= Date.now()) {
        store.removeItem(STORAGE_KEY);
        continue;
      }

      // Both flags are derived, never read back from the payload: which store held it is what "remember" means, and
      // only a user-backed session (one with a role behind it) is one the server will roll.
      return { ...parsed, provider: parsed.provider ?? null, remember, renewable: parsed.role !== null };
    } catch {
      store.removeItem(STORAGE_KEY);
    }
  }

  return null;
}

/**
 * A fresh Entra ID token for the person an Entra session belongs to, so its roll takes the role their app roles map to
 * now; undefined when Microsoft gives none silently (no Microsoft sign-in left in the browser, sign-in off), and the roll
 * then keeps the role the last sign-in gave. The reason is logged, since the session itself goes on.
 */
async function freshEntraIdToken(subject: string): Promise<string | undefined> {
  try {
    const { entra } = await authApi.providers();
    if (!entra.enabled) {
      return undefined;
    }

    return await refreshEntraIdToken(entra, subject);
  } catch (error) {
    console.warn("The session renews without a fresh Microsoft identity token, so it keeps the role its last sign-in gave.", error);
    return undefined;
  }
}

export function AuthProvider({ children }: { children: ReactNode }) {
  const [session, setSession] = useState<Session | null>(() => {
    const restored = restoreSession();
    setAuthToken(restored?.token ?? null);
    return restored;
  });
  const [sessionEndedReason, setSessionEndedReason] = useState<string | null>(null);
  // Whether this page load's opening roll is settled. A session restored from storage is rolled once as soon as the
  // app loads; a token that just came from the server (a fresh sign-in) needs no such roll. Set only once an outcome
  // lands, never when one is merely started, so an attempt abandoned mid-flight is retried rather than lost.
  const rolledOnLoad = useRef(session === null);

  const endSession = useCallback((reason: string | null) => {
    for (const store of backers()) {
      store.removeItem(STORAGE_KEY);
    }
    // The Microsoft accounts and tokens this tab holds were the person's: whoever signs in next here gets none of them.
    void forgetEntraAccounts().catch((error: unknown) => {
      console.error("The Microsoft accounts this tab holds could not be forgotten.", error);
    });
    // Whatever comes next is a fresh sign-in holding a fresh token: nothing left to roll on this load.
    rolledOnLoad.current = true;
    setAuthToken(null);
    setSession(null);
    setSessionEndedReason(reason);
  }, []);

  const beginSession = useCallback((next: NewSession, remember: boolean, renewable: boolean) => {
    const full: Session = { ...next, remember, renewable };
    const [persistent, ephemeral] = remember
      ? [window.localStorage, window.sessionStorage]
      : [window.sessionStorage, window.localStorage];
    ephemeral.removeItem(STORAGE_KEY);
    persistent.setItem(STORAGE_KEY, JSON.stringify(full));

    // What the next sign-in prefills, recorded here rather than at the form: the subject is the server's answer to
    // who this is, so an Entra sign-in (which types no username) is covered by the same line as a local one, and a
    // local one records the account's canonical name rather than whichever casing was typed. `renewable` is exactly
    // the user-backed test: the break-glass session has no name worth offering back and leaves no trace.
    if (renewable) {
      saveLoginPrefs({ username: full.subject, remember });
    }

    setAuthToken(full.token);
    setSession(full);
    setSessionEndedReason(null);
  }, []);

  // A redirect for a module's token that Entra answered in this tab (the bootstrap held the answer): finished once, as the
  // GUI starts, so the page the person came back to finds the token. How it ended is kept for that page to say.
  useEffect(() => {
    const answer = takeEntraAccessAnswer();
    if (answer === null) {
      return;
    }

    void (async () => {
      try {
        const { entra } = await authApi.providers();
        await finishEntraAccessSignIn(entra, answer);
      } catch (error) {
        noteEntraAccessFailure(error);
      }
    })();
  }, []);

  // A module asks for a token for an API it reaches on the person's behalf (entraAccess.ts) as the person signed in, through
  // the Microsoft sign-in the control plane names. Only a user-backed session has a person to ask as.
  const accessSubject = session?.renewable === true ? session.subject : null;
  useEffect(() => {
    if (accessSubject === null) {
      setEntraAccess(null);
      return;
    }

    let providers: Promise<EntraProviderInfo> | null = null;
    const microsoft = async (): Promise<EntraProviderInfo> => {
      providers ??= authApi.providers().then((answer) => answer.entra);
      let entra: EntraProviderInfo;
      try {
        entra = await providers;
      } catch (error) {
        // Read again on the next ask rather than keep the failure.
        providers = null;
        throw new EntraAccessError("failed", `How this control plane signs people in could not be read: ${error instanceof Error ? error.message : String(error)}`);
      }

      if (!entra.enabled) {
        throw new EntraAccessError("unavailable", "This control plane does not sign people in with Microsoft, so there is no Microsoft token to ask for.");
      }

      return entra;
    };
    setEntraAccess({
      token: async (request) => acquireEntraAccess(await microsoft(), request, accessSubject),
      signIn: async (request, returnTo) => startEntraAccessSignIn(await microsoft(), request, accessSubject, returnTo),
    });
    return () => setEntraAccess(null);
  }, [accessSubject]);

  // A 401 on an authenticated call means the token no longer works (expired or the signing key rotated).
  useEffect(() => {
    setUnauthorizedHandler(() => endSession("Your session is no longer valid; sign in again."));
    return () => setUnauthorizedHandler(null);
  }, [endSession]);

  // Keep the session alive by rolling its token, rather than watching it die. One issued token stays short-lived
  // (so a leaked one is short-lived too) while the person behind it stays signed in for as long as they keep using
  // SQLFlow, up to the server's absolute cap.
  useEffect(() => {
    if (!session) {
      return;
    }

    let cancelled = false;
    let inFlight = false;
    let timer: number | null = null;

    const clear = () => {
      if (timer !== null) {
        window.clearTimeout(timer);
        timer = null;
      }
    };

    const later = (ms: number) => {
      clear();
      timer = window.setTimeout(() => void attempt(), Math.max(0, ms));
    };

    const attempt = async () => {
      // The timer and the visibility check can both want a roll at once; one in flight is enough.
      if (cancelled || inFlight) {
        return;
      }

      // Too little runway left for a round trip to be worth trusting: the session is over.
      const untilFloor = session.expiresAtMs - RENEW_FLOOR_MS - Date.now();
      if (untilFloor <= 0) {
        endSession("Your session expired; sign in again.");
        return;
      }

      inFlight = true;
      try {
        const response = await authApi.renew(session.provider === "entra" ? await freshEntraIdToken(session.subject) : undefined);
        if (cancelled) {
          return;
        }

        rolledOnLoad.current = true;
        // The roll re-reads the account server-side, so a role or scope change lands here too.
        beginSession({
          token: response.accessToken,
          subject: response.subject,
          role: response.role,
          scopes: response.scopes,
          expiresAtMs: Date.now() + response.expiresIn * 1000,
          provider: response.provider ?? null,
        }, session.remember, true);
      } catch (error) {
        if (cancelled) {
          return;
        }

        // 401: past the absolute cap, or the account was deactivated. The client's own 401 handler has already
        // ended the session, so there is nothing to add here.
        if (isApiError(error) && error.status === 401) {
          return;
        }

        // 403: the server refuses to roll this credential at all. Nothing to retry.
        if (isApiError(error) && error.status === 403) {
          endSession("Your session ended; sign in again.");
          return;
        }

        // Anything else is transport (offline, a blip, a rate-limit pause): the token in hand is still valid, so
        // keep trying against the runway that is left instead of signing the user out over one failed request.
        later(Math.min(RENEW_RETRY_MS, untilFloor));
      } finally {
        inFlight = false;
      }
    };

    if (!session.renewable) {
      // The break-glass session never rolls: end it when its token lapses, as before. Deliberately not routed
      // through attempt(), which would spend a request learning what this flag already says.
      timer = window.setTimeout(
        () => endSession("Your session expired; sign in again."),
        Math.max(0, session.expiresAtMs - RENEW_FLOOR_MS - Date.now()),
      );
      return () => {
        cancelled = true;
        clear();
      };
    }

    if (rolledOnLoad.current) {
      later(Math.max(session.expiresAtMs - RENEW_LEAD_MS - Date.now(), RENEW_MIN_DELAY_MS));
    } else {
      // Rolling on load is what makes "keep me signed in on this device" hold overnight: a timer only fires while a
      // tab is open, so the window has to reset when SQLFlow is opened, not just while it is being watched.
      void attempt();
    }

    // A machine that slept does not fire its timers on schedule, and a backgrounded tab has its timers throttled.
    // Re-check on the way back so a session is not lost to a closed lid.
    const onVisible = () => {
      if (document.visibilityState === "visible" && Date.now() >= session.expiresAtMs - RENEW_LEAD_MS) {
        void attempt();
      }
    };

    document.addEventListener("visibilitychange", onVisible);
    return () => {
      cancelled = true;
      clear();
      document.removeEventListener("visibilitychange", onVisible);
    };
  }, [session, endSession, beginSession]);

  const loginLocal = useCallback(async (username: string, password: string, remember: boolean) => {
    const response = await authApi.login(username, password);
    beginSession({
      token: response.accessToken,
      subject: response.subject,
      role: response.role,
      scopes: response.scopes,
      expiresAtMs: Date.now() + response.expiresIn * 1000,
      provider: response.provider ?? null,
    }, remember, true);
  }, [beginSession]);

  const completeLoginEntra = useCallback(async (entra: EntraProviderInfo, answer: string) => {
    const signIn = await finishEntraSignIn(entra, answer);
    const response = await authApi.exchange(signIn.idToken);
    beginSession({
      token: response.accessToken,
      subject: response.subject,
      role: response.role,
      scopes: response.scopes,
      expiresAtMs: Date.now() + response.expiresIn * 1000,
      provider: response.provider ?? "entra",
    }, signIn.state.remember, true);
    return signIn.state.returnTo;
  }, [beginSession]);

  const loginBootstrap = useCallback(async (secret: string) => {
    // The bootstrap secret is the root credential: request every person's scope it grants (the node scope is fleet
    // traffic, not a person's). A break-glass session is never persisted across a browser restart, so it always uses
    // the ephemeral (sessionStorage) backer, and it never rolls: it is meant to lapse and be re-presented deliberately.
    const scopes = ["read", "operate", "author", "admin"];
    const response = await authApi.bootstrapToken(secret, scopes);
    beginSession({
      token: response.accessToken,
      subject: "bootstrap",
      role: null,
      scopes,
      expiresAtMs: Date.now() + response.expiresIn * 1000,
      provider: null,
    }, false, false);
  }, [beginSession]);

  const logout = useCallback(() => endSession(null), [endSession]);

  const value = useMemo<AuthContextValue>(() => ({
    session,
    sessionEndedReason,
    // The session's own scopes, as the control plane's policies read them from its token: a viewer reads, an operator
    // also runs and authors, and an admin also administers. An action the session's role does not carry is left out
    // rather than offered and then refused.
    hasScope: (scope: string) => holdsScope(session?.scopes, scope),
    loginLocal,
    // Starting a sign-in touches no session: the page leaves, and completeLoginEntra begins the session on its return.
    loginEntra: startEntraSignIn,
    completeLoginEntra,
    loginBootstrap,
    logout,
  }), [session, sessionEndedReason, loginLocal, completeLoginEntra, loginBootstrap, logout]);

  return <AuthContext.Provider value={value}>{children}</AuthContext.Provider>;
}

/** Who a host says is signed in (embed/): the session's person, without what a browser's own sign-in keeps. */
export interface HostedIdentity {
  subject: string;
  role: string | null;
  scopes: string[];
}

/** The ways of signing in a browser tab has, which a hosted page does not: its host signs the person in. */
function hostSignsIn(): Promise<never> {
  return Promise.reject(new Error("This page is signed in by what hosts it; sign in there."));
}

/**
 * The session of a page its host signs in (embed/): who the host says is signed in, with a placeholder where the token
 * would be, since the host presents the credential on every call it carries. Nothing is kept in the browser's storage
 * and nothing is renewed here: both are the host's, and so is signing out. The entry that renders this gives the API
 * client the placeholder and the 401 handler before the first render, as AuthProvider does for a browser's session.
 */
export function HostedAuthProvider({ identity, token, onSignOut, children }: {
  /** Who the host says is signed in; null while nobody is. */
  identity: HostedIdentity | null;
  /** The placeholder the API client presents, which the host replaces with the person's credential. */
  token: string;
  /** Asks the host to sign the person out. */
  onSignOut: () => void;
  children: ReactNode;
}) {
  const value = useMemo<AuthContextValue>(() => {
    const session: Session | null = identity === null
      ? null
      : {
        token,
        subject: identity.subject,
        role: identity.role,
        scopes: identity.scopes,
        // The host keeps the credential alive and says when it ends, so the session here never lapses by the clock.
        expiresAtMs: Number.MAX_SAFE_INTEGER,
        provider: null,
        remember: false,
        renewable: false,
      };
    return {
      session,
      sessionEndedReason: null,
      // The scopes the host says the person holds, read as a browser's session reads its own.
      hasScope: (scope: string) => holdsScope(session?.scopes, scope),
      loginLocal: hostSignsIn,
      loginEntra: hostSignsIn,
      completeLoginEntra: hostSignsIn,
      loginBootstrap: hostSignsIn,
      logout: onSignOut,
    };
  }, [identity, token, onSignOut]);

  return <AuthContext.Provider value={value}>{children}</AuthContext.Provider>;
}

export function useAuth(): AuthContextValue {
  const context = useContext(AuthContext);
  if (!context) {
    throw new Error("useAuth must be used inside AuthProvider.");
  }

  return context;
}
