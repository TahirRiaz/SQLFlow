import { useCallback, useEffect, useState, type FormEvent } from "react";
import { Navigate, useSearchParams } from "react-router-dom";
import { queryOptions, useQuery, useQueryClient } from "@tanstack/react-query";
import { ChevronDown, CircleAlert, Info, Loader2 } from "lucide-react";
import { Alert, AlertDescription, AlertTitle } from "@/components/ui/alert";
import { Button } from "@/components/ui/button";
import { Checkbox } from "@/components/ui/checkbox";
import { Collapsible, CollapsibleContent, CollapsibleTrigger } from "@/components/ui/collapsible";
import { Input } from "@/components/ui/input";
import { Label } from "@/components/ui/label";
import { authApi } from "../api/endpoints";
import { isApiError } from "../api/client";
import { CorrelationError } from "../components/CorrelationError";
import { AppearanceControl } from "../layout/workbench/AppearanceControl";
import { useAuth } from "./AuthContext";
import { entraLoginHint, sameAppPath, takeEntraSignInAnswer } from "./entraSignIn";
import { branding } from "../modules/branding";
import { readLoginPrefs } from "./loginPrefs";
import { BrandPanel, Lockup } from "./BrandPanel";
import { BRAND_FIELD } from "./loginStreamLanes";

/** Which sign-in path is in flight, so only the button that started the work shows the spinner. */
type BusyAction = "local" | "entra" | "bootstrap" | null;

/** Which sign-in methods the control plane offers, read by the form and by finishing an Entra sign-in alike. */
const providersQuery = queryOptions({ queryKey: ["auth", "providers"], queryFn: authApi.providers, staleTime: 60_000 });

/** The Microsoft four-square mark, per their sign-in branding guidelines. */
function MicrosoftMark() {
  return (
    <svg className="size-4" viewBox="0 0 21 21" aria-hidden="true">
      <rect x="1" y="1" width="9" height="9" fill="#f25022" />
      <rect x="11" y="1" width="9" height="9" fill="#7fba00" />
      <rect x="1" y="11" width="9" height="9" fill="#00a4ef" />
      <rect x="11" y="11" width="9" height="9" fill="#ffb900" />
    </svg>
  );
}

/**
 * The sign-in page, the one surface that renders outside the workbench shell: the brand panel on wide screens, and the
 * sign-in form on the editor background beside it (under a navy band carrying the lockup on narrow screens).
 * Username/password for the product's regular users, "Sign in with Microsoft" when the control plane has Entra enabled,
 * and the break-glass bootstrap secret tucked behind an expander when one is configured. Which options render is driven
 * by GET /auth/providers, so this page never guesses the server's configuration. "Sign in with Microsoft" leaves for
 * Microsoft's sign-in in this tab, and Entra's answer brings the page back here to finish it.
 */
