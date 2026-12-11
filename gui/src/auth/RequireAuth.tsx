import type { ReactNode } from "react";
import { Navigate, useLocation } from "react-router-dom";
import { ShieldCheck } from "lucide-react";
import { EmptyState } from "../components/EmptyState";
import { useAuth } from "./AuthContext";
import { whoHolds } from "./scopes";

/** Route guard: unauthenticated visits are sent to the login page, which returns them here after sign-in. */
export function RequireAuth({ children }: { children: ReactNode }) {
  const { session } = useAuth();
  const location = useLocation();

  if (!session) {
    const returnTo = encodeURIComponent(`${location.pathname}${location.search}`);
    return <Navigate to={`/login?returnTo=${returnTo}`} replace />;
  }

  return <>{children}</>;
}

/** Scope guard for pages beyond authentication (the admin surface): renders nothing the user cannot use. */
export function RequireScope({ scope, children }: { scope: string; children: ReactNode }) {
  const { session, hasScope } = useAuth();
  const location = useLocation();

  if (!session) {
    const returnTo = encodeURIComponent(`${location.pathname}${location.search}`);
    return <Navigate to={`/login?returnTo=${returnTo}`} replace />;
  }

  if (!hasScope(scope)) {
    return <Navigate to="/" replace />;
  }

  return <>{children}</>;
}

/**
 * Stands in for what needs a scope the session does not hold, saying what it is and which roles carry the scope: a tool
 * page whose every use runs on a node, or a panel that does. `what` names the work, as the start of a sentence ("Browsing
 * a datasource live").
 */
export function ScopeNotice({ scope, what, testId }: { scope: string; what: string; testId?: string }) {
  return (
    <EmptyState
      icon={<ShieldCheck />}
      title={`${what} needs the ${scope} scope`}
      description={`It is held by ${whoHolds(scope)}, and your role does not hold it: an administrator changes your account's role.`}
      data-testid={testId ?? "scope-notice"}
    />
  );
}

/** Renders `children` for a session holding `scope`, and the notice saying what needs it otherwise. */
export function ScopedContent({ scope, what, testId, children }: { scope: string; what: string; testId?: string; children: ReactNode }) {
  const { hasScope } = useAuth();
  return hasScope(scope) ? <>{children}</> : <ScopeNotice scope={scope} what={what} testId={testId} />;
}
