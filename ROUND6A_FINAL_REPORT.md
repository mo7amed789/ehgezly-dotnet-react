# Round 6A Final Report — Persistent Clinic Queue Engine

> **Historical record — not current operating instructions.** This report describes the
> state, counts, and limits at the time of its round. For current behavior see
> `docs/INDEX.md`, `docs/PRODUCTION_DEPLOYMENT_RUNBOOK.md`, and `README_AR.md`.

**Outcome:** Round 6A is implemented and migrated to the Development SQLite database. Appointment lifecycle remains authoritative; persistent queue tickets are issued at check-in. Round 6B realtime delivery and later waiting-time/dashboard/display stages were not started.

## Requested 24-category completion matrix

1. **Existing workflow inspection — Complete.** Confirmed booking, walk-in/session, current status transition, payment eligibility, authorization, audit, notification, and existing staff UI behavior before integration.
2. **Pre-change safety — Complete.** Verified `backups\pre-round6a-20261221.db` with SHA-256 `09e01e2c3e55f7437d449e7de1e26dc234fd633f3d986614b87f9298d01544a4`; checked-in and in-consultation appointment counts were both zero at capture.
3. **Additive migration — Complete.** Added `20261221200522_Round6AClinicQueues`; it creates queue tables/indexes only and preserves existing appointment, payment, notification, audit, and overlap-trigger schema.
4. **Persistent queue lifecycle — Complete.** Session queue states are `NotStarted`, `Open`, `Paused`, and `Closed`, with persisted transitions and timestamps.
5. **Persistent entry lifecycle — Complete.** Entries persist `Waiting`, `Called`, `InConsultation`, `Completed`, `Skipped`, `NoShow`, and `Cancelled`, with lifecycle timestamps, recall count, and version.
6. **Stable ticket numbers — Complete.** Tickets are monotonically allocated per session, are not derived from legacy `Appointment.QueueNumber`, and are not reused after terminal transitions.
7. **One queue per session — Complete.** Unique session index prevents duplicate session queues.
8. **One active ticket per appointment — Complete.** Unique appointment index plus idempotent check-in returns the original ticket.
9. **One active consultation per doctor — Complete.** Filtered unique doctor/status index plus transactional service checks enforce one called entry and one in-consultation entry per doctor across sessions.
10. **Appointment mapping — Complete.** Check-in sets `CheckedIn`; the existing doctor start control calls only the deterministic next ticket and sets `InConsultation`; completion sets `Completed`. Status history and existing audit/notification patterns are retained.
11. **Check-in eligibility — Complete.** Requires confirmed appointment on current Cairo day; rejects expired hold and pending payment. It does not modify the scheduled date/time.
12. **Round 5A payment compatibility — Complete.** Simulated EGP payment architecture is unchanged; paid deposits and cash remain compatible, while a pending attempt blocks check-in.
13. **Deterministic ordering — Complete.** Queue order is scheduled appointment time, check-in time, then ticket number.
14. **Patients-ahead calculation — Complete.** Counts eligible waiting entries in deterministic order, not numerical ticket subtraction.
15. **Role authorization — Complete.** Staff actions are restricted to admin, assigned clinic receptionist, or the signed-in doctor; action-level restrictions distinguish receptionist and doctor operations.
16. **Patient privacy — Complete.** Patient status endpoint requires ownership and returns only own ticket/state, queue state, current ticket, and patients ahead.
17. **Audit integration — Complete.** Queue open/pause/resume/close, ticket issue, call/recall/skip/return/no-show, and consultation start/completion have stable audit actions.
18. **Notification integration — Complete.** Check-in and call-next enqueue existing in-app notification flow within the transaction; no external email delivery was enabled.
19. **Cancellation consistency — Complete.** Existing receptionist cancellation updates an unresolved queue entry to `Cancelled` within the same transaction as appointment status/history/notification/audit changes.
20. **API surface — Complete.** Added scoped queue snapshot, controls, call-next, entry transitions, and patient-owned status routes; existing appointment check-in route issues tickets.
21. **Failure/idempotency testing — Complete.** Tests cover repeated check-in, repeated call-next, invalid transitions, pending-payment eligibility, terminal transitions, queue close guard, a controlled clock, and an injected audit insert failure proving check-in rolls back atomically.
22. **File-backed concurrency/restart testing — Complete.** Added three eight-way duplicate check-in races with independent SQLite contexts, appointment-aware order despite ticket order, and persistence across context restart. No real production load claim is made.
23. **Migration/backup/restore verification — Complete.** Development migration applied. Post-migration backup `backups\post-round6a-20261221.db` SHA-256 `f4b1fceccceec1f585f370ea615df878cd4bb8f778cb5dcdbdfbbc555247450f`; `verify` and isolated `restore-test` passed, including integrity, FK, required object, historical row, and overlap-trigger checks. Development health returned `{ status: ok, db: ok }`.
24. **UI, i18n, and staged boundaries — Complete with explicit deferrals.** No queue dashboard or waiting-room UI was added; existing frontend remains buildable. No new UI strings means no translation catalog changes. HTTP smoke suite is added but was not run because it requires a disposable port-5082 API/database and a confirmed appointment for Cairo today. No SignalR, wait-time estimate, real payment, or real-time synchronization claim.

## Verification results

- Backend: **132 passed, 0 failed** (includes 10 Round 6A queue tests).
- Frontend: `npm run build` succeeded.
- i18n parity: **336/336** Arabic/English keys.
- Smoke script syntax: `node --check scripts\api-smoke-queue.mjs` succeeded.
- Database: migration history contains Round 3 baseline, audit, Round 4 notifications, Round 5A payment architecture, and Round 6A queue migration; `integrity_check=ok`; 0 FK violations; both appointment overlap triggers present.
- Backup restore: verified on a disposable temporary restore copy; backup hash matched exactly.
- Existing data counts remained unchanged through migration: 33 appointments, 33 payments, 14 refunds, 92 audit logs, and 68 notifications. New queue tables each contain 0 rows in Development.
- Build warning: NuGet vulnerability metadata lookup at `api.nuget.org` was unavailable (`NU1900`); compilation/tests succeeded independently.

## Operational boundaries

The HTTP queue smoke script is intentionally write-guarded and limited to a local API on port 5082 and a DB path containing `round6a`. Do not point it at the Development DB. Queue state is persisted but clients must refresh/poll until Round 6B; patients-ahead is a count, not an ETA. The existing simulated payment provider remains in use; external payments and email remain disabled.
