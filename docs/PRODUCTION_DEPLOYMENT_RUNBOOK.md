# EhGezly V2.1 — Production Deployment Runbook (Stage 1, cash-only pilot)

This runbook is for a **single-instance, cash-only pilot**. It is an operator procedure, not a
claim that production deployment, external services, legal/privacy compliance, or readiness for
real patient data has been achieved. Stage 1 verified local/isolated behavior only; every
human/external prerequisite in the last section remains required before real use.

## 1. Scope, architecture limits and boundaries

- **Online payments are disabled.** `Payments:OnlineEnabled=false` and `Payments:Provider=None`
  (or `Simulated` only with online disabled). Production startup fails if the Simulated provider
  is enabled for online payment. Online checkout endpoints return HTTP 503
  `{"error":"online_payments_disabled"}` and the Arabic/English UI hides online payment controls.
- **Cash-only flows remain active:** patient cash booking, receptionist cash collection, queue,
  `/display`, doctor workspace (draft/finalize notes, addenda, care cases, follow-up
  recommendations and booking), historical financial views, reporting and audit.
- **SQLite is single-instance.** One API process owns the SQLite file. Do not run multiple API
  replicas, blue/green instances, or workers against the same database file. Use the maintained
  reverse proxy and a single systemd/compose service.
- **No SignalR backplane.** Queue/display realtime events are dispatched in-process only. A second
  instance would not receive events from the first and is unsupported.
- **Pilot mode only.** The platform stores clinical notes and follow-up data (Round 7A). Do not
  use it for real patient data until clinical, privacy and legal review is complete (see §10).

## 2. Release artifacts and packaging

Release output is produced by building the frontend **first** (`wwwroot` is
git-ignored and `dotnet publish` only copies an existing one — it does not
build it; the Docker image builds the frontend inside the image instead),
then publishing, then adding the backup scripts that publish does not contain:

```powershell
cd frontend; npm ci; npm run build; cd ..
dotnet publish backend/EhGezly.Api/EhGezly.Api.csproj -c Release -o release/ehgezly-api
mkdir release\ehgezly-api\scripts
Copy-Item scripts\db-tool.mjs, scripts\backup-linux.sh release\ehgezly-api\scripts\
```

The executable compose/systemd bring-up (migrate one-shot, bootstrap,
backup, restore drill) is in `deploy/README.md`; this runbook is the policy
and acceptance record behind it. Templates in `deploy/` are placeholder-only
and contain no live secrets:

| File | Purpose |
| --- | --- |
| `deploy/appsettings.Production.example.json` | Production configuration structure with placeholders |
| `deploy/.env.production.example` | Environment-variable template for systemd/compose/secret injection |
| `deploy/ehgezly.service.example` | Hardened systemd unit for `/opt/ehgezly` |
| `deploy/Caddyfile.example` | HTTPS reverse proxy with WebSockets and redacted access logs |
| `deploy/nginx-ehgezly.conf.example` | nginx HTTPS reverse proxy with WebSocket map and safe log format |
| `deploy/README.md` | Executable compose/systemd bring-up from an empty volume/host (migrate + bootstrap one-shots, backup, drill) |
| `deploy/docker-compose.prod.example.yml` | Single-instance compose example (Caddy proxy inside the compose network; API publishes no host port; `migrate`/`bootstrap` profile one-shots) |
| `deploy/ehgezly-backup.service.example` + `deploy/ehgezly-backup.timer.example` | Daily encrypted off-host backup (systemd) |
| `scripts/register-backup-task.ps1` | Daily encrypted off-host backup (Windows Task Scheduler) |
| `scripts/check-package-clean.ps1` | Refuses packaging a tree/zip containing DB/backups (.db.enc), WAL/SHM, Data Protection keys, filled env/appsettings files, or build-output dirs (`-AllowWwwroot` for publish output only) |
| `docs/INDEX.md` / `docs/OBSERVABILITY.md` | Current-vs-historical doc index; health/log/alert guide |
| `Dockerfile` | Multi-stage frontend + .NET 10 Release image, non-root runtime |

