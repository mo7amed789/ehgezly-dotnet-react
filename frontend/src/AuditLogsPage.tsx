import { useEffect, useRef, useState } from 'react';
import { api, type AuditLogItem, type AuditLogsResponse } from './api';
import { roleName, type Dict, type Lang } from './i18n';

// Every action has both languages; stable API codes remain visible in the details view.
const actions: Record<string, Record<Lang, string>> = {
  'auth.login': { ar: 'تسجيل الدخول', en: 'Login' },
  'auth.password_reset_requested': { ar: 'طلب إعادة تعيين كلمة المرور', en: 'Password reset requested' },
  'auth.password_reset': { ar: 'إعادة تعيين كلمة المرور', en: 'Password reset' },
  'auth.rate_limited': { ar: 'تجاوز حد محاولات المصادقة', en: 'Authentication rate limited' },
  'user.activated': { ar: 'تفعيل مستخدم', en: 'User activated' },
  'user.deactivated': { ar: 'تعطيل مستخدم', en: 'User deactivated' },
  'receptionist.created': { ar: 'إضافة موظف استقبال', en: 'Receptionist created' },
  'receptionist.activated': { ar: 'تفعيل موظف استقبال', en: 'Receptionist activated' },
  'receptionist.deactivated': { ar: 'تعطيل موظف استقبال', en: 'Receptionist deactivated' },
  'doctor.created': { ar: 'إضافة طبيب', en: 'Doctor created' },
  'doctor.activated': { ar: 'تفعيل طبيب', en: 'Doctor activated' },
  'doctor.deactivated': { ar: 'تعطيل طبيب', en: 'Doctor deactivated' },
  'assignment.created': { ar: 'إضافة ارتباط طبيب بعيادة', en: 'Assignment created' },
  'assignment.activated': { ar: 'تفعيل ارتباط طبيب بعيادة', en: 'Assignment activated' },
  'assignment.deactivated': { ar: 'تعطيل ارتباط طبيب بعيادة', en: 'Assignment deactivated' },
  'review.visibility_changed': { ar: 'تغيير ظهور تقييم', en: 'Review visibility changed' },
  'clinic.created': { ar: 'إضافة عيادة', en: 'Clinic created' },
  'specialization.created': { ar: 'إضافة تخصص', en: 'Specialization created' },
  'session.created': { ar: 'إضافة جلسة', en: 'Session created' },
  'appointment.created': { ar: 'إنشاء حجز', en: 'Appointment created' },
  'appointment.walkin_created': { ar: 'إنشاء حجز مباشر', en: 'Walk-in created' },
  'appointment.cancelled': { ar: 'إلغاء حجز', en: 'Appointment cancelled' },
  'appointment.checked_in': { ar: 'تسجيل حضور', en: 'Checked in' },
  'appointment.in_consultation': { ar: 'بدء الكشف', en: 'Consultation started' },
  'appointment.completed': { ar: 'اكتمال الكشف', en: 'Consultation completed' },
  'appointment.no_show': { ar: 'عدم الحضور', en: 'No-show recorded' },
  'appointment.rescheduled': { ar: 'إعادة جدولة حجز', en: 'Appointment rescheduled' },
  'appointment.hold_expired': { ar: 'انتهاء مهلة الدفع', en: 'Payment hold expired' },
  'payment.cash_confirmed': { ar: 'تأكيد دفع نقدي', en: 'Cash payment confirmed' },
  'payment.online_succeeded': { ar: 'نجاح الدفع الإلكتروني', en: 'Online payment succeeded' },
  'payment.refund_partial': { ar: 'استرداد جزئي', en: 'Partial refund' },
  'payment.refund_full': { ar: 'استرداد كامل', en: 'Full refund' },
  'schedule.created': { ar: 'إضافة جدول', en: 'Schedule created' },
  'schedule.updated': { ar: 'تعديل جدول', en: 'Schedule updated' },
  'schedule.deactivated': { ar: 'تعطيل جدول', en: 'Schedule deactivated' },
  'schedule_exception.created': { ar: 'إضافة استثناء جدول', en: 'Schedule exception created' },
  'schedule_exception.deleted': { ar: 'حذف استثناء جدول', en: 'Schedule exception deleted' },
  'sessions.synced': { ar: 'مزامنة الجلسات', en: 'Sessions synchronized' },
  'background.hold_expiry_failed': { ar: 'فشل معالجة الحجوزات المنتهية', en: 'Hold expiry job failed' },
  'background.session_sync_failed': { ar: 'فشل مزامنة الجلسات', en: 'Session sync job failed' },
};

