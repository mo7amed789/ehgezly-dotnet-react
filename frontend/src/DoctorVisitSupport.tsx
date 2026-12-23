import { useEffect, useState } from 'react';
import {
  api, post,
  type Availability, type CaseDetail, type DoctorFollowUp, type DoctorTimeline,
  type FollowUpPreset, type FollowUpPresetsResponse, type FollowUpSlot,
  type PatientBrief, type WrapUpRequest,
} from './api';
import type { Dict, Lang } from './i18n';
import {
  cairoDateLabel, cairoDateTime, cairoInputToUtc, cairoParts, cairoTime,
  caseErrorText, casePriorityBadge, casePriorityLabel, caseStatusBadge, caseStatusLabel,
  followUpBadge, followUpLabel, milestoneStatusLabel,
} from './caseHelpers';

export function useFollowUpPresets(): FollowUpPreset[] {
  const [presets, setPresets] = useState<FollowUpPreset[]>([]);
  useEffect(() => {
    const abort = new AbortController();
    void api<FollowUpPresetsResponse>('/api/doctor-workspace/follow-ups/presets',
      { signal: abort.signal })
      .then((r) => setPresets(r.presets))
      .catch(() => { /* keep local fallback empty */ });
    return () => abort.abort();
  }, []);
  return presets;
}

export function presetKeyLabel(key: string, t: Dict): string {
  switch (key) {
    case 'plus3d': return t.preset3d;
    case 'plus1w': return t.preset1w;
    case 'plus2w': return t.preset2w;
    case 'plus1m': return t.preset1m;
    case 'plus3m': return t.preset3m;
    default: return t.unknownStatus;
  }
}

export async function fetchAvailableSlots(
  doctorId: number, clinicId: number, dueAtUtc: string,
): Promise<FollowUpSlot[]> {
  const availability = await api<Availability>(`/api/public/availability?doctorId=${doctorId}&clinicId=${clinicId}`);
  const due = cairoParts(dueAtUtc);
  const slots: FollowUpSlot[] = [];
  for (const session of availability.sessions) {
    if (session.date < due.date) continue;
    if (session.capacity !== null && session.bookedCount >= session.capacity) continue;
    for (let start = session.startMinutes;
      start + availability.durationMinutes <= session.endMinutes;
      start += availability.durationMinutes) {
      if (session.date === due.date && start < due.minutes) continue;
      if (session.date === availability.today && start <= availability.nowMinutes) continue;
      const end = start + availability.durationMinutes;
      if (session.busy.some((b) => b.startMinutes < end && b.startMinutes + b.durationMinutes > start)) continue;
      slots.push({
        sessionId: session.sessionId, date: session.date, startMinutes: start,
        durationMinutes: availability.durationMinutes,
      });
      if (slots.length >= 20) return slots;
    }
  }
  return slots;
}

export function SlotPicker({ t, lang, slots, selected, onSelect }: {
  t: Dict; lang: Lang; slots: FollowUpSlot[] | null;
  selected: FollowUpSlot | null; onSelect: (slot: FollowUpSlot) => void;
}) {
  if (slots === null) return null;
  if (slots.length === 0) return <p className="muted">{t.followUpNoSlots}</p>;
  return (
    <div className="stack tight">
      <small className="muted">{t.followUpPickSlot} · {t.timezoneCairo}</small>
      <div className="slot-grid">
        {slots.map((slot) => {
          const key = `${slot.sessionId}-${slot.startMinutes}`;
          const active = selected?.sessionId === slot.sessionId && selected?.startMinutes === slot.startMinutes;
          return (
            <button type="button" key={key} className={`btn small ${active ? '' : 'outline'}`}
              aria-pressed={active} onClick={() => onSelect(slot)}>
              {cairoDateLabel(slot.date, lang)} · {cairoTime(slot.startMinutes, lang)}
            </button>
          );
        })}
      </div>
    </div>
  );
}