Never commit a filled environment file, `Jwt:Key`, bootstrap password, or
database file. `.gitignore`/`.dockerignore` exclude DB/WAL/SHM, `data-protection-keys/`,
`node_modules`, `bin/obj`, built `wwwroot`, `work/`, and `preview-ehgezly.html`; before
zipping or sharing any tree run
`powershell -ExecutionPolicy Bypass -File scripts\check-package-clean.ps1` and fix every hit
(for publish output only, add `-Path .\release\ehgezly-api -AllowWwwroot`; a source-tree
zip must never use `-AllowWwwroot`). The Docker image is only packaged here; build it on a host with a running Docker
daemon and scan/sign it before use.

## 3. Host controls and required configuration

- Supported .NET 10 runtime (SDK pinned by `global.json`: 10.0.405, `rollForward:
  latestPatch`) and Node.js **>=22.13 (24 LTS recommended)** for the frontend
  build/lint/test toolchain (pinned eslint/vitest require `^22.13`+; 22.5–22.11
  and non-LTS 23/25 are below/outside that floor). `scripts/db-tool.mjs` alone
  runs on >=22.5 (`node:sqlite`), but >=22.13 is the supported repo floor.
- Dedicated unprivileged `ehgezly` account; app files read-only to it; `/var/lib/ehgezly` writable
  only by that account (directories 0700, files 0600). Environment file `root:ehgezly` mode 0640.
- TLS terminates at a maintained reverse proxy (Caddy/nginx) bound publicly; the API listens on
  `127.0.0.1:5080` only. Restrict direct API port access with host firewall rules.
- Host firewall, OS patching, time sync, disk monitoring, alerting and a named operator/on-call
  owner are external launch prerequisites.
- Disk encryption is a host/storage responsibility. Backups are encrypted at the
  application level (AES-256-GCM, passphrase from `EHGEZLY_BACKUP_PASSPHRASE`) before
  leaving the host; the live DB/Data Protection keys still rely on host disk encryption
  and file permissions.

### Fail-fast startup gates (Production)

Production startup refuses to run when any of these is unsafe:

- `Jwt:Key` is missing/empty (the committed `appsettings.json` ships it empty), a
  placeholder (`REPLACE`, `EXAMPLE`, `CHANGE-ME`, `PLACEHOLDER`, `DEV-ONLY`,
  `YOUR_SECRET`, etc.), shorter than 64 bytes (base64-decoded when base64-looking) /
  64 characters, or has too little entropy. There is no committed development key:
  Development+DemoMode generates an ephemeral per-run key when none is configured.
- `DemoMode=true` in a non-Development environment. Demo accounts/data are seeded only in
  Development with `DemoMode` on, a loopback request, and `Demo:Password`
  (env `Demo__Password`) set — without that env var no demo users are seeded and no
  demo password exists anywhere in the repo. `/api/auth/demo` returns 404 otherwise.
- `Payments:OnlineEnabled=true` with `Payments:Provider=Simulated` (or a provider that is not a
  real configured integration).
- (No email/SMTP configuration exists any more — removed by product decision.
  There is no email verification, no emailed password reset and no email
  reminders; notifications are in-app only, and password recovery uses a
  secret one-time link issued by reception/admin, see below. Any legacy
  `Email:*` settings in an old environment file are dead config and should
  be deleted.)
- Pending EF Core migrations when `Database:MigrateOnStartup=false` (the Production default).
- Legacy database with tables but no migration history is never baselined blindly.

### HTTP security boundary

- **Forwarded headers:** only explicitly configured `ForwardedHeaders:KnownProxies` /
  `KnownNetworks` are trusted. Framework loopback defaults are cleared. Host proxy +
  loopback API (systemd/nginx/Caddy on the host): `ForwardedHeaders__KnownProxies__0=127.0.0.1`.
  Compose proxy (default example): the proxy runs inside the compose network and the API
  trusts that fixed subnet via `ForwardedHeaders__KnownNetworks__0` — a host proxy in
  front of a container-published port is seen by the container as the Docker bridge
  gateway, NOT 127.0.0.1, so trusting 127.0.0.1 there silently breaks HSTS and per-IP
  rate limits. Never trust arbitrary internet `X-Forwarded-*` values. `ForwardLimit=1`.
  Acceptance check on the target host: HTTPS request shows HSTS and logs/rate limits
  see the real client IP, while a spoofed `X-Forwarded-Proto` from an untrusted source
  does not activate HSTS.
