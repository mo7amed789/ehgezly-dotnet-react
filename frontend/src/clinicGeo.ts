/**
 * Pure clinic-location logic for the ClinicMap component.
 *
 * Adapted in spirit from the ClinicMap library's geo helpers (haversine,
 * primary-only vs show-all visibility, coordinate validation), rewritten
 * natively for Ehgezly's API shapes — no library code or dependencies.
 * Everything here is side-effect free so it can be unit-tested directly.
 * Patient coordinates never leave the browser: distances are computed
 * locally with the haversine formula and labelled as straight-line
 * estimates in the UI.
 */

export interface LatLng {
  lat: number;
  lng: number;
}

/** One clinic as the map needs it; coordinates are optional (API: number|null). */
export interface ClinicMapPlace {
  id: number;
  name: string;
  address: string;
  phone?: string | null;
  latitude?: number | null;
  longitude?: number | null;
}

export interface ClinicWithCoordinates extends ClinicMapPlace {
  latitude: number;
  longitude: number;
}

/** True when a latitude/longitude pair is finite and inside WGS84 bounds. */
export function isValidCoordinates(
  latitude: number | null | undefined,
  longitude: number | null | undefined,
): boolean {
  return (
    typeof latitude === 'number' &&
    typeof longitude === 'number' &&
    Number.isFinite(latitude) &&
    Number.isFinite(longitude) &&
    latitude >= -90 &&
    latitude <= 90 &&
    longitude >= -180 &&
    longitude <= 180
  );
}

export function hasCoordinates(
  place: ClinicMapPlace,
): place is ClinicWithCoordinates {
  return isValidCoordinates(place.latitude, place.longitude);
}

/**
 * Clinics that can be placed on a map: valid coordinates only,
 * de-duplicated by id (first occurrence wins, so a primary clinic merged
 * ahead of the public list keeps its own payload).
 */
export function clinicsWithCoordinates(
  places: ClinicMapPlace[],
): ClinicWithCoordinates[] {
  const seen = new Set<number>();
  const result: ClinicWithCoordinates[] = [];
  for (const place of places) {
    if (!place || seen.has(place.id) || !hasCoordinates(place)) continue;
    seen.add(place.id);
    result.push(place);
  }
  return result;
}

/**
 * What the map/list shows. Default (`showAll` false): only the primary
 * clinic — the one whose page/search result the patient is looking at —
 * or, when no primary is named, the first clinic with coordinates.
 * `showAll` reveals every clinic with coordinates. A primary clinic
 * without coordinates yields an empty default view (the UI then shows
 * "location not available yet" instead of silently substituting another
 * clinic).
 */
export function visibleClinics(
  places: ClinicMapPlace[],
  primaryClinicId: number | null | undefined,
  showAll: boolean,
): ClinicWithCoordinates[] {
  const withCoords = clinicsWithCoordinates(places);
  if (showAll) return withCoords;
  if (primaryClinicId != null) {
    return withCoords.filter((c) => c.id === primaryClinicId);
  }
  return withCoords.slice(0, 1);
}

/** Straight-line (haversine) distance in metres between two points. */
export function haversineDistanceMeters(a: LatLng, b: LatLng): number {
  const earthRadiusMeters = 6371000;
  const toRad = (deg: number) => (deg * Math.PI) / 180;
  const dLat = toRad(b.lat - a.lat);
  const dLng = toRad(b.lng - a.lng);
  const lat1 = toRad(a.lat);
  const lat2 = toRad(b.lat);
  const sinDLat = Math.sin(dLat / 2);
  const sinDLng = Math.sin(dLng / 2);
  const h =
    sinDLat * sinDLat +
    Math.cos(lat1) * Math.cos(lat2) * sinDLng * sinDLng;
  return 2 * earthRadiusMeters * Math.asin(Math.min(1, Math.sqrt(h)));
}

/** Compact distance label, e.g. "850 م" / "3.2 كم" / "850 m" / "3.2 km". */
export function formatDistanceMeters(
  meters: number,
  units: { meters: string; kilometers: string },
): string {
  if (!Number.isFinite(meters) || meters < 0) return `0 ${units.meters}`;
  if (meters < 1000) {
    return `${Math.round(meters / 10) * 10} ${units.meters}`;
  }
  const km = meters / 1000;
  const formatted = km >= 10 ? String(Math.round(km)) : km.toFixed(1);
  return `${formatted} ${units.kilometers}`;
}

