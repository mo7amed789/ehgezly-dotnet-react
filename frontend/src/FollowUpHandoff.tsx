import { useCallback, useEffect, useState } from 'react';
import { api, post, type Clinic, type FollowUpSlot, type PatientFollowUp, type ReceptionFollowUp } from './api';
import type { Dict, Lang } from './i18n';
import { cairoDateTime, caseErrorText, followUpBadge, followUpLabel } from './caseHelpers';
import { SlotPicker } from './DoctorVisitSupport';

export function PatientFollowUpsCard({ t, lang, showToast, refresh }: {
  t: Dict; lang: Lang; showToast: (m: string) => void; refresh: () => Promise<void>;
}) {
  const [items, setItems] = useState<PatientFollowUp[] | null>(null);
  const [openId, setOpenId] = useState<number | null>(null);
  const [slots, setSlots] = useState<FollowUpSlot[] | null>(null);
  const [selected, setSelected] = useState<FollowUpSlot | null>(null);
  const [busy, setBusy] = useState(false);

  const load = useCallback(async () => {
    try { setItems(await api<PatientFollowUp[]>('/api/patients/me/follow-ups')); }
    catch { setItems([]); }
  }, []);
  useEffect(() => { void load(); }, [load]);

  async function openSlots(item: PatientFollowUp) {
    setBusy(true);
    try {
      const data = await api<{ followUpId: number; slots: FollowUpSlot[] }>(
        `/api/patients/me/follow-ups/${item.followUpId}/slots`);
      if (data.followUpId !== item.followUpId) return;
      setOpenId(item.followUpId);
      setSlots(data.slots);
      setSelected(null);
    } catch (e) {
      showToast(caseErrorText(t, e));
    } finally { setBusy(false); }
  }

  async function book(item: PatientFollowUp) {
    if (!selected) { showToast(t.followUpPickSlot); return; }
    setBusy(true);
    try {
      await post(`/api/patients/me/follow-ups/${item.followUpId}/book`, {
        sessionId: selected.sessionId, startMinutes: selected.startMinutes,
      });
      showToast(t.followUpSelfBooked);
      setOpenId(null); setSlots(null); setSelected(null);
      await load();
      await refresh();
    } catch (e) {
      showToast(caseErrorText(t, e));
      await load();
    } finally { setBusy(false); }
  }

  if (!items || items.length === 0) return null;
  return (
    <section className="card stack patient-followups" aria-label={t.myFollowUps}>
      <div className="between wrap-row">
        <h2>{t.myFollowUps}</h2>
        <small className="muted">{t.myFollowUpsHint}</small>
      </div>
      {items.map((item) => {
        const schedulable = (item.status === 'NeedsScheduling' || item.status === 'NeedsRescheduling') &&
          item.linkedAppointmentId === null;
        return (
          <div key={item.followUpId} className={`receipt stack tight ${item.status === 'NeedsRescheduling' ? 'overdue' : ''}`}>
            <div className="between wrap-row">
              <div>
                <strong>{item.doctorName}</strong>
                <div className="muted">{item.clinicName}</div>
                <small>{t.followUpRecommendedDate}: {cairoDateTime(item.recommendedAtUtc, lang)} · {t.timezoneCairo}</small>
              </div>
              <div className="row wrap-row tight-row">
                <span className={`badge ${followUpBadge(item.status)}`}>{followUpLabel(item.status, t)}</span>
                {item.linkedAppointmentId !== null && (
                  <span className="badge info-badge">{t.followUpBookedAppointment} #{item.linkedAppointmentId}</span>
                )}
              </div>
            </div>
            {schedulable && (
              <div className="row wrap-row">
                <button type="button" className="btn small" disabled={busy}
                  onClick={() => void openSlots(item)}>{t.bookFollowUpBtn}</button>
              </div>
            )}
            {openId === item.followUpId && (
              <div className="stack tight">
                <small className="muted">{t.followUpSelfHint} · {t.timezoneCairo}</small>
                <SlotPicker t={t} lang={lang} slots={slots} selected={selected} onSelect={setSelected} />
                {selected && (
                  <div className="row">
                    <button type="button" className="btn small" disabled={busy}
                      onClick={() => void book(item)}>{t.followUpBookNow}</button>
                  </div>
                )}
              </div>
            )}
          </div>
        );
      })}
    </section>
  );
}

