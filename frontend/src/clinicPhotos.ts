/**
 * Pure clinic location-photo logic (gallery + management forms).
 *
 * Rights responsibility is built in, not just documented: photos must be
 * the clinic's own or rights-cleared images hosted over https, with a
 * visible source name and attribution. Links pulled from Facebook/Google
 * (and their CDNs) are rejected by validation and never rendered, and
 * there are no placeholder/stock images — an empty gallery says so.
 */

import type { ClinicPhoto } from './api';
import type { Lang } from './i18n';

export const MAX_CLINIC_PHOTOS = 8;

export type ClinicPhotoKind = 'Facade' | 'Entrance' | 'Landmark' | 'Street' | 'Other';

export const CLINIC_PHOTO_KINDS: ClinicPhotoKind[] = [
  'Facade', 'Entrance', 'Landmark', 'Street', 'Other',
];

/** Normalises a backend kind value (any casing / common synonym) for display. */
export function normalizePhotoKind(raw: string | null | undefined): ClinicPhotoKind {
  const value = (raw ?? '').trim().toLowerCase();
  if (['facade', 'front', 'exterior', 'building', 'واجهة', 'واجهه'].includes(value)) return 'Facade';
  if (['entrance', 'door', 'entry', 'gate', 'مدخل', 'باب'].includes(value)) return 'Entrance';
  if (['landmark', 'nearby', 'معلم', 'علامة', 'علامه'].includes(value)) return 'Landmark';
  if (['street', 'road', 'شارع', 'طريق'].includes(value)) return 'Street';
  return 'Other';
}

/**
 * Hosts whose images are typically pulled/hotlinked without rights
 * (Facebook/Instagram/Google CDNs and Maps imagery). Suffix-matched.
 */
const BLOCKED_PHOTO_HOST_SUFFIXES = [
  'facebook.com',
  'fbcdn.net',
  'cdninstagram.com',
  'instagram.com',
  'googleusercontent.com',
  'ggpht.com',
  'maps.googleapis.com',
  'maps.gstatic.com',
  'streetviewpixels-pa.googleapis.com',
];

export type PhotoUrlProblem = 'required' | 'notHttps' | 'blockedSource' | 'invalid';

const BLOCKED_EXTENSIONS = [
  '.svg', '.exe', '.dll', '.com', '.scr', '.msi', '.bat', '.cmd', '.ps1',
  '.sh', '.js', '.mjs', '.html', '.htm', '.php', '.asp', '.aspx', '.jsp',
  '.jar', '.swf', '.xhtml', '.xml',
];

const INTERNAL_HOST_SUFFIXES = [
  '.local', '.internal', '.intranet', '.lan', '.home', '.corp', '.private',
  '.localhost',
];

/**
 * Returns the problem with a photo URL, or null when acceptable. Mirrors
 * the backend SafeImageUrl shape rules: public https only, no credentials,
 * no non-443 port, no localhost/internal names, no IP literals, and no
 * svg/executable/script extensions — plus the rights-blocked hosts above.
 */
export function photoUrlProblem(rawUrl: string): PhotoUrlProblem | null {
  const url = rawUrl.trim();
  if (!url) return 'required';
  if (url.length < 12 || url.length > 1000 || /\s/.test(url)) return 'invalid';
  let parsed: URL;
  try {
    parsed = new URL(url);
  } catch {
    return 'invalid';
  }
  if (parsed.protocol !== 'https:') return 'notHttps';
  if (parsed.username || parsed.password) return 'invalid';
  if (parsed.port && parsed.port !== '443') return 'invalid';
  const host = parsed.hostname.toLowerCase();
  if (BLOCKED_PHOTO_HOST_SUFFIXES.some(
    (suffix) => host === suffix || host.endsWith(`.${suffix}`))) {
    return 'blockedSource';
  }
  if (!host.includes('.') || host.endsWith('.') || host === 'localhost') return 'invalid';
  if (INTERNAL_HOST_SUFFIXES.some((suffix) => host.endsWith(suffix))) return 'invalid';
  // IP literals (v4/v6) and numeric-host tricks: a real image host has a DNS name.
  if (/^[0-9.]+$/.test(host) || host.includes(':')) return 'invalid';
  const labels = host.split('.');
  if (labels.some((label) => !/^[a-z0-9]([a-z0-9-]*[a-z0-9])?$/.test(label))) return 'invalid';
  const tld = labels[labels.length - 1];
  if (!/^[a-z]{2,}$/.test(tld)) return 'invalid';
  const pathname = parsed.pathname.toLowerCase();
  if (BLOCKED_EXTENSIONS.some((ext) => pathname.endsWith(ext))) return 'invalid';
  return null;
}

export function isDisplayablePhotoUrl(rawUrl: string | null | undefined): boolean {
  return typeof rawUrl === 'string' && photoUrlProblem(rawUrl) === null;
}

/**
 * Gallery order: only displayable (https, rights-safe) photos, sorted by
 * sortOrder then id, capped at the product limit. Defensive against
 * duplicate ids and missing fields from the API.
 */
export function sortClinicPhotos(
  photos: ClinicPhoto[] | null | undefined,
): ClinicPhoto[] {
  if (!photos) return [];
  const seen = new Set<number>();
  return photos
    .filter((photo) => {
      if (!photo || seen.has(photo.id) || !isDisplayablePhotoUrl(photo.url)) return false;
      seen.add(photo.id);
      return true;
    })
    .sort((a, b) => (a.sortOrder ?? 0) - (b.sortOrder ?? 0) || a.id - b.id)
    .slice(0, MAX_CLINIC_PHOTOS);
}

/** Caption in the active language, falling back to the other language. */
export function photoCaption(photo: ClinicPhoto, lang: Lang): string {
  const primary = lang === 'ar' ? photo.captionAr : photo.captionEn;
  const fallback = lang === 'ar' ? photo.captionEn : photo.captionAr;
  return (primary ?? '').trim() || (fallback ?? '').trim();
}

/**
 * Alt text: the caption when present, otherwise "<kind> — <clinic name>"
 * so screen-reader users still learn what the photo is meant to show.
 */
export function photoAltText(
  photo: ClinicPhoto,
  lang: Lang,
  kindLabel: string,
  clinicName: string,
): string {
  const caption = photoCaption(photo, lang);
  if (caption) return caption;
  return clinicName ? `${kindLabel} — ${clinicName}` : kindLabel;
}

export interface ClinicPhotoInput {
  url: string;
  sourceName: string;
  attribution: string;
  kind: string;
  captionAr: string;
  captionEn: string;
}

export type PhotoInputProblem =
  | PhotoUrlProblem
  | 'sourceRequired'
  | 'attributionRequired'
  | 'kindInvalid'
  | 'limitReached';

/**
 * Validates the add-photo form. Source name and attribution are required
 * (they are shown publicly); captions are optional.
 */
export function validatePhotoInput(
  input: ClinicPhotoInput,
  currentCount: number,
): PhotoInputProblem | null {
  if (currentCount >= MAX_CLINIC_PHOTOS) return 'limitReached';
  const urlProblem = photoUrlProblem(input.url);
  if (urlProblem) return urlProblem;
  if (!input.sourceName.trim()) return 'sourceRequired';
  if (!input.attribution.trim()) return 'attributionRequired';
  if (!CLINIC_PHOTO_KINDS.includes(input.kind as ClinicPhotoKind)) return 'kindInvalid';
  return null;
}
