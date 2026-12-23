# Round 6E — Privacy-safe waiting-room display

> **Historical record — not current operating instructions.** This report describes the
> state, counts, and limits at the time of its round. For current behavior see
> `docs/INDEX.md`, `docs/PRODUCTION_DEPLOYMENT_RUNBOOK.md`, and `README_AR.md`.

## Scope and privacy boundary

`/display` is an optional, standalone fullscreen waiting-room screen layered on the existing Round 6A queue and Round 6B realtime pipeline. It does not mount the staff application shell, reuse staff credentials, or introduce a second queue or dashboard.

The display projection is deliberately separate from staff and patient projections. Its only snapshot fields are `sessionId`, `queueVersion`, `queueStatus`, `updatedAtUtc`, `clinicName`, `doctorName`, `roomLabel`, `currentTicketNumber`, `currentEntryStatus`, and `upcomingTicketNumbers`. It contains no patient/appointment/entry IDs, names, contact details, reasons, notes, comments, payment/refund data, or staff-only queue payloads. Display updates use the `queue:display:{sessionId}` SignalR group and `displayQueueUpdated` event; staff and patient groups/events remain separate.

## Authorization and lifecycle

- An authorized doctor, receptionist assigned to the clinic, or platform administrator creates a short-lived pairing code for one `DoctorSession` through the existing queue API.
- The anonymous, rate-limited pair endpoint exchanges the single-use code for an opaque `egdisp_` token scoped to that session. Pairing-code and token hashes, not their plaintext values, are persisted. The standalone TV uses a separate same-origin exchange which sets an HttpOnly, SameSite=Strict cookie; JavaScript receives only the session ID and expiry. The cookie authenticates only `/api/display/*` and `/hubs/queue`, never staff, patient, or financial endpoints. Reloading restores non-secret session metadata from the cookie without exposing the credential to JavaScript.
- The dedicated `QueueDisplay` scheme and role authorize display snapshots and `SubscribeDisplay`. Staff and patient hub methods reject display principals. Revocation/expiry clears the TV's token and displayed data; the server removes or excludes invalid display connections before broadcasting.
- Audit records identify pairing/revocation actions and session scope only; codes and tokens are not logged.

The TV cookie is HttpOnly and separate from staff auth. Same-origin browser WebSocket connections carry the cookie, so the TV does not put credentials in SignalR query strings. A legacy/native bearer route remains available for non-browser integration; it is not used by the TV. Keep the supplied nginx safe access-log format (logs `$uri`, never `$request` or `$request_uri`) and do not enable credential/request-body logging in proxies, tracing, APM, or error reporting. TLS is required for real deployment. Protect the physical display, use a managed kiosk profile, restrict devtools access, set an appropriate token lifetime, and revoke lost devices. The staff pairing code is shown once and expires after a few minutes.

Staff can list displays, revoke an individual display, or replace one. Replacement creates and displays a fresh pairing code first, then revokes the old device; if code creation fails, the old display remains active. Pairing codes and display credentials are excluded from audit records and application log messages.

## Snapshot, SignalR, and stale/offline behavior

SQLite/API state is authoritative. The display hook applies only increasing queue versions, ignores duplicates and older updates, and refetches the REST snapshot after reconnect and on detected version gaps. A short periodic snapshot check also detects expired/revoked access and reconciles missed updates. The previous session's snapshot is cleared before a new pairing attempt and on access denial. No ETA is shown or implied.

When the browser is offline, SignalR is reconnecting/disconnected, or the last successful sync is older than 45 seconds, the screen marks its state disconnected/stale and shows a clear banner instead of implying freshness. The last known ticket can remain visible while marked stale; a successful authoritative resync replaces it. Idle sessions show an explicit no-current-ticket state. Queue status has a text label in addition to color.

## Configuration and schema

Display settings are under `Queue:Display`: pairing code lifetime defaults to 5 minutes (1–30), display token lifetime to 12 hours (1–72), and upcoming ticket count to 5 (0–10). Startup validation rejects invalid values.

