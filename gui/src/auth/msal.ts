import {
  AuthError,
  InteractionRequiredAuthError,
  PublicClientApplication,
  type AccountInfo,
  type AuthenticationResult,
} from "@azure/msal-browser";
import type { EntraProviderInfo } from "../api/types";
import {
  EntraAccessError,
  encodeEntraAccessState,
  entraAccessMessage,
  entraAccessReason,
  type EntraAccessRequest,
  type EntraAccessToken,
} from "./entraAccess";
import {
  decodeEntraSignInState,
  encodeEntraSignInState,
  entraLoginHint,
  entraSignInFailureMessage,
  isAbandonedSignIn,
  type EntraSignInState,
} from "./entraSignIn";

// MSAL is created lazily from the providers discovery response (GET /auth/providers), so the SPA needs no
// build-time Entra configuration: the control plane is the single source of the tenant/client ids.

let instance: PublicClientApplication | null = null;
let instanceKey = "";

/** The openid/profile/email scopes are all the exchange needs: the control plane reads oid, preferred_username, name,
 * and email from the ID token. */
const SIGN_IN_SCOPES = ["openid", "profile", "email"];

async function getInstance(entra: EntraProviderInfo): Promise<PublicClientApplication> {
  if (!entra.enabled || !entra.clientId || !entra.authority) {
    throw new Error("Entra sign-in is not enabled on this control plane.");
  }

  const key = `${entra.clientId}|${entra.authority}`;
  if (!instance || instanceKey !== key) {
    instance = new PublicClientApplication({
      auth: {
        clientId: entra.clientId,
        authority: entra.authority,
        // The GUI origin is the redirect URI every app registration names. Entra's answer loads it in this tab, where
        // the bootstrap holds the answer for the login page (finishEntraSignIn) instead of starting the workbench there.
        redirectUri: window.location.origin,
      },
      cache: {
        // Session-scoped, matching how the SQLFlow token itself is held. The tab that leaves for Microsoft's sign-in
        // is the one Entra's answer returns to, so the request MSAL keeps for it is still there.
        cacheLocation: "sessionStorage",
      },
    });
    await instance.initialize();
    instanceKey = key;
  }

  return instance;
}

/**
 * An MSAL failure as the sign-in page shows it: MSAL's own failures carry only a code and a documentation link, so
 * they are described by code, and anything else (an error of the GUI's own) passes through as it is.
 */
function describeSignInFailure(error: unknown): unknown {
  if (error instanceof AuthError) {
    return new Error(entraSignInFailureMessage(error.errorCode, error.message), { cause: error });
  }

  return error;
}

/**
 * Settles a sign-in an earlier page load left marked in progress, since MSAL refuses another while one is. A redirect
 * that never came back (Back on a page the browser loaded again) is settled by handling this load, which carries no
 * answer. One whose request is gone from the tab (isAbandonedSignIn) is reported as a failure MSAL has already cleared,
 * and is let go so the sign-in asked for now can start.
 */
async function settleEarlierSignIn(msal: PublicClientApplication): Promise<void> {
  try {
    await msal.handleRedirectPromise({ navigateToLoginRequestUrl: false });
  } catch (error) {
    if (!(error instanceof AuthError && isAbandonedSignIn(error.errorCode))) {
      throw error;
    }
  }
}

/**
 * Starts the interactive Entra sign-in (auth code + PKCE under the hood) in this tab: the page leaves for Microsoft's
 * sign-in, and Entra answers by loading the GUI's origin again, carrying `state` back with it. Naming the account
 * (`loginHint`) lets Entra sign it in without asking which account to use when the browser already holds it, as Edge
 * does for the account Windows is signed in with. The returned promise only ever rejects: when the page could not
 * leave, or when the person comes back from Microsoft's page with the browser's Back button.
 */
export async function startEntraSignIn(
  entra: EntraProviderInfo,
  loginHint: string | undefined,
  state: EntraSignInState,
): Promise<never> {
  try {
    const msal = await getInstance(entra);
    await settleEarlierSignIn(msal);
    await msal.loginRedirect({ scopes: SIGN_IN_SCOPES, loginHint, state: encodeEntraSignInState(state) });
  } catch (error) {
    throw describeSignInFailure(error);
  }

  // MSAL settles a redirect only when the navigation was stopped, so the page is still here and nothing signed in.
  throw new Error("The browser stayed on this page instead of opening Microsoft's sign-in. Sign in again.");
}

