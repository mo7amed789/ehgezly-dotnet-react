# Round 3 operations

> **Historical record — not current operating instructions.** This report describes the
> state, counts, and limits at the time of its round. For current behavior see
> `docs/INDEX.md`, `docs/PRODUCTION_DEPLOYMENT_RUNBOOK.md`, and `README_AR.md`.

This document describes the validated SQLite procedures for backups, schema changes, recovery, and audit access in the EhGezly development application.

## Database scope

- SQLite is the validated Round 3 provider.
- EF Core migrations in `backend/EhGezly.Api/Data/Migrations` own the schema.
- The current migration history is `20261219110358_Round3Baseline` followed by `20261219112536_Round3AuditLogs`.
- Seeding is data-only. Demo seed data runs only in Development with `DemoMode=true`.
- SQL Server is not covered by this baseline. It needs a separate migration baseline and validation before use.

## Backups

Create a normal WAL-safe backup while the API is running:

```powershell
powershell -ExecutionPolicy Bypass -File scripts\backup-db.ps1 -Label ehgezly
```

The command uses SQLite's online backup API, verifies integrity, foreign keys, required tables, indexes, and appointment overlap triggers, writes a SHA-256 sidecar, and publishes the file only after verification. The default retention is 14 managed `ehgezly-*.db` backups. Manual and pre-upgrade labels such as `pre-migration` and `pre-upgrade` are protected from retention pruning. Each run is recorded in `backups\backup.log`.

The retention count can be configured with `-Keep`; the default is 14 when no value is supplied.

## Restore verification

Always verify a backup in a disposable copy before using it for recovery:

```powershell
powershell -ExecutionPolicy Bypass -File scripts\test-restore.ps1 `
  -Backup backups\ehgezly-YYYYMMDD-HHmmss.db
```

The script validates the checksum sidecar, integrity, foreign keys, schema objects, representative row counts, a disposable write, and rejection of an overlapping appointment. It never opens the live application database for writing and removes its temporary copy afterward.

For an actual recovery, stop all application writers, make a fresh verified backup of the current file when possible, preserve the failed file, and restore only the verified copy to the configured SQLite path. Keep the matching `.sha256` file and re-run `db-tool.mjs verify` before starting the API. Do not restore over a running database or delete the WAL and SHM files independently while a writer is active.

## Fresh database migration

Create and migrate an empty database explicitly:

```powershell
powershell -ExecutionPolicy Bypass -File scripts\migrate-db.ps1 `
  -Db path\to\new.db
```

The command applies migrations only, verifies the migration history, and does not seed rows. In Development, the API applies pending migrations on startup by default and then performs data-only demo seeding. Outside Development, set `Database:MigrateOnStartup=false` or leave it unset; the API fails fast when migrations are pending. Run `migrate-db.ps1` before starting the application in that environment.

## Adopting a legacy SQLite database

Legacy adoption is explicit and must be tested on a copy first:

```powershell
Copy-Item backups\pre-migration-YYYYMMDD-HHmmss.db C:\temp\ehgezly-legacy-copy.db
powershell -ExecutionPolicy Bypass -File scripts\adopt-migrations.ps1 `
  -Db C:\temp\ehgezly-legacy-copy.db
powershell -ExecutionPolicy Bypass -File scripts\migrate-db.ps1 `
  -Db C:\temp\ehgezly-legacy-copy.db
```

Adoption takes a protected verified backup unless `-SkipBackup` is explicitly used for a disposable copy. It rejects unexpected tables, columns, indexes, foreign keys, checks, or triggers. The only declared reconciliation is the missing `IX_PaymentRefunds_PaymentID` index. Adoption records the baseline in the same immediate transaction as that reconciliation and compares row counts and maximum IDs before and after. Re-running adoption is an idempotent no-op.

The API and migration script reject an application database that has tables but no migration history. They also reject unknown or non-contiguous migration history. A failed migration must leave no new migration history row; inspect the logs and restore the protected pre-upgrade backup if required.

## Concurrency and failure handling

- Stop `EhGezly.Api` before migrating the live development file. Normal online backups do not require downtime.
- SQLite permits one schema writer. Concurrent migration invocations use EF's migration lock and are expected to serialize.
- Payment, refund, and hold-expiry mutations begin their transaction before reading replay-sensitive state.
- A critical mutation and its success audit record share the same transaction. A rollback removes both.
- Backup publication is atomic: failed partial backups are removed and existing verified backups are retained.
- Review `backups\backup.log` and `backups\migration.log`, plus the API health endpoint, after operational changes.

## Audit policy

`GET /api/admin/audit-logs` is read-only and restricted to `PlatformAdmin`. It accepts validated server-side filters and pagination with a default page size of 25 and a maximum of 100. Results sort by UTC timestamp descending and then ID descending. There are no audit update or delete endpoints.

Audit actors come from authenticated claims, or use explicit `Anonymous` and `System` actors. Actor references are application-level values so history remains readable after a user is deactivated or deleted. The application rejects tracked modifications and deletes of audit rows during `SaveChanges`.

Details use fixed action and metadata vocabularies. Passwords, password hashes, JWTs, reset tokens, secrets, payment credentials, raw request bodies, medical information, and sensitive free text are excluded. IP addresses are recorded only for authentication and rate-limit events. Audit write failures are logged as operational errors.

The append-only guard is application-level. Direct SQL, `ExecuteDelete`, or direct file access can bypass it; production deployments need database/file permissions and archival controls in addition to this guard.

## Operational limits

The online payment provider is still a simulation, background jobs run in-process, and this repository does not provide an external backup scheduler, off-host backup storage, or immutable audit archive. Do not treat the local Development configuration as production-ready.