- **CORS:** exact HTTPS origins in `Cors:AllowedOrigins`; explicit methods/headers with
  credentials enabled. Include every origin used by the browser and `/display`; `/hubs/queue`
  uses the same policy.
- **Security headers:** the API emits `X-Content-Type-Options`, `X-Frame-Options: DENY`,
  `Referrer-Policy`, `Permissions-Policy`, a CSP compatible with the built React app and
  SignalR (`connect-src 'self' ws: wss:`), and HSTS when the request is HTTPS. Verify no CSP
  violations in a real browser in Arabic and English after each release.
- **Error responses:** unhandled Production errors return sanitized JSON
  `{"error":"internal_error","correlationId":"..."}` with no stack traces, SQL, file paths or
  secrets.
- **Rate limits:** `auth` policy on login, registration, captcha, password-reset request/reset and
  display pairing/session endpoints; `public-contact` on contact submissions. Rejections return
  429 `{"error":"rate_limited"}` and create one sanitized audit row per IP/endpoint/minute.
- **Body size:** Kestrel `MaxRequestBodySize` is 2 MB; proxy templates also cap at 2 MB.
- **Auth transport:** login/register/demo set an HttpOnly `ehgezly-auth` cookie
  (Path=/, SameSite=Lax, Secure on HTTPS/Production, MaxAge = `Jwt:LifetimeMinutes`,
  default 120, clamped 15..720). The response body contains no token unless the client
  sends `X-Auth-Mode: bearer` (non-browser clients/tests). Bearer headers are still
  accepted; SignalR authenticates by cookie — `access_token` query strings are NOT
  accepted. Logout (`POST /api/auth/logout`) clears the cookie. Sessions are revocable:
  a security-stamp claim is checked per request and bumped on password change/reset,
  role change, and deactivation/reactivation.
- **CSRF:** cookie-authenticated mutating requests (POST/PUT/PATCH/DELETE) must send
  `X-EhGezly-Client: web` (any non-empty value) or receive
  `403 {"error":"csrf_header_required"}`. Bearer requests are exempt.
- **MustChangePassword:** admin-created doctors/receptionists require an explicit
  password (min 12) and must change it at first login; until then only `/api/me`,
  `/api/auth/change-password`, and `/api/auth/logout` are reachable
  (`403 {"error":"password_change_required"}` otherwise).
- **Password policy / lockout / CAPTCHA:** min 12 / max 256, offline common-password denylist;
  5 consecutive login failures lock the account for 15 minutes (429). Login and
  registration require the arithmetic CAPTCHA (`GET /api/auth/captcha`, answer sent as
  `captchaId`/`captchaAnswer`).
- **Password recovery (no email):** `POST /api/auth/password-reset/request {email}` always
  returns the same generic acknowledgement (no account enumeration, nothing is emailed).
  Reception/admin issue the actual link: `POST /api/admin/users/{id}/password-reset-link`
  returns `{resetPath, expiresAtUtc}` with the token in the URL fragment
  (`/#resetPassword=<token>`, never the query string), shown once in the admin UI and
  handed to the user through a trusted channel; `POST /api/auth/reset-password
  {token,newPassword}` consumes it. `PasswordReset:Key` may be set separately, otherwise
  it is derived from `Jwt:Key` via HMAC (rotating `Jwt:Key` then invalidates pending
  reset tokens). Train reception/admin staff never to read a reset link aloud to an
  unverified caller or send it to an address the caller supplies.
- **Log hygiene:** do not enable request-line/URL logging. Proxies log `$uri` (no query string)
  or filter `access_token`, `token`, `code`, `Authorization` and `Cookie`. Application logs never
  include JWTs, `access_token` query strings, display pairing codes/tokens, reset tokens,
  passwords, clinical note/addendum/case/follow-up text, or notification bodies.

## 4. Secrets management and rotation

- Store `Jwt__Key` and bootstrap variables in a host secret manager or a
  root-only environment file; never in appsettings committed to source, command arguments,
  process listings, or logs.
- Use a unique random `Jwt:Key` of at least 64 characters/bytes of entropy per environment. Rotating it invalidates
  all active JWTs and pending password-reset tokens; schedule rotation with operator notice.