/** A finished Entra sign-in: the ID token to exchange at POST /auth/exchange, and the state the sign-in started with. */
export interface EntraSignIn {
  idToken: string;
  state: EntraSignInState;
}

/**
 * Finishes the sign-in Entra answered (the answer the bootstrap held, see holdEntraSignInAnswer): MSAL matches it to the
 * request this tab sent and redeems its code for the ID token.
 */
export async function finishEntraSignIn(entra: EntraProviderInfo, answer: string): Promise<EntraSignIn> {
  let result: AuthenticationResult | null;
  try {
    const msal = await getInstance(entra);
    result = await msal.handleRedirectPromise({ hash: answer, navigateToLoginRequestUrl: false });
  } catch (error) {
    throw describeSignInFailure(error);
  }

  if (result === null) {
    // MSAL keeps no request this answer belongs to: the sign-in was started in another tab, or already finished.
    throw new Error("Microsoft answered a sign-in this tab is not waiting for. Sign in again.");
  }

  if (!result.idToken) {
    throw new Error("Entra sign-in completed without an ID token; cannot exchange it for a SQLFlow session.");
  }

  return { idToken: result.idToken, state: decodeEntraSignInState(result.state) };
}

/**
 * A fresh Entra ID token for the person signed in as `username`, for a session's renewal (the control plane reads the app
 * roles it carries): MSAL redeems the refresh token this tab holds for one, else a hidden frame gets one from the browser's
 * Microsoft session, naming the account. Rejects when neither can, without leaving the page: the renewal then goes on with
 * the role the last sign-in gave.
 */
export async function refreshEntraIdToken(entra: EntraProviderInfo, username: string): Promise<string> {
  const msal = await getInstance(entra);
  await accessSettled;
  const account = accountOf(msal, username);
  if (account !== null) {
    try {
      const refreshed = await msal.acquireTokenSilent({ scopes: SIGN_IN_SCOPES, account, forceRefresh: true });
      if (refreshed.idToken) {
        return refreshed.idToken;
      }
    } catch (error) {
      if (!(error instanceof InteractionRequiredAuthError)) {
        throw describeAccessFailure(error);
      }
      // The refresh token is gone or not enough: the browser's Microsoft session may still answer, below.
    }
  }

  const loginHint = entraLoginHint(username);
  if (loginHint === undefined) {
    throw new EntraAccessError("unavailable", `${username} is not a Microsoft account, so Microsoft has no identity token to give for it.`);
  }

  let silent: AuthenticationResult;
  try {
    silent = await msal.ssoSilent({ scopes: SIGN_IN_SCOPES, loginHint });
  } catch (error) {
    throw describeAccessFailure(error);
  }

  if (!silent.idToken) {
    throw new EntraAccessError("failed", entraAccessMessage("failed", null, "Microsoft answered without an ID token."));
  }

  return silent.idToken;
}

// ---- Tokens for the APIs a module reaches on the person's behalf ---------------------------------------------------------

/**
 * The redirect for a token whose answer this page load brought, finished before any token is asked for: MSAL refuses a
 * silent request while one it started in this tab is still open.
 */
let accessSettled: Promise<void> = Promise.resolve();

/** The account MSAL holds for the person signed in, by their sign-in name; null when it holds none for them. */
function accountOf(msal: PublicClientApplication, username: string): AccountInfo | null {
  const name = username.trim().toLowerCase();
  return msal.getAllAccounts().find((account) => account.username.trim().toLowerCase() === name) ?? null;
}

/** A failure to get a token, as the reason a page acts on and the words a person reads. */
function describeAccessFailure(error: unknown): EntraAccessError {
  if (error instanceof EntraAccessError) {
    return error;
  }

  if (error instanceof AuthError) {
    const detail = error.errorMessage || error.message;
    const reason = error instanceof InteractionRequiredAuthError ? "sign-in-needed" : entraAccessReason(error.errorCode, detail);
    return new EntraAccessError(reason, entraAccessMessage(reason, error.errorCode, detail), error.errorCode);
  }

  const detail = error instanceof Error ? error.message : String(error);
  return new EntraAccessError("failed", entraAccessMessage("failed", null, detail));
}