export function ReceptionFollowUpQueue({ t, lang, clinics, showToast, refresh }: {
  t: Dict; lang: Lang; clinics: Clinic[]; showToast: (m: string) => void; refresh: () => Promise<void>;
}) {
  const [rows, setRows] = useState<ReceptionFollowUp[] | null>(null);
  const [error, setError] = useState(false);
  const [openId, setOpenId] = useState<number | null>(null);
  const [slots, setSlots] = useState<FollowUpSlot[] | null>(null);
  const [selected, setSelected] = useState<FollowUpSlot | null>(null);
  const [busy, setBusy] = useState(false);

  const load = useCallback(async () => {
    setError(false);
    try { setRows(await api<ReceptionFollowUp[]>('/api/reception/follow-ups')); }
    catch { setRows([]); setError(true); }
  }, []);
  useEffect(() => { void load(); }, [load]);

  async function openSlots(row: ReceptionFollowUp) {
    setBusy(true);
    try {
      const data = await api<{ followUpId: number; slots: FollowUpSlot[] }>(
        `/api/reception/follow-ups/${row.followUpId}/slots`);
      if (data.followUpId !== row.followUpId) return;
      setOpenId(row.followUpId);
      setSlots(data.slots);
      setSelected(null);
    } catch (e) {
      showToast(caseErrorText(t, e));
    } finally { setBusy(false); }
  }

  async function book(row: ReceptionFollowUp) {
    if (!selected) { showToast(t.followUpPickSlot); return; }
    setBusy(true);
    try {
      await post(`/api/reception/follow-ups/${row.followUpId}/book`, {
        sessionId: selected.sessionId, startMinutes: selected.startMinutes,
      });
      showToast(t.followUpBookSuccess);
      setOpenId(null); setSlots(null); setSelected(null);
      await load();
      await refresh();
    } catch (e) {
      showToast(caseErrorText(t, e));
      await load();
    } finally { setBusy(false); }
  }

  const clinicName = (clinicId: number) =>
    clinics.find((c) => c.id === clinicId)?.name ?? `#${clinicId}`;

  return (
    <section className="stack followup-queue" aria-label={t.followUpQueue}>
      <div className="between wrap-row">
        <div>
          <h1>{t.followUpQueue}</h1>
          <p className="muted">{t.followUpQueueHint}</p>
        </div>
        <button type="button" className="btn small outline" onClick={() => void load()} disabled={busy}>
          {t.wsRefreshCases}
        </button>
      </div>
      <p className="privacy-note">{t.followUpPrivacyNote}</p>
      {error && <div className="card empty" role="alert">{t.overviewFailed}</div>}
      {!rows ? <div className="card empty" role="status">{t.loading}</div>
        : rows.length === 0 ? <p className="card empty">{t.followUpQueueEmpty}</p>
          : rows.map((row) => (
            <article key={row.followUpId} className={`card stack tight queue-row ${row.status === 'MissedAppointment' ? 'overdue' : ''}`}>
              <div className="between wrap-row">
                <div>
                  <strong>{row.patientName}</strong>
                  {row.patientPhone && <span className="muted"> · {row.patientPhone}</span>}
                  <div className="muted">{row.doctorName} · {clinicName(row.clinicId)}</div>
                  <small>{t.followUpRecommendedDate}: {cairoDateTime(row.recommendedAtUtc, lang)} · {t.timezoneCairo}</small>
                </div>
                <div className="row wrap-row tight-row">
                  <span className={`badge ${followUpBadge(row.status)}`}>{followUpLabel(row.status, t)}</span>
                  {row.linkedAppointmentId !== null && (
                    <span className="badge info-badge">{t.followUpBookedAppointment} #{row.linkedAppointmentId}</span>
                  )}
                </div>
              </div>
              {(row.status === 'NeedsScheduling' || row.status === 'NeedsRescheduling' ||
                row.status === 'MissedAppointment') && row.linkedAppointmentId === null && (
                <div className="row wrap-row">
                  <button type="button" className="btn small" disabled={busy}
                    onClick={() => void openSlots(row)}>{t.followUpFindSlots}</button>
                </div>
              )}
              {openId === row.followUpId && (
                <div className="stack tight">
                  <SlotPicker t={t} lang={lang} slots={slots} selected={selected} onSelect={setSelected} />
                  {selected && (
                    <div className="row">
                      <button type="button" className="btn small" disabled={busy}
                        onClick={() => void book(row)}>{t.followUpBookNow}</button>
                    </div>
                  )}
                </div>
              )}
            </article>
          ))}
    </section>
  );
}