export function PreVisitBriefCard({ t, lang, patientId, refreshToken }: {
  t: Dict; lang: Lang; patientId: number; refreshToken?: number;
}) {
  const [brief, setBrief] = useState<PatientBrief | null>(null);
  const [loading, setLoading] = useState(false);
  const [failed, setFailed] = useState(false);
  useEffect(() => {
    let active = true;
    setLoading(true); setFailed(false);
    void api<PatientBrief>(`/api/doctor-workspace/patients/${patientId}/brief`)
      .then((data) => { if (active && data.patient.id === patientId) setBrief(data); })
      .catch(() => { if (active) { setFailed(true); setBrief(null); } })
      .finally(() => { if (active) setLoading(false); });
    return () => { active = false; };
  }, [patientId, refreshToken]);

  if (loading && !brief) return <div className="card empty" role="status">{t.loading}</div>;
  if (failed || !brief) return null;
  return (
    <section className="card stack brief-card" aria-label={t.preVisitBrief}>
      <div className="between wrap-row">
        <h3>{t.preVisitBrief}</h3>
        <small className="muted">{t.timezoneCairo}</small>
      </div>
      <div className="brief-grid">
        <div>
          <h4>{t.preVisitActiveCases}</h4>
          {brief.activeCases.length === 0 ? <p className="muted">{t.preVisitNoActiveCases}</p>
            : brief.activeCases.map((c) => (
              <div className="receipt stack tight" key={c.caseId}>
                <div className="between wrap-row">
                  <strong className="wrap-text">{c.title}</strong>
                  <span className="row tight-row">
                    <span className={`badge ${caseStatusBadge(c.status)}`}>{caseStatusLabel(c.status, t)}</span>
                    <span className={`badge ${casePriorityBadge(c.priority)}`}>{casePriorityLabel(c.priority, t)}</span>
                  </span>
                </div>
                <small>{c.clinicName} · {t.casePendingMilestones}: {c.pendingMilestoneCount}</small>
                {c.summary && <p className="wrap-text muted">{c.summary}</p>}
              </div>
            ))}
        </div>
        <div>
          <h4>{t.preVisitLastNote}</h4>
          {brief.lastFinalizedNote ? (
            <div className="receipt stack tight">
              <small>{cairoDateTime(brief.lastFinalizedNote.finalizedAtUtc, lang)} · #{brief.lastFinalizedNote.noteId}</small>
              <p className="wrap-text">{brief.lastFinalizedNote.preview}</p>
            </div>
          ) : <p className="muted">{t.preVisitNoLastNote}</p>}

          <h4>{t.preVisitPendingMilestones}</h4>
          {brief.pendingMilestones.length === 0 ? <p className="muted">{t.preVisitNoPendingMilestones}</p>
            : brief.pendingMilestones.map((m) => (
              <div className="receipt between wrap-row" key={m.milestoneId}>
                <div><strong className="wrap-text">{m.title}</strong><br />
                  <small>{m.caseTitle ?? ''} · {cairoDateLabel(m.targetDate, lang)}</small></div>
                <span className={`badge ${m.isOverdue ? 'danger-badge' : 'warn'}`}>
                  {m.isOverdue ? t.caseOverdueMilestone : milestoneStatusLabel(m.status, t)}
                </span>
              </div>
            ))}

          <h4>{t.preVisitFollowUps}</h4>
          {brief.followUps.length === 0 ? <p className="muted">{t.preVisitNoFollowUps}</p>
            : brief.followUps.map((f) => (
              <div className={`receipt between wrap-row ${f.isMissed || f.isOverdue ? 'overdue' : ''}`} key={f.id}>
                <div><strong>{cairoDateTime(f.dueAtUtc, lang)}</strong><br />
                  <small className="wrap-text">{f.plan}</small></div>
                <div className="row tight-row wrap-row">
                  <span className={`badge ${followUpBadge(f.status)}`}>{followUpLabel(f.status, t)}</span>
                  {f.isMissed && <span className="badge danger-badge">{f.lastMissedKind === 'NoShow' ? t.followUpMissedNoShow : t.followUpMissedCancelled}</span>}
                  {f.isOverdue && <span className="badge danger-badge">{t.followUpOverdue}</span>}
                  {f.isDueSoon && <span className="badge warn">{t.followUpDueSoon}</span>}
                </div>
              </div>
            ))}
        </div>
      </div>
    </section>
  );
}

