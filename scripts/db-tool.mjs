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
//   encrypt <dbFile> <outFile.enc> / decrypt <inFile.enc> <outFile>
//       AES-256-GCM with a scrypt-derived key; passphrase ONLY from env
//       EHGEZLY_BACKUP_PASSPHRASE (never argv). backup --encrypt writes an encrypted dest;
//       verify/restore-test auto-detect the encrypted format and decrypt to a temp file.
//       restore-test requires --sha256 (checksum of the backup file as stored) unless
//       --allow-no-checksum is passed explicitly.
//
// Exit code 0 = ok, 1 = failed verification/operation, 2 = usage error.

import { createHash, createCipheriv, createDecipheriv, randomBytes, scryptSync } from 'node:crypto';
import fs from 'node:fs';
import os from 'node:os';
import path from 'node:path';

const [nodeMajor, nodeMinor] = process.versions.node.split('.').map(Number);
if (nodeMajor < 22 || (nodeMajor === 22 && nodeMinor < 5)) {
  console.error(`EhGezly database tooling requires Node.js >= 22.5 (24 LTS recommended; detected ${process.versions.node}).`);
  process.exit(2);
}
let DatabaseSync, backup;
try {
  ({ DatabaseSync, backup } = await import('node:sqlite'));
} catch (e) {
  console.error(`node:sqlite is unavailable in Node ${process.versions.node} (${e.message}). Use Node >= 22.5 (24 LTS recommended).`);
  process.exit(2);
}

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
// Round 4 added NotificationOutbox + NotificationPreferences; the
// 2026-12-24 email-removal migration drops NotificationOutbox (no SMTP in
// this product) and adds PasswordResetLinks. Requirements below are gated
// on which side of that migration the backup sits.
const ROUND4_TABLES = ['NotificationPreferences'];
const PRE_EMAIL_REMOVAL_TABLES = ['NotificationOutbox'];
const PRE_EMAIL_REMOVAL_INDEXES = [
  'IX_NotificationOutbox_LeaseExpiresAtUtc',
  'IX_NotificationOutbox_RecipientUserID',
  'IX_NotificationOutbox_Status_AvailableAtUtc',
];
const EMAIL_REMOVAL_TABLES = ['PasswordResetLinks'];
const EMAIL_REMOVAL_INDEXES = [
  'IX_PasswordResetLinks_TokenHash', 'IX_PasswordResetLinks_UserID_ExpiresAtUtc',
];
const LATER_TABLES = ['NoShowStrikes', 'DoctorInvites'];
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
const ROUND8_TRIGGERS = [
  'trg_Appointments_PatientNoOverlap_Insert', 'trg_Appointments_PatientNoOverlap_Update',
  'trg_AuditLogs_NoUpdate', 'trg_AuditLogs_NoDelete',
  'trg_CareCaseHistories_NoUpdate', 'trg_CareCaseHistories_NoDelete',
  'trg_CareFollowUpEvents_NoUpdate', 'trg_CareFollowUpEvents_NoDelete',
  'trg_AppointmentFinancialTerms_NoUpdate', 'trg_AppointmentFinancialTerms_NoDelete',
  'trg_ClinicPaymentPolicies_NoUpdate', 'trg_ClinicPaymentPolicies_NoDelete',
];
const ROUND7B_INDEXES = [
  'IX_CareCases_DoctorId_ClinicId_Status_UpdatedAtUtc', 'IX_CareCases_SourceAppointmentId',
  'IX_CareCaseEncounterLinks_AppointmentId', 'IX_CareCaseEncounterLinks_CareCaseId_AppointmentId',
  'IX_CareCaseHistories_CareCaseId_CreatedAtUtc', 'IX_CareCaseMilestones_CareCaseId_Status_TargetDate',
  'IX_CareCaseMilestones_LinkedAppointmentId', 'IX_CareCaseNoteLinks_CareCaseId_ClinicalNoteId',
  'IX_CareCaseNoteLinks_ClinicalNoteId', 'IX_CareFollowUpEvents_AppointmentId',
  'IX_CareFollowUpEvents_CareFollowUpId_CreatedAtUtc', 'IX_CareFollowUps_LastMissedAppointmentId',
];
const BUILTIN_MIGRATIONS = [
  '20261219110358_Round3Baseline',
  '20261219112536_Round3AuditLogs',
  '20261219143408_Round4Notifications',
  '20261219205607_Round5APaymentArchitecture',
  '20261221200522_Round6AClinicQueues',
  '20261222111050_Round6EDisplayAuth',
  '20261222155125_Round7ADoctorWorkspace',
  '20261223035544_Round7BCaseManagement',
  '20261223092546_Round8FixAllHardening',
  '20261223194822_NoShowProtectionAndFlowCompletion',
  '20261223201321_DoctorSelfSignupApproval',
  '20261224050649_DoctorOwnClinic',
  '20261224053140_DoctorInvitesAndSessionSource',
  '20261224070000_SecurityReviewSessionClose',
  '20261224080000_RemoveEmailManualPasswordReset',
  '20261224090000_MergeFkOwnershipEventKey',
  '20261224175108_ClinicMapCoordinates',
  '20261224175832_ClinicPhotos',
];
// Expected migration list: scripts/schema/migrations.json (array of ids, or {migrations:[...]})
// overrides the built-in list so a new migration does not require editing this tool.
function loadKnownMigrations() {
  try {
    const file = new URL('./schema/migrations.json', import.meta.url);
    const raw = JSON.parse(fs.readFileSync(file, 'utf8'));
    const list = Array.isArray(raw) ? raw : raw.migrations;
    if (Array.isArray(list) && list.length && list.every(x => typeof x === 'string')) return list;
  } catch { /* no override file: use built-in list */ }
  return BUILTIN_MIGRATIONS;
}
const KNOWN_MIGRATIONS = loadKnownMigrations();
// Indexes added by the fix-round migration (required only once a 9th migration is applied).
const ROUND9_INDEXES = [
  'IX_Users_NormalizedEmail', 'IX_Users_NormalizedPhone',
  'IX_DoctorSessions_DoctorID_ClinicID_SessionDate_StartTime',
  'IX_DoctorSchedules_DoctorID_ClinicID_DayOfWeek_StartTime',
  'IX_Appointments_SessionID_QueueNumber', 'IX_Appointments_BookedByUserID_IdempotencyKey',
];
// Pre-email-removal only: dropped with NotificationOutbox in 20261224080000.
const PRE_EMAIL_REMOVAL_ROUND9_INDEXES = ['IX_NotificationOutbox_RecipientUserID_DeduplicationKey'];
// Merge migration (20261224090000): EventKey exactly-once index.
const MERGE_INDEXES = ['IX_Notifications_UserID_RelatedAppointmentID_EventKey'];
// Definition checks (M12): a same-named index with the wrong uniqueness/columns must fail.
const INDEX_DEFS = {
  IX_Users_NormalizedEmail: { table: 'Users', unique: true, columns: ['NormalizedEmail'] },
  IX_Users_NormalizedPhone: { table: 'Users', unique: true, columns: ['NormalizedPhone'] },
  IX_Doctors_UserID: { table: 'Doctors', unique: true, columns: ['UserID'] },
  IX_Receptionists_UserID: { table: 'Receptionists', unique: true, columns: ['UserID'] },
  IX_Reviews_AppointmentID: { table: 'Reviews', unique: true, columns: ['AppointmentID'] },
  IX_Appointments_DoctorID_AppointmentDate_AppointmentTime:
    { table: 'Appointments', unique: true, columns: ['DoctorID', 'AppointmentDate', 'AppointmentTime'], partial: true },
  IX_DoctorSessions_DoctorID_ClinicID_SessionDate_StartTime:
    { table: 'DoctorSessions', unique: true, columns: ['DoctorID', 'ClinicID', 'SessionDate', 'StartTime'] },
  IX_SessionQueues_DoctorSessionId: { table: 'SessionQueues', unique: true, columns: ['DoctorSessionId'] },
  IX_QueueEntries_AppointmentId: { table: 'QueueEntries', unique: true, columns: ['AppointmentId'] },
  IX_Payments_AppointmentID_Purpose:
    { table: 'Payments', unique: true, columns: ['AppointmentID', 'Purpose'], partial: true },
  IX_NotificationOutbox_RecipientUserID_DeduplicationKey:
    { table: 'NotificationOutbox', unique: true, columns: ['RecipientUserID', 'DeduplicationKey'], partial: true },
  IX_Notifications_UserID_RelatedAppointmentID_EventKey:
    { table: 'Notifications', unique: true, columns: ['UserID', 'RelatedAppointmentID', 'EventKey'], partial: true },
  IX_PasswordResetLinks_TokenHash:
    { table: 'PasswordResetLinks', unique: true, columns: ['TokenHash'] },
};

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

