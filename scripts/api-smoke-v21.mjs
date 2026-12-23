#!/usr/bin/env node
// Broad API smoke (public, patient, receptionist, admin, notifications, reports,
// payment ledger, Round 5A policy/attempt surfaces). Demo logins create sessions,
// so — like the sibling smoke scripts — this refuses anything except an isolated
// disposable instance: loopback only, isolated port 5084, explicit write
// permission, and a disposable DB path. Never point it at Development/Production.
// Usage: node scripts/api-smoke-v21.mjs http://127.0.0.1:5084 <.../v21-disposable.db> --allow-disposable-writes
import assert from 'node:assert/strict';
import path from 'node:path';

const [baseArg, file, permission] = process.argv.slice(2);
assert.equal(permission, '--allow-disposable-writes', 'Explicit write permission is required');
assert.ok(file, 'Pass the disposable v21 database path');
const dbPath = path.resolve(file);
assert.ok(dbPath.toLowerCase().includes('v21') || dbPath.toLowerCase().includes('disposable'),
  'Database path must contain v21 or disposable');
assert.ok(!dbPath.toLowerCase().endsWith(path.join('ehgezly.api', 'ehgezly.db')),
  'Refusing the Development database');
const url = new URL(baseArg);
assert.ok(['localhost', '127.0.0.1'].includes(url.hostname) && url.port === '5084',
  'Only isolated loopback port 5084 is allowed');
const base = baseArg.replace(/\/$/, '');
const checks = [];

async function call(method, route, body, token) {
  const response = await fetch(`${base}${route}`, {
    method,
    headers: { 'content-type': 'application/json', 'x-auth-mode': 'bearer', 'x-ehgezly-client': 'web', ...(token ? { authorization: `Bearer ${token}` } : {}) },
    body: body === undefined ? undefined : JSON.stringify(body),
  });
  const text = await response.text();
  let data = null;
  try { data = text ? JSON.parse(text) : null; } catch { /* status is enough for this smoke */ }
  if (!response.ok) throw new Error(`${method} ${route} -> ${response.status}: ${text.slice(0, 240)}`);
  checks.push(`${method} ${route} ${response.status}`);
  return data;
}

const health = await call('GET', '/api/health');
if (health.status !== 'ok' || health.db !== 'ok') throw new Error('health did not report an operational database');
await call('GET', '/api/health/live');
await call('GET', '/api/health/ready');
await call('GET', '/api/public/specializations');
const publicClinics = await call('GET', '/api/public/clinics');
const doctors = await call('GET', '/api/public/doctors');
if (!Array.isArray(doctors) || doctors.length === 0) throw new Error('public doctor directory is empty');
await call('GET', `/api/public/doctors/${doctors[0].doctorId}`);

const patient = await call('POST', '/api/auth/demo', { role: 'Patient' });
await call('GET', '/api/me', undefined, patient.token);
await call('GET', '/api/patients/mine', undefined, patient.token);
await call('GET', '/api/appointments', undefined, patient.token);
await call('GET', '/api/notifications', undefined, patient.token);
await call('GET', '/api/notifications/unread-count', undefined, patient.token);
await call('GET', '/api/notifications/preferences', undefined, patient.token);

const receptionist = await call('POST', '/api/auth/demo', { role: 'Receptionist' });
await call('GET', '/api/me', undefined, receptionist.token);
await call('GET', '/api/appointments', undefined, receptionist.token);
await call('GET', '/api/sessions', undefined, receptionist.token);

const admin = await call('POST', '/api/auth/demo', { role: 'PlatformAdmin' });
await call('GET', '/api/admin/reports', undefined, admin.token);
await call('GET', '/api/admin/payments', undefined, admin.token);
const clinicId = Array.isArray(publicClinics) && publicClinics.length > 0
  ? (publicClinics[0].id ?? publicClinics[0].clinicId) : null;
assert.ok(clinicId, 'public clinic list is empty; cannot check payment policy');
await call('GET', `/api/admin/clinics/${clinicId}/payment-policy`, undefined, admin.token);
await call('GET', '/api/admin/audit-logs', undefined, admin.token);

console.log(JSON.stringify({ ok: true, base, checks }, null, 2));
