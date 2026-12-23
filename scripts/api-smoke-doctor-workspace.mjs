#!/usr/bin/env node
// Mutating Round 7A doctor-workspace smoke. Run only against an isolated disposable
// SQLite database + local host on port 5083. Never point this at the Development database.
// Usage: node scripts/api-smoke-doctor-workspace.mjs http://127.0.0.1:5083 <round7a-disposable.db> --allow-disposable-writes
import assert from 'node:assert/strict';
import path from 'node:path';
import { DatabaseSync } from 'node:sqlite';

const [base, file, permission] = process.argv.slice(2);
assert.equal(permission, '--allow-disposable-writes', 'Explicit write permission is required');
assert.ok(file, 'Pass the disposable round7a database path');
const dbPath = path.resolve(file);
assert.ok(dbPath.toLowerCase().includes('round7a'), 'Database path must contain round7a');
assert.ok(!dbPath.toLowerCase().endsWith(path.join('ehgezly.api', 'ehgezly.db')), 'Refusing the Development database');
const url = new URL(base);
assert.ok(['localhost', '127.0.0.1'].includes(url.hostname) && url.port === '5083', 'Only isolated port 5083 is allowed');

const checks = [];
async function call(method, route, body, token, expected = 200) {
  const response = await fetch(`${base}${route}`, {
    method,
    headers: { 'content-type': 'application/json', 'x-auth-mode': 'bearer', 'x-ehgezly-client': 'web', ...(token ? { authorization: `Bearer ${token}` } : {}) },
    body: body === undefined ? undefined : JSON.stringify(body),
  });
  const text = await response.text();
  assert.equal(response.status, expected, `${method} ${route}: expected ${expected} got ${response.status}: ${text.slice(0, 300)}`);
  checks.push(`${method} ${route} ${expected}`);
  if (!text) return null;
  try { return JSON.parse(text); } catch { return text; }
}
function rawCall(method, route, token) {
  return fetch(`${base}${route}`, { method, headers: { 'x-auth-mode': 'bearer', 'x-ehgezly-client': 'web', ...(token ? { authorization: `Bearer ${token}` } : {}) } });
}
function cairoToday() {
  return new Intl.DateTimeFormat('en-CA', { timeZone: 'Africa/Cairo', year: 'numeric', month: '2-digit', day: '2-digit' }).format(new Date());
}
function cairoDatePlus(days) {
  const parts = cairoToday().split('-').map(Number);
  const d = new Date(Date.UTC(parts[0], parts[1] - 1, parts[2] + days));
  return d.toISOString().slice(0, 10);
}
function cairoWallToUtcIso(date, hour, minute) {
  const [y, m, d] = date.split('-').map(Number);
  const wallAsUtc = Date.UTC(y, m - 1, d, hour, minute);
  const fmt = new Intl.DateTimeFormat('en-GB', { timeZone: 'Africa/Cairo', year: 'numeric', month: '2-digit',
    day: '2-digit', hour: '2-digit', minute: '2-digit', hourCycle: 'h23' }).formatToParts(new Date(wallAsUtc));
  const get = (type) => Number(fmt.find((p) => p.type === type)?.value ?? '0');
  const rendered = Date.UTC(get('year'), get('month') - 1, get('day'), get('hour'), get('minute'));
  return new Date(wallAsUtc - (rendered - wallAsUtc)).toISOString();
}

const NOTE = 'SMOKE-NOTE-MARKER-7A ملاحظة سريرية عربية';
const ADDENDUM = 'SMOKE-ADDENDUM-MARKER-7A تصحيح';
const CASE = 'SMOKE-CASE-MARKER-7A حالة متابعة';
const PLAN = 'SMOKE-PLAN-MARKER-7A خطة متابعة';
const markers = ['SMOKE-NOTE-MARKER-7A', 'SMOKE-ADDENDUM-MARKER-7A', 'SMOKE-CASE-MARKER-7A', 'SMOKE-PLAN-MARKER-7A'];
function assertNoMarkers(text, label) {
  for (const m of markers) assert.ok(!String(text).includes(m), `${label} leaked ${m}`);
}

