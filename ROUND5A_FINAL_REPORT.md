# EhGezly V2.1 Round 5A.1 Final Report

> **Historical record — not current operating instructions.** This report describes the
> state, counts, and limits at the time of its round. For current behavior see
> `docs/INDEX.md`, `docs/PRODUCTION_DEPLOYMENT_RUNBOOK.md`, and `README_AR.md`.

Date: 20 December 2026

## Outcome

Round 5A.1 is complete for the authorized simulated EGP payment scope. The implementation and
the reliability evidence are ready for Round 5B within that scope. All mutating financial tests
used disposable file backed SQLite databases; the Development database was used only for the
read only smoke suite and health verification.

The worked financial example is persisted as consultation **EGP 500**, online booking deposit
**EGP 50**, clinic balance **EGP 450**. The tests assert the ledger rows, appointment states,
immutable terms, provider event inbox, audit rows, notifications, outbox rows, refund reservations,
and report totals.

## Implementation

- Versioned clinic payment policies with one active policy per clinic.
- Immutable appointment financial terms containing consultation amount, online requirement,
  currency, collection model, calculation, policy ID, and policy version.
- Payment purposes: `FullPayment`, `BookingDeposit`, and `ClinicBalance`.
- Stable checkout idempotency and normalized simulated provider event processing.
- Durable provider event receipt before local finalization, with retryable settlement after audit or
  notification failure.
- Hold expiry, late success, rebooking, cash versus online race, transaction reference reuse, and
  mismatch handling.
- Refund reservations with `RefundPending`, `Unknown`, and `ProviderConfirmed` recovery states.
- Confirmed refunds remain linked to the original payment and are idempotent by stable reference.
- Financial summaries and admin reports for consultation value, gross captured, confirmed refunds,
  net captured, cash, online deposits, outstanding balances, refund reservations, and review
  exceptions.
- Bilingual Arabic and English booking, appointment, payment, policy, and reporting UI.
- Platform admin policy UI for the supported fixed deposit model. Percentage deposits,
  `ClinicDirect`, and external gateways remain disabled by design.

No card data, CVV, PIN, real payment, real refund, external provider request, or external email was
used.

## Acceptance result matrix

| # | Result category | Evidence | Result |
|---:|---|---|---|
| 1 | Compilation | API and test projects compiled; frontend TypeScript and Vite build completed | Pass |
| 2 | Dependency vulnerability audit | `dotnet list package --vulnerable --include-transitive --format json` was attempted separately; NuGet service index was unreachable | Inconclusive, reported separately |
| 3 | Existing regression suite | Existing suite retained | 78/78 passed |
| 4 | New Round 5A.1 reliability suite | File backed lifecycle, race, refund, recovery, reports, HTTP, and backup tests | 44/44 passed |
| 5 | Full backend suite | Existing plus Round 5A.1 tests | 122/122 passed, 0 failed, 0 skipped |
| 6 | Lifecycle and immutable snapshots | EGP 500 / 50 / 450 deposit lifecycle and policy or price changes | Pass |
| 7 | Legacy compatibility | Full payment, legacy booking, historical rows, and refund behavior | Pass |
| 8 | Checkout concurrency | Eight independent connections across three rounds; one attempt per key | Pass |
| 9 | Provider event concurrency | Eight independent event applications across three rounds; one ledger, audit, and inbox result | Pass |
| 10 | Clinic balance concurrency | Eight parallel balance collections across three rounds; no overcollection | Pass |
| 11 | Hold expiry and rebooking | Controlled expiry boundary, late success evidence, and slot rebooking | Pass |
| 12 | Cash versus online race | Three rounds with legitimate settlement or reconciliation only | Pass |
| 13 | Refund reservations | Capacity reservation prevents over-refund and preserves reserved amount | Pass |
| 14 | Refund failure and replay | Provider rejection releases the reservation; same key replays one confirmed refund | Pass |
| 15 | Unknown refund recovery | Unknown result retains capacity and recovers through the same stable refund reference | Pass |
| 16 | Provider event validation | Unknown reference, amount, currency, order, type, and transaction reuse cases | Pass |
| 17 | Finalization failure atomicity | Audit, notification, and outbox trigger failures roll back settlement but preserve inbox evidence | Pass |
| 18 | Restart recovery | Actual isolated host restart preserves reconciliation state and avoids automatic settlement | Pass |
| 19 | Reporting | Independently calculated ledger, refund, reservation, cash, online, balance, and exception totals | Pass |
| 20 | Authorization and clinic scope | Actual HTTP role checks for policy, reports, checkout ownership, and provider reference exposure | Pass |
| 21 | Arabic browser workflow | Demo login, booking, simulated online payment, confirmation, and appointment details | Pass |
| 22 | English and mobile workflow | Language switch rendered English; 816px viewport activated the 820px mobile breakpoint, no horizontal overflow, zero console errors | Pass |
| 23 | Smoke, migrations, backup, and health | 21 read only API checks, 33 isolated financial checks, four migrations, protected restore, integrity, FK, indexes, triggers, and live health | Pass |

