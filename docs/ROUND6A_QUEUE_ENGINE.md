# Round 6A — Persistent Clinic Queue Engine

> **Historical record — not current operating instructions.** This report describes the
> state, counts, and limits at the time of its round. For current behavior see
> `docs/INDEX.md`, `docs/PRODUCTION_DEPLOYMENT_RUNBOOK.md`, and `README_AR.md`.

## Scope and status

Round 6A adds a persistent queue engine backed by the existing SQLite database. Appointment status remains the source of truth for the booking/consultation lifecycle; queue entries are the source of truth for ticket assignment and queue operations. The existing simulated EGP payment model is unchanged. This stage does not add SignalR, wait-time estimates, staff queue dashboards, or a waiting-room display. Clients must refresh/read the API; no real-time synchronization is claimed.

## Existing workflow mapping

| Existing appointment state | Queue state / operation | Result |
|---|---|---|
| `Confirmed` | Receptionist checks in | One ticket is issued; appointment becomes `CheckedIn`; queue entry becomes `Waiting`. Only same-day Cairo appointments are eligible. |
| `CheckedIn` | Staff `call-next` | Deterministic eligible entry is marked `Called`; appointment remains `CheckedIn`. Repeating call-next returns the already-called entry. |
| `CheckedIn` | Doctor starts the called visit | Queue becomes `InConsultation`; appointment becomes `InConsultation`. Only one active consultation per doctor is permitted across sessions. |
| `InConsultation` | Doctor completes | Queue and appointment become `Completed` together. |
| `Waiting`/`Called`/`Skipped` | Receptionist cancellation or queue no-show | Queue terminal state and appointment terminal status are recorded together where applicable. |
| `Called` | Receptionist skips; `Skipped` | Receptionist can return the same ticket to `Waiting`; ticket number is never replaced. |

Check-in rejects non-confirmed and non-today appointments, expired holds, and appointments with pending payment attempts. A captured deposit or cash-settled balance does not block check-in. Scheduled appointment date/time and legacy `Appointment.QueueNumber` are not rewritten.

## Persistence and consistency

The additive migration `20261221200522_Round6AClinicQueues` creates `SessionQueues` and `QueueEntries`; it does not alter financial rows or existing overlap triggers. One queue is allowed per active doctor session. Unique constraints enforce one ticket per appointment and no duplicate ticket numbers within a queue. A filtered unique index prevents a doctor from having more than one `Called` entry or more than one `InConsultation` entry across concurrent sessions. Lifecycle methods persist status, status history, notifications, and audit rows in the same database transaction where applicable. Stable tickets are monotonically allocated and never reused.

Queue order is appointment time, then successful check-in time, then ticket number. `patientsAhead` counts currently waiting entries ahead in that order; it is not computed by subtracting ticket numbers. The patient endpoint returns only the caller-owned appointment's ticket/state, queue state, current ticket number, and count ahead. Staff endpoints are scoped to admin, assigned receptionist clinics, or the signed-in doctor's sessions.

## API surface

- `GET /api/queues/sessions/{sessionId}` — staff queue snapshot.
- `POST /api/queues/sessions/{sessionId}/open|pause|resume|close` — queue controls.
- `POST /api/queues/sessions/{sessionId}/call-next` — atomically call the next eligible entry.
- `POST /api/queues/entries/{entryId}/recall|start|complete|skip|return|no-show` — entry lifecycle actions.
- `POST /api/appointments/{id}/status` with `CheckedIn` — existing receptionist check-in path, now issuing the persistent queue ticket.
- `GET /api/queues/appointments/{appointmentId}` — privacy-safe patient-owned status.

Role policy: receptionists/admins operate queue controls and administrative skip/return/no-show; doctors can call, recall, start, and complete only within their scope; patients can read only their own status. The endpoints do not expose clinical or financial data. Existing doctor appointment controls remain wired: “start visit” calls the deterministic next ticket only when the selected appointment is next, and “complete” updates the queue and appointment together. Starting a non-next patient is rejected without changing queue state.

## Verification

Automated coverage is in `backend/EhGezly.Tests/Round6AQueueTests.cs`: lifecycle and appointment mapping, duplicate idempotency, payment/check-in eligibility, no ticket reuse, pause/resume/close, privacy and scope, appointment-aware ordering, controlled timestamps, audit-failure rollback, restart persistence, and three eight-way file-backed duplicate check-in races. All tests use migrated disposable databases.

The mutating HTTP smoke suite is `scripts/api-smoke-queue.mjs`. It refuses non-local URLs, requires port `5082`, an explicit `--allow-disposable-writes` flag, a database path containing `round6a`, and a confirmed appointment scheduled for Cairo today. It issues check-in twice and verifies the ticket stays stable. It deliberately leaves the appointment checked in and does not call or complete anyone. Run only against an isolated copied database/API, never the Development database.

Example isolated host setup (PowerShell; choose a disposable database and do not point this at `ehgezly.db`):

```powershell
$env:ASPNETCORE_ENVIRONMENT = 'Development'
$env:ConnectionStrings__Default = 'Data Source=C:\path\to\round6a-disposable.db'
$env:ASPNETCORE_URLS = 'http://localhost:5082'
dotnet run --project backend\EhGezly.Api\EhGezly.Api.csproj --no-build
```

```powershell
node scripts\api-smoke-queue.mjs http://localhost:5082 C:\path\to\round6a-disposable.db <confirmed-today-appointment-id> --allow-disposable-writes
```

The current queue smoke does not claim to cover HTTP call/consultation completion; those transitions are covered by the service-level file-backed lifecycle tests. SignalR and cross-client push remain Round 6B.

## Operational safeguards and limitations

- Before schema migration, preserve the verified pre-change backup and capture the live checked-in/in-consultation count. The recorded pre-Round-6A backup is `backups\pre-round6a-20261221.db` (SHA-256 `09e01e2c3e55f7437d449e7de1e26dc234fd633f3d986614b87f9298d01544a4`); at capture, checked-in and in-consultation counts were both zero.
- The Development database now has the Round 6A migration applied. Post-migration backup: `backups\post-round6a-20261221.db` (SHA-256 `f4b1fceccceec1f585f370ea615df878cd4bb8f778cb5dcdbdfbbc555247450f`). `db-tool.mjs verify` and `restore-test` both passed with SQLite integrity `ok`, zero FK violations, all required tables/indexes/triggers present, and historical payment/audit/notification row counts preserved.
- Keep Development configuration and the simulated payment gateway. No real payment or email provider is enabled by this work.
- The engine persists queue state, but this stage has no push channel. Consumers must poll or refresh; realtime delivery belongs to Round 6B.
- Patient ahead-count reflects the entries currently waiting. It is not a duration estimate and should not be presented as a promised waiting time.
- The old `QueueNumber` remains booking metadata for compatibility and is separate from the stable check-in ticket.