const doctor = (await call('POST', '/api/auth/demo', { role: 'Doctor' })).token;
const patient = (await call('POST', '/api/auth/demo', { role: 'Patient' })).token;
const reception = (await call('POST', '/api/auth/demo', { role: 'Receptionist' })).token;

// Isolation checks before mutation.
await call('GET', '/api/doctor-workspace/overview', undefined, null, 401);
await call('GET', '/api/doctor-workspace/overview', undefined, patient, 403);
await call('GET', '/api/doctor-workspace/patients/1/timeline', undefined, reception, 403);

const sessions = await call('GET', '/api/sessions', undefined, doctor);
const today = cairoToday();
const futureSession = sessions.find((s) => s.doctorId === 1 && s.clinicId === 1 && s.date > today);
assert.ok(futureSession, 'Seeded doctor session not found');
const booked = await call('POST', '/api/appointments', {
  sessionId: futureSession.sessionId, startMinutes: futureSession.startMinutes, patientId: 1,
}, patient);
const appointmentId = booked.id;
assert.ok(appointmentId > 0);

// Move the synthetic booking to the doctor's disposable today session so queue flows can be smoke-tested.
const db = new DatabaseSync(dbPath, { timeout: 5000 });
const todaySession = db.prepare(`SELECT SessionID FROM DoctorSessions
  WHERE DoctorID = 1 AND ClinicID = 1 AND SessionDate = ? AND IsActive = 1 ORDER BY StartTime LIMIT 1`).get(today);
assert.ok(todaySession, 'Today session not found in disposable DB');
db.prepare(`UPDATE Appointments SET SessionID = ?, AppointmentDate = ?, AppointmentTime = '09:00:00'
  WHERE AppointmentID = ?`).run(todaySession.SessionID, today, appointmentId);

const overview = await call('GET', '/api/doctor-workspace/overview', undefined, doctor);
assert.ok(overview.queue && Array.isArray(overview.queue.next), 'Overview must expose safe queue summary');
assert.ok(overview.appointments.some((a) => a.appointmentId === appointmentId));

const timeline = await call('GET', '/api/doctor-workspace/patients/1/timeline', undefined, doctor);
assert.ok(timeline.encounters.some((e) => e.appointmentId === appointmentId));

const draft = await call('PUT', `/api/doctor-workspace/appointments/${appointmentId}/note`, { body: NOTE, version: 0 }, doctor);
assert.equal(draft.version, 1);
assert.equal(draft.body, NOTE);
const stale = await call('PUT', `/api/doctor-workspace/appointments/${appointmentId}/note`, { body: 'stale', version: 0 }, doctor, 409);
assert.equal(stale.error, 'note_version_conflict');
assertNoMarkers(JSON.stringify(stale), 'stale error');
const updated = await call('PUT', `/api/doctor-workspace/appointments/${appointmentId}/note`, { body: NOTE + ' updated', version: 1 }, doctor);
assert.equal(updated.version, 2);
const finalized = await call('POST', `/api/doctor-workspace/appointments/${appointmentId}/note/finalize`, { version: 2 }, doctor);
assert.equal(finalized.status, 'Finalized');
await call('PUT', `/api/doctor-workspace/appointments/${appointmentId}/note`, { body: 'rewrite', version: finalized.version }, doctor, 409);
const addendum = await call('POST', `/api/doctor-workspace/appointments/${appointmentId}/note/addenda`, { body: ADDENDUM }, doctor);
assert.ok(addendum.addendumId > 0);

const caseRow = await call('POST', '/api/doctor-workspace/cases', { appointmentId, label: CASE }, doctor);
const caseId = caseRow.caseId;
const dueDate = cairoDatePlus(3);
const followUp = await call('POST', '/api/doctor-workspace/follow-ups', {
  appointmentId, caseId, dueAtUtc: cairoWallToUtcIso(dueDate, 10, 0), plan: PLAN,
}, doctor);
assert.equal(followUp.status, 'NeedsScheduling');
assert.equal(followUp.bookedAppointmentId, null);
const fakeScheduled = await call('PUT', `/api/doctor-workspace/follow-ups/${followUp.id}/status`, { status: 'Scheduled' }, doctor, 409);
assert.equal(fakeScheduled.error, 'book_through_available_session');

