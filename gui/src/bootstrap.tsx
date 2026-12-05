import { StrictMode } from "react";
import { createRoot } from "react-dom/client";
import { QueryClientProvider } from "@tanstack/react-query";
import { BrowserRouter } from "react-router-dom";
import App from "./App";
import { createQueryClient } from "./api/queryClient";
import { AuthProvider } from "./auth/AuthContext";
import { holdEntraAccessAnswer, isRelayedEntraAnswer, readEntraAnswer } from "./auth/entraAccess";
import { holdEntraSignInAnswer, isEntraSignInResponse } from "./auth/entraSignIn";
import { Toaster } from "./components/ui/sonner";
import { TooltipProvider } from "./components/ui/tooltip";
import { loadRuntimeConfig } from "./config/runtime";
import { applyRuntimeBranding, branding } from "./modules/branding";
import { registerModules, type GuiModule } from "./modules/registry";
import { ThemeModeProvider } from "./theme/ThemeModeContext";
import { applyAppearance, readStoredAppearance, systemPrefersDark } from "./theme/appearance";
import { resolveAppearance } from "./theme/designs";

/**
 * Renders the GUI into #root with the given modules installed. SQLFlow's own entry passes none; a module build passes
 * its modules. The entry imports the stylesheet and fonts before calling this, so a module build can put its own
 * stylesheet (which imports this one) in their place.
 */
export function renderApp(modules: readonly GuiModule[] = []): void {
  const container = document.getElementById("root");
  if (container === null) {
    throw new Error("The page has no #root element to render the GUI into.");
  }

  // A token asked for silently (or in a popup) is answered by Entra loading the GUI's origin in MSAL's hidden frame, and
  // MSAL hears that answer only through its relay: this load passes it on to the page waiting on it and starts nothing.
  const answer = readEntraAnswer(window.location.hash, window.location.search);
  if (isRelayedEntraAnswer(answer, window.parent !== window)) {
    void import("@azure/msal-browser/redirect-bridge")
      .then(({ broadcastResponseToMainFrame }) => broadcastResponseToMainFrame())
      .catch((error: unknown) => {
        // The page waiting on it times out and says so; this frame is hidden, so the console is where this is seen.
        console.error("Microsoft's answer could not be passed to the page that asked for it.", error);
      });
    return;
  }

  // Entra answers a redirect for a token (entraAccess.ts) in the tab that left for it, which goes back to the page it left
  // from with the session as it was: the answer is held for the session to finish, out of the address bar.
  if (answer?.inFragment === true && answer.access !== null) {
    holdEntraAccessAnswer(window.location.hash);
    window.history.replaceState(null, "", answer.access.returnTo);
  } else if (isEntraSignInResponse(window.location.hash)) {
    // Entra answers a sign-in by loading the GUI's origin in the tab that left for it, with the answer in the URL
    // fragment. The login page finishes the sign-in, so the answer is held for it and the address becomes the login
    // page's before the router reads it, which also keeps the answer out of the address bar and the tab's history.
    holdEntraSignInAnswer(window.location.hash);
    window.history.replaceState(null, "", "/login");
  }

  registerModules(modules);

  // The appearance goes on now, with the designs the modules add known, rather than once the config has loaded: index.html
  // put the remembered one on already, so this settles a first visit, or a design no longer offered, at once.
  applyAppearance(resolveAppearance(readStoredAppearance(), systemPrefersDark()).appearance);

  const queryClient = createQueryClient();

  // The runtime config (API base URL, branding overrides) must be known before anything renders; a splash-less await
  // keeps it simple. loadRuntimeConfig never rejects: a missing or unreadable config.json falls back to the build.
  void loadRuntimeConfig().then((config) => {
    applyRuntimeBranding(config.branding);
    document.title = branding().documentTitle;
    createRoot(container).render(
      <StrictMode>
        <QueryClientProvider client={queryClient}>
          <ThemeModeProvider>
            <TooltipProvider delayDuration={300}>
              <BrowserRouter>
                <AuthProvider>
                  <App />
                </AuthProvider>
              </BrowserRouter>
              <Toaster position="bottom-right" closeButton />
            </TooltipProvider>
          </ThemeModeProvider>
        </QueryClientProvider>
      </StrictMode>,
    );
  });
}
