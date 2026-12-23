#!/usr/bin/env node
// EhGezly SQLite data-safety tool (Round 3 Task B).
//
// Uses Node's built-in node:sqlite (SQLite online backup API) so backups are consistent even
// while the API is writing in WAL mode. No sqlite3.exe / extra dependencies required.
//
// Commands (stdout is always one JSON object; diagnostics go to stderr):
//   backup <sourceDb> <destDb> [--retries 5]
//       Online backup -> <destDb>.partial, independent verification (integrity_check,
//       foreign_key_check, core tables, overlap triggers), sha256, then atomic rename to <destDb>.
//       On any failure the partial files are removed and <destDb> is never published.
//   verify <dbFile> [--sha256 <hex>]
//       Independent verification of a database file (read-only).
//   restore-test <backupDb> [--sha256 <hex>]
//       Copies the backup to a disposable temp dir (never touches the backup or live DB),
//       validates checksum when given, integrity/FK/tables/indexes/triggers, reads
//       representative rows, proves disposable writes work and the overlap trigger still
//       rejects overlapping appointments, then removes the temp dir.
//   counts <dbFile>
//       Row counts + max primary keys per table (used to compare before/after migrations).
//
// Exit code 0 = ok, 1 = failed verification/operation, 2 = usage error.

import { createHash } from 'node:crypto';
import fs from 'node:fs';
import os from 'node:os';
import path from 'node:path';

const nodeMajor = Number(process.versions.node.split('.')[0]);
if (nodeMajor !== 26) {
  console.error(`EhGezly database tooling requires Node.js 26.x (detected ${process.versions.node}).`);
  process.exit(2);
}
const { DatabaseSync, backup } = await import('node:sqlite');

const CORE_TABLES = [
  'AppointmentStatusHistory', 'Appointments', 'BookingStatuses', 'ClinicReceptionists', 'Clinics',
  'ContactMessages', 'DoctorClinics', 'DoctorScheduleExceptions', 'DoctorSchedules', 'DoctorSessions',
  'Doctors', 'Genders', 'Notifications', 'Patients', 'PaymentMethods', 'PaymentRefunds',
  'PaymentStatuses', 'Payments', 'Receptionists', 'Reviews', 'Roles', 'Specializations',
  'UserRoles', 'Users',
];
const CORE_TRIGGERS = ['trg_Appointments_NoOverlap_Insert', 'trg_Appointments_NoOverlap_Update'];
const CORE_INDEXES = [
  'IX_Users_Email', 'IX_Users_Phone', 'IX_Doctors_UserID', 'IX_Receptionists_UserID',
  'IX_Reviews_AppointmentID', 'IX_PaymentRefunds_IdempotencyKey',
  'IX_Appointments_DoctorID_AppointmentDate_AppointmentTime', 'IX_Patients_OwnerUserID',
];
const AUDIT_INDEXES = [
  'IX_AuditLogs_OccurredAtUtc', 'IX_AuditLogs_ActorUserId', 'IX_AuditLogs_Action',
  'IX_AuditLogs_EntityType_EntityId',
];
const ROUND4_TABLES = ['NotificationOutbox', 'NotificationPreferences'];
const ROUND4_INDEXES = [
  'IX_NotificationOutbox_DeduplicationKey',
  'IX_NotificationOutbox_LeaseExpiresAtUtc',
  'IX_NotificationOutbox_RecipientUserID',
  'IX_NotificationOutbox_Status_AvailableAtUtc',
  'IX_NotificationPreferences_UserID',
];
const ROUND5_TABLES = [
  'ClinicPaymentPolicies', 'AppointmentFinancialTerms', 'PaymentAttempts',
  'PaymentProviderEvents', 'PaymentRefundRequests',
];
const ROUND5_INDEXES = [
  'IX_AppointmentFinancialTerms_PaymentPolicyId', 'IX_ClinicPaymentPolicies_ClinicID',
  'IX_ClinicPaymentPolicies_ClinicID_Version', 'IX_PaymentAttempts_AppointmentID_Purpose',
  'IX_PaymentAttempts_IdempotencyKey', 'IX_PaymentAttempts_MerchantReference',
  'IX_PaymentAttempts_PaymentID', 'IX_PaymentAttempts_Provider_ProviderOrderReference',
  'IX_PaymentAttempts_Provider_ProviderTransactionReference', 'IX_PaymentProviderEvents_PaymentAttemptId',
  'IX_PaymentProviderEvents_Provider_ProviderEventReference', 'IX_PaymentRefundRequests_IdempotencyKey',
  'IX_PaymentRefundRequests_PaymentID', 'IX_PaymentRefundRequests_RefundID',
  'IX_PaymentRefundRequests_Provider_ProviderRefundReference',
];
const ROUND6_TABLES = ['SessionQueues', 'QueueEntries'];
const ROUND6_INDEXES = [
  'IX_SessionQueues_DoctorSessionId', 'IX_QueueEntries_AppointmentId', 'IX_QueueEntries_DoctorId_Status',
  'IX_QueueEntries_SessionQueueId_Status_TicketNumber', 'IX_QueueEntries_SessionQueueId_TicketNumber',
];
const ROUND6E_TABLES = ['QueueDisplayDevices'];
const ROUND6E_INDEXES = [
  'IX_QueueDisplayDevices_DoctorSessionId', 'IX_QueueDisplayDevices_PairingCodeHash',
  'IX_QueueDisplayDevices_TokenHash',
];
const ROUND7A_TABLES = ['CareCases', 'ClinicalNotes', 'ClinicalNoteAddenda', 'CareFollowUps'];
const ROUND7A_TRIGGERS = [
  'trg_ClinicalNotes_Finalized_NoUpdate', 'trg_ClinicalNotes_Finalized_NoDelete',
  'trg_ClinicalNoteAddenda_NoUpdate', 'trg_ClinicalNoteAddenda_NoDelete',
];
const ROUND7A_INDEXES = [
  'IX_CareCases_ClinicId', 'IX_CareCases_DoctorId', 'IX_CareCases_PatientId_ClinicId_DoctorId_Status',
  'IX_CareFollowUps_BookedAppointmentId', 'IX_CareFollowUps_CareCaseId', 'IX_CareFollowUps_ClinicId',
  'IX_CareFollowUps_DoctorId_ClinicId_Status_DueAtUtc', 'IX_CareFollowUps_PatientId',
  'IX_CareFollowUps_SourceAppointmentId', 'IX_ClinicalNoteAddenda_ClinicalNoteId_CreatedAtUtc',
  'IX_ClinicalNotes_AppointmentId', 'IX_ClinicalNotes_CareCaseId', 'IX_ClinicalNotes_ClinicId',
  'IX_ClinicalNotes_DoctorId', 'IX_ClinicalNotes_PatientId_ClinicId_DoctorId_CreatedAtUtc',
];
const ROUND7B_TABLES = [
  'CareCaseEncounterLinks', 'CareCaseHistories', 'CareCaseMilestones', 'CareCaseNoteLinks', 'CareFollowUpEvents',
];
const ROUND7B_INDEXES = [
  'IX_CareCases_DoctorId_ClinicId_Status_UpdatedAtUtc', 'IX_CareCases_SourceAppointmentId',
  'IX_CareCaseEncounterLinks_AppointmentId', 'IX_CareCaseEncounterLinks_CareCaseId_AppointmentId',
  'IX_CareCaseHistories_CareCaseId_CreatedAtUtc', 'IX_CareCaseMilestones_CareCaseId_Status_TargetDate',
  'IX_CareCaseMilestones_LinkedAppointmentId', 'IX_CareCaseNoteLinks_CareCaseId_ClinicalNoteId',
  'IX_CareCaseNoteLinks_ClinicalNoteId', 'IX_CareFollowUpEvents_AppointmentId',
  'IX_CareFollowUpEvents_CareFollowUpId_CreatedAtUtc', 'IX_CareFollowUps_LastMissedAppointmentId',
];
const KNOWN_MIGRATIONS = [
  '20261219110358_Round3Baseline', '20261219112536_Round3AuditLogs',
  '20261219143408_Round4Notifications', '20261219205607_Round5APaymentArchitecture',
  '20261221200522_Round6AClinicQueues', '20261222111050_Round6EDisplayAuth',
  '20261222155125_Round7ADoctorWorkspace', '20261223035544_Round7BCaseManagement',
];

