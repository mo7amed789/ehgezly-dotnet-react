#!/usr/bin/env node
// Mutating Round 6A smoke: only run against an isolated disposable DB/API instance.
// Usage: node scripts/api-smoke-queue.mjs http://localhost:5082 <round6a-disposable.db> <confirmed-today-appointment-id> --allow-disposable-writes
import assert from 'node:assert/strict';
import path from 'node:path';
import { DatabaseSync } from 'node:sqlite';

const [base, file, appointmentText, permission] = process.argv.slice(2);
assert.equal(permission, '--allow-disposable-writes', 'Explicit write permission is required');
assert.ok(file && path.resolve(file).toLowerCase().includes('round6a'), 'Database path must contain round6a');
const url = new URL(base);
assert.ok(['localhost', '127.0.0.1'].includes(url.hostname) && url.port === '5082', 'Only isolated port 5082 is allowed');
const appointmentId = Number(appointmentText);
assert.ok(Number.isInteger(appointmentId) && appointmentId > 0, 'Pass a confirmed appointment ID');

const db = new DatabaseSync(file, { timeout: 5000 });
const source = db.prepare(`SELECT a.AppointmentID, a.BookingStatusID, a.SessionID, a.AppointmentDate,
  q.Id AS QueueEntryId, q.TicketNumber, q.Status AS QueueEntryStatus
  FROM Appointments a LEFT JOIN QueueEntries q ON q.AppointmentId=a.AppointmentID
  WHERE a.AppointmentID=?`).get(appointmentId);
assert.ok(source, `Appointment ${appointmentId} not found in disposable database`);
assert.equal(source.BookingStatusID, 2, 'Appointment must be Confirmed before smoke starts');
const cairoToday = new Intl.DateTimeFormat('en-CA', { timeZone: 'Africa/Cairo' }).format(new Date());
assert.equal(source.AppointmentDate, cairoToday, 'Appointment must be scheduled for today in Cairo');
assert.equal(source.QueueEntryId, null, 'Appointment must not already have a queue ticket');
db.close();

const checks = [];
async function call(method, route, body, token, expected = 200) {
  const response = await fetch(`${base}${route}`, {
    method,
    headers: { 'content-type': 'application/json', 'x-auth-mode': 'bearer', 'x-ehgezly-client': 'web', ...(token ? { authorization: `Bearer ${token}` } : {}) },
    body: body === undefined ? undefined : JSON.stringify(body),
  });
  const text = await response.text();
  assert.equal(response.status, expected, `${method} ${route}: ${text.slice(0, 240)}`);
  checks.push(`${method} ${route} ${expected}`);
  return text ? JSON.parse(text) : null;
}

const receptionist = (await call('POST', '/api/auth/demo', { role: 'Receptionist' })).token;
const checkedIn = await call('POST', `/api/appointments/${appointmentId}/status`, { status: 'CheckedIn' }, receptionist);
assert.equal(checkedIn.status, 'CheckedIn');
assert.ok(checkedIn.ticketNumber > 0);
assert.ok(checkedIn.queueEntryId > 0);
const replay = await call('POST', `/api/appointments/${appointmentId}/status`, { status: 'CheckedIn' }, receptionist);
assert.equal(replay.ticketNumber, checkedIn.ticketNumber, 'Repeated check-in must return the stable ticket');
const queue = await call('GET', `/api/queues/sessions/${source.SessionID}`, undefined, receptionist);
assert.ok(queue.entries.some(x => x.id === checkedIn.queueEntryId && x.ticketNumber === checkedIn.ticketNumber));
assert.equal(queue.status, 'Open');
console.log(JSON.stringify({ ok: true, checks: checks.length, outcomes: checks,
  appointmentId, sessionId: source.SessionID, ticketNumber: checkedIn.ticketNumber,
  note: 'The appointment remains CheckedIn in this disposable DB; this smoke does not call or complete a patient.' }, null, 2));
