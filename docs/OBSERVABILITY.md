# EhGezly observability — health, logs, alerts (operator guide)

Status: operator procedure for the single-instance pilot. The endpoints below are
implemented by the backend; wiring them into an external monitor/alert channel is
an operator input (no monitoring service is bundled or verified by this repo).

## Health endpoints

| Endpoint | Meaning | Use for |
| --- | --- | --- |
| `GET /api/health/live` | Process is up and answering HTTP. Does not depend on the DB. | Container/systemd liveness; restart only if this fails repeatedly. |
| `GET /api/health/ready` | Process can serve traffic: DB reachable and schema current (no pending migrations). | Reverse-proxy/uptime readiness; alert + stop sending traffic if not ready. |
| `GET /api/health` | Combined status (`status`/`db` fields). | Smoke scripts and manual checks only — **not** the container HEALTHCHECK (that is `/live`, so a DB fault cannot restart-loop the container; the compose proxy starts on liveness and 502s until `/ready` passes). |

Rules:

- Probe from the host/monitor, not from the public internet where avoidable; the
  endpoints must not expose versions, paths, connection strings, or counts.
- Alert on: non-200 for >2 minutes, readiness degraded, restart loops
  (`systemctl` start-limit / compose restarts), disk or WAL growth, backup timer
  failure or a missing daily backup success, outbox dead-letter growth.
- A liveness failure with readiness also failing usually means the process is
  down; readiness-only failure usually means DB/schema/storage — do not
  restart-loop against a corrupt/full DB, follow runbook §8.

## Logs

- Application logs go to stdout/journald (systemd) or the container log driver
  (compose: json-file, 10 MB × 5 rotation in the example). Set host-level
  retention/forwarding; the repo ships no log sink.
- Levels: `Information` default, ASP.NET Core/EF Core `Warning` (see
  `deploy/appsettings.Production.example.json`). Raise verbosity only briefly
  during an incident and revert — verbose logs increase PII/secret exposure risk.
- Never log: JWTs/cookies, `access_token`/reset/pairing tokens, passwords,
  clinical note/case/follow-up text, or notification bodies. (No email/SMTP
  exists in the product; notifications are in-app only and password-reset
  links are issued manually by reception/admin.) Proxy
  templates log `$uri` without query strings (nginx) or filter token query
  values and `Authorization`/`Cookie` headers (Caddy) — keep that redaction.
- Correlation: sanitized Production errors carry a `correlationId`; quote it in
  incident reports instead of pasting stack traces or request bodies.

## Metrics / tracing

- No metrics exporter or distributed tracing is bundled (no OpenTelemetry/
  Serilog packages). For the pilot, monitor externally: HTTP status/latency on
  `/api/health/ready`, process CPU/memory (compose/systemd limits make
  saturation visible), disk space + WAL size, backup success/freshness, and
  the admin-only notification-delivery counters (outbox pending/dead-letter).
- Add real metrics/tracing before scaling beyond the single-instance pilot;
  a SignalR backplane and shared DB are prerequisites for multi-instance anyway.

## Backup freshness check

- systemd: `systemctl list-timers ehgezly-backup.timer` and
  `journalctl -u ehgezly-backup.service` (daily, encrypted, off-host).
- Windows: the `EhGezlyBackup` scheduled task registered by
  `scripts/register-backup-task.ps1`; check last run result in Task Scheduler.
- Alert if no successful backup in 26 hours. Run a restore drill at least
  quarterly and after any storage/passphrase change (runbook §7).
