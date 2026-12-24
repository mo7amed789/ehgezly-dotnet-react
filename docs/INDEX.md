# EhGezly documentation index — current vs historical

Round reports are **historical records**: they describe the state, test counts,
migration counts, and limits at the time of that round. Do not use them as
current operating instructions. Current behavior is defined by the runbook,
README, and the code.

## Current (operate from these)

| Document | What it covers |
| --- | --- |
| [`../README_AR.md`](../README_AR.md) | Local Development run, demo accounts (env-supplied password), feature/limit summary. |
| [`PRODUCTION_DEPLOYMENT_RUNBOOK.md`](PRODUCTION_DEPLOYMENT_RUNBOOK.md) | Production pilot procedure: config fail-fast, 16 migrations, bootstrap, backup/restore, monitoring, prerequisites. |
| [`OBSERVABILITY.md`](OBSERVABILITY.md) | Health endpoints (`/api/health/live`, `/api/health/ready`, `/api/health`), logs, alerts, backup freshness. |
| [`../deploy/README.md`](../deploy/README.md) + [`../deploy/`](../deploy/) | Executable compose/systemd bring-up from empty volume/host (migrate/bootstrap one-shots, backup, drill) + placeholder templates: compose (proxy in-network), Caddy, nginx, systemd, backup timer, env/appsettings examples. |
| [`DATABASE_BACKUP_LINEAGE.md`](DATABASE_BACKUP_LINEAGE.md) | Backup hash lineage. **Snapshot-dated** — see its status banner before trusting DB state. |
| [`STAGE1_PRODUCTION_DRYRUN.md`](STAGE1_PRODUCTION_DRYRUN.md) | Recorded dry-run results from one past run; rerun `scripts/production-dry-run.mjs --write-doc` to refresh. |

## Historical (round records — state at the time, superseded where noted)

| Document | Round / note |
| --- | --- |
| [`../ROUND3_FINAL_REPORT.md`](../ROUND3_FINAL_REPORT.md), [`ROUND3_OPERATIONS.md`](ROUND3_OPERATIONS.md) | Round 3 backup/audit/schema operations. |
| [`../ROUND4_FINAL_REPORT.md`](../ROUND4_FINAL_REPORT.md), [`ROUND4_OPERATIONS.md`](ROUND4_OPERATIONS.md), [`ROUND41_VERIFICATION.md`](ROUND41_VERIFICATION.md) | Round 4/4.1 notifications + email outbox/SMTP (historical — email/SMTP since removed by product decision; notifications are in-app only and password reset is a manual secret link). |
| [`ROUND5A_DESIGN.md`](ROUND5A_DESIGN.md), [`../ROUND5A_FINAL_REPORT.md`](../ROUND5A_FINAL_REPORT.md) | Round 5A payment architecture. |
| [`ROUND6A_QUEUE_ENGINE.md`](ROUND6A_QUEUE_ENGINE.md), [`../ROUND6A_FINAL_REPORT.md`](../ROUND6A_FINAL_REPORT.md) | Round 6A persistent queue engine. |
| [`ROUND6B_QUEUE_REALTIME.md`](ROUND6B_QUEUE_REALTIME.md), [`../ROUND6B_FINAL_REPORT.md`](../ROUND6B_FINAL_REPORT.md) | Round 6B SignalR realtime. Auth transport has since moved to HttpOnly cookie (no `access_token` query). |
| [`ROUND6CD_QUEUE_ESTIMATES_DASHBOARDS.md`](ROUND6CD_QUEUE_ESTIMATES_DASHBOARDS.md) | Round 6C/6D wait estimates + dashboards. |
| [`ROUND6E_WAITING_ROOM_DISPLAY.md`](ROUND6E_WAITING_ROOM_DISPLAY.md) | Round 6E waiting-room display. |
| [`ROUND7A_DOCTOR_WORKSPACE.md`](ROUND7A_DOCTOR_WORKSPACE.md) | Round 7A doctor workspace / clinical notes. |
| [`ROUND7B_CASE_MANAGEMENT.md`](ROUND7B_CASE_MANAGEMENT.md) | Round 7B case management (migration 8). Migration 9 supersedes counts. |