- Data Protection keys in `DataProtection:KeysDirectory` must be persistent and restricted to the
  service account. Losing them invalidates protected payloads/cookies. Back them up encrypted
  with the database; do not place them in the web root.
- Remove `EHGEZLY_BOOTSTRAP_ADMIN_*` values and set `AdminBootstrap__Enabled=false` after the
  first administrator is created (the CLI does not need the flag at all).

## 5. Database migrations and startup

Production never applies migrations automatically. Apply all sixteen migrations explicitly before
starting the API:

> **Pre-migration backup warning:** the migrator takes an automatic SQLite online backup
> (`backups/pre-migration-<timestamp>.db`, `VACUUM INTO`) before applying pending
> migrations and fails startup if that backup fails (unless
> `Database:SkipPreMigrationBackup=true` — do not set this in Production). That is a
> safety net, not a substitute for step 2: take and verify your own encrypted off-host
> backup first, and confirm you can restore it before migrating real data.

1. Stop the service and confirm no other process has the SQLite database open.
2. Create and verify an encrypted off-host backup (§7).
3. Review pending migrations. On Windows:

   ```powershell
   powershell -ExecutionPolicy Bypass -File scripts\migrate-db.ps1 -Db 'C:\data\ehgezly.db' -Configuration Release -NoBuild
   ```

   On Linux/host tooling with the .NET SDK/EF CLI installed:

   ```bash
   EHGEZLY_DESIGN_CONNECTION="Data Source=/var/lib/ehgezly/ehgezly.db" \
     dotnet ef database update --project backend/EhGezly.Api/EhGezly.Api.csproj -c Release --no-build
   ```

   The migration history must be contiguous and include, in order:
   `20261219110358_Round3Baseline`, `20261219112536_Round3AuditLogs`,
   `20261219143408_Round4Notifications`, `20261219205607_Round5APaymentArchitecture`,
   `20261221200522_Round6AClinicQueues`, `20261222111050_Round6EDisplayAuth`,
   `20261222155125_Round7ADoctorWorkspace`, `20261223035544_Round7BCaseManagement`,
   `20261223092546_Round8FixAllHardening`.
4. Start the API once. EF Core SQLite table rebuilds in the Round 8 migration drop
   pre-existing triggers on rebuilt tables; the API re-installs the full trigger set
   idempotently on startup (`DatabaseMigrator.EnsureTriggersAsync`) before serving.
5. Verify schema integrity, foreign keys and triggers (`node scripts/db-tool.mjs verify <db>`),
   including the Round 7A immutability triggers and the Round 8 patient-overlap /
   append-only triggers. A `verify` run between `dotnet ef database update` and the first
   API start will report those triggers missing; that is expected, not corruption.
6. Confirm `GET /api/health/ready` is 200 and `GET /api/health`
   reports `status=ok` and `db=ok` (`GET /api/health/live` is process liveness only;
   see `docs/OBSERVABILITY.md`).

If startup reports pending migrations, do not change configuration to auto-migrate. Stop,
back up, apply explicitly, and restart.

**Compose/systemd hosts without SDK/EF CLI** (the runtime image and publish
output contain neither EF CLI, Node, nor `scripts/`): use the one-shot
procedures in `deploy/README.md` — compose `--profile migrate run --rm
migrate`, or the transient `ehgezly-migrate` systemd unit — which start the
API once with `Database__MigrateOnStartup=true` against the real volume/data
directory, wait for `/api/health/ready`, and stop it. That one-shot is the
only place auto-migration is enabled; the long-running service stays
`MigrateOnStartup=false`. On an existing database, stop the service and take
a verified encrypted off-host backup first, exactly as above.

## 6. Admin bootstrap (first PlatformAdmin)

Run the CLI against an **empty, fully migrated** database. It uses environment variables only;
the password is never a command argument, echoed to console, written to logs, or stored in audit
data. It is idempotent: if any PlatformAdmin exists it does nothing and never resets a password.
It requires a 14+ character password with upper-case, lower-case, digit and symbol.

