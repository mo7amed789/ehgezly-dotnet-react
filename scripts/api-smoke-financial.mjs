#!/usr/bin/env node
// Deliberately mutating regression: ONLY an explicitly supplied disposable Round5A1 database.
// Example: node scripts/api-smoke-financial.mjs http://localhost:5081 <.../round5a1/isolated.db> --allow-disposable-writes
import assert from 'node:assert/strict';
import path from 'node:path';
import { DatabaseSync } from 'node:sqlite';

const [base, file, permission] = process.argv.slice(2);
assert.equal(permission, '--allow-disposable-writes');
assert.ok(file && path.resolve(file).toLowerCase().includes('round5a1'), 'Disposable database path must contain round5a1');
const url = new URL(base);
assert.ok(['localhost', '127.0.0.1'].includes(url.hostname) && url.port === '5081', 'Only isolated port 5081 is allowed');
const db = new DatabaseSync(file, { timeout: 5000 });
const checks = [];
const suffix = Date.now();
async function call(method, route, body, token, expected = 200) {
  const response = await fetch(`${base}${route}`, {
    method, headers: { 'content-type': 'application/json', 'x-auth-mode': 'bearer', 'x-ehgezly-client': 'web', ...(token ? { authorization: `Bearer ${token}` } : {}) },
    body: body === undefined ? undefined : JSON.stringify(body),
  });
  const text = await response.text();
  assert.equal(response.status, expected, `${method} ${route}: ${text.slice(0, 200)}`);
  checks.push(`${method} ${route} ${expected}`);
  return text ? JSON.parse(text) : null;
}
const admin = (await call('POST', '/api/auth/demo', { role: 'PlatformAdmin' })).token;
const patient = (await call('POST', '/api/auth/demo', { role: 'Patient' })).token;
const reception = (await call('POST', '/api/auth/demo', { role: 'Receptionist' })).token;
const doctor = (await call('POST', '/api/auth/demo', { role: 'Doctor' })).token;
const before = db.prepare('SELECT COUNT(*) AS n FROM Appointments').get().n;
db.prepare('UPDATE DoctorClinics SET ConsultationPrice=500 WHERE DoctorID=1 AND ClinicID=1').run();
const policy = { collectionModel: 'BookingDeposit', depositCalculationType: 'FixedAmount', fixedDepositMinor: 5000,
  currency: 'EGP', cashBookingEnabled: true, onlineBookingEnabled: true };
await call('POST', '/api/admin/clinics/1/payment-policy', policy, undefined, 401);
for (const token of [patient, reception, doctor]) await call('POST', '/api/admin/clinics/1/payment-policy', policy, token, 403);
await call('POST', '/api/admin/clinics/1/payment-policy', policy, admin);
await call('POST', '/api/admin/clinics/1/payment-policy', { ...policy, currency: 'USD' }, admin, 400);
const profiles = await call('GET', '/api/patients/mine', undefined, patient);
const sessions = await call('GET', '/api/sessions', undefined, reception);
const today = new Intl.DateTimeFormat('en-CA', { timeZone: 'Africa/Cairo' }).format(new Date());
const session = sessions.find(s => s.doctorId === 1 && s.clinicId === 1 && s.date > today &&
  !db.prepare('SELECT 1 FROM Appointments WHERE SessionID=?').get(s.sessionId));
assert.ok(session, 'Need an unused future session');
const book = (start) => call('POST', '/api/appointments', { sessionID: session.sessionId,
  startMinutes: start, patientID: profiles[0].id, paymentMethod: 'Online' }, patient);
const booking = await book(session.startMinutes);
assert.equal(booking.status, 'Pending');
assert.equal(booking.financial.consultationAmountMinor, 50000);
assert.equal(booking.financial.requiredOnlineAmountMinor, 5000);
assert.equal(db.prepare('SELECT COUNT(*) AS n FROM Payments WHERE AppointmentID=? AND PaidAt IS NOT NULL').get(booking.id).n, 0);
const key = `financial-${suffix}`;
const checkout = await call('POST', '/api/payments/checkout', { appointmentId: booking.id, idempotencyKey: key }, patient);
assert.equal(checkout.amountMinor, 5000);
assert.equal((await call('POST', '/api/payments/checkout', { appointmentId: booking.id, idempotencyKey: key }, patient)).attemptId, checkout.attemptId);
const paid = await call('POST', `/api/appointments/${booking.id}/pay-online`, { idempotencyKey: key }, patient);
assert.equal(paid.status, 'Confirmed'); assert.equal(paid.paid, false);
assert.equal(paid.financial.netCapturedMinor, 5000); assert.equal(paid.financial.outstandingBalanceMinor, 45000);
await call('POST', `/api/appointments/${booking.id}/pay-online`, { idempotencyKey: key }, patient);
assert.equal(db.prepare("SELECT COUNT(*) AS n FROM AuditLogs WHERE Action='payment.online_succeeded' AND EntityId=?")
  .get(String(paid.paymentId)).n, 1);