export default function LoginPage() {
  const brand = branding();
  const { session, sessionEndedReason, loginLocal, loginEntra, completeLoginEntra, loginBootstrap } = useAuth();
  const [params] = useSearchParams();
  const returnTo = decodeReturnTo(params.get("returnTo"));
  const queryClient = useQueryClient();

  const providers = useQuery(providersQuery);

  // Read once per mount, not on every render: the stored values seed the form, and from then on the form is the
  // truth. `prefs` is kept so focus can land on the field that is actually still empty.
  const [prefs] = useState(readLoginPrefs);
  const [username, setUsername] = useState(prefs.username);
  const [password, setPassword] = useState("");
  const [remember, setRemember] = useState(prefs.remember);
  const [secret, setSecret] = useState("");
  const [busy, setBusy] = useState<BusyAction>(null);
  const [error, setError] = useState<unknown>(null);
  // Where a sign-in that ended in a session goes on to: set in the same render that ends its busy state.
  const [arrived, setArrived] = useState<string | null>(null);

  // A sign-in that ends in a session goes on to the page it was asked for from: returnTo, or, for an Entra sign-in,
  // the address its answer brought back. Leaving for Microsoft's sign-in ends in no session here; it only ever fails.
  const run = useCallback(async (action: Exclude<BusyAction, null>, work: () => Promise<string | void>) => {
    setBusy(action);
    setError(null);
    try {
      const destination = await work();
      setArrived(typeof destination === "string" ? destination : returnTo);
    } catch (caught) {
      setError(caught);
    } finally {
      setBusy(null);
    }
  }, [returnTo]);

  // Entra's answer to a sign-in this page started, which the bootstrap held when Entra loaded the GUI with it: finished
  // once, as the page opens, with the Microsoft button busy until the session begins or the failure shows.
  useEffect(() => {
    const answer = takeEntraSignInAnswer();
    if (answer === null) {
      return;
    }

    void run("entra", async () => {
      const { entra } = await queryClient.fetchQuery(providersQuery);
      return completeLoginEntra(entra, answer);
    });
  }, [run, queryClient, completeLoginEntra]);

  if (arrived !== null) {
    return <Navigate to={arrived} replace />;
  }

  // A visit with a session already open goes straight on. A sign-in in flight begins its session before it settles,
  // and goes on to where it ends instead: an Entra sign-in's address is not this page's returnTo.
  if (session && busy === null) {
    return <Navigate to={returnTo} replace />;
  }

  const anyBusy = busy !== null;

  // Every sign-in path records its own prefill from the server's answer, inside beginSession; nothing to do here.
  const submitLocal = (event: FormEvent) => {
    event.preventDefault();
    void run("local", () => loginLocal(username, password, remember));
  };

  const submitBootstrap = (event: FormEvent) => {
    event.preventDefault();
    void run("bootstrap", () => loginBootstrap(secret));
  };

  // While the control plane signs people in with Microsoft, a password is the administrator's break-glass account alone:
  // Microsoft's sign-in leads, and the password form waits behind an expander that says whose it is.
  const breakGlassOnly = providers.data?.localSignIn === "breakGlass" && providers.data.entra.enabled;

  const microsoftButton = providers.data?.entra.enabled && (
    <Button
      type="button"
      variant={breakGlassOnly ? "default" : "outline"}
      size="lg"
      className="w-full text-sm"
      disabled={anyBusy}
      // The username names the Microsoft account when it is one, so Entra signs it in without asking.
      onClick={() => void run("entra", () => (
        loginEntra(providers.data.entra, entraLoginHint(username), { remember, returnTo })
      ))}
      data-testid="login-entra"
    >
      {busy === "entra" ? <Loader2 className="animate-spin" /> : <MicrosoftMark />}
      Sign in with Microsoft
    </Button>
  );

  // The page is the product's first impression, so it is set on the brand's navy in both modes: the dark tokens apply
  // to everything on it, the form's controls included, whichever mode the workbench is in. It clips what the brand
  // panel's lights spill past the page's edges, and lets them spill toward the form.
  return (
    <div
      className="dark relative flex min-h-screen flex-col overflow-hidden text-[0.8125rem] text-foreground lg:flex-row"
      style={{ background: BRAND_FIELD }}
    >
      <BrandPanel />

      {/* The design and mode, picked before signing in when a module offers designs beside SQLFlow's (DESIGN.md 3.7). */}
      <div className="absolute top-4 right-4 z-10 sm:top-6 sm:right-6">
        <AppearanceControl place="sign-in" />
      </div>

      {/* The lockup on narrow screens, where the brand panel is hidden. */}
      <header className="px-6 pt-8 sm:px-10 lg:hidden">
        <Lockup logoClassName="h-8" />
      </header>

      <main className="relative flex min-w-0 flex-1 flex-col">
        {/* A faint light behind the form, so the column reads as lit rather than as dead space on a large display. */}
        <div
          className="pointer-events-none absolute inset-0"
          style={{ background: "radial-gradient(40rem 32rem at 50% 45%, color-mix(in srgb, var(--brand-blue) 9%, transparent) 0%, transparent 70%)" }}
          aria-hidden="true"
        />

        <div className="relative flex flex-1 items-center justify-center px-6 py-12 sm:px-10">
          <div
            className="flex w-full max-w-[23rem] flex-col gap-8 motion-safe:animate-in motion-safe:fade-in-0 motion-safe:slide-in-from-bottom-2 motion-safe:duration-500"
            data-testid="login-card"
          >
            <div>
              <h1 className="text-[1.75rem] leading-tight font-semibold tracking-[-0.02em]">Welcome back</h1>
              <p className="mt-2 text-sm text-muted-foreground">{`Sign in to continue to ${brand.productName}.`}</p>
            </div>

            <div className="flex flex-col gap-5">
              {sessionEndedReason && (
                <Alert data-testid="session-ended-notice">
                  <Info />
                  <AlertDescription>{sessionEndedReason}</AlertDescription>
                </Alert>
              )}

              {error !== null && (
                isApiError(error)
                  ? <CorrelationError error={error} data-testid="login-error" />
                  : (
                    <Alert variant="destructive" data-testid="login-error">
                      <CircleAlert />
                      <AlertTitle>Sign-in failed</AlertTitle>
                      <AlertDescription>{String((error as Error).message ?? error)}</AlertDescription>
                    </Alert>
                  )
              )}

              {breakGlassOnly && microsoftButton}

              {breakGlassOnly ? null : (
              <form onSubmit={submitLocal} className="flex flex-col gap-4">
                {/* A password manager keys off name + autocomplete together: with autocomplete alone the field is
                    recognised inconsistently, so both are set here and the pair is what makes save/autofill offer. */}
                <div className="flex flex-col gap-2">
                  <Label htmlFor="login-username">Username</Label>
                  <Input
                    id="login-username"
                    name="username"
                    value={username}
                    onChange={(e) => setUsername(e.target.value)}
                    autoComplete="username"
                    // A returning user's username is already filled in, so the caret belongs on the password instead.
                    autoFocus={prefs.username === ""}
                    className="h-10 md:text-sm"
                    data-testid="login-username"
                  />
                </div>
                <div className="flex flex-col gap-2">
                  <Label htmlFor="login-password">Password</Label>
                  <Input
                    id="login-password"
                    name="password"
                    type="password"
                    value={password}
                    onChange={(e) => setPassword(e.target.value)}
                    autoComplete="current-password"
                    autoFocus={prefs.username !== ""}
                    className="h-10 md:text-sm"
                    data-testid="login-password"
                  />
                </div>
                <Label className="flex items-center gap-2 text-[0.8125rem] font-normal text-muted-foreground">
                  <Checkbox
                    checked={remember}
                    onCheckedChange={(checked) => setRemember(checked === true)}
                    data-testid="login-remember"
                  />
                  Keep me signed in on this device
                </Label>
                <Button
                  type="submit"
                  size="lg"
                  className="mt-1 w-full text-sm"
                  disabled={anyBusy || username.trim() === "" || password === ""}
                  data-testid="login-submit"
                >
                  {busy === "local" && <Loader2 className="animate-spin" />}
                  Sign in
                </Button>
              </form>
              )}

              {!breakGlassOnly && providers.data?.entra.enabled && (
                <>
                  <div className="flex items-center gap-3">
                    <div className="h-px flex-1 bg-border" />
                    <span className="text-xs text-muted-foreground">or</span>
                    <div className="h-px flex-1 bg-border" />
                  </div>
                  {microsoftButton}
                </>
              )}

              {breakGlassOnly && (
                <Collapsible>
                  <CollapsibleTrigger
                    className="group flex w-full items-center gap-1 text-[0.8125rem] text-muted-foreground hover:text-foreground"
                    data-testid="login-break-glass-expander"
                  >
                    <ChevronDown className="size-4 shrink-0 transition-transform duration-120 group-data-[state=open]:rotate-180" />
                    Administrator: break-glass sign-in
                  </CollapsibleTrigger>
                  <CollapsibleContent>
                    <form onSubmit={submitLocal} className="flex flex-col gap-3 pt-3">
                      <p className="text-xs text-muted-foreground">
                        Everyone signs in with Microsoft. A password signs in the administrator&apos;s break-glass
                        account only, for when Microsoft&apos;s sign-in cannot be used.
                      </p>
                      <div className="flex flex-col gap-2">
                        <Label htmlFor="login-username">Username</Label>
                        <Input
                          id="login-username"
                          name="username"
                          value={username}
                          onChange={(e) => setUsername(e.target.value)}
                          autoComplete="username"
                          className="h-10 md:text-sm"
                          data-testid="login-username"
                        />
                      </div>
                      <div className="flex flex-col gap-2">
                        <Label htmlFor="login-password">Password</Label>
                        <Input
                          id="login-password"
                          name="password"
                          type="password"
                          value={password}
                          onChange={(e) => setPassword(e.target.value)}
                          autoComplete="current-password"
                          className="h-10 md:text-sm"
                          data-testid="login-password"
                        />
                      </div>
                      <Button
                        type="submit"
                        variant="outline"
                        size="lg"
                        className="w-full text-sm"
                        disabled={anyBusy || username.trim() === "" || password === ""}
                        data-testid="login-submit"
                      >
                        {busy === "local" && <Loader2 className="animate-spin" />}
                        Sign in with the break-glass account
                      </Button>
                    </form>
                  </CollapsibleContent>
                </Collapsible>
              )}

              {providers.data?.bootstrap && (
                <Collapsible>
                  <CollapsibleTrigger
                    className="group flex w-full items-center gap-1 text-[0.8125rem] text-muted-foreground hover:text-foreground"
                    data-testid="login-bootstrap-expander"
                  >
                    <ChevronDown className="size-4 shrink-0 transition-transform duration-120 group-data-[state=open]:rotate-180" />
                    Advanced: bootstrap secret
                  </CollapsibleTrigger>
                  <CollapsibleContent>
                    <form onSubmit={submitBootstrap} className="flex flex-col gap-3 pt-3">
                      <p className="text-xs text-muted-foreground">
                        The break-glass credential from the control plane configuration. Grants full access; use it
                        only to provision real users.
                      </p>
                      <div className="flex flex-col gap-2">
                        <Label htmlFor="login-bootstrap-secret">Bootstrap secret</Label>
                        <Input
                          id="login-bootstrap-secret"
                          type="password"
                          value={secret}
                          onChange={(e) => setSecret(e.target.value)}
                          autoComplete="off"
                          className="h-10 md:text-sm"
                          data-testid="login-bootstrap-secret"
                        />
                      </div>
                      <Button
                        type="submit"
                        variant="outline"
                        size="lg"
                        className="w-full text-sm"
                        disabled={anyBusy || secret === ""}
                        data-testid="login-bootstrap-submit"
                      >
                        {busy === "bootstrap" && <Loader2 className="animate-spin" />}
                        Sign in with bootstrap secret
                      </Button>
                    </form>
                  </CollapsibleContent>
                </Collapsible>
              )}
            </div>
          </div>
        </div>

        <p className="relative px-6 pb-8 text-center text-xs text-muted-foreground sm:px-10">
          {`Trouble signing in? Ask your ${brand.productName} administrator.`}
        </p>
      </main>
    </div>
  );
}

function decodeReturnTo(raw: string | null): string {
  if (!raw) {
    return "/";
  }

  // Only same-app absolute paths: a foreign origin in returnTo must never become a redirect target.
  return sameAppPath(decodeURIComponent(raw));
}