function parseArgs(argv) {
  const positional = [];
  const flags = {};
  for (let i = 0; i < argv.length; i++) {
    const a = argv[i];
    if (a.startsWith('--')) {
      const key = a.slice(2);
      const next = argv[i + 1];
      if (next === undefined || next.startsWith('--')) { flags[key] = true; }
      else { flags[key] = next; i++; }
    } else positional.push(a);
  }
  return { positional, flags };
}

function out(obj, code = 0) {
  process.stdout.write(JSON.stringify(obj) + '\n');
  process.exit(code);
}

function sha256File(file) {
  return createHash('sha256').update(fs.readFileSync(file)).digest('hex');
}

function removeQuiet(file) {
  for (const f of [file, file + '-journal', file + '-wal', file + '-shm']) {
    try { fs.rmSync(f, { force: true }); } catch { /* best effort */ }
  }
}

function sleep(ms) { return new Promise(r => setTimeout(r, ms)); }

/** Verify database structure/contents with a fresh independent read-only connection. */
function inspect(file, shaExpected) {
  const res = {
    ok: false, file, size: fs.existsSync(file) ? fs.statSync(file).size : 0,
    sha256: fs.existsSync(file) ? sha256File(file) : null,
    checksumMatched: null,
    integrity: null, foreignKeyViolations: null,
    missingTables: [], missingTriggers: [], missingIndexes: [],
    migrations: [], migrationsContiguous: null, round7aMigrated: false, round7bMigrated: false,
    counts: {},
  };
  if (shaExpected) res.checksumMatched = res.sha256 === String(shaExpected).toLowerCase();
  if (!fs.existsSync(file) || res.size === 0) {
    res.error = 'file_missing_or_empty';
    return res;
  }
  let db;
  try {
    db = new DatabaseSync(file, { readOnly: true });
    const integrityRows = db.prepare('PRAGMA integrity_check').all();
    res.integrity = integrityRows.map(r => r.integrity_check).join('; ');
    if (res.integrity !== 'ok') {
      // A corrupt file may also fail the next pragmas; report what we have.
      res.error = 'integrity_check_failed';
      return res;
    }
    res.foreignKeyViolations = db.prepare('PRAGMA foreign_key_check').all().length;
    const objects = db.prepare("SELECT type, name FROM sqlite_master WHERE type IN ('table','trigger','index')").all();
    const tableSet = new Set(objects.filter(o => o.type === 'table').map(o => o.name));
    const migrations = tableSet.has('__EFMigrationsHistory')
      ? db.prepare('SELECT "MigrationId" FROM "__EFMigrationsHistory" ORDER BY "MigrationId"').all()
        .map(r => r.MigrationId)
      : [];
    const hasMigration = (id) => migrations.includes(id);
    const hasMigrationSuffix = (suffix) => migrations.some(m => m.endsWith(`_${suffix}`));
    const auditMigrated = hasMigration('20261219112536_Round3AuditLogs');
    const round4Migrated = hasMigration('20261219143408_Round4Notifications');
    const round5Migrated = hasMigration('20261219205607_Round5APaymentArchitecture');
    const round6Migrated = hasMigrationSuffix('Round6AClinicQueues');
    const round6eMigrated = hasMigrationSuffix('Round6EDisplayAuth');
    const round7aMigrated = hasMigrationSuffix('Round7ADoctorWorkspace');
    const round7bMigrated = hasMigrationSuffix('Round7BCaseManagement');
    res.round7aMigrated = round7aMigrated;
    res.round7bMigrated = round7bMigrated;
    res.migrations = migrations;
    res.migrationsContiguous = migrations.length > 0 &&
      migrations.every((m, i) => m === KNOWN_MIGRATIONS[i]);
    const triggerSet = new Set(objects.filter(o => o.type === 'trigger').map(o => o.name));
    const indexSet = new Set(objects.filter(o => o.type === 'index').map(o => o.name));
    res.missingTables = CORE_TABLES.filter(t => !tableSet.has(t));
    if (auditMigrated && !tableSet.has('AuditLogs')) res.missingTables.push('AuditLogs');
    if (round4Migrated) res.missingTables.push(...ROUND4_TABLES.filter(t => !tableSet.has(t)));
    if (round5Migrated) res.missingTables.push(...ROUND5_TABLES.filter(t => !tableSet.has(t)));
    if (round6Migrated) res.missingTables.push(...ROUND6_TABLES.filter(t => !tableSet.has(t)));
    if (round6eMigrated) res.missingTables.push(...ROUND6E_TABLES.filter(t => !tableSet.has(t)));
    if (round7aMigrated) res.missingTables.push(...ROUND7A_TABLES.filter(t => !tableSet.has(t)));
    if (round7bMigrated) res.missingTables.push(...ROUND7B_TABLES.filter(t => !tableSet.has(t)));
    res.missingTriggers = CORE_TRIGGERS.filter(t => !triggerSet.has(t));
    if (round7aMigrated) res.missingTriggers.push(...ROUND7A_TRIGGERS.filter(t => !triggerSet.has(t)));
    const requiredIndexes = [
      ...CORE_INDEXES,
      ...(round5Migrated ? ['IX_Payments_AppointmentID_Purpose'] : ['IX_Payments_AppointmentID']),
      ...(tableSet.has('AuditLogs') || auditMigrated ? AUDIT_INDEXES : []),
      ...(round4Migrated ? ROUND4_INDEXES : []),
      ...(round5Migrated ? ROUND5_INDEXES : []),
      ...(round6Migrated ? ROUND6_INDEXES : []),
      ...(round6eMigrated ? ROUND6E_INDEXES : []),
      ...(round7aMigrated ? ROUND7A_INDEXES.filter(i => !(round7bMigrated && i === 'IX_CareCases_DoctorId')) : []),
      ...(round7bMigrated ? ROUND7B_INDEXES : [])
    ];
    res.missingIndexes = requiredIndexes.filter(i => !indexSet.has(i));
    if (!res.missingTables.length) {
      for (const t of CORE_TABLES) res.counts[t] = db.prepare(`SELECT COUNT(*) AS c FROM "${t}"`).get().c;
      if (tableSet.has('AuditLogs')) res.counts.AuditLogs = db.prepare('SELECT COUNT(*) AS c FROM "AuditLogs"').get().c;
      for (const t of ROUND4_TABLES) if (tableSet.has(t)) res.counts[t] = db.prepare(`SELECT COUNT(*) AS c FROM "${t}"`).get().c;
      for (const t of ROUND6_TABLES) if (tableSet.has(t)) res.counts[t] = db.prepare(`SELECT COUNT(*) AS c FROM "${t}"`).get().c;
      for (const t of ROUND6E_TABLES) if (tableSet.has(t)) res.counts[t] = db.prepare(`SELECT COUNT(*) AS c FROM "${t}"`).get().c;
      for (const t of ROUND7A_TABLES) if (tableSet.has(t)) res.counts[t] = db.prepare(`SELECT COUNT(*) AS c FROM "${t}"`).get().c;
      for (const t of ROUND7B_TABLES) if (tableSet.has(t)) res.counts[t] = db.prepare(`SELECT COUNT(*) AS c FROM "${t}"`).get().c;
    }
  } catch (e) {
    res.error = String(e && e.message || e).slice(0, 300);
    return res;
  } finally {
    try { db && db.close(); } catch { /* ignore */ }
  }
  res.ok = res.integrity === 'ok'
    && res.foreignKeyViolations === 0
    && res.missingTables.length === 0
    && res.missingTriggers.length === 0
    && res.missingIndexes.length === 0
    && (res.migrations.length === 0 || res.migrationsContiguous === true)
    && (res.checksumMatched !== false);
  return res;
}