function fsyncFile(file) {
  const fd = fs.openSync(file, 'r');
  try { fs.fsyncSync(fd); } finally { fs.closeSync(fd); }
}
function fsyncDir(dir) {
  try { const fd = fs.openSync(dir, 'r'); try { fs.fsyncSync(fd); } finally { fs.closeSync(fd); } }
  catch { /* directory fsync unsupported on some platforms (Windows) */ }
}
// Publish without overwriting: hard-link fails if dest appeared since the existence check.
function publishNoOverwrite(partial, dest) {
  fsyncFile(partial);
  try { fs.linkSync(partial, dest); }
  catch (e) {
    if (e.code === 'EEXIST') throw Object.assign(new Error('destination_exists'), { code: 'EEXIST' });
    if (fs.existsSync(dest)) throw Object.assign(new Error('destination_exists'), { code: 'EEXIST' });
    fs.renameSync(partial, dest); // cross-device fallback (same-dir partial normally links)
    fsyncDir(path.dirname(path.resolve(dest)));
    return;
  }
  fs.rmSync(partial, { force: true });
  fsyncDir(path.dirname(path.resolve(dest)));
}

// AES-256-GCM backup encryption. Format: magic(8) | salt(16) | iv(12) | tag(16) | ciphertext.
const ENC_MAGIC = Buffer.from('EHGEZLY1', 'ascii');
function backupPassphrase() {
  const pass = process.env.EHGEZLY_BACKUP_PASSPHRASE;
  if (!pass) throw new Error('EHGEZLY_BACKUP_PASSPHRASE is not set (passphrase is read from the environment only)');
  return pass;
}
function isEncryptedFile(file) {
  try {
    const fd = fs.openSync(file, 'r');
    const buf = Buffer.alloc(8);
    const read = fs.readSync(fd, buf, 0, 8, 0);
    fs.closeSync(fd);
    return read === 8 && buf.equals(ENC_MAGIC);
  } catch { return false; }
}
function encryptFile(source, dest) {
  const salt = randomBytes(16), iv = randomBytes(12);
  const key = scryptSync(backupPassphrase(), salt, 32);
  const cipher = createCipheriv('aes-256-gcm', key, iv);
  const data = fs.readFileSync(source);
  const ciphertext = Buffer.concat([cipher.update(data), cipher.final()]);
  const out = Buffer.concat([ENC_MAGIC, salt, iv, cipher.getAuthTag(), ciphertext]);
  fs.writeFileSync(dest, out, { flag: 'wx', mode: 0o600 });
  fsyncFile(dest);
  return { size: out.length, sha256: createHash('sha256').update(out).digest('hex') };
}
function decryptFile(source, dest) {
  const raw = fs.readFileSync(source);
  if (raw.length < 52 || !raw.subarray(0, 8).equals(ENC_MAGIC)) throw new Error('not_an_encrypted_backup');
  const salt = raw.subarray(8, 24), iv = raw.subarray(24, 36), tag = raw.subarray(36, 52);
  const key = scryptSync(backupPassphrase(), salt, 32);
  const decipher = createDecipheriv('aes-256-gcm', key, iv);
  decipher.setAuthTag(tag);
  const plain = Buffer.concat([decipher.update(raw.subarray(52)), decipher.final()]);
  fs.writeFileSync(dest, plain, { flag: 'wx', mode: 0o600 });
  fsyncFile(dest);
  return { size: plain.length };
}

