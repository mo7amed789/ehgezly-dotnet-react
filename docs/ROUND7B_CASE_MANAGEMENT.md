# Round 7B — Longitudinal Case Management, Continuity of Care & Closed-Loop Follow-Ups

> **Historical record — not current operating instructions.** This report describes the
> state, counts, and limits at the time of its round. For current behavior see
> `docs/INDEX.md`, `docs/PRODUCTION_DEPLOYMENT_RUNBOOK.md`, and `README_AR.md`.

> Development/pilot implementation only. This is not a certified EHR, adds no AI
> diagnosis/medical advice, no drug ordering, and no external SMS/WhatsApp/email
> provider. All verification used disposable SQLite databases and synthetic data.

## Scope

Round 7B extends the Round 7A doctor workspace (`CareCases`, `ClinicalNotes`,
`ClinicalNoteAddenda`, `CareFollowUps`) into a longitudinal case-tracking system:

- Doctor case registry/worklist with status, workflow priority, clinic, and search filters.
- Rich case thread: structured header, optimistic concurrency, lifecycle (close/reopen),
  milestones, explicit encounter/note/follow-up linking, unified chronological timeline.
- Closed-loop follow-up lifecycle: presets, real-slot preview, immediate booking or
  recommendation, automatic reconciliation on cancellation/no-show, fulfillment + next
  follow-up chaining.
- Privacy-safe receptionist scheduling queue and patient self-booking card.
- Pre-visit case brief, optional structured note headings, and visit wrap-up flow.
- Migration #8 (`20261223035544_Round7BCaseManagement`) preserving Round 7A SQLite
  immutability triggers on finalized notes and addenda.

## Case model and lifecycle

`CareCase` is the anchor record. Added fields:

| Field | Purpose |
| --- | --- |
| `Priority` | Doctor workflow organization: `Routine`, `Watch`, `PriorityFollowUp` (not emergency triage) |
| `Summary`, `OngoingPlan` | Doctor-authored working context and goal |
| `SourceAppointmentId` | Encounter that opened the case |
| `ClosedAtUtc`, `ClosedOutcome` | Close resolution and timestamp |
| `ReopenCount`, `LastReopenedAtUtc` | Reopen history counters/timestamp |
| `Version` | Optimistic concurrency token (`RowVersion` style counter) |

Statuses: `Open`, `Monitoring`, `NeedsFollowUp`, `Closed`.

Transitions:

- Active -> active (`Open`/`Monitoring`/`NeedsFollowUp`): `PUT /api/doctor-workspace/cases/{id}`
  requires the current `version`; stale versions return `409 case_version_conflict`.
  Status/priority changes are recorded as `CareCaseHistory` rows plus audit events.
- Active -> `Closed`: `POST /api/doctor-workspace/cases/{id}/close` with `version` and a
  concise outcome; closed cases reject header/milestone/link edits with `409 case_closed`.
- `Closed` -> `Open`: `POST /api/doctor-workspace/cases/{id}/reopen` records
  `ReopenCount++`, `LastReopenedAtUtc`, a `Reopened` history row, and audit.

New tables: `CareCaseHistories`, `CareCaseMilestones`, `CareCaseEncounterLinks`,
`CareCaseNoteLinks`, and `CareFollowUpEvents` (all FK `Restrict`, indexed).

### Milestones (doctor checklist)

`CareCaseMilestone` fields: `Title`, `Description`, `TargetDate`, `Status`
(`Pending`/`Completed`/`Cancelled`), `LinkedAppointmentId`, `CompletedAtUtc`,
`CompletedByUserId`. Terminal statuses (`Completed`/`Cancelled`) reject edits with
`409 milestone_terminal`. Milestones surface in the doctor case thread, the pre-visit
brief, the registry pending count, and the unified case timeline.

### Unified case timeline

`GET /api/doctor-workspace/cases/{id}` merges, ordered by UTC timestamp:
case history events, linked encounters, notes (draft/finalized), addenda, milestones,
follow-ups, and follow-up events. Every ID is resolved through the active doctor record
and active doctor-clinic assignment; cross-doctor/cross-clinic/cross-patient IDs return
safe `404`.

## Closed-loop follow-up lifecycle

States (`FollowUpStates`):

- `NeedsScheduling` (recommendation saved, no appointment)
- `Scheduled` (linked to a real appointment)
- `NeedsRescheduling` (linked appointment cancelled)
- `MissedAppointment` (linked appointment marked no-show)
- `Completed`, `Cancelled` (terminal)

Rules:

- A recommendation can never be relabelled `Scheduled` without a real booking:
  `PUT /follow-ups/{id}/status` with `Scheduled` returns `409 book_through_available_session`.
- All booking paths (doctor, receptionist, patient, visit wrap-up) use the shared
  `BookingEngine` + `FollowUpBooking` transactional path: exact doctor/clinic validation,
  overlap/capacity checks, price snapshot, queue number, conditional `ExecuteUpdate`
  on `CareFollowUp` (`BookedAppointmentId IS NULL` and schedulable status) so concurrent
  callers cannot both win the same recommendation.
