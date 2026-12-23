#!/usr/bin/env node
// Broad replacement for the missing original API smoke scripts.
// Read-only after demo login: it covers public, patient, receptionist, admin,
// notifications, reports, payment ledger and Round 5A policy/attempt surfaces.

const base = (process.argv[2] || 'http://localhost:5080').replace(/\/$/, '');
const checks = [];

async function call(method, path, body, token) {
  const response = await fetch(`${base}${path}`, {
    method,
    headers: { 'content-type': 'application/json', ...(token ? { authorization: `Bearer ${token}` } : {}) },
    body: body === undefined ? undefined : JSON.stringify(body),
  });
  const text = await response.text();
  let data = null;
  try { data = text ? JSON.parse(text) : null; } catch { /* status is enough for this smoke */ }
  if (!response.ok) throw new Error(`${method} ${path} -> ${response.status}: ${text.slice(0, 240)}`);
  checks.push(`${method} ${path} ${response.status}`);
  return data;
}

const health = await call('GET', '/api/health');
if (health.status !== 'ok' || health.db !== 'ok') throw new Error('health did not report an operational database');
await call('GET', '/api/public/specializations');
await call('GET', '/api/public/clinics');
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
await call('GET', '/api/admin/clinics/1/payment-policy', undefined, admin.token);
await call('GET', '/api/admin/audit-logs', undefined, admin.token);

console.log(JSON.stringify({ ok: true, base, checks }, null, 2));
