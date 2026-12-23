# EhGezly Arena Round 3 — Full Current Status Report

> **Historical record — not current operating instructions.** This report describes the
> state, counts, and limits at the time of its round. For current behavior see
> `docs/INDEX.md`, `docs/PRODUCTION_DEPLOYMENT_RUNBOOK.md`, and `README_AR.md`.

**Date:** 19 December 2026  
**Application:** EhGezly medical appointment platform  
**Scope:** Round 3 — Auditability, Data Safety, and Schema Management  
**Validated provider:** SQLite  
**Repository:** `C:\Users\mohamed\Desktop\ehgezly-dotnet-react`

## Executive summary

Round 3 is implemented and verified in the current EhGezly development application.

The application now has:

- WAL-safe, checksum-verified database backups.
- Protected pre-migration and pre-upgrade recovery backups.
- Disposable restore verification.
- EF Core migrations with a validated legacy adoption path.
- Explicit rejection of unadopted, incompatible, unknown, or non-contiguous schemas.
- Append-only sanitized audit records.
- Atomic audit writes for critical mutations.
- Replay-safe payment and refund auditing.
- A PlatformAdmin-only read-only audit API.
- A bilingual Arabic/English audit logs page with RTL/LTR support.
- Documented recovery, migration, concurrency, audit, and operational procedures.

The final live API is running on the normal Development configuration at:

```text
http://localhost:5080
```

The final health response is successful:

```json
{"status":"ok","db":"ok"}
```

## Current live database state

The live database is:

```text
backend\EhGezly.Api\ehgezly.db
```

The live migration history is exactly:

```text
20261219110358_Round3Baseline
20261219112536_Round3AuditLogs
```

The live schema contains 25 application tables, the `AuditLogs` table, all required indexes, and both appointment overlap triggers:

- `trg_Appointments_NoOverlap_Insert`
- `trg_Appointments_NoOverlap_Update`

Current live checks report:

- SQLite integrity: `ok`
- Foreign key violations: `0`
- Missing tables: `0`
- Missing indexes: `0`
- Missing triggers: `0`

Current live row counts after the development smoke walkthrough:

| Table | Rows |
|---|---:|
| Users | 24 |
| Appointments | 33 |
| DoctorSessions | 186 |
| Payments | 33 |
| PaymentRefunds | 14 |
| AuditLogs | 77 |

The migration itself preserved the original pre-smoke counts. Later API smoke scripts intentionally created demo and disposable test records in the Development database.

## Task B — Backup and data safety

### Implementation

The backup workflow is implemented in:

- `scripts\db-tool.mjs`
- `scripts\backup-db.ps1`
- `scripts\test-restore.ps1`

Backups use Node 26's built-in `node:sqlite` online backup API. This produces a consistent backup while the API is running in SQLite WAL mode.

The backup process:

1. Opens the source database with SQLite's online backup API.
2. Writes to a `.partial` file.
3. Verifies the partial database independently.
4. Checks integrity, foreign keys, required tables, indexes, and overlap triggers.
5. Computes SHA-256.
6. Atomically publishes the verified backup.
7. Writes a `.sha256` sidecar file.
8. Records the operation in `backups\backup.log`.
9. Applies retention only to managed `ehgezly-*.db` files.

Failed backups remove their partial files and retain existing verified backups.

### Retention

The default retention is 14 managed backups:

```powershell
powershell -ExecutionPolicy Bypass -File scripts\backup-db.ps1 -Keep 14
```

Manual and pre-upgrade labels such as `pre-migration` and `pre-upgrade` are protected from automatic pruning.

### Final live backup

The final live backup was created while the API was running:

```text
backups\ehgezly-20261219-145230.db
```

Measured result:

```text
Size: 397312 bytes
Integrity: ok
Foreign key violations: 0
Missing tables: 0
Missing triggers: 0
SHA-256: a17893eab6a9e8b0784fa24b0b035d1dbe0950660ffa634e9a9ae5fe7171e294
```