await call('POST', `/api/appointments/${booking.id}/pay`, {}, patient, 403);
const settled = await call('POST', `/api/appointments/${booking.id}/pay`, {}, reception);
assert.equal(settled.financial.grossCapturedMinor, 50000); assert.equal(settled.financial.outstandingBalanceMinor, 0);
await call('POST', `/api/appointments/${booking.id}/pay`, {}, reception, 409);
const rows = db.prepare('SELECT * FROM Payments WHERE AppointmentID=? AND PaidAt IS NOT NULL').all(booking.id);
assert.equal(rows.length, 2); assert.equal(Number(rows.find(p => p.Purpose === 'ClinicBalance').Amount), 450);
const deposit = rows.find(p => p.Purpose === 'BookingDeposit');
const refundRoute = `/api/admin/payments/${deposit.PaymentID}/refund`;
await call('POST', refundRoute, { amount: 51, idempotencyKey: `${key}-bad` }, admin, 400);
await call('POST', refundRoute, { amount: 20, idempotencyKey: `${key}-part` }, admin);
assert.equal(Number(db.prepare('SELECT RefundedAmount FROM Payments WHERE PaymentID=?').get(deposit.PaymentID).RefundedAmount), 20);
await call('POST', refundRoute, { amount: 30, idempotencyKey: `${key}-rest` }, admin);
assert.equal((await call('POST', refundRoute, { amount: 30, idempotencyKey: `${key}-rest` }, admin)).replayed, true);
assert.equal(db.prepare('SELECT COUNT(*) AS n FROM PaymentRefunds WHERE PaymentID=?').get(deposit.PaymentID).n, 2);
await call('POST', refundRoute, { amount: 1, idempotencyKey: `${key}-excess` }, admin, 400);
await call('POST', `/api/appointments/${booking.id}/status`, { status: 'Cancelled' }, patient, 400); // clinic cash is still held
const expired = await book(session.startMinutes + 60);
db.prepare('UPDATE Appointments SET HoldExpiresAt=? WHERE AppointmentID=?').run('2000-01-01 00:00:00', expired.id);
await call('POST', `/api/appointments/${expired.id}/pay-online`, { idempotencyKey: `${key}-expired` }, patient, 409);
assert.equal(db.prepare('SELECT BookingStatusID FROM Appointments WHERE AppointmentID=?').get(expired.id).BookingStatusID, 6);
await call('POST', '/api/payments/checkout', { appointmentId: expired.id, idempotencyKey: `${key}-cancelled` }, patient, 409);
const pending = await book(session.startMinutes + 120);
await call('POST', '/api/payments/checkout', { appointmentId: pending.id, idempotencyKey: `${key}-pending` }, patient);
await call('POST', '/api/payments/checkout', { appointmentId: pending.id, idempotencyKey: key }, patient, 409);
const report = await call('GET', '/api/admin/reports', undefined, admin);
const ledger = db.prepare('SELECT Amount, RefundedAmount FROM Payments WHERE PaidAt IS NOT NULL').all();
assert.equal(report.grossCapturedFunds, ledger.reduce((s, p) => s + Number(p.Amount), 0));
assert.equal(report.netCapturedFunds, ledger.reduce((s, p) => s + Number(p.Amount) - Number(p.RefundedAmount), 0));
assert.equal(db.prepare('SELECT COUNT(*) AS n FROM Notifications WHERE RelatedAppointmentID=?').get(booking.id).n, 5);
// Email/SMTP removed (2026-12-24): no NotificationOutbox table exists any more.
assert.equal(db.prepare("SELECT COUNT(*) AS n FROM sqlite_master WHERE type='table' AND name='NotificationOutbox'").get().n, 0);
assert.equal(db.prepare('SELECT COUNT(*) AS n FROM Appointments').get().n - before, 3);
assert.equal(db.prepare('PRAGMA integrity_check').get().integrity_check, 'ok');
assert.equal(db.prepare('PRAGMA foreign_key_check').all().length, 0);
db.close();
console.log(JSON.stringify({ ok: true, checks: checks.length, outcomes: checks,
  workedExample: { consultationMinor: 50000, depositMinor: 5000, cashBalanceMinor: 45000, depositRefundMinor: 5000 },
  report }, null, 2));