const isBusy = e => /busy|locked/i.test(String(e && e.message || e));

// Round 7A: prove finalized notes and addenda are immutable on the disposable restore copy.
function probeRound7aImmutability(db) {
  // One finalized note per appointment is enforced by a unique index. Prefer an appointment
  // without a note; the drill appointment inserted above is always available as a fallback.
  const appt = db.prepare(`SELECT a.AppointmentID, a.DoctorID, a.ClinicID, a.PatientID
    FROM Appointments a LEFT JOIN ClinicalNotes n ON n.AppointmentId = a.AppointmentID
    WHERE n.Id IS NULL ORDER BY a.AppointmentID LIMIT 1`).get();
  const author = db.prepare('SELECT UserID FROM Users ORDER BY UserID LIMIT 1').get();
  if (!appt || !author) return { skipped: 'no_appointment_or_user_for_probe' };

  const now = new Date().toISOString();
  db.prepare(`INSERT INTO "ClinicalNotes" ("AppointmentId","CareCaseId","PatientId","ClinicId","DoctorId","AuthorUserId","Body","Status","Version","CreatedAtUtc","UpdatedAtUtc","FinalizedAtUtc")
    VALUES (?, NULL, ?, ?, ?, ?, 'restore-drill-note', 'Finalized', 1, ?, ?, ?)`)
    .run(appt.AppointmentID, appt.PatientID, appt.ClinicID, appt.DoctorID, author.UserID, now, now, now);
  const noteId = db.prepare('SELECT last_insert_rowid() AS id').get().id;
  let noteUpdateRejected = false, noteDeleteRejected = false;
  try { db.prepare('UPDATE "ClinicalNotes" SET "Body" = ? WHERE "Id" = ?').run('tampered', noteId); }
  catch (e) { noteUpdateRejected = /immutable/.test(String(e.message || e)); }
  try { db.prepare('DELETE FROM "ClinicalNotes" WHERE "Id" = ?').run(noteId); }
  catch (e) { noteDeleteRejected = /immutable|cannot be deleted/.test(String(e.message || e)); }
  db.prepare(`INSERT INTO "ClinicalNoteAddenda" ("ClinicalNoteId","AuthorUserId","Body","CreatedAtUtc")
    VALUES (?, ?, 'restore-drill-addendum', ?)`).run(noteId, author.UserID, now);
  const addendumId = db.prepare('SELECT last_insert_rowid() AS id').get().id;
  let addendumUpdateRejected = false, addendumDeleteRejected = false;
  try { db.prepare('UPDATE "ClinicalNoteAddenda" SET "Body" = ? WHERE "Id" = ?').run('tampered', addendumId); }
  catch (e) { addendumUpdateRejected = /append-only/.test(String(e.message || e)); }
  try { db.prepare('DELETE FROM "ClinicalNoteAddenda" WHERE "Id" = ?').run(addendumId); }
  catch (e) { addendumDeleteRejected = /append-only|cannot be deleted/.test(String(e.message || e)); }
  return { noteInserted: true, noteUpdateRejected, noteDeleteRejected,
    addendumInserted: true, addendumUpdateRejected, addendumDeleteRejected };
}