```powershell
# Use a disposable/secret-injected shell; do not put the password in command history.
$env:ConnectionStrings__Default = 'Data Source=/var/lib/ehgezly/ehgezly.db'
$env:EHGEZLY_BOOTSTRAP_ADMIN_EMAIL = 'admin@clinic.invalid'
$env:EHGEZLY_BOOTSTRAP_ADMIN_NAME = 'Pilot Admin'
$env:EHGEZLY_BOOTSTRAP_ADMIN_PHONE = '01000000000'
$env:EHGEZLY_BOOTSTRAP_ADMIN_PASSWORD = '<read from secret manager>'
powershell -ExecutionPolicy Bypass -File scripts\bootstrap-admin.ps1
# Or directly from publish output:
# dotnet release/ehgezly-api/EhGezly.Api.dll --bootstrap-admin
```

The wrapper refuses the live repository Development DB unless explicitly overridden, and the CLI
fails if migrations are pending. It seeds only reference rows (roles/statuses/specializations) and
never demo accounts. Output is sanitized JSON (`created` or `already_exists`, plus `userId` when
created). A `System` audit row with action `admin.bootstrapped` and `DetailsJson="{}"` is written
without secrets. Verify login with the new administrator against the empty migrated database; no
`@ehgezly.local` demo accounts should exist. Confirm the `PlatformAdmin` role exists (created with
reference data).

Alternatively, a controlled one-time startup may set `AdminBootstrap__Enabled=true` plus the same
environment variables; disable it and remove the variables immediately after success.

On compose/systemd hosts use the one-shots in `deploy/README.md` instead of a
host SDK: compose `--profile bootstrap run --rm bootstrap-admin`, or the
transient `ehgezly-bootstrap` systemd unit running
`dotnet /opt/ehgezly/EhGezly.Api.dll --bootstrap-admin`. Both read
`EHGEZLY_BOOTSTRAP_ADMIN_*` from the env file — fill them temporarily, run
once after migrations are current, then remove them from the env file.

## 7. Backup, off-host sync, restore and retention

All backups contain clinical notes, follow-up details, patient personal data, account data and
audit records. They **must** be encrypted before leaving the host and stored on protected,
access-controlled storage in a separate failure domain. Backup encryption is AES-256-GCM
with the passphrase from `EHGEZLY_BACKUP_PASSPHRASE` (env/secret manager only, never
committed, offline copy required — without it backups are unrecoverable). Off-host copy
refuses plaintext unless `-AllowPlaintext` is explicitly passed (never schedule that).
The off-host destination and passphrase are operator inputs that must be supplied before
real data; this repo cannot verify any real external storage service.

**Scheduling (do not rely on manual runs):** Linux — install
`deploy/ehgezly-backup.service.example` + `deploy/ehgezly-backup.timer.example`
(daily, `Persistent=true`) with `/etc/ehgezly/backup.env` (root:ehgezly 0640) holding
`EHGEZLY_BACKUP_PASSPHRASE` and `EHGEZLY_BACKUP_OFFHOST_DIR`. The unit runs
`scripts/backup-linux.sh`, which requires `scripts/db-tool.mjs` copied to
`/opt/ehgezly/scripts/` plus Node >=22.13 on the host (neither is in the
publish output or Docker image — see `deploy/README.md` packaging), and its
`ReadWritePaths` placeholder **must** be replaced with the real off-host
mount or `ProtectSystem=strict` makes the destination read-only. Each run
encrypts the DB **and** a Data Protection keys archive, verifies both,
copies them off-host with `.sha256` sidecars, logs the SHA-256 values to the
journal, and retention-prunes staging + off-host to the newest 14 of each
artifact (`EHGEZLY_BACKUP_RETENTION_COUNT`). Compose hosts: schedule the
throwaway-Node-container pair in `deploy/README.md` §C. Windows — run
`scripts\register-backup-task.ps1 -Database <db> -OffHostDirectory <off-host>`
once to create the daily `EhGezlyBackup` task (dedicated account; passphrase
from a secret manager, never `setx`; `Interactive` logon only runs while
logged on — see the script header). Alert if no successful backup in 26
hours (`docs/OBSERVABILITY.md`); wire the unit `OnFailure=` to a real alert.

Use the WAL-aware SQLite tooling (Node >=22.13 supported floor, 24 LTS
recommended; `db-tool.mjs` itself needs >=22.5):