### Restore verification

The final backup passed:

```powershell
powershell -ExecutionPolicy Bypass -File scripts\test-restore.ps1 `
  -Backup backups\ehgezly-20261219-145230.db
```

The disposable restore verified:

- SHA-256 checksum match.
- SQLite integrity.
- Zero foreign key violations.
- Required tables, indexes, and triggers.
- Representative records and counts.
- A valid disposable appointment insert.
- Rejection of an overlapping appointment with `appointment_overlap`.
- Cleanup of the temporary restore directory.

The restore test never modified the live database or the original backup.

### Backup test coverage

The backup tooling and tests cover WAL-resident committed data, integrity checks, foreign key checks, required schema objects, corrupt and truncated backup rejection, missing source rejection, SHA-256 mismatch rejection, Unicode and spaced paths, retention protection, and disposable restore behavior.

## Task C — EF Core schema management

### Migration history

The schema is owned by EF Core migrations in:

```text
backend\EhGezly.Api\Data\Migrations
```

The migration sequence is:

```text
20261219110358_Round3Baseline
20261219112536_Round3AuditLogs
```

The baseline migration includes the existing application schema and appointment overlap triggers. The audit migration adds the audit table and its indexes.

### Startup policy

`DatabaseMigrator` is implemented in:

```text
backend\EhGezly.Api\Data\DatabaseMigrator.cs
```

The startup policy is:

- Development defaults to applying pending SQLite migrations on startup.
- Other environments default to failing fast when migrations are pending.
- Data seeding is separate from schema creation.
- Demo data is seeded only in Development with `DemoMode=true`.
- The application never uses `EnsureDeleted`.
- The application never blindly baselines an existing database.
- SQL Server is rejected by the Round 3 migrator because it has no validated Round 3 baseline.

### Explicit migration script

The migration script is:

```text
scripts\migrate-db.ps1
```

Example for a new database:

```powershell
powershell -ExecutionPolicy Bypass -File scripts\migrate-db.ps1 `
  -Db path\to\new.db
```

The script refuses unadopted databases, missing baseline history, unknown migration history, and non-contiguous history. It requires the live API to be stopped before migrating the live development file, creates a protected pre-upgrade backup for existing databases, applies EF Core migrations, and verifies the result. It does not seed demo data.

### Legacy adoption

Legacy adoption is implemented in:

```text
scripts\adopt-migrations.ps1
```

Adoption:

1. Takes a protected verified backup unless explicitly skipped for a disposable copy.
2. Compares the legacy schema with `scripts\schema\Round3Baseline.expected.json`.
3. Rejects unexpected tables, columns, indexes, foreign keys, checks, or triggers.
4. Allows only the reviewed additive reconciliation `IX_PaymentRefunds_PaymentID`.
5. Inserts baseline history and applies the reconciliation in one immediate transaction.
6. Compares row counts and maximum IDs before and after.
7. Re-verifies the schema.
8. Supports an idempotent no-op rerun.

### Disposable migration verification

The following scenarios passed:

- Legacy copy adoption.
- Idempotent adoption rerun.
- Application row-count preservation.
- Both migrations on the adopted copy.
- Fresh empty database with both migrations.
- Required tables, indexes, and triggers.
- Rejection of incompatible schema differences.
- Rejection of unadopted legacy databases.
- Failed migration recovery behavior.
- Concurrent migration serialization.

The fresh migration created the schema without application rows because seeding is intentionally separate.

## Task A — Auditability

### Audit model and actors

The audit model is defined in `backend\EhGezly.Api\Models\Entities.cs`. Persistence and validation are implemented in `backend\EhGezly.Api\Services\AuditService.cs` and `backend\EhGezly.Api\Data\AppDbContext.cs`.

Audit actors are derived from authenticated claims when available. Explicit actors are used for unauthenticated and background events:

- `Anonymous`
- `System`

The actor reference has no foreign key to the user table, so history remains readable after account deactivation or deletion.

Tracked audit records cannot be modified or deleted through normal application `SaveChanges` operations. This is an application-level guard and is documented as such.

### Audit coverage

Audit records cover:

- Login success and failure.
- Password reset requests and completions.
- Authentication rate limiting.
- User activation and deactivation.
- Receptionist management.
- Doctor management.
- Doctor-clinic assignments.
- Review moderation.
- Clinic and specialization creation.
- Session creation.
- Appointment creation and walk-ins.
- Appointment cancellation and status transitions.
- Appointment rescheduling.
- Online and cash payments.
- Payment hold expiry.
- Partial and full refunds.
- Schedule creation, updates, and deactivation.
- Schedule exception creation and deletion.
- Session synchronization.
- Important background job failures.

### Metadata safety

Audit metadata uses validated vocabularies and typed values. It excludes:

- Passwords and password hashes.
- JWTs and reset tokens.
- Secrets.
- Payment credentials.
- Raw request bodies.
- Medical information.
- Sensitive free text.

IP addresses are recorded only for justified authentication and rate-limit events. Background errors use fixed codes such as `database_error` and `job_error`.

### Atomicity and replay safety

Critical financial and administrative mutations write their success audit record in the same transaction as the mutation.

The tests verify:

- Mutation rollback leaves no success audit record.
- Injected audit write failure rolls back the required mutation.
- Payment replay does not create duplicate success audit records.
- Refund replay does not create duplicate success audit records.
- Concurrent payment and refund replays remain idempotent.
- Empty hold sweeps do not create audit spam.
- Background synchronization writes summaries only when changes occur.

### Audit API

The controller is:

```text
backend\EhGezly.Api\Controllers\AuditLogsController.cs
```

Endpoint:

```text
GET /api/admin/audit-logs
```

Access is restricted to `PlatformAdmin`.

Validated filters include UTC date range, actor user ID, action, entity type, entity ID, outcome, page, and page size. Pagination defaults to 25 records and allows a maximum of 100. Results sort by UTC timestamp descending and then ID descending.

There are no audit update or delete endpoints.

Verified HTTP results:

| Request | Result |
|---|---:|
| Anonymous access | 401 |
| Patient access | 403 |
| PlatformAdmin access | 200 |
| Invalid page size | 400 |

### Audit UI

The page is implemented in `frontend\src\AuditLogsPage.tsx`.

It includes Arabic and English labels, RTL/LTR direction switching, date and actor filters, action/outcome/entity filters, page size selection, server-backed pagination, sanitized details, a read-only details dialog, loading state, empty state, error state, retry, and clear filters.

The browser walkthrough verified:

- PlatformAdmin menu visibility.
- Arabic RTL audit page.
- English LTR audit page.
- Translated action and entity labels.
- Outcome filtering with API values `Success`, `Failure`, and `Denied`.
- Newest-first ordering.
- Pagination.
- Details dialog.
- Sanitized metadata display.
- Empty state.
- Error state and Retry button.
- Sign-out and return to the public page.

## Regression and verification results

### Backend build

```text
dotnet build backend\EhGezly.Api\EhGezly.Api.csproj --no-restore
```

Result: build succeeded with 0 warnings and 0 errors.

### Backend tests

```text
dotnet test backend\EhGezly.Tests\EhGezly.Tests.csproj --no-build --no-restore
```

Result:

```text
Passed: 53
Failed: 0
Skipped: 0
Total: 53
```

The suite includes existing application behavior plus Round 3 audit, migration, backup, rollback, metadata safety, authorization, idempotency, and concurrency coverage.

### Frontend

```text
npm run build
```

Result: TypeScript compilation and Vite production build succeeded. The output was written to `backend\EhGezly.Api\wwwroot`.

The i18n parity check passed:

```text
Arabic keys: 322
English keys: 322
Parity: OK
```

### Existing API smoke scripts

The original API smoke script completed with zero failures and covered logins, public data, availability, appointment booking, overlap rejection, reception access, cash payment, duplicate payment rejection, doctor access, notifications, walk-ins, admin reports, and role rejection.

The V2.1 smoke script completed with zero failures after a temporary test-only rate-limit override. It covered public doctor and clinic pages, contact messages, password reset, user management, receptionist management, schedules, session synchronization, online payment holds, cash conversion, refunds, and replay behavior.

The temporary rate-limit override was removed. The API is running with the normal Development configuration.

### API health and logs

The final API health check returned:

```json
{"status":"ok","db":"ok"}
```

The final API logs showed normal startup and no errors:

```text
Now listening on: http://localhost:5080
Application started.
Hosting environment: Development
```

Backup and migration logs contain successful entries for the live migration, protected backup, disposable adoption, and disposable upgrade.

## Operational procedures

### Create a backup

```powershell
powershell -ExecutionPolicy Bypass -File scripts\backup-db.ps1 -Label ehgezly
```

### Verify a backup

```powershell
powershell -ExecutionPolicy Bypass -File scripts\test-restore.ps1 `
  -Backup backups\ehgezly-YYYYMMDD-HHmmss.db
```

### Migrate a new database

```powershell
powershell -ExecutionPolicy Bypass -File scripts\migrate-db.ps1 `
  -Db path\to\new.db
```

### Adopt and migrate a legacy copy

```powershell
Copy-Item backups\pre-migration-YYYYMMDD-HHmmss.db C:\temp\ehgezly-legacy-copy.db
powershell -ExecutionPolicy Bypass -File scripts\adopt-migrations.ps1 `
  -Db C:\temp\ehgezly-legacy-copy.db
powershell -ExecutionPolicy Bypass -File scripts\migrate-db.ps1 `
  -Db C:\temp\ehgezly-legacy-copy.db
```

### Recovery

1. Stop the API and all SQLite writers.
2. Preserve the failed database and logs.
3. Verify the candidate backup in a disposable directory.
4. Keep the backup and `.sha256` sidecar together.
5. Replace the configured database only after verification passes.
6. Run `db-tool.mjs verify` against the replacement.
7. Start the API.
8. Check `/api/health`.
9. Review backup, migration, and API logs.

Do not restore over a running database. Do not independently delete WAL or SHM files while a writer is active.

The complete operating procedure is also documented in:

```text
docs\ROUND3_OPERATIONS.md
```

## Remaining limitations

1. **SQL Server baseline:** SQL Server has no validated Round 3 migration baseline.
2. **External backup storage:** Backups are local files. Real deployment needs scheduled off-host copies, access controls, retention enforcement, and immutable or protected archival storage.
3. **Audit tamper resistance:** The append-only guard protects normal tracked application writes. Direct SQL, `ExecuteDelete`, direct file access, or a compromised database host can bypass it. Production requires database permissions, host controls, and archival protection.
4. **Payment provider:** Online payments remain simulated. No external payment gateway is connected.
5. **Background execution:** Hold expiry and session synchronization run in-process. A multi-instance production deployment needs distributed job coordination.
6. **Demo configuration:** `DemoMode`, demo accounts, and the committed JWT key are for local Development only. Production requires a strong external JWT secret, disabled demo mode, removed demo accounts, and secure secret configuration.
7. **Smoke data:** The final functional smoke walkthrough created test/demo records in the live Development database. Migration preserved the pre-smoke data; the added smoke records were not removed.

## Final status

Round 3 is complete for the current SQLite Development application. The implementation, migration path, backup path, audit path, UI, verification artifacts, and operating procedures are present and documented.

The application should not be treated as production-ready until the listed limitations are addressed, especially external backup storage, production secrets, SQL Server validation if required, payment integration, distributed background jobs, and stronger audit archival controls.
