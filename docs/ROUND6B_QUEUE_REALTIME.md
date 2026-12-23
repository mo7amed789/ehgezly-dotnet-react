# Round 6B — SignalR Queue Synchronization

> **Historical record — not current operating instructions.** This report describes the
> state, counts, and limits at the time of its round. For current behavior see
> `docs/INDEX.md`, `docs/PRODUCTION_DEPLOYMENT_RUNBOOK.md`, and `README_AR.md`.

## Scope and status

Round 6B adds authenticated, privacy-safe SignalR notifications for queue changes. The Round 6A database remains the source of truth: the hub only distributes versioned snapshots after a successful commit, and clients reconcile through the REST queue endpoints on reconnect or version gaps. Round 6B does **not** add wait-time estimates, full queue dashboards, or a waiting-room display; those remain Round 6C/6D.

## Hub and authentication

- Endpoint: `/hubs/queue` (`QueueHub`, `[Authorize]`).
- Authentication: the existing JWT bearer token. Browsers cannot set an `Authorization` header on WebSocket/SSE handshakes, so `JwtBearerEvents.OnMessageReceived` accepts `access_token` from the query string **only** for requests whose path starts with `/hubs/queue`. The frontend passes the token via SignalR's `accessTokenFactory`.
- Active-account revalidation: `OnConnectedAsync` re-checks `Users.IsActive` and aborts for inactive/unknown accounts. Every hub invocation (`SubscribeSession`, `SubscribeAppointment`) revalidates the active flag and aborts the connection if the user was deactivated after connecting.
- Hub errors are sanitized (`queue_subscription_forbidden`, `queue_not_found`, `account_inactive`); detailed errors are disabled (`EnableDetailedErrors = false`), and the SignalR client logging level is `None` so tokens and payloads are never logged.

## Groups and authorization

Groups are explicit and separate for staff and patients:

| Group | Member | Authorization rule |
|---|---|---|
| `queue:staff:{sessionId}` | Doctor, Receptionist, PlatformAdmin | `SubscribeSession(sessionId)` requires a staff role, and the session must exist. Doctor: owns the session's doctor. Receptionist: assigned to the session's clinic (`ClinicReceptionists`). PlatformAdmin: any session. |
| `queue:patient:{appointmentId}` | Patient | `SubscribeAppointment(appointmentId)` requires the `Patient` role and `Appointments.Patient.OwnerUserID == current user`. Staff cannot join patient groups. |

`UnsubscribeSession` / `UnsubscribeAppointment` remove the connection from the group. Patients may subscribe before check-in and receive the check-in update; the acknowledgement then reports `checkedIn: false, status: "NotCheckedIn"`. Staff subscription creates the queue row via the same `QueueService.GetOrCreateAsync` rules as REST.

## Events and payloads

Distinct events prevent staff and patient shapes from being mixed:

- `staffQueueUpdated` — sent to `queue:staff:{sessionId}`:
  `{ sessionId, queueVersion, status, nextTicketNumber, currentTicketNumber, waitingCount, generatedAtUtc, entries: [{ id, ticketNumber, status, appointmentId, joinedAtUtc }] }`
- `patientQueueUpdated` — sent to each `queue:patient:{appointmentId}`:
  `{ appointmentId, ticketNumber, status, queueStatus, queueVersion, currentTicketNumber, patientsAhead, updatedAtUtc }`

Neither payload contains patient names, phones, emails, visit reasons, notes, payments, or other patients' rows. The patient payload contains only the owning appointment's ticket/state and the number of currently waiting entries ahead (not a duration estimate). Subscribe acknowledgements return the same privacy-safe shapes and act as authoritative snapshots.

## Post-commit broadcast and failure isolation

- `QueueService` accepts an optional `IQueueUpdatePublisher`. It calls `PublishAfterCommit(sessionId)` **after** `tx.CommitAsync()` for check-in, queue state changes, call-next, and entry transitions (recall/start/complete/skip/return/no-show). Idempotent replay paths that mutate nothing do not publish, and rolled-back or rejected operations never publish.
- `PublishAfterCommit` is best-effort and catches any transport exception, so a broken realtime layer can never fail a committed database/HTTP operation.
- `QueueUpdatePublisher` is an in-process bounded channel (`Capacity = 2048`, `DropOldest`) with non-blocking `TryWrite`. It is a singleton behind `IQueueUpdatePublisher`.
- `QueueRealtimeDispatcher` (hosted background service) drains the channel outside the request/transaction path, opens a fresh DI scope, reads an `AsNoTracking` snapshot from the database, and sends with a 5-second per-group timeout. A slow/failed group is logged with a sanitized warning (session id + exception type only) and does not block other groups or the loop.
- `QueuesController` and `AppointmentsController` inject the optional publisher and pass it to `QueueService`. `QueuesController` snapshots now also include `queueVersion` alongside `version`.

## Versioning, reconnect, and frontend client

