# Round 6C/6D — Queue wait estimates and dashboards

> **Historical record — not current operating instructions.** This report describes the
> state, counts, and limits at the time of its round. For current behavior see
> `docs/INDEX.md`, `docs/PRODUCTION_DEPLOYMENT_RUNBOOK.md`, and `README_AR.md`.

## Estimate behavior and formula

The estimate is operational guidance, not a promise or a guaranteed appointment time. It is computed when a queue REST snapshot is read and is never persisted. Every response includes `queueVersion`, `generatedAtUtc` (UTC), and timezone `Africa/Cairo`.

### Ordering and patients ahead

Let `W` be the waiting entries in the queue, ordered by appointment time, then joined time, then ticket number — the same order used by call-next. Let `w` be the 0-based index of a waiting entry in `W`. Let `A` be the called and in-consultation entries in that queue.

- For a waiting entry: `patientsAhead = w + |A|`. This is derived from queue ordering, never from ticket-number subtraction.
- Skipped, completed, cancelled, and no-show entries are not in `W` and are not counted ahead.
- Each called or in-consultation patient counts as one person ahead. The state machine normally allows at most one active entry; the calculation still sums active entries independently so none is missed or double-counted.
- Non-waiting entries report `patientsAhead = 0`; their position is no longer meaningful.

### Historical sample method

Samples are completed queue entries for the same doctor and clinic with non-null consultation start/completion timestamps, completion within `LookbackDays`, and the latest `MaxSamples` candidate completions. Reads are no-tracking and bounded. A duration is valid only when it is finite and inclusively between `MinConsultationMinutes` and `MaxConsultationMinutes` (defaults 5–120 minutes); implausible, negative, or missing samples are excluded.

Sort valid durations `d[0..n-1]`:

- If `n >= MinimumSamples` (default 8): `p20 = d[ceil(0.20*n)-1]`, `p80 = d[ceil(0.80*n)-1]` (nearest-rank); median is `d[(n-1)/2]` for odd `n`, or the average of the two middle values rounded away from zero for even `n`. Confidence is `high`.
- If `0 < n < MinimumSamples`: `p20 = median = p80 = DefaultConsultationMinutes` (default 20, clamped to the valid duration bounds). Confidence is `low`.
- If `n = 0`: the same fallback applies. Confidence is `none`.

### Wait calculation

For each active entry, remaining work is computed separately:

- `InConsultation`: `remaining(stat) = max(0, stat - elapsedMinutes)`, where elapsed is current UTC time minus consultation start (clamped at 0). The statistics applied are `p20`, median, and `p80`.
- `Called`: `remaining(stat) = stat` (the full expected consultation, since it has not started).

For an open queue with a waiting entry:

```
minWaitMinutes      = clamp(round(sum(active remaining using p20)    + w * p20),    0, MaxEstimateMinutes)
expectedWaitMinutes = clamp(round(sum(active remaining using median) + w * median), 0, MaxEstimateMinutes)
maxWaitMinutes      = clamp(round(sum(active remaining using p80)    + w * p80),    0, MaxEstimateMinutes)
```

Rounding is away from zero to whole minutes; `min <= expected <= max` is enforced after capping. `w` intentionally excludes active entries, so each active patient is counted once as one person ahead and once in the work sum — never twice. A waiting patient with nobody ahead and no active patient receives 0 minutes.

Only an open queue with a waiting entry receives minute bounds. Called, in-consultation, completed, cancelled, no-show, and skipped entries return null minute bounds. Waiting entries in paused, closed, or not-started queues also return null minute bounds. In those cases the response still carries status, position, confidence, generation timestamp, queue version, and timezone, so the UI shows a status/fallback text instead of a misleading ETA.

Settings are under `Queue:WaitEstimate`: lookback 1–3650 days (default 90), max samples 1–5000 (default 200), minimum samples between 1 and max (default 8), consultation duration bounds 1–max (defaults 5–120), fallback within those bounds (default 20), and estimate cap >=1 (default 480). Invalid values fail startup validation. Visible dashboard REST fallback is fixed at 30 seconds and runs only while visible.

## APIs, privacy, and dashboards

