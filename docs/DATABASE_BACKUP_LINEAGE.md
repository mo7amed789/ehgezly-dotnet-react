# Development Database Path and Backup Lineage

> **Status (2026-12-23 fix): snapshot-dated.** The hashes/counts below were verified
> read-only on 2026-12-22 and describe that moment only. The project path is
> `C:\Users\RDP\Desktop\ehgezly-dotnet-react` (an earlier `C:\Users\mohamed\...`
> reference was stale). The codebase has since reached 9 migrations
> (`20261223035544_Round7BCaseManagement` + `20261223092546_Round8FixAllHardening`); the live Development DB
> state below (6 migrations, Round 7A absent) must be re-verified before any migration
> or restore decision — do not act on it as current state.

This note records the actual Development SQLite database path and reconciles the database hashes reported for Round 6E and Round 7A. It is documentation only; no live database was modified while producing it.

## Confirmed Development database

- `backend/EhGezly.Api/appsettings.json` has `ConnectionStrings:Default = "Data Source=ehgezly.db"`. This is a relative path.
- The normal API content root/working directory is `backend/EhGezly.Api` (the API startup log reports `Content root path: C:\Users\RDP\Desktop\ehgezly-dotnet-react\backend\EhGezly.Api`, and `scripts/backup-db.ps1` resolves relative paths against the API directory). Therefore the configured Development database is:
  - `C:\Users\RDP\Desktop\ehgezly-dotnet-react\backend\EhGezly.Api\ehgezly.db`
- A second, stray file exists at `backend\EhGezly.Api\bin\Debug\net10.0\ehgezly.db` (4,096 bytes, last modified 2026-12-19 23:45, only 4 migrations, 9 users, 0 appointments, 2 audit logs). It is not the configured Development database and must not be used as the source for backups or hash checks.

### Development DB state at snapshot time, 2026-12-22 (historical — re-verify before acting)

| Property | Value |
| --- | --- |
| Path | `backend/EhGezly.Api/ehgezly.db` |
| Size | 577,536 bytes |
| File mtime | 2026-12-22 17:02:54 +02:00 |
| Raw file SHA-256 | `7c246fdcfc9e57647e59a087305fc3ba12140929ae2a0a2ce87d707c70891ab9` |
| Applied migrations | 6 through `20261222111050_Round6EDisplayAuth` |
| Round 7A tables | absent (`ClinicalNotes`, `ClinicalNoteAddenda`, `CareCases`, `CareFollowUps` not present) |
| Tables / Users / Appointments / AuditLogs | 38 / 24 / 35 / 96 |
| `PRAGMA integrity_check` / foreign-key violations | `ok` / 0 |

The Round 7A migration remains confined to disposable databases. Apply it to the live Development database only through an intentional backup and migration plan.

## Two kinds of hash

- **Raw live-file hash**: SHA-256 of the `ehgezly.db` file bytes. SQLite can change these bytes through WAL/checkpoint/page layout changes without changing logical rows, so this hash is not a stable content identifier for the live file.
- **Logical backup hash**: SHA-256 of the file produced by `scripts/db-tool.mjs backup` (SQLite online backup API, WAL-normalized) and recorded in the matching `.sha256` sidecar. This is the stable content identifier used in the backup lineage.

Verification on 2026-12-22: running `node scripts/db-tool.mjs backup backend/EhGezly.Api/ehgezly.db <temp>` produced SHA-256 `dd2483a0ff97a78c203f136c201e7b63a0ec568f257a7ea30a862de02059873b`, exactly matching both Round 7A backups. The temporary output was deleted. The live raw hash stayed `7c246fdc…` and the live file mtime stayed 17:02:54. This proves the current live file has the same logical content as the protected backup even though their raw bytes differ.

## Backup lineage (2026-12-22, Cairo time)

