# EhGezly Round 4.1 — Final Verification Report

> **Historical record — not current operating instructions.** This report describes the
> state, counts, and limits at the time of its round. For current behavior see
> `docs/INDEX.md`, `docs/PRODUCTION_DEPLOYMENT_RUNBOOK.md`, and `README_AR.md`.

**Date:** 19 December 2026  
**Application:** EhGezly (احجزلي) V2.1  
**Scope:** Round 4.1 — Notification reliability and integration verification  
**Validated provider:** SQLite  
**Environment:** Development, `DemoMode=true`  
**API:** `http://localhost:5080`

## Executive summary

Round 4 is implemented on top of the accepted Round 3 baseline. The existing in-app `Notifications`
model remains the notification center. A new transactional email outbox, lease-based delivery worker,
provider abstraction, secure password reset delivery, appointment reminders, preferences, and read
ownership APIs were added.

Round 4.1 verification is complete for disposable SQLite and local capture scope. The final backend
run reports **74 passed, 0 failed, 0 skipped**, including 13 disposable reliability tests and 3 real
Kestrel host integration tests. External SMTP, browser automation, SQL Server, and production
multi-instance deployment remain outside this verification.

Email delivery is deliberately disabled in the normal Development configuration:

```text
Email:Enabled=false
Email:Provider=Disabled
```

The implementation includes an in-memory Development capture provider and an SMTP provider, but no
real provider credentials were configured and no external email was sent during verification.

## Task A — Transactional outbox

### Schema and migration

Added EF Core migration:

```text
20261219143408_Round4Notifications
```

It adds:

- `NotificationOutbox`
- `NotificationPreferences`
- `Users.PasswordResetIssuedAtUtc`
- Deduplication, lease, recipient, and pending-work indexes

Outbox payloads are controlled JSON with a 4,000-character limit. Password reset rows contain only
the account reference, issuance timestamp, and expiry metadata. Plaintext reset tokens are excluded.

### State machine

```text
Pending -> Processing -> Sent
Pending -> Processing -> Pending retry
Pending -> Processing -> DeadLetter
Expired Processing lease -> Processing with a new lease
```

Claims are made inside a short database transaction. External delivery runs after that transaction
ends. Lease IDs are checked before completion so stale workers cannot finalize another worker's claim.
Retry delays are 1 minute, 5 minutes, 15 minutes, 1 hour, and 6 hours, with a configurable maximum
attempt count.

### Transaction consistency and deduplication

The existing `Mapping.Notify` helper now writes the in-app notification and email intent through the
same `DbContext` save. Rollback removes both. Payment and refund paths already return before creating
a new notification on idempotent replay, and explicit outbox deduplication keys are unique.

Measured tests cover:

- In-app notification plus outbox enqueue.
- Transaction rollback removing both records.
- Duplicate deduplication key suppression.
- Password reset token exclusion from payload data.

Appointment and financial notifications now produce email intents for booking, holds, confirmation,
status updates, cash and online payments, rescheduling, hold expiry, and refunds.

### Worker

`NotificationDeliveryService` is a `BackgroundService` that supports batch size, polling interval,
lease duration, maximum attempts, cancellation, retry classification, and dead-lettering. It does not
run when `BackgroundJobs=false` or `Email:Enabled=false`. Provider exceptions are caught and sanitized
so they do not terminate the host.

Automated tests cover enqueue, rendering, provider failures, retry timing, lease races, cancellation,
and restart recovery. Disposable tests use capture or deterministic senders and never contact an
external mailbox. Real Kestrel hosts also exercise the hosted worker lifecycle.

## Task B — Email delivery

### Providers

Implemented `IEmailSender` with:

- `DisabledEmailSender`.
- Development-only `CaptureEmailSender` backed by an in-memory store.
- SMTP sender using secure transport, UTF-8, and plain-text plus HTML alternate views.

SMTP configuration uses external configuration or `EHGEZLY_SMTP_HOST`,
`EHGEZLY_SMTP_USERNAME`, and `EHGEZLY_SMTP_PASSWORD`. Non-Development startup rejects an enabled
non-SMTP provider and rejects enabled SMTP without external credentials.

