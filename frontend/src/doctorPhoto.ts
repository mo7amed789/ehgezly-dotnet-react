/**
 * Pure doctor-photo validation / fallback logic.
 *
 * Contract (backend SafeImageUrl): `photoUrl` is a public https URL
 * only — no internal paths, IP literals or localhost — and SVG /
 * executable extensions are rejected. Empty means "no photo" and
 * renders initials. Display stays tolerant of a legacy internal path
 * already stored, but new input must be https.
 */

import { photoUrlProblem } from './clinicPhotos';

const BLOCKED_EXTENSIONS = [
  '.svg', '.html', '.htm', '.js', '.mjs', '.php', '.asp', '.aspx',
  '.exe', '.dll', '.sh', '.bat', '.cmd', '.xml', '.xhtml',
];

function hasBlockedExtension(pathname: string): boolean {
  const lower = pathname.toLowerCase();
  return BLOCKED_EXTENSIONS.some((ext) => lower.endsWith(ext));
}

/** True when the value may be saved as a doctor photoUrl (empty = none). */
export function isValidDoctorPhotoUrl(raw: string): boolean {
  const url = raw.trim();
  if (!url) return true;
  // Rights-blocked hosts are only blocked for clinic photos on the
  // backend; a doctor's own photo still must be safe public https.
  const problem = photoUrlProblem(url);
  return problem === null || problem === 'blockedSource';
}

/** True when a stored photoUrl is safe to render as an <img>. */
export function isDisplayableDoctorPhoto(
  raw: string | null | undefined,
): raw is string {
  if (typeof raw !== 'string' || raw.trim() === '') return false;
  const url = raw.trim();
  if (url.startsWith('/')) {
    // Legacy internal path already stored: render unless active content.
    return !url.startsWith('//') && !hasBlockedExtension(url.split(/[?#]/)[0]);
  }
  return isValidDoctorPhotoUrl(url);
}

/**
 * Avatar decision: show the photo only when it is displayable and has
 * not failed to load; otherwise fall back to initials. A changed URL
 * resets the failure (handled by keying state on the URL in the UI).
 */
export function shouldShowDoctorPhoto(
  photoUrl: string | null | undefined,
  loadFailed: boolean,
): boolean {
  return !loadFailed && isDisplayableDoctorPhoto(photoUrl);
}
