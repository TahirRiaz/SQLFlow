/**
 * Whether a session holding `scopes` holds `scope`. The control plane checks each of `read`, `operate`, `author` and
 * `admin` against the token's own scopes, so the GUI asks the same question before it offers an action: an action the
 * session's role does not carry is left out rather than offered and refused.
 */
export function holdsScope(scopes: readonly string[] | null | undefined, scope: string): boolean {
  return scopes !== null && scopes !== undefined && scopes.includes(scope);
}

/**
 * Who holds `scope` among the built-in roles, as a noun phrase: `operate` and `author` are the operator's and the
 * admin's, `admin` the admin's alone, and `read` every role's.
 */
export function whoHolds(scope: string): string {
  switch (scope) {
    case "read":
      return "every role";
    case "operate":
    case "author":
      return "the operator and admin roles";
    case "admin":
      return "the admin role";
    default:
      return `the roles granting the ${scope} scope`;
  }
}

/**
 * Why an action is not offered, in one sentence: `what` (the start of a sentence, "Starting a fire") takes `scope`, and
 * which roles hold it.
 */
export function scopeNeeded(what: string, scope: string): string {
  return `${what} takes the ${scope} scope, held by ${whoHolds(scope)}.`;
}