/** External Google Maps directions link (no API key needed). */
export function googleMapsDirectionsUrl(latitude: number, longitude: number): string {
  return `https://www.google.com/maps/dir/?api=1&destination=${latitude},${longitude}`;
}

export type CoordinateInputResult =
  | { ok: true; latitude: number | null; longitude: number | null }
  | { ok: false; reason: 'bothOrNone' | 'notNumber' | 'latitudeRange' | 'longitudeRange' };

/**
 * Parses the optional latitude/longitude form fields. Both empty means
 * "no location" (null/null); exactly one filled is an error; values must
 * be numbers inside latitude [-90, 90] / longitude [-180, 180].
 * Accepts a comma decimal separator, common on Arabic keyboards.
 */
export function parseCoordinateInput(
  latitudeText: string,
  longitudeText: string,
): CoordinateInputResult {
  const latText = latitudeText.trim().replace(',', '.');
  const lngText = longitudeText.trim().replace(',', '.');
  if (latText === '' && lngText === '') {
    return { ok: true, latitude: null, longitude: null };
  }
  if (latText === '' || lngText === '') {
    return { ok: false, reason: 'bothOrNone' };
  }
  const latitude = Number(latText);
  const longitude = Number(lngText);
  if (!Number.isFinite(latitude) || !Number.isFinite(longitude)) {
    return { ok: false, reason: 'notNumber' };
  }
  if (latitude < -90 || latitude > 90) {
    return { ok: false, reason: 'latitudeRange' };
  }
  if (longitude < -180 || longitude > 180) {
    return { ok: false, reason: 'longitudeRange' };
  }
  return { ok: true, latitude, longitude };
}

/**
 * Extracts coordinates from a pasted Google Maps link, purely by shape
 * (no network fetch — short links like maps.app.goo.gl carry no visible
 * coordinates and return null). Handles the common forms:
 *   .../maps/@30.0444,31.2357,17z
 *   .../maps/place/Name/@30.0444,31.2357,17z/data=...!3d30.0444!4d31.2357
 *   .../maps?q=30.0444,31.2357   (?query= / ?destination= / ?center= / ?ll=)
 * A bare "lat, lng" paste is also accepted.
 */
export function parseGoogleMapsLink(text: string): LatLng | null {
  const raw = text.trim();
  if (!raw) return null;

  const bare = raw.match(/^(-?\d+(?:\.\d+)?)\s*,\s*(-?\d+(?:\.\d+)?)$/);
  if (bare) {
    const lat = Number(bare[1]);
    const lng = Number(bare[2]);
    return isValidCoordinates(lat, lng) ? { lat, lng } : null;
  }

  let url: URL;
  try {
    url = new URL(raw);
  } catch {
    return null;
  }
  const host = url.hostname.toLowerCase();
  const isGoogleMapsHost =
    host === 'maps.app.goo.gl' || host === 'goo.gl' ||
    /(^|\.)google\.[a-z.]+$/.test(host);
  if (!isGoogleMapsHost) return null;

  const fromPair = (latText: string, lngText: string): LatLng | null => {
    const lat = Number(latText);
    const lng = Number(lngText);
    return isValidCoordinates(lat, lng) ? { lat, lng } : null;
  };

  // !3d<lat>!4d<lng> is the precise place pin inside /data=… — prefer it
  // over the @ viewport centre when both are present.
  const dataPin = raw.match(/!3d(-?\d+(?:\.\d+)?)!4d(-?\d+(?:\.\d+)?)/);
  if (dataPin) {
    const pin = fromPair(dataPin[1], dataPin[2]);
    if (pin) return pin;
  }

  const at = url.pathname.match(/@(-?\d+(?:\.\d+)?),(-?\d+(?:\.\d+)?)/);
  if (at) {
    const point = fromPair(at[1], at[2]);
    if (point) return point;
  }

  for (const param of ['q', 'query', 'destination', 'center', 'll']) {
    const value = url.searchParams.get(param);
    if (!value) continue;
    const pair = value.trim().match(/^(-?\d+(?:\.\d+)?)\s*,\s*(-?\d+(?:\.\d+)?)$/);
    if (pair) {
      const point = fromPair(pair[1], pair[2]);
      if (point) return point;
    }
  }
  return null;
}
