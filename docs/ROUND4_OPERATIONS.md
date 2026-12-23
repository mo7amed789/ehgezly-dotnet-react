# EhGezly Round 4 Operations — Notifications and Email

> **Historical record — not current operating instructions.** This report describes the
> state, counts, and limits at the time of its round. For current behavior see
> `docs/INDEX.md`, `docs/PRODUCTION_DEPLOYMENT_RUNBOOK.md`, and `README_AR.md`.

## Scope

Round 4 adds durable notification intent and email delivery while keeping booking, payment, refund,
password reset, audit, and SQLite recovery behavior inside the existing database transaction rules.

SQLite remains the validated provider. The Round 4 migration is:

```text
20261219143408_Round4Notifications
```

The complete chain is:

```text
20261219110358_Round3Baseline
20261219112536_Round3AuditLogs
20261219143408_Round4Notifications
```

## Data model

### Existing in-app notifications

`Notifications` remains the user-facing in-app notification center. It is scoped by `UserID` and is
read through the authenticated user's claims. The API never accepts a client-supplied recipient for
read or mark-as-read operations.

### `NotificationOutbox`

The outbox stores delivery intent, not provider state or secrets:

- `EventType`, `Channel`, and `TemplateKey` select controlled behavior.
- `RecipientUserID` identifies the account at dispatch time.
- `Language` is `ar` or `en`.
- `PayloadJson` contains small, typed, sanitized fields.
- `DeduplicationKey` is unique when supplied.
- `Status` is `Pending`, `Processing`, `Sent`, or `DeadLetter`.
- `AvailableAtUtc` schedules delivery and retry.
- `AttemptCount`, `LastAttemptAtUtc`, and lease fields support recovery.
- `LastErrorCode` stores a short classification only.
- `CorrelationId` is optional operational correlation data.

Password reset payloads contain only the user ID, issuance time, and expiry time. Plaintext reset
tokens never enter the outbox, notification table, audit details, or application logs.

### `NotificationPreferences`

Preferences are per user and default to Arabic, enabled reminders, and enabled appointment updates.
Required security messages such as password reset are not disabled by these optional settings.

## State transitions and delivery guarantees

```text
Pending -> Processing -> Sent
Pending -> Processing -> Pending (retryable failure)
Pending -> Processing -> DeadLetter (permanent or exhausted failure)
Pending -> Processing -> Suppressed (optional notification became ineligible)
Processing with expired lease -> Processing (new lease)
```

The worker claims one record inside a short SQLite transaction and releases the transaction before
calling the provider. A lease ID is checked when completing the send, so an expired worker cannot
complete another worker's claim. Provider delivery is at-least-once. Exactly-once external email is
not claimed; a crash after provider acceptance and before local completion can cause a duplicate.

Retry delays are bounded to 1 minute, 5 minutes, 15 minutes, 1 hour, and 6 hours. The default
maximum is six attempts. The final failure state is `DeadLetter` and includes only a sanitized error
code. Optional reminders and appointment update messages that become ineligible after enqueue are
marked `Suppressed`, with no retry loop. Dispatch rechecks appointment status and the relevant user
preference immediately before rendering.

## Configuration

The backup and restore scripts require Node.js **26.x** because they use the built-in `node:sqlite`
online backup API. The verified local runtime is `v26.13.0`. `scripts\db-tool.mjs` exits with a clear
unsupported-runtime message before attempting a database operation when another major version is used.

Email is disabled by default:

```json
"Email": {
  "Enabled": false,
  "Provider": "Disabled",
  "FromAddress": "no-reply@ehgezly.local",
  "FromName": "EhGezly",
  "PublicBaseUrl": "http://localhost:5080",
  "SmtpPort": 587,
  "TimeoutSeconds": 15,
  "BatchSize": 10,
  "PollIntervalSeconds": 10,
  "MaxAttempts": 6,
  "LeaseSeconds": 120
}
```

Supported providers:

- `Disabled`: no delivery worker activity.
- `Capture`: Development-only in-memory capture for isolated verification.
- `Smtp`: SMTP delivery over secure transport.

SMTP host, username, and password can be supplied through external configuration or the environment
variables `EHGEZLY_SMTP_HOST`, `EHGEZLY_SMTP_USERNAME`, and `EHGEZLY_SMTP_PASSWORD`. They must not
be committed to source control. Non-Development startup rejects an enabled non-SMTP provider.

`BackgroundJobs=false` disables both outbox delivery and reminder scheduling. Email provider failure
does not make database-backed booking or payment operations fail after their transaction commits.

Delivery metrics are restricted to PlatformAdmin at `GET /api/admin/notification-delivery` and expose
only counts, ages, timestamps, sanitized error codes, and configuration state. Recipient identities,
message contents, reset data, and provider responses are excluded.

## Password reset delivery

The existing HMAC reset mechanism remains single-use and expires after 30 minutes. A request:

1. Sets `Users.PasswordResetIssuedAtUtc`.
2. Enqueues a password reset intent in the same database save.
3. Returns the generic account-enumeration-safe response.
4. Returns a token only for the existing Development + DemoMode path.

The worker generates the plaintext token only immediately before sending. It checks the account is
active and that the stored issuance timestamp still matches. A newer request supersedes an older
one; delivery of the older intent becomes a terminal `reset_superseded` result. Retrying a delivery
does not extend the reset lifetime. The reset URL uses `Email:PublicBaseUrl`, never the request Host
header.

The frontend opens the reset form from the trusted URL query parameter and keeps the token in the
active form only. It is not sent to analytics or stored in application state beyond that form.

