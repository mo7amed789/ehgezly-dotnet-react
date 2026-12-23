# Round 7A — Doctor Workspace, Clinical Notes & Follow-Up Management

> **Historical record — not current operating instructions.** This report describes the
> state, counts, and limits at the time of its round. For current behavior see
> `docs/INDEX.md`, `docs/PRODUCTION_DEPLOYMENT_RUNBOOK.md`, and `README_AR.md`.

## Scope and safety boundaries

Round 7A adds a doctor-only daily workspace, an encounter-authorized patient chart timeline, care cases, draft/finalized clinical notes with append-only addenda, and follow-up recommendations. It does not add production readiness, prescribing, external notifications, automated diagnosis, AI advice, or clinical recommendations. No legal-signature claim is made: notes store the author user ID and UTC timestamps only.

All verification used disposable SQLite databases and synthetic data (`tmp/round7a-smoke/*`). The live Development database was not migrated, seeded, or written to.

## Data model and migration

Existing migration `20261222155125_Round7ADoctorWorkspace` creates four tables and four SQLite immutability triggers:

- `CareCases`: doctor/clinic/patient-owned case grouping with `Open`/`Closed` status, label, source appointment, and timestamps. A label is organizational text, not a diagnosis.
- `ClinicalNotes`: one note per appointment, `Draft`/`Finalized` status, `Version` concurrency token, encounter ownership, and optional case association.
- `ClinicalNoteAddenda`: append-only correction text attached to a finalized note.
- `CareFollowUps`: patient/doctor/clinic, source appointment, optional case, plan, UTC due instant, explicit status, and optional booked appointment ID.
- Triggers `trg_ClinicalNotes_Finalized_NoUpdate`, `trg_ClinicalNotes_Finalized_NoDelete`, `trg_ClinicalNoteAddenda_NoUpdate`, and `trg_ClinicalNoteAddenda_NoDelete` reject mutation/deletion of finalized notes and addenda even outside the HTTP workflow.

The migration upgrades a disposable Round 6E database and reruns idempotently (covered by `DoctorWorkspaceTests`).

### Clinical note lifecycle

- A draft is created with `version = 0`; each successful save increments the version.
- A stale or missing version returns `409 note_version_conflict`; the message and audit row contain no note body.
- Finalization is version-checked and irreversible. A finalized note rejects rewrite attempts with `409 note_finalized_use_addendum`.
- Corrections are added only as append-only addenda to a finalized note in the same transaction as their audit event.
- SQLite busy/snapshot concurrency errors on note/addendum writes are mapped to safe `409` responses.

### Follow-up states and booked-vs-recommended semantics

- Statuses: `NeedsScheduling` (recommended but not booked), `Scheduled`, `Completed`, `Cancelled`.
- A created follow-up is always an unbooked recommendation (`NeedsScheduling`) with `bookedAppointmentId = null`. No fake reservation or slot hold is created.
- The status endpoint cannot manufacture a booking: setting `Scheduled` returns `409 book_through_available_session`. Cancelling a booked follow-up through this endpoint is rejected; use the existing appointment cancellation flow. Completing a follow-up requires its booked appointment to be completed.
- Booking goes through `POST /api/doctor-workspace/follow-ups/{followUpId}/book` on `AppointmentsController`, which reuses `BookCoreAsync` (real availability, slot alignment, overlap, capacity, and date rules). Success creates a real appointment and sets the follow-up to `Scheduled` with its `bookedAppointmentId`.
- Overdue is derived from UTC time and status (`NeedsScheduling`/`Scheduled` with `dueAtUtc < now`), not stored.
- All stored instants are UTC. UI display and raw due-date input use the existing `Africa/Cairo` convention; tests cover Cairo wall-time to UTC conversion and overdue boundaries.

## Authorization and privacy

- All workspace routes require the Doctor role and an active doctor record.
- Every read/mutation checks an active clinic, active doctor-clinic assignment, and an encounter (appointment) owned by that doctor. The server never trusts client-supplied clinic/doctor/patient ownership; cross-clinic or unauthorized record IDs return safe `404` (role failures return `403`; missing authentication `401`).
- Follow-up booking re-checks follow-up doctor ownership, active clinic/patient/doctor-clinic and source-session assignment.
- Receptionist, patient, and admin roles receive no clinical notes by default. Queue snapshots, appointments, notifications, waiting-room display snapshots, and SignalR projections contain no note/addendum/case/plan text or clinical fields. The workspace overview exposes only safe queue summary fields (ticket/status/appointment fields).
- Audit rows are allowlisted (`AuditService`): actor, clinic, entity type/ID, action, outcome, and code/ID/version/status metadata only (`addendumId`, `clinicId`, `appointmentId`, `version`, status codes). Note bodies, addendum text, case labels, plans, and tokens are never stored in audit details, logs, exceptions, analytics, SignalR, or display payloads.

