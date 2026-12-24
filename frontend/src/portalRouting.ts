/**
 * Hash routing for the signed-in portal: `#/portal/{page}` per role.
 *
 * Public hashes keep working alongside it: `#/doctor/{id}`, `#/clinic/{id}`,
 * the static pages, and the one-time secret links `#resetPassword=<token>`
 * and `#doctorInvite=<token>` (consumed and stripped by the app shell).
 * Pure helpers only — App.tsx owns the history/state side effects, so this
 * module is unit-testable without a DOM.
 */

export type HashRoute =
  | { name: 'home' }
  | { name: 'doctor'; id: number }
  | { name: 'clinic'; id: number }
  | { name: 'contact' }
  | { name: 'about' | 'faq' | 'privacy' | 'terms' }
  | { name: 'portal'; page: string }
  /** Secret-link fragment (`#resetPassword=…` / `#doctorInvite=…` / legacy `#token=…`). */
  | { name: 'token' }
  | { name: 'unknown' };

export function parseHashRoute(hash: string): HashRoute {
  const raw = hash.replace(/^#/, '');
  // Secret links are `key=value` fragments, never routes.
  if (/^(resetPassword|doctorInvite|token)=/.test(raw)) return { name: 'token' };
  const h = raw.replace(/^\//, '').split('?')[0].replace(/\/+$/, '');
  if (h === '') return { name: 'home' };
  if (h === 'about' || h === 'faq' || h === 'privacy' || h === 'terms') return { name: h };
  if (h === 'contact') return { name: 'contact' };
  const dm = h.match(/^doctor\/(\d+)$/);
  if (dm) return { name: 'doctor', id: Number(dm[1]) };
  const cm = h.match(/^clinic\/(\d+)$/);
  if (cm) return { name: 'clinic', id: Number(cm[1]) };
  const pm = h.match(/^portal(?:\/([^/]+))?$/);
  if (pm) return { name: 'portal', page: pm[1] ?? '' };
  return { name: 'unknown' };
}

export function portalHash(page: string): string {
  return `#/portal/${page}`;
}

export interface PortalResolution<P extends string> {
  /** Page to show. */
  page: P;
  /** True when the hash named a page this role cannot open (or no page). */
  unknown: boolean;
  /** True when the URL should be normalised to `#/portal/{page}`. */
  normalize: boolean;
}

/**
 * Resolves a hash for a signed-in role. Doctor/clinic profile hashes are
 * handled by the caller (they overlay the portal) and never reach here.
 */
export function resolvePortalRoute<P extends string>(
  route: HashRoute, allowedPages: readonly P[], defaultPage: P,
): PortalResolution<P> {
  if (route.name === 'portal') {
    const match = allowedPages.find((p) => p === route.page);
    if (match) return { page: match, unknown: false, normalize: false };
    return { page: defaultPage, unknown: true, normalize: true };
  }
  if (route.name === 'unknown') {
    return { page: defaultPage, unknown: true, normalize: true };
  }
  // Home/static/contact/token hashes while signed in: land on the default
  // portal page without scolding the user (e.g. right after signing in).
  return { page: defaultPage, unknown: false, normalize: true };
}