// Round 7B: prove the longitudinal case tables work and upgraded defaults apply on the
// disposable restore copy (runs inside the caller's rolled-back transaction).
function probeRound7bCaseManagement(db, patientId, doctorId, clinicId, authorUserId) {
  const now = new Date().toISOString();
  db.prepare(`INSERT INTO "CareCases" ("PatientId","ClinicId","DoctorId","CreatedByUserId","Label","Status","Summary","OngoingPlan","ReopenCount","CreatedAtUtc","UpdatedAtUtc")
    VALUES (?, ?, ?, ?, 'restore-drill-case', 'Open', '', '', 0, ?, ?)`)
    .run(patientId, clinicId, doctorId, authorUserId, now, now);
  const caseId = db.prepare('SELECT last_insert_rowid() AS id').get().id;
  const row = db.prepare('SELECT "Priority","Version","Summary","OngoingPlan","ReopenCount" FROM "CareCases" WHERE "Id" = ?').get(caseId);
  db.prepare(`INSERT INTO "CareCaseHistories" ("CareCaseId","EventType","ToStatus","ToPriority","ActorUserId","CreatedAtUtc")
    VALUES (?, 'Created', 'Open', 'Routine', ?, ?)`).run(caseId, authorUserId, now);
  db.prepare(`INSERT INTO "CareCaseMilestones" ("CareCaseId","Title","TargetDate","Status","CreatedByUserId","CreatedAtUtc","UpdatedAtUtc")
    VALUES (?, 'restore-drill-milestone', '2099-01-02', 'Pending', ?, ?, ?)`).run(caseId, authorUserId, now, now);
  const milestoneId = db.prepare('SELECT last_insert_rowid() AS id').get().id;
  const milestone = db.prepare('SELECT "Status" FROM "CareCaseMilestones" WHERE "Id" = ?').get(milestoneId);
  return {
    caseInserted: true, defaultsRoutine: row.Priority === 'Routine', defaultVersionOne: row.Version === 1,
    historyInserted: true, milestoneInserted: true, milestonePending: milestone.Status === 'Pending',
  };
}

async function cmdBackup(source, dest, flags) {
  const retries = Math.max(1, Number(flags.retries ?? 5));
  const started = Date.now();
  if (!source || !dest) out({ ok: false, error: 'usage: backup <source> <dest>' }, 2);
  if (!fs.existsSync(source) || fs.statSync(source).size === 0) {
    out({ ok: false, error: 'source_missing', source }, 1);
  }
  if (fs.existsSync(dest)) out({ ok: false, error: 'destination_exists', dest }, 1);
  fs.mkdirSync(path.dirname(path.resolve(dest)), { recursive: true });

  const partial = dest + '.partial';
  let attempts = 0;
  let lastError = null;
  for (attempts = 1; attempts <= retries; attempts++) {
    removeQuiet(partial);
    let srcDb;
    try {
      srcDb = new DatabaseSync(source, { readOnly: false, timeout: 5000 });
      await backup(srcDb, partial);
      srcDb.close();
      srcDb = null;
      lastError = null;
      break;
    } catch (e) {
      lastError = String(e && e.message || e).slice(0, 300);
      try { srcDb && srcDb.close(); } catch { /* ignore */ }
      removeQuiet(partial);
      if (!isBusy(e) || attempts === retries) break;
      await sleep(200 * attempts);
    }
  }
  if (lastError !== null) {
    out({ ok: false, error: 'backup_failed', attempts, message: lastError, source, dest }, 1);
  }

  // Make sure the standalone backup is a self-contained rollback-journal DB (not WAL).
  try {
    const pdb = new DatabaseSync(partial);
    pdb.exec('PRAGMA journal_mode=DELETE');
    pdb.close();
  } catch { /* verification below will report any real problem */ }

  const info = inspect(partial, null);
  if (!info.ok) {
    removeQuiet(partial);
    out({ ok: false, error: 'verification_failed', attempts, verification: info, source, dest }, 1);
  }
  // Publish only after verification succeeded (atomic same-directory rename).
  fs.renameSync(partial, dest);
  removeQuiet(partial); // any stray sidecars of the partial
  const finalSize = fs.statSync(dest).size;
  const finalSha = sha256File(dest);
  out({
    ok: true, source, dest, attempts,
    size: finalSize, sha256: finalSha,
    integrity: info.integrity, foreignKeyViolations: info.foreignKeyViolations,
    missingTables: info.missingTables, missingTriggers: info.missingTriggers,
    missingIndexes: info.missingIndexes,
    counts: info.counts, durationMs: Date.now() - started,
  });
}