```powershell
# WAL-safe online backup + verification + local retention (default newest 14 managed backups)
powershell -ExecutionPolicy Bypass -File scripts\backup-db.ps1 -Source 'C:\data\ehgezly.db' -BackupDir 'C:\backups\ehgezly'

# Off-host copy with checksum verification and structural verification at the destination
powershell -ExecutionPolicy Bypass -File scripts\backup-offhost.ps1 -Database 'C:\data\ehgezly.db' -OffHostDirectory '\\backup-host\ehgezly'

# Automated disposable restore drill (validates checksum, integrity, FKs, schema, triggers,
# migration history, Round 7A immutability triggers, and appointment-overlap behavior).
# The artifact is encrypted (.db.enc): the passphrase must be in the environment.
$env:EHGEZLY_BACKUP_PASSPHRASE = '<from secret manager>'
powershell -ExecutionPolicy Bypass -File scripts\restore-drill.ps1 -Backup '\\backup-host\ehgezly\ehgezly-<UTC>.db.enc' -ExpectedSha256 '<recorded-sha256>'
```

`scripts/db-tool.mjs` refuses to target live data for restore drills; the drill copies the backup
to a temp directory and cleans it up. Drill minimum: an 8-migration backup
(through Round 7B) can pass the drill probes, but the current app refuses it
as pending Round 8 until migrated — a production restore target should carry
all 16 migrations, and the keys archive from the same run must be restored
with it. The scheduled units above run the encrypted off-host backup daily
and emit SHA-256 lines (journal / `.sha256` sidecars); record the emitted
SHA-256, UTC timestamp, destination and drill result in the operator backup
log. Retention defaults to the newest 14 of each artifact in staging and
off-host; immutable/versioned storage remains operator-controlled, and
pruning must never delete the only copy. Test with a disposable destination
only; the repository does not verify any real external storage service.

For a real restore: stop the service, preserve the failed DB for investigation, verify the backup
hash, restore to a new path, run `restore-drill.ps1`, confirm migration history and operational
records, then atomically switch the configured DB path and start. Never overwrite the only backup
or restore over a running database. Test restores at least quarterly and after storage changes.

## 8. Monitoring, health checks and incident response

- Probe `GET /api/health/live` (liveness — this is what the Docker/compose
  HEALTHCHECK uses, so a DB fault cannot restart-loop the container) and
  `GET /api/health/ready` (DB/schema readiness — alert/stop-traffic signal);
  `GET /api/health` is the combined manual/smoke check. Alert on
  non-200, degraded DB status, restart loops, disk/WAL growth, backup failures or a
  missing daily backup. Full guide: `docs/OBSERVABILITY.md`.
- Notifications are in-app only (no email/SMTP delivery to monitor); watch the
  unread-notification flow and 429 rate-limit audit events instead.
- Preserve proxy access logs with query strings removed; never log Authorization headers,
  cookies, bodies, SignalR `access_token`, pairing codes/tokens, reset tokens, passwords,
  clinical text or patient details.
- Suspected credential exposure: disable/rotate the affected secret, restart, invalidate sessions
  (rotate JWT key if needed), review audit logs, and follow the clinic's privacy incident process.
- SQLite lock/corruption: stop writes and all API instances, preserve a forensic copy, check disk
  health, then use the latest independently verified backup and run a restore drill before switch.

## 9. /display TV kiosk and browser hardening

- Pair `/display` only in the clinic's physical premises; pairing codes are short-lived and
  one-time. Display tokens are long-lived per device and can be revoked from the staff queue UI;
  revoke a device on loss, replacement or staff change and re-pair it.
- Use a dedicated kiosk browser profile with no personal accounts or extensions. Disable browser
  notifications/autofill/password managers/camera/microphone permissions; lock the device with an
  OS kiosk account, auto-login restricted to the display URL, screen-lock policy and physical
  access control. Disable sleep/updates at your own operational risk and schedule maintenance.
- Serve the display over HTTPS only and verify the CSP is active; do not disable certificate
  validation. Keep the display URL free of query tokens in browser bookmarks/history where
  possible (display authentication uses the paired credential/session cookie; avoid typing raw
  credentials).
