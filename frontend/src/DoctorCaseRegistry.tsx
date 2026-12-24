import { useCallback, useEffect, useRef, useState } from 'react';
import {
  api, post, put,
  type CaseDetail, type CaseListResponse, type CaseMilestone, type DoctorTimeline,
} from './api';
import type { Dict, Lang } from './i18n';
import {
  cairoDateLabel, cairoDateTime, cairoTime,
  caseErrorText, caseEventLabel, casePriorityBadge, casePriorityLabel,
  caseStatusBadge, caseStatusLabel, followUpLabel, milestoneStatusLabel,
} from './caseHelpers';
import { cairoToday } from './time';
import { useConfirm } from './components/ConfirmDialog';

export interface DoctorCaseRegistryProps {
  t: Dict;
  lang: Lang;
  showToast: (m: string) => void;
  onOpenPatient: (patientId: number, appointmentId?: number) => void;
  onRefreshWorkspace: () => Promise<void> | void;
  initialCaseId?: number | null;
}

export function DoctorCaseRegistry(props: DoctorCaseRegistryProps) {
  const { t, lang, showToast, onOpenPatient, onRefreshWorkspace, initialCaseId } = props;
  const confirm = useConfirm();
  const [filters, setFilters] = useState({ clinicId: '', status: '', priority: '', q: '' });
  const [query, setQuery] = useState('');
  const [list, setList] = useState<CaseListResponse | null>(null);
  const [listLoading, setListLoading] = useState(true);
  const [listError, setListError] = useState(false);

  const [selectedId, setSelectedId] = useState<number | null>(null);
  const [detail, setDetail] = useState<CaseDetail | null>(null);
  const [detailLoading, setDetailLoading] = useState(false);
  const [detailError, setDetailError] = useState(false);
  const [patientTimeline, setPatientTimeline] = useState<DoctorTimeline | null>(null);

  const [title, setTitle] = useState('');
  const [priority, setPriority] = useState('Routine');
  const [status, setStatus] = useState('Open');
  const [summary, setSummary] = useState('');
  const [ongoingPlan, setOngoingPlan] = useState('');
  const [version, setVersion] = useState(1);

  const [closeOutcome, setCloseOutcome] = useState('');
  const [reopenReason, setReopenReason] = useState('');

  const [mTitle, setMTitle] = useState('');
  const [mDesc, setMDesc] = useState('');
  const [mTarget, setMTarget] = useState(cairoToday());
  const [mLinkAppointment, setMLinkAppointment] = useState('');

  const [linkEncounterId, setLinkEncounterId] = useState('');
  const [linkNoteId, setLinkNoteId] = useState('');
  const [linkFollowUpId, setLinkFollowUpId] = useState('');
  const [busy, setBusy] = useState(false);

  useEffect(() => {
    const timer = window.setTimeout(() => setQuery(filters.q.trim()), 250);
    return () => window.clearTimeout(timer);
  }, [filters.q]);

  const listRequestRef = useRef(0);
  const loadCases = useCallback(async () => {
    const requestId = ++listRequestRef.current;
    setListLoading(true);
    setListError(false);
    try {
      const params = new URLSearchParams();
      if (filters.clinicId) params.set('clinicId', filters.clinicId);
      if (filters.status) params.set('status', filters.status);
      if (filters.priority) params.set('priority', filters.priority);
      if (query) params.set('q', query);
      const qs = params.toString();
      const data = await api<CaseListResponse>(`/api/doctor-workspace/cases${qs ? `?${qs}` : ''}`);
      if (requestId !== listRequestRef.current) return;
      setList(data);
    } catch (e) {
      if (requestId !== listRequestRef.current) return;
      setListError(true);
      showToast(caseErrorText(t, e));
    } finally {
      if (requestId === listRequestRef.current) setListLoading(false);
    }
  }, [filters.clinicId, filters.status, filters.priority, query, showToast, t]);

  useEffect(() => { void loadCases(); }, [loadCases]);

  useEffect(() => {
    if (initialCaseId) setSelectedId(initialCaseId);
  }, [initialCaseId]);

  const detailRequestRef = useRef(0);
  const loadDetail = useCallback(async (caseId: number) => {
    const requestId = ++detailRequestRef.current;
    setDetailLoading(true);
    setDetailError(false);
    try {
      const data = await api<CaseDetail>(`/api/doctor-workspace/cases/${caseId}`);
      // Stale/identity guard: never show or edit another case's data (H3).
      if (requestId !== detailRequestRef.current || data.header.caseId !== caseId) return;
      setDetail(data);
      setTitle(data.header.title);
      setPriority(data.header.priority);
      setStatus(data.header.status === 'Closed' ? 'Open' : data.header.status);
      setSummary(data.header.summary);
      setOngoingPlan(data.header.ongoingPlan);
      setVersion(data.header.version);
      setCloseOutcome('');
      setReopenReason('');
      setLinkEncounterId('');
      setLinkNoteId('');
      setLinkFollowUpId('');
      const timeline = await api<DoctorTimeline>(`/api/doctor-workspace/patients/${data.header.patientId}/timeline`);
      if (requestId !== detailRequestRef.current
        || timeline.patient.id !== data.header.patientId) return;
      setPatientTimeline(timeline);
    } catch (e) {
      if (requestId !== detailRequestRef.current) return;
      setDetailError(true);
      setDetail(null);
      setPatientTimeline(null);
      showToast(caseErrorText(t, e));
    } finally {
      if (requestId === detailRequestRef.current) setDetailLoading(false);
    }
  }, [showToast, t]);

  useEffect(() => {
    if (selectedId === null) { setDetail(null); return; }
    void loadDetail(selectedId);
  }, [selectedId, loadDetail]);

  async function refreshAll(caseId?: number | null) {
    await loadCases();
    if (caseId) await loadDetail(caseId);
    await Promise.resolve(onRefreshWorkspace());
  }

  async function runAction(fn: () => Promise<unknown>, message?: string) {
    setBusy(true);
    try {
      await fn();
      if (message) showToast(message);
      await refreshAll(selectedId);
      return true;
    } catch (e) {
      showToast(caseErrorText(t, e));
      return false;
    } finally {
      setBusy(false);
    }
  }

  async function saveHeader() {
    if (!detail || !title.trim()) { showToast(t.caseLabelInvalid); return; }
    await runAction(() => put(`/api/doctor-workspace/cases/${detail.header.caseId}`, {
      version, title: title.trim(), priority, summary, ongoingPlan, status,
    }), t.caseSaved);
  }

  async function closeSelected() {
    if (!detail) return;
    if (!closeOutcome.trim()) { showToast(t.caseOutcomeRequired); return; }
    if (!await confirm({ title: t.closeCase, message: t.closeCaseConfirm, confirmLabel: t.closeCase, danger: true })) return;
    await runAction(() => post(`/api/doctor-workspace/cases/${detail.header.caseId}/close`, {
      version, outcome: closeOutcome.trim(),
    }), t.caseClosed);
  }

  async function reopenSelected() {
    if (!detail) return;
    await runAction(() => post(`/api/doctor-workspace/cases/${detail.header.caseId}/reopen`, {
      version, reason: reopenReason.trim() || null,
    }), t.caseReopened);
  }

  async function addMilestone() {
    if (!detail) return;
    if (!mTitle.trim() || !mTarget) { showToast(t.milestoneInvalid); return; }
    const ok = await runAction(() => post(`/api/doctor-workspace/cases/${detail.header.caseId}/milestones`, {
      title: mTitle.trim(), description: mDesc.trim() || null, targetDate: mTarget,
      linkedAppointmentId: mLinkAppointment ? Number(mLinkAppointment) : null,
    }));
    if (ok) { setMTitle(''); setMDesc(''); setMLinkAppointment(''); }
  }

  async function setMilestoneStatus(milestone: CaseMilestone, nextStatus: string) {
    if (!detail) return;
    await runAction(() => put(
      `/api/doctor-workspace/cases/${detail.header.caseId}/milestones/${milestone.milestoneId}`,
      { status: nextStatus }));
  }

  async function linkEncounter() {
    if (!detail || !linkEncounterId) return;
    const ok = await runAction(() => post(
      `/api/doctor-workspace/cases/${detail.header.caseId}/links/encounters`,
      { appointmentId: Number(linkEncounterId) }), t.caseLinked);
    if (ok) setLinkEncounterId('');
  }

  async function linkNote() {
    if (!detail || !linkNoteId) return;
    const ok = await runAction(() => post(
      `/api/doctor-workspace/cases/${detail.header.caseId}/links/notes`,
      { noteId: Number(linkNoteId) }), t.caseLinked);
    if (ok) setLinkNoteId('');
  }

  async function linkFollowUp() {
    if (!detail || !linkFollowUpId) return;
    const ok = await runAction(() => post(
      `/api/doctor-workspace/cases/${detail.header.caseId}/links/follow-ups`,
      { followUpId: Number(linkFollowUpId) }), t.caseLinked);
    if (ok) setLinkFollowUpId('');
  }

  const unlinkedEncounters = patientTimeline && detail
    ? patientTimeline.encounters.filter((e) => !detail.encounters.some((x) => x.appointmentId === e.appointmentId))
    : [];
  const unlinkedNotes = patientTimeline && detail
    ? patientTimeline.notes.filter((n) => !detail.notes.some((x) => x.noteId === n.noteId) &&
        (n.careCaseId === null || n.careCaseId === detail.header.caseId))
    : [];
  const unlinkedFollowUps = patientTimeline && detail
    ? patientTimeline.followUps.filter((f) => !detail.followUps.some((x) => x.id === f.id) &&
        (f.caseId === null || f.caseId === detail.header.caseId))
    : [];

  const selectedHeader = detail?.header;
  const activeCase = selectedHeader && selectedHeader.status !== 'Closed';

  return (
    <section className="stack case-registry" aria-label={t.wsCaseRegistry}>
      <div className="between wrap-row">
        <div>
          <h2>{t.wsCaseRegistry}</h2>
          <small className="muted">{t.casePriorityHint}</small>
        </div>
        <button type="button" className="btn small outline" onClick={() => void loadCases()} disabled={listLoading}>
          {t.wsRefreshCases}
        </button>
      </div>

      <div className="case-filters">
        <label>
          <span>{t.wsCaseSearch}</span>
          <input value={filters.q} placeholder={t.wsCaseSearchPlaceholder} maxLength={100}
            onChange={(e) => setFilters({ ...filters, q: e.target.value })} />
        </label>
        <label>
          <span>{t.wsFilterStatus}</span>
          <select value={filters.status} onChange={(e) => setFilters({ ...filters, status: e.target.value })}>
            <option value="">{t.wsAllStatuses}</option>
            <option value="AttentionRequired">{t.wsAttentionRequired}</option>
            <option value="Open">{caseStatusLabel('Open', t)}</option>
            <option value="Monitoring">{caseStatusLabel('Monitoring', t)}</option>
            <option value="NeedsFollowUp">{caseStatusLabel('NeedsFollowUp', t)}</option>
            <option value="Closed">{caseStatusLabel('Closed', t)}</option>
          </select>
        </label>
        <label>
          <span>{t.wsFilterPriority}</span>
          <select value={filters.priority} onChange={(e) => setFilters({ ...filters, priority: e.target.value })}>
            <option value="">{t.wsAllPriorities}</option>
            <option value="Routine">{casePriorityLabel('Routine', t)}</option>
            <option value="Watch">{casePriorityLabel('Watch', t)}</option>
            <option value="PriorityFollowUp">{casePriorityLabel('PriorityFollowUp', t)}</option>
          </select>
        </label>
        <label>
          <span>{t.wsFilterClinic}</span>
          <select value={filters.clinicId} onChange={(e) => setFilters({ ...filters, clinicId: e.target.value })}>
            <option value="">{t.wsAllClinics}</option>
            {(list?.clinics ?? []).map((c) => (
              <option key={c.clinicId} value={c.clinicId}>{c.clinicName}</option>
            ))}
          </select>
        </label>
      </div>

      {listLoading && !list ? <div className="card empty" role="status">{t.loading}</div>
        : listError && !list ? <div className="card empty" role="alert">{t.overviewFailed}</div>
        : list && (list.items.length === 0 ? <p className="muted">{t.wsNoCasesMatch}</p> : (
          <div className="case-list">
            {list.items.map((item) => (
              <article key={item.caseId} className={`card case-row ${item.needsAttention ? 'attention' : ''} ${selectedId === item.caseId ? 'active' : ''}`}>
                <div className="case-row-main">
                  <div>
                    <strong>{item.patientName}</strong>
                    <small className="muted"> · {item.clinicName}</small>
                    <div className="wrap-text">{item.title}</div>
                    <div className="row wrap-row tight-row">
                      <span className={`badge ${caseStatusBadge(item.status)}`}>{caseStatusLabel(item.status, t)}</span>
                      <span className={`badge ${casePriorityBadge(item.priority)}`}>{casePriorityLabel(item.priority, t)}</span>
                      {item.needsAttention && <span className="badge danger-badge">{t.caseAttention}</span>}
                      {item.hasOverdueFollowUp && <span className="badge danger-badge">{t.caseOverdueFollowUp}</span>}
                      {item.hasMissedFollowUp && <span className="badge danger-badge">{t.caseMissedFollowUp}</span>}
                      {item.hasOverdueMilestone && <span className="badge warn">{t.caseOverdueMilestone}</span>}
                    </div>
                    <div className="case-row-meta">
                      <span>{t.caseLastVisit}: {item.lastVisitDate ? cairoDateLabel(item.lastVisitDate, lang) : '—'}</span>
                      <span>{t.caseNextFollowUp}: {item.nextFollowUpDueAtUtc ? cairoDateTime(item.nextFollowUpDueAtUtc, lang) : t.caseNoNextFollowUp}</span>
                      <span>{t.casePendingMilestones}: {item.pendingMilestoneCount}</span>
                    </div>
                  </div>
                  <div className="row wrap-row">
                    <button type="button" className="btn small outline" onClick={() => onOpenPatient(item.patientId)}>
                      {t.openChart}
                    </button>
                    <button type="button" className="btn small" onClick={() => setSelectedId(item.caseId)}>
                      {t.caseOpenThread}
                    </button>
                  </div>
                </div>
              </article>
            ))}
          </div>
        ))}

      {selectedId !== null && (
        <div className="stack case-thread" aria-label={t.caseThread}>
          <div className="between wrap-row">
            <h3>{t.caseThread}{detail ? `: ${detail.header.patientName}` : ''}</h3>
            <button type="button" className="btn small light" onClick={() => { setSelectedId(null); setDetail(null); }}>
              {t.caseReturnToWorklist}
            </button>
          </div>
          {detailLoading && !detail ? <div className="card empty" role="status">{t.loading}</div>
            : detailError || !detail ? <div className="card empty" role="alert">{t.caseThreadLoadFailed}</div>
            : (
              <div className="stack">
                <section className="card stack">
                  <div className="between wrap-row">
                    <h4>{t.caseHeader} · #{detail.header.caseId}</h4>
                    <div className="row wrap-row tight-row">
                      <span className={`badge ${caseStatusBadge(detail.header.status)}`}>
                        {caseStatusLabel(detail.header.status, t)}
                      </span>
                      <span className={`badge ${casePriorityBadge(detail.header.priority)}`}>
                        {casePriorityLabel(detail.header.priority, t)}
                      </span>
                      <small className="muted">{t.caseVersion}: {detail.header.version}</small>
                    </div>
                  </div>
                  <div className="case-row-meta">
                    <span>{detail.header.patientName}{detail.header.patientPhone ? ` · ${detail.header.patientPhone}` : ''}</span>
                    <span>{detail.header.clinicName}</span>
                    <span>{t.caseReopenCount}: {detail.header.reopenCount}</span>
                  </div>
                  {detail.header.status === 'Closed' && (
                    <div className="receipt stack tight">
                      <strong>{t.caseCloseOutcomeLabel}</strong>
                      <p className="wrap-text">{detail.header.closedOutcome ?? '—'}</p>
                      {detail.header.closedAtUtc && (
                        <small>{t.caseClosedOn}: {cairoDateTime(detail.header.closedAtUtc, lang)}</small>
                      )}
                    </div>
                  )}
                  {activeCase ? (
                    <div className="stack">
                      <label htmlFor="case-title">{t.caseLabel}</label>
                      <input id="case-title" maxLength={120} value={title} dir="auto"
                        onChange={(e) => setTitle(e.target.value)} />
                      <div className="grid two">
                        <label htmlFor="case-priority">{t.casePriorityLabel}
                          <select id="case-priority" value={priority} onChange={(e) => setPriority(e.target.value)}>
                            <option value="Routine">{casePriorityLabel('Routine', t)}</option>
                            <option value="Watch">{casePriorityLabel('Watch', t)}</option>
                            <option value="PriorityFollowUp">{casePriorityLabel('PriorityFollowUp', t)}</option>
                          </select>
                        </label>
                        <label htmlFor="case-status">{t.caseStatusLabel}
                          <select id="case-status" value={status} onChange={(e) => setStatus(e.target.value)}>
                            <option value="Open">{caseStatusLabel('Open', t)}</option>
                            <option value="Monitoring">{caseStatusLabel('Monitoring', t)}</option>
                            <option value="NeedsFollowUp">{caseStatusLabel('NeedsFollowUp', t)}</option>
                          </select>
                        </label>
                      </div>
                      <label htmlFor="case-summary">{t.caseSummary}</label>
                      <textarea id="case-summary" rows={3} maxLength={4000} value={summary} dir="auto"
                        onChange={(e) => setSummary(e.target.value)} />
                      <label htmlFor="case-plan">{t.caseOngoingPlan}</label>
                      <textarea id="case-plan" rows={3} maxLength={4000} value={ongoingPlan} dir="auto"
                        onChange={(e) => setOngoingPlan(e.target.value)} />
                      <div className="row wrap-row">
                        <button type="button" className="btn small" disabled={busy || !title.trim()}
                          onClick={() => void saveHeader()}>{t.caseSaveHeader}</button>
                      </div>
                      <hr className="sep" />
                      <label htmlFor="case-outcome">{t.caseCloseOutcome}</label>
                      <textarea id="case-outcome" rows={2} maxLength={2000} value={closeOutcome} dir="auto"
                        placeholder={t.caseCloseOutcomeHint}
                        onChange={(e) => setCloseOutcome(e.target.value)} />
                      <div className="row wrap-row">
                        <button type="button" className="btn small danger"
                          disabled={busy || !closeOutcome.trim()}
                          onClick={() => void closeSelected()}>{t.closeCase}</button>
                      </div>
                    </div>
                  ) : (
                    <div className="stack">
                      <label htmlFor="case-reopen-reason">{t.caseReopenReason}</label>
                      <textarea id="case-reopen-reason" rows={2} maxLength={2000} value={reopenReason} dir="auto"
                        onChange={(e) => setReopenReason(e.target.value)} />
                      <div className="row wrap-row">
                        <button type="button" className="btn small" disabled={busy}
                          onClick={() => void reopenSelected()}>{t.caseReopen}</button>
                      </div>
                    </div>
                  )}
                </section>

                <section className="card stack">
                  <div className="between wrap-row">
                    <h4>{t.caseMilestones}</h4>
                    <small className="muted">{detail.milestones.filter((m) => m.status === 'Pending').length} {t.caseMilestonePending}</small>
                  </div>
                  {detail.milestones.length === 0 ? <p className="muted">{t.caseNoMilestones}</p> : (
                    <div className="stack tight">
                      {detail.milestones.map((m) => (
                        <div className={`receipt stack tight ${m.isOverdue ? 'overdue' : ''}`} key={m.milestoneId}>
                          <div className="between wrap-row">
                            <strong className="wrap-text">{m.title}</strong>
                            <div className="row wrap-row tight-row">
                              <span className={`badge ${m.status === 'Completed' ? '' : m.status === 'Cancelled' ? 'danger-badge' : m.isOverdue ? 'danger-badge' : 'warn'}`}>
                                {milestoneStatusLabel(m.status, t)}
                              </span>
                              {m.isOverdue && <span className="badge danger-badge">{t.caseOverdueMilestone}</span>}
                            </div>
                          </div>
                          {m.description && <p className="wrap-text muted">{m.description}</p>}
                          <small>{t.caseMilestoneTarget}: {cairoDateLabel(m.targetDate, lang)}
                            {m.linkedAppointmentId ? ` · ${t.caseMilestoneLinkedVisit} #${m.linkedAppointmentId}` : ''}
                            {m.completedAtUtc ? ` · ${cairoDateTime(m.completedAtUtc, lang)}` : ''}
                          </small>
                          {activeCase && m.status === 'Pending' && (
                            <div className="row wrap-row">
                              <button type="button" className="btn small" disabled={busy}
                                onClick={() => void setMilestoneStatus(m, 'Completed')}>{t.caseMilestoneComplete}</button>
                              <button type="button" className="btn small light" disabled={busy}
                                onClick={() => void setMilestoneStatus(m, 'Cancelled')}>{t.caseMilestoneCancel}</button>
                            </div>
                          )}
                        </div>
                      ))}
                    </div>
                  )}
                  {activeCase && (
                    <form className="stack" onSubmit={(e) => { e.preventDefault(); void addMilestone(); }}>
                      <div className="grid two">
                        <label htmlFor="milestone-title">{t.caseMilestoneTitle}
                          <input id="milestone-title" maxLength={200} value={mTitle} dir="auto"
                            onChange={(e) => setMTitle(e.target.value)} />
                        </label>
                        <label htmlFor="milestone-target">{t.caseMilestoneTarget}
                          <input id="milestone-target" type="date" value={mTarget}
                            onChange={(e) => setMTarget(e.target.value)} />
                        </label>
                      </div>
                      <label htmlFor="milestone-desc">{t.caseMilestoneDesc}
                        <textarea id="milestone-desc" rows={2} maxLength={1000} value={mDesc} dir="auto"
                          onChange={(e) => setMDesc(e.target.value)} />
                      </label>
                      <label htmlFor="milestone-visit">{t.caseMilestoneLinkedVisit}
                        <select id="milestone-visit" value={mLinkAppointment}
                          onChange={(e) => setMLinkAppointment(e.target.value)}>
                          <option value="">—</option>
                          {detail.encounters.map((e) => (
                            <option key={e.appointmentId} value={e.appointmentId}>
                              #{e.appointmentId} · {cairoDateLabel(e.date, lang)}
                            </option>
                          ))}
                        </select>
                      </label>
                      <div className="row">
                        <button type="submit" className="btn small" disabled={busy || !mTitle.trim() || !mTarget}>
                          {t.caseMilestoneAdd}
                        </button>
                      </div>
                    </form>
                  )}
                </section>

                {activeCase && (
                  <section className="card stack">
                    <h4>{t.caseLink}</h4>
                    <div className="grid two">
                      {unlinkedEncounters.length > 0 && (
                        <div className="row wrap-row">
                          <select aria-label={t.caseLinkEncounter} value={linkEncounterId}
                            onChange={(e) => setLinkEncounterId(e.target.value)}>
                            <option value="">{t.caseLinkEncounter}</option>
                            {unlinkedEncounters.map((e) => (
                              <option key={e.appointmentId} value={e.appointmentId}>
                                #{e.appointmentId} · {cairoDateLabel(e.date, lang)} · {cairoTime(e.startMinutes, lang)}
                              </option>
                            ))}
                          </select>
                          <button type="button" className="btn small outline" disabled={busy || !linkEncounterId}
                            onClick={() => void linkEncounter()}>{t.caseLink}</button>
                        </div>
                      )}
                      {unlinkedNotes.length > 0 && (
                        <div className="row wrap-row">
                          <select aria-label={t.caseLinkNote} value={linkNoteId}
                            onChange={(e) => setLinkNoteId(e.target.value)}>
                            <option value="">{t.caseLinkNote}</option>
                            {unlinkedNotes.map((n) => (
                              <option key={n.noteId} value={n.noteId}>
                                #{n.noteId} · {cairoDateTime(n.createdAtUtc, lang)} · {n.status}
                              </option>
                            ))}
                          </select>
                          <button type="button" className="btn small outline" disabled={busy || !linkNoteId}
                            onClick={() => void linkNote()}>{t.caseLink}</button>
                        </div>
                      )}
                      {unlinkedFollowUps.length > 0 && (
                        <div className="row wrap-row">
                          <select aria-label={t.caseLinkFollowUp} value={linkFollowUpId}
                            onChange={(e) => setLinkFollowUpId(e.target.value)}>
                            <option value="">{t.caseLinkFollowUp}</option>
                            {unlinkedFollowUps.map((f) => (
                              <option key={f.id} value={f.id}>
                                #{f.id} · {cairoDateTime(f.dueAtUtc, lang)} · {followUpLabel(f.status, t)}
                              </option>
                            ))}
                          </select>
                          <button type="button" className="btn small outline" disabled={busy || !linkFollowUpId}
                            onClick={() => void linkFollowUp()}>{t.caseLink}</button>
                        </div>
                      )}
                    </div>
                  </section>
                )}

                <section className="card stack">
                  <h4>{t.caseTimeline}</h4>
                  {detail.timeline.length === 0 ? <p className="muted">{t.caseNoTimeline}</p> : (
                    <ol className="case-timeline">
                      {detail.timeline.map((item, index) => (
                        <CaseTimelineRow key={`${item.kind}-${index}-${item.atUtc}`} item={item} t={t} lang={lang} />
                      ))}
                    </ol>
                  )}
                </section>
              </div>
            )}
        </div>
      )}
    </section>
  );
}