Migration `20261222111050_Round6EDisplayAuth` is forward-only and additive. It creates `QueueDisplayDevices` (session FK, pairing/token hashes, expiry/revocation and lifecycle timestamps) and adds nullable `SessionQueues.DisplayRoomLabel` (maximum 40 characters). It does not alter existing queue entries. Fresh-create tests and an upgrade test with existing Round 6A queue rows passed. The migration was applied to the local Development SQLite DB only after the pre-migration backup was verified and restore-tested.

## Verification (2026-12-22)

- Backend: the full Release suite passed after the cookie-auth changes (161 passed / 0 failed / 0 skipped; focused Round 6E suite 6 passed). The Round 6E tests cover scoped/single-use auth and separation, PII-free group-isolated payloads, committed updates versus rollback silence, reconnect/version snapshots, revocation/expiry, upgrade from Round 6A data, and the same-origin HttpOnly cookie flow. Existing 6A–6D tests remain in the full run.
- Frontend: production `npm run build` passed. `node scripts/check-i18n.mjs` passed with Arabic/English parity at 414 keys each after bilingual replacement-pairing labels were added.
- Browser: Playwright/Chromium walkthrough passed 150 checks on an isolated disposable DB and host. It covered pairing, idle and active tickets, staff/TV auth separation, snapshot field allowlist, synthetic check-ins/call/start, pause/resume while offline and automatic reconnect reconciliation, revocation/data clearing, and invalid code rejection. Arabic RTL and English LTR were checked at 1920×1080 and 1366×768; no horizontal overflow, page exceptions, or unexpected console errors. The intentionally invalid pairing request produces the expected HTTP 400 browser resource message. Screenshots and machine-readable results are under the session's temporary `round6e-smoke` directory, not in the repository.
- Isolated host: `/api/health` returned `status: ok`, `db: ok`. The standalone display loaded in Arabic RTL and English LTR with no horizontal overflow at the browser's 655px viewport. Its pre-pair session restore returned the expected 401; the browser console contained only that expected unauthorized response. Email remained disabled and payments simulated. The temporary host was stopped after verification.
- Backup: WAL-safe backup `backups/pre-round6e-live-20261222.db` has SHA-256 `e9df03b233c261968098102bde4ee2c9e121ad42fcbfb6949bae9a067628aa6b`, matching the pre-migration database. `db-tool.mjs restore-test` verified checksum, SQLite integrity, foreign keys, tables, indexes, triggers, a disposable write and the overlap constraint; temporary restore data was cleaned up. The earlier protected `backups/pre-round6e-20261222-130036.db` has the same hash and also passed restore testing.
- Database: this implementation uses the existing `20261222111050_Round6EDisplayAuth` migration; no new migration was added in this completion pass. The starting Development DB file hash was recorded as `03a27143f1e87194987f0758a54a6a81bd05333cd5d5868c54fce782d3100aa3`; the current task's tests use isolated test databases, never that file. Reconciliation note (Round 7A follow-up): that raw file hash matches no saved backup or current file; see `docs/DATABASE_BACKUP_LINEAGE.md` for the confirmed Development DB path, raw-vs-logical hash explanation, and the backup lineage from the pre-Round 6E backups through the legitimate Round 6E migration and current `dd2483a0…` backup.

## Limitations and readiness

Realtime fan-out is in-process and single-instance, as in Round 6B; multi-instance production needs a SignalR backplane/shared connection registry and deployment-specific revocation guarantees. Local tests do not establish production readiness. Same-origin TV reloads restore session metadata through the HttpOnly cookie until the device is revoked or the token expires; JavaScript never reads or stores the credential. Before deployment, review kiosk controls, TLS and query-token log redaction at every proxy/telemetry layer, rate limits and monitoring, token lifetime/revocation operations, backup/restore procedures, and multi-instance behavior. Keep the TV physically positioned so the operational ticket information is visible only to the intended waiting area.