export function FollowUpComposer({ t, lang, appointmentId, caseId, doctorId, clinicId, showToast, onCreated }: {
  t: Dict; lang: Lang; appointmentId: number; caseId: number | null;
  doctorId: number; clinicId: number; showToast: (m: string) => void;
  onCreated: () => void | Promise<void>;
}) {
  const presets = useFollowUpPresets();
  const [presetKey, setPresetKey] = useState('plus2w');
  const [customDate, setCustomDate] = useState('');
  const [plan, setPlan] = useState('');
  const [slots, setSlots] = useState<FollowUpSlot[] | null>(null);
  const [selected, setSelected] = useState<FollowUpSlot | null>(null);
  const [busy, setBusy] = useState(false);

  useEffect(() => {
    if (presets.length && !presets.some((p) => p.key === presetKey)) setPresetKey(presets[0].key);
  }, [presets, presetKey]);

  const activePreset = presets.find((p) => p.key === presetKey) ?? null;
  const dueUtc = customDate.trim() ? safeCairoUtc(customDate) : (activePreset?.dueAtUtc ?? null);

  async function preview() {
    if (!dueUtc) { showToast(t.followUpInvalid); return; }
    setBusy(true);
    try {
      const found = await fetchAvailableSlots(doctorId, clinicId, dueUtc);
      setSlots(found);
      setSelected(null);
      if (found.length === 0) showToast(t.followUpNoSlots);
    } catch (e) {
      showToast(caseErrorText(t, e));
    } finally { setBusy(false); }
  }

  async function submit(bookNow: boolean) {
    if (!plan.trim() || !dueUtc) { showToast(t.followUpInvalid); return; }
    if (bookNow && !selected) { showToast(t.followUpPickSlot); return; }
    setBusy(true);
    try {
      await post('/api/doctor-workspace/follow-ups', {
        appointmentId, caseId, dueAtUtc: dueUtc, plan: plan.trim(),
        bookNow: bookNow && selected ? { sessionId: selected.sessionId, startMinutes: selected.startMinutes } : null,
      });
      showToast(bookNow ? t.followUpBooked : t.followUpCreated);
      setPlan(''); setSlots(null); setSelected(null); setCustomDate('');
      await Promise.resolve(onCreated());
    } catch (e) {
      showToast(caseErrorText(t, e));
    } finally { setBusy(false); }
  }

  return (
    <form className="stack composer" onSubmit={(e) => { e.preventDefault(); void submit(false); }}>
      <h3>{t.followUp}</h3>
      <p className="muted">{t.followUpRecommendedHint}</p>
      <span className="label-text">{t.followUpPresets}</span>
      <div className="row wrap-row">
        {presets.map((p) => (
          <button type="button" key={p.key}
            className={`btn small ${!customDate && presetKey === p.key ? '' : 'outline'}`}
            aria-pressed={!customDate && presetKey === p.key}
            onClick={() => { setPresetKey(p.key); setCustomDate(''); setSlots(null); setSelected(null); }}>
            {presetKeyLabel(p.key, t)} · {cairoDateLabel(p.date, lang)}
          </button>
        ))}
      </div>
      <label htmlFor="follow-custom">{t.followUpCustomDate}
        <input id="follow-custom" type="datetime-local" value={customDate}
          onChange={(e) => { setCustomDate(e.target.value); setSlots(null); setSelected(null); }} />
      </label>
      <small className="muted">
        {t.followUpDueLabel}: {dueUtc ? cairoDateTime(dueUtc, lang) : '—'} · {t.timezoneCairo}
      </small>
      <label htmlFor="follow-plan">{t.followUpPlan}</label>
      <textarea id="follow-plan" rows={2} maxLength={1000} value={plan} dir="auto"
        onChange={(e) => setPlan(e.target.value)} />
      <div className="row wrap-row">
        <button type="button" className="btn small outline" disabled={busy || !dueUtc}
          onClick={() => void preview()}>{t.followUpPreviewSlots}</button>
      </div>
      <SlotPicker t={t} lang={lang} slots={slots} selected={selected} onSelect={setSelected} />
      {selected && <small className="muted">{t.followUpSlotSelected}: {cairoDateLabel(selected.date, lang)} · {cairoTime(selected.startMinutes, lang)}</small>}
      <div className="row wrap-row">
        <button type="submit" className="btn small" disabled={busy || !plan.trim() || !dueUtc}>
          {t.followUpSaveRecommended}
        </button>
        <button type="button" className="btn small outline" disabled={busy || !plan.trim() || !selected}
          onClick={() => void submit(true)}>{t.followUpBookNow}</button>
      </div>
      <small className="muted">{t.followUpNotBookedUntilConfirm}</small>
    </form>
  );
}

