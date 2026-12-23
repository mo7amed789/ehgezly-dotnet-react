# Round 5A financial design — implementation plan

> **Historical record — not current operating instructions.** This report describes the
> state, counts, and limits at the time of its round. For current behavior see
> `docs/INDEX.md`, `docs/PRODUCTION_DEPLOYMENT_RUNBOOK.md`, and `README_AR.md`.

## Verified starting point

19 December 2026: existing 74 backend tests passed again; live health reports `status=ok, db=ok`.
Applied migrations are Round3Baseline, Round3AuditLogs and Round4Notifications. Protected additional
pre-upgrade backup: `backups/pre-round5a-20261219-224058.db`, SHA-256
`5c12a4e25bb9a2f7952801bef62002d05c0ed73d8e9db0b05e5d02a5574fbb60`.
The accepted Round 4.1 recovery point remains untouched. Package audit metadata is unavailable
in this environment (NU1900); the prior claim of zero total build warnings excluded that warning.

## Existing assumptions (before constraints change)

- `Payments` contains both pending online holds and settled ledger rows. Lookup states are Pending,
  Paid, Failed, Cancelled, Refunded, PartiallyRefunded. Refund movements reference PaymentID.
- `IX_Payments_AppointmentID` permits only one Paid/PartiallyRefunded row per appointment.
- PayCash and PayOnline reject any outstanding paid row and collect the complete price snapshot.
- Appointment mapping selects the latest successful payment, and `paid` currently means money held,
  not necessarily fully settled. Frontend totals sum consultation price for those appointments.
- Cancellation/rescheduling check every outstanding paid row; these protections must remain.
- Hold expiry cancels pending appointments and pending ledger placeholders in one transaction.
- Refunds are immediate simulated movements; balances use decimal Amount/RefundedAmount.
- Reports sum individual captured payments but call net collection `revenue` (not platform profit).

## Backward-compatible target

- No applied migrations are edited. New nullable snapshot columns distinguish historical bookings
  (legacy full amount semantics) from newly booked financial agreements. Existing payment/refund IDs,
  amounts and references remain untouched; no provider references are invented for historical rows.
- Clinic policies are append-only versions, one active version per clinic. Missing policy retains
  existing full-payment simulation. Only explicit BookingDeposit policies enable fixed deposits.
  ClinicDirect and percentage deposits remain represented but not enabled in 5A.
- Booking snapshots include exact integer minor units, EGP, model, deposit method, policy ID/version,
  online requirement and whether it applies to this booking. Later changes never rewrite snapshots.
- `Payments` remains the ledger (legacy pending placeholders preserved); separate PaymentAttempts
  and PaymentProviderEvents track checkout lifecycle and normalized trusted event evidence.
- Payment purposes: FullPayment, BookingDeposit, ClinicBalance. Replace appointment-only unique
  success index with appointment+purpose filtered uniqueness. Immediate SQLite write transactions
  additionally enforce total balance and cross-obligation races. Refunded obligations can be recollected
  only through eligible explicit collection, never by replaying an already successful attempt.
- Existing `paid` becomes fully-settled only. Add `hasCapturedFunds` and a derived summary. Lifecycle
  guards use net captured funds, not full-settlement flag. No independently editable balance.
- Booking requirement, attempt state, financial state and reconciliation are separate. A deposit
  satisfies booking confirmation without settling the full consultation. Cancelled/rescheduled/no-show
  bookings have no automatically collectible consultation debt.
- Checkout intent commits before gateway calls. Merchant reference is stable. Unknown initialization
  remains reconciliable and is not silently retried as another charge. No provider calls in write locks.
- Only Simulated is implemented; selecting anything else fails closed. Outside Development simulation
  requires an explicit deployment opt-in. No public fake-event callback route is added.
- Reconciliation consumes typed events only from trusted internal dependencies. Validate provider,
  merchant/order/transaction references, amount and currency. Atomic event processing, ledger,
  appointment, audit and notification commits. Late/duplicate captures retain evidence on the attempt
  and inbox, require review, and never displace another patient or create an ordinary second settlement.
- Refund preparations reserve pending amounts separately from confirmed PaymentRefund movements.
  Failure releases reservations without reducing confirmed balances. Refund completion updates only
  the original payment. Existing synchronous simulated refund endpoint remains compatible.
- No assumption that captured deposits are platform income, commission or settled clinic funds.

## Money and activation

All new calculations use checked integer minor units. Conversion from existing decimal EGP requires
exactly representable cents (no silent rounding). Fixed deposit must be positive and no greater than
the consultation price. Percentage calculation/rounding is deliberately disabled until tested.
15-minute holds remain. Normal Development stays DemoMode=true, email disabled, gateway Simulated.
Only disposable test clinics get deposit policies during verification. Real payment/refund requests
and real commercial activation are not authorized.

## Acceptance status

This is a design and work plan, not an execution report or a claim that Round 5A has passed.