function cmdVerify(file, flags) {
  const info = inspect(file, flags.sha256);
  out(info, info.ok ? 0 : 1);
}

async function cmdRestoreTest(backupFile, flags) {
  const result = {
    ok: false, backup: backupFile, tempCopy: null,
    checksum: null, expectedSha256: flags.sha256 ?? null, checksumMatched: null,
    integrity: null, foreignKeyViolations: null,
    tablesOk: false, indexesOk: false, triggersOk: false,
    missingTables: [], missingIndexes: [], missingTriggers: [],
    migrations: [], migrationsOk: false, round7aImmutability: null, round7bCaseManagement: null,
    counts: {}, representative: {}, disposableWrite: null, cleanedUp: false,
  };
  if (!backupFile || !fs.existsSync(backupFile)) {
    result.error = 'backup_missing';
    out(result, 1);
  }
  result.checksum = sha256File(backupFile);
  if (flags.sha256) result.checksumMatched = result.checksum === String(flags.sha256).toLowerCase();
  if (result.checksumMatched === false) {
    result.error = 'checksum_mismatch';
    out(result, 1);
  }

  const tmpDir = fs.mkdtempSync(path.join(os.tmpdir(), 'ehgezly-restore-test-'));
  const copy = path.join(tmpDir, 'restore.db');
  try {
    fs.copyFileSync(backupFile, copy);
    result.tempCopy = copy;

    // Independent structural verification of the restored copy.
    const info = inspect(copy, null);
    result.integrity = info.integrity;
    result.foreignKeyViolations = info.foreignKeyViolations;
    result.missingTables = info.missingTables;
    result.missingIndexes = info.missingIndexes;
    result.missingTriggers = info.missingTriggers;
    result.tablesOk = !info.error && info.missingTables.length === 0;
    result.indexesOk = !info.error && info.missingIndexes.length === 0;
    result.triggersOk = !info.error && info.missingTriggers.length === 0;
    result.counts = info.counts;
    result.migrations = info.migrations ?? [];
    result.migrationsOk = result.migrations.length > 0 && info.migrationsContiguous === true;
    if (!result.migrationsOk) result.error = 'migration_history_invalid';
    if (info.integrity !== 'ok') {
      result.error = 'integrity_check_failed';
    } else {
      const db = new DatabaseSync(copy);
      try {
        // Representative records (ids only — no PII copied into reports).
        for (const t of ['Users', 'Doctors', 'DoctorSessions', 'Appointments', 'Payments', 'PaymentRefunds']) {
          const row = db.prepare(`SELECT * FROM "${t}" LIMIT 1`).get();
          if (!row) { result.representative[t] = { present: false, count: result.counts[t] ?? 0 }; continue; }
          const pk = Object.keys(row)[0];
          const sample = db.prepare(`SELECT * FROM "${t}" ORDER BY "${pk}" DESC LIMIT 1`).get();
          const rep = { present: true, count: result.counts[t] ?? 0, samplePrimaryKey: pk, lastId: sample[pk] };
          if (t === 'Appointments') rep.sampleStatusId = row.BookingStatusID;
          if (t === 'Payments') { rep.sampleAmount = row.Amount; rep.sampleStatusId = row.PaymentStatusID; }
          if (t === 'PaymentRefunds') rep.sampleAmount = row.Amount;
          result.representative[t] = rep;
        }

        // Disposable writes on the temp copy: one valid appointment insert must succeed, an
        // overlapping insert for the same doctor/date/time must be rejected by the trigger.
        const dc = db.prepare('SELECT DoctorID, ClinicID FROM DoctorClinics LIMIT 1').get();
        const patient = db.prepare('SELECT PatientID, OwnerUserID FROM Patients ORDER BY PatientID LIMIT 1').get();
        const user = db.prepare('SELECT UserID FROM Users ORDER BY UserID LIMIT 1').get();
        const status = db.prepare('SELECT BookingStatusID FROM BookingStatuses ORDER BY BookingStatusID LIMIT 1').get();
        if (!dc || !patient || !user || !status) {
          result.error = 'insufficient_seed_rows_for_write_test';
        } else {
          const now = new Date().toISOString();
          db.exec('BEGIN IMMEDIATE');
          try {
            db.prepare(`INSERT INTO "DoctorSessions" ("DoctorID","ClinicID","ScheduleID","SessionDate","StartTime","EndTime","MaxPatients","IsActive","CreatedAt")
                        VALUES (?, ?, NULL, '2099-01-01', '10:00:00', '11:00:00', 2, 1, ?)`)
              .run(dc.DoctorID, dc.ClinicID, now);
            const sessionId = db.prepare('SELECT last_insert_rowid() AS id').get().id;
            const insertAppt = db.prepare(`INSERT INTO "Appointments"
              ("DoctorID","ClinicID","PatientID","BookedByUserID","BookingStatusID","AppointmentDate","AppointmentTime",
               "DurationMinutes","ConsultationPrice","QueueNumber","SessionID","CreatedAt")
              VALUES (?, ?, ?, ?, ?, '2099-01-01', ?, 30, '450.0', 1, ?, ?)`);
            insertAppt.run(dc.DoctorID, dc.ClinicID, patient.PatientID, user.UserID, status.BookingStatusID, '10:00:00', sessionId, now);
            let overlapRejected = false, overlapMessage = null;
            try {
              insertAppt.run(dc.DoctorID, dc.ClinicID, patient.PatientID, user.UserID, status.BookingStatusID, '10:15:00', sessionId, now);
            } catch (e) {
              overlapRejected = true;
              overlapMessage = String(e && e.message || e);
            }
            result.disposableWrite = {
              inserted: true, overlapRejected,
              rejectedByTrigger: overlapRejected && /appointment_overlap/.test(overlapMessage || ''),
              overlapMessage: (overlapMessage || '').slice(0, 200),
            };
            // Round 7A: verify finalized-note/addendum immutability triggers on the temp copy.
            if (info.round7aMigrated) result.round7aImmutability = probeRound7aImmutability(db);
            // Round 7B: verify case/milestone tables accept writes with upgraded defaults.
            if (info.round7bMigrated && patient && user) {
              result.round7bCaseManagement = probeRound7bCaseManagement(
                db, patient.PatientID, dc.DoctorID, dc.ClinicID, user.UserID);
            }
          } finally {
            try { db.exec('ROLLBACK'); } catch { /* ignore */ }
          }
          const round7aOk = !info.round7aMigrated || (
            result.round7aImmutability?.noteUpdateRejected === true &&
            result.round7aImmutability?.noteDeleteRejected === true &&
            result.round7aImmutability?.addendumUpdateRejected === true &&
            result.round7aImmutability?.addendumDeleteRejected === true
          );
          const round7bOk = !info.round7bMigrated || (
            result.round7bCaseManagement?.caseInserted === true &&
            result.round7bCaseManagement?.defaultsRoutine === true &&
            result.round7bCaseManagement?.defaultVersionOne === true &&
            result.round7bCaseManagement?.historyInserted === true &&
            result.round7bCaseManagement?.milestoneInserted === true &&
            result.round7bCaseManagement?.milestonePending === true
          );
          result.ok = result.integrity === 'ok'
            && result.foreignKeyViolations === 0
            && result.tablesOk && result.indexesOk && result.triggersOk && result.migrationsOk
            && result.disposableWrite?.inserted === true
            && result.disposableWrite?.overlapRejected === true
            && result.disposableWrite?.rejectedByTrigger === true
            && round7aOk && round7bOk;
          if (!result.ok && !result.error) result.error = 'restore_verification_failed';
        }
      } finally {
        db.close();
      }
    }
  } catch (e) {
    result.error = String(e && e.message || e).slice(0, 300);
  } finally {
    try { fs.rmSync(tmpDir, { recursive: true, force: true }); } catch { /* ignore */ }
    result.cleanedUp = !fs.existsSync(tmpDir);
  }
  out(result, result.ok ? 0 : 1);
}