- Cash-only pilot: online payments remain disabled when `Payments:OnlineEnabled=false`;
  follow-up booking uses cash appointment semantics.

### Automatic reconciliation

`FollowUpReconciler.ReconcileAppointmentAsync` runs in the same transaction whenever an
appointment becomes `Cancelled` (patient, receptionist, admin) or `NoShow` (receptionist
or queue transition):

- `Cancelled` -> follow-up moves to `NeedsRescheduling`.
- `NoShow` -> follow-up moves to `MissedAppointment`.
- Records `LastMissedAppointmentId`, `LastMissedAtUtc`, `LastMissedKind`, clears
  `BookedAppointmentId`, appends a `CareFollowUpEvent`, and writes `follow_up.reconciled`
  audit metadata (IDs/status codes only).

The doctor worklist `AttentionRequired` filter and UI badges surface these immediately.
Completing the booked appointment allows `POST /follow-ups/{id}/fulfill` one-click
completed with optional next follow-up, or the visit wrap-up creates the next follow-up
in the same transaction.

## Privacy boundaries

### Receptionist queue

`GET /api/reception/follow-ups`, `GET /api/reception/follow-ups/{id}/slots`, and
`POST /api/reception/follow-ups/{id}/book` are scoped to the receptionist's active
clinics. Every response/detail projection is explicitly limited to:

`followUpId`, `clinicId`, `doctorId`, `doctorName`, `patientId`, `patientName`,
`patientPhone`, `recommendedAtUtc`, `status`, `linkedAppointmentId`.

Case titles, summaries, clinical notes, addenda, milestones, and doctor-written
follow-up reasons/plans are never selected or returned. Booking uses the real booking
engine and atomically flips the follow-up to `Scheduled`.

### Patient follow-up card

`GET /api/patients/me/follow-ups`, slot preview, and self-booking return only:

`followUpId`, `clinicId`, `clinicName`, `doctorId`, `doctorName`, `recommendedAtUtc`,
`status`, `linkedAppointmentId`.

No clinical content, case titles, or internal doctor text is included. Self-booking is
scoped to the authenticated patient's own active profile and uses the same booking path
with concurrency protection (second booking attempt returns `409`).

### Other surfaces

PlatformAdmin, Receptionist, Patient, Queue, SignalR (`/hubs/queue`), `/display`, and
email/outbox payloads never include clinical notes, addenda, case titles/summaries,
milestones, or internal follow-up reasons.

### Audit

`AuditService` metadata allowlist extended only with identifier/code keys:
`careCaseId`, `clinicalNoteId`, `followUpId`, `milestoneId`, `version`, `reopenCount`,
plus existing `clinicId`, `appointmentId`, status fields. No free text or clinical content
is written to audit logs. New actions: `care_case.updated`, `care_case.closed`,
`care_case.reopened`, `care_case.milestone_created`, `care_case.milestone_changed`,
`care_case.linked`, `follow_up.reconciled`, `follow_up.fulfilled`.

## Doctor continuity UX

- **Pre-Visit Case Brief** (`GET /api/doctor-workspace/patients/{id}/brief`): active/monitoring
  cases, last finalized note preview, pending milestones, due/overdue/missed follow-ups.
- **Case Registry & Worklist**: filters by clinic, status (incl. `AttentionRequired`),
  priority; search by patient/phone/case title strictly within the doctor's own cases;
  shows last visit, next follow-up, overdue/missed badges, pending milestone count.
- **Case Thread**: header editor with version, close/reopen, milestones, linking, timeline.
- **Follow-Up Composer**: presets (`+3d`, `+1w`, `+2w`, `+1m`, `+3m`) + custom Cairo
  date/time, real-slot preview, save as recommendation or book now.
- **Visit Wrap-Up**: attach encounter to existing/new case, finalize note, complete
  milestones/follow-up, set/book next follow-up. Existing Round 7A guarantees remain:
  draft concurrency, finalized note/addendum immutability, `dir="auto"`, dirty-state
  `beforeunload`, `Ctrl/Cmd+S`, finalize confirmation.
- Optional structured note headings (Complaint/Findings/Plan) insert plain text only,
  preserving full compatibility with existing notes.

## Authorization

Every doctor endpoint resolves the active doctor record and active doctor-clinic
assignment; case/encounter/note/follow-up ownership is checked against the patient,
clinic, and treating doctor. Out-of-scope IDs return safe `404` without leaking existence.

## Migration and tooling

- Migration #8: `20261223035544_Round7BCaseManagement`.
- `scripts/db-tool.mjs`: schema verification knows all 8 migrations, Round 7B tables and
  indexes, and the restore-test probe inserts a case/history/milestone with upgraded
  defaults while verifying Round 7A note/addendum immutability triggers.