function CaseTimelineRow({ item, t, lang }: { item: CaseDetail['timeline'][number]; t: Dict; lang: Lang }) {
  const s = (key: string) => (item[key] === null || item[key] === undefined ? '' : String(item[key]));
  const n = (key: string) => {
    const value = item[key];
    return typeof value === 'number' ? value : null;
  };
  let body: React.ReactNode;
  switch (item.kind) {
    case 'CaseEvent': {
      const eventType = s('eventType');
      const fromStatus = s('fromStatus');
      const toStatus = s('toStatus');
      const fromPriority = s('fromPriority');
      const toPriority = s('toPriority');
      const outcome = s('outcome');
      body = (
        <>
          <strong>{caseEventLabel(eventType, t)}</strong>
          {fromStatus && toStatus && <span> · {caseStatusLabel(fromStatus, t)} → {caseStatusLabel(toStatus, t)}</span>}
          {fromPriority && toPriority && <span> · {casePriorityLabel(fromPriority, t)} → {casePriorityLabel(toPriority, t)}</span>}
          {outcome && <p className="wrap-text muted">{outcome}</p>}
        </>
      );
      break;
    }
    case 'Encounter': {
      body = (
        <>
          <strong>{t.caseEncounterKind} #{n('appointmentId')}</strong>
          <span> · {cairoDateLabel(s('date'), lang)} · {cairoTime(Number(item.startMinutes ?? 0), lang)} · {s('status')}</span>
          {s('reason') && <p className="wrap-text muted">{s('reason')}</p>}
        </>
      );
      break;
    }
    case 'Note': {
      body = (
        <>
          <strong>{t.caseNoteKind} #{n('noteId')}</strong>
          <span> · {s('status')}</span>
          <p className="wrap-text">{s('body')}</p>
        </>
      );
      break;
    }
    case 'Addendum': {
      body = (
        <>
          <strong>{t.caseAddendumKind} #{n('addendumId')}</strong>
          <span> · {t.caseNoteKind} #{n('noteId')}</span>
          <p className="wrap-text">{s('body')}</p>
        </>
      );
      break;
    }
    case 'Milestone': {
      body = (
        <>
          <strong>{t.caseMilestoneKind}: {s('title')}</strong>
          <span> · {milestoneStatusLabel(s('status'), t)} · {cairoDateLabel(s('targetDate'), lang)}</span>
          {s('description') && <p className="wrap-text muted">{s('description')}</p>}
        </>
      );
      break;
    }
    case 'FollowUp': {
      const lastMissed = s('lastMissedKind');
      body = (
        <>
          <strong>{t.caseFollowUpKind} #{n('followUpId')}</strong>
          <span> · {followUpLabel(s('status'), t)} · {cairoDateTime(s('dueAtUtc'), lang)}</span>
          <p className="wrap-text muted">{s('plan')}</p>
          {lastMissed && (
            <small className="danger-text">
              {lastMissed === 'NoShow' ? t.followUpMissedNoShow : t.followUpMissedCancelled} #{n('lastMissedAppointmentId')}
            </small>
          )}
        </>
      );
      break;
    }
    case 'FollowUpEvent': {
      const from = s('fromStatus');
      const to = s('toStatus');
      body = (
        <>
          <strong>{t.caseFollowUpEventKind}: {s('eventType')}</strong>
          <span> · #{n('followUpId')}</span>
          {from && to && <span> · {followUpLabel(from, t)} → {followUpLabel(to, t)}</span>}
          {n('appointmentId') && <span> · {t.followUpBookedAppointment} #{n('appointmentId')}</span>}
        </>
      );
      break;
    }
    default:
      body = <span>{item.kind}</span>;
  }
  return (
    <li className="case-timeline-item">
      <span className="case-timeline-dot" aria-hidden="true" />
      <div>
        <small className="muted">{cairoDateTime(item.atUtc, lang)}</small>
        <div className="wrap-text">{body}</div>
      </div>
    </li>
  );
}