const entities: Record<string, Record<Lang, string>> = {
  User: { ar: 'مستخدم', en: 'User' }, Receptionist: { ar: 'موظف استقبال', en: 'Receptionist' },
  Doctor: { ar: 'طبيب', en: 'Doctor' }, DoctorClinic: { ar: 'ارتباط طبيب بعيادة', en: 'Doctor–clinic assignment' },
  Review: { ar: 'تقييم', en: 'Review' }, Clinic: { ar: 'عيادة', en: 'Clinic' },
  Specialization: { ar: 'تخصص', en: 'Specialization' }, DoctorSession: { ar: 'جلسة', en: 'Session' },
  Appointment: { ar: 'حجز', en: 'Appointment' }, Payment: { ar: 'دفعة', en: 'Payment' },
  DoctorSchedule: { ar: 'جدول طبيب', en: 'Schedule' },
  DoctorScheduleException: { ar: 'استثناء جدول', en: 'Schedule exception' },
  BackgroundJob: { ar: 'مهمة خلفية', en: 'Background job' }, AuthEndpoint: { ar: 'مصادقة', en: 'Authentication endpoint' },
};

const emptyFilters = { fromUtc: '', toUtc: '', actorUserId: '', action: '', outcome: '', entityType: '', entityId: '' };

export function AuditLogsPage({ t, lang }: { t: Dict; lang: Lang }) {
  const [draft, setDraft] = useState(emptyFilters);
  const [filters, setFilters] = useState(emptyFilters);
  const [page, setPage] = useState(1);
  const [pageSize, setPageSize] = useState(25);
  const [revision, setRevision] = useState(0);
  const [data, setData] = useState<AuditLogsResponse | null>(null);
  const [loading, setLoading] = useState(true);
  const [error, setError] = useState(false);
  const [rangeError, setRangeError] = useState(false);
  const [selected, setSelected] = useState<AuditLogItem | null>(null);
  const dialog = useRef<HTMLDialogElement>(null);

  useEffect(() => {
    const abort = new AbortController();
    const query = new URLSearchParams({ page: String(page), pageSize: String(pageSize) });
    Object.entries(filters).forEach(([key, value]) => { if (value) query.set(key, value); });
    setLoading(true); setError(false); setData(null);
    api<AuditLogsResponse>(`/api/admin/audit-logs?${query}`, { signal: abort.signal })
      .then((result) => { if (!abort.signal.aborted) setData(result); })
      .catch(() => { if (!abort.signal.aborted) setError(true); })
      .finally(() => { if (!abort.signal.aborted) setLoading(false); });
    return () => abort.abort();
  }, [filters, page, pageSize, revision]);

  useEffect(() => { if (selected) dialog.current?.showModal(); }, [selected]);
  const outcome = (v: AuditLogItem['outcome']) => ({ Success: t.auditSuccess, Failure: t.auditFailure, Denied: t.auditDenied })[v];
  const actor = (row: AuditLogItem) => row.actorRole === 'System' ? t.auditSystem
    : row.actorRole === 'Anonymous' ? t.auditAnonymous
      : `${row.actorRole.split(',').map((r) => roleName(r, t)).join(', ')} · #${row.actorUserId ?? '—'}`;
  const time = (utc: string) => new Date(utc).toLocaleString(lang === 'ar' ? 'ar-EG' : 'en-GB');
  const field = (key: keyof typeof emptyFilters, value: string) => setDraft((old) => ({ ...old, [key]: value }));

  return <>
    <h1>{t.auditLogs}</h1><p className="muted">{t.auditHint}</p>
    <form className="card audit-filters" onSubmit={(e) => {
      e.preventDefault();
      if (draft.fromUtc && draft.toUtc && new Date(draft.fromUtc) > new Date(draft.toUtc)) { setRangeError(true); return; }
      setRangeError(false); setPage(1);
      setFilters({ ...draft, fromUtc: draft.fromUtc ? new Date(draft.fromUtc).toISOString() : '',
        toUtc: draft.toUtc ? new Date(draft.toUtc).toISOString() : '' });
    }}>
      <label>{t.auditFrom}<input type="datetime-local" value={draft.fromUtc} onChange={(e) => field('fromUtc', e.target.value)} /></label>
      <label>{t.auditTo}<input type="datetime-local" value={draft.toUtc} onChange={(e) => field('toUtc', e.target.value)} /></label>
      <label>{t.auditActorId}<input type="number" min="1" step="1" value={draft.actorUserId} onChange={(e) => field('actorUserId', e.target.value)} /></label>
      <label>{t.auditAction}<select value={draft.action} onChange={(e) => field('action', e.target.value)}>
        <option value="">{t.all}</option>{Object.entries(actions).map(([code, name]) => <option key={code} value={code}>{name[lang]}</option>)}
      </select></label>
      <label>{t.auditOutcome}<select value={draft.outcome} onChange={(e) => field('outcome', e.target.value)}>
        <option value="">{t.all}</option>{(['Success', 'Failure', 'Denied'] as const).map((x) => <option key={x} value={x}>{outcome(x)}</option>)}
      </select></label>
      <label>{t.auditEntity}<select value={draft.entityType} onChange={(e) => field('entityType', e.target.value)}>
        <option value="">{t.all}</option>{Object.entries(entities).map(([code, name]) => <option key={code} value={code}>{name[lang]}</option>)}
      </select></label>
      <label>{t.auditEntityId}<input maxLength={64} value={draft.entityId} onChange={(e) => field('entityId', e.target.value)} /></label>
      <label>{t.auditPageSize}<select value={pageSize} onChange={(e) => { setPage(1); setPageSize(Number(e.target.value)); }}>
        {[25, 50, 100].map((x) => <option key={x}>{x}</option>)}
      </select></label>
      <div className="row"><button className="btn" type="submit">{t.auditApply}</button>
        <button className="btn secondary" type="button" onClick={() => {
          setDraft(emptyFilters); setFilters(emptyFilters); setPage(1); setRangeError(false);
        }}>{t.auditClear}</button></div>
      {rangeError && <p role="alert">{t.auditInvalidRange}</p>}
    </form>
    <div className="card table-wrap" aria-busy={loading}>
      {loading ? <div className="empty" role="status">{t.loading}</div>
        : error ? <div className="empty" role="alert"><p>{t.auditError}</p>
          <button type="button" className="btn" onClick={() => setRevision((r) => r + 1)}>{t.auditRetry}</button></div>
          : !data?.items.length ? <div className="empty" role="status">{t.auditEmpty}</div>
            : <table><thead><tr><th>{t.auditTimestamp}</th><th>{t.auditActor}</th><th>{t.auditAction}</th>
              <th>{t.auditEntity}</th><th>{t.auditOutcome}</th><th>{t.details}</th></tr></thead>
              <tbody>{data.items.map((row) => <tr key={row.id}>
                <td><time dateTime={row.occurredAtUtc}>{time(row.occurredAtUtc)}</time></td><td>{actor(row)}</td>
                <td>{actions[row.action]?.[lang] ?? row.action}</td>
                <td>{entities[row.entityType]?.[lang] ?? row.entityType} <bdi>{row.entityId ?? '—'}</bdi></td>
                <td><span className={`badge audit-${row.outcome}`}>{outcome(row.outcome)}</span></td>
                <td><button type="button" className="btn secondary small" onClick={() => setSelected(row)}>{t.details} #{row.id}</button></td>
              </tr>)}</tbody></table>}
    </div>
    {data && <nav className="between audit-pagination" aria-label={t.auditPage}>
      <span>{t.auditTotal}: {data.total} · {t.auditPage} {page} / {Math.max(1, data.totalPages)}</span>
      <div className="row"><button type="button" className="btn secondary" disabled={page <= 1 || loading} onClick={() => setPage((p) => p - 1)}>{t.auditPrevious}</button>
        <button type="button" className="btn secondary" disabled={page >= data.totalPages || loading} onClick={() => setPage((p) => p + 1)}>{t.auditNext}</button></div>
    </nav>}
    <dialog ref={dialog} className="modal audit-dialog" aria-labelledby="audit-detail-title" onClose={() => setSelected(null)}>
      {selected && <><div className="between"><h2 id="audit-detail-title">{t.details} #{selected.id}</h2>
        <button type="button" className="btn secondary" onClick={() => dialog.current?.close()}>{t.close}</button></div>
        <dl className="audit-details">
          <dt>{t.auditTimestamp}</dt><dd><time dateTime={selected.occurredAtUtc}>{time(selected.occurredAtUtc)}</time></dd>
          <dt>{t.auditActor}</dt><dd>{actor(selected)}</dd>
          <dt>{t.auditAction}</dt><dd><bdi>{selected.action}</bdi></dd>
          <dt>{t.auditEntity}</dt><dd><bdi>{selected.entityType} · {selected.entityId ?? '—'}</bdi></dd>
          <dt>{t.auditOutcome}</dt><dd>{outcome(selected.outcome)}</dd>
          <dt>{t.auditCorrelation}</dt><dd><bdi>{selected.correlationId}</bdi></dd>
          {selected.ipAddress && <><dt>{t.auditIp}</dt><dd><bdi>{selected.ipAddress}</bdi></dd></>}
        </dl><h3>{t.auditMetadata}</h3><pre dir="ltr">{JSON.stringify(selected.details ?? {}, null, 2)}</pre>
      </>}
    </dialog>
  </>;
}