/** The token MSAL answered with, refused when it carries none. */
function tokenOf(result: AuthenticationResult): EntraAccessToken {
  if (!result.accessToken) {
    throw new EntraAccessError("failed", entraAccessMessage("failed", null, "Microsoft answered without an access token."));
  }

  const expires = result.expiresOn?.getTime() ?? Date.now() + 5 * 60_000;
  return { accessToken: result.accessToken, expiresOnMs: expires };
}

/**
 * A token for `request` for the person signed in as `username`: the one MSAL holds while it has time left, else one MSAL
 * gets with the refresh token this tab holds, else one a hidden frame gets from the browser's Microsoft session, naming
 * the account so no other is picked. Rejects with an EntraAccessError: `sign-in-needed` when only a page of Microsoft's
 * own will do (startEntraAccessSignIn), `refused` when Entra will not issue it at all.
 */
export async function acquireEntraAccess(entra: EntraProviderInfo, request: EntraAccessRequest, username: string): Promise<EntraAccessToken> {
  if (request.scopes.length === 0) {
    throw new EntraAccessError("failed", "A token is asked for no scope.");
  }

  let msal: PublicClientApplication;
  try {
    msal = await getInstance(entra);
    await accessSettled;
  } catch (error) {
    throw describeAccessFailure(error);
  }

  const scopes = [...request.scopes];
  const authority = request.authority ?? undefined;
  const account = accountOf(msal, username);
  if (account !== null) {
    try {
      // MSAL answers from a held token only while it has more than its renewal offset left, and asks again otherwise.
      return tokenOf(await msal.acquireTokenSilent({ scopes, account, authority, forceRefresh: request.forceRefresh === true }));
    } catch (error) {
      if (!(error instanceof InteractionRequiredAuthError)) {
        throw describeAccessFailure(error);
      }
      // The refresh token is gone or not enough: the browser's Microsoft session may still answer, below.
    }
  }

  const loginHint = entraLoginHint(username);
  if (loginHint === undefined) {
    throw new EntraAccessError("unavailable", `${username} is not a Microsoft account, so Microsoft has no token to give for it.`);
  }

  try {
    return tokenOf(await msal.ssoSilent({ scopes, loginHint, authority }));
  } catch (error) {
    throw describeAccessFailure(error);
  }
}

/**
 * Leaves for Microsoft in this tab to get a token for `request` as `username`, consenting where Microsoft asks, and comes
 * back to `returnTo`: the bootstrap holds the answer and finishEntraAccessSignIn finishes it, with the session untouched.
 * The returned promise only ever rejects: when the page could not leave.
 */
export async function startEntraAccessSignIn(
  entra: EntraProviderInfo,
  request: EntraAccessRequest,
  username: string,
  returnTo: string,
): Promise<never> {
  try {
    const msal = await getInstance(entra);
    await settleEarlierSignIn(msal);
    await msal.acquireTokenRedirect({
      scopes: [...request.scopes],
      authority: request.authority ?? undefined,
      loginHint: entraLoginHint(username),
      state: encodeEntraAccessState(returnTo),
    });
  } catch (error) {
    throw describeAccessFailure(error);
  }

  throw new EntraAccessError("failed", "The browser stayed on this page instead of opening Microsoft's sign-in. Try again.");
}

/**
 * Finishes the redirect for a token Entra answered (the answer the bootstrap held): MSAL matches it to the request this
 * tab sent and keeps the token, so the page's next ask is answered from it. A token asked for meanwhile waits on this.
 */
export function finishEntraAccessSignIn(entra: EntraProviderInfo, answer: string): Promise<void> {
  const finishing = (async () => {
    const msal = await getInstance(entra);
    const result = await msal.handleRedirectPromise({ hash: answer, navigateToLoginRequestUrl: false });
    if (result === null) {
      throw new EntraAccessError("failed", "Microsoft answered a request this tab is not waiting for. Try again.");
    }
  })();
  // Whatever it ends in, a later ask goes ahead: a failed finish leaves the token to be asked for again.
  accessSettled = finishing.catch(() => undefined);
  return finishing.catch((error: unknown) => {
    throw describeAccessFailure(error);
  });
}

/** Forgets every account and token MSAL holds in this tab, so the next person signed in here is never given them. */
export async function forgetEntraAccounts(): Promise<void> {
  if (instance !== null) {
    await instance.clearCache();
  }
}
