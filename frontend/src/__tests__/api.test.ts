import { afterEach, describe, expect, it, vi } from 'vitest';
import {
  ApiError, api, downloadReportsCsv, fetchCaptcha, fetchMe,
  filenameFromContentDisposition, parseAuthResponse, parseCaptcha,
  parseDisplaySnapshot, parseQueueSnapshot, post, setUnauthorizedHandler,
} from '../api';

function jsonResponse(status: number, body: unknown): Response {
  return new Response(JSON.stringify(body), {
    status,
    headers: { 'Content-Type': 'application/json' },
  });
}

afterEach(() => {
  vi.restoreAllMocks();
  vi.unstubAllGlobals();
  setUnauthorizedHandler(null);
});

describe('api transport (cookie contract)', () => {
  it('sends same-origin credentials and the CSRF header, no Authorization', async () => {
    const fetchMock = vi.fn(async () => jsonResponse(200, { ok: true }));
    vi.stubGlobal('fetch', fetchMock);
    await post('/api/appointments', { sessionID: 1 });
    const [, init] = fetchMock.mock.calls[0] as unknown as [string, RequestInit];
    expect(init.credentials).toBe('same-origin');
    const headers = new Headers(init.headers);
    expect(headers.get('X-EhGezly-Client')).toBe('web');
    expect(headers.get('Authorization')).toBeNull();
    expect(headers.get('Content-Type')).toBe('application/json');
  });

  it('does not set Content-Type on bodyless requests', async () => {
    const fetchMock = vi.fn(async () => jsonResponse(200, []));
    vi.stubGlobal('fetch', fetchMock);
    await api('/api/public/doctors');
    const [, init] = fetchMock.mock.calls[0] as unknown as [string, RequestInit];
    expect(new Headers(init.headers).get('Content-Type')).toBeNull();
  });

  it('returns undefined for 204', async () => {
    vi.stubGlobal('fetch', vi.fn(async () => new Response(null, { status: 204 })));
    await expect(api('/api/auth/logout', { method: 'POST' })).resolves.toBeUndefined();
  });
});

describe('ApiError mapping', () => {
  it('carries status and server code', async () => {
    vi.stubGlobal('fetch', vi.fn(async () =>
      jsonResponse(409, { error: 'appointment_slot_conflict' })));
    const err = await api('/api/appointments').catch((e: unknown) => e);
    expect(err).toBeInstanceOf(ApiError);
    expect((err as ApiError).status).toBe(409);
    expect((err as ApiError).code).toBe('appointment_slot_conflict');
  });

  it('prefers the code field and falls back by status', async () => {
    vi.stubGlobal('fetch', vi.fn(async () =>
      jsonResponse(403, { error: 'whatever', code: 'password_change_required' })));
    const err = await api('/api/me').catch((e: unknown) => e);
    expect((err as ApiError).code).toBe('password_change_required');

    vi.stubGlobal('fetch', vi.fn(async () => jsonResponse(404, {})));
    const err2 = await api('/api/nope').catch((e: unknown) => e);
    expect((err2 as ApiError).code).toBe('not_found');
    expect((err2 as ApiError).status).toBe(404);
  });

  it('maps network failures to network_error with status 0', async () => {
    vi.stubGlobal('fetch', vi.fn(async () => { throw new TypeError('offline'); }));
    const err = await api('/api/me').catch((e: unknown) => e);
    expect(err).toBeInstanceOf(ApiError);
    expect((err as ApiError).code).toBe('network_error');
    expect((err as ApiError).status).toBe(0);
  });

  it('times out with code timeout', async () => {
    vi.stubGlobal('fetch', vi.fn((_url: string, init: RequestInit) =>
      new Promise((_resolve, reject) => {
        init.signal?.addEventListener('abort', () =>
          reject(new DOMException('aborted', 'AbortError')));
      })));
    const err = await api('/api/slow', { timeoutMs: 20 }).catch((e: unknown) => e);
    expect(err).toBeInstanceOf(ApiError);
    expect((err as ApiError).code).toBe('timeout');
  });

  it('propagates caller aborts as AbortError, not ApiError', async () => {
    vi.stubGlobal('fetch', vi.fn((_url: string, init: RequestInit) =>
      new Promise((_resolve, reject) => {
        init.signal?.addEventListener('abort', () =>
          reject(new DOMException('aborted', 'AbortError')));
      })));
    const controller = new AbortController();
    const promise = api('/api/x', { signal: controller.signal });
    controller.abort();
    const err = await promise.catch((e: unknown) => e);
    expect(err).toBeInstanceOf(DOMException);
    expect((err as DOMException).name).toBe('AbortError');
  });
});