- After pairing, confirm the live queue updates over SignalR and that revoking the device causes
  `displayAccessRevoked` behavior and denies snapshot access. Clear browser storage before
  reassigning a device.

## 10. Clinical data handling and access controls

- The platform now stores clinical notes (finalized notes are immutable; corrections are
  append-only addenda), care cases, follow-up plans and booked follow-ups. Treat all of it as
  confidential patient data.
- Access is role- and relationship-scoped: doctors see their authorized patients/clinic
  appointments; receptionists see bookings/queue data but not clinical note bodies; patients see
  only their own data; administrators have configured operational views. Audit records contain
  identifiers and status codes only, never note text, follow-up details, tokens or passwords.
- Do not place clinical notes or follow-up content in in-app notifications, display
  snapshots, queue payloads or logs. Notification templates only carry generic titles/bodies;
  password-reset links are never placed in notifications — they are shown once to the
  issuing admin. Synthetic marker scans are part of the release verification.
- Backups contain clinical/PII data; they are AES-256-GCM encrypted before leaving the host — restrict the passphrase, log access and
  follow retention/disposal policy. Clinical, privacy and legal review (including applicable
  health-data regulations, consent, retention and breach notification) is a human prerequisite
  not provided by this repository.
- Staff must use individual accounts; never share PlatformAdmin or doctor credentials. Review
  audit logs and access rights periodically. Remove departed staff by deactivating accounts and
  revoking display devices.

## 11. Human and external pilot prerequisites (not verified here)

Before any real clinic/pilot use, a human owner must supply and verify:

1. Production host(s), OS hardening, firewall, DNS, domain and TLS certificates via a maintained
   reverse proxy.
2. A staffed password-recovery procedure: reception/admin verify the caller's identity
   before issuing a secret one-time reset link from the admin users page and hand it over
   through a trusted channel (there is no email/SMTP to configure).
3. Encrypted, access-controlled off-host backup storage in a separate failure domain
   (destination + `EHGEZLY_BACKUP_PASSPHRASE` supplied by the operator), retention
   policy, the scheduled timer/task enabled, and a named restore operator.
4. Secret manager or protected environment file, JWT key creation/rotation runbook, admin
   identity provisioning and removal of bootstrap secrets.
5. Privacy/legal review for clinical notes and patient data, consent/retention policy, clinic
   authorization and data-processing agreements.
6. Clinic onboarding: real clinics, doctors, receptionists, schedules, cash-only policy
   configuration, patient communications and staff training.
7. Accessibility and Arabic copy review; browser testing in Arabic RTL and English LTR on the
   supported browsers/devices including the `/display` TV.
8. Monitoring/alerting, backup schedule, restore drills and incident response contacts.
9. Real payment integration (explicitly deferred; Stage 1 is cash-only) and external penetration
   testing if required by policy.

Rollback requires a verified pre-change off-host backup, an approved matching application
release, and a stopped service. Restore only to a new path first, prove integrity and expected
schema, then switch. Do not reverse migrations by hand or restore the Development database into
Production.

## 12. Stage 1 local verification record

- Production fail-fast checks, cash-only API/UI gate, admin bootstrap, Data Protection persistence
  across restart and log-redaction tests are covered by
  `backend/EhGezly.Tests/ProductionStage1Tests.cs`. (Historical record: this stage also
  covered loopback SMTP wire tests in `SmtpLoopbackTests.cs`; email/SMTP has since been
  removed by product decision.)
- Backend test harness: 204 cases — 182 passing and 22 blocked in the build
  VM by TCP-loopback restrictions (Kestrel loopback cases), so those 22
  are neither passes nor code failures until re-run where loopback TCP is
  allowed. Frontend vitest: 20 tests. A disposable Production-mode dry run against the
  published Release output, WAL-safe backup, off-host copy and restore drill is executed
  with `scripts/production-dry-run.mjs` on an isolated port/DB (docs are overwritten only
  with `--write-doc`; PowerShell/Playwright sections skip with a clear message where
  unavailable). See `docs/STAGE1_PRODUCTION_DRYRUN.md` for the recorded run results; any
  item not executed there or in the final report is **NOT VERIFIED**.
- No real payment, cloud, domain, Docker daemon, or production deployment is used
  or verified by these checks.