| Time | Backup file | SHA-256 | Migrations / data | Meaning |
| --- | --- | --- | --- | --- |
| 11:06 | `backups/pre-round6cd-20261222-110613.db` | `e9df03b233c261968098102bde4ee2c9e121ad42fcbfb6949bae9a067628aa6b` | 5 migrations through Round 6A; 33 appointments, 92 audit rows | Pre-Round 6C/6D/6E baseline. |
| 13:00 | `backups/pre-round6e-20261222-130036.db` | `e9df03b2…` | Same logical content as 11:06 | Protected backup created during Round 6E work. |
| 13:44 | `backups/pre-round6e-live-20261222.db` | `e9df03b2…` | Same logical content as 11:06 | Round 6E doc calls this the pre-migration database. |
| 13:49 | `backups/pre-production-readiness-20261222.db` | `11f6ab9dd5408266710500ba920be2913c5103758acce3084422a4818e8aa058` | 6 migrations (adds `20261222111050_Round6EDisplayAuth`); 33 appointments, 92 audit rows | Live Development DB was migrated to Round 6E between 13:44 and 13:49. This is a legitimate Round 6E change. |
| 17:02 | `backups/pre-round7a-20261222-170254.db` | `dd2483a0ff97a78c203f136c201e7b63a0ec568f257a7ea30a862de02059873b` | 6 migrations (still no Round 7A tables); 35 appointments, 96 audit rows | Pre-Round 7A backup. Live file mtime is also 17:02:54. Two appointments and four audit rows were added after 13:49; schema is unchanged. |
| 20:33 | `backups/pre-round7a-verify-20261222-203325.db` | `dd2483a0…` | Same logical content as 17:02 | Fresh verified backup made before Round 7A verification; `integrity=ok`, `fkViolations=0`. |
| After checks | Live `backend/EhGezly.Api/ehgezly.db` | Raw `7c246fdc…`; logical backup `dd2483a0…` | Same 6 migrations and data as 20:33 backup | Raw hash unchanged from before Round 7A work; logical hash equals protected backup. |

Notes:

- `backups/backup.log` contains the 11:06, 17:02, and 20:33 runs. The 13:00, 13:44, and 13:49 backups exist with verified contents and sidecars/records from the Round 6E work, but those three runs are not in `backup.log`.
- Every inspected backup in this lineage reports `PRAGMA integrity_check = ok` and zero foreign-key violations.

## Reconciliation of the recorded `03a27143…` hash

`docs/ROUND6E_WAITING_ROOM_DISPLAY.md` recorded the starting Development DB “file hash” as `03a27143f1e87194987f0758a54a6a81bd05333cd5d5868c54fce782d3100aa3`. Findings:

- That hash appears only in that document. No file in `backups/`, no `.sha256` sidecar, and no current database matches it.
- The saved backups before and around Round 6E (11:06, 13:00, 13:44) all have logical content hash `e9df03b2…` and 5 migrations. Round 6E’s migration was applied to the live DB between 13:44 and 13:49 (`11f6ab9d…` backup at 13:49 has 6 migrations).
- Because the raw live-file hash depends on SQLite WAL/checkpoint page state, `03a27143…` is consistent with a raw live-file hash of the pre-Round 6E database at a different page state; however, no copy with that raw hash was kept, so this cannot be proven from files alone.
- The later change from `11f6ab9d…` (13:49, 33 appointments/92 audit rows) to `dd2483a0…` (17:02, 35 appointments/96 audit rows) is explained by two added appointments and four audit rows with no schema change (Round 7A tables still absent). No corruption evidence was found: integrity and foreign-key checks pass at every available checkpoint.
- During the Round 7A work the live DB was opened read-only or backed up only; its raw hash stayed `7c246fdc…` and its mtime stayed 17:02:54. The reported Round 7A backup `backups/pre-round7a-verify-20261222-203325.db` has logical hash `dd2483a0…` and matches the live database content.

Production readiness and review for real patient data remain outstanding. This note does not approve use of real clinical records in production.