No credentials were added to the repository. No real external delivery was performed.

### Templates

Templates support Arabic and English, RTL/LTR direction, UTF-8, HTML escaping, plain-text bodies, and
a trusted `Email:PublicBaseUrl`. Reset links never use the request Host header. Subjects and payloads
avoid medical notes, diagnoses, payment credentials, and internal free text.

Measured test coverage includes HTML escaping and plain-text alternative generation.

## Task C — Password reset email

The existing HMAC reset flow remains single-use and 30-minute expiry based. Round 4 adds:

1. `PasswordResetIssuedAtUtc` issuance tracking.
2. Transactional reset outbox enqueue.
3. Exact issuance-time token binding.
4. Supersession of older reset requests.
5. Worker-time token generation immediately before delivery.
6. No plaintext token in outbox, audit metadata, or logs.
7. Reset link handling in the React application.

A newer request invalidates the older delivery intent. Retries do not extend the original expiry.
Development + DemoMode still shows a token for local verification; normal email delivery does not
return a token in the HTTP response.

The existing reset regression and new outbox sanitization test pass. No real email was sent.

## Task D — Business notifications and reminders

### Supported events

Email intents are generated with existing in-app notifications for:

- Appointment booking and confirmation.
- Pending online-payment holds.
- Appointment status changes.
- Appointment rescheduling.
- Cash and online payment success.
- Partial and full refunds.
- Payment hold expiry.

Payment and refund replay behavior remains protected by the existing idempotency paths.

### Reminders

`AppointmentReminderService` schedules 24-hour and 2-hour intents for confirmed appointments using
the `Africa/Cairo` clinic timezone. It excludes pending, cancelled, rescheduled, completed, past,
and expired-hold appointments. A fifteen-minute due window prevents stale sends after a prolonged
worker outage. Reminder deduplication keys are based on appointment occurrence and reminder offset.

The reminder service is implemented and disabled with the normal `Email:Enabled=false` configuration.
Dispatch-time eligibility and suppression are covered with disposable tests; no real email provider
was used.

## Task E — Notification center

The existing bilingual notification page remains in place with unread badge and mark-all-read.
Round 4 adds:

```text
GET  /api/notifications
GET  /api/notifications/unread-count
POST /api/notifications/{id}/read
POST /api/notifications/read-all
```

Every operation derives the recipient from authenticated claims. A user cannot retrieve or mark
another user's notification through these routes. Mark-as-read is idempotent.

The frontend now marks individual notifications read and keeps Arabic/English RTL/LTR behavior. Reset
links open the existing bilingual reset form from the trusted URL query parameter.

## Task F — Preferences and operations

Added per-user preferences with defaults:

```text
PreferredLanguage: ar
EmailRemindersEnabled: true
EmailUpdatesEnabled: true
```

API:

```text
GET /api/notifications/preferences
PUT /api/notifications/preferences
```

The profile dialog includes a bilingual preference form for language, reminder emails, and appointment
update emails. Required password reset delivery is not disabled by these optional settings.

Operational documentation is in:

[ROUND4_OPERATIONS.md](docs/ROUND4_OPERATIONS.md)

It documents configuration, retry behavior, leases, recovery, reset security, timezone policy,
retention, and restored-outbox review.

## Round 4.1 reliability and HTTP verification

The final run used disposable file-backed SQLite databases, the real EF migrations, the real
`NotificationDeliveryService`, deterministic senders, controlled clocks, and real Kestrel hosts on
private loopback ports. It covered:

- successful capture delivery, disabled mode, retry backoff, permanent failure, max attempts, and
  dead lettering;
- concurrent claims, expired leases, stale completion rejection, lease renewal, cancellation release,
  blocked provider/database independence, and restart recovery;
- password-reset HTTP delivery, trusted reset URL generation, token absence from persisted records,
  password change, and single-use rejection;
- reminder suppression, activation-boundary backlog protection, ownership, cursor pagination,
  preference validation, and admin-only delivery metrics.