## Business notifications

Existing in-app appointment and financial notifications now enqueue an email intent in the same
business save. This covers booking, payment holds, confirmation, status changes, cash payment,
online payment, rescheduling, hold expiry, and refunds. Existing payment and refund idempotency
checks run before notification creation, so replays do not create duplicate notification intents.

Appointment reminders are generated only for confirmed appointments in the Cairo clinic timezone:

- 24 hours before the appointment.
- 2 hours before the appointment.

The reminder scanner uses a fifteen-minute due window, so stale reminders after a long worker outage
are suppressed. Cancelled, pending, rescheduled, completed, past, and expired-hold appointments do
not qualify. Rescheduling creates a new appointment occurrence and therefore a new deduplication
key; the old occurrence is excluded.

Email content contains only a booking reference, date/time, status, amount where applicable, and a
trusted application link. Medical notes, diagnoses, payment credentials, internal comments, and raw
provider responses are excluded.

## API operations

Authenticated users can call:

```text
GET  /api/notifications
GET  /api/notifications/unread-count
POST /api/notifications/{id}/read
POST /api/notifications/read-all
GET  /api/notifications/preferences
PUT  /api/notifications/preferences
```

All reads and writes are scoped to the authenticated claims-derived user ID. Mark-as-read operations
are idempotent. Outbox records, leases, provider errors, and retry metadata are never returned to
portal users.

## Backup, migration, and restore

Before a Round 4 schema change:

```powershell
powershell -ExecutionPolicy Bypass -File scripts\backup-db.ps1 -Label pre-round4
```

Apply the migration to an existing database with the API stopped:

```powershell
powershell -ExecutionPolicy Bypass -File scripts\migrate-db.ps1
```

The migration script creates a protected verified `pre-upgrade` backup before EF Core runs. Validate
a Round 4 backup in a disposable directory:

```powershell
powershell -ExecutionPolicy Bypass -File scripts\test-restore.ps1 `
  -Backup backups\ehgezly-YYYYMMDD-HHmmss.db
```

Round 4 schema verification includes `NotificationOutbox`, `NotificationPreferences`, their required
indexes, the audit table, and the existing appointment overlap triggers. Fresh databases apply all
three migrations without seeding. Existing Round 3 databases preserve application rows and apply
only the Round 4 migration.

## Recovery and duplicate prevention

Restoring an older database can resurrect pending outbox rows or remove records that a newer worker
already sent. After restoring:

1. Stop the API and all notification workers.
2. Verify the restored copy and preserve the original failed database.
3. Keep email disabled while reviewing the restored outbox.
4. Inspect `Pending`, `Processing`, and recently `Sent` rows against the recovery point time.
5. Suppress obsolete reminders and reset intents before enabling delivery.
6. Start the API with the intended provider only after review.
7. Check health and worker logs for sanitized status.

Do not assume an outbox restore can prove what an external provider accepted. Provider message IDs
and idempotency support should be added by a future provider-specific integration if available.

## Local verification

Use `Email:Provider=Capture` and `Email:Enabled=true` only in an isolated Development process. The
capture sender stores messages in memory and never contacts an external recipient. Automated tests
must use the capture sender or a fake sender. No real SMTP credentials or test recipient data belong
in the repository.

Useful checks:

```powershell
dotnet build backend\EhGezly.Api\EhGezly.Api.csproj --no-restore
dotnet test backend\EhGezly.Tests\EhGezly.Tests.csproj --no-restore
cd frontend
npm run build
```

Review `backups\backup.log`, `backups\migration.log`, and API logs. Logs must contain only status,
error codes, and operational identifiers. Never log reset tokens, email bodies, provider credentials,
or raw SMTP responses.

## Retention

## Round 4.1 stabilization checkpoint

Email remains disabled in the normal Development configuration. Enabled SMTP now requires
`DemoMode=false` and an explicit `Email:ActivationUtc` after backlog review. This is an activation
boundary, not a retention policy: older Pending and abandoned Processing rows remain stored and are
not claimed. Changing AvailableAtUtc does **not** approve an older row. After reviewing recipients,
financial duplicate-delivery risk and recovery history, an operator may deliberately move the boundary
earlier. Do not relabel CreatedAtUtc or silently delete historical financial intents to bypass review.
Never connect a demo database to a real provider.

Reminder payloads now include the appointment UTC occurrence and offset. Dispatch rechecks the
occurrence, confirmed status, recipient ownership, preferences and the half-open delivery window
`[due, due + 15 minutes)`. Legacy reminders without occurrence metadata are suppressed. Ambiguous
and nonexistent Cairo local times are skipped by the scheduler; they require schedule correction.

Password-reset timestamps preserve their exact ticks. SQLite's Unspecified DateTime kind is treated
as UTC for these UTC columns; no millisecond truncation is needed. Delivery completion uses a
database-side lease predicate, and active sends renew their leases. Cancellation releases work to
Pending. The disposable reliability and real Kestrel host suites cover retries, stale workers,
restart recovery, reset capture, ownership, preferences, and operational metrics.

Notification history supports optional `pageSize` (1–100) and `beforeId` (positive exclusive cursor).
The response remains an array. Real Kestrel HTTP integration is covered by the Round 4.1 test suite;
browser automation and external SMTP remain outside this run.

Outbox retention and dead-letter review are operational policies. Sent and dead-letter records should
be retained long enough for audit and support needs, then removed only by a controlled maintenance
operation with a protected backup. No automatic deletion job is enabled by Round 4.
