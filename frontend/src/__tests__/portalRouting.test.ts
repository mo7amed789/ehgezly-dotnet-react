import { describe, expect, it } from 'vitest';
import { parseHashRoute, portalHash, resolvePortalRoute } from '../portalRouting';

describe('parseHashRoute', () => {
  it('parses portal pages per role', () => {
    expect(parseHashRoute('#/portal/dashboard')).toEqual({ name: 'portal', page: 'dashboard' });
    expect(parseHashRoute('#/portal/users')).toEqual({ name: 'portal', page: 'users' });
    expect(parseHashRoute('#/portal')).toEqual({ name: 'portal', page: '' });
    expect(parseHashRoute('#/portal/')).toEqual({ name: 'portal', page: '' });
  });

  it('keeps public doctor/clinic/static links working', () => {
    expect(parseHashRoute('#/doctor/12')).toEqual({ name: 'doctor', id: 12 });
    expect(parseHashRoute('#/clinic/3')).toEqual({ name: 'clinic', id: 3 });
    expect(parseHashRoute('#/faq')).toEqual({ name: 'faq' });
    expect(parseHashRoute('#/contact')).toEqual({ name: 'contact' });
    expect(parseHashRoute('#/')).toEqual({ name: 'home' });
    expect(parseHashRoute('')).toEqual({ name: 'home' });
  });

  it('treats secret-link fragments as tokens, not routes', () => {
    expect(parseHashRoute('#resetPassword=abc.def')).toEqual({ name: 'token' });
    expect(parseHashRoute('#doctorInvite=xyz')).toEqual({ name: 'token' });
    expect(parseHashRoute('#token=legacy')).toEqual({ name: 'token' });
  });

  it('flags anything else as unknown', () => {
    expect(parseHashRoute('#/bogus')).toEqual({ name: 'unknown' });
    expect(parseHashRoute('#/portal/users/extra')).toEqual({ name: 'unknown' });
    expect(parseHashRoute('#/doctor/abc')).toEqual({ name: 'unknown' });
  });
});

describe('resolvePortalRoute', () => {
  const patient = ['dashboard', 'find', 'appointments', 'notifications'] as const;

  it('opens an allowed page without normalising', () => {
    expect(resolvePortalRoute(parseHashRoute('#/portal/find'), patient, 'dashboard'))
      .toEqual({ page: 'find', unknown: false, normalize: false });
  });

  it('sends unknown or cross-role pages to the default with a flag', () => {
    expect(resolvePortalRoute(parseHashRoute('#/portal/users'), patient, 'dashboard'))
      .toEqual({ page: 'dashboard', unknown: true, normalize: true });
    expect(resolvePortalRoute(parseHashRoute('#/nope'), patient, 'dashboard'))
      .toEqual({ page: 'dashboard', unknown: true, normalize: true });
    expect(resolvePortalRoute(parseHashRoute('#/portal'), patient, 'dashboard'))
      .toEqual({ page: 'dashboard', unknown: true, normalize: true });
  });

  it('normalises home/static hashes silently after sign-in', () => {
    expect(resolvePortalRoute(parseHashRoute('#/'), patient, 'dashboard'))
      .toEqual({ page: 'dashboard', unknown: false, normalize: true });
    expect(resolvePortalRoute(parseHashRoute('#/faq'), patient, 'dashboard'))
      .toEqual({ page: 'dashboard', unknown: false, normalize: true });
  });

  it('builds portal hashes', () => {
    expect(portalHash('reports')).toBe('#/portal/reports');
  });
});
