# Round 6B Final Report — SignalR Queue Synchronization

> **Historical record — not current operating instructions.** This report describes the
> state, counts, and limits at the time of its round. For current behavior see
> `docs/INDEX.md`, `docs/PRODUCTION_DEPLOYMENT_RUNBOOK.md`, and `README_AR.md`.

**Outcome:** Round 6A Gate 1 passed and Round 6B is implemented and verified. The database remains the queue source of truth; authenticated SignalR broadcasts privacy-safe, versioned updates after commit. Round 6C/6D (wait-time estimates, full queue dashboards, waiting-room display) were **not** started.

## Acceptance result matrix

| # | Result category | Evidence | Result |
|---:|---|---|---|
| 1 | Compilation and build | API and test projects compiled; frontend `npm run build` (`tsc --noEmit && vite build`) completed | Pass |
| 2 | Dependency vulnerability audit | `dotnet list package --vulnerable --include-transitive` reports no vulnerable packages for `EhGezly.Api` or `EhGezly.Tests`; `npm audit --omit=dev` reports 0 vulnerabilities | Pass |
| 3 | Round 6A Gate 1 — concurrency and ordering | Eight-way distinct-appointment check-in, concurrent call-next, cross-session start, pause+call-next, terminal/serving exclusion, appointment-time ordering | 21/21 Round 6A tests passed |
| 4 | Round 6A Gate 1 — authorization, privacy, HTTP | Real-Kestrel HTTP test: 401 unauthenticated, 403 patient/wrong doctor/clinic-2 receptionist, 404 other patient projection, stable idempotent check-in, no PII, doctor/receptionist action restrictions, admin access, lifecycle + double-complete conflict | Pass |
| 5 | Round 6A Gate 1 — transaction consistency | Concurrent completion/audit/notification once, audit-failure rollback, pause+call-next, serializable SQLite writes, fresh-context completion fix | Pass |
| 6 | Round 6A queue smoke | `scripts/api-smoke-queue.mjs` on isolated port 5082 + disposable DB copy: 4/4 checks (demo login, two idempotent check-ins, session queue snapshot, ticket 1) | Pass |
| 7 | Round 6B — hub authentication | `/hubs/queue` `[Authorize]`; JWT via `access_token` only on `/hubs/queue`; anonymous connect rejected; active-user revalidated on connect and each invocation; deactivated user aborted | Pass |
| 8 | Round 6B — group authorization | `queue:staff:{sessionId}` (doctor owns session, receptionist assigned clinic, admin any); `queue:patient:{appointmentId}` (owning patient only); staff blocked from patient groups; other doctor and clinic-2 receptionist forbidden | Pass |
| 9 | Round 6B — privacy-safe payloads | Distinct `staffQueueUpdated` and `patientQueueUpdated` events; exact patient key set; no names, phones, emails, visit reasons, notes, payments, or other patients' rows | Pass |
| 10 | Round 6B — post-commit broadcast and versioning | Broadcast only after `CommitAsync`; separate connection sees committed row; strictly increasing `queueVersion` across check-in/call-next/start/complete matching DB version; rolled-back/rejected operations silent | Pass |
| 11 | Round 6B — failure isolation | Bounded channel (2048, DropOldest), background dispatcher, 5s per-group timeout, sanitized logs; throwing publisher does not fail HTTP check-in and rejected transition still returns 409 | Pass |
| 12 | Round 6B — reconnect reconciliation | Subscribe acknowledgement returns authoritative snapshot; offline mutations reconciled by hub snapshot and REST `queueVersion`; live updates continue after reconnect | Pass |
| 13 | Round 6B — SignalR tests | `Round6BQueueRealtimeTests` on real Kestrel + real SQLite migrations | 5/5 passed |
| 14 | Frontend realtime client/hook | `frontend/src/queueRealtime.ts`: shared ref-counted connection manager, `useQueueRealtime`, reconnect backoff, stale-version ignore, gap resync, sanitized errors, token never logged; `QueuePage` refreshes on updates with 20s poll fallback; Vite proxies `/hubs` WebSockets | Pass |
| 15 | Existing read-only smoke | `scripts/api-smoke-v21.mjs` on isolated port 5080 + disposable DB copy | 21 checks passed |
| 16 | Isolated financial smoke | `scripts/api-smoke-financial.mjs` on isolated port 5081 + disposable `round5a1` DB copy; worked example 500/50/450 EGP | 33 checks passed |
| 17 | Full backend regression | `dotnet test` with NuGet audit enabled | 148 passed, 0 failed, 0 skipped (2m19s) |
| 18 | Frontend regression and i18n | TypeScript/Vite production build passed; `check-i18n.mjs` | Build passed; 336/336 keys parity OK |
| 19 | Database migrations and health | Development DB SHA-256 matches pre-Round-6B backup; 5 migrations ending `20261221200522_Round6AClinicQueues`; integrity `ok`; 0 FK violations; 0 missing tables/indexes/triggers; queue tables 0 rows; 33 appointments, 92 audit logs, 68 notifications | Pass |
| 20 | Backup and restore | `backups\pre-round6b-20261221.db` SHA-256 `f4b1fceccceec1f585f370ea615df878cd4bb8f778cb5dcdbdfbbc555247450f`; checksum matched; `restore-test` integrity `ok`, 0 FK, tables/indexes/triggers OK, disposable write + overlap trigger rejection, cleaned up | Pass |
| 21 | Development configuration | `DemoMode=true`, `Email:Enabled=false`/`Provider=Disabled`, `Payments:Provider=Simulated`, `Currency=EGP`; no `NuGetAudit` suppression in project files; no real email/payments enabled | Pass |
| 22 | Health, API logs, host cleanup | `/api/health` returned `status=ok, db=ok` on all isolated hosts; all three API logs 8 lines, 0 suspicious entries, 0 stderr bytes; no listeners on 5080/5081/5082/5173 and 0 dotnet processes after runs | Pass |
| 23 | Staged boundaries | No EWT, full queue dashboard, or waiting-room display added; EWT remains an operational estimate for Round 6C/6D (not a promised wait time); Round 6B documented as single-instance with no Redis/broker backplane | Pass with explicit deferrals |