- `GET /api/queues/sessions/{sessionId}` keeps the existing authorization and queue projection and adds a `waitEstimate` to each queue entry. Doctor ownership, receptionist clinic assignment, and admin scopes are unchanged.
- `GET /api/queues/appointments/{appointmentId}` remains patient-only and owner-filtered (404 for non-owners); it adds an estimate only for that patient's entry. It does not reveal other patient IDs, names, schedules, clinical details, payment data, or consultation notes.
- The patient Track My Turn screen shows today's checked-in/in-consultation bookings only. Receptionist and doctor live dashboards show their authorized session queues and operational actions. English is LTR and Arabic is RTL through the app language setting.
- SignalR remains the notification channel and queue version source. Queue events prompt REST reconciliation so estimates come from the authoritative database. Visible pages refresh at most every 30 seconds as a REST fallback, and reconcile when restored to visibility. No extra queue state is kept client-side beyond display snapshots.

## Verification (run on 2026-12-22)

- Targeted estimate tests (`FullyQualifiedName~WaitEstimate_`): 6 passed, 0 failed, all run with a fixed `FixedClock`. They cover controlled-clock fallback/version/paused/called/completed/closed states, low-sample fallback with implausible durations excluded, configured maximum cap, p20/median/p80 history and appointment-aware order, called/serving counted once plus remaining work (including elapsed 5 minutes and overdue floor), and staff projection without patient PII/financial fields.
- Full backend suite (`dotnet test backend/EhGezly.Tests/EhGezly.Tests.csproj --no-restore`): 154 passed, 0 failed, 0 skipped (includes the Round 6A queue and Round 6B realtime suites).
- Frontend production build (`npm run build` in `frontend`): passed after the responsive CSS fix; `node scripts/check-i18n.mjs`: Arabic/English parity 358 keys each. The queue note now states estimates are approximate and not guaranteed appointment times.
- Isolated smoke (`scripts/api-smoke-queue.mjs` on port 5082 against a fresh disposable DB copy with seeded completed history and two appointments moved to Cairo today): 4 HTTP checks passed (demo auth, double check-in idempotency, queue snapshot). A second check-in plus API read produced `patientsAhead: 1`, `min/expected/max: 12/17/22`, `confidence: high`, `queueVersion: 3`, and `timezone: Africa/Cairo`. `/api/health` returned `status: ok`, `db: ok`; disposable host logs contained no errors. Host stopped afterward.
- Browser verification with Playwright (bundled Chromium) against the disposable host (built SPA), no console/page errors:
  - Patient at 390×844 in English (LTR) and Arabic (RTL): Track My Turn showed ticket #10, 1 person ahead, 17 min approximate wait, 12–22 min range, High confidence, and the approximate note; switching language preserved data and flipped direction.
  - Receptionist at 390×844 in Arabic (RTL): Live queue showed both waiting tickets (#9, #10), estimates, and open/pause/call-next actions. This check caught a 620px mobile overflow from the queue table; `.stack`/`.workspace` were constrained with `minmax(0, 1fr)` and `min-width: 0`, then the rebuild and browser check confirmed `scrollWidth = 390` with no overflow.
  - Doctor at 1280×800 in English (LTR): Live queue updated via SignalR after an API call-next without manual refresh (Called + Start visit), then Start visit produced In consultation + Complete; no overflow.
- Database: live Development DB SHA-256 remained `f4b1fceccceec1f585f370ea615df878cd4bb8f778cb5dcdbdfbbc555247450f`, integrity `ok`, 0 FK violations. Pre-change backup `backups/pre-round6cd-20261222-110613.db` verified with matching SHA-256, integrity `ok`, 0 FK violations, and its earlier disposable restore-test passed (disposable write accepted, overlap trigger rejected, temp directory cleaned up). No migration was added.
- Database: live Development DB SHA-256 remained `f4b1fceccceec1f585f370ea615df878cd4bb8f778cb5dcdbdfbbc555247450f`, integrity `ok`, 0 FK violations. Pre-change backup `backups/pre-round6cd-20261222-110613.db` verified with matching SHA-256, integrity `ok`, 0 FK violations, and disposable restore-test passed (disposable write accepted, overlap trigger rejected, temp directory cleaned up). No migration was added.
- Dependency audits: `dotnet list package --vulnerable --include-transitive` for `EhGezly.Api` and `EhGezly.Tests` reports no vulnerable packages; `npm audit --omit=dev` reports 0 vulnerabilities.
- Disposable hosts on ports 5080/5082/5173 were stopped; no listeners remain on those ports. Development settings still use `DemoMode=true`, simulated payments, and disabled email.
