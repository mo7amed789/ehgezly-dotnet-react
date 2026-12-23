import { useCallback, useEffect, useRef, useState } from 'react';
import {
  api, post, put, del, getToken, setToken,
  type Appointment, type AppNotification, type Availability, type Clinic, type PublicCapabilities,
  type DoctorCard, type PatientProfile, type Reports, type SessionRow,
  type Specialization, type UserInfo,
  type SchedulesResponse, type Schedule, type ScheduleException, type AdminUser, type AdminDoctor,
  type ReceptionistRow, type AssignmentRow, type ReviewRow, type ContactMessageRow,
  type AdminPaymentsResponse, type PaymentRow, type PublicDoctorProfile,
  type PublicClinicProfile, type ForgotPasswordResponse, type QueueSnapshot, type QueueWaitEstimate,
  type QueueDisplayDeviceRow, type DisplayPairingCreated,
  type DoctorWorkspaceOverview, type DoctorTimeline, type DoctorFollowUp,
  type Availability as PublicAvailability, type FollowUpSlot,
} from './api';
import {
  dict, specialtyName, statusName, paymentStatusName, payMethodName, roleName,
  type Dict, type Lang,
} from './i18n';
import { staticPages, dayNames, type StaticKey } from './content';
import { AuditLogsPage } from './AuditLogsPage';
import { useQueueRealtime } from './queueRealtime';
import { DoctorCaseRegistry } from './DoctorCaseRegistry';
import { FollowUpComposer, FulfillFollowUpForm, PreVisitBriefCard, SlotPicker, VisitWrapUpPanel } from './DoctorVisitSupport';
import { PatientFollowUpsCard, ReceptionFollowUpQueue } from './FollowUpHandoff';
import { cairoDateTime, casePriorityBadge, casePriorityLabel, caseStatusBadge, caseStatusLabel, followUpBadge, followUpLabel } from './caseHelpers';

const paths: Record<string, string> = {
  home: 'M3 10L12 3l9 7v11H3z M9 21v-8h6v8',
  search: 'M18 10a8 8 0 1 1-16 0 8 8 0 0 1 16 0M16 16l6 6',
  calendar: 'M4 5h16v16H4zM8 3v4M16 3v4M4 10h16M8 14h3M14 14h3M8 17h3',
  family: 'M15 8a4 4 0 1 1-8 0 4 4 0 0 1 8 0M3 21v-2a6 6 0 0 1 6-5h4a6 6 0 0 1 6 5v2M18 5a4 4 0 0 1 0 7M21 16v5',
  money: 'M3 6h18v13H3zM3 10h18M7 15h4',
  bell: 'M5 17h14l-2-3V9a5 5 0 0 0-10 0v5zM10 21h4',
  clinic: 'M5 21V3h14v18M2 21h20M9 8h6M12 5v6M10 21v-6h4v6',
  doctor: 'M5 3v6a5 5 0 0 0 10 0V3M3 3h4M13 3h4M10 14v2a5 5 0 0 0 10 0v-4M22 10a2 2 0 1 1-4 0 2 2 0 0 1 4 0',
  queue: 'M8 6h13M8 12h13M8 18h13M3 6h1M3 12h1M3 18h1',
  logout: 'M10 3H3v18h7M14 7l5 5-5 5M7 12h12',
  menu: 'M3 6h18M3 12h18M3 18h18',
  chart: 'M3 3v18h18M7 16v-5M12 16V6M17 16V9',
  plus: 'M12 4v16M4 12h16',
  check: 'M4 13l5 5L20 6',
  heart: 'M20.8 5.6a5.5 5.5 0 0 0-7.8 0L12 6.7l-1.1-1.1a5.5 5.5 0 0 0-7.8 7.8L12 22l8.8-8.6a5.5 5.5 0 0 0 0-7.8M3 12h5l2-4 3 8 2-4h6',
  phone: 'M22 16.9v3a2 2 0 0 1-2.2 2 19.8 19.8 0 0 1-8.6-3.1 19.5 19.5 0 0 1-6-6A19.8 19.8 0 0 1 2.1 4.2 2 2 0 0 1 4.1 2h3a2 2 0 0 1 2 1.7c.1 1 .4 1.9.7 2.8a2 2 0 0 1-.5 2.1L8 9.9a16 16 0 0 0 6 6l1.3-1.3a2 2 0 0 1 2.1-.5c.9.3 1.8.6 2.8.7a2 2 0 0 1 1.8 2.1z',
  clock: 'M12 22a10 10 0 1 0 0-20 10 10 0 0 0 0 20M12 6v6l4 2',
};

function Icon({ name, size = 20 }: { name: string; size?: number }) {
  return (
    <svg viewBox="0 0 24 24" fill="none" stroke="currentColor" strokeWidth="1.7"
      strokeLinecap="round" strokeLinejoin="round" width={size} height={size} aria-hidden="true">
      <path d={paths[name] ?? paths.home} />
    </svg>
  );
}

function initials(name: string): string {
  return name.replace(/^د\.\s*/, '').replace(/^Dr\.\s*/, '')
    .split(' ').filter(Boolean).slice(0, 2).map((x) => x[0]).join('').toUpperCase();
}

function fmtTime(minutes: number, lang: Lang): string {
  const h = Math.floor(minutes / 60);
  const m = String(minutes % 60).padStart(2, '0');
  const suffix = lang === 'ar' ? (h >= 12 ? 'م' : 'ص') : h >= 12 ? 'PM' : 'AM';
  return `${h % 12 || 12}:${m} ${suffix}`;
}

function fmtDate(day: string, lang: Lang): string {
  return new Date(day + 'T12:00:00').toLocaleDateString(
    lang === 'ar' ? 'ar-EG' : 'en-GB',
    { weekday: 'short', day: 'numeric', month: 'short' });
}

function money(v: number, t: Dict): string {
  return `${Number(v).toLocaleString('en-EG')} ${t.egp}`;
}

function cairoInputToUtc(value: string): string {
  const [date, time] = value.split('T');
  const [year, month, day] = date.split('-').map(Number);
  const [hour, minute] = time.split(':').map(Number);
  const wallClockAsUtc = Date.UTC(year, month - 1, day, hour, minute);
  const parts = new Intl.DateTimeFormat('en-GB', { timeZone: 'Africa/Cairo', year: 'numeric', month: '2-digit',
    day: '2-digit', hour: '2-digit', minute: '2-digit', hourCycle: 'h23' }).formatToParts(new Date(wallClockAsUtc));
  const get = (type: string) => Number(parts.find((part) => part.type === type)?.value ?? '0');
  const renderedWallAsUtc = Date.UTC(get('year'), get('month') - 1, get('day'), get('hour'), get('minute'));
  return new Date(wallClockAsUtc - (renderedWallAsUtc - wallClockAsUtc)).toISOString();
}

function minorMoney(v: number, t: Dict): string { return money(v / 100, t); }

type Page = 'dashboard' | 'find' | 'walkin' | 'appointments' | 'family' | 'payments'
  | 'notifications' | 'queue' | 'schedule' | 'doctors' | 'clinics' | 'sessions' | 'reports'
  | 'schedules' | 'assignments' | 'receptionists' | 'users' | 'reviews' | 'inbox' | 'auditlogs'
  | 'followups';

const menus: Record<string, [Page, string, keyof Dict][]> = {
  Patient: [
    ['dashboard', 'home', 'dashboard'], ['find', 'search', 'findDoctor'],
    ['appointments', 'calendar', 'appointments'], ['queue', 'queue', 'trackTurn'],
    ['family', 'family', 'family'],
    ['payments', 'money', 'payments'], ['notifications', 'bell', 'notifications'],
  ],
  Doctor: [
    ['dashboard', 'home', 'clinicalWorkspace'], ['appointments', 'calendar', 'appointments'],
    ['queue', 'queue', 'liveQueue'], ['schedule', 'calendar', 'mySchedule'],
    ['notifications', 'bell', 'notifications'],
  ],
  Receptionist: [
    ['dashboard', 'home', 'dashboard'], ['walkin', 'plus', 'walkIn'],
    ['appointments', 'calendar', 'appointments'], ['queue', 'queue', 'liveQueue'],
    ['followups', 'clock', 'followUpQueue'],
    ['payments', 'money', 'payments'], ['notifications', 'bell', 'notifications'],
  ],
  PlatformAdmin: [
    ['dashboard', 'home', 'dashboard'], ['doctors', 'doctor', 'doctors'],
    ['clinics', 'clinic', 'clinics'], ['assignments', 'family', 'assignments'],
    ['sessions', 'calendar', 'sessions'], ['schedules', 'queue', 'schedules'],
    ['appointments', 'calendar', 'appointments'], ['payments', 'money', 'payments'],
    ['receptionists', 'family', 'receptionists'], ['users', 'family', 'users'],
    ['reviews', 'check', 'reviewsMod'], ['inbox', 'bell', 'inbox'],
    ['auditlogs', 'queue', 'auditLogs'],
    ['reports', 'chart', 'reports'], ['notifications', 'bell', 'notifications'],
  ],
};

export default function App() {
  const [lang, setLang] = useState<Lang>('ar');
  const t = dict[lang];
  const [user, setUser] = useState<UserInfo | null>(null);
  const [page, setPage] = useState<Page>('dashboard');
  const [toast, setToast] = useState('');
  const [modal, setModal] = useState<{ title: string; body: React.ReactNode } | null>(null);
  const [resetTokenFromUrl, setResetTokenFromUrl] = useState('');
  const [sidebarOpen, setSidebarOpen] = useState(false);
  const toastTimer = useRef<number | undefined>(undefined);

  const [doctors, setDoctors] = useState<DoctorCard[]>([]);
  const [clinics, setClinics] = useState<Clinic[]>([]);
  const [specs, setSpecs] = useState<Specialization[]>([]);
  const [appointments, setAppointments] = useState<Appointment[]>([]);
  const [patients, setPatients] = useState<PatientProfile[]>([]);
  const [notifications, setNotifications] = useState<AppNotification[]>([]);
  const [sessions, setSessions] = useState<SessionRow[]>([]);
  const [reports, setReports] = useState<Reports | null>(null);
  const [onlinePaymentsEnabled, setOnlinePaymentsEnabled] = useState(false);
  const [loading, setLoading] = useState(true);

  const showToast = useCallback((msg: string) => {
    setToast(msg);
    window.clearTimeout(toastTimer.current);
    toastTimer.current = window.setTimeout(() => setToast(''), 3800);
  }, []);

  useEffect(() => {
    document.documentElement.lang = lang;
    document.documentElement.dir = lang === 'ar' ? 'rtl' : 'ltr';
  }, [lang]);

  useEffect(() => {
    const token = new URLSearchParams(window.location.search).get('token');
    if (token) setResetTokenFromUrl(token);
  }, []);

  const role = user?.roles[0] ?? '';

  const loadPublic = useCallback(async () => {
    const [d, c, s, capabilities] = await Promise.all([
      api<DoctorCard[]>('/api/public/doctors'),
      api<Clinic[]>('/api/public/clinics'),
      api<Specialization[]>('/api/public/specializations'),
      api<PublicCapabilities>('/api/public/capabilities'),
    ]);
    setDoctors(d); setClinics(c); setSpecs(s);
    setOnlinePaymentsEnabled(capabilities.onlinePaymentsEnabled);
  }, []);

  const loadPortal = useCallback(async (u: UserInfo) => {
    const r = u.roles[0];
    const jobs: Promise<unknown>[] = [
      api<Appointment[]>('/api/appointments').then(setAppointments),
      api<AppNotification[]>('/api/notifications').then(setNotifications),
    ];
    if (r === 'Patient') jobs.push(api<PatientProfile[]>('/api/patients/mine').then(setPatients));
    if (r !== 'Patient') jobs.push(api<SessionRow[]>('/api/sessions').then(setSessions));
    if (r === 'PlatformAdmin') jobs.push(api<Reports>('/api/admin/reports').then(setReports));
    await Promise.all(jobs);
  }, []);

  const refresh = useCallback(async () => {
    try {
      await loadPublic();
      if (user) await loadPortal(user);
    } catch (e) {
      showToast(e instanceof Error ? e.message : 'Error');
    }
  }, [loadPublic, loadPortal, user, showToast]);

  useEffect(() => {
    (async () => {
      try {
        await loadPublic();
        if (getToken()) {
          const me = await api<UserInfo & { phone?: string }>('/api/me');
          setUser(me);
          await loadPortal(me);
        }
      } catch {
        setToken(null);
      } finally {
        setLoading(false);
      }
    })();
  }, [loadPublic, loadPortal]);

  // Live queue auto-refresh
  useEffect(() => {
    if (page !== 'queue' || !user) return;
    const id = window.setInterval(() => { void refresh(); }, 20000);
    return () => window.clearInterval(id);
  }, [page, user, refresh]);

  async function afterAuth(data: { token: string; user: UserInfo }) {
    setToken(data.token);
    setUser(data.user);
    setPage('dashboard');
    setModal(null);
    await loadPortal(data.user);
    await loadPublic();
  }

  function signOut() {
    setToken(null);
    setUser(null);
    setAppointments([]); setNotifications([]); setPatients([]);
    setSessions([]); setReports(null);
    setPage('dashboard');
    setModal(null);
  }

  function go(p: Page) {
    setPage(p);
    setSidebarOpen(false);
    window.scrollTo(0, 0);
    void refresh();
  }

  const ctx: Ctx = {
    t, lang, user, role, doctors, clinics, specs, appointments, patients,
    notifications, sessions, reports, onlinePaymentsEnabled, showToast, setModal, refresh, go, afterAuth,
  };

  if (loading) {
    return <div className="empty" style={{ paddingTop: 120 }}><h3>{t.loading}</h3></div>;
  }

  const urlResetModal = !user && resetTokenFromUrl && !modal
    ? { title: t.forgotTitle, body: <ForgotPasswordForm ctx={ctx} initialToken={resetTokenFromUrl} /> }
    : null;
  const shownModal = modal ?? urlResetModal;
  const closeShownModal = () => {
    setModal(null);
    setResetTokenFromUrl('');
    if (window.location.search) window.history.replaceState({}, '', window.location.pathname);
  };

  return (
    <>
      {user ? (
        <Portal ctx={ctx} page={page} sidebarOpen={sidebarOpen}
          setSidebarOpen={setSidebarOpen} signOut={signOut}
          toggleLang={() => setLang(lang === 'ar' ? 'en' : 'ar')} />
      ) : (
        <PublicPage ctx={ctx} toggleLang={() => setLang(lang === 'ar' ? 'en' : 'ar')} />
      )}
      {shownModal && (
        <div className="modal-bg" onClick={(e) => { if (e.target === e.currentTarget) closeShownModal(); }}>
          <section className="modal" role="dialog" aria-modal="true" aria-label={shownModal.title}>
            <div className="between">
              <h2>{shownModal.title}</h2>
              <button className="close" aria-label={t.close} onClick={closeShownModal}>×</button>
            </div>
            {shownModal.body}
          </section>
        </div>
      )}
      {toast && <div id="toast" role="status">{toast}</div>}
    </>
  );
}

interface Ctx {
  t: Dict; lang: Lang; user: UserInfo | null; role: string;
  doctors: DoctorCard[]; clinics: Clinic[]; specs: Specialization[];
  appointments: Appointment[]; patients: PatientProfile[];
  notifications: AppNotification[]; sessions: SessionRow[]; reports: Reports | null;
  onlinePaymentsEnabled: boolean;
  showToast: (m: string) => void;
  setModal: (m: { title: string; body: React.ReactNode } | null) => void;
  refresh: () => Promise<void>;
  go: (p: Page) => void;
  afterAuth: (d: { token: string; user: UserInfo }) => Promise<void>;
}

function Brand({ t }: { t: Dict }) {
  return (
    <div className="brand">
      <div className="logo"><Icon name="heart" size={23} /></div>
      <div>{t.brand} <span className="en">{t.brandEn}</span></div>
    </div>
  );
}

type PublicRoute =
  | { name: 'home' }
  | { name: 'doctor'; id: number }
  | { name: 'clinic'; id: number }
  | { name: 'contact' }
  | { name: StaticKey };

