import { describe, expect, it } from 'vitest';
import {
  clinicsWithCoordinates, formatDistanceMeters, googleMapsDirectionsUrl,
  haversineDistanceMeters, isValidCoordinates, parseCoordinateInput,
  visibleClinics, type ClinicMapPlace,
} from '../clinicGeo';

const cairo: ClinicMapPlace = {
  id: 1, name: 'Cairo clinic', address: 'Tahrir', latitude: 30.0444, longitude: 31.2357,
};
const giza: ClinicMapPlace = {
  id: 2, name: 'Giza clinic', address: 'Dokki', latitude: 30.0389, longitude: 31.2119,
};
const noCoords: ClinicMapPlace = {
  id: 3, name: 'No location', address: 'Unknown', latitude: null, longitude: null,
};
const badCoords: ClinicMapPlace = {
  id: 4, name: 'Bad location', address: 'Nowhere', latitude: 123, longitude: 31.2,
};

describe('haversineDistanceMeters', () => {
  it('is zero for the same point', () => {
    expect(haversineDistanceMeters({ lat: 30.0444, lng: 31.2357 },
      { lat: 30.0444, lng: 31.2357 })).toBe(0);
  });

  it('matches a known Cairo–Giza straight-line distance (~2.4 km)', () => {
    const meters = haversineDistanceMeters(
      { lat: cairo.latitude!, lng: cairo.longitude! },
      { lat: giza.latitude!, lng: giza.longitude! });
    expect(meters).toBeGreaterThan(2200);
    expect(meters).toBeLessThan(2600);
  });

  it('is symmetric and roughly 111 km per degree of latitude', () => {
    const a = { lat: 30, lng: 31 };
    const b = { lat: 31, lng: 31 };
    expect(haversineDistanceMeters(a, b)).toBeCloseTo(haversineDistanceMeters(b, a), 6);
    expect(haversineDistanceMeters(a, b)).toBeGreaterThan(110_000);
    expect(haversineDistanceMeters(a, b)).toBeLessThan(112_000);
  });
});

describe('formatDistanceMeters', () => {
  it('formats metres and kilometres in Arabic and English units', () => {
    expect(formatDistanceMeters(847, { meters: 'م', kilometers: 'كم' })).toBe('850 م');
    expect(formatDistanceMeters(3240, { meters: 'm', kilometers: 'km' })).toBe('3.2 km');
    expect(formatDistanceMeters(12_400, { meters: 'm', kilometers: 'km' })).toBe('12 km');
    expect(formatDistanceMeters(Number.NaN, { meters: 'm', kilometers: 'km' })).toBe('0 m');
  });
});

describe('clinicsWithCoordinates', () => {
  it('keeps only valid coordinates and de-duplicates by id (first wins)', () => {
    const duplicate = { ...cairo, name: 'Duplicate' };
    const result = clinicsWithCoordinates([cairo, noCoords, badCoords, giza, duplicate]);
    expect(result.map((c) => c.id)).toEqual([1, 2]);
    expect(result[0].name).toBe('Cairo clinic');
  });

  it('validates WGS84 bounds', () => {
    expect(isValidCoordinates(90, 180)).toBe(true);
    expect(isValidCoordinates(-90, -180)).toBe(true);
    expect(isValidCoordinates(90.1, 0)).toBe(false);
    expect(isValidCoordinates(0, -180.1)).toBe(false);
    expect(isValidCoordinates(null, 31)).toBe(false);
    expect(isValidCoordinates(30, undefined)).toBe(false);
    expect(isValidCoordinates(Number.NaN, 31)).toBe(false);
  });
});

describe('visibleClinics (primary only vs show all)', () => {
  const places = [cairo, giza, noCoords];

  it('defaults to the primary clinic only', () => {
    expect(visibleClinics(places, 2, false).map((c) => c.id)).toEqual([2]);
  });

  it('show-all reveals every clinic with coordinates', () => {
    expect(visibleClinics(places, 2, true).map((c) => c.id)).toEqual([1, 2]);
  });

  it('defaults to the first clinic with coordinates when no primary is named', () => {
    expect(visibleClinics([noCoords, giza, cairo], null, false).map((c) => c.id))
      .toEqual([2]);
  });

  it('a primary without coordinates yields an empty default view, not a substitute', () => {
    expect(visibleClinics(places, 3, false)).toEqual([]);
    // …but show-all still reveals the located clinics.
    expect(visibleClinics(places, 3, true).map((c) => c.id)).toEqual([1, 2]);
  });

  it('returns empty when nothing has coordinates', () => {
    expect(visibleClinics([noCoords], null, true)).toEqual([]);
    expect(visibleClinics([], 1, false)).toEqual([]);
  });
});