## Exact verification outputs

- Full backend suite: **148 passed, 0 failed, 0 skipped** (`dotnet test backend\EhGezly.Tests\EhGezly.Tests.csproj --no-restore --nologo`, NuGet audit enabled, 2m19s).
- Focused Round 6A: **21 passed, 0 failed, 0 skipped** (includes service concurrency/lifecycle, Gate 1 races, and real-Kestrel HTTP authorization/privacy/lifecycle).
- Focused Round 6B: **5 passed, 0 failed, 0 skipped** (real Kestrel + `Microsoft.AspNetCore.SignalR.Client` 10.0.16).
- Queue smoke: **4 checks passed** (`POST /api/auth/demo`, two `POST /api/appointments/34/status` idempotent check-ins returning ticket 1, `GET /api/queues/sessions/393`), isolated port 5082, disposable DB, host stopped, port clear.
- Read-only smoke: **21 checks passed**, isolated port 5080, disposable DB, host stopped, port clear.
- Financial smoke: **33 checks passed**, isolated port 5081, disposable DB under `tmp\round5a1`, host stopped, port clear; report `grossCapturedFunds=9050`, `confirmedRefundedFunds=3200`, `netCapturedFunds=5850`, `reconciliationExceptions=0`.
- Frontend: `npm run build` passed; i18n parity **ar=336, en=336**; `@microsoft/signalr` 10.0.11; `npm audit --omit=dev` 0 vulnerabilities.
- Dependency audit: initially flagged transitive `System.Security.Cryptography.Pkcs` 9.0.4, `SQLitePCLRaw.lib.e_sqlite3` 2.1.11, and `Microsoft.AspNetCore.SignalR.Common` 10.0.12 (test client). Remediated via `Microsoft.AspNetCore.SignalR.Client` 10.0.16 and direct pins `System.Security.Cryptography.Pkcs` 9.0.21 and `SQLitePCLRaw.bundle_e_sqlite3` 2.1.14 (SQLite native 3.54.0, above the 3.50.2 patched floor). Final audit: no vulnerable packages.
- Development DB: SHA-256 `f4b1fceccceec1f585f370ea615df878cd4bb8f778cb5dcdbdfbbc555247450f` (identical to verified pre-Round-6B backup); `integrity_check=ok`; 0 FK violations; 0 missing objects; migration history 5 rows; `SessionQueues=0`, `QueueEntries=0`.
- Backup/restore: `backups\pre-round6b-20261221.db` checksum matched, `restore-test` `ok=true`, `integrity=ok`, `foreignKeyViolations=0`, `tablesOk/indexesOk/triggersOk=true`, `disposableWrite.inserted=true`, `overlapRejected=true`, `cleanedUp=true`.

## Implementation summary

- Backend: `Hubs/QueueHub.cs`, `Services/QueueRealtime.cs` (bounded publisher, background dispatcher, privacy-safe payload builders, group/event constants), optional `IQueueUpdatePublisher` wired into `QueueService`, `QueuesController`, `AppointmentsController`; JWT `OnMessageReceived` for `/hubs/queue`; `AddSignalR`/`MapHub` and `QueueRealtimeDispatcher` registration in `Program.cs`; `queueVersion` added to queue snapshots.
- Frontend: `frontend/src/queueRealtime.ts`, `QueuePage` integration in `App.tsx`, `/hubs` WebSocket proxy in `vite.config.ts`.
- Tests: `Round6AQueueGateTests.cs`, `Round6AQueueHttpTests.cs`, `Round6BQueueRealtimeTests.cs`; `NotificationTestHost` supports service overrides.
- Docs: `docs/ROUND6B_QUEUE_REALTIME.md`; corrected the isolated-host env var in `docs/ROUND6A_QUEUE_ENGINE.md` to `ConnectionStrings__Default`.

## Operational notes and remaining items

- **No remaining automated failures.** All backend, frontend, smoke, audit, DB, and backup checks passed.
- **Single-instance limitation:** no Redis/broker/backplane; multi-instance deployments rely on database authority plus reconnect/REST refresh and the 20-second polling fallback.
- **Incident during verification (resolved):** the first smoke attempt used the wrong environment key (`ConnectionStrings__DefaultConnection` instead of `ConnectionStrings__Default`), so the isolated host briefly opened the Development database and wrote one demo-login audit row. The host was stopped immediately, the Development DB was restored byte-for-byte from the verified pre-Round-6B backup (SHA-256 now matches `f4b1...`, 92 audit rows), the smoke runner/docs were corrected, and all smoke reruns used disposable databases with verified Development DB unchanged afterward.
- **Deferred by design:** wait-time estimates (EWT to be presented as an operational estimate, not a promise), full staff queue dashboards, patient Track My Turn UI, and waiting-room display remain Round 6C/6D. No Round 6C/6D work was started.
- **No schema migration** was added in Round 6B.
