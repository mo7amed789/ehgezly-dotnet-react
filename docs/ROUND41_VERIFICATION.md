# EhGezly Round 4.1 Verification

> **Historical record — not current operating instructions.** This report describes the
> state, counts, and limits at the time of its round. For current behavior see
> `docs/INDEX.md`, `docs/PRODUCTION_DEPLOYMENT_RUNBOOK.md`, and `README_AR.md`.

Round 4.1 was verified with disposable SQLite databases, the real EF migrations, the real hosted
notification worker, deterministic capture senders, controlled clocks, and private loopback Kestrel
hosts. No real or local SMTP server was used.

## Results

- Backend suite: **74 passed, 0 failed, 0 skipped**.
- Focused notification runner: **21 passed**.
- Frontend production build: passed.
- Arabic/English i18n parity: 327/327 keys, passed.
- Live database integrity: passed, zero foreign-key violations and no missing tables, indexes, or
  triggers.
- Final backup and disposable restore: passed checksum, integrity, FK, schema, write, and overlap
  trigger checks.
- Live Development health: `status=ok`, `db=ok`.

## Coverage

The reliability suite covers successful and disabled delivery, retry backoff, permanent failure,
dead lettering, max attempts, concurrent claims, expired leases, stale completion, lease renewal,
cancellation release, blocked provider/database independence, restart recovery, reminder suppression,
activation-boundary backlog protection, notification ownership, cursor pagination, preference
validation, and admin delivery metrics.

Real hosted HTTP tests cover password-reset capture delivery and single-use reset behavior,
authorization and ownership, notification pagination and preferences, health, admin metrics, and
restart recovery against a shared disposable database.

## Limits

External SMTP, SQL Server, browser automation, and production multi-instance deployment were not
exercised. Delivery remains at least once around a provider acceptance followed by local completion
failure. The normal Development API remains configured with `DemoMode=true`,
`Email:Enabled=false`, and `Email:Provider=Disabled`.