## API

All routes require the Doctor role:

- `GET /api/doctor-workspace/overview` — own appointments/clinic/follow-up-due data, safe today's queue summary (current and next patients), open cases, grouped follow-ups.
- `GET /api/doctor-workspace/patients/{patientId}/timeline` — authorized patient identity, own encounters, cases, notes/addenda, follow-ups; writes a chart-view audit event.
- `PUT /api/doctor-workspace/appointments/{appointmentId}/note` — create or versioned-save draft (`body`, `version`, optional `caseId`).
- `POST /api/doctor-workspace/appointments/{appointmentId}/note/finalize` — finalize with `{ version }`.
- `POST /api/doctor-workspace/appointments/{appointmentId}/note/addenda` — append `{ body }`.
- `POST /api/doctor-workspace/cases` — create `{ appointmentId, label }`; `POST /api/doctor-workspace/cases/{caseId}/close` closes an owned open case (already closed returns `409 case_already_closed`).
- `POST /api/doctor-workspace/follow-ups` — create `{ appointmentId, caseId?, dueAtUtc, plan }` as `NeedsScheduling`.
- `PUT /api/doctor-workspace/follow-ups/{followUpId}/status` — cancel an unbooked recommendation or complete an eligible booked visit; returns the updated DTO.
- `POST /api/doctor-workspace/follow-ups/{followUpId}/book` — book `{ sessionId, startMinutes }` through the real appointment booking core.

## Frontend

`DoctorWorkspace` in `frontend/src/App.tsx` provides:

- Daily overview cards (today's schedule, upcoming follow-ups, overdue follow-ups, open cases), current consultation/next queue panel, open-case list, and follow-up groups (overdue / due today / upcoming).
- Patient chart with three tabs: visits/notes, care cases, follow-ups; encounter list, UTC/Cairo formatted timeline, note editor with Arabic/Unicode support, `dir="auto"` on clinical text inputs.
- Explicit states: loading, error/retry, saved, unsaved, empty, conflict/finalized error mappings.
- Unsaved-change protection: dirty tracking, `beforeunload` warning, confirmation before closing chart, refreshing, selecting another encounter, or opening another patient; Ctrl/Cmd+S saves a draft.
- Finalize confirmation (`window.confirm`) and read-only finalized note UI with addendum form and addendum history.
- Follow-up recommendation form with clear unbooked hint; booking modal uses `/api/public/availability` for the correct `doctorId`/`clinicId` and shows only real free sessions/slots; grouped cards, overdue styling, cancel/complete controls.
- Full Arabic RTL / English LTR strings (new keys added to both dictionaries; 520 keys each) and responsive CSS (`styles.css`) with tab/panel/badge/overdue/responsive rules.

## Verification results

### Backend tests

- Focused Round 7A suite: `dotnet test EhGezly.Tests/EhGezly.Tests.csproj --filter "FullyQualifiedName~DoctorWorkspaceTests"` — **6 passed, 0 failed**. Tests:
  1. `DoctorAuthorization_RequiresOwnEncounter_AndKeepsClinicsAndDoctorsIsolated`
  2. `DraftLifecycle_ArabicUnicode_ConcurrentEdits_FinalizationAddenda_AndSanitizedAudit`
  3. `FollowUp_Validation_Timezone_RecommendedState_Cases_Statuses_And_Overdue`
  4. `FollowUpBooking_OnlyRealAvailableSlots_ConflictRejected_CompletionRequiresEncounter`
  5. `Round7AMigration_UpgradesDisposableRound6EDatabase_AndRerunIsIdempotent`
  6. `HttpHost_RoleBoundaries_Privacy_AndBookingRoute_OnDisposableDatabase`
- Full backend suite (Release): `dotnet test EhGezly.Tests/EhGezly.Tests.csproj -c Release -v q` — **168 passed, 0 failed, 168 total**.
- Round 6E display test determinism: the three previously time-of-day-sensitive tests (`DisplayAuth_IsScopedSingleUseAndSeparateFromStaffAndPatientAuth`, `DisplayReconnect_RefetchesAuthoritativeSnapshotAndContinuesVersions`, `DisplayUpdates_AreCommittedPiiFreeAndIsolatedFromStaffAndPatientEvents`) now use a controlled `TestUtcClock` at 10:00 Cairo and explicit 09:00–21:00 `DoctorSession` fixtures, and check pairing/token expiry against that same clock. `QueueRealtimePayloads` now accepts the injected `TimeProvider` (defaults to `TimeProvider.System`), so production closed-session behavior is unchanged. New regression test `DisplaySnapshot_ElapsedSessionRemainsClosed_WithControlledClock` advances the clock past 21:00 and verifies the display still reports `Closed` with no active tickets. Round 6E display class: 7 passed, 0 failed.

### Builds and localization

- `dotnet build EhGezly.Api/EhGezly.Api.csproj -c Release` — succeeded, 0 warnings, 0 errors.
- `npm run build` in `frontend` — succeeded (Vite production build copied to `backend/EhGezly.Api/wwwroot`).
- `node scripts/check-i18n.mjs` — parity OK (`ar=520 keys, en=520 keys`).

### Isolated smoke tests (disposable DBs, synthetic data)

- API smoke: `node scripts/api-smoke-doctor-workspace.mjs http://127.0.0.1:5083 tmp/round7a-smoke/round7a-workspace.db --allow-disposable-writes` — **33 checks passed** on a fresh disposable DemoMode database served from the Release build on port 5083. Covered auth/role boundaries (401/403), safe overview and timeline, Arabic Unicode draft save, stale-version `409 note_version_conflict`, finalization, immutable rewrite rejection, addendum, case creation, follow-up validation, rejected fake `Scheduled`, real-slot booking on the due date, check-in, no marker leakage in appointments/queue/patient queue/notifications/display snapshot/overview, and audit rows with no clinical text or display token. Script guards local port 5083, `round7a` DB path, explicit write flag, and refuses `ehgezly.db`.
- Browser smoke (headless Chromium via Playwright, disposable database on port 5084) — **26 checks passed**. Covered Arabic RTL at desktop 1366×768, opening the today's-schedule patient chart, unsaved draft state, saving an Arabic draft, finalize confirmation and read-only finalized editor, addendum history, unbooked follow-up recommendation with hint and status, English LTR toggle, mobile 390×844 layout, **0 page errors, 0 console errors, and no horizontal overflow** at all checked viewports. Temporary browser script, screenshots, and disposable databases were kept outside the repository/temp area only and removed after the run.

### Database safety

- Confirmed Development connection/path: `ConnectionStrings:Default = "Data Source=ehgezly.db"` in `backend/EhGezly.Api/appsettings.json` resolves against the API content root to `backend/EhGezly.Api/ehgezly.db`. The stray `backend/EhGezly.Api/bin/Debug/net10.0/ehgezly.db` (4 KB, old 4-migration fixture) is not the Development database.
- Live Development DB raw file SHA-256 before work and after all checks: `7c246fdcfc9e57647e59a087305fc3ba12140929ae2a0a2ce87d707c70891ab9` (unchanged; mtime stays 2026-12-22 17:02:54). It has 6 migrations through `20261222111050_Round6EDisplayAuth`, 38 tables, 24 users, 35 appointments, 96 audit rows, `integrity_check = ok`, 0 foreign-key violations, and **no Round 7A tables**. The Round 7A migration exists only on disposable databases.
- Raw hash vs backup hash: a `scripts/db-tool.mjs backup` of the live file produced exactly `dd2483a0ff97a78c203f136c201e7b63a0ec568f257a7ea30a862de02059873b`, matching both `backups/pre-round7a-20261222-170254.db` and the fresh verified `backups/pre-round7a-verify-20261222-203325.db`. The raw file hash differs because SQLite WAL/checkpoint page layout differs; the backup is WAL-normalized.
- Backup lineage and the recorded `03a27143…` hash are documented in `docs/DATABASE_BACKUP_LINEAGE.md`: pre-Round 6E backups have logical hash `e9df03b2…` (5 migrations), the 13:49 backup `11f6ab9d…` includes the legitimate Round 6E migration, and the 17:02/20:33 backups have `dd2483a0…` (6 migrations, 35 appointments, 96 audit rows). `03a27143…` appears only in `docs/ROUND6E_WAITING_ROOM_DISPLAY.md` and matches no saved backup or current file; the lineage doc explains the raw-vs-logical hash difference and the later legitimate data changes.
- All smoke hosts stopped after their runs; no disposable API/browser hosts remain running. Temporary smoke databases under `tmp/round7a-smoke` and temp browser files were removed.

## Limitations and human review notes

- Note finalization records author ID and timestamps; it is not an electronic legal signature and should be reviewed before any legal/compliance claim.
- No reminders, external notifications, prescribing, or clinical decision support are included.
- One clinical note per appointment; corrections after finalization require addenda by design.
- The Round 7A migration is not applied to the live Development database. An intentional backup and migration plan is still needed before applying it there.
- Production readiness and review for real patient data remain outstanding. This milestone is not approval to use real clinical records in production.
- Browser verification was automated headless (Arabic/English, desktop/mobile, overflow and console checks); a human accessibility/screen-reader review and review of Arabic clinical copy in the UI remain recommended before release.