describe('central 401 handler (H2)', () => {
  it('fires on 401 and can be suppressed for bootstrap/auth calls', async () => {
    const handler = vi.fn();
    setUnauthorizedHandler(handler);
    vi.stubGlobal('fetch', vi.fn(async () => jsonResponse(401, { error: 'unauthorized' })));
    await api('/api/appointments').catch(() => {});
    expect(handler).toHaveBeenCalledTimes(1);
    await api('/api/me', { suppressUnauthorizedHandler: true }).catch(() => {});
    expect(handler).toHaveBeenCalledTimes(1);
  });

  it('fetchMe surfaces 401 as ApiError (logged out) vs network error (retry)', async () => {
    vi.stubGlobal('fetch', vi.fn(async () => jsonResponse(401, { error: 'unauthorized' })));
    const err = await fetchMe().catch((e: unknown) => e);
    expect((err as ApiError).status).toBe(401);

    vi.stubGlobal('fetch', vi.fn(async () => { throw new TypeError('offline'); }));
    const err2 = await fetchMe().catch((e: unknown) => e);
    expect((err2 as ApiError).code).toBe('network_error');
  });
});

describe('runtime validation (M14)', () => {
  it('parses a valid auth response without a token', () => {
    const parsed = parseAuthResponse({
      user: { id: 1, fullName: 'A', email: 'a@b.c', roles: ['Patient'], mustChangePassword: true },
    });
    expect(parsed.user.mustChangePassword).toBe(true);
    expect(parsed.user.roles).toEqual(['Patient']);
  });
  it('rejects malformed auth/queue/display payloads', () => {
    expect(() => parseAuthResponse({ token: 'x' })).toThrowError(ApiError);
    expect(() => parseAuthResponse({ user: { id: '1' } })).toThrowError(ApiError);
    expect(() => parseQueueSnapshot({ doctorSessionId: 1 })).toThrowError(ApiError);
    expect(() => parseDisplaySnapshot({ sessionId: 1, queueVersion: 2 })).toThrowError(ApiError);
    expect(parseQueueSnapshot({
      doctorSessionId: 1, queueVersion: 2, status: 'Open', entries: [],
    }).doctorSessionId).toBe(1);
    expect(parseDisplaySnapshot({
      sessionId: 1, queueVersion: 2, queueStatus: 'Open', upcomingTicketNumbers: [3],
    }).upcomingTicketNumbers).toEqual([3]);
  });
});

describe('captcha (login/register challenge)', () => {
  it('parses a challenge and treats disabled payloads as absent', () => {
    expect(parseCaptcha({ id: 'c1', question: '3 + 4 = ?' }))
      .toEqual({ id: 'c1', question: '3 + 4 = ?' });
    expect(parseCaptcha({ id: 7, question: '9 - 2 = ?' }))
      .toEqual({ id: 7, question: '9 - 2 = ?' });
    expect(parseCaptcha({ enabled: false })).toBeNull();
    expect(parseCaptcha({})).toBeNull();
    expect(parseCaptcha(null)).toBeNull();
  });

  it('resolves null when the backend has CAPTCHA disabled (404)', async () => {
    vi.stubGlobal('fetch', vi.fn(async () => jsonResponse(404, {})));
    await expect(fetchCaptcha()).resolves.toBeNull();
  });

  it('fetches a fresh question from /api/auth/captcha', async () => {
    const fetchMock = vi.fn(async () => jsonResponse(200, { id: 'x', question: '5 + 1 = ?' }));
    vi.stubGlobal('fetch', fetchMock);
    await expect(fetchCaptcha()).resolves.toEqual({ id: 'x', question: '5 + 1 = ?' });
    expect((fetchMock.mock.calls[0] as unknown as [string])[0]).toBe('/api/auth/captcha');
  });
});

describe('reports CSV download', () => {
  it('requests export.csv with the date filter and reads the filename', async () => {
    const fetchMock = vi.fn(async () => new Response('a,b\n1,2', {
      status: 200,
      headers: {
        'Content-Type': 'text/csv',
        'Content-Disposition': 'attachment; filename="reports-2026.csv"',
      },
    }));
    vi.stubGlobal('fetch', fetchMock);
    const file = await downloadReportsCsv('2026-12-01', '2026-12-24');
    expect((fetchMock.mock.calls[0] as unknown as [string])[0])
      .toBe('/api/admin/reports/export.csv?from=2026-12-01&to=2026-12-24');
    expect(file.filename).toBe('reports-2026.csv');
    await expect(file.blob.text()).resolves.toContain('a,b');
  });

  it('omits empty filters and sanitises server filenames', async () => {
    const fetchMock = vi.fn(async () => new Response('x', { status: 200 }));
    vi.stubGlobal('fetch', fetchMock);
    const file = await downloadReportsCsv('', '');
    expect((fetchMock.mock.calls[0] as unknown as [string])[0]).toBe('/api/admin/reports/export.csv');
    expect(file.filename).toBe('ehgezly-reports.csv');
    expect(filenameFromContentDisposition(
      "attachment; filename*=UTF-8''..%2Fevil.csv", 'fallback.csv')).toBe('_evil.csv');
    expect(filenameFromContentDisposition(null, 'fallback.csv')).toBe('fallback.csv');
  });

  it('maps download errors to ApiError', async () => {
    vi.stubGlobal('fetch', vi.fn(async () => jsonResponse(403, { error: 'forbidden' })));
    const err = await downloadReportsCsv('', '').catch((e: unknown) => e);
    expect(err).toBeInstanceOf(ApiError);
    expect((err as ApiError).status).toBe(403);
  });
});