/** Verify database structure/contents with a fresh independent read-only connection. */
function inspect(file, shaExpected) {
  const res = {
    ok: false, file, size: fs.existsSync(file) ? fs.statSync(file).size : 0,
    sha256: fs.existsSync(file) ? sha256File(file) : null,
    checksumMatched: null,
    integrity: null, foreignKeyViolations: null,
    missingTables: [], missingTriggers: [], missingIndexes: [], invalidIndexes: [], invalidTriggers: [], unknownMigrations: [],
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
    const objects = db.prepare("SELECT type, name, sql FROM sqlite_master WHERE type IN ('table','trigger','index')").all();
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
    const round8Migrated = hasMigrationSuffix('Round8FixAllHardening');
    const emailRemoved = hasMigrationSuffix('RemoveEmailManualPasswordReset');
    const mergeMigrated = hasMigrationSuffix('MergeFkOwnershipEventKey');
    res.emailRemoved = emailRemoved;
    res.round7aMigrated = round7aMigrated;
    res.round7bMigrated = round7bMigrated;
    res.round8Migrated = round8Migrated;
    res.migrations = migrations;
    // Contiguous = applied list is a prefix of the known list. Applied migrations beyond
    // the known list are accepted (newer app) but reported, so verify/backup do not break
    // the day a migration ships before this tool's list is updated.
    res.unknownMigrations = migrations.filter((m, i) => KNOWN_MIGRATIONS[i] !== m && i >= KNOWN_MIGRATIONS.length);
    res.migrationsContiguous = migrations.length > 0 &&
      migrations.slice(0, KNOWN_MIGRATIONS.length).every((m, i) => m === KNOWN_MIGRATIONS[i]) &&
      migrations.length >= Math.min(migrations.length, KNOWN_MIGRATIONS.length);
    const triggerSet = new Set(objects.filter(o => o.type === 'trigger').map(o => o.name));
    const indexSet = new Set(objects.filter(o => o.type === 'index').map(o => o.name));
    res.missingTables = CORE_TABLES.filter(t => !tableSet.has(t));
    if (auditMigrated && !tableSet.has('AuditLogs')) res.missingTables.push('AuditLogs');
    if (round4Migrated) res.missingTables.push(...ROUND4_TABLES.filter(t => !tableSet.has(t)));
    if (round4Migrated && !emailRemoved)
      res.missingTables.push(...PRE_EMAIL_REMOVAL_TABLES.filter(t => !tableSet.has(t)));
    if (emailRemoved) {
      res.missingTables.push(...EMAIL_REMOVAL_TABLES.filter(t => !tableSet.has(t)));
      // A post-removal DB still carrying the outbox is not the current schema.
      if (tableSet.has('NotificationOutbox')) res.missingTables.push('NotificationOutbox:should_be_dropped');
    }
    if (hasMigrationSuffix('NoShowProtectionAndFlowCompletion') && !tableSet.has('NoShowStrikes'))
      res.missingTables.push('NoShowStrikes');
    if (hasMigrationSuffix('DoctorInvitesAndSessionSource') && !tableSet.has('DoctorInvites'))
      res.missingTables.push('DoctorInvites');
    if (round5Migrated) res.missingTables.push(...ROUND5_TABLES.filter(t => !tableSet.has(t)));
    if (round6Migrated) res.missingTables.push(...ROUND6_TABLES.filter(t => !tableSet.has(t)));
    if (round6eMigrated) res.missingTables.push(...ROUND6E_TABLES.filter(t => !tableSet.has(t)));
    if (round7aMigrated) res.missingTables.push(...ROUND7A_TABLES.filter(t => !tableSet.has(t)));
    if (round7bMigrated) res.missingTables.push(...ROUND7B_TABLES.filter(t => !tableSet.has(t)));
    res.missingTriggers = CORE_TRIGGERS.filter(t => !triggerSet.has(t));
    if (round7aMigrated) res.missingTriggers.push(...ROUND7A_TRIGGERS.filter(t => !triggerSet.has(t)));
    if (round8Migrated) res.missingTriggers.push(...ROUND8_TRIGGERS.filter(t => !triggerSet.has(t)));
    const requiredIndexes = [
      ...CORE_INDEXES,
      ...(round5Migrated ? ['IX_Payments_AppointmentID_Purpose'] : ['IX_Payments_AppointmentID']),
      ...(tableSet.has('AuditLogs') || auditMigrated ? AUDIT_INDEXES : []),
      ...(round4Migrated && !emailRemoved ? PRE_EMAIL_REMOVAL_INDEXES : []),
      ...(emailRemoved ? EMAIL_REMOVAL_INDEXES : []),
      ...(mergeMigrated ? MERGE_INDEXES : []),
      ...(round5Migrated ? ROUND5_INDEXES : []),
      ...(round6Migrated ? ROUND6_INDEXES : []),
      ...(round6eMigrated ? ROUND6E_INDEXES : []),
      ...(round7aMigrated ? ROUND7A_INDEXES.filter(i => !(round7bMigrated && i === 'IX_CareCases_DoctorId')) : []),
      ...(round7bMigrated ? ROUND7B_INDEXES : []),
      ...(round8Migrated ? ROUND9_INDEXES : []),
      ...(round8Migrated && !emailRemoved ? PRE_EMAIL_REMOVAL_ROUND9_INDEXES : [])
    ];
    res.missingIndexes = requiredIndexes.filter(i => !indexSet.has(i));
    // Definition checks: uniqueness/columns/partial + trigger body must actually guard.
    for (const [name, def] of Object.entries(INDEX_DEFS)) {
      if (!indexSet.has(name) || !tableSet.has(def.table)) continue;
      const info = db.prepare(`PRAGMA index_list("${def.table}")`).all().find(x => x.name === name);
      if (!info) { res.invalidIndexes.push(name); continue; }
      const cols = db.prepare(`PRAGMA index_info("${name}")`).all()
        .sort((a, b) => a.seqno - b.seqno).map(c => c.name);
      if (!!info.unique !== def.unique || JSON.stringify(cols) !== JSON.stringify(def.columns)
        || (def.partial && !info.partial)) res.invalidIndexes.push(name);
    }
    const triggerSql = new Map(objects.filter(o => o.type === 'trigger').map(o => [o.name, o.sql ?? '']));
    for (const name of [...CORE_TRIGGERS, ...(round7aMigrated ? ROUND7A_TRIGGERS : []), ...(round8Migrated ? ROUND8_TRIGGERS : [])]) {
      if (triggerSet.has(name) && !/RAISE\s*\(\s*ABORT/i.test(triggerSql.get(name) ?? ''))
        res.invalidTriggers.push(name);
    }
    if (!res.missingTables.length) {
      for (const t of CORE_TABLES) res.counts[t] = db.prepare(`SELECT COUNT(*) AS c FROM "${t}"`).get().c;
      if (tableSet.has('AuditLogs')) res.counts.AuditLogs = db.prepare('SELECT COUNT(*) AS c FROM "AuditLogs"').get().c;
      for (const t of [...ROUND4_TABLES, ...PRE_EMAIL_REMOVAL_TABLES, ...EMAIL_REMOVAL_TABLES, ...LATER_TABLES])
        if (tableSet.has(t)) res.counts[t] = db.prepare(`SELECT COUNT(*) AS c FROM "${t}"`).get().c;
      for (const t of ROUND5_TABLES) if (tableSet.has(t)) res.counts[t] = db.prepare(`SELECT COUNT(*) AS c FROM "${t}"`).get().c;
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
    && res.invalidIndexes.length === 0
    && res.invalidTriggers.length === 0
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

  // Unique partial name: concurrent backups never share (or delete) each other's partial.
  const partial = `${dest}.partial-${process.pid}-${randomBytes(4).toString('hex')}`;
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
  // Optional encryption: verify plaintext first, then encrypt to a unique temp and publish.
  if (flags.encrypt) {
    const encPartial = `${dest}.enc-partial-${process.pid}-${randomBytes(4).toString('hex')}`;
    try {
      const enc = encryptFile(partial, encPartial);
      removeQuiet(partial);
      publishNoOverwrite(encPartial, dest);
      out({
        ok: true, source, dest, attempts, encrypted: true,
        size: enc.size, sha256: enc.sha256,
        integrity: info.integrity, foreignKeyViolations: info.foreignKeyViolations,
        missingTables: info.missingTables, missingTriggers: info.missingTriggers,
        missingIndexes: info.missingIndexes, counts: info.counts,
        durationMs: Date.now() - started,
      });
    } catch (e) {
      removeQuiet(partial); removeQuiet(encPartial);
      out({ ok: false, error: e.code === 'EEXIST' ? 'destination_exists' : 'encryption_failed',
        message: String(e.message || e).slice(0, 300), source, dest }, 1);
    }
  }
  // Publish only after verification succeeded (fsync + no-overwrite link/rename).
  try { publishNoOverwrite(partial, dest); }
  catch (e) {
    removeQuiet(partial);
    out({ ok: false, error: e.code === 'EEXIST' ? 'destination_exists' : 'publish_failed',
      message: String(e.message || e).slice(0, 300), source, dest }, 1);
  }
  removeQuiet(partial); // any stray sidecars of the partial
  const finalSize = fs.statSync(dest).size;
  const finalSha = sha256File(dest);
  out({
    ok: true, source, dest, attempts, encrypted: false,
    size: finalSize, sha256: finalSha,
    integrity: info.integrity, foreignKeyViolations: info.foreignKeyViolations,
    missingTables: info.missingTables, missingTriggers: info.missingTriggers,
    missingIndexes: info.missingIndexes,
    counts: info.counts, durationMs: Date.now() - started,
  });
}

function cmdVerify(file, flags) {
  if (file && fs.existsSync(file) && isEncryptedFile(file)) {
    const tmpDir = fs.mkdtempSync(path.join(os.tmpdir(), 'ehgezly-verify-'));
    const plain = path.join(tmpDir, 'verify.db');
    // out() calls process.exit, which does NOT run finally blocks: the decrypted
    // plaintext copy must be deleted BEFORE out(), on every path, or each verify
    // of an encrypted backup leaves a full unencrypted database in TEMP.
    let payload, code;
    try {
      decryptFile(file, plain);
      const info = inspect(plain, null);
      info.file = file; info.encrypted = true;
      info.size = fs.statSync(file).size; info.sha256 = sha256File(file);
      if (flags.sha256) info.checksumMatched = info.sha256 === String(flags.sha256).toLowerCase();
      info.ok = info.ok && info.checksumMatched !== false;
      payload = info; code = info.ok ? 0 : 1;
    } catch (e) {
      payload = { ok: false, file, encrypted: true, error: 'decrypt_failed',
        message: String(e.message || e).slice(0, 200) };
      code = 1;
    } finally { try { fs.rmSync(tmpDir, { recursive: true, force: true }); } catch { /* ignore */ } }
    out(payload, code);
    return;
  }
  const info = inspect(file, flags.sha256);
  info.encrypted = false;
  out(info, info.ok ? 0 : 1);
}

function cmdEncryptDecrypt(cmd, source, dest) {
  if (!source || !dest) out({ ok: false, error: `usage: ${cmd} <source> <dest>` }, 2);
  if (!fs.existsSync(source)) out({ ok: false, error: 'source_missing', source }, 1);
  if (fs.existsSync(dest)) out({ ok: false, error: 'destination_exists', dest }, 1);
  try {
    const r = cmd === 'encrypt' ? encryptFile(source, dest) : decryptFile(source, dest);
    out({ ok: true, source, dest, encrypted: cmd === 'encrypt', size: r.size,
      sha256: sha256File(dest) });
  } catch (e) {
    try { fs.rmSync(dest, { force: true }); } catch { /* ignore */ }
    out({ ok: false, error: cmd === 'encrypt' ? 'encryption_failed' : 'decrypt_failed',
      message: String(e.message || e).slice(0, 200) }, 1);
  }
}

async function cmdRestoreTest(backupFile, flags) {
  const result = {
    ok: false, backup: backupFile, tempCopy: null,
    checksum: null, expectedSha256: flags.sha256 ?? null, checksumMatched: null,
    integrity: null, foreignKeyViolations: null,
    tablesOk: false, indexesOk: false, triggersOk: false,
    missingTables: [], missingIndexes: [], missingTriggers: [],
    invalidIndexes: [], invalidTriggers: [],
    migrations: [], migrationsOk: false, round7aImmutability: null, round7bCaseManagement: null,
    counts: {}, representative: {}, disposableWrite: null, cleanedUp: false,
  };
  if (!backupFile || !fs.existsSync(backupFile)) {
    result.error = 'backup_missing';
    out(result, 1);
  }
  result.checksum = sha256File(backupFile);
  result.encrypted = isEncryptedFile(backupFile);
  if (flags.sha256) result.checksumMatched = result.checksum === String(flags.sha256).toLowerCase();
  if (result.checksumMatched === false) {
    result.error = 'checksum_mismatch';
    result.cleanedUp = true;
    out(result, 1);
  }
  if (!flags.sha256 && !flags['allow-no-checksum']) {
    // A restore test without a checksum proves structure, not that this is the backup
    // you think it is. Require the sidecar hash unless explicitly waived.
    result.error = 'checksum_required';
    result.cleanedUp = true;
    out(result, 1);
  }

  const tmpDir = fs.mkdtempSync(path.join(os.tmpdir(), 'ehgezly-restore-test-'));
  const copy = path.join(tmpDir, 'restore.db');
  try {
    if (result.encrypted) {
      decryptFile(backupFile, copy);
    } else {
      fs.copyFileSync(backupFile, copy);
      // WAL-aware: a live WAL-mode copy without -wal/-shm loses committed data.
      for (const suffix of ['-wal', '-shm']) {
        if (fs.existsSync(backupFile + suffix)) fs.copyFileSync(backupFile + suffix, copy + suffix);
      }
    }
    result.tempCopy = copy;

    // Independent structural verification of the restored copy.
    const info = inspect(copy, null);
    result.integrity = info.integrity;
    result.foreignKeyViolations = info.foreignKeyViolations;
    result.missingTables = info.missingTables;
    result.missingIndexes = info.missingIndexes;
    result.missingTriggers = info.missingTriggers;
    result.invalidIndexes = info.invalidIndexes ?? [];
    result.invalidTriggers = info.invalidTriggers ?? [];
    result.tablesOk = !info.error && info.missingTables.length === 0;
    // Present-but-wrong indexes/triggers fail the drill too, not only missing ones.
    result.indexesOk = !info.error && info.missingIndexes.length === 0
      && result.invalidIndexes.length === 0;
    result.triggersOk = !info.error && info.missingTriggers.length === 0
      && result.invalidTriggers.length === 0;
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
          if (t === 'Payments') { rep.sampleStatusId = row.PaymentStatusID; }
          // No sample amounts in reports (financial data stays in the backup).
          result.representative[t] = rep;
        }

        // Disposable writes on the temp copy: one valid appointment insert must succeed, an
        // overlapping insert for the same doctor/date/time must be rejected by the trigger.
        const dc = db.prepare('SELECT DoctorID, ClinicID FROM DoctorClinics LIMIT 1').get();
        const patient = db.prepare('SELECT PatientID, OwnerUserID FROM Patients ORDER BY PatientID LIMIT 1').get();
        const user = db.prepare('SELECT UserID FROM Users ORDER BY UserID LIMIT 1').get();
        const status = db.prepare('SELECT BookingStatusID FROM BookingStatuses ORDER BY BookingStatusID LIMIT 1').get();
        if (!dc || !patient || !user || !status) {
          // Structurally valid but empty database: not a restore failure. The write probe
          // is reported as skipped instead of failing the whole drill.
          result.disposableWrite = { skipped: 'insufficient_seed_rows' };
          result.ok = result.integrity === 'ok' && result.foreignKeyViolations === 0
            && result.tablesOk && result.indexesOk && result.triggersOk && result.migrationsOk;
          if (!result.ok && !result.error) result.error = 'restore_verification_failed';
        } else {
          const now = new Date().toISOString();
          db.exec('BEGIN IMMEDIATE');
          try {
            const sessionCols = db.prepare('PRAGMA table_info("DoctorSessions")').all().map((c) => c.name);
            const bookable = sessionCols.includes('IsBookable') ? ',"IsBookable"' : '';
            const bookableVal = sessionCols.includes('IsBookable') ? ',1' : '';
            db.prepare(`INSERT INTO "DoctorSessions" ("DoctorID","ClinicID","ScheduleID","SessionDate","StartTime","EndTime","MaxPatients","IsActive","CreatedAt"${bookable})
                        VALUES (?, ?, NULL, '2099-01-01', '10:00:00', '11:00:00', 2, 1, ?${bookableVal})`)
              .run(dc.DoctorID, dc.ClinicID, now);
            const sessionId = db.prepare('SELECT last_insert_rowid() AS id').get().id;
            const insertAppt = db.prepare(`INSERT INTO "Appointments"
              ("DoctorID","ClinicID","PatientID","BookedByUserID","BookingStatusID","AppointmentDate","AppointmentTime",
               "DurationMinutes","ConsultationPrice","QueueNumber","SessionID","CreatedAt")
              VALUES (?, ?, ?, ?, ?, '2099-01-01', ?, 30, '450.0', 1, ?, ?)`);
            insertAppt.run(dc.DoctorID, dc.ClinicID, patient.PatientID, user.UserID, status.BookingStatusID, '10:00:00', sessionId, now);
            // Second insert uses a DIFFERENT patient so the DOCTOR overlap trigger
            // is what fires (same patient would trip patient_appointment_overlap first).
            const otherPatient = db.prepare(
              'SELECT PatientID FROM Patients WHERE PatientID <> ? ORDER BY PatientID LIMIT 1').get(patient.PatientID);
            let overlapRejected = false, overlapMessage = null;
            try {
              insertAppt.run(dc.DoctorID, dc.ClinicID, otherPatient?.PatientID ?? patient.PatientID,
                user.UserID, status.BookingStatusID, '10:15:00', sessionId, now);
            } catch (e) {
              overlapRejected = true;
              overlapMessage = String(e && e.message || e);
            }
            result.disposableWrite = {
              inserted: true, overlapRejected,
              // Exact doctor-overlap message: a bare /appointment_overlap/ would also
              // match 'patient_appointment_overlap' and pass with the doctor trigger gone.
              rejectedByTrigger: overlapRejected
                && /(^|[^A-Za-z0-9_])appointment_overlap([^A-Za-z0-9_]|$)/.test(overlapMessage || ''),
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
  // out() exits the process without running finally: close the DB first.
  const finish = (code) => { try { db && db.close(); } catch { /* ignore */ } out(result, code); };
  try { db = new DatabaseSync(file, { timeout: 5000 }); } catch (e) {
    result.error = String(e && e.message || e).slice(0, 300);
    finish(1);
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
        // Already adopted is not a free pass: history must be a known contiguous prefix,
        // and a baseline-only database must still match the baseline schema exactly.
        const ids = rows.map(r => r.MigrationId);
        const contiguous = ids.slice(0, KNOWN_MIGRATIONS.length)
          .every((m, i) => m === KNOWN_MIGRATIONS[i]);
        if (!contiguous) {
          result.error = 'unexpected_migration_history';
          db.exec('ROLLBACK'); done = true; finish(1);
        }
        if (ids.length === 1) {
          const diffs = diffSchemas(expected.shape, extractSchema(db));
          result.schemaMatches = diffs.length === 0;
          result.diffCount = diffs.length;
          result.diffs = diffs.slice(0, 25);
          if (diffs.length) {
            result.error = 'schema_mismatch_after_adoption';
            db.exec('ROLLBACK'); done = true; finish(1);
          }
        } else {
          result.schemaMatches = null; // later migrations legitimately changed the schema
        }
        result.ok = true;
        result.alreadyAdopted = true;
        result.noOp = true;
        db.exec('ROLLBACK');
        done = true;
        finish(0);
      }
      result.error = 'unexpected_migration_history';
      db.exec('ROLLBACK');
      done = true;
      finish(1);
    }

    // Schema equivalence check (strict): unexpected tables/columns/indexes/FKs/checks/triggers reject.
    const before = diffSchemas(expected.shape, extractSchema(db));
    result.initialDiffCount = before.length;
    result.initialDiffs = before.slice(0, 25);

    // Apply only the explicitly declared, reviewed, additive index reconciliations.
    const recs = Array.isArray(expected.reconciliations) ? expected.reconciliations : [];
    if (before.length && recs.length) {
      for (const r of recs) {
        // Single additive statement only: one CREATE [UNIQUE] INDEX IF NOT EXISTS, no
        // second statement hiding after a semicolon, quoted identifiers only.
        const single = typeof r.sql === 'string'
          && /^\s*CREATE\s+(UNIQUE\s+)?INDEX\s+IF\s+NOT\s+EXISTS\s+"[A-Za-z0-9_]+"\s+ON\s+"[A-Za-z0-9_]+"\s*\(\s*"[A-Za-z0-9_]+"(\s*,\s*"[A-Za-z0-9_]+")*\s*\)\s*;?\s*$/i.test(r.sql);
        if (!single) {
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
      finish(0);
    }

    // Mark the baseline as applied (same history table shape EF Core uses).
    db.exec('CREATE TABLE IF NOT EXISTS "__EFMigrationsHistory" ("MigrationId" TEXT NOT NULL CONSTRAINT "PK___EFMigrationsHistory" PRIMARY KEY, "ProductVersion" TEXT NOT NULL)');
    db.prepare('INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion") VALUES (?, ?)').run(migrationId, String(productVersion));
    db.exec('COMMIT');
    result.ok = true;
    result.adopted = true;
    result.changed = true;
    done = true;
    finish(0);
  } catch (e) {
    if (!done) {
      try { db.exec('ROLLBACK'); } catch { /* ignore */ }
      if (!result.error) result.error = String(e && e.message || e).slice(0, 300);
      finish(1);
    }
  } finally {
    try { db && db.close(); } catch { /* ignore */ }
  }
}

function cmdHistory(file) {
  if (!file || !fs.existsSync(file)) out({ ok: false, error: 'file_missing' }, 1);
  const db = new DatabaseSync(file, { readOnly: true, timeout: 5000 });
  let payload;
  try {
    const appTables = db.prepare("SELECT COUNT(*) AS c FROM sqlite_master WHERE type='table' AND name NOT LIKE 'sqlite_%' AND name NOT LIKE '__EF%'").get().c;
    const hasHistory = !!db.prepare("SELECT 1 FROM sqlite_master WHERE type='table' AND name='__EFMigrationsHistory'").get();
    const rows = hasHistory
      ? db.prepare('SELECT "MigrationId", "ProductVersion" FROM "__EFMigrationsHistory" ORDER BY "MigrationId"').all()
      : [];
    const triggers = db.prepare("SELECT name FROM sqlite_master WHERE type='trigger' ORDER BY name").all().map(r => r.name);
    payload = { ok: true, file, hasHistory, applicationTables: appTables, rows, triggers };
  } finally { db.close(); }
  out(payload);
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
  else if (cmd === 'encrypt' || cmd === 'decrypt') cmdEncryptDecrypt(cmd, positional[1], positional[2]);
  else out({ ok: false, error: 'usage: db-tool.mjs <backup|verify|restore-test|counts|history|extract-schema|schema-diff|adopt|encrypt|decrypt> ...' }, 2);
} catch (e) {
  out({ ok: false, error: String(e && e.message || e).slice(0, 400) }, 1);
}