No reset token was written to test logs. No real or local SMTP server was used.

## Migration and recovery

The live migration history is:

```text
20261219110358_Round3Baseline
20261219112536_Round3AuditLogs
20261219143408_Round4Notifications
```

The live schema verifier reports:

```text
Integrity: ok
Foreign-key violations: 0
Missing tables: 0
Missing indexes: 0
Missing overlap triggers: 0
```

Round 4 was applied through `scripts\migrate-db.ps1`, which created a protected pre-upgrade backup.

Latest verified Round 4.1 backup:

```text
backups\round41-final-20261219-223050.db
SHA-256: 5c12a4e25bb9a2f7952801bef62002d05c0ed73d8e9db0b05e5d02a5574fbb60
Size: 425984 bytes
```

Disposable restore passed:

- SHA-256 verification.
- SQLite integrity.
- Zero FK violations.
- Round 4 tables and indexes.
- Existing appointment overlap triggers.
- Disposable write.
- Overlap rejection with `appointment_overlap`.
- Temporary directory cleanup.

The final restored copy contains one intentionally created pending password-reset outbox row and one
notification-preferences row from Development verification. The reset row contains only issuance and
expiry metadata, not the token. The live preference GET, preference PUT, notification list, and
mark-one-read checks all returned successfully.

## Regression

| Check | Result |
|---|---|
| Backend build | Passed, 0 warnings, 0 errors |
| Backend tests | **74 passed, 0 failed, 0 skipped** |
| Existing Round 3 tests | Preserved and passing within the 74 total |
| Round 4.1 reliability tests | 13 passed |
| Round 4.1 real-host HTTP tests | 3 passed |
| Frontend TypeScript/Vite build | Passed |
| Arabic translation keys | 327 |
| English translation keys | 327 |
| Translation parity | Passed |
| Live health | `status=ok`, `db=ok` |
| Health timestamps | `utc` and `lastSessionSyncUtc` present |
| Audit access anonymous | 401 |
| Audit access Patient | 403 |
| Audit access Doctor | 403 |
| Audit access Receptionist | 403 |
| Audit access PlatformAdmin | 200 |
| Node runtime | v26.13.0 |
| API PID | 16252 |
| API URL | `http://localhost:5080` |
| API stderr | Empty during final startup |

The checkout did not contain `api-smoke.mjs` or `api-smoke-v21.mjs`, so those scripts were not rerun
in this Round 4 session. The accepted Round 3 supplied results remain the baseline for those checks.

## Current development state

The normal Development configuration is restored and the API is running. Email remains disabled,
`DemoMode` remains enabled, and the verified SQLite database is migrated through Round 4.

The Development database contains data from earlier smoke verification plus the Round 4 reset request.
No smoke data was removed.

## Remaining limitations

1. **External delivery:** SMTP credentials and a real provider were not configured. External delivery,
   provider-specific behavior and provider idempotency remain unverified.
2. **Worker deployment:** Disposable concurrent-worker, stale-lease, and restart tests passed. A
   production multi-instance crash test remains outside this run.
3. **At-least-once delivery:** The system does not claim exactly-once external email. A crash after
   provider acceptance and before local completion can result in a duplicate.
4. **SMTP transport:** Capture and deterministic sender delivery passed; no live API process was
   switched to an external SMTP provider.
5. **SQL Server:** Round 4 remains validated only for SQLite and does not create a SQL Server baseline.
6. **Background jobs:** Delivery and reminders are in-process and require a distributed coordination
   strategy for a multi-instance deployment.
7. **Backups:** Backups remain local files; production needs scheduled off-host and protected archival
   storage.
8. **Production readiness:** Development secrets, demo accounts, simulated payments, local SQLite,
   and local in-process workers still require deployment-specific production work.

## Final status

Round 4.1 reliability and local HTTP integration verification is complete for the SQLite Development
application. The transactional intent path, secure reset design, email abstraction, notification
center ownership, preferences, reminder scheduling, migration, backup, restore, build, test, and
localization checks passed. External email delivery and production multi-instance behavior remain
unverified and are not described as production-ready.