function cmdCounts(file) {
  if (!fs.existsSync(file)) out({ ok: false, error: 'file_missing' }, 1);
  const db = new DatabaseSync(file, { readOnly: true });
  const tables = db.prepare("SELECT name FROM sqlite_master WHERE type='table' AND name NOT LIKE 'sqlite_%' AND name NOT LIKE '__EF%' ORDER BY name").all();
  const counts = {}, maxIds = {};
  for (const { name } of tables) {
    counts[name] = db.prepare(`SELECT COUNT(*) AS c FROM "${name}"`).get().c;
    const info = db.prepare(`PRAGMA table_info("${name}")`).all();
    const pk = info.filter(c => c.pk > 0).sort((a, b) => a.pk - b.pk).map(c => c.name);
    if (pk.length === 1) maxIds[name] = db.prepare(`SELECT MAX("${pk[0]}") AS m FROM "${name}"`).get().m;
  }
  const triggers = db.prepare("SELECT name FROM sqlite_master WHERE type='trigger' ORDER BY name").all().map(r => r.name);
  db.close();
  out({ ok: true, file, counts, maxIds, triggers });
}

// ---------------------------------------------------------------------------
// Schema shape extraction + adoption (Round 3 Task C)
// ---------------------------------------------------------------------------

const normSql = s => String(s ?? '').replace(/\s+/g, ' ').trim();

function parseCheckConstraints(tableSql) {
  const checks = [];
  const re = /CONSTRAINT\s+"([^"]+)"\s+CHECK\s*\(/g;
  let m;
  while ((m = re.exec(tableSql))) {
    let i = re.lastIndex;
    let depth = 1, inStr = false;
    for (; i < tableSql.length && depth > 0; i++) {
      const ch = tableSql[i];
      if (inStr) {
        if (ch === "'") {
          if (tableSql[i + 1] === "'") i++;
          else inStr = false;
        }
      } else if (ch === "'") inStr = true;
      else if (ch === '(') depth++;
      else if (ch === ')') depth--;
    }
    checks.push({ name: m[1], expr: normSql(tableSql.slice(re.lastIndex, i - 1)) });
  }
  return checks.sort((a, b) => a.name.localeCompare(b.name));
}

function parseIndexWhere(indexSql) {
  const m = /\bWHERE\b(.*)$/i.exec(String(indexSql ?? ''));
  return m ? normSql(m[1]) : null;
}

/** Canonical structural shape of a SQLite database (ignores EF internal tables). */
function extractSchema(db) {
  const objects = db.prepare("SELECT type, name, tbl_name, sql FROM sqlite_master WHERE name NOT LIKE 'sqlite_%' ORDER BY name").all()
    .filter(o => !(o.type === 'table' && o.name.startsWith('__EF')));
  const tables = {};
  for (const o of objects.filter(x => x.type === 'table')) {
    const t = {};
    t.columns = db.prepare(`PRAGMA table_info("${o.name}")`).all()
      .map(c => ({ name: c.name, type: c.type, notnull: !!c.notnull, pk: c.pk, dflt: c.dflt_value ?? null }));
    t.autoincrement = /AUTOINCREMENT/i.test(o.sql ?? '');
    t.checks = parseCheckConstraints(o.sql ?? '');
    t.indexes = {};
    for (const ix of db.prepare(`PRAGMA index_list("${o.name}")`).all()) {
      if (ix.origin !== 'c') continue; // implicit PK / UNIQUE autoindexes are covered by columns/constraints
      const sqlRow = db.prepare("SELECT sql FROM sqlite_master WHERE type='index' AND name=?").get(ix.name);
      t.indexes[ix.name] = {
        unique: !!ix.unique,
        columns: db.prepare(`PRAGMA index_info("${ix.name}")`).all().sort((a, b) => a.seqno - b.seqno).map(c => c.name),
        where: ix.partial ? parseIndexWhere(sqlRow?.sql) : null,
      };
    }
    const fkGroups = new Map();
    for (const fk of db.prepare(`PRAGMA foreign_key_list("${o.name}")`).all()) {
      if (!fkGroups.has(fk.id)) fkGroups.set(fk.id, []);
      fkGroups.get(fk.id).push(fk);
    }
    t.foreignKeys = [...fkGroups.values()].map(g => {
      g.sort((a, b) => a.seq - b.seq);
      return {
        columns: g.map(x => x.from),
        refTable: g[0].table,
        refColumns: g.map(x => x.to),
        onDelete: g[0].on_delete,
        onUpdate: g[0].on_update,
      };
    }).sort((a, b) => JSON.stringify(a).localeCompare(JSON.stringify(b)));
    tables[o.name] = t;
  }
  const triggers = {};
  for (const o of objects.filter(x => x.type === 'trigger')) triggers[o.name] = normSql(o.sql);
  return { tables, triggers };
}

