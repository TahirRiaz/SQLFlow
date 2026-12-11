/**
 * The expiry choices of the token form, apart from its rendering so they are unit-tested. A control plane says the
 * longest a personal access token may live (`maxTokenDays`, `ControlPlane:Auth:MaxTokenDays`); the form offers nothing
 * longer, offers that longest itself when it is not one of the usual choices, and offers "No expiry" only where there is
 * no limit (0, or a control plane that predates the setting).
 */

/** One expiry the form offers: its label and its days, null for a token that never expires. */
export interface ExpiryOption {
  label: string;
  days: number | null;
}

const USUAL: readonly ExpiryOption[] = [
  { label: "30 days", days: 30 },
  { label: "60 days", days: 60 },
  { label: "90 days", days: 90 },
  { label: "1 year", days: 365 },
];

/** The expiry a new token starts with when the person picks none: 90 days, or the longest allowed when that is less. */
export const DEFAULT_EXPIRY_DAYS = 90;

/** The choices for a control plane whose tokens live at most `maxTokenDays` days (0 or absent: no limit). */
export function expiryOptions(maxTokenDays: number | undefined): ExpiryOption[] {
  const max = maxTokenDays && maxTokenDays > 0 ? maxTokenDays : 0;
  if (max === 0) {
    return [{ label: "No expiry", days: null }, ...USUAL];
  }

  const within = USUAL.filter((option) => option.days !== null && option.days <= max);
  return within.some((option) => option.days === max)
    ? within
    : [...within, { label: `${max} days, the longest allowed`, days: max }];
}

/** The expiry a new token starts with among `options`: 90 days when offered, else the longest offered. */
export function defaultExpiry(options: readonly ExpiryOption[]): number | null {
  if (options.some((option) => option.days === DEFAULT_EXPIRY_DAYS)) {
    return DEFAULT_EXPIRY_DAYS;
  }

  const finite = options.map((option) => option.days).filter((days): days is number => days !== null);
  return finite.length > 0 ? Math.max(...finite) : null;
}

/** The picked expiry while `options` still offer it, else the default: a limit read after a pick never leaves the form
 * on a choice the control plane refuses. `undefined` means nothing has been picked yet. */
export function effectiveExpiry(picked: number | null | undefined, options: readonly ExpiryOption[]): number | null {
  return picked !== undefined && options.some((option) => option.days === picked) ? picked : defaultExpiry(options);
}