## Exact verification outputs

- Full backend: **122 passed, 0 failed, 0 skipped**.
- Focused Round 5A.1: **44 passed, 0 failed, 0 skipped**.
- Read only API smoke: **21 checks passed** against `http://localhost:5080`.
- Isolated financial smoke: **33 checks passed** against disposable port `5081`.
- Frontend build: `npm run build` passed with TypeScript checking enabled.
- Translation parity: **Arabic 331 keys, English 331 keys; parity OK**.
- Current Development database verification: integrity `ok`, **0** foreign key violations, and no
  missing tables, indexes, or triggers.
- Development API health: `status=ok`, `db=ok`.
- Development host: PID **14296**, `http://localhost:5080`.
- Isolated browser host: PID **14432**, `http://localhost:5081`, database
  `C:\Users\mohamed\AppData\Local\Temp\opencode\ehgezly-round5a1-browser\browser.db`.
- Development and isolated API stderr logs were both **0 bytes** at final capture.

## Migrations

The exact applied migration chain is:

1. `20261219110358_Round3Baseline`
2. `20261219112536_Round3AuditLogs`
3. `20261219143408_Round4Notifications`
4. `20261219205607_Round5APaymentArchitecture`

Fresh database migration, upgrade migration, rerun with no pending migrations, and migration
round trip preservation all passed. No applied migration was edited.

## Backup and restore

- `backups/pre-round5a-20261219-224058.db` — SHA-256
  `5c12a4e25bb9a2f7952801bef62002d05c0ed73d8e9db0b05e5d02a5574fbb60`.
- `backups/pre-upgrade-20261219-233943.db` — SHA-256
  `5c12a4e25bb9a2f7952801bef62002d05c0ed73d8e9db0b05e5d02a5574fbb60`.
- `backups/round41-final-20261219-223050.db` — SHA-256
  `5c12a4e25bb9a2f7952801bef62002d05c0ed73d8e9db0b05e5d02a5574fbb60`.
- `backups/post-round5a-20261219-234043.db` — SHA-256
  `5ba0d1473f5d6a948952cbbdb354a789d68cd5d2ad92b93d60bc75db5410fbf4`.

The post Round 5A and accepted Round 4.1 backups were restored into disposable copies. Both had
matching checksums, integrity `ok`, zero foreign key violations, all required tables, indexes, and
overlap triggers, successful disposable writes, and successful overlap rejection by trigger.

## Compilation and dependency audit

Compilation and tests succeeded. The latest build/test invocation emitted NU1900 because NuGet
vulnerability metadata could not be loaded from `https://api.nuget.org/v3/index.json`. The explicit
vulnerability command also failed at that network boundary. This is recorded as unavailable audit
metadata; it is not a clean vulnerability result. No NuGet audit setting was permanently disabled
in the project.

## Limitations

The provider boundary is intentionally simulated. Production payment adapters, signed provider
webhooks, real settlement, real refund transport, SQL Server execution, production multi instance
contention, external SMTP, and real provider browser flows were not exercised. These are outside
the authorized Round 5A.1 scope and remain Round 5B or deployment validation work.

## Round 5B readiness

Round 5B may proceed for the simulated EGP architecture and local SQLite evidence. Production
provider, SQL Server, SMTP, and deployment-specific concurrency validation must remain explicit
follow-up gates before production use.