function safeCairoUtc(value: string): string | null {
  try { return cairoInputToUtc(value); } catch { return null; }
}

export function FulfillFollowUpForm({ t, lang, item, showToast, onDone }: {
  t: Dict; lang: Lang; item: DoctorFollowUp; showToast: (m: string) => void;
  onDone: () => void | Promise<void>;
}) {
  const presets = useFollowUpPresets();
  const [nextPlan, setNextPlan] = useState('');
  const [presetKey, setPresetKey] = useState('plus2w');
  const [customDate, setCustomDate] = useState('');
  const [busy, setBusy] = useState(false);
  const activePreset = presets.find((p) => p.key === presetKey) ?? null;
  const nextDueUtc = customDate.trim() ? safeCairoUtc(customDate) : (activePreset?.dueAtUtc ?? null);

  async function submit(includeNext: boolean) {
    if (includeNext && (!nextPlan.trim() || !nextDueUtc)) { showToast(t.followUpInvalid); return; }
    setBusy(true);
    try {
      await post(`/api/doctor-workspace/follow-ups/${item.id}/fulfill`, includeNext ? {
        nextDueAtUtc: nextDueUtc, nextPlan: nextPlan.trim(),
      } : {});
      showToast(includeNext ? t.followUpNextCreated : t.followUpCompleted);
      await Promise.resolve(onDone());
    } catch (e) {
      showToast(caseErrorText(t, e));
    } finally { setBusy(false); }
  }

  return (
    <div className="stack">
      <p className="muted">{t.followUpReconcileHint}</p>
      <button type="button" className="btn" disabled={busy} onClick={() => void submit(false)}>
        {t.followUpFulfill}
      </button>
      <hr className="sep" />
      <h3>{t.followUpFulfillNext}</h3>
      <span className="label-text">{t.followUpPresets}</span>
      <div className="row wrap-row">
        {presets.map((p) => (
          <button type="button" key={p.key}
            className={`btn small ${!customDate && presetKey === p.key ? '' : 'outline'}`}
            onClick={() => { setPresetKey(p.key); setCustomDate(''); }}>
            {presetKeyLabel(p.key, t)} · {cairoDateLabel(p.date, lang)}
          </button>
        ))}
      </div>
      <label htmlFor="fulfill-next-custom">{t.followUpCustomDate}
        <input id="fulfill-next-custom" type="datetime-local" value={customDate}
          onChange={(e) => setCustomDate(e.target.value)} />
      </label>
      <small className="muted">{t.followUpNextDue}: {nextDueUtc ? cairoDateTime(nextDueUtc, lang) : '—'}</small>
      <label htmlFor="fulfill-next-plan">{t.followUpNextPlan}
        <textarea id="fulfill-next-plan" rows={2} maxLength={1000} value={nextPlan} dir="auto"
          onChange={(e) => setNextPlan(e.target.value)} />
      </label>
      <button type="button" className="btn" disabled={busy || !nextPlan.trim() || !nextDueUtc}
        onClick={() => void submit(true)}>{t.followUpFulfillNext}</button>
    </div>
  );
}