const dueSession = sessions.find((s) => s.doctorId === 1 && s.clinicId === 1 && s.date === dueDate);
assert.ok(dueSession, 'Due-date session not found');
const bookedFollowUp = await call('POST', `/api/doctor-workspace/follow-ups/${followUp.id}/book`, {
  sessionId: dueSession.sessionId, startMinutes: 10 * 60,
}, doctor);
assert.equal(bookedFollowUp.status, 'Scheduled');
assert.ok(bookedFollowUp.bookedAppointmentId > 0);

// Queue check-in and privacy boundaries.
const checkedIn = await call('POST', `/api/appointments/${appointmentId}/status`, { status: 'CheckedIn' }, reception);
assert.ok(checkedIn.ticketNumber > 0);

const authorizedTimeline = await call('GET', '/api/doctor-workspace/patients/1/timeline', undefined, doctor);
const timelineText = JSON.stringify(authorizedTimeline);
assert.ok(timelineText.includes('SMOKE-NOTE-MARKER-7A'));
assert.ok(timelineText.includes('SMOKE-ADDENDUM-MARKER-7A'));
const overviewText = JSON.stringify(await call('GET', '/api/doctor-workspace/overview', undefined, doctor));
assert.ok(!overviewText.includes('SMOKE-NOTE-MARKER-7A') && !overviewText.includes('SMOKE-ADDENDUM-MARKER-7A'));

for (const [label, route, token] of [
  ['doctor appointments', '/api/appointments', doctor],
  ['patient appointments', '/api/appointments', patient],
  ['reception appointments', '/api/appointments', reception],
  ['staff queue snapshot', `/api/queues/sessions/${todaySession.SessionID}`, doctor],
  ['reception queue snapshot', `/api/queues/sessions/${todaySession.SessionID}`, reception],
  ['patient queue', `/api/queues/appointments/${appointmentId}`, patient],
  ['patient notifications', '/api/notifications', patient],
]) {
  const response = await rawCall('GET', route, token);
  assert.equal(response.status, 200, `${label} -> ${response.status}`);
  assertNoMarkers(await response.text(), label);
  checks.push(`no-leak ${label}`);
}

const pairing = await call('POST', `/api/queues/sessions/${todaySession.SessionID}/display-pairing`, {
  label: 'Synthetic smoke display', roomLabel: 'Room 1',
}, doctor);
const paired = await call('POST', '/api/display/pair', { code: pairing.code });
const displaySnapshot = await rawCall('GET', '/api/display/snapshot', paired.token);
assert.equal(displaySnapshot.status, 200);
assertNoMarkers(await displaySnapshot.text(), 'display snapshot');
checks.push('no-leak display snapshot');

// Audit rows contain identifiers and status codes only, never note/addendum/case/plan text or tokens.
const auditRows = db.prepare('SELECT Action, EntityType, EntityId, DetailsJson FROM AuditLogs').all();
const auditText = JSON.stringify(auditRows);
assertNoMarkers(auditText, 'audit logs');
const actions = new Set(auditRows.map((r) => r.Action));
for (const action of ['clinical_note.created', 'clinical_note.updated', 'clinical_note.finalized',
  'clinical_note.addendum_added', 'clinical_chart.viewed', 'care_case.created', 'follow_up.created', 'follow_up.booked']) {
  assert.ok(actions.has(action), `missing audit action ${action}`);
}
assert.ok(!auditText.includes(paired.token), 'display token must not be stored in audit logs');
db.close();

console.log(JSON.stringify({
  ok: true,
  checks: checks.length,
  appointmentId,
  followUpId: followUp.id,
  bookedAppointmentId: bookedFollowUp.bookedAppointmentId,
  noteVersion: finalized.version,
  outcomes: checks,
  note: 'Synthetic Round 7A smoke on a disposable database only. No external messages were sent.',
}, null, 2));