- `scripts/restore-drill.ps1`: fails when migration list is non-contiguous, and validates
  the Round 7B probe when the backup contains migration #8.
- `scripts/production-dry-run.mjs`: validates 8 migrations, Round 7B API flows, privacy
  DTO key/projection assertions, marker leak scans, 8-migration restore drill, and
  Arabic/English desktop/mobile browser checks. Selects a valid test session window
  regardless of Cairo time of day by shifting only the synthetic booked appointment into
  the same-day queue session when no future slot remains before midnight.

## Verification results

All checks used disposable SQLite databases and synthetic data only; the live Development
DB was never migrated, seeded, or written to by tests/smokes.

### Backend tests

- Round 7B focused suite (`Round7BCaseManagementTests`): **10 tests** covering worklist
  header/priority/close-reopen/version concurrency, milestones/thread/linking/brief,
  presets/slot preview/book-now/fulfill chain, cancellation & no-show reconciliation,
  Round 7A -> 7B migration + trigger preservation, receptionist/patient privacy DTOs +
  cash-only, wrap-up atomics, concurrent patient booking single-winner, audit allowlist,
  and HTTP role/timeline/privacy/realtime boundaries.
- Full Release suite: `dotnet test EhGezly.Tests/EhGezly.Tests.csproj -c Release` —
  **186 passed, 0 failed, 186 total**.

### Builds and localization

- Frontend `npm run build` (tsc + Vite) — succeeded; assets copied to
  `backend/EhGezly.Api/wwwroot`.
- `node scripts/check-i18n.mjs` — parity OK, **ar=682 keys, en=682 keys**.
- `dotnet publish backend/EhGezly.Api/EhGezly.Api.csproj -c Release -o release/ehgezly-api`
  — succeeded.

### Isolated smokes (disposable DBs/ports)

- `api-smoke-v21.mjs` on port 5080 (fresh disposable DemoMode DB) — passed.
- `api-smoke-financial.mjs` on port 5081 (disposable `round5a1` DB) — passed.
- `api-smoke-queue.mjs` on port 5082 (disposable `round6a` DB with a booked today
  appointment) — passed.
- `api-smoke-doctor-workspace.mjs` on port 5083 (disposable `round7a` DB) — passed.
- `scripts/restore-drill.ps1` on a fresh 8-migration disposable backup — `ok=true`,
  `migrationsOk=true` (8 migrations), Round 7A immutability triggers preserved, Round 7B
  case/milestone probe passed, temp copy cleaned up.

### Production-mode isolated dry run

`node scripts/production-dry-run.mjs` (published Release host on 127.0.0.1:5090, loopback
SMTP, disposable DB) — **passed**. Highlights:

- 8 migrations applied on a new disposable DB; Round 7B tables/indexes verified.
- Round 7B API loop verified: worklist filters, header update + stale-version `409`,
  milestones (including cancellation), pre-visit brief, 5 presets, receptionist booking,
  cancellation reconciles to `NeedsRescheduling`, patient self-booking + double-book `409`,
  fulfillment chains next follow-up, no-show reconciles to `MissedAppointment`, visit
  wrap-up completes milestone + chains follow-up, case close/reopen, unified timeline.
- Audit action set verified (26 actions incl. Round 7B actions); marker leak scans passed
  across 10 views (`reception follow-ups`, `patient follow-ups`, queue, display, admin
  audit logs, etc.), SMTP messages, SignalR events, and host logs.
- Restore drill inside the dry run: 8 migrations, `round7aImmutability` and
  `round7bCaseManagement` probes passed.
- Browser checks: **23 scenarios**, Arabic RTL + English LTR at desktop 1366×768 and
  mobile 390×844 including doctor case worklist/thread, receptionist follow-up queue,
  and patient follow-up self-booking — **0 console errors, 0 page errors, 0 horizontal
  overflow**.

### Database safety

- Live Development DB (`backend/EhGezly.Api/ehgezly.db`) raw SHA-256 before work and
  after all checks: `ddd543e3724173f329ae095e111eb2f22c0901d316b8f1c2f1f3447960c50040`
  (unchanged; 7 migrations through Round 7A, Round 7B not applied).
- Verified WAL-safe backup made with `scripts/db-tool.mjs backup`:
  `backups/pre-round7b-verified.db`, SHA-256
  `7fca15ede4f02c64d54fe2e6730eb9bdb8829b9e0df839e105298cb7f40254da`;
  disposable restore check passed with Round 7A immutability triggers.
- All disposable smoke hosts stopped and no listeners remain on 5080–5083 or 5090;
  temporary smoke databases/logs were removed.

## Known limitations and unverified items

- Workflow priority is doctor organization only, not clinical triage or decision support.
- No automated clinical decision support, diagnosis, prescriptions, or external messaging.
- Not legal EHR certification and not validated for real patient data; no production
  deployment was performed.
- Real reverse-proxy/Caddy/nginx/Docker daemons are not executed in this environment.
- SQLite remains the only verified provider for this work.