export function VisitWrapUpPanel({ t, lang, doctorId, clinicId, appointmentId, cases, followUps,
  noteExists, noteEditable, noteStatus, noteBody, noteVersion, showToast, onDone }: {
  t: Dict; lang: Lang; doctorId: number; clinicId: number; appointmentId: number;
  cases: DoctorTimeline['cases']; followUps: DoctorFollowUp[];
  noteExists: boolean; noteEditable: boolean; noteStatus: string | null;
  noteBody: string; noteVersion: number; showToast: (m: string) => void;
  onDone: () => void | Promise<void>;
}) {
  const presets = useFollowUpPresets();
  const [caseChoice, setCaseChoice] = useState('');
  const [newTitle, setNewTitle] = useState('');
  const [newPriority, setNewPriority] = useState('Routine');
  const [newSummary, setNewSummary] = useState('');
  const [newPlan, setNewPlan] = useState('');
  const [caseDetail, setCaseDetail] = useState<CaseDetail | null>(null);
  const [milestoneIds, setMilestoneIds] = useState<number[]>([]);
  const [fulfillId, setFulfillId] = useState('');
  const [finalize, setFinalize] = useState(false);
  const [nextPlan, setNextPlan] = useState('');
  const [presetKey, setPresetKey] = useState('plus2w');
  const [customDate, setCustomDate] = useState('');
  const [nextSlots, setNextSlots] = useState<FollowUpSlot[] | null>(null);
  const [nextSlot, setNextSlot] = useState<FollowUpSlot | null>(null);
  const [nextFollowUpChoice, setNextFollowUpChoice] = useState<'yes' | 'no'>('yes');
  const [busy, setBusy] = useState(false);

  useEffect(() => {
    setMilestoneIds([]);
    setCaseDetail(null);
    if (!/^\d+$/.test(caseChoice)) return;
    let active = true;
    void api<CaseDetail>(`/api/doctor-workspace/cases/${caseChoice}`)
      .then((d) => { if (active && d.header.caseId === Number(caseChoice)) setCaseDetail(d); })
      .catch(() => { if (active) setCaseDetail(null); });
    return () => { active = false; };
  }, [caseChoice]);

  const fulfillable = followUps.filter((f) =>
    f.status === 'Scheduled' && f.bookedAppointmentId === appointmentId);
  const activePreset = presets.find((p) => p.key === presetKey) ?? null;
  const nextDueUtc = customDate.trim() ? safeCairoUtc(customDate) : (activePreset?.dueAtUtc ?? null);
  const pendingMilestones = caseDetail?.milestones.filter((m) => m.status === 'Pending') ?? [];

  useEffect(() => {
    setNextSlots(null); setNextSlot(null);
  }, [presetKey, customDate]);

  async function previewNext() {
    if (!nextDueUtc) { showToast(t.followUpInvalid); return; }
    if (doctorId <= 0 || clinicId <= 0) { showToast(t.followUpInvalid); return; }
    setBusy(true);
    try {
      setNextSlots(await fetchAvailableSlots(doctorId, clinicId, nextDueUtc));
      setNextSlot(null);
    } catch (e) { showToast(caseErrorText(t, e)); }
    finally { setBusy(false); }
  }

  async function submit() {
    const payload: WrapUpRequest = {};
    if (caseChoice === 'new') {
      if (!newTitle.trim()) { showToast(t.caseLabelInvalid); return; }
      payload.newCaseTitle = newTitle.trim();
      payload.casePriority = newPriority;
      payload.caseSummary = newSummary;
      payload.caseOngoingPlan = newPlan;
    } else if (/^\d+$/.test(caseChoice)) {
      payload.caseId = Number(caseChoice);
    }
    if (noteEditable && noteBody.trim()) {
      payload.noteBody = noteBody;
      payload.noteVersion = noteVersion;
      payload.finalizeNote = finalize;
    } else if (finalize && noteExists && noteStatus === 'Draft') {
      payload.noteVersion = noteVersion;
      payload.finalizeNote = true;
    }
    if (milestoneIds.length > 0) payload.completeMilestoneIds = milestoneIds;
    if (fulfillId) payload.fulfillFollowUpId = Number(fulfillId);
    if (nextFollowUpChoice === 'yes' && nextPlan.trim()) {
      if (!nextDueUtc) { showToast(t.followUpInvalid); return; }
      payload.nextFollowUpPlan = nextPlan.trim();
      payload.nextFollowUpDueAtUtc = nextDueUtc;
      if (nextSlot) payload.nextFollowUpBookNow = { sessionId: nextSlot.sessionId, startMinutes: nextSlot.startMinutes };
    }
    setBusy(true);
    try {
      await post(`/api/doctor-workspace/appointments/${appointmentId}/wrap-up`, payload);
      showToast(t.wrapUpDone);
      setCaseChoice(''); setNewTitle(''); setNewSummary(''); setNewPlan('');
      setMilestoneIds([]); setFulfillId(''); setFinalize(false);
      setNextPlan(''); setCustomDate(''); setNextSlots(null); setNextSlot(null); setNextFollowUpChoice('yes');
      await Promise.resolve(onDone());
    } catch (e) {
      showToast(caseErrorText(t, e));
    } finally { setBusy(false); }
  }

  return (
    <section className="card stack wrap-up" aria-label={t.visitWrapUp}>
      <h3>{t.visitWrapUp}</h3>
      <p className="muted">{t.wrapUpHint}</p>
      <label htmlFor="wrapup-case">{t.wrapUpCase}
        <select id="wrapup-case" value={caseChoice} onChange={(e) => setCaseChoice(e.target.value)}>
          <option value="">{t.wrapUpNoCase}</option>
          <option value="new">{t.wrapUpNewCase}</option>
          {cases.filter((c) => c.status !== 'Closed').map((c) => (
            <option key={c.caseId} value={c.caseId}>#{c.caseId} · {c.title}</option>
          ))}
        </select>
      </label>
      {caseChoice === 'new' && (
        <div className="stack">
          <label htmlFor="wrapup-new-title">{t.wrapUpNewCaseTitle}
            <input id="wrapup-new-title" maxLength={120} value={newTitle} dir="auto"
              onChange={(e) => setNewTitle(e.target.value)} />
          </label>
          <div className="grid two">
            <label htmlFor="wrapup-new-priority">{t.casePriorityLabel}
              <select id="wrapup-new-priority" value={newPriority} onChange={(e) => setNewPriority(e.target.value)}>
                <option value="Routine">{casePriorityLabel('Routine', t)}</option>
                <option value="Watch">{casePriorityLabel('Watch', t)}</option>
                <option value="PriorityFollowUp">{casePriorityLabel('PriorityFollowUp', t)}</option>
              </select>
            </label>
            <label htmlFor="wrapup-new-summary">{t.wrapUpCaseSummary}
              <input id="wrapup-new-summary" maxLength={4000} value={newSummary} dir="auto"
                onChange={(e) => setNewSummary(e.target.value)} />
            </label>
          </div>
          <label htmlFor="wrapup-new-plan">{t.wrapUpCasePlan}
            <textarea id="wrapup-new-plan" rows={2} maxLength={4000} value={newPlan} dir="auto"
              onChange={(e) => setNewPlan(e.target.value)} />
          </label>
        </div>
      )}

      {fulfillable.length > 0 && (
        <label htmlFor="wrapup-fulfill">{t.wrapUpFulfillFollowUp}
          <select id="wrapup-fulfill" value={fulfillId} onChange={(e) => setFulfillId(e.target.value)}>
            <option value="">—</option>
            {fulfillable.map((f) => (
              <option key={f.id} value={f.id}>#{f.id} · {cairoDateTime(f.dueAtUtc, lang)}</option>
            ))}
          </select>
        </label>
      )}

      {pendingMilestones.length > 0 && (
        <fieldset className="check-group">
          <legend>{t.wrapUpCompleteMilestones}</legend>
          {pendingMilestones.map((m) => (
            <label key={m.milestoneId} className="row">
              <input type="checkbox" checked={milestoneIds.includes(m.milestoneId)}
                onChange={(e) => setMilestoneIds((prev) => e.target.checked
                  ? [...prev, m.milestoneId] : prev.filter((id) => id !== m.milestoneId))} />
              <span>{m.title} · {cairoDateLabel(m.targetDate, lang)}</span>
            </label>
          ))}
        </fieldset>
      )}

      <label className="row">
        <input type="checkbox" checked={finalize} disabled={!noteEditable && !(noteExists && noteStatus === 'Draft')}
          onChange={(e) => setFinalize(e.target.checked)} />
        <span>{t.wrapUpFinalizeNote}</span>
      </label>

      <h4>{t.wrapUpNextFollowUp}</h4>
      <div className="choice-grid wrapup-followup-choice">
        <button type="button" className={`choice ${nextFollowUpChoice === 'yes' ? 'active' : ''}`}
          aria-pressed={nextFollowUpChoice === 'yes'} disabled={busy}
          onClick={() => setNextFollowUpChoice('yes')}>
          <strong>{t.wrapUpAddFollowUp}</strong><small>{t.wrapUpAddFollowUpHint}</small>
        </button>
        <button type="button" className={`choice ${nextFollowUpChoice === 'no' ? 'active' : ''}`}
          aria-pressed={nextFollowUpChoice === 'no'} disabled={busy}
          onClick={() => { setNextFollowUpChoice('no'); setNextPlan(''); setCustomDate(''); setNextSlots(null); setNextSlot(null); }}>
          <strong>{t.wrapUpNoFollowUp}</strong><small>{t.wrapUpNoFollowUpHint}</small>
        </button>
      </div>
      {nextFollowUpChoice === 'yes' ? <>
        <div className="row wrap-row">
          {presets.map((p) => (
            <button type="button" key={p.key}
              className={`btn small ${!customDate && presetKey === p.key ? '' : 'outline'}`}
              onClick={() => { setPresetKey(p.key); setCustomDate(''); }}>
              {presetKeyLabel(p.key, t)} · {cairoDateLabel(p.date, lang)}
            </button>
          ))}
        </div>
        <label htmlFor="wrapup-next-custom">{t.followUpCustomDate}
          <input id="wrapup-next-custom" type="datetime-local" value={customDate}
            onChange={(e) => setCustomDate(e.target.value)} />
        </label>
        <label htmlFor="wrapup-next-plan">{t.followUpNextPlan}
          <textarea id="wrapup-next-plan" rows={2} maxLength={1000} value={nextPlan} dir="auto"
            onChange={(e) => setNextPlan(e.target.value)} />
        </label>
        <div className="row wrap-row">
          <button type="button" className="btn small outline" disabled={busy || !nextDueUtc}
            onClick={() => void previewNext()}>{t.followUpPreviewSlots}</button>
        </div>
        <SlotPicker t={t} lang={lang} slots={nextSlots} selected={nextSlot} onSelect={setNextSlot} />
      </> : <p className="notice wrapup-no-followup" role="status">{t.wrapUpNoFollowUpSelected}</p>}
      <div className="row wrap-row">
        <button type="button" className="btn" disabled={busy} onClick={() => void submit()}>
          {t.wrapUpSubmit}
        </button>
      </div>
    </section>
  );
}