function parseHash(hash: string): PublicRoute {
  const h = hash.replace(/^#\/?/, '').split('?')[0];
  if (h === 'about' || h === 'faq' || h === 'privacy' || h === 'terms') return { name: h };
  if (h === 'contact') return { name: 'contact' };
  const dm = h.match(/^doctor\/(\d+)$/);
  if (dm) return { name: 'doctor', id: Number(dm[1]) };
  const cm = h.match(/^clinic\/(\d+)$/);
  if (cm) return { name: 'clinic', id: Number(cm[1]) };
  return { name: 'home' };
}

function useHashRoute(): PublicRoute {
  const [hash, setHash] = useState(() => window.location.hash);
  useEffect(() => {
    const onChange = () => { setHash(window.location.hash); window.scrollTo(0, 0); };
    window.addEventListener('hashchange', onChange);
    return () => window.removeEventListener('hashchange', onChange);
  }, []);
  return parseHash(hash);
}

function PublicPage({ ctx, toggleLang }: { ctx: Ctx; toggleLang: () => void }) {
  const { t } = ctx;
  const route = useHashRoute();
  const directoryRef = useRef<HTMLDivElement>(null);
  const scrollToDirectory = () => {
    if (route.name !== 'home') {
      window.location.hash = '#/';
      window.setTimeout(() => directoryRef.current?.scrollIntoView({ behavior: 'smooth' }), 90);
    } else {
      directoryRef.current?.scrollIntoView({ behavior: 'smooth' });
    }
  };
  const navCls = (r: PublicRoute['name']) => (route.name === r ? 'active' : '');
  return (
    <>
      <header className="public-header">
        <a className="brand-link" href="#/" aria-label={t.brand}><Brand t={t} /></a>
        <div className="row">
          <button className="desktop link" onClick={scrollToDirectory}>{t.findDoctor}</button>
          <button className="btn outline small" onClick={toggleLang}>{t.langToggle}</button>
          <button className="btn outline" onClick={() => openAuth(ctx, false)}>{t.signIn}</button>
          <button className="btn" onClick={() => openAuth(ctx, true)}>{t.register}</button>
        </div>
      </header>
      <nav className="public-nav" aria-label={t.homeLink}>
        <a href="#/" className={navCls('home')}>{t.homeLink}</a>
        <a href="#/about" className={navCls('about')}>{t.about}</a>
        <a href="#/faq" className={navCls('faq')}>{t.faq}</a>
        <a href="#/contact" className={navCls('contact')}>{t.contact}</a>
        <a href="#/privacy" className={navCls('privacy')}>{t.privacy}</a>
        <a href="#/terms" className={navCls('terms')}>{t.terms}</a>
      </nav>
      <main className="public-main stack">
        {route.name === 'home' && (
          <>
            <section className="hero landing">
              <div className="hero-content">
                <div className="eyebrow">{t.tagline}</div>
                <h1>{t.heroTitle}</h1>
                <p>{t.heroText}</p>
                <div className="row">
                  <button className="btn white" onClick={scrollToDirectory}>
                    <Icon name="search" size={18} /> {t.findDoctor}
                  </button>
                  <button className="btn light" onClick={() => openAuth(ctx, true)}>{t.createAccount}</button>
                </div>
              </div>
              <div className="hero-art"><Icon name="heart" size={150} /></div>
            </section>

            <section className="demo">
              <div className="between">
                <div>
                  <h3>{t.demoTitle}</h3>
                  <small>{t.demoNote}</small>
                </div>
                <div className="row">
                  {(['Patient', 'Doctor', 'Receptionist', 'PlatformAdmin'] as const).map((r) => (
                    <button key={r} className="btn outline small" onClick={() => void demoLogin(ctx, r)}>
                      {r === 'Patient' ? t.patient : r === 'Doctor' ? t.doctor
                        : r === 'Receptionist' ? t.receptionist : t.admin}
                    </button>
                  ))}
                </div>
              </div>
            </section>

            <section ref={directoryRef} className="stack">
              <div>
                <h2>{t.findDoctor}</h2>
                <p className="muted">{t.heroText}</p>
              </div>
              <Directory ctx={ctx} />
            </section>
          </>
        )}
        {route.name === 'doctor' && <PublicDoctorPage ctx={ctx} id={route.id} />}
        {route.name === 'clinic' && <PublicClinicPage ctx={ctx} id={route.id} />}
        {route.name === 'contact' && <PublicContactPage ctx={ctx} />}
        {(route.name === 'about' || route.name === 'faq' || route.name === 'privacy' || route.name === 'terms') && (
          <PublicStaticPage ctx={ctx} which={route.name} />
        )}
      </main>
      <footer className="public-footer">
        <div className="row" style={{ justifyContent: 'center' }}>
          <a href="#/about">{t.about}</a>
          <a href="#/faq">{t.faq}</a>
          <a href="#/contact">{t.contact}</a>
          <a href="#/privacy">{t.privacy}</a>
          <a href="#/terms">{t.terms}</a>
        </div>
        <div>{t.footer}</div>
      </footer>
    </>
  );
}

function Stars({ value }: { value: number }) {
  const rounded = Math.round(value);
  return (
    <span className="stars" aria-label={`${value} / 5`}>
      {'★'.repeat(Math.max(0, Math.min(5, rounded)))}
      <span className="stars-off">{'★'.repeat(Math.max(0, 5 - rounded))}</span>
    </span>
  );
}

function PublicStaticPage({ ctx, which }: { ctx: Ctx; which: StaticKey }) {
  const { t, lang } = ctx;
  const page = staticPages[lang][which];
  return (
    <article className="card prose">
      <a href="#/" className="link">← {t.back}</a>
      <h1>{page.title}</h1>
      <p className="lead">{page.intro}</p>
      {page.sections.map((s, i) => (
        <section key={i}>
          <h2>{s.heading}</h2>
          {s.body.map((p, j) => <p key={j}>{p}</p>)}
        </section>
      ))}
    </article>
  );
}

function PublicContactPage({ ctx }: { ctx: Ctx }) {
  const { t } = ctx;
  const [form, setForm] = useState({ fullName: '', email: '', phone: '', subject: '', message: '' });
  const [sending, setSending] = useState(false);
  const set = (k: keyof typeof form) =>
    (e: React.ChangeEvent<HTMLInputElement | HTMLTextAreaElement>) => setForm({ ...form, [k]: e.target.value });
  async function submit(e: React.FormEvent) {
    e.preventDefault();
    setSending(true);
    try {
      await post('/api/public/contact', form);
      ctx.showToast(t.contactSent);
      setForm({ fullName: '', email: '', phone: '', subject: '', message: '' });
    } catch (err) {
      ctx.showToast(err instanceof Error ? err.message : 'Error');
    } finally {
      setSending(false);
    }
  }
  return (
    <div className="stack">
      <div>
        <a href="#/" className="link">← {t.back}</a>
        <h1>{t.contact}</h1>
        <p className="muted">{t.contactIntro}</p>
      </div>
      <div className="grid two">
        <form className="card" onSubmit={submit}>
          <div className="grid two" style={{ gap: 12 }}>
            <div><label>{t.fullName}</label>
              <input required minLength={2} maxLength={150} value={form.fullName} onChange={set('fullName')} /></div>
            <div><label>{t.email}</label>
              <input required type="email" dir="ltr" style={{ textAlign: 'start' }}
                value={form.email} onChange={set('email')} /></div>
          </div>
          <div className="grid two" style={{ gap: 12 }}>
            <div><label>{t.phone}</label>
              <input type="tel" maxLength={20} value={form.phone} onChange={set('phone')} /></div>
            <div><label>{t.subject}</label>
              <input required minLength={2} maxLength={150} value={form.subject} onChange={set('subject')} /></div>
          </div>
          <div><label>{t.message}</label>
            <textarea required minLength={5} maxLength={2000} rows={5}
              value={form.message} onChange={set('message')} /></div>
          <button className="btn" disabled={sending}>{t.sendMessage}</button>
        </form>
        <div className="card stack">
          <h2>{t.contactInfo}</h2>
          {ctx.clinics.map((c) => (
            <div key={c.id} className="contact-clinic">
              <strong><Icon name="clinic" size={16} /> {c.name}</strong>
              <div className="muted">{c.address}</div>
              {c.phone && <div dir="ltr" style={{ textAlign: 'start' }}>{c.phone}</div>}
            </div>
          ))}
          <div className="divider" />
          <p className="muted">{t.contactIntro}</p>
        </div>
      </div>
    </div>
  );
}

function PublicDoctorPage({ ctx, id }: { ctx: Ctx; id: number }) {
  const { t, lang } = ctx;
  const [doc, setDoc] = useState<PublicDoctorProfile | null>(null);
  const [error, setError] = useState('');
  useEffect(() => {
    let alive = true;
    setDoc(null); setError('');
    api<PublicDoctorProfile>(`/api/public/doctors/${id}`)
      .then((d) => { if (alive) setDoc(d); })
      .catch((e) => { if (alive) setError(e instanceof Error ? e.message : 'Error'); });
    return () => { alive = false; };
  }, [id]);

  if (error) {
    return (
      <div className="card empty">
        <h3>{error}</h3>
        <a href="#/" className="link">{t.back}</a>
      </div>
    );
  }
  if (!doc) return <p className="muted">{t.loading}</p>;
  const loc = lang === 'ar' ? 'ar-EG' : 'en-GB';

  return (
    <div className="stack">
      <a href="#/" className="link">← {t.back}</a>
      <section className="card profile-head">
        <div className="avatar big">{initials(doc.doctorName)}</div>
        <div className="stack" style={{ gap: 6, flex: 1 }}>
          <div>
            <div className="eyebrow" style={{ color: 'var(--primary)' }}>{t.doctorProfile}</div>
            <h1>{doc.doctorName}</h1>
            <div className="specialty">{specialtyName(doc.specialty, lang)}</div>
            {doc.subtitle && <p className="muted">{doc.subtitle}</p>}
          </div>
          <div className="row">
            {doc.rating !== null ? (
              <>
                <Stars value={doc.rating} />
                <strong>{doc.rating}</strong>
                <span className="muted">({doc.reviewCount} {t.reviews})</span>
              </>
            ) : <span className="muted">{t.noReviewsYet}</span>}
            {doc.practiceStartDate && (
              <span className="muted">· {t.experienceSince} {Number(doc.practiceStartDate.slice(0, 4))}</span>
            )}
          </div>
        </div>
      </section>

      <section className="stack">
        <h2>{t.worksAt}</h2>
        <div className="grid">
          {doc.clinics.map((c) => {
            const card: DoctorCard = {
              doctorId: doc.doctorId, doctorName: doc.doctorName,
              specializationId: doc.specializationId, specialty: doc.specialty,
              subtitle: doc.subtitle, clinicId: c.clinicId, clinicName: c.clinicName,
              clinicAddress: c.clinicAddress, price: c.price,
              durationMinutes: c.durationMinutes, rating: doc.rating, reviewCount: doc.reviewCount,
            };
            return (
              <article key={c.clinicId} className="card doctor">
                <div>
                  <h3><Icon name="clinic" size={17} /> {c.clinicName}</h3>
                  <div className="muted">{c.clinicAddress}</div>
                  {c.clinicPhone && <div className="muted" dir="ltr" style={{ textAlign: 'start' }}>{c.clinicPhone}</div>}
                </div>
                <div className="between">
                  <div className="price">{money(c.price, t)}
                    <small>{c.durationMinutes} {t.minutes} · {t.consultation}</small>
                  </div>
                  <div className="row">
                    <a className="btn outline small" href={`#/clinic/${c.clinicId}`}>{t.clinicProfile}</a>
                    <button className="btn" onClick={() => openBooking(ctx, card)}>{t.bookNow}</button>
                  </div>
                </div>
              </article>
            );
          })}
        </div>
      </section>

      <section className="card stack">
        <h2>{t.aboutDoctor}</h2>
        <p>{doc.subtitle}</p>
        {doc.achievement && <p className="muted">{doc.achievement}</p>}
      </section>

      <section className="grid two">
        <div className="card stack">
          <h2>{t.ratingSummary}</h2>
          {doc.rating !== null ? (
            <>
              <div className="row">
                <strong style={{ fontSize: 38 }}>{doc.rating}</strong>
                <div>
                  <Stars value={doc.rating} />
                  <div className="muted">{doc.reviewCount} {t.reviews}</div>
                </div>
              </div>
              <div className="stack" style={{ gap: 8 }}>
                {doc.ratingBreakdown.map((b) => {
                  const pct = doc.reviewCount ? Math.round((b.count / doc.reviewCount) * 100) : 0;
                  return (
                    <div key={b.stars} className="row breakdown-row">
                      <span className="stars-mini">{b.stars} ★</span>
                      <div className="bar-track" style={{ flex: 1, marginTop: 0 }}>
                        <div className="bar-fill" style={{ width: `${pct}%` }} />
                      </div>
                      <small>{b.count}</small>
                    </div>
                  );
                })}
              </div>
            </>
          ) : <p className="muted">{t.noReviewsYet}</p>}
        </div>
        <div className="card stack">
          <h2>{t.reviews}</h2>
          {doc.reviews.length === 0 ? (
            <p className="muted">{t.noReviewsYet}</p>
          ) : doc.reviews.map((r, i) => (
            <div key={i} className="review-item">
              <div className="between">
                <strong>{r.patientName}</strong>
                <Stars value={r.rating} />
              </div>
              {r.comment && <p>{r.comment}</p>}
              <small>{new Date(r.createdAt).toLocaleDateString(loc)}</small>
            </div>
          ))}
        </div>
      </section>
    </div>
  );
}

function PublicClinicPage({ ctx, id }: { ctx: Ctx; id: number }) {
  const { t, lang } = ctx;
  const [clinic, setClinic] = useState<PublicClinicProfile | null>(null);
  const [error, setError] = useState('');
  useEffect(() => {
    let alive = true;
    setClinic(null); setError('');
    api<PublicClinicProfile>(`/api/public/clinics/${id}`)
      .then((c) => { if (alive) setClinic(c); })
      .catch((e) => { if (alive) setError(e instanceof Error ? e.message : 'Error'); });
    return () => { alive = false; };
  }, [id]);

  if (error) {
    return (
      <div className="card empty">
        <h3>{error}</h3>
        <a href="#/" className="link">{t.back}</a>
      </div>
    );
  }
  if (!clinic) return <p className="muted">{t.loading}</p>;
  const days = dayNames[lang];

  return (
    <div className="stack">
      <a href="#/" className="link">← {t.back}</a>
      <section className="card profile-head">
        <div className="stat-icon" style={{ width: 70, height: 70, borderRadius: 21 }}>
          <Icon name="clinic" size={34} />
        </div>
        <div className="stack" style={{ gap: 6, flex: 1 }}>
          <div className="eyebrow" style={{ color: 'var(--primary)' }}>{t.clinicProfile}</div>
          <h1>{clinic.name}</h1>
          <div className="muted">{clinic.address}</div>
          <div className="row">
            {clinic.phone && <span dir="ltr"><Icon name="phone" size={15} /> {clinic.phone}</span>}
            {clinic.email && <span dir="ltr">{clinic.email}</span>}
          </div>
        </div>
      </section>

      <section className="stack">
        <h2>{t.clinicDoctors}</h2>
        {clinic.doctors.length === 0 ? (
          <div className="card empty"><h3>{t.noDoctors}</h3></div>
        ) : (
          <div className="grid">
            {clinic.doctors.map((d) => {
              const card: DoctorCard = { ...d };
              return (
                <article key={d.doctorId} className="card doctor">
                  <div className="row">
                    <div className="avatar big">{initials(d.doctorName)}</div>
                    <div>
                      <h3>{d.doctorName}</h3>
                      <div className="specialty">{specialtyName(d.specialty, lang)}</div>
                      {d.rating !== null ? (
                        <div className="rating">★ {d.rating} ({d.reviewCount} {t.reviews})</div>
                      ) : <small>{t.noReviewsYet}</small>}
                    </div>
                  </div>
                  {d.subtitle && <div className="info">{d.subtitle}</div>}
                  <div className="between">
                    <div className="price">{money(d.price, t)}
                      <small>{d.durationMinutes} {t.minutes} · {t.consultation}</small>
                    </div>
                    <div className="row">
                      <a className="btn outline small" href={`#/doctor/${d.doctorId}`}>{t.viewProfile}</a>
                      <button className="btn" onClick={() => openBooking(ctx, card)}>{t.bookNow}</button>
                    </div>
                  </div>
                </article>
              );
            })}
          </div>
        )}
      </section>

      <section className="card table-wrap">
        <h2 className="pad">{t.weeklyHours}</h2>
        {clinic.schedules.length === 0 ? (
          <div className="empty"><p className="muted">{t.noSchedules}</p></div>
        ) : (
          <table>
            <thead><tr>
              <th>{t.doctor}</th><th>{t.dayOfWeek}</th><th>{t.workingHours}</th>
            </tr></thead>
            <tbody>
              {clinic.schedules.map((s, i) => (
                <tr key={i}>
                  <td><a className="link" href={`#/doctor/${s.doctorId}`}>{s.doctorName}</a></td>
                  <td>{days[s.dayOfWeek] ?? s.dayOfWeek}</td>
                  <td dir="ltr" style={{ textAlign: 'start' }}>{s.startTime} – {s.endTime}</td>
                </tr>
              ))}
            </tbody>
          </table>
        )}
      </section>
    </div>
  );
}

async function demoLogin(ctx: Ctx, role: string) {
  try {
    const data = await post<{ token: string; user: UserInfo }>('/api/auth/demo', { role });
    await ctx.afterAuth(data);
  } catch (e) {
    ctx.showToast(e instanceof Error ? e.message : 'Error');
  }
}

function openAuth(ctx: Ctx, register: boolean) {
  ctx.setModal({
    title: register ? ctx.t.createAccount : ctx.t.welcomeBack,
    body: <AuthForm ctx={ctx} register={register} />,
  });
}

function AuthForm({ ctx, register }: { ctx: Ctx; register: boolean }) {
  const { t } = ctx;
  const [form, setForm] = useState({ fullName: '', email: '', phone: '', password: '' });
  const set = (k: string) => (e: React.ChangeEvent<HTMLInputElement>) =>
    setForm({ ...form, [k]: e.target.value });
  async function submit(e: React.FormEvent) {
    e.preventDefault();
    try {
      const data = register
        ? await post<{ token: string; user: UserInfo }>('/api/auth/register', form)
        : await post<{ token: string; user: UserInfo }>('/api/auth/login',
            { email: form.email, password: form.password });
      await ctx.afterAuth(data);
      ctx.showToast(t.welcomeBack);
    } catch (err) {
      ctx.showToast(err instanceof Error ? err.message : 'Error');
    }
  }
  return (
    <form onSubmit={submit}>
      {register && (
        <>
          <div><label>{t.fullName}</label>
            <input required value={form.fullName} onChange={set('fullName')} /></div>
          <div><label>{t.phone}</label>
            <input required type="tel" value={form.phone} onChange={set('phone')} /></div>
        </>
      )}
      <div><label>{t.email}</label>
        <input required type="email" value={form.email} onChange={set('email')}
          placeholder="you@example.com" dir="ltr" style={{ textAlign: 'start' }} /></div>
      <div><label>{t.password}</label>
        <input required type="password" value={form.password} onChange={set('password')}
          placeholder={register ? t.passwordHint : t.password} /></div>
      <button className="btn">{register ? t.createAccount : t.signIn}</button>
      <button type="button" className="link" onClick={() => openAuth(ctx, !register)}>
        {register ? t.alreadyRegistered : t.newHere}
      </button>
      {!register && (
        <button type="button" className="link" onClick={() => openForgot(ctx)}>
          {t.forgotPassword}
        </button>
      )}
    </form>
  );
}

function openForgot(ctx: Ctx) {
  ctx.setModal({ title: ctx.t.forgotTitle, body: <ForgotPasswordForm ctx={ctx} /> });
}

function ForgotPasswordForm({ ctx, initialToken = '' }: { ctx: Ctx; initialToken?: string }) {
  const { t } = ctx;
  const [email, setEmail] = useState('');
  const [resp, setResp] = useState<ForgotPasswordResponse | null>(
    initialToken ? { ok: true, message: '', demo: null } : null);
  const [token, setToken] = useState(initialToken);
  const [pwd, setPwd] = useState('');
  const [pwd2, setPwd2] = useState('');
  const [busy, setBusy] = useState(false);

  async function request(e: React.FormEvent) {
    e.preventDefault();
    setBusy(true);
    try {
      const r = await post<ForgotPasswordResponse>('/api/auth/forgot-password', { email });
      setResp(r);
      if (r.demo?.token) setToken(r.demo.token);
      ctx.showToast(t.forgotSent);
    } catch (err) {
      ctx.showToast(err instanceof Error ? err.message : 'Error');
    } finally {
      setBusy(false);
    }
  }

  async function reset(e: React.FormEvent) {
    e.preventDefault();
    if (pwd !== pwd2) { ctx.showToast(t.passwordMismatch); return; }
    setBusy(true);
    try {
      await post('/api/auth/reset-password', { token, newPassword: pwd });
      setBusy(false);
      ctx.showToast(t.resetDone);
      openAuth(ctx, false);
    } catch (err) {
      setBusy(false);
      ctx.showToast(err instanceof Error ? err.message : 'Error');
    }
  }

  if (!resp) {
    return (
      <form onSubmit={request}>
        <p className="muted">{t.forgotHint}</p>
        <div><label>{t.email}</label>
          <input required type="email" value={email} onChange={(e) => setEmail(e.target.value)}
            placeholder="you@example.com" dir="ltr" style={{ textAlign: 'start' }} /></div>
        <button className="btn" disabled={busy}>{t.sendResetLink}</button>
        <button type="button" className="link" onClick={() => openAuth(ctx, false)}>{t.backToSignIn}</button>
      </form>
    );
  }

  return (
    <div className="stack">
      <p className="notice">{resp.demo ? t.demoResetNote : t.forgotSent}</p>
      {resp.demo && (
        <div className="receipt">
          <small>{t.resetToken}</small>
          <div className="token-box" dir="ltr">{token}</div>
        </div>
      )}
      <form onSubmit={reset}>
        <div><label>{t.resetToken}</label>
          <input required value={token} onChange={(e) => setToken(e.target.value)} dir="ltr" /></div>
        <div><label>{t.newPassword}</label>
          <input required type="password" minLength={8} value={pwd}
            onChange={(e) => setPwd(e.target.value)} placeholder={t.passwordHint} dir="ltr" /></div>
        <div><label>{t.confirmPassword}</label>
          <input required type="password" minLength={8} value={pwd2}
            onChange={(e) => setPwd2(e.target.value)} dir="ltr" /></div>
        <button className="btn" disabled={busy}>{t.resetSubmit}</button>
      </form>
      <button type="button" className="link" onClick={() => openAuth(ctx, false)}>{t.backToSignIn}</button>
    </div>
  );
}

function Directory({ ctx }: { ctx: Ctx }) {
  const { t, lang } = ctx;
  const [search, setSearch] = useState('');
  const [specId, setSpecId] = useState('');
  const [clinicId, setClinicId] = useState('');
  const visible = ctx.doctors.filter((d) => {
    const q = search.trim().toLowerCase();
    const matches = !q || [d.doctorName, d.specialty, specialtyName(d.specialty, 'ar'),
      d.clinicName, d.clinicAddress].join(' ').toLowerCase().includes(q);
    return matches
      && (!specId || d.specializationId === Number(specId))
      && (!clinicId || d.clinicId === Number(clinicId));
  });
  return (
    <>
      <div className="card filters">
        <input placeholder={t.searchPlaceholder} aria-label={t.searchPlaceholder}
          value={search} onChange={(e) => setSearch(e.target.value)} />
        <select aria-label={t.specialty} value={specId} onChange={(e) => setSpecId(e.target.value)}>
          <option value="">{t.allSpecialties}</option>
          {ctx.specs.map((s) => (
            <option key={s.id} value={s.id}>{specialtyName(s.name, lang)}</option>
          ))}
        </select>
        <select aria-label={t.clinic} value={clinicId} onChange={(e) => setClinicId(e.target.value)}>
          <option value="">{t.allClinics}</option>
          {ctx.clinics.map((c) => <option key={c.id} value={c.id}>{c.name}</option>)}
        </select>
      </div>
      {visible.length === 0 ? (
        <div className="card empty">
          <Icon name="search" size={42} />
          <h3>{t.noDoctors}</h3><p>{t.noDoctorsHint}</p>
        </div>
      ) : (
        <div className="grid">
          {visible.map((d) => <DoctorCardView key={`${d.doctorId}-${d.clinicId}`} ctx={ctx} d={d} />)}
        </div>
      )}
    </>
  );
}

function DoctorCardView({ ctx, d }: { ctx: Ctx; d: DoctorCard }) {
  const { t, lang } = ctx;
  const colors = ['', 'blue', 'pink', 'gold'];
  const isPublic = !ctx.user;
  return (
    <article className="card doctor">
      <div className="row">
        <div className={`avatar big ${colors[d.doctorId % 4]}`}>{initials(d.doctorName)}</div>
        <div>
          <h3>
            {isPublic
              ? <a className="plain-link" href={`#/doctor/${d.doctorId}`}>{d.doctorName}</a>
              : d.doctorName}
          </h3>
          <div className="specialty">{specialtyName(d.specialty, lang)}</div>
          <div className="rating">
            {d.rating ? `★ ${d.rating} (${d.reviewCount} ${t.reviews})` : t.newProfile}
          </div>
        </div>
      </div>
      <div className="info">{d.subtitle}</div>
      <div className="divider" />
      <div>
        <strong><Icon name="clinic" size={16} />{' '}
          {isPublic
            ? <a className="plain-link" href={`#/clinic/${d.clinicId}`}>{d.clinicName}</a>
            : d.clinicName}
        </strong>
        <div className="muted">{d.clinicAddress}</div>
      </div>
      <div className="between">
        <div className="price">{money(d.price, t)}
          <small>{d.durationMinutes} {t.minutes} · {t.consultation}</small>
        </div>
        <div className="row">
          {isPublic && (
            <a className="btn outline small" href={`#/doctor/${d.doctorId}`}>{t.viewProfile}</a>
          )}
          <button className="btn" onClick={() => openBooking(ctx, d)}>
            {ctx.role === 'Receptionist' ? t.walkIn : t.bookNow}
          </button>
        </div>
      </div>
    </article>
  );
}

function openBooking(ctx: Ctx, d: DoctorCard, rescheduleFrom?: Appointment) {
  if (!ctx.user) { openAuth(ctx, false); return; }
  ctx.setModal({
    title: rescheduleFrom ? ctx.t.reschedule
      : ctx.role === 'Receptionist' ? ctx.t.walkIn : ctx.t.bookAppointment,
    body: <BookingForm ctx={ctx} doctor={d} rescheduleFrom={rescheduleFrom} />,
  });
}

function BookingForm({ ctx, doctor, rescheduleFrom }:
  { ctx: Ctx; doctor: DoctorCard; rescheduleFrom?: Appointment }) {
  const { t, lang } = ctx;
  const [avail, setAvail] = useState<Availability | null>(null);
  const [date, setDate] = useState('');
  const [slot, setSlot] = useState<{ sessionId: number; start: number } | null>(null);
  const [patientId, setPatientId] = useState('');
  const [walkIn, setWalkIn] = useState({ name: '', phone: '' });
  const [payMethod, setPayMethod] = useState<'Cash' | 'Online'>('Cash');
  const walkInMode = ctx.role === 'Receptionist';
  const onlinePayAllowed = ctx.role === 'Patient' && !rescheduleFrom && !walkInMode &&
    ctx.onlinePaymentsEnabled && avail?.onlinePaymentsEnabled === true;

  useEffect(() => {
    api<Availability>(`/api/public/availability?doctorId=${doctor.doctorId}&clinicId=${doctor.clinicId}`)
      .then((a) => {
        setAvail(a);
        // Default to the first date that still has bookable slots
        // (today may already be over in the evening).
        const dur = a.durationMinutes;
        const firstWithSlots = a.sessions.find((s) => {
          if (s.capacity !== null && s.bookedCount >= s.capacity) return false;
          for (let m = s.startMinutes; m + dur <= s.endMinutes; m += dur) {
            if (s.date === a.today && m <= a.nowMinutes) continue;
            if (s.busy.some((b) => b.startMinutes < m + dur
              && b.startMinutes + b.durationMinutes > m)) continue;
            return true;
          }
          return false;
        });
        setDate(firstWithSlots?.date ?? a.sessions[0]?.date ?? '');
      })
      .catch((e) => ctx.showToast(e instanceof Error ? e.message : 'Error'));
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [doctor.doctorId, doctor.clinicId]);

  useEffect(() => {
    if (ctx.patients.length && !patientId) setPatientId(String(ctx.patients[0].id));
  }, [ctx.patients, patientId]);

  if (!avail) return <p className="muted">{t.loading}</p>;
  const days = [...new Set(avail.sessions.map((s) => s.date))];
  const duration = avail.durationMinutes;
  const slots: { sessionId: number; start: number }[] = [];
  for (const s of avail.sessions.filter((x) => x.date === date)) {
    if (s.capacity !== null && s.bookedCount >= s.capacity) continue;
    for (let m = s.startMinutes; m + duration <= s.endMinutes; m += duration) {
      if (s.date === avail.today && m <= avail.nowMinutes) continue;
      if (s.busy.some((b) => b.startMinutes < m + duration
        && b.startMinutes + b.durationMinutes > m)) continue;
      slots.push({ sessionId: s.sessionId, start: m });
    }
  }

  async function submit(e: React.FormEvent) {
    e.preventDefault();
    if (!slot) { ctx.showToast(t.chooseTime); return; }
    try {
      let created: Appointment | null = null;
      if (rescheduleFrom) {
        await post(`/api/appointments/${rescheduleFrom.id}/reschedule`,
          { sessionID: slot.sessionId, startMinutes: slot.start });
      } else if (walkInMode) {
        await post('/api/appointments', {
          sessionID: slot.sessionId, startMinutes: slot.start,
          walkInName: walkIn.name, walkInPhone: walkIn.phone, paymentMethod: 'Cash',
        });
      } else {
        created = await post<Appointment>('/api/appointments', {
          sessionID: slot.sessionId, startMinutes: slot.start,
          patientID: Number(patientId), paymentMethod: payMethod,
        });
      }
      ctx.setModal(null);
      if (created && payMethod === 'Online') {
        ctx.showToast(t.holdCreated);
        ctx.go('appointments');
        openPayOnline(ctx, created);
        return;
      }
      ctx.showToast(t.bookedOk);
      ctx.go('appointments');
    } catch (err) {
      ctx.showToast(err instanceof Error ? err.message : 'Error');
    }
  }

  return (
    <form onSubmit={submit}>
      <div className="row">
        <div className="avatar big">{initials(doctor.doctorName)}</div>
        <div>
          <h3>{doctor.doctorName}</h3>
          <div className="specialty">{specialtyName(doctor.specialty, lang)}</div>
          <small>{doctor.clinicName}</small>
        </div>
      </div>
      <div>
        <label>{t.selectDate}</label>
        <div className="days">
          {days.map((day) => {
            const dt = new Date(day + 'T12:00:00');
            const loc = lang === 'ar' ? 'ar-EG' : 'en-GB';
            return (
              <button type="button" key={day}
                className={`day ${day === date ? 'active' : ''}`}
                onClick={() => { setDate(day); setSlot(null); }}>
                {dt.toLocaleDateString(loc, { weekday: 'short' })}
                <b>{dt.toLocaleDateString(loc, { day: 'numeric' })}</b>
                {dt.toLocaleDateString(loc, { month: 'short' })}
              </button>
            );
          })}
        </div>
      </div>
      <div>
        <label>{t.availableTimes}</label>
        {slots.length === 0 ? (
          <p className="muted">{t.noTimes}</p>
        ) : (
          <div className="slots">
            {slots.map((s) => (
              <button type="button" key={`${s.sessionId}-${s.start}`}
                className={`slot ${slot?.sessionId === s.sessionId && slot?.start === s.start ? 'active' : ''}`}
                onClick={() => setSlot(s)}>
                {fmtTime(s.start, lang)}
              </button>
            ))}
          </div>
        )}
      </div>
      {walkInMode ? (
        <>
          <div><label>{t.patientName}</label>
            <input required value={walkIn.name}
              onChange={(e) => setWalkIn({ ...walkIn, name: e.target.value })} /></div>
          <div><label>{t.phone}</label>
            <input required type="tel" value={walkIn.phone}
              onChange={(e) => setWalkIn({ ...walkIn, phone: e.target.value })} /></div>
        </>
      ) : !rescheduleFrom && (
        <div>
          <label>{t.whoFor}</label>
          <select required value={patientId} onChange={(e) => setPatientId(e.target.value)}>
            {ctx.patients.map((p) => (
              <option key={p.id} value={p.id}>
                {p.fullName} · {relationshipLabel(p.relationshipType, t)}
              </option>
            ))}
          </select>
        </div>
      )}
      {onlinePayAllowed && (
        <div>
          <label>{t.paymentMethodLabel}</label>
          <div className="choice-grid">
            <button type="button" className={`choice ${payMethod === 'Cash' ? 'active' : ''}`}
              onClick={() => setPayMethod('Cash')}>
              <strong>{t.payCashOption}</strong>
              <small>{t.payAtClinic}</small>
            </button>
            <button type="button" className={`choice ${payMethod === 'Online' ? 'active' : ''}`}
              onClick={() => setPayMethod('Online')}>
              <strong>{t.payOnlineOption}</strong>
              <small>{t.payOnlineHint}</small>
            </button>
          </div>
        </div>
      )}
      {ctx.role === 'Patient' && !rescheduleFrom && avail &&
        (!ctx.onlinePaymentsEnabled || !avail.onlinePaymentsEnabled) && (
        <p className="muted" role="status">{t.cashOnlyPilot}</p>
      )}
      <div className="receipt">
        <div className="between">
          <span>{t.fee}</span><strong>{money(avail.price, t)}</strong>
        </div>
        {onlinePayAllowed && payMethod === 'Online' && avail.collectionModel === 'BookingDeposit' ? (
          <>
            <div className="between"><span>{t.payOnlineNow}</span><strong>{money(avail.requiredOnlineAmount, t)}</strong></div>
            <div className="between"><span>{t.payAtClinicBalance}</span><strong>{money(avail.clinicBalanceAmount, t)}</strong></div>
            <small>{t.depositIncluded}</small>
          </>
        ) : <small>
          {onlinePayAllowed && payMethod === 'Online' ? t.payOnlineHint : `${t.payAtClinic} · ${duration} ${t.minutes}`}
        </small>}
      </div>
      <button className="btn">
        {rescheduleFrom ? t.reschedule : onlinePayAllowed && payMethod === 'Online' ? t.payNow : t.confirmBooking}
      </button>
    </form>
  );
}

function relationshipLabel(rel: string | null, t: Dict): string {
  switch (rel) {
    case 'Self': return t.self;
    case 'Son': return t.son;
    case 'Daughter': return t.daughter;
    default: return t.other;
  }
}

function Portal({ ctx, page, sidebarOpen, setSidebarOpen, signOut, toggleLang }: {
  ctx: Ctx; page: Page; sidebarOpen: boolean;
  setSidebarOpen: (v: boolean) => void; signOut: () => void; toggleLang: () => void;
}) {
  const { t, user, role } = ctx;
  const unread = ctx.notifications.filter((n) => !n.isRead).length;
  const menu = menus[role] ?? menus.Patient;
  const roleLabel = role === 'Patient' ? t.patient : role === 'Doctor' ? t.doctor
    : role === 'Receptionist' ? t.receptionist : t.admin;
  const pageTitle = t[(menu.find(([p]) => p === page)?.[2] ?? 'dashboard') as keyof Dict];

  return (
    <div className="shell">
      <aside className={sidebarOpen ? 'open' : ''}>
        <Brand t={t} />
        <div className="nav-label">{roleLabel}</div>
        {menu.map(([p, icon, label]) => (
          <button key={p} className={`nav ${page === p ? 'active' : ''}`}
            onClick={() => ctx.go(p)}>
            <Icon name={icon} />{t[label]}
          </button>
        ))}
        <div className="spacer" />
        <div className="nav-label">{t.profile}</div>
        <button className="nav" onClick={() => openProfile(ctx, signOut)}>
          <Icon name="family" />{t.profile}
        </button>
        <button className="nav" onClick={toggleLang}>
          <Icon name="search" />{t.langToggle}
        </button>
        <button className="nav" onClick={signOut}>
          <Icon name="logout" />{t.signOut}
        </button>
        <button className="nav mobile" onClick={() => setSidebarOpen(false)}>{t.close}</button>
      </aside>

      <div className="workspace">
        <header className="topbar">
          <div className="row">
            <button className="mobile" aria-label="menu"
              onClick={() => setSidebarOpen(!sidebarOpen)}>
              <Icon name="menu" size={23} />
            </button>
            <strong>{pageTitle}</strong>
          </div>
          <div className="row">
            <button aria-label={t.notifications} onClick={() => ctx.go('notifications')}>
              <Icon name="bell" />
              {unread > 0 && <span className="badge">{unread}</span>}
            </button>
            <button className="user" onClick={() => openProfile(ctx, signOut)}>
              <div className="avatar">{initials(user!.fullName)}</div>
              <div className="desktop">
                <strong>{user!.fullName}</strong><br /><small>{roleLabel}</small>
              </div>
            </button>
          </div>
        </header>
        <main className="stack">
          <PageContent ctx={ctx} page={page} />
        </main>
        <footer>{t.footer}</footer>
      </div>
    </div>
  );
}

function openProfile(ctx: Ctx, signOut: () => void) {
  const { t, user, role } = ctx;
  const roleLabel = role === 'Patient' ? t.patient : role === 'Doctor' ? t.doctor
    : role === 'Receptionist' ? t.receptionist : t.admin;
  ctx.setModal({
    title: t.profile,
    body: (
      <div className="stack">
        <div className="avatar big">{initials(user!.fullName)}</div>
        <div>
          <h2>{user!.fullName}</h2>
          <p className="muted" dir="ltr" style={{ textAlign: 'start' }}>{user!.email}</p>
        </div>
        <div className="receipt">{t.accountRole}: {roleLabel}</div>
        <button className="btn light" onClick={() => ctx.setModal({
          title: t.notificationPreferences, body: <NotificationPreferencesForm ctx={ctx} />
        })}>{t.notificationPreferences}</button>
        <button className="btn outline" onClick={signOut}>{t.signOut}</button>
      </div>
    ),
  });
}

function NotificationPreferencesForm({ ctx }: { ctx: Ctx }) {
  const { t } = ctx;
  const [language, setLanguage] = useState<'ar' | 'en'>(ctx.lang);
  const [reminders, setReminders] = useState(true);
  const [updates, setUpdates] = useState(true);
  const [loaded, setLoaded] = useState(false);
  const [saving, setSaving] = useState(false);
  useEffect(() => {
    void api<{ preferredLanguage: 'ar' | 'en'; emailRemindersEnabled: boolean; emailUpdatesEnabled: boolean }>(
      '/api/notifications/preferences').then((p) => {
        setLanguage(p.preferredLanguage); setReminders(p.emailRemindersEnabled); setUpdates(p.emailUpdatesEnabled);
      }).finally(() => setLoaded(true));
  }, []);
  async function save() {
    setSaving(true);
    try {
      await put('/api/notifications/preferences', {
        preferredLanguage: language, emailRemindersEnabled: reminders, emailUpdatesEnabled: updates
      });
      ctx.showToast(t.savePreferences);
    } catch (e) { ctx.showToast(e instanceof Error ? e.message : 'Error'); }
    finally { setSaving(false); }
  }
  if (!loaded) return <div className="empty"><p>{t.loading}</p></div>;
  return <div className="stack">
    <label>{t.preferredLanguage}
      <select value={language} onChange={(e) => setLanguage(e.target.value as 'ar' | 'en')}>
        <option value="ar">العربية</option><option value="en">English</option>
      </select>
    </label>
    <label className="row"><input type="checkbox" checked={reminders} onChange={(e) => setReminders(e.target.checked)} />{t.emailReminders}</label>
    <label className="row"><input type="checkbox" checked={updates} onChange={(e) => setUpdates(e.target.checked)} />{t.emailUpdates}</label>
    <button className="btn" disabled={saving} onClick={() => void save()}>{t.savePreferences}</button>
  </div>;
}

function PageContent({ ctx, page }: { ctx: Ctx; page: Page }) {
  const { t } = ctx;
  switch (page) {
    case 'dashboard': return <Dashboard ctx={ctx} />;
    case 'find':
    case 'walkin':
      return (<><h1>{page === 'walkin' ? t.walkIn : t.findDoctor}</h1><Directory ctx={ctx} /></>);
    case 'appointments':
      return (
        <>
          <div className="between">
            <h1>{t.appointments}</h1>
            {ctx.role === 'Patient' && (
              <button className="btn" onClick={() => ctx.go('find')}>{t.bookAppointment}</button>
            )}
          </div>
          <AppointmentList ctx={ctx} list={ctx.appointments} />
        </>
      );
    case 'family': return <FamilyPage ctx={ctx} />;
    case 'queue': return <QueuePage ctx={ctx} />;
    case 'payments':
      return ctx.role === 'PlatformAdmin' ? <AdminPaymentsPage ctx={ctx} /> : <PaymentsPage ctx={ctx} />;
    case 'notifications': return <NotificationsPage ctx={ctx} />;
    case 'doctors': return <AdminDoctors ctx={ctx} />;
    case 'clinics': return <AdminClinics ctx={ctx} />;
    case 'sessions': return <SessionsPage ctx={ctx} />;
    case 'schedule': return <MySchedulePage ctx={ctx} />;
    case 'followups':
      return ctx.role === 'Receptionist'
        ? <ReceptionFollowUpQueue t={t} lang={ctx.lang} clinics={ctx.clinics} showToast={ctx.showToast} refresh={ctx.refresh} />
        : <Dashboard ctx={ctx} />;
    case 'schedules': return <AdminSchedulesPage ctx={ctx} />;
    case 'assignments': return <AdminAssignmentsPage ctx={ctx} />;
    case 'receptionists': return <AdminReceptionistsPage ctx={ctx} />;
    case 'users': return <AdminUsersPage ctx={ctx} />;
    case 'reviews': return <AdminReviewsPage ctx={ctx} />;
    case 'inbox': return <AdminInboxPage ctx={ctx} />;
    case 'auditlogs': return ctx.role === 'PlatformAdmin' ? <AuditLogsPage t={t} lang={ctx.lang} /> : null;
    case 'reports': return <ReportsPage ctx={ctx} />;
    default: return <Dashboard ctx={ctx} />;
  }
}

function todayStr(): string {
  const now = new Date();
  return `${now.getFullYear()}-${String(now.getMonth() + 1).padStart(2, '0')}-${String(now.getDate()).padStart(2, '0')}`;
}

function newKey(prefix: string): string {
  const c = globalThis.crypto as Crypto | undefined;
  if (c && typeof c.randomUUID === 'function') return `${prefix}-${c.randomUUID()}`;
  return `${prefix}-${Date.now()}-${Math.random().toString(36).slice(2)}`;
}

function useNow(intervalMs = 1000): number {
  const [now, setNow] = useState(() => Date.now());
  useEffect(() => {
    const id = window.setInterval(() => setNow(Date.now()), intervalMs);
    return () => window.clearInterval(id);
  }, [intervalMs]);
  return now;
}

function holdLeftMs(a: Appointment, now: number): number {
  if (!a.holdExpiresAt) return 0;
  return Math.max(0, Date.parse(a.holdExpiresAt) - now);
}

function fmtCountdown(ms: number): string {
  const total = Math.ceil(ms / 1000);
  const m = Math.floor(total / 60);
  const s = total % 60;
  return `${String(m).padStart(2, '0')}:${String(s).padStart(2, '0')}`;
}

function openPayOnline(ctx: Ctx, a: Appointment) {
  const { t } = ctx;
  ctx.setModal({
    title: t.payOnlineTitle,
    body: (
      <div className="stack">
        <div className="receipt">
          <h2>{a.doctorName}</h2>
          <p>{a.clinicName} · {fmtDate(a.date, ctx.lang)} · {fmtTime(a.startMinutes, ctx.lang)}</p>
          <p className="muted">{t.patientCol}: {a.patientName}</p>
          <div className="between" style={{ marginTop: 10 }}>
            <span>{t.fee}</span><strong style={{ fontSize: 22 }}>{money(a.price, t)}</strong>
          </div>
        </div>
        <p className="muted">{t.payOnlineDesc}</p>
        <PayOnlineButton ctx={ctx} a={a} />
      </div>
    ),
  });
}

function PayOnlineButton({ ctx, a }: { ctx: Ctx; a: Appointment }) {
  const { t } = ctx;
  const keyRef = useRef('');
  const [busy, setBusy] = useState(false);
  if (!keyRef.current) keyRef.current = newKey(`pay-${a.id}`);
  async function pay() {
    if (busy) return;
    setBusy(true);
    try {
      // One idempotency key per modal session: a retried click never double-charges.
      await post(`/api/appointments/${a.id}/pay-online`, { idempotencyKey: keyRef.current });
      ctx.setModal(null);
      ctx.showToast(t.payOnlineSuccess);
      await ctx.refresh();
    } catch (e) {
      setBusy(false);
      ctx.showToast(e instanceof Error ? e.message : 'Error');
      await ctx.refresh();
    }
  }
  return (
    <button className="btn" disabled={busy} onClick={() => void pay()}>
      <Icon name="money" size={17} /> {t.confirmPay}
    </button>
  );
}

function Stat({ title, value, icon }: { title: string; value: string; icon: string }) {
  return (
    <div className="card stat">
      <div className="between">
        <span className="muted">{title}</span>
        <span className="stat-icon"><Icon name={icon} size={21} /></span>
      </div>
      <strong>{value}</strong>
    </div>
  );
}

function Dashboard({ ctx }: { ctx: Ctx }) {
  const { t, lang, role, user } = ctx;
  if (role === 'Doctor') return <DoctorWorkspace ctx={ctx} />;
  const today = todayStr();
  const a = ctx.appointments;
  const current = a.filter((x) => x.date === today);
  const upcoming = a.filter((x) => x.date >= today
    && ['Confirmed', 'CheckedIn', 'InConsultation'].includes(x.status));
  const completed = a.filter((x) => x.status === 'Completed');
  const paid = a.filter((x) => x.paid);
  const revenue = paid.reduce((n, x) => n + x.price - x.refundedAmount, 0);

  let stats: React.ReactNode;
  let action: React.ReactNode;
  let description: string;
  if (role === 'Patient') {
    stats = (<>
      <Stat title={t.upcomingVisits} value={String(upcoming.length)} icon="calendar" />
      <Stat title={t.completedVisits} value={String(completed.length)} icon="check" />
      <Stat title={t.familyProfiles} value={String(ctx.patients.length)} icon="family" />
      <Stat title={t.payments} value={String(paid.length)} icon="money" />
    </>);
    action = <button className="btn white" onClick={() => ctx.go('find')}>
      <Icon name="plus" size={17} /> {t.bookAppointment}</button>;
    description = t.descPatient;
  } else if (role === 'Doctor') {
    stats = (<>
      <Stat title={t.todaysVisits} value={String(current.length)} icon="calendar" />
      <Stat title={t.waiting} value={String(current.filter((x) => x.status === 'CheckedIn').length)} icon="queue" />
      <Stat title={t.inConsultation} value={String(current.filter((x) => x.status === 'InConsultation').length)} icon="doctor" />
      <Stat title={t.completedToday} value={String(current.filter((x) => x.status === 'Completed').length)} icon="check" />
    </>);
    action = <button className="btn white" onClick={() => ctx.go('queue')}>{t.openQueue}</button>;
    description = t.descDoctor;
  } else if (role === 'Receptionist') {
    stats = (<>
      <Stat title={t.todaysVisits} value={String(current.length)} icon="calendar" />
      <Stat title={t.waiting} value={String(current.filter((x) => x.status === 'CheckedIn').length)} icon="queue" />
      <Stat title={t.cashCollected} value={money(revenue, t)} icon="money" />
      <Stat title={t.completedVisits} value={String(completed.length)} icon="check" />
    </>);
    action = <button className="btn white" onClick={() => ctx.go('walkin')}>
      <Icon name="plus" size={17} /> {t.newWalkIn}</button>;
    description = t.descReception;
  } else {
    stats = (<>
      <Stat title={t.totalDoctors} value={String(ctx.reports?.totalDoctors ?? new Set(ctx.doctors.map((d) => d.doctorId)).size)} icon="doctor" />
      <Stat title={t.totalClinics} value={String(ctx.reports?.totalClinics ?? ctx.clinics.length)} icon="clinic" />
      <Stat title={t.totalAppointments} value={String(ctx.reports?.totalAppointments ?? a.length)} icon="calendar" />
      <Stat title={t.revenue} value={money(ctx.reports?.revenue ?? revenue, t)} icon="money" />
    </>);
    action = <button className="btn white" onClick={() => ctx.go('reports')}>{t.viewReports}</button>;
    description = t.descAdmin;
  }

  const first = user!.fullName.replace(/^د\.\s*/, '').split(' ')[0];
  const roleLabel = role === 'Patient' ? t.patient : role === 'Doctor' ? t.doctor
    : role === 'Receptionist' ? t.receptionist : t.admin;
  return (
    <>
      <section className="hero">
        <div className="hero-content">
          <div className="eyebrow">{fmtDate(today, lang)} · {roleLabel}</div>
          <h1>{t.welcome}، {first}.</h1>
          <p>{description}</p>
          {action}
        </div>
        <div className="hero-art"><Icon name="heart" size={112} /></div>
      </section>
      <div className="stats">{stats}</div>
      {role === 'Patient' && (
        <PatientFollowUpsCard t={t} lang={lang} showToast={ctx.showToast} refresh={ctx.refresh} />
      )}
      <div className="between">
        <h2>{role === 'Patient' ? t.upcomingAppointments : t.todaysAppointments}</h2>
        <button className="link" onClick={() => ctx.go('appointments')}>{t.viewAll}</button>
      </div>
      <AppointmentList ctx={ctx}
        list={(role === 'Patient' ? upcoming : current).slice(0, 6)} />
      {role === 'Patient' && (
        <>
          <div className="between">
            <h2>{t.exploreDoctors}</h2>
            <button className="link" onClick={() => ctx.go('find')}>{t.viewAll}</button>
          </div>
          <div className="grid">
            {ctx.doctors.slice(0, 3).map((d) => (
              <DoctorCardView key={`${d.doctorId}-${d.clinicId}`} ctx={ctx} d={d} />
            ))}
          </div>
        </>
      )}
    </>
  );
}

type ChartTab = 'visits' | 'cases' | 'followups';

function DoctorWorkspace({ ctx }: { ctx: Ctx }) {
  const { t, lang } = ctx;
  const showToast = ctx.showToast;
  const [overview, setOverview] = useState<DoctorWorkspaceOverview | null>(null);
  const [overviewLoading, setOverviewLoading] = useState(true);
  const [overviewError, setOverviewError] = useState(false);
  const [patientId, setPatientId] = useState<number | null>(null);
  const [timeline, setTimeline] = useState<DoctorTimeline | null>(null);
  const [chartLoading, setChartLoading] = useState(false);
  const [chartError, setChartError] = useState(false);
  const [chartTab, setChartTab] = useState<ChartTab>('visits');
  const [appointmentId, setAppointmentId] = useState<number | null>(null);
  const [body, setBody] = useState('');
  const [version, setVersion] = useState(0);
  const [caseId, setCaseId] = useState<number | null>(null);
  const [followCaseId, setFollowCaseId] = useState<number | null>(null);
  const [caseLabel, setCaseLabel] = useState('');
  const [followDue, setFollowDue] = useState('');
  const [followPlan, setFollowPlan] = useState('');
  const [addendum, setAddendum] = useState('');
  const [busy, setBusy] = useState(false);
  const [wsView, setWsView] = useState<'today' | 'cases'>('today');
  const [briefToken, setBriefToken] = useState(0);
  const [selectedCaseId, setSelectedCaseId] = useState<number | null>(null);

  const errorText = useCallback((e: unknown, fallback: string) => {
    const code = e instanceof Error ? e.message : '';
    const map: Record<string, string> = {
      note_version_conflict: t.noteConflict,
      note_finalized_use_addendum: t.noteFinalImmutable,
      note_already_finalized: t.noteFinalImmutable,
      finalize_note_first: t.finalizeFirst,
      note_case_immutable: t.noteCaseImmutable,
      follow_up_invalid: t.followUpInvalid,
      available_session_not_found: t.noFollowUpSlots,
      appointment_slot_conflict: t.slotConflict,
      follow_up_not_schedulable: t.followUpAlreadyBooked,
      complete_appointment_first: t.completeAppointmentFirst,
      complete_booked_appointment_only: t.completeAppointmentFirst,
      cancel_booked_appointment_first: t.cancelBookedFirst,
      follow_up_terminal: t.followUpTerminal,
      follow_up_transition_invalid: t.followUpTerminal,
      book_through_available_session: t.bookThroughSlot,
      case_already_closed: t.caseAlreadyClosed,
      note_body_invalid: t.noteBodyInvalid,
      addendum_body_invalid: t.noteBodyInvalid,
      case_label_invalid: t.caseLabelInvalid,
      follow_up_status_invalid: t.followUpInvalid,
      patient_not_found: t.chartUnavailable,
      encounter_not_found: t.recordUnavailable,
      case_not_found: t.recordUnavailable,
      follow_up_not_found: t.recordUnavailable,
      note_not_found: t.recordUnavailable,
    };
    return code && map[code] ? map[code] : (e instanceof Error && e.message ? e.message : fallback);
  }, [t]);

  const loadOverview = useCallback(async () => {
    setOverviewLoading(true);
    setOverviewError(false);
    try { setOverview(await api<DoctorWorkspaceOverview>('/api/doctor-workspace/overview')); }
    catch (e) {
      setOverviewError(true);
      showToast(e instanceof Error ? e.message : t.overviewFailed);
    } finally { setOverviewLoading(false); }
  }, [showToast, t]);

  useEffect(() => { void loadOverview(); }, [loadOverview]);

  const reloadChart = useCallback(async (id: number, selectAppointment?: number | null) => {
    setChartLoading(true);
    setChartError(false);
    try {
      const chart = await api<DoctorTimeline>(`/api/doctor-workspace/patients/${id}/timeline`);
      setTimeline(chart);
      const encounter = chart.encounters.find((e) => e.appointmentId === selectAppointment) ?? chart.encounters[0];
      setAppointmentId(encounter?.appointmentId ?? null);
      const note = chart.notes.find((n) => n.appointmentId === encounter?.appointmentId);
      setBody(note?.body ?? '');
      setVersion(note?.version ?? 0);
      const initialCase = note?.careCaseId ?? chart.cases.find((c) => c.status === 'Open')?.caseId ?? null;
      setCaseId(initialCase);
      setFollowCaseId(initialCase);
      setAddendum('');
    } catch (e) {
      setChartError(true);
      setTimeline(null);
      setPatientId(null);
      showToast(errorText(e, t.chartUnavailable));
    } finally { setChartLoading(false); }
  }, [showToast, errorText, t]);

  const activeNote = timeline?.notes.find((n) => n.appointmentId === appointmentId);
  const activeEncounter = timeline?.encounters.find((e) => e.appointmentId === appointmentId);
  const noteEditable = !activeNote || activeNote.status === 'Draft';
  const noteDirty = appointmentId !== null && noteEditable && body !== (activeNote?.body ?? '');
  const dirty = noteDirty || addendum.trim().length > 0 || followDue.length > 0 ||
    followPlan.trim().length > 0 || caseLabel.trim().length > 0;

  useEffect(() => {
    if (!dirty) return;
    const handler = (e: BeforeUnloadEvent) => { e.preventDefault(); e.returnValue = ''; };
    window.addEventListener('beforeunload', handler);
    return () => window.removeEventListener('beforeunload', handler);
  }, [dirty]);

  const confirmDiscard = () => !dirty || window.confirm(t.unsavedLeaveConfirm);

  const openPatient = (id: number, targetAppointment?: number) => {
    const samePatient = patientId === id;
    const sameEncounter = targetAppointment === undefined || targetAppointment === appointmentId;
    if (samePatient && sameEncounter) { setChartTab('visits'); return; }
    if (!confirmDiscard()) return;
    if (!samePatient) { setTimeline(null); setChartError(false); }
    setWsView('today');
    setPatientId(id);
    setChartTab('visits');
    void reloadChart(id, targetAppointment ?? null);
  };

  const closeChart = () => {
    if (!confirmDiscard()) return;
    setPatientId(null); setTimeline(null); setChartError(false);
    setAppointmentId(null); setBody(''); setVersion(0); setAddendum('');
    setCaseId(null); setFollowCaseId(null); setCaseLabel('');
  };

  const selectEncounter = (id: number) => {
    if (id === appointmentId) return;
    if (!confirmDiscard()) return;
    setAppointmentId(id);
    const note = timeline?.notes.find((x) => x.appointmentId === id);
    setBody(note?.body ?? '');
    setVersion(note?.version ?? 0);
    setAddendum('');
    const nextCase = note?.careCaseId ?? timeline?.cases.find((x) => x.status === 'Open')?.caseId ?? null;
    setCaseId(nextCase);
    setFollowCaseId(nextCase);
  };

  async function mutate(fn: () => Promise<unknown>, message?: string, refreshChart = true): Promise<boolean> {
    setBusy(true);
    try {
      await fn();
      if (message) showToast(message);
      await loadOverview();
      if (refreshChart && patientId !== null) await reloadChart(patientId, appointmentId);
      setBriefToken((n) => n + 1);
      void ctx.refresh().catch(() => {});
      return true;
    } catch (e) {
      showToast(errorText(e, t.clinicalSaveFailed));
      return false;
    } finally { setBusy(false); }
  }

  const timeLabel = (iso: string) => new Date(iso).toLocaleString(lang === 'ar' ? 'ar-EG' : 'en-GB', {
    dateStyle: 'medium', timeStyle: 'short', timeZone: 'Africa/Cairo'
  });
  const cairoParts = (iso: string) => {
    const parts = new Intl.DateTimeFormat('en-GB', { timeZone: 'Africa/Cairo', year: 'numeric', month: '2-digit',
      day: '2-digit', hour: '2-digit', minute: '2-digit', hourCycle: 'h23' }).formatToParts(new Date(iso));
    const get = (type: string) => parts.find((part) => part.type === type)?.value ?? '00';
    return { date: `${get('year')}-${get('month')}-${get('day')}`, minutes: Number(get('hour')) * 60 + Number(get('minute')) };
  };

  const isBookedEncounterCompleted = (item: DoctorFollowUp) => {
    if (!item.bookedAppointmentId) return false;
    const fromTimeline = timeline?.encounters.find((e) => e.appointmentId === item.bookedAppointmentId)?.status;
    const fromCtx = ctx.appointments.find((a) => a.id === item.bookedAppointmentId)?.status;
    return fromTimeline === 'Completed' || fromCtx === 'Completed';
  };

  async function openFollowUpSlots(item: DoctorFollowUp) {
    try {
      const data = await api<{ slots: FollowUpSlot[] }>(`/api/doctor-workspace/follow-ups/${item.id}/slots?days=21`);
      if (!data.slots.length) { showToast(t.noFollowUpSlots); return; }
      ctx.setModal({
        title: t.chooseSlot,
        body: <DoctorFollowUpSlotModal t={t} lang={lang} slots={data.slots} busy={busy}
          onPick={(slot) => {
            ctx.setModal(null);
            void mutate(() => post(`/api/doctor-workspace/follow-ups/${item.id}/book`, {
              sessionId: slot.sessionId, startMinutes: slot.startMinutes,
            }), t.followUpBooked);
          }} />,
      });
    } catch (e) { showToast(errorText(e, t.noFollowUpSlots)); }
  }

  function openFulfillFollowUp(item: DoctorFollowUp) {
    ctx.setModal({
      title: t.followUpFulfillNext,
      body: <FulfillFollowUpForm t={t} lang={lang} item={item} showToast={showToast}
        onDone={async () => {
          ctx.setModal(null);
          await loadOverview();
          if (patientId !== null) await reloadChart(patientId, appointmentId);
          setBriefToken((n) => n + 1);
        }} />,
    });
  }

  function changeFollowUpStatus(item: DoctorFollowUp, status: 'Cancelled' | 'Completed') {
    const confirmText = status === 'Cancelled' ? t.cancelFollowUpConfirm : t.completeFollowUpConfirm;
    if (!window.confirm(confirmText)) return;
    void mutate(() => put(`/api/doctor-workspace/follow-ups/${item.id}/status`, { status }),
      status === 'Cancelled' ? t.followUpCancelled : t.followUpCompleted);
  }

  const followUpCard = (item: DoctorFollowUp, patientName?: string) => {
    const schedulable = ['NeedsScheduling', 'NeedsRescheduling', 'MissedAppointment'].includes(item.status) &&
      !item.bookedAppointmentId;
    const missed = item.status === 'NeedsRescheduling' || item.status === 'MissedAppointment';
    return (
      <div className={`receipt stack tight ${item.isOverdue || missed ? 'overdue' : ''}`} key={item.id}>
        <div className="between wrap-row">
          <div>
            {patientName && <><strong>{patientName}</strong><br /></>}
            <span className="wrap-text">{cairoDateTime(item.dueAtUtc, lang)} · {item.plan}</span>
          </div>
          <div className="row wrap-row tight-row">
            <span className={`badge ${followUpBadge(item.status)}`}>{followUpLabel(item.status, t)}</span>
            {item.isOverdue && <span className="badge danger-badge">{t.followUpOverdue}</span>}
          </div>
        </div>
        {item.status === 'NeedsScheduling' && <small className="muted">{t.followUpRecommendedHint}</small>}
        {missed && (
          <small className="danger-text">
            {t.followUpLastMissed}: {item.lastMissedKind === 'NoShow' ? t.followUpMissedNoShow : t.followUpMissedCancelled}
            {item.lastMissedAppointmentId ? ` #${item.lastMissedAppointmentId}` : ''} · {t.followUpReconcileHint}
          </small>
        )}
        {item.status === 'Scheduled' && item.bookedAppointmentId &&
          <small>{t.bookedAppointment} #{item.bookedAppointmentId}</small>}
        <div className="row wrap-row">
          <button type="button" className="btn small outline" disabled={busy}
            onClick={() => openPatient(item.patientId, item.sourceAppointmentId)}>{t.openSourceVisit}</button>
          {schedulable && <button type="button" className="btn small" disabled={busy}
            onClick={() => void openFollowUpSlots(item)}>{t.followUpPreviewSlots}</button>}
          {schedulable && <button type="button" className="btn small light" disabled={busy}
            onClick={() => changeFollowUpStatus(item, 'Cancelled')}>{t.cancelFollowUp}</button>}
          {item.status === 'Scheduled' && isBookedEncounterCompleted(item) &&
            <button type="button" className="btn small" disabled={busy}
              onClick={() => openFulfillFollowUp(item)}>{t.followUpFulfillNext}</button>}
        </div>
      </div>
    );
  };

  async function saveDraft() {
    if (!appointmentId || !body.trim()) return;
    await mutate(async () => {
      const saved = await put<{ version: number }>(`/api/doctor-workspace/appointments/${appointmentId}/note`,
        { body, version, caseId });
      setVersion(saved.version);
    }, t.noteSaved);
  }

  async function finalizeNote() {
    if (!appointmentId || !activeNote || noteDirty) return;
    if (!window.confirm(t.finalizeConfirm)) return;
    await mutate(() => post(`/api/doctor-workspace/appointments/${appointmentId}/note/finalize`, { version }),
      t.noteFinal);
  }

  async function addAddendum() {
    if (!appointmentId || !addendum.trim()) return;
    const text = addendum;
    await mutate(async () => {
      await post(`/api/doctor-workspace/appointments/${appointmentId}/note/addenda`, { body: text });
      setAddendum('');
    }, t.addendumSaved);
  }

  async function createCase() {
    if (!appointmentId || !caseLabel.trim()) return;
    const label = caseLabel;
    await mutate(async () => {
      await post('/api/doctor-workspace/cases', { appointmentId, label });
      setCaseLabel('');
    }, t.caseCreated);
  }

  async function closeCase(id: number) {
    const target = timeline?.cases.find((c) => c.caseId === id);
    const outcome = window.prompt(t.caseCloseOutcomeHint);
    if (outcome === null) return;
    if (!outcome.trim()) { showToast(t.caseOutcomeRequired); return; }
    if (!window.confirm(t.closeCaseConfirm)) return;
    await mutate(() => post(`/api/doctor-workspace/cases/${id}/close`, {
      version: target?.version, outcome: outcome.trim(),
    }), t.caseClosed);
  }

  async function createFollowUp() {
    if (!appointmentId || !followDue || !followPlan.trim()) return;
    let dueAtUtc: string;
    try { dueAtUtc = cairoInputToUtc(followDue); }
    catch { showToast(t.followUpInvalid); return; }
    const plan = followPlan;
    await mutate(async () => {
      await post('/api/doctor-workspace/follow-ups', { appointmentId, caseId: followCaseId, dueAtUtc, plan });
      setFollowDue(''); setFollowPlan('');
    }, t.followUpCreated);
  }

  const queueCurrent = overview?.queue.current ?? null;
  const queueNext = overview?.queue.next ?? [];
  const overdueFollowUps = overview ? overview.followUps.filter(({ item }) => item.isOverdue) : [];
  const dueTodayFollowUps = overview
    ? overview.followUps.filter(({ item }) => !item.isOverdue && cairoParts(item.dueAtUtc).date === overview.date)
    : [];
  const upcomingFollowUps = overview
    ? overview.followUps.filter(({ item }) => !item.isOverdue && cairoParts(item.dueAtUtc).date !== overview.date)
    : [];

  return <div className="stack doctor-workspace">
    <section className="hero">
      <div className="hero-content"><div className="eyebrow">{overview ? fmtDate(overview.date, lang) : ''} · {t.doctor}</div>
        <h1>{t.clinicalWorkspace}</h1><p>{t.clinicalPrivacy}</p>
      </div><div className="hero-art"><Icon name="doctor" size={92} /></div>
    </section>
    <div className="stats">
      <Stat title={t.todaySchedule} value={String(overview?.appointments.length ?? 0)} icon="calendar" />
      <Stat title={t.openFollowUps} value={String(overview?.followUps.length ?? 0)} icon="clock" />
      <Stat title={t.overdueFollowUps} value={String(overdueFollowUps.length)} icon="check" />
      <Stat title={t.openCases} value={String(overview?.cases.length ?? 0)} icon="heart" />
    </div>
    <div className="tabs ws-tabs" role="tablist" aria-label={t.clinicalWorkspace}>
      <button type="button" role="tab" aria-selected={wsView === 'today'}
        className={`tab ${wsView === 'today' ? 'active' : ''}`}
        onClick={() => setWsView('today')}>{t.wsViewToday}</button>
      <button type="button" role="tab" aria-selected={wsView === 'cases'}
        className={`tab ${wsView === 'cases' ? 'active' : ''}`}
        onClick={() => setWsView('cases')}>{t.wsViewCases}</button>
    </div>
    {wsView === 'cases' ? (
      <DoctorCaseRegistry t={t} lang={lang} showToast={showToast}
        onOpenPatient={openPatient}
        onRefreshWorkspace={async () => { await loadOverview(); }}
        initialCaseId={selectedCaseId} />
    ) : (<>
    {overviewLoading && !overview ? <div className="card empty" role="status">{t.loading}</div>
      : overviewError && !overview ? <div className="card empty" role="alert"><h3>{t.overviewFailed}</h3>
          <div className="row" style={{ justifyContent: 'center' }}>
            <button type="button" className="btn small" onClick={() => void loadOverview()}>{t.wsRetry}</button>
          </div>
        </div>
      : overview && <>
        <div className="grid two">
          <section className="card stack" aria-label={t.currentConsultation}>
            <div className="between"><h2>{t.currentConsultation}</h2>
              <button type="button" className="btn small outline" onClick={() => ctx.go('queue')}>
                <Icon name="queue" size={16} /> {t.openQueue}</button></div>
            {queueCurrent ? <div className="receipt stack tight">
              <div className="between">
                <strong>#{queueCurrent.ticketNumber} · {queueCurrent.patientName}</strong>
                <span className="badge InConsultation">{queueEntryLabel(queueCurrent.entryStatus, t)}</span>
              </div>
              <small>{queueCurrent.clinicName} · {fmtTime(queueCurrent.startMinutes, lang)}</small>
              <div className="row">
                <button type="button" className="btn small"
                  onClick={() => openPatient(queueCurrent.patientId, queueCurrent.appointmentId)}>{t.openChart}</button>
              </div>
            </div> : <p className="muted">{t.noCurrentConsultation}</p>}
            <h3>{t.nextPatients}</h3>
            {queueNext.length === 0 ? <p className="muted">{t.noNextPatients}</p> : (
              <div className="stack tight">
                {queueNext.slice(0, 5).map((q) => (
                  <div className="between" key={q.appointmentId}>
                    <div><strong>#{q.ticketNumber} · {q.patientName}</strong><br />
                      <small>{fmtTime(q.startMinutes, lang)} · {q.clinicName}</small></div>
                    <button type="button" className="btn small outline"
                      onClick={() => openPatient(q.patientId, q.appointmentId)}>{t.openChart}</button>
                  </div>
                ))}
              </div>
            )}
          </section>
          <section className="card stack" aria-label={t.todaySchedule}>
            <div className="between"><h2>{t.todaySchedule}</h2><span className="muted">{t.timezoneCairo}</span></div>
            {overview.appointments.length === 0 ? <p className="muted">{t.noAppointments}</p> : overview.appointments.map((a) => (
              <div className="between" key={a.appointmentId}>
                <div>
                  <strong>{fmtTime(a.startMinutes, lang)} · {a.patientName}</strong><br />
                  <small>{a.clinicName} · {statusName(a.status, lang)}
                    {a.queueNumber != null ? ` · #${a.queueNumber}` : ''}
                    {a.queueEntryStatus ? ` · ${queueEntryLabel(a.queueEntryStatus, t)}` : ''}</small>
                </div>
                <button type="button" className="btn small outline"
                  onClick={() => openPatient(a.patientId, a.appointmentId)}>{t.openChart}</button>
              </div>
            ))}
            <button type="button" className="link" onClick={() => ctx.go('appointments')}>{t.viewAll}</button>
          </section>
        </div>
        <div className="grid two">
          <section className="card stack" aria-label={t.openFollowUps}>
            <div className="between"><h2>{t.openFollowUps}</h2><span className="muted">{t.timezoneCairo}</span></div>
            <div className="stack tight">
              <h3>{t.overdueFollowUps} · {overdueFollowUps.length}</h3>
              {overdueFollowUps.length === 0 ? <p className="muted">{t.noOverdueFollowUps}</p>
                : overdueFollowUps.map(({ item, patientName }) => followUpCard(item, patientName))}
            </div>
            <div className="stack tight">
              <h3>{t.dueTodayFollowUps} · {dueTodayFollowUps.length}</h3>
              {dueTodayFollowUps.length === 0 ? <p className="muted">{t.noDueTodayFollowUps}</p>
                : dueTodayFollowUps.map(({ item, patientName }) => followUpCard(item, patientName))}
            </div>
            <div className="stack tight">
              <h3>{t.upcomingFollowUps} · {upcomingFollowUps.length}</h3>
              {upcomingFollowUps.length === 0 ? <p className="muted">{t.noUpcomingFollowUps}</p>
                : upcomingFollowUps.map(({ item, patientName }) => followUpCard(item, patientName))}
            </div>
          </section>
          <section className="card stack" aria-label={t.openCases}>
            <h2>{t.openCases}</h2>
            {overview.cases.length === 0 ? <p className="muted">{t.noCases}</p> : overview.cases.map((c) => (
              <div className="between" key={c.caseId}>
                <div><strong>{c.patientName}</strong><br />
                  <small className="wrap-text">{c.label} · {timeLabel(c.updatedAtUtc)}</small></div>
                <button type="button" className="btn small outline" onClick={() => openPatient(c.patientId)}>{t.openChart}</button>
              </div>
            ))}
          </section>
        </div>
      </>}

    {patientId === null ? (
      <div className="card empty"><Icon name="doctor" size={42} />
        <h3>{t.patientTimeline}</h3><p>{t.selectPatientForChart}</p></div>
    ) : chartLoading && !timeline ? (
      <div className="card empty" role="status">{t.loadingChart}</div>
    ) : chartError || !timeline ? (
      <div className="card empty" role="alert"><h3>{t.chartLoadFailed}</h3>
        <div className="row" style={{ justifyContent: 'center' }}>
          <button type="button" className="btn small" onClick={() => void reloadChart(patientId)}>{t.wsRetry}</button>
          <button type="button" className="btn small light"
            onClick={() => { setPatientId(null); setChartError(false); }}>{t.closeChart}</button>
        </div>
      </div>
    ) : (
      <section className="card stack" aria-label={t.patientTimeline}>
        <div className="between">
          <div><h2>{t.patientTimeline}: {timeline.patient.name}</h2>
            <small>{t.visitHistory} · {timeline.encounters.length} · {t.timezoneCairo}</small></div>
          <div className="row">
            <button type="button" className="btn small outline" disabled={busy || chartLoading}
              onClick={() => { if (confirmDiscard()) void reloadChart(patientId, appointmentId); }}>{t.wsRefresh}</button>
            <button type="button" className="btn small light" onClick={closeChart}>{t.closeChart}</button>
          </div>
        </div>
        {patientId !== null && (
          <PreVisitBriefCard t={t} lang={lang} patientId={patientId} refreshToken={briefToken} />
        )}
        <div className="tabs" role="tablist" aria-label={t.patientTimeline}>
          {([
            ['visits', `${t.chartTabVisits} (${timeline.encounters.length})`],
            ['cases', `${t.chartTabCases} (${timeline.cases.filter((c) => c.status !== 'Closed').length})`],
            ['followups', `${t.chartTabFollowUps} (${timeline.followUps.filter((f) => ['NeedsScheduling', 'NeedsRescheduling', 'MissedAppointment', 'Scheduled'].includes(f.status)).length})`],
          ] as [ChartTab, string][]).map(([tab, label]) => (
            <button type="button" key={tab} role="tab" aria-selected={chartTab === tab}
              className={`tab ${chartTab === tab ? 'active' : ''}`} onClick={() => setChartTab(tab)}>{label}</button>
          ))}
        </div>

        {chartTab === 'visits' && <div role="tabpanel" className="stack">
          {timeline.encounters.length === 0 ? <p className="muted">{t.noEncounters}</p> : (
            <div className="encounter-list">
              {timeline.encounters.map((e) => (
                <button type="button" key={e.appointmentId}
                  className={`card encounter ${appointmentId === e.appointmentId ? 'active' : ''}`}
                  aria-pressed={appointmentId === e.appointmentId}
                  onClick={() => selectEncounter(e.appointmentId)}>
                  <strong>{fmtDate(e.date, lang)} · {fmtTime(e.startMinutes, lang)}</strong><br />
                  <small>{e.clinicName} · {statusName(e.status, lang)}</small>
                </button>
              ))}
            </div>
          )}
          {!activeEncounter ? <p className="muted">{t.noNotes}</p> : (
            <div className="grid two chart-panels">
              <div className="stack">
                <div className="between">
                  <h3>{t.clinicalNote}</h3>
                  <span className={`badge ${activeNote?.status === 'Finalized' ? '' : 'warn'}`} role="status" aria-live="polite">
                    {activeNote?.status === 'Finalized' ? t.noteFinal : noteDirty ? t.noteUnsaved : activeNote ? t.noteSaved : t.noteNew}
                  </span>
                </div>
                <small>{fmtDate(activeEncounter.date, lang)} · {fmtTime(activeEncounter.startMinutes, lang)} · {activeEncounter.clinicName}</small>
                <label htmlFor="note-case">{t.careCases}</label>
                <select id="note-case" value={caseId ?? ''} disabled={!!activeNote}
                  onChange={(e) => setCaseId(e.target.value ? Number(e.target.value) : null)}>
                  <option value="">—</option>
                  {timeline.cases.filter((c) => c.status !== 'Closed' || c.caseId === activeNote?.careCaseId).map((c) => (
                    <option key={c.caseId} value={c.caseId}>{c.label}</option>
                  ))}
                </select>
                {activeNote && <small className="muted">{t.caseLockedHint}</small>}
                <label htmlFor="note-body">{t.clinicalNote}</label>
                {noteEditable && (
                  <div className="row wrap-row">
                    <button type="button" className="btn small outline" disabled={busy}
                      onClick={() => {
                        const tpl = lang === 'ar'
                          ? 'الشكوى الرئيسية:\n\nالنتائج:\n\nالخطة:\n'
                          : 'Chief complaint:\n\nFindings:\n\nPlan:\n';
                        setBody((prev) => (prev.trim() ? `${prev}\n\n${tpl}` : tpl));
                      }}>{t.noteTemplate}</button>
                    <small className="muted">{t.noteStructuredHint}</small>
                  </div>
                )}
                <textarea id="note-body" rows={10} maxLength={20000} value={body} dir="auto"
                  disabled={activeNote?.status === 'Finalized'} aria-describedby="note-hint"
                  onChange={(e) => setBody(e.target.value)} onKeyDown={(e) => {
                    if ((e.ctrlKey || e.metaKey) && e.key.toLowerCase() === 's') {
                      e.preventDefault();
                      if (!busy && noteEditable && body.trim()) void saveDraft();
                    }
                  }} />
                <p id="note-hint" className="muted">{t.noteEditorHint} {noteEditable && t.keyboardSaveHint}</p>
                {noteEditable ? (
                  <div className="row">
                    <button type="button" className="btn" disabled={busy || !body.trim() || appointmentId === null}
                      onClick={() => void saveDraft()}>{t.saveDraft}</button>
                    {activeNote && <button type="button" className="btn danger" disabled={busy || noteDirty || !body.trim()}
                      onClick={() => void finalizeNote()}>{t.finalizeNote}</button>}
                  </div>
                ) : (
                  <div className="row"><span className="badge">{t.noteFinal}</span></div>
                )}
              </div>
              <div className="stack">
                {activeNote && <div className="receipt stack tight">
                  <small>{t.noteByAuthor} #{activeNote.authorUserId}</small>
                  <small>{t.noteCreatedAt}: {timeLabel(activeNote.createdAtUtc)}</small>
                  <small>{t.noteUpdatedAt}: {timeLabel(activeNote.updatedAtUtc)}</small>
                  {activeNote.finalizedAtUtc && <small>{t.noteFinalizedAt}: {timeLabel(activeNote.finalizedAtUtc)}</small>}
                </div>}
                {activeNote?.status === 'Finalized' && <div className="stack tight">
                  <label htmlFor="addendum-body">{t.noteAddendum}</label>
                  <textarea id="addendum-body" rows={4} maxLength={20000} value={addendum} dir="auto"
                    onChange={(e) => setAddendum(e.target.value)} />
                  <p className="muted">{t.addendumHint}</p>
                  <div className="row">
                    <button type="button" className="btn small" disabled={busy || !addendum.trim()}
                      onClick={() => void addAddendum()}>{t.noteAddendum}</button>
                  </div>
                </div>}
                <h4>{t.addendumHistory}</h4>
                {!activeNote || activeNote.addenda.length === 0 ? <p className="muted">{t.addendaEmpty}</p>
                  : activeNote.addenda.map((a) => (
                    <div className="receipt stack tight" key={a.addendumId}>
                      <small>{timeLabel(a.createdAtUtc)} · {t.noteByAuthor} #{a.authorUserId}</small>
                      <p className="wrap-text">{a.body}</p>
                    </div>
                  ))}
              </div>
            </div>
          )}
          {activeEncounter && (
            <VisitWrapUpPanel t={t} lang={lang} doctorId={timeline.doctorId ?? overview?.doctorId ?? 0}
              clinicId={activeEncounter.clinicId} appointmentId={activeEncounter.appointmentId}
              cases={timeline.cases} followUps={timeline.followUps}
              noteExists={!!activeNote} noteEditable={noteEditable}
              noteStatus={activeNote?.status ?? null} noteBody={body} noteVersion={version}
              showToast={showToast}
              onDone={async () => {
                await loadOverview();
                if (patientId !== null) await reloadChart(patientId, appointmentId);
                setBriefToken((n) => n + 1);
              }} />
          )}
        </div>}

        {chartTab === 'cases' && <div role="tabpanel" className="stack">
          <div className="grid two chart-panels">
            <form className="stack" onSubmit={(e) => { e.preventDefault(); void createCase(); }}>
              <h3>{t.createCareCase}</h3>
              <p className="muted">{activeEncounter
                ? `${fmtDate(activeEncounter.date, lang)} · ${fmtTime(activeEncounter.startMinutes, lang)} · ${activeEncounter.clinicName}`
                : t.selectEncounter}</p>
              <label htmlFor="case-label">{t.caseLabel}</label>
              <input id="case-label" maxLength={120} value={caseLabel} dir="auto" onChange={(e) => setCaseLabel(e.target.value)} />
              <div className="row">
                <button type="submit" className="btn small" disabled={busy || !appointmentId || !caseLabel.trim()}>{t.createCareCase}</button>
              </div>
            </form>
            <div className="stack">
              <h3>{t.careCases}</h3>
              {timeline.cases.length === 0 ? <p className="muted">{t.noCases}</p> : timeline.cases.map((c) => (
                <div className="receipt stack tight" key={c.caseId}>
                  <div className="between wrap-row">
                    <div><strong className="wrap-text">{c.label}</strong><br />
                      <span className={`badge ${caseStatusBadge(c.status)}`}>{caseStatusLabel(c.status, t)}</span>{' '}
                      <span className={`badge ${casePriorityBadge(c.priority)}`}>{casePriorityLabel(c.priority, t)}</span><br />
                      <small>{t.noteUpdatedAt}: {timeLabel(c.updatedAtUtc)}</small></div>
                    <div className="row wrap-row">
                      <button type="button" className="btn small outline" disabled={busy}
                        onClick={() => { setSelectedCaseId(c.caseId); setWsView('cases'); }}>{t.caseOpenThread}</button>
                      {c.status !== 'Closed' && <button type="button" className="btn small light" disabled={busy}
                        onClick={() => void closeCase(c.caseId)}>{t.closeCase}</button>}
                    </div>
                  </div>
                  {c.status === 'Closed' && c.closedOutcome && <small className="muted wrap-text">{t.caseOutcome}: {c.closedOutcome}</small>}
                </div>
              ))}
            </div>
          </div>
        </div>}

        {chartTab === 'followups' && <div role="tabpanel" className="stack">
          <div className="grid two chart-panels">
            <div className="stack">
              <label htmlFor="follow-case">{t.careCases}</label>
              <select id="follow-case" value={followCaseId ?? ''}
                onChange={(e) => setFollowCaseId(e.target.value ? Number(e.target.value) : null)}>
                <option value="">—</option>
                {timeline.cases.filter((c) => c.status !== 'Closed').map((c) => (
                  <option key={c.caseId} value={c.caseId}>{c.label}</option>
                ))}
              </select>
              {appointmentId !== null && activeEncounter ? (
                <FollowUpComposer t={t} lang={lang} appointmentId={appointmentId} caseId={followCaseId}
                  doctorId={timeline.doctorId ?? overview?.doctorId ?? 0} clinicId={activeEncounter.clinicId}
                  showToast={showToast}
                  onCreated={async () => {
                    await loadOverview();
                    if (patientId !== null) await reloadChart(patientId, appointmentId);
                    setBriefToken((n) => n + 1);
                  }} />
              ) : <p className="muted">{t.selectEncounter}</p>}
            </div>
            <div className="stack">
              <h3>{t.openFollowUps}</h3>
              {timeline.followUps.length === 0 ? <p className="muted">{t.noFollowUps}</p>
                : timeline.followUps.map((f) => followUpCard(f))}
            </div>
          </div>
        </div>}
      </section>
    )}
    </>)}
  </div>;
}

function DoctorFollowUpSlotModal({ t, lang, slots, busy, onPick }: {
  t: Dict; lang: Lang; slots: FollowUpSlot[]; busy: boolean; onPick: (slot: FollowUpSlot) => void;
}) {
  const [selected, setSelected] = useState<FollowUpSlot | null>(null);
  return (
    <div className="stack">
      <p className="muted">{t.timezoneCairo}</p>
      <p className="muted">{t.followUpNotBookedUntilConfirm}</p>
      <SlotPicker t={t} lang={lang} slots={slots} selected={selected} onSelect={setSelected} />
      <div className="row">
        <button type="button" className="btn" disabled={busy || !selected}
          onClick={() => { if (selected) onPick(selected); }}>{t.followUpBookNow}</button>
      </div>
    </div>
  );
}

function AppointmentList({ ctx, list }: { ctx: Ctx; list: Appointment[] }) {
  const { t, lang } = ctx;
  const now = useNow(1000);
  if (list.length === 0) {
    return (
      <div className="card empty">
        <Icon name="calendar" size={42} />
        <h3>{t.noAppointments}</h3><p>{t.noAppointmentsHint}</p>
      </div>
    );
  }
  return (
    <div className="card table-wrap">
      <table>
        <thead><tr>
          <th>{t.queue}</th><th>{t.patientCol}</th><th>{t.doctorClinic}</th>
          <th>{t.dateTime}</th><th>{t.status}</th><th>{t.payment}</th><th>{t.actions}</th>
        </tr></thead>
        <tbody>
          {list.map((a) => (
            <tr key={a.id}>
              <td><div className="queue-num">{a.queueNumber ?? '—'}</div></td>
              <td><strong>{a.patientName}</strong><br />
                <small>{t.bookingNo} #{a.id}</small></td>
              <td>{a.doctorName}<br /><small>{a.clinicName}</small></td>
              <td>{fmtDate(a.date, lang)}<br />
                <strong>{fmtTime(a.startMinutes, lang)}</strong></td>
              <td><span className={`badge ${a.status}`}>{statusName(a.status, lang)}</span></td>
              <td>{money(a.price, t)}<br />
                {a.paid ? (
                  <span className="badge">{payMethodName(a.paymentMethod, t)} · {t.paid}</span>
                ) : a.paymentStatus === 'Refunded' ? (
                  <span className="badge refunded">{t.paymentRefunded}</span>
                ) : a.paymentStatus === 'Pending' && a.status === 'Pending' ? (
                  <span className="badge pay-pending">{t.paymentPending}</span>
                ) : (
                  <span className="badge unpaid">{t.unpaid}</span>
                )}
                {a.refundedAmount > 0 && (
                  <div className="refund-note">
                    {t.refundedAmountShort}: {money(a.refundedAmount, t)}
                  </div>
                )}
                {a.status === 'Pending' && a.paymentStatus === 'Pending' && a.holdExpiresAt && (
                  <div className="hold-timer">
                    <Icon name="clock" size={13} /> {t.pendingHoldHint}: {fmtCountdown(holdLeftMs(a, now))}
                  </div>
                )}
              </td>
              <td><div className="row"><AppointmentActions ctx={ctx} a={a} /></div></td>
            </tr>
          ))}
        </tbody>
      </table>
    </div>
  );
}

async function act(ctx: Ctx, fn: () => Promise<unknown>, okMsg?: string) {
  try {
    await fn();
    ctx.setModal(null);
    if (okMsg) ctx.showToast(okMsg);
    await ctx.refresh();
  } catch (e) {
    ctx.showToast(e instanceof Error ? e.message : 'Error');
  }
}

function AppointmentActions({ ctx, a }: { ctx: Ctx; a: Appointment }) {
  const { t, role } = ctx;
  const today = todayStr();
  const buttons: React.ReactNode[] = [];
  const transition = (label: string, status: string, style = '') => (
    <button key={status + label} className={`btn small ${style}`}
      onClick={() => {
        if (status === 'Cancelled' && !window.confirm(t.confirmCancel)) return;
        void act(ctx, () => post(`/api/appointments/${a.id}/status`, { status }));
      }}>{label}</button>
  );

  if (role === 'Patient') {
    if (a.status === 'Pending' && a.paymentStatus === 'Pending') {
      if (ctx.onlinePaymentsEnabled) {
        buttons.push(
          <button key="pay-online" className="btn small"
            onClick={() => openPayOnline(ctx, a)}>{t.payNow}</button>);
      }
      buttons.push(transition(t.cancel, 'Cancelled', 'danger'));
    }
    if (a.status === 'Confirmed' && !a.hasCapturedFunds) {
      buttons.push(transition(t.cancel, 'Cancelled', 'danger'));
      const doctor = ctx.doctors.find((d) => d.doctorId === a.doctorId && d.clinicId === a.clinicId);
      if (doctor) {
        buttons.push(
          <button key="reschedule" className="btn small outline"
            onClick={() => openBooking(ctx, doctor, a)}>{t.reschedule}</button>);
      }
    }
    if (a.date === today && ['CheckedIn', 'InConsultation'].includes(a.status)) {
      buttons.push(
        <button key="track-turn" className="btn small"
          onClick={() => ctx.go('queue')}>{t.trackTurn}</button>);
    }
    if (a.status === 'Completed' && !a.rating) {
      buttons.push(
        <button key="review" className="btn small"
          onClick={() => openReview(ctx, a)}>{t.review}</button>);
    }
    if (a.rating) buttons.push(<span key="rating" className="rating">★ {a.rating}</span>);
  }
  if (role === 'Receptionist') {
    if (a.status === 'Pending') {
      buttons.push(
        <button key="cash" className="btn light small"
          onClick={() => openCash(ctx, a)}>{t.collectCash}</button>);
      buttons.push(transition(t.cancel, 'Cancelled', 'danger'));
    }
    if (a.status === 'Confirmed') {
      if (a.date === today) buttons.push(transition(t.checkIn, 'CheckedIn'));
       if (!a.hasCapturedFunds) buttons.push(transition(t.cancel, 'Cancelled', 'danger'));
       if (a.date < today && !a.hasCapturedFunds) buttons.push(transition(t.noShow, 'NoShow', 'outline'));
    }
    if (a.financial.outstandingBalanceMinor > 0 && ['Confirmed', 'CheckedIn', 'InConsultation', 'Completed'].includes(a.status)) {
      buttons.push(
        <button key="cash" className="btn light small"
          onClick={() => openCash(ctx, a)}>{t.collectCash}</button>);
    }
  }
  if (role === 'Doctor' && a.date === today) {
    if (a.status === 'CheckedIn') buttons.push(transition(t.startVisit, 'InConsultation'));
    if (a.status === 'InConsultation') buttons.push(transition(t.complete, 'Completed'));
  }
  if (buttons.length === 0) {
    buttons.push(
      <button key="details" className="btn small outline"
        onClick={() => openDetails(ctx, a)}>{t.details}</button>);
  }
  return <>{buttons}</>;
}

function openDetails(ctx: Ctx, a: Appointment) {
  const { t, lang } = ctx;
  ctx.setModal({
    title: t.appointmentDetails,
    body: (
      <div className="stack">
        <div className="receipt">
          <h2>{t.bookingNo} #{a.id}</h2>
          <p>{t.queueNumber}: {a.queueNumber}</p>
        </div>
        <div><strong>{t.patientCol}</strong><p>{a.patientName}</p></div>
        <div><strong>{t.doctor}</strong><p>{a.doctorName}</p><small>{a.clinicName}</small></div>
        <div><strong>{t.dateTime}</strong>
          <p>{fmtDate(a.date, lang)} · {fmtTime(a.startMinutes, lang)} · {a.durationMinutes} {t.minutes}</p></div>
        <div className="between">
          <span className={`badge ${a.status}`}>{statusName(a.status, lang)}</span>
          <strong>{money(a.price, t)}</strong>
        </div>
        {a.paymentStatus && (
          <div className="between">
            <span>{t.paymentStatus}</span>
            <span>
              {paymentStatusName(a.paymentStatus, lang)}
              {a.paymentMethod ? ` · ${payMethodName(a.paymentMethod, t)}` : ''}
            </span>
          </div>
        )}
        {a.financial && a.financial.collectionModel === 'BookingDeposit' && (
          <>
            <div className="between"><span>{t.fee}</span><span>{minorMoney(a.financial.consultationAmountMinor, t)}</span></div>
            <div className="between"><span>{t.amount}</span><span>{minorMoney(a.financial.netCapturedMinor, t)}</span></div>
            {a.financial.outstandingBalanceMinor > 0 && (
              <div className="between"><span>{t.balanceDue}</span><strong>{minorMoney(a.financial.outstandingBalanceMinor, t)}</strong></div>
            )}
          </>
        )}
        {a.refundedAmount > 0 && (
          <div className="between">
            <span>{t.refundedAmountShort}</span><span>{money(a.refundedAmount, t)}</span>
          </div>
        )}
        {a.holdExpiresAt && a.status === 'Pending' && (
          <div className="between">
            <span>{t.pendingHoldHint}</span>
            <HoldCountdown a={a} />
          </div>
        )}
      </div>
    ),
  });
}

function HoldCountdown({ a }: { a: Appointment }) {
  const now = useNow(1000);
  return <strong>{fmtCountdown(holdLeftMs(a, now))}</strong>;
}

function openCash(ctx: Ctx, a: Appointment) {
  const { t } = ctx;
  ctx.setModal({
    title: t.cashConfirm,
    body: (
      <div className="stack">
        <div className="receipt">
          <small>{t.amountReceived}</small>
           <h1>{minorMoney(a.financial.outstandingBalanceMinor, t)}</h1>
        </div>
        <p>{t.patientCol}: {a.patientName}</p>
        <p className="muted">{t.cashNote}</p>
        <button className="btn"
          onClick={() => void act(ctx, () => post(`/api/appointments/${a.id}/pay`, {}), t.paid)}>
          {t.confirmReceipt}
        </button>
      </div>
    ),
  });
}

function openReview(ctx: Ctx, a: Appointment) {
  ctx.setModal({ title: ctx.t.rateVisit, body: <ReviewForm ctx={ctx} a={a} /> });
}

function ReviewForm({ ctx, a }: { ctx: Ctx; a: Appointment }) {
  const { t } = ctx;
  const [rating, setRating] = useState(5);
  const [comment, setComment] = useState('');
  return (
    <form onSubmit={(e) => {
      e.preventDefault();
      void act(ctx, () => post(`/api/appointments/${a.id}/review`, { rating, comment }),
        t.thanksReview);
    }}>
      <div>
        <label>{t.rating}</label>
        <select value={rating} onChange={(e) => setRating(Number(e.target.value))}>
          {[5, 4, 3, 2, 1].map((n) => (
            <option key={n} value={n}>{'★'.repeat(n)} · {n}/5</option>
          ))}
        </select>
      </div>
      <div>
        <label>{t.comment}</label>
        <textarea maxLength={1000} rows={4} value={comment}
          onChange={(e) => setComment(e.target.value)}
          placeholder={t.commentPlaceholder} />
      </div>
      <button className="btn">{t.submitReview}</button>
    </form>
  );
}

function FamilyPage({ ctx }: { ctx: Ctx }) {
  const { t } = ctx;
  return (
    <>
      <div className="between">
        <h1>{t.family}</h1>
        <button className="btn" onClick={() => ctx.setModal({
          title: t.addChild, body: <FamilyForm ctx={ctx} />,
        })}><Icon name="plus" size={17} /> {t.addChild}</button>
      </div>
      <p className="muted">{t.familyHint}</p>
      <div className="grid">
        {ctx.patients.map((p) => (
          <div key={p.id} className="card stack">
            <div className="avatar big">{initials(p.fullName)}</div>
            <div>
              <h3>{p.fullName}</h3>
              <div className="muted">{relationshipLabel(p.relationshipType, t)}</div>
            </div>
            <button className="btn light" onClick={() => ctx.go('find')}>{t.bookAppointment}</button>
          </div>
        ))}
      </div>
    </>
  );
}

function FamilyForm({ ctx }: { ctx: Ctx }) {
  const { t } = ctx;
  const [fullName, setFullName] = useState('');
  const [relationshipType, setRelationshipType] = useState('Son');
  return (
    <form onSubmit={(e) => {
      e.preventDefault();
      void act(ctx, () => post('/api/patients/family', { fullName, relationshipType }), t.save);
    }}>
      <div><label>{t.fullName}</label>
        <input required value={fullName} onChange={(e) => setFullName(e.target.value)} /></div>
      <div><label>{t.relationship}</label>
        <select value={relationshipType} onChange={(e) => setRelationshipType(e.target.value)}>
          <option value="Son">{t.son}</option>
          <option value="Daughter">{t.daughter}</option>
        </select></div>
      <button className="btn">{t.save}</button>
    </form>
  );
}

function QueuePage({ ctx }: { ctx: Ctx }) {
  if (ctx.role === 'Patient') return <PatientQueueDashboard ctx={ctx} />;
  const { t } = ctx;
  const today = todayStr();
  const list = ctx.appointments
    .filter((a) => a.date === today && ['Confirmed', 'CheckedIn', 'InConsultation'].includes(a.status))
    .sort((x, y) => x.sessionId - y.sessionId || (x.queueNumber ?? 0) - (y.queueNumber ?? 0));
  const sessionIds = Array.from(new Set(list.map((a) => a.sessionId)));
  const [snapshots, setSnapshots] = useState<QueueSnapshot[]>([]);
  const [loading, setLoading] = useState(true);
  const [error, setError] = useState(false);
  const refreshSnapshots = useCallback(async () => {
    if (document.visibilityState !== 'visible') return;
    try {
      const rows = await Promise.all(sessionIds.map((id) => api<QueueSnapshot>(`/api/queues/sessions/${id}`)));
      setSnapshots(rows);
      setError(false);
    } catch {
      setError(true);
    } finally {
      setLoading(false);
    }
  }, [sessionIds.join(',')]);
  useEffect(() => {
    void refreshSnapshots();
    const interval = window.setInterval(() => void refreshSnapshots(), 30000);
    const visible = () => { if (document.visibilityState === 'visible') void refreshSnapshots(); };
    document.addEventListener('visibilitychange', visible);
    return () => { window.clearInterval(interval); document.removeEventListener('visibilitychange', visible); };
  }, [refreshSnapshots]);
  useQueueRealtime({
    token: getToken(),
    sessionIds,
    onStaffUpdate: () => { void refreshSnapshots(); },
    onResync: refreshSnapshots,
  });
  const active = (snapshot: QueueSnapshot) => snapshot.entries.find((e) => e.status === 'InConsultation')
    ?? snapshot.entries.find((e) => e.status === 'Called');
  async function queueAction(path: string) {
    try { await post(path, {}); await refreshSnapshots(); }
    catch (e) { ctx.showToast(e instanceof Error ? e.message : 'Error'); }
  }
  return (
    <>
      <div className="between">
        <h1>{t.liveQueue}</h1>
        <button className="btn light" onClick={() => void refreshSnapshots()}>{t.refreshQueue}</button>
      </div>
      <div className="stats">
        <Stat title={t.waiting} value={String(snapshots.reduce((n, q) => n + q.entries.filter((e) => e.status === 'Waiting').length, 0))} icon="queue" />
        <Stat title={t.inConsultation} value={String(snapshots.reduce((n, q) => n + q.entries.filter((e) => e.status === 'InConsultation').length, 0))} icon="doctor" />
      </div>
      {loading && <p role="status">{t.loading}</p>}
      {error && <p className="muted" role="status">{t.refreshFallback}</p>}
      {!loading && snapshots.length === 0 && <div className="card empty"><h3>{t.noAppointments}</h3></div>}
      <div className="stack">
        {snapshots.map((snapshot) => {
          const sessionAppointments = list.filter((a) => a.sessionId === snapshot.doctorSessionId);
          const session = ctx.sessions.find((s) => s.sessionId === snapshot.doctorSessionId);
          const serving = active(snapshot);
          return <section className="card" key={snapshot.doctorSessionId} aria-label={`${t.liveQueue} ${snapshot.doctorSessionId}`}>
            <div className="between">
              <div><h2>{session?.doctorName ?? sessionAppointments[0]?.doctorName ?? t.doctor}</h2>
                <p className="muted">{session?.clinicName ?? sessionAppointments[0]?.clinicName ?? ''} · {t.queueStatus}: {queueStatusLabel(snapshot.status, t)}</p></div>
              <div className="row">
                {snapshot.status === 'NotStarted' && ctx.role !== 'Doctor' && <button className="btn light" onClick={() => void queueAction(`/api/queues/sessions/${snapshot.doctorSessionId}/open`)}>{t.openQueueState}</button>}
                {snapshot.status === 'Open' && <button className="btn light" onClick={() => void queueAction(`/api/queues/sessions/${snapshot.doctorSessionId}/pause`)}>{t.pauseQueueState}</button>}
                {snapshot.status === 'Paused' && <button className="btn light" onClick={() => void queueAction(`/api/queues/sessions/${snapshot.doctorSessionId}/resume`)}>{t.resumeQueueState}</button>}
                {snapshot.status === 'Open' && !serving && snapshot.entries.some((entry) => entry.status === 'Waiting') && <button className="btn" onClick={() => void queueAction(`/api/queues/sessions/${snapshot.doctorSessionId}/call-next`)}>{t.callNext}</button>}
                {serving?.status === 'Called' && ctx.role === 'Doctor' && <button className="btn" onClick={() => void queueAction(`/api/queues/entries/${serving.id}/start`)}>{t.startVisit}</button>}
                {serving?.status === 'InConsultation' && ctx.role === 'Doctor' && <button className="btn" onClick={() => void queueAction(`/api/queues/entries/${serving.id}/complete`)}>{t.complete}</button>}
              </div>
            </div>
            <DisplayControls ctx={ctx} sessionId={snapshot.doctorSessionId} />
            <div className="table-wrap"><table><thead><tr><th>{t.ticket}</th><th>{t.status}</th><th>{t.queue}</th><th>{t.waitEstimate}</th></tr></thead>
              <tbody>{snapshot.entries.filter((e) => ['Waiting', 'Called', 'InConsultation'].includes(e.status)).map((entry) => {
                const estimate = entry.waitEstimate;
                return <tr key={entry.id}><td><strong>#{entry.ticketNumber}</strong></td>
                  <td>{queueEntryLabel(entry.status, t)}</td><td>#{entry.appointmentId}</td>
                  <td>{estimate.expectedWaitMinutes == null ? queueEstimateFallback(estimate.queueStatus, t) : <>
                    {estimate.expectedWaitMinutes} {t.minutes}<small> · {t.waitRange}: {estimate.minWaitMinutes}–{estimate.maxWaitMinutes} {t.minutes}</small>
                    <small> · {t.confidence}: {confidenceLabel(estimate.confidence, t)}</small></>}</td></tr>;
              })}</tbody></table></div>
          </section>;
        })}
      </div>
      <p className="muted">{t.queueNote}</p>
    </>
  );
}

function displayDeviceStatusLabel(status: string, t: Dict): string {
  if (status === 'Pending') return t.displayPending;
  if (status === 'Active') return t.displayActive;
  if (status === 'Revoked') return t.displayRevokedStatus;
  if (status === 'Expired') return t.displayExpiredStatus;
  return status;
}

/** Round 6E staff controls: create a short-lived pairing code and revoke displays for one session. */
function DisplayControls({ ctx, sessionId }: { ctx: Ctx; sessionId: number }) {
  const { t, lang } = ctx;
  const [open, setOpen] = useState(false);
  const [roomLabel, setRoomLabel] = useState('');
  const [devices, setDevices] = useState<QueueDisplayDeviceRow[]>([]);
  const [loading, setLoading] = useState(false);
  const [working, setWorking] = useState(false);
  const [error, setError] = useState('');
  const [pairing, setPairing] = useState<DisplayPairingCreated | null>(null);
  const [rotatingDevice, setRotatingDevice] = useState<number | null>(null);

  const loadDevices = useCallback(async () => {
    try {
      const rows = await api<QueueDisplayDeviceRow[]>(`/api/queues/sessions/${sessionId}/displays`);
      setDevices(rows);
      setError('');
    } catch {
      setError(t.displayLoadFailed);
    } finally {
      setLoading(false);
    }
  }, [sessionId, t.displayLoadFailed]);

  useEffect(() => {
    if (!open) return;
    setLoading(true);
    void loadDevices();
  }, [open, loadDevices]);

  async function createPairing(event: React.FormEvent) {
    event.preventDefault();
    setError('');
    setWorking(true);
    try {
      const created = await post<DisplayPairingCreated>(`/api/queues/sessions/${sessionId}/display-pairing`, {
        label: t.displayDefaultLabel,
        roomLabel: roomLabel.trim() ? roomLabel.trim() : null,
      });
      setPairing(created);
      setRoomLabel('');
      await loadDevices();
    } catch {
      setError(t.displayPairFailed);
    } finally {
      setWorking(false);
    }
  }

  async function revoke(deviceId: number) {
    setError('');
    try {
      await post<QueueDisplayDeviceRow>(`/api/queues/sessions/${sessionId}/displays/${deviceId}/revoke`, {});
      await loadDevices();
      ctx.showToast(t.displayRevokedToast);
    } catch {
      setError(t.displayRevokeFailed);
    }
  }

  async function rotate(device: QueueDisplayDeviceRow) {
    setError('');
    setWorking(true);
    setRotatingDevice(device.id);
    try {
      // Issue the replacement first so a failed create never strands the current TV.
      const created = await post<DisplayPairingCreated>(`/api/queues/sessions/${sessionId}/display-pairing`, {
        label: device.label || t.displayDefaultLabel,
        roomLabel: roomLabel.trim() || null,
      });
      setPairing(created);
      await post<QueueDisplayDeviceRow>(`/api/queues/sessions/${sessionId}/displays/${device.id}/revoke`, {});
      await loadDevices();
      ctx.showToast(t.displayRotatedToast);
    } catch {
      setError(t.displayRotateFailed);
      await loadDevices();
    } finally {
      setWorking(false);
      setRotatingDevice(null);
    }
  }

  function fmtExpiry(value: string | null): string {
    if (!value) return '—';
    const d = new Date(value);
    if (Number.isNaN(d.getTime())) return '—';
    return d.toLocaleString(lang === 'ar' ? 'ar-EG' : 'en-GB', {
      day: 'numeric', month: 'short', hour: '2-digit', minute: '2-digit',
    });
  }

  return (
    <div className="display-controls">
      <button type="button" className="btn light small" aria-expanded={open}
        onClick={() => setOpen((v) => !v)}>{t.displayPairButton}</button>
      {open && (
        <div className="display-panel">
          <p className="muted">{t.displayStaffHint}</p>
          <form className="display-pair-form" onSubmit={(e) => void createPairing(e)}>
            <div>
              <label htmlFor={`display-room-${sessionId}`}>{t.displayRoomLabel}</label>
              <input id={`display-room-${sessionId}`} value={roomLabel} maxLength={40}
                placeholder={t.displayRoomPlaceholder}
                onChange={(e) => setRoomLabel(e.target.value)} />
            </div>
            <button type="submit" className="btn" disabled={working}>{t.displayGenerateCode}</button>
          </form>
          {pairing && (
            <div className="display-code-box" role="status">
              <strong>{t.displayPairingReady}</strong>
              <div className="display-code" dir="ltr">{pairing.code}</div>
              <p>{t.displayPairingExpires}: <span dir="ltr">{fmtExpiry(pairing.expiresAtUtc)}</span></p>
              <p className="muted">{t.displayPairingInstructions}</p>
            </div>
          )}
          {error && <p className="display-error" role="alert">{error}</p>}
          <h3>{t.displayDevices}</h3>
          {loading && <p className="muted" role="status">{t.loading}</p>}
          {!loading && devices.length === 0 && <p className="muted">{t.displayNoDevices}</p>}
          {devices.length > 0 && (
            <div className="display-device-list">
              {devices.map((device) => (
                <div className="display-device" key={device.id}>
                  <div className="display-device-meta">
                    <strong>{device.label || t.displayDefaultLabel}</strong>
                    <small>{displayDeviceStatusLabel(device.status, t)} · {t.displayPairingExpires}: <span dir="ltr">{fmtExpiry(device.expiresAtUtc)}</span></small>
                  </div>
                  {device.status !== 'Revoked' && (
                    <div className="display-device-actions">
                      <button type="button" className="btn light small" disabled={working}
                        onClick={() => void rotate(device)}>{rotatingDevice === device.id ? t.loading : t.displayRotate}</button>
                      <button type="button" className="btn danger small" disabled={working}
                        onClick={() => void revoke(device.id)}>{t.displayRevoke}</button>
                    </div>
                  )}
                </div>
              ))}
            </div>
          )}
        </div>
      )}
    </div>
  );
}

function PatientQueueDashboard({ ctx }: { ctx: Ctx }) {
  const { t } = ctx;
  const visits = ctx.appointments.filter((a) => a.date === todayStr() && ['CheckedIn', 'InConsultation'].includes(a.status));
  return <><h1>{t.trackTurn}</h1>{visits.length ? <div className="stack">{visits.map((a) => <PatientQueueCard key={a.id} ctx={ctx} appointment={a} />)}</div>
    : <div className="card empty"><Icon name="queue" size={42} /><h3>{t.noEstimate}</h3></div>}</>;
}

function PatientQueueCard({ ctx, appointment }: { ctx: Ctx; appointment: Appointment }) {
  const { t } = ctx;
  const [data, setData] = useState<(QueueWaitEstimate & { appointmentId: number; currentTicketNumber: number | null }) | null>(null);
  const [error, setError] = useState(false);
  const refresh = useCallback(async () => {
    if (document.visibilityState !== 'visible') return;
    try {
      const row = await api<{ waitEstimate: QueueWaitEstimate; currentTicketNumber: number | null; appointmentId: number }>(`/api/queues/appointments/${appointment.id}`);
      setData({ ...row.waitEstimate, appointmentId: row.appointmentId, currentTicketNumber: row.currentTicketNumber });
      setError(false);
      return row.waitEstimate.queueVersion;
    } catch { setError(true); }
  }, [appointment.id]);
  useEffect(() => {
    void refresh();
    const id = window.setInterval(() => void refresh(), 30000);
    const visible = () => { if (document.visibilityState === 'visible') void refresh(); };
    document.addEventListener('visibilitychange', visible);
    return () => { window.clearInterval(id); document.removeEventListener('visibilitychange', visible); };
  }, [refresh]);
  useQueueRealtime({ token: getToken(), appointmentId: appointment.id, onPatientUpdate: () => { void refresh(); }, onResync: refresh });
  return <section className="card" aria-live="polite">
    <div className="between"><div><h2>{appointment.doctorName}</h2><p className="muted">{appointment.clinicName} · {t.ticket} #{data?.ticketNumber ?? appointment.queueNumber ?? '—'}</p></div>
      <button type="button" className="btn light" onClick={() => void refresh()}>{t.refreshQueue}</button></div>
    {error && <p className="muted" role="status">{t.refreshFallback}</p>}
    {data && <div className="stats"><Stat title={t.queueStatus} value={queueStatusLabel(data.queueStatus, t)} icon="queue" />
      <Stat title={t.status} value={queueEntryLabel(data.entryStatus, t)} icon="doctor" />
      <Stat title={t.patientsAhead} value={String(data.patientsAhead)} icon="queue" />
      <Stat title={t.waitEstimate} value={data.expectedWaitMinutes == null ? queueEstimateFallback(data.queueStatus, t) : `${data.expectedWaitMinutes} ${t.minutes}`} icon="clock" />
    </div>}
    {data?.expectedWaitMinutes != null && <p>{t.waitRange}: {data.minWaitMinutes}–{data.maxWaitMinutes} {t.minutes} · {t.confidence}: {confidenceLabel(data.confidence, t)}</p>}
  </section>;
}

function queueStatusLabel(status: string, t: Dict): string {
  if (status === 'Paused') return t.queuePaused;
  if (status === 'Closed') return t.queueClosed;
  if (status === 'NotStarted') return t.queueNotOpen;
  return status === 'Open' ? t.open : status;
}

function queueEntryLabel(status: string, t: Dict): string {
  if (status === 'Waiting') return t.waiting;
  if (status === 'InConsultation') return t.inConsultation;
  if (status === 'Called') return t.called;
  return status;
}

function queueEstimateFallback(status: string, t: Dict): string {
  return status === 'Paused' ? t.queuePaused : status === 'Closed' ? t.queueClosed : t.noEstimate;
}

function confidenceLabel(confidence: string, t: Dict): string {
  if (confidence === 'high') return t.highConfidence;
  if (confidence === 'none') return t.noneConfidence;
  return t.lowConfidence;
}

function PaymentsPage({ ctx }: { ctx: Ctx }) {
  const { t, lang } = ctx;
  // Payments that actually settled (paid, partially refunded or fully refunded).
  const list = ctx.appointments.filter((a) =>
    a.paymentId && a.paymentStatus && !['Pending', 'Cancelled', 'Failed'].includes(a.paymentStatus));
  const revenue = list.reduce((n, a) => n + a.price - a.refundedAmount, 0);
  return (
    <>
      <h1>{t.payments}</h1>
      <div className="stats">
        <Stat title={t.totalCollected} value={money(revenue, t)} icon="money" />
        <Stat title={t.transactions} value={String(list.length)} icon="check" />
      </div>
      <div className="card table-wrap">
        {list.length === 0 ? (
          <div className="empty"><Icon name="money" size={42} /><h3>{t.noPayments}</h3></div>
        ) : (
          <table>
            <thead><tr>
              <th>{t.payment}</th><th>{t.patientCol}</th><th>{t.appointments}</th>
              <th>{t.method}</th><th>{t.amount}</th><th>{t.paymentStatus}</th>
            </tr></thead>
            <tbody>
              {list.map((a) => (
                <tr key={a.id}>
                  <td>#{a.paymentId}</td>
                  <td>{a.patientName}</td>
                  <td>#{a.id} · {fmtDate(a.date, lang)}</td>
                  <td><span className="badge">{payMethodName(a.paymentMethod, t)}</span></td>
                  <td><strong>{money(a.price, t)}</strong>
                    {a.refundedAmount > 0 && (
                      <div className="refund-note">{t.refundedAmountShort}: {money(a.refundedAmount, t)}</div>
                    )}
                  </td>
                  <td>
                    <span className={`badge pay-${(a.paymentStatus ?? '').toLowerCase()}`}>
                      {paymentStatusName(a.paymentStatus, lang)}
                    </span>
                  </td>
                </tr>
              ))}
            </tbody>
          </table>
        )}
      </div>
    </>
  );
}

function NotificationsPage({ ctx }: { ctx: Ctx }) {
  const { t, lang } = ctx;
  return (
    <>
      <div className="between">
        <h1>{t.notifications}</h1>
        <button className="btn light"
          onClick={() => void act(ctx, () => post('/api/notifications/read-all', {}), t.markAllRead)}>
          {t.markAllRead}
        </button>
      </div>
      <div className="card">
        {ctx.notifications.length === 0 ? (
          <div className="empty"><Icon name="bell" size={42} /><h3>{t.allCaughtUp}</h3></div>
        ) : ctx.notifications.map((n) => (
          <button key={n.id} className={`notification ${n.isRead ? '' : 'new'}`} type="button"
            onClick={() => {
              if (!n.isRead) void post(`/api/notifications/${n.id}/read`, {}).then(() => ctx.refresh());
            }}>
            <div className="row">
              <Icon name="bell" />
              <div>
                <strong>{n.title}</strong>
                <div>{n.body}</div>
                <small>{new Date(n.createdAt).toLocaleString(lang === 'ar' ? 'ar-EG' : 'en-GB')}</small>
              </div>
            </div>
          </button>
        ))}
      </div>
    </>
  );
}

function SessionsPage({ ctx }: { ctx: Ctx }) {
  const { t, lang, role } = ctx;
  const [syncing, setSyncing] = useState(false);
  async function sync() {
    setSyncing(true);
    try {
      const r = await post<{ added: number; removed: number; expiredHolds: number }>(
        '/api/admin/sessions/sync', {});
      ctx.showToast(`${t.syncDone} (+${r.added} / -${r.removed})`);
      await ctx.refresh();
    } catch (e) {
      ctx.showToast(e instanceof Error ? e.message : 'Error');
    } finally {
      setSyncing(false);
    }
  }
  return (
    <>
      <div className="between">
        <h1>{t.sessions}</h1>
        {role === 'PlatformAdmin' && (
          <div className="row">
            <button className="btn light" disabled={syncing} onClick={() => void sync()}>
              {t.syncSessions}
            </button>
            <button className="btn" onClick={() => ctx.setModal({
              title: t.addSession, body: <SessionForm ctx={ctx} />,
            })}><Icon name="plus" size={17} /> {t.addSession}</button>
          </div>
        )}
      </div>
      <div className="card table-wrap">
        <table>
          <thead><tr>
            <th>{t.doctor}</th><th>{t.clinic}</th><th>{t.sessionDate}</th>
            <th>{t.workingHours}</th><th>{t.capacity}</th>
          </tr></thead>
          <tbody>
            {ctx.sessions.map((s) => (
              <tr key={s.sessionId}>
                <td>{s.doctorName}</td>
                <td>{s.clinicName}</td>
                <td>{fmtDate(s.date, lang)}</td>
                <td>{fmtTime(s.startMinutes, lang)} – {fmtTime(s.endMinutes, lang)}</td>
                <td><span className="badge">{s.bookedCount} / {s.capacity ?? '∞'}</span></td>
              </tr>
            ))}
          </tbody>
        </table>
      </div>
    </>
  );
}

function SessionForm({ ctx }: { ctx: Ctx }) {
  const { t } = ctx;
  const [assignment, setAssignment] = useState(
    ctx.doctors.length ? `${ctx.doctors[0].doctorId},${ctx.doctors[0].clinicId}` : '');
  const [date, setDate] = useState(todayStr());
  const [startTime, setStartTime] = useState('09:00');
  const [endTime, setEndTime] = useState('13:00');
  return (
    <form onSubmit={(e) => {
      e.preventDefault();
      const [doctorID, clinicID] = assignment.split(',').map(Number);
      void act(ctx, () => post('/api/admin/sessions',
        { doctorID, clinicID, date, startTime, endTime }), t.save);
    }}>
      <div><label>{t.doctorAndClinic}</label>
        <select value={assignment} onChange={(e) => setAssignment(e.target.value)}>
          {ctx.doctors.map((d) => (
            <option key={`${d.doctorId}-${d.clinicId}`} value={`${d.doctorId},${d.clinicId}`}>
              {d.doctorName} — {d.clinicName}
            </option>
          ))}
        </select></div>
      <div><label>{t.sessionDate}</label>
        <input required type="date" value={date} onChange={(e) => setDate(e.target.value)} /></div>
      <div><label>{t.startTime}</label>
        <input required type="time" value={startTime} onChange={(e) => setStartTime(e.target.value)} /></div>
      <div><label>{t.endTime}</label>
        <input required type="time" value={endTime} onChange={(e) => setEndTime(e.target.value)} /></div>
      <button className="btn">{t.save}</button>
    </form>
  );
}

function useFetch<T>(path: string, ctx: Ctx) {
  const [data, setData] = useState<T | null>(null);
  const [version, setVersion] = useState(0);
  const toastRef = useRef(ctx.showToast);
  toastRef.current = ctx.showToast;
  useEffect(() => {
    let alive = true;
    api<T>(path)
      .then((r) => { if (alive) setData(r); })
      .catch((e) => { if (alive) toastRef.current(e instanceof Error ? e.message : 'Error'); });
    return () => { alive = false; };
  }, [path, version]);
  const reload = useCallback(() => setVersion((v) => v + 1), []);
  return { data, reload };
}

function AdminDoctors({ ctx }: { ctx: Ctx }) {
  const { t, lang } = ctx;
  const { data, reload } = useFetch<AdminDoctor[]>('/api/admin/doctors', ctx);
  async function toggle(d: AdminDoctor) {
    try {
      await post(`/api/admin/doctors/${d.doctorId}/active`, { isActive: !d.isActive });
      await reload();
      await ctx.refresh();
    } catch (e) {
      ctx.showToast(e instanceof Error ? e.message : 'Error');
    }
  }
  return (
    <>
      <div className="between">
        <h1>{t.doctors}</h1>
        <div className="row">
          <button className="btn outline" onClick={() => ctx.setModal({
            title: t.addSpecialization, body: <SpecializationForm ctx={ctx} />,
          })}>{t.addSpecialization}</button>
          <button className="btn" onClick={() => ctx.setModal({
            title: t.addDoctor, body: <DoctorForm ctx={ctx} onSaved={reload} />,
          })}><Icon name="plus" size={17} /> {t.addDoctor}</button>
        </div>
      </div>
      <div className="card table-wrap">
        {!data ? <div className="empty">{t.loading}</div> : (
          <table>
            <thead><tr>
              <th>{t.doctor}</th><th>{t.specialty}</th><th>{t.email}</th><th>{t.phone}</th>
              <th>{t.accountStatus}</th><th>{t.actions}</th>
            </tr></thead>
            <tbody>
              {data.map((d) => (
                <tr key={d.doctorId}>
                  <td><strong>{d.fullName}</strong>{d.subtitle && <><br /><small>{d.subtitle}</small></>}</td>
                  <td>{specialtyName(d.specialty, lang)}</td>
                  <td dir="ltr" style={{ textAlign: 'start' }}>{d.email}</td>
                  <td dir="ltr" style={{ textAlign: 'start' }}>{d.phone}</td>
                  <td><span className={`badge ${d.isActive ? '' : 'inactive'}`}>
                    {d.isActive ? t.active : t.inactive}</span></td>
                  <td>
                    <button className={`btn small ${d.isActive ? 'danger' : 'light'}`}
                      onClick={() => void toggle(d)}>
                      {d.isActive ? t.deactivate : t.activate}
                    </button>
                  </td>
                </tr>
              ))}
            </tbody>
          </table>
        )}
      </div>
    </>
  );
}

function DoctorForm({ ctx, onSaved }: { ctx: Ctx; onSaved?: () => void }) {
  const { t, lang } = ctx;
  const [form, setForm] = useState({
    fullName: '', email: '', phone: '', password: '', subtitle: '',
    specializationID: ctx.specs[0]?.id ?? 0, clinicID: ctx.clinics[0]?.id ?? 0,
    price: 300, durationMinutes: 30,
  });
  const set = (k: string, num = false) =>
    (e: React.ChangeEvent<HTMLInputElement | HTMLSelectElement>) =>
      setForm({ ...form, [k]: num ? Number(e.target.value) : e.target.value });
  return (
    <form onSubmit={(e) => {
      e.preventDefault();
      void act(ctx, () => post('/api/admin/doctors',
        { ...form, password: form.password || undefined }), t.save).then(onSaved);
    }}>
      <div><label>{t.fullName}</label>
        <input required value={form.fullName} onChange={set('fullName')} /></div>
      <div><label>{t.email}</label>
        <input required type="email" value={form.email} onChange={set('email')} dir="ltr" /></div>
      <div><label>{t.phone}</label>
        <input required type="tel" value={form.phone} onChange={set('phone')} /></div>
      <div><label>{t.doctorPasswordHint}</label>
        <input type="password" value={form.password} onChange={set('password')} /></div>
      <div><label>{t.subtitle}</label>
        <input value={form.subtitle} onChange={set('subtitle')} /></div>
      <div><label>{t.specialty}</label>
        <select value={form.specializationID} onChange={set('specializationID', true)}>
          {ctx.specs.map((s) => (
            <option key={s.id} value={s.id}>{specialtyName(s.name, lang)}</option>
          ))}
        </select></div>
      <div><label>{t.clinic}</label>
        <select value={form.clinicID} onChange={set('clinicID', true)}>
          {ctx.clinics.map((c) => <option key={c.id} value={c.id}>{c.name}</option>)}
        </select></div>
      <div><label>{t.price}</label>
        <input required type="number" min={0} value={form.price} onChange={set('price', true)} /></div>
      <div><label>{t.duration}</label>
        <input required type="number" min={5} max={240} value={form.durationMinutes}
          onChange={set('durationMinutes', true)} /></div>
      <button className="btn">{t.save}</button>
    </form>
  );
}

function SpecializationForm({ ctx }: { ctx: Ctx }) {
  const { t } = ctx;
  const [name, setName] = useState('');
  return (
    <form onSubmit={(e) => {
      e.preventDefault();
      void act(ctx, () => post('/api/admin/specializations', { name }), t.save);
    }}>
      <div><label>{t.specializationName}</label>
        <input required value={name} onChange={(e) => setName(e.target.value)} dir="ltr" /></div>
      <button className="btn">{t.save}</button>
    </form>
  );
}

function AdminClinics({ ctx }: { ctx: Ctx }) {
  const { t } = ctx;
  return (
    <>
      <div className="between">
        <h1>{t.clinics}</h1>
        <button className="btn" onClick={() => ctx.setModal({
          title: t.addClinic, body: <ClinicForm ctx={ctx} />,
        })}><Icon name="plus" size={17} /> {t.addClinic}</button>
      </div>
      <div className="grid">
        {ctx.clinics.map((c) => (
          <div key={c.id} className="card stack">
            <div className="stat-icon"><Icon name="clinic" size={21} /></div>
            <div>
              <h3>{c.name}</h3>
              <p className="muted">{c.address}</p>
            </div>
            <div className="divider" />
            <strong>{ctx.doctors.filter((d) => d.clinicId === c.id).length} {t.assignedDoctors}</strong>
            <button className="btn secondary" onClick={() => ctx.setModal({
              title: `${t.paymentPolicy} · ${c.name}`, body: <PaymentPolicyForm ctx={ctx} clinicId={c.id} />,
            })}>{t.paymentPolicy}</button>
          </div>
        ))}
      </div>
    </>
  );
}

function PaymentPolicyForm({ ctx, clinicId }: { ctx: Ctx; clinicId: number }) {
  const { t } = ctx;
  const { data, reload } = useFetch<{ version: number; fixedDepositMinor: number; isActive: boolean }[]>(
    `/api/admin/clinics/${clinicId}/payment-policy`, ctx);
  const [deposit, setDeposit] = useState('50');
  const [cash, setCash] = useState(true);
  const [online, setOnline] = useState(false);
  const [busy, setBusy] = useState(false);
  return <form onSubmit={async (e) => {
    e.preventDefault();
    setBusy(true);
    try {
      await post(`/api/admin/clinics/${clinicId}/payment-policy`, {
        collectionModel: 'BookingDeposit', depositCalculationType: 'FixedAmount',
        fixedDepositMinor: Math.round(Number(deposit) * 100), currency: 'EGP',
        cashBookingEnabled: cash, onlineBookingEnabled: online && ctx.onlinePaymentsEnabled,
      });
      reload();
      ctx.showToast(t.save);
      await ctx.refresh();
    } catch (error) { ctx.showToast(error instanceof Error ? error.message : 'Error'); }
    finally { setBusy(false); }
  }}>
    <p>{t.fixedDepositOnly}</p>
    <p>{t.policyHistory}: {data?.map(p => `v${p.version}: ${money(p.fixedDepositMinor / 100, t)}${p.isActive ? ' ✓' : ''}`).join(' · ') ?? t.loading}</p>
    <label htmlFor="policy-deposit">{t.payOnlineNow} (EGP)</label>
    <input id="policy-deposit" required type="number" min="0.01" step="0.01" value={deposit}
      onChange={e => setDeposit(e.target.value)} />
    <label><input type="checkbox" checked={cash} onChange={e => setCash(e.target.checked)} /> {t.payAtClinic}</label>
    <label><input type="checkbox" checked={online && ctx.onlinePaymentsEnabled} disabled={!ctx.onlinePaymentsEnabled}
      onChange={e => setOnline(e.target.checked)} /> {t.payOnlineOption}</label>
    {!ctx.onlinePaymentsEnabled && <p className="muted">{t.cashOnlyPilot}</p>}
    <button className="btn" disabled={busy || (!cash && !(online && ctx.onlinePaymentsEnabled))}>{t.save}</button>
  </form>;
}

function ClinicForm({ ctx }: { ctx: Ctx }) {
  const { t } = ctx;
  const [form, setForm] = useState({ name: '', address: '', phone: '' });
  const set = (k: string) => (e: React.ChangeEvent<HTMLInputElement>) =>
    setForm({ ...form, [k]: e.target.value });
  return (
    <form onSubmit={(e) => {
      e.preventDefault();
      void act(ctx, () => post('/api/admin/clinics', form), t.save);
    }}>
      <div><label>{t.clinic}</label>
        <input required value={form.name} onChange={set('name')} /></div>
      <div><label>{t.address}</label>
        <input required value={form.address} onChange={set('address')} /></div>
      <div><label>{t.phone}</label>
        <input type="tel" value={form.phone} onChange={set('phone')} /></div>
      <button className="btn">{t.save}</button>
    </form>
  );
}

function ReportsPage({ ctx }: { ctx: Ctx }) {
  const { t, lang, reports } = ctx;
  if (!reports) return <p className="muted">{t.loading}</p>;
  const total = reports.totalAppointments;
  const completed = reports.byStatus.find((s) => s.status === 'Completed')?.count ?? 0;
  const cancelled = reports.byStatus.find((s) => s.status === 'Cancelled')?.count ?? 0;
  return (
    <>
      <h1>{t.reports}</h1>
      <div className="stats">
        <Stat title={t.totalBookings} value={String(total)} icon="calendar" />
        <Stat title={t.completed} value={String(completed)} icon="check" />
        <Stat title={t.cancellations} value={String(cancelled)} icon="queue" />
        <Stat title={t.revenue} value={money(reports.revenue, t)} icon="money" />
      </div>
      <div className="stats">
        <Stat title={t.grossCollected} value={money(reports.grossRevenue ?? 0, t)} icon="money" />
        <Stat title={t.refundedTotal} value={money(reports.refundedTotal ?? 0, t)} icon="queue" />
        <Stat title={t.pendingHolds} value={String(reports.pendingHolds ?? 0)} icon="clock" />
        <Stat title={t.paidCount} value={String(reports.paidCount ?? 0)} icon="check" />
      </div>
      <div className="stats">
        <Stat title={t.payOnlineNow} value={money(reports.onlineDeposits ?? 0, t)} icon="money" />
        <Stat title={t.cashCollected} value={money(reports.cashCollected ?? 0, t)} icon="money" />
        <Stat title={t.balanceDue} value={money(reports.outstandingClinicBalances ?? 0, t)} icon="money" />
        <Stat title={t.pendingRefundReservations} value={money(reports.pendingRefundReservations ?? 0, t)} icon="clock" />
        <Stat title={t.reconciliationExceptions} value={String(reports.reconciliationExceptions ?? 0)} icon="queue" />
      </div>
      <div className="card">
        <h2>{t.statusDistribution}</h2>
        <div className="stack" style={{ marginTop: 16 }}>
          {reports.byStatus.map(({ status, count }) => {
            const pct = total ? Math.round((count / total) * 100) : 0;
            return (
              <div key={status}>
                <div className="between">
                  <strong>{statusName(status, lang)}</strong>
                  <small>{count} · {pct}%</small>
                </div>
                <div className="bar-track">
                  <div className="bar-fill" style={{ width: `${pct}%` }} />
                </div>
              </div>
            );
          })}
        </div>
      </div>
      <div className="card table-wrap">
        <h2>{t.clinicPerformance}</h2>
        <table>
          <thead><tr>
            <th>{t.clinic}</th><th>{t.appointments}</th>
            <th>{t.completed}</th><th>{t.revenue}</th>
          </tr></thead>
          <tbody>
            {reports.byClinic.map((c) => (
              <tr key={c.clinicId}>
                <td>{c.clinicName}</td>
                <td>{c.appointments}</td>
                <td>{c.completed}</td>
                <td>{money(c.revenue, t)}</td>
              </tr>
            ))}
          </tbody>
        </table>
      </div>
    </>
  );
}

// =====================================================================
// V2.1: admin management pages, schedules/exceptions, payments & refunds
// =====================================================================

function fmtDateTime(iso: string | null, lang: Lang): string {
  if (!iso) return '—';
  return new Date(iso).toLocaleString(lang === 'ar' ? 'ar-EG' : 'en-GB', {
    day: 'numeric', month: 'short', year: 'numeric', hour: '2-digit', minute: '2-digit',
  });
}

function AdminAssignmentsPage({ ctx }: { ctx: Ctx }) {
  const { t, lang } = ctx;
  const { data, reload } = useFetch<AssignmentRow[]>('/api/admin/assignments', ctx);
  async function toggle(row: AssignmentRow) {
    try {
      await post(`/api/admin/assignments/${row.doctorId}/${row.clinicId}/active`, { isActive: !row.isActive });
      await reload();
      await ctx.refresh();
    } catch (e) {
      ctx.showToast(e instanceof Error ? e.message : 'Error');
    }
  }
  return (
    <>
      <div className="between">
        <h1>{t.assignments}</h1>
        <button className="btn" onClick={() => ctx.setModal({
          title: t.addAssignment, body: <AssignmentForm ctx={ctx} onSaved={reload} />,
        })}><Icon name="plus" size={17} /> {t.addAssignment}</button>
      </div>
      <div className="card table-wrap">
        {!data ? <div className="empty">{t.loading}</div> : data.length === 0 ? (
          <div className="empty"><h3>{t.noAssignments}</h3></div>
        ) : (
          <table>
            <thead><tr>
              <th>{t.doctor}</th><th>{t.clinic}</th><th>{t.fee}</th><th>{t.duration}</th>
              <th>{t.maxPerDay}</th><th>{t.accountStatus}</th><th>{t.actions}</th>
            </tr></thead>
            <tbody>
              {data.map((a) => {
                const active = a.isActive && a.doctorActive && a.clinicActive;
                return (
                  <tr key={`${a.doctorId}-${a.clinicId}`}>
                    <td><strong>{a.doctorName}</strong></td>
                    <td>{a.clinicName}</td>
                    <td>{money(a.price, t)}</td>
                    <td>{a.durationMinutes} {t.minutes}</td>
                    <td>{a.maxPatientsPerDay ?? '—'}</td>
                    <td><span className={`badge ${active ? '' : 'inactive'}`}>
                      {active ? t.active : t.inactive}</span></td>
                    <td>
                      <button className={`btn small ${a.isActive ? 'danger' : 'light'}`}
                        onClick={() => void toggle(a)}>
                        {a.isActive ? t.deactivate : t.activate}
                      </button>
                    </td>
                  </tr>
                );
              })}
            </tbody>
          </table>
        )}
      </div>
    </>
  );
}

function AssignmentForm({ ctx, onSaved }: { ctx: Ctx; onSaved: () => void }) {
  const { t, lang } = ctx;
  const { data: docs } = useFetch<AdminDoctor[]>('/api/admin/doctors', ctx);
  const [doctorId, setDoctorId] = useState('');
  const [clinicId, setClinicId] = useState(ctx.clinics[0]?.id ? String(ctx.clinics[0].id) : '');
  const [price, setPrice] = useState('300');
  const [durationMinutes, setDurationMinutes] = useState('30');
  const [busy, setBusy] = useState(false);

  async function submit(e: React.FormEvent) {
    e.preventDefault();
    if (!doctorId || !clinicId) { ctx.showToast(t.doctorAndClinic); return; }
    setBusy(true);
    try {
      await post('/api/admin/assignments', {
        doctorID: Number(doctorId), clinicID: Number(clinicId),
        price: Number(price), durationMinutes: Number(durationMinutes),
      });
      ctx.setModal(null);
      ctx.showToast(t.save);
      onSaved();
      await ctx.refresh();
    } catch (err) {
      ctx.showToast(err instanceof Error ? err.message : 'Error');
    } finally {
      setBusy(false);
    }
  }
  return (
    <form onSubmit={submit}>
      <div><label>{t.doctor}</label>
        <select required value={doctorId} onChange={(e) => setDoctorId(e.target.value)}>
          <option value="" disabled>{t.chooseDoctor}</option>
          {(docs ?? []).map((d) => (
            <option key={d.doctorId} value={d.doctorId}>
              {d.fullName} · {specialtyName(d.specialty, lang)}
            </option>
          ))}
        </select></div>
      <div><label>{t.clinic}</label>
        <select required value={clinicId} onChange={(e) => setClinicId(e.target.value)}>
          {ctx.clinics.map((c) => <option key={c.id} value={c.id}>{c.name}</option>)}
        </select></div>
      <div><label>{t.price}</label>
        <input required type="number" min={0} step="0.01" value={price} onChange={(e) => setPrice(e.target.value)} /></div>
      <div><label>{t.duration}</label>
        <input required type="number" min={5} max={240} value={durationMinutes}
          onChange={(e) => setDurationMinutes(e.target.value)} /></div>
      <button className="btn" disabled={busy}>{t.save}</button>
    </form>
  );
}

function AdminReceptionistsPage({ ctx }: { ctx: Ctx }) {
  const { t, lang } = ctx;
  const { data, reload } = useFetch<ReceptionistRow[]>('/api/admin/receptionists', ctx);
  async function toggle(r: ReceptionistRow) {
    try {
      await post(`/api/admin/receptionists/${r.id}/active`, { isActive: !r.isActive });
      await reload();
    } catch (e) {
      ctx.showToast(e instanceof Error ? e.message : 'Error');
    }
  }
  return (
    <>
      <div className="between">
        <h1>{t.receptionists}</h1>
        <button className="btn" onClick={() => ctx.setModal({
          title: t.addReceptionist, body: <ReceptionistForm ctx={ctx} onSaved={reload} />,
        })}><Icon name="plus" size={17} /> {t.addReceptionist}</button>
      </div>
      <div className="card table-wrap">
        {!data ? <div className="empty">{t.loading}</div> : data.length === 0 ? (
          <div className="empty"><h3>{t.noReceptionists}</h3></div>
        ) : (
          <table>
            <thead><tr>
              <th>{t.fullName}</th><th>{t.email}</th><th>{t.phone}</th>
              <th>{t.assignedClinics}</th><th>{t.accountStatus}</th><th>{t.actions}</th>
            </tr></thead>
            <tbody>
              {data.map((r) => (
                <tr key={r.id}>
                  <td><strong>{r.fullName}</strong></td>
                  <td dir="ltr" style={{ textAlign: 'start' }}>{r.email}</td>
                  <td dir="ltr" style={{ textAlign: 'start' }}>{r.phone ?? '—'}</td>
                  <td>{r.clinics.map((c) => <span key={c.clinicId} className="badge outline-badge">{c.clinicName}</span>)}</td>
                  <td><span className={`badge ${r.isActive ? '' : 'inactive'}`}>
                    {r.isActive ? t.active : t.inactive}</span></td>
                  <td>
                    <button className={`btn small ${r.isActive ? 'danger' : 'light'}`}
                      onClick={() => void toggle(r)}>
                      {r.isActive ? t.deactivate : t.activate}
                    </button>
                  </td>
                </tr>
              ))}
            </tbody>
          </table>
        )}
      </div>
    </>
  );
}

function ReceptionistForm({ ctx, onSaved }: { ctx: Ctx; onSaved: () => void }) {
  const { t } = ctx;
  const [form, setForm] = useState({
    fullName: '', email: '', phone: '', password: '',
    clinicID: ctx.clinics[0]?.id ?? 0,
  });
  const [busy, setBusy] = useState(false);
  const set = (k: string, num = false) =>
    (e: React.ChangeEvent<HTMLInputElement | HTMLSelectElement>) =>
      setForm({ ...form, [k]: num ? Number(e.target.value) : e.target.value });
  async function submit(e: React.FormEvent) {
    e.preventDefault();
    setBusy(true);
    try {
      await post('/api/admin/receptionists', { ...form, password: form.password || undefined });
      ctx.setModal(null);
      ctx.showToast(t.save);
      onSaved();
    } catch (err) {
      ctx.showToast(err instanceof Error ? err.message : 'Error');
    } finally {
      setBusy(false);
    }
  }
  return (
    <form onSubmit={submit}>
      <div><label>{t.fullName}</label>
        <input required minLength={2} maxLength={150} value={form.fullName} onChange={set('fullName')} /></div>
      <div><label>{t.email}</label>
        <input required type="email" value={form.email} onChange={set('email')} dir="ltr" style={{ textAlign: 'start' }} /></div>
      <div><label>{t.phone}</label>
        <input required type="tel" minLength={7} maxLength={20} value={form.phone} onChange={set('phone')} dir="ltr" style={{ textAlign: 'start' }} /></div>
      <div><label>{t.receptionistPasswordHint}</label>
        <input type="password" minLength={8} value={form.password} onChange={set('password')} dir="ltr" /></div>
      <div><label>{t.clinic}</label>
        <select value={form.clinicID} onChange={set('clinicID', true)}>
          {ctx.clinics.map((c) => <option key={c.id} value={c.id}>{c.name}</option>)}
        </select></div>
      <button className="btn" disabled={busy}>{t.save}</button>
    </form>
  );
}

function AdminUsersPage({ ctx }: { ctx: Ctx }) {
  const { t, lang } = ctx;
  const { data, reload } = useFetch<AdminUser[]>('/api/admin/users', ctx);
  const selfId = ctx.user?.id;
  async function toggle(u: AdminUser) {
    try {
      await post(`/api/admin/users/${u.id}/active`, { isActive: !u.isActive });
      await reload();
    } catch (e) {
      ctx.showToast(e instanceof Error ? e.message : 'Error');
    }
  }
  return (
    <>
      <h1>{t.users}</h1>
      <div className="card table-wrap">
        {!data ? <div className="empty">{t.loading}</div> : data.length === 0 ? (
          <div className="empty"><h3>{t.noUsers}</h3></div>
        ) : (
          <table>
            <thead><tr>
              <th>{t.fullName}</th><th>{t.email}</th><th>{t.phone}</th><th>{t.roles}</th>
              <th>{t.joinedAt}</th><th>{t.lastLogin}</th><th>{t.accountStatus}</th><th>{t.actions}</th>
            </tr></thead>
            <tbody>
              {data.map((u) => (
                <tr key={u.id}>
                  <td><strong>{u.fullName}</strong>{u.id === selfId && <><br /><small>{t.profile}</small></>}</td>
                  <td dir="ltr" style={{ textAlign: 'start' }}>{u.email}</td>
                  <td dir="ltr" style={{ textAlign: 'start' }}>{u.phone ?? '—'}</td>
                  <td>{u.roles.map((r) => (
                    <span key={r} className="badge outline-badge" style={{ marginInlineEnd: 4 }}>{roleName(r, t)}</span>
                  ))}</td>
                  <td><small>{fmtDateTime(u.createdAt, lang)}</small></td>
                  <td><small>{fmtDateTime(u.lastLoginAt, lang)}</small></td>
                  <td><span className={`badge ${u.isActive ? '' : 'inactive'}`}>
                    {u.isActive ? t.active : t.inactive}</span></td>
                  <td>
                    <button className={`btn small ${u.isActive ? 'danger' : 'light'}`}
                      disabled={u.id === selfId}
                      onClick={() => void toggle(u)}>
                      {u.isActive ? t.deactivate : t.activate}
                    </button>
                  </td>
                </tr>
              ))}
            </tbody>
          </table>
        )}
      </div>
    </>
  );
}

function AdminReviewsPage({ ctx }: { ctx: Ctx }) {
  const { t, lang } = ctx;
  const { data, reload } = useFetch<ReviewRow[]>('/api/admin/reviews', ctx);
  async function toggle(r: ReviewRow) {
    try {
      await post(`/api/admin/reviews/${r.reviewId}/visibility`, { isVisible: !r.isVisible });
      await reload();
    } catch (e) {
      ctx.showToast(e instanceof Error ? e.message : 'Error');
    }
  }
  return (
    <>
      <h1>{t.reviewsMod}</h1>
      <div className="card table-wrap">
        {!data ? <div className="empty">{t.loading}</div> : data.length === 0 ? (
          <div className="empty"><h3>{t.noReviewsAdmin}</h3></div>
        ) : (
          <table>
            <thead><tr>
              <th>{t.patientCol}</th><th>{t.doctorClinic}</th><th>{t.dateTime}</th>
              <th>{t.rating}</th><th>{t.comment}</th><th>{t.reviewVisible}</th><th>{t.actions}</th>
            </tr></thead>
            <tbody>
              {data.map((r) => (
                <tr key={r.reviewId}>
                  <td><strong>{r.patientName}</strong><br /><small>#{r.appointmentId}</small></td>
                  <td>{r.doctorName}<br /><small>{r.clinicName}</small></td>
                  <td>{fmtDate(r.date, lang)}</td>
                  <td><span className="rating">★ {r.rating}/5</span></td>
                  <td style={{ whiteSpace: 'normal', minWidth: 220, maxWidth: 380 }}>{r.comment || '—'}</td>
                  <td><span className={`badge ${r.isVisible ? '' : 'inactive'}`}>
                    {r.isVisible ? t.reviewVisible : t.reviewHidden}</span></td>
                  <td>
                    <button className={`btn small ${r.isVisible ? 'danger' : 'light'}`}
                      onClick={() => void toggle(r)}>
                      {r.isVisible ? t.hideReview : t.showReview}
                    </button>
                  </td>
                </tr>
              ))}
            </tbody>
          </table>
        )}
      </div>
    </>
  );
}

function AdminInboxPage({ ctx }: { ctx: Ctx }) {
  const { t, lang } = ctx;
  const { data, reload } = useFetch<ContactMessageRow[]>('/api/admin/contact-messages', ctx);
  async function markRead(m: ContactMessageRow) {
    try {
      await post(`/api/admin/contact-messages/${m.id}/read`, {});
      await reload();
    } catch (e) {
      ctx.showToast(e instanceof Error ? e.message : 'Error');
    }
  }
  const rows = data ?? [];
  const unread = rows.filter((m) => !m.isRead).length;
  return (
    <>
      <div className="between">
        <h1>{t.inbox}</h1>
        <span className="badge pay-pending">{t.unreadLabel}: {unread}</span>
      </div>
      {!data ? <div className="card empty">{t.loading}</div> : rows.length === 0 ? (
        <div className="card empty"><Icon name="bell" size={42} /><h3>{t.noMessages}</h3></div>
      ) : (
        <div className="stack">
          {rows.map((m) => (
            <article key={m.id} className={`card stack message-card ${m.isRead ? '' : 'unread'}`}>
              <div className="between">
                <div>
                  <strong>{m.subject}</strong>
                  <div className="row" style={{ gap: 8 }}>
                    <span>{m.fullName}</span>
                    <small dir="ltr">· {m.email}</small>
                    {m.phone && <small dir="ltr">· {m.phone}</small>}
                  </div>
                </div>
                <div className="row">
                  <small>{fmtDateTime(m.createdAt, lang)}</small>
                  {m.isRead ? <span className="badge inactive">{t.readLabel}</span> : (
                    <button className="btn small" onClick={() => void markRead(m)}>{t.markRead}</button>
                  )}
                </div>
              </div>
              <p style={{ whiteSpace: 'pre-wrap' }}>{m.message}</p>
            </article>
          ))}
        </div>
      )}
    </>
  );
}

function AdminSchedulesPage({ ctx }: { ctx: Ctx }) {
  const { t, lang } = ctx;
  const { data, reload } = useFetch<SchedulesResponse>('/api/schedules', ctx);
  const [syncing, setSyncing] = useState(false);
  const days = dayNames[lang];
  const schedules = (data?.schedules ?? []).filter((s) => s.isActive);
  const exceptions = data?.exceptions ?? [];

  async function removeSchedule(s: Schedule) {
    if (!window.confirm(`${t.confirmDelete} (${s.doctorName} — ${days[s.dayOfWeek]} ${s.startTime}-${s.endTime})`)) return;
    try {
      await del(`/api/admin/schedules/${s.scheduleId}`);
      ctx.showToast(t.save);
      await reload();
      await ctx.refresh();
    } catch (e) {
      ctx.showToast(e instanceof Error ? e.message : 'Error');
    }
  }
  async function removeException(ex: ScheduleException) {
    if (!window.confirm(t.confirmDelete)) return;
    try {
      await del(`/api/admin/schedule-exceptions/${ex.exceptionId}`);
      ctx.showToast(t.save);
      await reload();
      await ctx.refresh();
    } catch (e) {
      ctx.showToast(e instanceof Error ? e.message : 'Error');
    }
  }
  async function sync() {
    setSyncing(true);
    try {
      const r = await post<{ added: number; removed: number; expiredHolds: number }>('/api/admin/sessions/sync', {});
      ctx.showToast(`${t.syncDone} (+${r.added} / -${r.removed})`);
      await reload();
      await ctx.refresh();
    } catch (e) {
      ctx.showToast(e instanceof Error ? e.message : 'Error');
    } finally {
      setSyncing(false);
    }
  }
  function exceptionType(ex: ScheduleException): string {
    return ex.isAvailable ? t.exceptionExtra : ex.startTime ? t.exceptionBlock : t.exceptionDayOff;
  }
  return (
    <>
      <div className="between">
        <h1>{t.schedules}</h1>
        <div className="row">
          <button className="btn light" disabled={syncing} onClick={() => void sync()}>{t.syncSessions}</button>
          <button className="btn" onClick={() => ctx.setModal({
            title: t.addSchedule, body: <ScheduleForm ctx={ctx} onSaved={reload} />,
          })}><Icon name="plus" size={17} /> {t.addSchedule}</button>
        </div>
      </div>
      <p className="muted">{t.scheduleHint}</p>
      <div className="card table-wrap">
        {!data ? <div className="empty">{t.loading}</div> : schedules.length === 0 ? (
          <div className="empty"><h3>{t.noSchedules}</h3></div>
        ) : (
          <table>
            <thead><tr>
              <th>{t.doctor}</th><th>{t.clinic}</th><th>{t.dayOfWeek}</th><th>{t.workingHours}</th>
              <th>{t.slotDuration}</th><th>{t.maxPatients}</th><th>{t.actions}</th>
            </tr></thead>
            <tbody>
              {schedules.map((s) => (
                <tr key={s.scheduleId}>
                  <td><strong>{s.doctorName}</strong></td>
                  <td>{s.clinicName}</td>
                  <td>{days[s.dayOfWeek] ?? s.dayOfWeek}</td>
                  <td dir="ltr" style={{ textAlign: 'start' }}>{s.startTime} – {s.endTime}</td>
                  <td>{s.slotDurationMinutes} {t.minutes}</td>
                  <td>{s.maxPatients ?? '—'}</td>
                  <td>
                    <div className="row">
                      <button className="btn small outline" onClick={() => ctx.setModal({
                        title: t.editSchedule, body: <ScheduleForm ctx={ctx} initial={s} onSaved={reload} />,
                      })}>{t.edit}</button>
                      <button className="btn small danger" onClick={() => void removeSchedule(s)}>{t.delete}</button>
                    </div>
                  </td>
                </tr>
              ))}
            </tbody>
          </table>
        )}
      </div>

      <div className="between">
        <h2>{t.exceptions}</h2>
        <button className="btn outline" onClick={() => ctx.setModal({
          title: t.addException, body: <ExceptionForm ctx={ctx} onSaved={reload} />,
        })}><Icon name="plus" size={17} /> {t.addException}</button>
      </div>
      <div className="card table-wrap">
        {!data ? <div className="empty">{t.loading}</div> : exceptions.length === 0 ? (
          <div className="empty"><h3>{t.noExceptions}</h3></div>
        ) : (
          <table>
            <thead><tr>
              <th>{t.doctor}</th><th>{t.clinic}</th><th>{t.sessionDate}</th><th>{t.exceptionType}</th>
              <th>{t.workingHours}</th><th>{t.reason}</th><th>{t.actions}</th>
            </tr></thead>
            <tbody>
              {exceptions.map((ex) => (
                <tr key={ex.exceptionId}>
                  <td><strong>{ex.doctorName}</strong></td>
                  <td>{ex.clinicName}</td>
                  <td>{ex.date}</td>
                  <td><span className={`badge ${ex.isAvailable ? 'CheckedIn' : 'inactive'}`}>
                    {exceptionType(ex)}</span></td>
                  <td dir="ltr" style={{ textAlign: 'start' }}>
                    {ex.startTime && ex.endTime ? `${ex.startTime} – ${ex.endTime}` : '—'}
                  </td>
                  <td>{ex.reason || '—'}</td>
                  <td>
                    <button className="btn small danger" onClick={() => void removeException(ex)}>{t.delete}</button>
                  </td>
                </tr>
              ))}
            </tbody>
          </table>
        )}
      </div>
    </>
  );
}

function AssignmentSelectOptions(ctx: Ctx, current?: { doctorId: number; clinicId: number; doctorName: string; clinicName: string }) {
  const opts = ctx.doctors.map((d) => ({
    value: `${d.doctorId},${d.clinicId}`,
    label: `${d.doctorName} — ${d.clinicName}`,
  }));
  if (current) {
    const value = `${current.doctorId},${current.clinicId}`;
    if (!opts.some((o) => o.value === value)) {
      opts.unshift({ value, label: `${current.doctorName} — ${current.clinicName}` });
    }
  }
  return opts;
}

function ScheduleForm({ ctx, initial, onSaved }: { ctx: Ctx; initial?: Schedule; onSaved: () => void }) {
  const { t, lang } = ctx;
  const options = AssignmentSelectOptions(ctx, initial);
  const [assignment, setAssignment] = useState(
    initial ? `${initial.doctorId},${initial.clinicId}` : options[0]?.value ?? '');
  const [dayOfWeek, setDayOfWeek] = useState(String(initial?.dayOfWeek ?? 0));
  const [startTime, setStartTime] = useState(initial?.startTime ?? '09:00');
  const [endTime, setEndTime] = useState(initial?.endTime ?? '21:00');
  const [slotDurationMinutes, setSlotDurationMinutes] = useState(String(initial?.slotDurationMinutes ?? 30));
  const [maxPatients, setMaxPatients] = useState(initial?.maxPatients ? String(initial.maxPatients) : '');
  const [busy, setBusy] = useState(false);
  const days = dayNames[lang];

  async function submit(e: React.FormEvent) {
    e.preventDefault();
    if (!assignment) { ctx.showToast(t.doctorAndClinic); return; }
    const [doctorID, clinicID] = assignment.split(',').map(Number);
    const body = {
      doctorID, clinicID, dayOfWeek: Number(dayOfWeek), startTime, endTime,
      slotDurationMinutes: Number(slotDurationMinutes),
      maxPatients: maxPatients ? Number(maxPatients) : undefined,
      isActive: initial ? initial.isActive : true,
    };
    setBusy(true);
    try {
      if (initial) await put(`/api/admin/schedules/${initial.scheduleId}`, body);
      else await post('/api/admin/schedules', body);
      ctx.setModal(null);
      ctx.showToast(t.save);
      onSaved();
      await ctx.refresh();
    } catch (err) {
      ctx.showToast(err instanceof Error ? err.message : 'Error');
    } finally {
      setBusy(false);
    }
  }
  return (
    <form onSubmit={submit}>
      <div><label>{t.doctorAndClinic}</label>
        <select required value={assignment} onChange={(e) => setAssignment(e.target.value)}>
          {options.map((o) => <option key={o.value} value={o.value}>{o.label}</option>)}
        </select></div>
      <div><label>{t.dayOfWeek}</label>
        <select value={dayOfWeek} onChange={(e) => setDayOfWeek(e.target.value)}>
          {days.map((d, i) => <option key={i} value={i}>{d}</option>)}
        </select></div>
      <div className="grid two" style={{ gap: 12 }}>
        <div><label>{t.startTime}</label>
          <input required type="time" value={startTime} onChange={(e) => setStartTime(e.target.value)} /></div>
        <div><label>{t.endTime}</label>
          <input required type="time" value={endTime} onChange={(e) => setEndTime(e.target.value)} /></div>
      </div>
      <div className="grid two" style={{ gap: 12 }}>
        <div><label>{t.slotDuration}</label>
          <input required type="number" min={5} max={240} value={slotDurationMinutes}
            onChange={(e) => setSlotDurationMinutes(e.target.value)} /></div>
        <div><label>{t.maxPatients}</label>
          <input type="number" min={1} value={maxPatients} placeholder="—"
            onChange={(e) => setMaxPatients(e.target.value)} /></div>
      </div>
      <p className="muted">{t.scheduleHint}</p>
      <button className="btn" disabled={busy}>{t.save}</button>
    </form>
  );
}

function ExceptionForm({ ctx, onSaved }: { ctx: Ctx; onSaved: () => void }) {
  const { t } = ctx;
  const options = AssignmentSelectOptions(ctx);
  const [assignment, setAssignment] = useState(options[0]?.value ?? '');
  const [date, setDate] = useState(todayStr());
  const [type, setType] = useState<'off' | 'block' | 'extra'>('off');
  const [startTime, setStartTime] = useState('09:00');
  const [endTime, setEndTime] = useState('13:00');
  const [reason, setReason] = useState('');
  const [busy, setBusy] = useState(false);

  async function submit(e: React.FormEvent) {
    e.preventDefault();
    if (!assignment) { ctx.showToast(t.doctorAndClinic); return; }
    const [doctorID, clinicID] = assignment.split(',').map(Number);
    const body = {
      doctorID, clinicID, date,
      startTime: type === 'off' ? undefined : startTime,
      endTime: type === 'off' ? undefined : endTime,
      isAvailable: type === 'extra',
      reason: reason || undefined,
    };
    setBusy(true);
    try {
      await post('/api/admin/schedule-exceptions', body);
      ctx.setModal(null);
      ctx.showToast(t.save);
      onSaved();
      await ctx.refresh();
    } catch (err) {
      ctx.showToast(err instanceof Error ? err.message : 'Error');
    } finally {
      setBusy(false);
    }
  }
  return (
    <form onSubmit={submit}>
      <div><label>{t.doctorAndClinic}</label>
        <select required value={assignment} onChange={(e) => setAssignment(e.target.value)}>
          {options.map((o) => <option key={o.value} value={o.value}>{o.label}</option>)}
        </select></div>
      <div><label>{t.sessionDate}</label>
        <input required type="date" min={todayStr()} value={date} onChange={(e) => setDate(e.target.value)} /></div>
      <div><label>{t.exceptionType}</label>
        <select value={type} onChange={(e) => setType(e.target.value as 'off' | 'block' | 'extra')}>
          <option value="off">{t.exceptionDayOff}</option>
          <option value="block">{t.exceptionBlock}</option>
          <option value="extra">{t.exceptionExtra}</option>
        </select></div>
      {type !== 'off' && (
        <div className="grid two" style={{ gap: 12 }}>
          <div><label>{t.startTime}</label>
            <input required type="time" value={startTime} onChange={(e) => setStartTime(e.target.value)} /></div>
          <div><label>{t.endTime}</label>
            <input required type="time" value={endTime} onChange={(e) => setEndTime(e.target.value)} /></div>
        </div>
      )}
      <div><label>{t.reason}</label>
        <input maxLength={300} value={reason} onChange={(e) => setReason(e.target.value)}
          placeholder={t.reasonPlaceholder} /></div>
      <button className="btn" disabled={busy}>{t.save}</button>
    </form>
  );
}

function MySchedulePage({ ctx }: { ctx: Ctx }) {
  const { t, lang, role } = ctx;
  const { data } = useFetch<SchedulesResponse>('/api/schedules', ctx);
  const days = dayNames[lang];
  const schedules = (data?.schedules ?? []).filter((s) => s.isActive);
  const exceptions = data?.exceptions ?? [];
  return (
    <>
      <div className="between">
        <h1>{role === 'Doctor' ? t.mySchedule : t.schedules}</h1>
        <button className="btn light" onClick={() => void ctx.refresh()}>{t.refreshQueue}</button>
      </div>

      <h2>{t.schedules}</h2>
      <div className="card table-wrap">
        {!data ? <div className="empty">{t.loading}</div> : schedules.length === 0 ? (
          <div className="empty"><h3>{t.noSchedules}</h3></div>
        ) : (
          <table>
            <thead><tr>
              <th>{t.doctor}</th><th>{t.clinic}</th><th>{t.dayOfWeek}</th>
              <th>{t.workingHours}</th><th>{t.slotDuration}</th><th>{t.capacity}</th>
            </tr></thead>
            <tbody>
              {schedules.map((s) => (
                <tr key={s.scheduleId}>
                  <td>{s.doctorName}</td>
                  <td>{s.clinicName}</td>
                  <td>{days[s.dayOfWeek] ?? s.dayOfWeek}</td>
                  <td dir="ltr" style={{ textAlign: 'start' }}>{s.startTime} – {s.endTime}</td>
                  <td>{s.slotDurationMinutes} {t.minutes}</td>
                  <td>{s.maxPatients ?? '—'}</td>
                </tr>
              ))}
            </tbody>
          </table>
        )}
      </div>

      <h2>{t.exceptions}</h2>
      <div className="card table-wrap">
        {!data ? <div className="empty">{t.loading}</div> : exceptions.length === 0 ? (
          <div className="empty"><h3>{t.noExceptions}</h3></div>
        ) : (
          <table>
            <thead><tr>
              <th>{t.doctor}</th><th>{t.clinic}</th><th>{t.sessionDate}</th>
              <th>{t.exceptionType}</th><th>{t.workingHours}</th><th>{t.reason}</th>
            </tr></thead>
            <tbody>
              {exceptions.map((ex) => (
                <tr key={ex.exceptionId}>
                  <td>{ex.doctorName}</td>
                  <td>{ex.clinicName}</td>
                  <td>{ex.date}</td>
                  <td><span className={`badge ${ex.isAvailable ? 'CheckedIn' : 'inactive'}`}>
                    {ex.isAvailable ? t.exceptionExtra : ex.startTime ? t.exceptionBlock : t.exceptionDayOff}
                  </span></td>
                  <td dir="ltr" style={{ textAlign: 'start' }}>
                    {ex.startTime && ex.endTime ? `${ex.startTime} – ${ex.endTime}` : '—'}
                  </td>
                  <td>{ex.reason || '—'}</td>
                </tr>
              ))}
            </tbody>
          </table>
        )}
      </div>

      <h2>{t.sessions}</h2>
      <div className="card table-wrap">
        <table>
          <thead><tr>
            <th>{t.doctor}</th><th>{t.clinic}</th><th>{t.sessionDate}</th>
            <th>{t.workingHours}</th><th>{t.capacity}</th>
          </tr></thead>
          <tbody>
            {ctx.sessions.map((s) => (
              <tr key={s.sessionId}>
                <td>{s.doctorName}</td>
                <td>{s.clinicName}</td>
                <td>{fmtDate(s.date, lang)}</td>
                <td dir="ltr" style={{ textAlign: 'start' }}>
                  {fmtTime(s.startMinutes, lang)} – {fmtTime(s.endMinutes, lang)}
                </td>
                <td><span className="badge">{s.bookedCount} / {s.capacity ?? '∞'}</span></td>
              </tr>
            ))}
          </tbody>
        </table>
      </div>
    </>
  );
}

function AdminPaymentsPage({ ctx }: { ctx: Ctx }) {
  const { t, lang } = ctx;
  const [status, setStatus] = useState('');
  const path = status
    ? `/api/admin/payments?status=${encodeURIComponent(status)}`
    : '/api/admin/payments';
  const { data, reload } = useFetch<AdminPaymentsResponse>(path, ctx);
  const payments = data?.payments ?? [];
  const s = data?.summary;
  return (
    <>
      <div className="between">
        <h1>{t.paymentLedger}</h1>
        <select style={{ width: 'auto' }} value={status} aria-label={t.paymentStatus}
          onChange={(e) => setStatus(e.target.value)}>
          <option value="">{t.all}</option>
          {['Pending', 'Paid', 'PartiallyRefunded', 'Refunded', 'Cancelled', 'Failed'].map((x) => (
            <option key={x} value={x}>{paymentStatusName(x, lang)}</option>
          ))}
        </select>
      </div>
      <div className="stats">
        <Stat title={t.grossCollected} value={money(s?.grossCollected ?? 0, t)} icon="money" />
        <Stat title={t.refundedTotal} value={money(s?.refundedTotal ?? 0, t)} icon="queue" />
        <Stat title={t.netCollected} value={money(s?.netCollected ?? 0, t)} icon="check" />
        <Stat title={t.pendingPayments} value={money(s?.pending ?? 0, t)} icon="clock" />
      </div>
      <div className="card table-wrap">
        {!data ? <div className="empty">{t.loading}</div> : payments.length === 0 ? (
          <div className="empty"><Icon name="money" size={42} /><h3>{t.noPayments}</h3></div>
        ) : (
          <table>
            <thead><tr>
              <th>{t.payment}</th><th>{t.patientCol}</th><th>{t.doctorClinic}</th><th>{t.dateTime}</th>
              <th>{t.method}</th><th>{t.amount}</th><th>{t.refundedAmountShort}</th>
              <th>{t.paymentStatus}</th><th>{t.actions}</th>
            </tr></thead>
            <tbody>
              {payments.map((p) => (
                <tr key={p.paymentId}>
                  <td>#{p.paymentId}<br /><small>{p.transactionReference}</small></td>
                  <td>{p.patientName ?? '—'}<br />
                    <small>#{p.appointmentId}{p.appointmentStatus ? ` · ${statusName(p.appointmentStatus, lang)}` : ''}</small>
                  </td>
                  <td>{p.doctorName ?? '—'}<br /><small>{p.clinicName}</small></td>
                  <td>{p.date ? <>{fmtDate(p.date, lang)}<br /><small>{fmtTime(p.startMinutes, lang)}</small></> : '—'}</td>
                  <td><span className="badge">{payMethodName(p.method, t) || '—'}</span></td>
                  <td><strong>{money(p.amount, t)}</strong></td>
                  <td>{p.refundedAmount > 0 ? money(p.refundedAmount, t) : '—'}</td>
                  <td><span className={`badge pay-${p.status.toLowerCase()}`}>
                    {paymentStatusName(p.status, lang)}</span></td>
                  <td>
                    {p.refundableAmount > 0 ? (
                      <button className="btn small danger" onClick={() => ctx.setModal({
                        title: `${t.refundTitle} · #${p.paymentId}`,
                        body: <RefundForm ctx={ctx} p={p} onSaved={reload} />,
                      })}>{t.refund}</button>
                    ) : <small>—</small>}
                  </td>
                </tr>
              ))}
            </tbody>
          </table>
        )}
      </div>
    </>
  );
}

function RefundForm({ ctx, p, onSaved }: { ctx: Ctx; p: PaymentRow; onSaved: () => void }) {
  const { t } = ctx;
  const [amount, setAmount] = useState(String(p.refundableAmount));
  const [reason, setReason] = useState('');
  const [busy, setBusy] = useState(false);
  const keyRef = useRef('');
  if (!keyRef.current) keyRef.current = newKey(`refund-${p.paymentId}`);

  async function submit(e: React.FormEvent) {
    e.preventDefault();
    const value = Number(amount);
    if (!Number.isFinite(value) || value <= 0) { ctx.showToast(t.refundAmount); return; }
    setBusy(true);
    try {
      // Same idempotency key across retries of this modal prevents duplicate refunds.
      await post(`/api/admin/payments/${p.paymentId}/refund`, {
        amount: value, idempotencyKey: keyRef.current, reason: reason || undefined,
      });
      ctx.setModal(null);
      ctx.showToast(t.refundDone);
      onSaved();
      await ctx.refresh();
    } catch (err) {
      ctx.showToast(err instanceof Error ? err.message : 'Error');
    } finally {
      setBusy(false);
    }
  }
  return (
    <form onSubmit={submit}>
      <div className="receipt stack" style={{ gap: 6 }}>
        <div className="between"><span>{t.amount}</span><strong>{money(p.amount, t)}</strong></div>
        <div className="between"><span>{t.refundedAmountShort}</span><span>{money(p.refundedAmount, t)}</span></div>
        <div className="between"><span>{t.refundable}</span><strong>{money(p.refundableAmount, t)}</strong></div>
      </div>
      <div>
        <label>{t.refundAmount}</label>
        <input required type="number" min={0.01} max={p.refundableAmount} step="0.01"
          value={amount} onChange={(e) => setAmount(e.target.value)} dir="ltr" />
        <button type="button" className="link" style={{ marginTop: 6 }}
          onClick={() => setAmount(String(p.refundableAmount))}>{t.refundAll}</button>
      </div>
      <div><label>{t.refundReason}</label>
        <input maxLength={300} value={reason} onChange={(e) => setReason(e.target.value)}
          placeholder={t.refundReasonPlaceholder} /></div>
      <button className="btn danger" disabled={busy}>{t.confirmRefund}</button>
    </form>
  );
}