- Every queue row has a monotonically increasing `Version` (incremented in the same transaction as each mutation). Broadcasts and REST queue snapshots include it as `queueVersion`; `GET /api/queues/sessions/{sessionId}` also keeps the existing `version` field.
- Frontend: `frontend/src/queueRealtime.ts` exports a singleton reference-counted connection manager plus `useQueueRealtime`. Multiple mounted views share one connection; group subscriptions are reference-counted and unsubscribed on unmount; the connection stops when the last view unmounts. Automatic reconnect uses exponential backoff (max 5 retries).
- `decideQueueVersion` implements the client rule: duplicate/stale versions are ignored; `current + 1` is applied; any larger jump is a gap that triggers `onResync` (REST refresh) and adopts the newest seen version to avoid resync loops. `onResync` may return the REST snapshot's `queueVersion` to adopt it.
- On reconnect, the manager clears its subscription markers, re-invokes `SubscribeSession`/`SubscribeAppointment` (the ack is the authoritative snapshot), and notifies views to reconcile via REST. The existing 20-second poll on the staff queue page remains as a fallback.
- The staff `QueuePage` in `App.tsx` now subscribes to the sessions visible in the list and refreshes immediately on `staffQueueUpdated`/resync. The hook also supports patient appointment subscriptions for the upcoming Track My Turn UI. Vite dev proxy forwards `/hubs` with WebSockets enabled.

## Single-instance limitation

Round 6B uses no Redis, message broker, or SignalR backplane. The publisher channel, dispatcher, and hub groups live in one API process. If multiple API instances run behind a load balancer, a mutation handled by instance A will not push to clients connected to instance B. The database remains authoritative, so clients on other instances converge through reconnect/REST refresh (and the polling fallback). Multi-instance scale-out would require a backplane and is out of scope.

## Verification

Automated coverage is in `backend/EhGezly.Tests/Round6BQueueRealtimeTests.cs` (real Kestrel + real SQLite migrations, `Microsoft.AspNetCore.SignalR.Client` 10.0.16):

1. `ActualKestrel_StaffAndPatientUpdatesAreAuthorizedVersionedAndPrivate` — staff + patient connections, check-in/call-next/start/complete broadcasts with strictly increasing `queueVersion`, exact patient payload keys, PII/other-patient absence, and DB version/status agreement.
2. `ActualKestrel_SubscriptionsEnforceRoleClinicOwnershipAndActiveAccount` — anonymous connect rejected; patient cannot join staff session or another patient's appointment; staff cannot join patient group; other doctor forbidden; clinic-2 receptionist forbidden; assigned receptionist and admin allowed; deactivated user is rejected and disconnected.
3. `Service_PublishesOnlyAfterCommit_AndIsolatesPublisherFailures` — a separate DB connection sees committed rows when `Publish` runs; failed check-in and invalid transition do not publish; throwing publisher does not fail the committed operation.
4. `ActualKestrel_FailedOperationsDoNotBroadcast_AndPublisherFailureNeverBreaksHttp` — HTTP check-in commits despite a throwing publisher; rejected transition returns 409, not a transport error.
5. `ActualKestrel_ReconnectReconcilesAuthoritativeSnapshot_AndInvalidOperationsStaySilent` — invalid transition broadcasts nothing; offline mutations are reconciled by the subscribe snapshot and REST `queueVersion`; live updates continue from the authoritative version.

The frontend `npm run build` (`tsc --noEmit && vite build`) passes with `@microsoft/signalr` 10.0.11. No schema migration was added in Round 6B; the Development database remains at `20261221200522_Round6AClinicQueues`.

## Operational safeguards

- Development settings remain `DemoMode=true`, `Email:Enabled=false`/`Provider=Disabled`, `Payments:Provider=Simulated`, `Currency=EGP`.
- Pre-Round-6B backup: `backups\pre-round6b-20261221.db`, SHA-256 `f4b1fceccceec1f585f370ea615df878cd4bb8f778cb5dcdbdfbbc555247450f` (same verified post-Round-6A database; integrity `ok`, 0 FK violations).
- All SignalR tests and smoke runs use disposable file-backed SQLite databases and isolated ports; never run mutating smoke against the Development database. The isolated smoke hosts must override the connection string with `ConnectionStrings__Default` (the configuration key is `ConnectionStrings:Default`).
- Dependency audit: `dotnet list package --vulnerable --include-transitive` initially flagged pre-existing transitive `System.Security.Cryptography.Pkcs` 9.0.4 and `SQLitePCLRaw.lib.e_sqlite3` 2.1.11 (from the existing EF Core packages) plus `Microsoft.AspNetCore.SignalR.Common` 10.0.12 (pulled by the test client). These were remediated with `Microsoft.AspNetCore.SignalR.Client` 10.0.16 and direct pins `System.Security.Cryptography.Pkcs` 9.0.21 and `SQLitePCLRaw.bundle_e_sqlite3` 2.1.14. The audit now reports no vulnerable packages for either project. `NuGetAudit` remains enabled in project files (no permanent suppression). `npm audit --omit=dev` reports 0 vulnerabilities.