function diffSchemas(expected, actual) {
  const diffs = [];
  const eq = (a, b) => JSON.stringify(a) === JSON.stringify(b);
  const expTables = expected.tables ?? {}, actTables = actual.tables ?? {};
  for (const t of Object.keys(expTables).sort()) {
    if (!actTables[t]) { diffs.push(`missing table ${t}`); continue; }
    const e = expTables[t], a = actTables[t];
    const expCols = Object.fromEntries(e.columns.map(c => [c.name, c]));
    const actCols = Object.fromEntries(a.columns.map(c => [c.name, c]));
    for (const c of Object.keys(expCols)) {
      if (!actCols[c]) diffs.push(`table ${t}: missing column ${c}`);
      else if (!eq(expCols[c], actCols[c])) diffs.push(`table ${t}: column ${c} differs (expected ${JSON.stringify(expCols[c])}, got ${JSON.stringify(actCols[c])})`);
    }
    for (const c of Object.keys(actCols)) if (!expCols[c]) diffs.push(`table ${t}: unexpected column ${c}`);
    if (e.autoincrement !== a.autoincrement) diffs.push(`table ${t}: AUTOINCREMENT differs`);
    if (!eq(e.checks, a.checks)) diffs.push(`table ${t}: check constraints differ (expected ${JSON.stringify(e.checks)}, got ${JSON.stringify(a.checks)})`);
    const ei = e.indexes ?? {}, ai = a.indexes ?? {};
    for (const n of Object.keys(ei)) {
      if (!ai[n]) diffs.push(`table ${t}: missing index ${n}`);
      else if (!eq(ei[n], ai[n])) diffs.push(`table ${t}: index ${n} differs (expected ${JSON.stringify(ei[n])}, got ${JSON.stringify(ai[n])})`);
    }
    for (const n of Object.keys(ai)) if (!ei[n]) diffs.push(`table ${t}: unexpected index ${n}`);
    if (!eq(e.foreignKeys, a.foreignKeys)) diffs.push(`table ${t}: foreign keys differ (expected ${JSON.stringify(e.foreignKeys)}, got ${JSON.stringify(a.foreignKeys)})`);
  }
  for (const t of Object.keys(actTables).sort()) if (!expTables[t]) diffs.push(`unexpected table ${t}`);
  const et = expected.triggers ?? {}, at = actual.triggers ?? {};
  for (const n of Object.keys(et)) {
    if (!at[n]) diffs.push(`missing trigger ${n}`);
    else if (at[n] !== et[n]) diffs.push(`trigger ${n}: SQL text differs`);
  }
  for (const n of Object.keys(at)) if (!et[n]) diffs.push(`unexpected trigger ${n}`);
  return diffs;
}

function cmdExtractSchema(file) {
  if (!file || !fs.existsSync(file)) out({ ok: false, error: 'file_missing' }, 1);
  const db = new DatabaseSync(file, { readOnly: true });
  let shape;
  try { shape = extractSchema(db); } finally { db.close(); }
  process.stdout.write(JSON.stringify(shape, null, 2) + '\n');
  process.exit(0);
}

function readExpectedShape(file) {
  const raw = JSON.parse(fs.readFileSync(file, 'utf8'));
  return raw.shape ? raw : { shape: raw };
}

function cmdSchemaDiff(expectedFile, actualFile) {
  const expected = readExpectedShape(expectedFile);
  const db = new DatabaseSync(actualFile, { readOnly: true });
  let shape;
  try { shape = extractSchema(db); } finally { db.close(); }
  const diffs = diffSchemas(expected.shape, shape);
  out({ ok: diffs.length === 0, expected: expectedFile, actual: actualFile, diffCount: diffs.length, diffs }, diffs.length ? 1 : 0);
}