describe('googleMapsDirectionsUrl', () => {
  it('builds the keyless external directions link', () => {
    expect(googleMapsDirectionsUrl(30.0444, 31.2357))
      .toBe('https://www.google.com/maps/dir/?api=1&destination=30.0444,31.2357');
  });
});

describe('parseCoordinateInput', () => {
  it('treats both empty as no location', () => {
    expect(parseCoordinateInput('', '  ')).toEqual({ ok: true, latitude: null, longitude: null });
  });

  it('parses a valid pair, including comma decimals', () => {
    expect(parseCoordinateInput('30.0444', '31.2357'))
      .toEqual({ ok: true, latitude: 30.0444, longitude: 31.2357 });
    expect(parseCoordinateInput('30,0444', '31,2357'))
      .toEqual({ ok: true, latitude: 30.0444, longitude: 31.2357 });
  });

  it('requires both-or-none', () => {
    expect(parseCoordinateInput('30.0444', '')).toEqual({ ok: false, reason: 'bothOrNone' });
    expect(parseCoordinateInput('', '31.2357')).toEqual({ ok: false, reason: 'bothOrNone' });
  });

  it('rejects non-numbers and out-of-range values', () => {
    expect(parseCoordinateInput('abc', '31.2')).toEqual({ ok: false, reason: 'notNumber' });
    expect(parseCoordinateInput('91', '31.2')).toEqual({ ok: false, reason: 'latitudeRange' });
    expect(parseCoordinateInput('30', '181')).toEqual({ ok: false, reason: 'longitudeRange' });
    expect(parseCoordinateInput('-90', '-180'))
      .toEqual({ ok: true, latitude: -90, longitude: -180 });
  });
});

describe('parseGoogleMapsLink', () => {
  it('extracts coordinates from @ viewport links', async () => {
    const { parseGoogleMapsLink } = await import('../clinicGeo');
    expect(parseGoogleMapsLink('https://www.google.com/maps/@30.0444,31.2357,17z'))
      .toEqual({ lat: 30.0444, lng: 31.2357 });
    expect(parseGoogleMapsLink(
      'https://www.google.com.eg/maps/place/Clinic/@30.05,31.24,17z'))
      .toEqual({ lat: 30.05, lng: 31.24 });
  });

  it('prefers the precise !3d/!4d place pin over the viewport centre', async () => {
    const { parseGoogleMapsLink } = await import('../clinicGeo');
    expect(parseGoogleMapsLink(
      'https://www.google.com/maps/place/Clinic/@30.05,31.24,17z/data=!4m6!3m5!1s0x0!8m2!3d30.0444!4d31.2357'))
      .toEqual({ lat: 30.0444, lng: 31.2357 });
  });

  it('extracts from q/query/destination/center/ll parameters', async () => {
    const { parseGoogleMapsLink } = await import('../clinicGeo');
    expect(parseGoogleMapsLink('https://www.google.com/maps?q=30.0444,31.2357'))
      .toEqual({ lat: 30.0444, lng: 31.2357 });
    expect(parseGoogleMapsLink(
      'https://www.google.com/maps/dir/?api=1&destination=30.0444%2C31.2357'))
      .toEqual({ lat: 30.0444, lng: 31.2357 });
    expect(parseGoogleMapsLink('https://maps.google.com/?ll=30.0444,31.2357'))
      .toEqual({ lat: 30.0444, lng: 31.2357 });
  });

  it('accepts a bare coordinate paste and rejects short/non-Google links', async () => {
    const { parseGoogleMapsLink } = await import('../clinicGeo');
    expect(parseGoogleMapsLink('30.0444, 31.2357')).toEqual({ lat: 30.0444, lng: 31.2357 });
    // Short links carry no visible coordinates (no network fetch is done).
    expect(parseGoogleMapsLink('https://maps.app.goo.gl/abc123')).toBeNull();
    expect(parseGoogleMapsLink('https://example.com/maps/@30.0444,31.2357,17z')).toBeNull();
    expect(parseGoogleMapsLink('https://www.google.com/maps/place/Cairo')).toBeNull();
    expect(parseGoogleMapsLink('')).toBeNull();
    expect(parseGoogleMapsLink('https://www.google.com/maps/@123,31.2357,17z')).toBeNull();
  });
});