function cmdAdopt(file, flags) {
  const expectedFile = flags.expected;
  if (!file || !expectedFile) out({ ok: false, error: 'usage: adopt <dbFile> --expected <expected.json> [--apply]' }, 2);
  if (!fs.existsSync(file)) out({ ok: false, error: 'db_missing', file }, 1);
  if (!fs.existsSync(expectedFile)) out({ ok: false, error: 'expected_schema_missing', expectedFile }, 1);
  const expected = readExpectedShape(expectedFile);
  const migrationId = flags.migration ?? expected.migrationId;
  const productVersion = flags.product ?? expected.productVersion;
  if (!migrationId || !productVersion) out({ ok: false, error: 'expected metadata missing migrationId/productVersion' }, 1);
  const result = {
    ok: false, file, expected: expectedFile, migrationId, productVersion,
    schemaMatches: false, initialDiffCount: 0, initialDiffs: [], reconciliationsApplied: [],
    diffCount: 0, diffs: [], changed: false, adopted: false, alreadyAdopted: false,
  };

  let db;
  try { db = new DatabaseSync(file, { timeout: 5000 }); } catch (e) {
    result.error = String(e && e.message || e).slice(0, 300);
    out(result, 1);
  }
  let done = false;
  try {
    db.exec('PRAGMA busy_timeout = 5000');
    // One IMMEDIATE transaction for the entire adoption: dry-run rolls it back, apply commits.
    db.exec('BEGIN IMMEDIATE');
    const integrity = db.prepare('PRAGMA integrity_check').all().map(r => r.integrity_check).join('; ');
    if (integrity !== 'ok') { result.error = 'integrity_check_failed'; result.integrity = integrity; throw new Error('abort'); }
    const fk = db.prepare('PRAGMA foreign_key_check').all().length;
    if (fk !== 0) { result.error = 'foreign_key_violations'; result.foreignKeyViolations = fk; throw new Error('abort'); }

    // Never re-baseline a database that already has migration history.
    const hasHistory = !!db.prepare("SELECT 1 FROM sqlite_master WHERE type='table' AND name='__EFMigrationsHistory'").get();
    if (hasHistory) {
      const rows = db.prepare('SELECT "MigrationId", "ProductVersion" FROM "__EFMigrationsHistory" ORDER BY "MigrationId"').all();
      result.existingHistory = rows;
      if (rows.some(r => r.MigrationId === migrationId)) {
        result.ok = true;
        result.alreadyAdopted = true;
        result.noOp = true;
        db.exec('ROLLBACK');
        done = true;
        out(result, 0);
      }
      result.error = 'unexpected_migration_history';
      db.exec('ROLLBACK');
      done = true;
      out(result, 1);
    }

    // Schema equivalence check (strict): unexpected tables/columns/indexes/FKs/checks/triggers reject.
    const before = diffSchemas(expected.shape, extractSchema(db));
    result.initialDiffCount = before.length;
    result.initialDiffs = before.slice(0, 25);

    // Apply only the explicitly declared, reviewed, additive index reconciliations.
    const recs = Array.isArray(expected.reconciliations) ? expected.reconciliations : [];
    if (before.length && recs.length) {
      for (const r of recs) {
        if (typeof r.sql !== 'string' || !/^\s*CREATE\s+(UNIQUE\s+)?INDEX\s+IF\s+NOT\s+EXISTS\b/i.test(r.sql)) {
          result.error = 'invalid_reconciliation_sql';
          throw new Error('abort');
        }
        db.exec(r.sql);
        result.reconciliationsApplied.push(r.id ?? r.sql);
      }
    }
    const after = diffSchemas(expected.shape, extractSchema(db));
    result.diffCount = after.length;
    result.diffs = after.slice(0, 25);
    result.schemaMatches = after.length === 0;
    if (after.length) {
      result.error = 'schema_mismatch';
      throw new Error('abort');
    }
    if (!flags.apply) {
      result.ok = true;
      result.dryRun = true;
      db.exec('ROLLBACK'); // dry-run never changes the file
      done = true;
      out(result, 0);
    }

    // Mark the baseline as applied (same history table shape EF Core uses).
    db.exec('CREATE TABLE IF NOT EXISTS "__EFMigrationsHistory" ("MigrationId" TEXT NOT NULL CONSTRAINT "PK___EFMigrationsHistory" PRIMARY KEY, "ProductVersion" TEXT NOT NULL)');
    db.prepare('INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion") VALUES (?, ?)').run(migrationId, String(productVersion));
    db.exec('COMMIT');
    result.ok = true;
    result.adopted = true;
    result.changed = true;
    done = true;
    out(result, 0);
  } catch (e) {
    if (!done) {
      try { db.exec('ROLLBACK'); } catch { /* ignore */ }
      if (!result.error) result.error = String(e && e.message || e).slice(0, 300);
      out(result, 1);
    }
  } finally {
    try { db && db.close(); } catch { /* ignore */ }
  }
}

function cmdHistory(file) {
  if (!file || !fs.existsSync(file)) out({ ok: false, error: 'file_missing' }, 1);
  const db = new DatabaseSync(file, { readOnly: true, timeout: 5000 });
  try {
    const appTables = db.prepare("SELECT COUNT(*) AS c FROM sqlite_master WHERE type='table' AND name NOT LIKE 'sqlite_%' AND name NOT LIKE '__EF%'").get().c;
    const hasHistory = !!db.prepare("SELECT 1 FROM sqlite_master WHERE type='table' AND name='__EFMigrationsHistory'").get();
    const rows = hasHistory
      ? db.prepare('SELECT "MigrationId", "ProductVersion" FROM "__EFMigrationsHistory" ORDER BY "MigrationId"').all()
      : [];
    const triggers = db.prepare("SELECT name FROM sqlite_master WHERE type='trigger' ORDER BY name").all().map(r => r.name);
    out({ ok: true, file, hasHistory, applicationTables: appTables, rows, triggers });
  } finally { db.close(); }
}

const { positional, flags } = parseArgs(process.argv.slice(2));
const cmd = positional[0];
try {
  if (cmd === 'backup') await cmdBackup(positional[1], positional[2], flags);
  else if (cmd === 'verify') cmdVerify(positional[1], flags);
  else if (cmd === 'restore-test') await cmdRestoreTest(positional[1], flags);
  else if (cmd === 'counts') cmdCounts(positional[1]);
  else if (cmd === 'history') cmdHistory(positional[1]);
  else if (cmd === 'extract-schema') cmdExtractSchema(positional[1]);
  else if (cmd === 'schema-diff') cmdSchemaDiff(positional[1], positional[2]);
  else if (cmd === 'adopt') cmdAdopt(positional[1], flags);
  else out({ ok: false, error: 'usage: db-tool.mjs <backup|verify|restore-test|counts|history|extract-schema|schema-diff|adopt> ...' }, 2);
} catch (e) {
  out({ ok: false, error: String(e && e.message || e).slice(0, 400) }, 1);
}
