import { Suspense, lazy, useCallback, useEffect, useMemo, useRef, useState } from 'react';
import {
  api, post, put, del, ApiError, fetchMe, parseAuthResponse, parseQueueSnapshot,
  setUnauthorizedHandler,
  type Appointment, type AppNotification, type Availability, type Clinic, type PublicCapabilities,
  type DoctorCard, type PatientProfile, type Reports, type SessionRow,
  type Specialization, type UserInfo, type AuthResponse,
  type SchedulesResponse, type Schedule, type ScheduleException, type AdminUser, type AdminDoctor,
  type ReceptionistRow, type AssignmentRow, type ReviewRow, type ContactMessageRow,
  type AdminPaymentsResponse, type PaymentRow, type PublicDoctorProfile,
  type PublicClinicProfile, type ForgotPasswordResponse, type QueueSnapshot, type QueueWaitEstimate,
  type QueueDisplayDeviceRow, type DisplayPairingCreated,
  type DoctorWorkspaceOverview, type DoctorTimeline, type DoctorFollowUp,
  type FollowUpSlot,
  type PatientHistory,
} from './api';
import {
  dict, specialtyName, statusName, paymentStatusName, payMethodName, roleName,
  type Dict, type Lang,
} from './i18n';
import { staticPages, dayNames, type StaticKey } from './content';
import { useQueueRealtime, type QueueConnectionStatus } from './queueRealtime';
import { cairoDateTime, casePriorityBadge, casePriorityLabel, caseStatusBadge, caseStatusLabel, followUpBadge, followUpLabel } from './caseHelpers';
import { cairoParts, cairoToday, fmtDate, fmtTime, initials, minorMoney, money, newKey } from './time';
import { errorText } from './errorText';
import { Brand, Icon, Modal, Stars, Stat } from './components/ui';

// Heavy portal-only views are code-split (M6): patients/visitors never download
// the audit log, case registry, visit-support or follow-up handoff bundles.
const AuditLogsPage = lazy(() => import('./AuditLogsPage').then((m) => ({ default: m.AuditLogsPage })));
const DoctorCaseRegistry = lazy(() => import('./DoctorCaseRegistry').then((m) => ({ default: m.DoctorCaseRegistry })));
const FollowUpComposer = lazy(() => import('./DoctorVisitSupport').then((m) => ({ default: m.FollowUpComposer })));
const FulfillFollowUpForm = lazy(() => import('./DoctorVisitSupport').then((m) => ({ default: m.FulfillFollowUpForm })));
const PreVisitBriefCard = lazy(() => import('./DoctorVisitSupport').then((m) => ({ default: m.PreVisitBriefCard })));
const SlotPicker = lazy(() => import('./DoctorVisitSupport').then((m) => ({ default: m.SlotPicker })));
const VisitWrapUpPanel = lazy(() => import('./DoctorVisitSupport').then((m) => ({ default: m.VisitWrapUpPanel })));
const PatientFollowUpsCard = lazy(() => import('./FollowUpHandoff').then((m) => ({ default: m.PatientFollowUpsCard })));
const ReceptionFollowUpQueue = lazy(() => import('./FollowUpHandoff').then((m) => ({ default: m.ReceptionFollowUpQueue })));

// Public landing is code-split too: signed-in portals never download the
// hero/particles/marketing sections.
const LandingTop = lazy(() => import('./Landing').then((m) => ({ default: m.LandingTop })));
const LandingBottom = lazy(() => import('./Landing').then((m) => ({ default: m.LandingBottom })));

function Lazy({ t, children }: { t: Dict; children: React.ReactNode }) {
  return <Suspense fallback={<div className="card empty" role="status">{t.loading}</div>}>{children}</Suspense>;
}

type Page = 'dashboard' | 'find' | 'walkin' | 'appointments' | 'family' | 'payments'
  | 'notifications' | 'queue' | 'schedule' | 'doctors' | 'clinics' | 'sessions' | 'reports'
  | 'schedules' | 'assignments' | 'receptionists' | 'users' | 'reviews' | 'inbox' | 'auditlogs' | 'history'
  | 'followups';

const menus: Record<string, [Page, string, keyof Dict][]> = {
  Patient: [
    ['dashboard', 'home', 'dashboard'], ['find', 'search', 'findDoctor'],
    ['appointments', 'calendar', 'appointments'], ['queue', 'queue', 'trackTurn'],
    ['history', 'heart', 'patientTimeline'], ['family', 'family', 'family'],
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

const LANG_KEY = 'ehgezly-lang';

function storedLang(): Lang {
  try { return localStorage.getItem(LANG_KEY) === 'en' ? 'en' : 'ar'; }
  catch { return 'ar'; }
}

export default function App() {
  const [lang, setLangState] = useState<Lang>(storedLang);
  const t = dict[lang];
  const [user, setUser] = useState<UserInfo | null>(null);
  const [activeRole, setActiveRole] = useState('');
  const [page, setPage] = useState<Page>('dashboard');
  const [toast, setToast] = useState('');
  const [modal, setModal] = useState<{ title: string; body: React.ReactNode } | null>(null);
  const [resetTokenFromUrl, setResetTokenFromUrl] = useState('');
  const [sidebarOpen, setSidebarOpen] = useState(false);
  const [pendingBooking, setPendingBooking] = useState<DoctorCard | null>(null);
  const [bootError, setBootError] = useState(false);
  const toastTimer = useRef<number | undefined>(undefined);
  const userRef = useRef<UserInfo | null>(null);
  useEffect(() => { userRef.current = user; }, [user]);
  const langRef = useRef(lang);
  useEffect(() => { langRef.current = lang; }, [lang]);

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
    toastTimer.current = window.setTimeout(() => setToast(''), 6000);
  }, []);

  const setLang = useCallback((next: Lang) => {
    setLangState(next);
    try { localStorage.setItem(LANG_KEY, next); } catch { /* storage unavailable */ }
  }, []);

  useEffect(() => {
    document.documentElement.lang = lang;
    document.documentElement.dir = lang === 'ar' ? 'rtl' : 'ltr';
    document.title = lang === 'ar'
      ? 'احجزلي — Eh Gezly | منصة حجز طبية'
      : 'Eh Gezly — احجزلي | Medical booking platform';
  }, [lang]);

  // Reset token arrives in the URL fragment (#token=…) so it never hits server
  // logs; strip it from the address bar/history immediately after reading (M1).
  useEffect(() => {
    const fragment = new URLSearchParams(window.location.hash.replace(/^#/, ''));
    const query = new URLSearchParams(window.location.search);
    const token = fragment.get('token') ?? query.get('token');
    if (token) {
      setResetTokenFromUrl(token);
      window.history.replaceState({}, '', window.location.pathname);
    }
  }, []);

  const role = user && user.roles.includes(activeRole) ? activeRole : (user?.roles[0] ?? '');

  const loadPublic = useCallback(async () => {
    const [d, c, s, capabilities] = await Promise.allSettled([
      api<DoctorCard[]>('/api/public/doctors'),
      api<Clinic[]>('/api/public/clinics'),
      api<Specialization[]>('/api/public/specializations'),
      api<PublicCapabilities>('/api/public/capabilities'),
    ]);
    if (d.status === 'fulfilled') setDoctors(d.value);
    if (c.status === 'fulfilled') setClinics(c.value);
    if (s.status === 'fulfilled') setSpecs(s.value);
    if (capabilities.status === 'fulfilled') {
      setOnlinePaymentsEnabled(capabilities.value.onlinePaymentsEnabled);
    }
  }, []);

  const loadPortal = useCallback(async (u: UserInfo) => {
    // Multi-role users get every portal dataset their roles allow (M10).
    const jobs: Promise<unknown>[] = [
      api<Appointment[]>('/api/appointments').then(setAppointments),
      api<AppNotification[]>('/api/notifications').then(setNotifications),
    ];
    if (u.roles.includes('Patient')) {
      jobs.push(api<PatientProfile[]>('/api/patients/mine').then(setPatients));
    }
    if (u.roles.some((r) => r !== 'Patient')) {
      jobs.push(api<SessionRow[]>('/api/sessions').then(setSessions));
    }
    if (u.roles.includes('PlatformAdmin')) {
      jobs.push(api<Reports>('/api/admin/reports').then(setReports));
    }
    await Promise.allSettled(jobs);
  }, []);

  const applyServerLanguage = useCallback(async () => {
    try {
      const prefs = await api<{ preferredLanguage: 'ar' | 'en' }>('/api/notifications/preferences');
      if (prefs.preferredLanguage === 'ar' || prefs.preferredLanguage === 'en') {
        setLang(prefs.preferredLanguage);
      }
    } catch { /* local persisted language stays in effect */ }
  }, [setLang]);

  const refresh = useCallback(async () => {
    await loadPublic();
    const current = userRef.current;
    if (current && !current.mustChangePassword) await loadPortal(current);
  }, [loadPublic, loadPortal]);

  const clearSession = useCallback(() => {
    setUser(null);
    setActiveRole('');
    setAppointments([]); setNotifications([]); setPatients([]);
    setSessions([]); setReports(null);
    setPage('dashboard');
    setModal(null);
  }, []);

  // Central 401 handling (H2): an expired/revoked session clears all sensitive
  // state and returns to the public/login view with an explanation.
  useEffect(() => {
    setUnauthorizedHandler(() => {
      if (!userRef.current) return;
      clearSession();
      showToast(dict[langRef.current].sessionExpired);
    });
    return () => setUnauthorizedHandler(null);
  }, [clearSession, showToast]);

  const bootstrap = useCallback(async () => {
    setBootError(false);
    await loadPublic();
    try {
      const me = await fetchMe();
      setUser(me);
      setActiveRole(me.roles[0] ?? '');
      if (!me.mustChangePassword) {
        await loadPortal(me);
        void applyServerLanguage();
      }
    } catch (e) {
      if (e instanceof ApiError && e.status === 401) {
        // Confirmed logged out — the only case that clears state (H2).
        clearSession();
      } else {
        // Network/timeout: keep any existing state and offer a retry banner.
        setBootError(true);
      }
    } finally {
      setLoading(false);
    }
  }, [loadPublic, loadPortal, applyServerLanguage, clearSession]);

  useEffect(() => { void bootstrap(); }, [bootstrap]);

  // Live queue auto-refresh
  useEffect(() => {
    if (page !== 'queue' || !user) return;
    const id = window.setInterval(() => { void refresh(); }, 20000);
    return () => window.clearInterval(id);
  }, [page, user, refresh]);

  const afterAuth = useCallback(async (data: AuthResponse) => {
    const parsed = parseAuthResponse(data);
    setUser(parsed.user);
    setActiveRole(parsed.user.roles[0] ?? '');
    setPage('dashboard');
    setModal(null);
    setBootError(false);
    if (!parsed.user.mustChangePassword) {
      await loadPortal(parsed.user);
      void applyServerLanguage();
    }
    await loadPublic();
  }, [loadPortal, loadPublic, applyServerLanguage]);

  const signOut = useCallback(async () => {
    try {
      await post('/api/auth/logout', {}, { suppressUnauthorizedHandler: true });
    } catch { /* cookie is cleared server-side or already gone; clear locally anyway */ }
    clearSession();
  }, [clearSession]);

  const go = useCallback((p: Page) => {
    setPage(p);
    setSidebarOpen(false);
    window.scrollTo(0, 0);
    void refresh();
  }, [refresh]);

  const toggleLang = useCallback(() => {
    const next: Lang = langRef.current === 'ar' ? 'en' : 'ar';
    setLang(next);
    if (userRef.current) {
      // Persist to the server preference too (merged, best effort) (M11).
      void (async () => {
        try {
          const prefs = await api<{
            preferredLanguage: 'ar' | 'en';
            emailRemindersEnabled: boolean;
            emailUpdatesEnabled: boolean;
          }>('/api/notifications/preferences');
          await put('/api/notifications/preferences', { ...prefs, preferredLanguage: next });
        } catch { /* local persistence already applied */ }
      })();
    }
  }, [setLang]);

  const switchRole = useCallback((next: string) => {
    setActiveRole(next);
    setPage('dashboard');
    setSidebarOpen(false);
    window.scrollTo(0, 0);
  }, []);

  const ctx = useMemo<Ctx>(() => ({
    t, lang, user, role, doctors, clinics, specs, appointments, patients,
    notifications, sessions, reports, onlinePaymentsEnabled, showToast, setModal, setPendingBooking,
    refresh, go, afterAuth, setLang, switchRole,
  }), [t, lang, user, role, doctors, clinics, specs, appointments, patients,
    notifications, sessions, reports, onlinePaymentsEnabled, showToast, refresh, setPendingBooking,
    go, afterAuth, setLang, switchRole]);

  // A guest who tapped "book" before signing in lands back on the same
  // doctor's booking form instead of having to search again.
  useEffect(() => {
    if (!user || !pendingBooking || modal || user.mustChangePassword) return;
    if (!user.roles.includes('Patient')) { setPendingBooking(null); return; }
    const doctor = pendingBooking;
    setPendingBooking(null);
    showToast(`${t.continueBooking} ${doctor.doctorName}`);
    setModal({ title: t.bookAppointment, body: <BookingForm ctx={ctx} doctor={doctor} /> });
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [user, pendingBooking, modal]);

  if (loading) {
    return <div className="empty loading-screen"><h3>{t.loading}</h3></div>;
  }

  const urlResetModal = !user && resetTokenFromUrl && !modal
    ? { title: t.forgotTitle, body: <ForgotPasswordForm ctx={ctx} initialToken={resetTokenFromUrl} /> }
    : null;
  const shownModal = modal ?? urlResetModal;
  const closeShownModal = () => {
    setModal(null);
    setResetTokenFromUrl('');
  };

  return (
    <>
      {bootError && (
        <div className="boot-banner" role="alert">
          <span>{t.bootRetryHint}</span>
          <button type="button" className="btn small" onClick={() => void bootstrap()}>
            {t.wsRetry}
          </button>
        </div>
      )}
      {user?.mustChangePassword ? (
        <ChangePasswordScreen ctx={ctx} signOut={() => void signOut()} />
      ) : user ? (
        <Portal ctx={ctx} page={page} sidebarOpen={sidebarOpen}
          setSidebarOpen={setSidebarOpen} signOut={() => void signOut()}
          toggleLang={toggleLang} />
      ) : (
        <PublicPage ctx={ctx} toggleLang={toggleLang} />
      )}
      {shownModal && (
        <Modal title={shownModal.title} closeLabel={t.close} onClose={closeShownModal}>
          {shownModal.body}
        </Modal>
      )}
      {toast && <div id="toast" role="alert">{toast}</div>}
    </>
  );
}

function ChangePasswordScreen({ ctx, signOut }: { ctx: Ctx; signOut: () => void }) {
  const { t } = ctx;
  const [currentPassword, setCurrentPassword] = useState('');
  const [newPassword, setNewPassword] = useState('');
  const [confirmPassword, setConfirmPassword] = useState('');
  const [busy, setBusy] = useState(false);

  async function submit(e: React.FormEvent) {
    e.preventDefault();
    if (busy) return;
    if (newPassword !== confirmPassword) { ctx.showToast(t.passwordMismatch); return; }
    setBusy(true);
    try {
      const data = await post<AuthResponse>('/api/auth/change-password',
        { currentPassword, newPassword }, { suppressUnauthorizedHandler: true });
      await ctx.afterAuth(parseAuthResponse(data));
      ctx.showToast(t.resetDone);
    } catch (err) {
      ctx.showToast(errorText(t, err));
    } finally {
      setBusy(false);
    }
  }

  return (
    <main className="public-main stack">
      <section className="card stack change-password-card">
        <Brand t={t} wordmark />
        <h1>{t.changePasswordTitle}</h1>
        <p className="muted">{t.mustChangePasswordHint}</p>
        <form onSubmit={submit}>
          <div>
            <label htmlFor="mcp-current">{t.currentPassword}</label>
            <input id="mcp-current" required type="password" autoComplete="current-password"
              value={currentPassword} onChange={(e) => setCurrentPassword(e.target.value)} dir="ltr" />
          </div>
          <div>
            <label htmlFor="mcp-new">{t.newPassword}</label>
            <input id="mcp-new" required type="password" minLength={12} maxLength={256}
              autoComplete="new-password" placeholder={t.passwordHint}
              value={newPassword} onChange={(e) => setNewPassword(e.target.value)} dir="ltr" />
          </div>
          <div>
            <label htmlFor="mcp-confirm">{t.confirmPassword}</label>
            <input id="mcp-confirm" required type="password" minLength={12} maxLength={256}
              autoComplete="new-password"
              value={confirmPassword} onChange={(e) => setConfirmPassword(e.target.value)} dir="ltr" />
          </div>
          <button type="submit" className="btn" disabled={busy}>{t.changePasswordTitle}</button>
          <button type="button" className="link" onClick={signOut}>{t.signOut}</button>
        </form>
      </section>
    </main>
  );
}

interface Ctx {
  t: Dict; lang: Lang; user: UserInfo | null; role: string;
  doctors: DoctorCard[]; clinics: Clinic[]; specs: Specialization[];
  appointments: Appointment[]; patients: PatientProfile[];
  notifications: AppNotification[]; sessions: SessionRow[]; reports: Reports | null;
  onlinePaymentsEnabled: boolean;
  showToast: (m: string) => void;
  setPendingBooking: (d: DoctorCard | null) => void;
  setModal: (m: { title: string; body: React.ReactNode } | null) => void;
  refresh: () => Promise<void>;
  go: (p: Page) => void;
  afterAuth: (d: AuthResponse) => Promise<void>;
  setLang: (l: Lang) => void;
  switchRole: (r: string) => void;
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
  const [dirFilter, setDirFilter] = useState<{ query: string; specId: string; nonce: number }>(
    { query: '', specId: '', nonce: 0 });
  const scrollToDirectory = () => {
    if (route.name !== 'home') {
      window.location.hash = '#/';
      window.setTimeout(() => directoryRef.current?.scrollIntoView({ behavior: 'smooth' }), 90);
    } else {
      directoryRef.current?.scrollIntoView({ behavior: 'smooth' });
    }
  };
  const navCls = (r: PublicRoute['name']) => (route.name === r ? 'active' : '');
  const searchDirectory = (query: string, specId: string) => {
    setDirFilter((f) => ({ query, specId, nonce: f.nonce + 1 }));
    scrollToDirectory();
  };
  const landingProps = {
    t, lang: ctx.lang, doctors: ctx.doctors, clinics: ctx.clinics, specs: ctx.specs,
    onSearch: searchDirectory,
    onBook: (d: DoctorCard) => openBooking(ctx, d),
    onBrowseAll: scrollToDirectory,
    onSignIn: () => openAuth(ctx, false),
    onRegister: () => openAuth(ctx, true),
  };
  return (
    <>
      <header className="public-header">
        <a className="brand-link" href="#/" aria-label={t.brand}><Brand t={t} wordmark /></a>
        <div className="row">
          <button type="button" className="desktop link" onClick={scrollToDirectory}>{t.findDoctor}</button>
          <button type="button" className="btn outline small" onClick={toggleLang}>{t.langToggle}</button>
          <button type="button" className="btn outline" onClick={() => openAuth(ctx, false)}>{t.signIn}</button>
          <button type="button" className="btn" onClick={() => openAuth(ctx, true)}>{t.register}</button>
        </div>
      </header>
      <nav className="public-nav" aria-label={t.homeLink}>
        <a href="#/" className={navCls('home')} aria-current={route.name === 'home' ? 'page' : undefined}>{t.homeLink}</a>
        <a href="#/about" className={navCls('about')} aria-current={route.name === 'about' ? 'page' : undefined}>{t.about}</a>
        <a href="#/faq" className={navCls('faq')} aria-current={route.name === 'faq' ? 'page' : undefined}>{t.faq}</a>
        <a href="#/contact" className={navCls('contact')} aria-current={route.name === 'contact' ? 'page' : undefined}>{t.contact}</a>
        <a href="#/privacy" className={navCls('privacy')} aria-current={route.name === 'privacy' ? 'page' : undefined}>{t.privacy}</a>
        <a href="#/terms" className={navCls('terms')} aria-current={route.name === 'terms' ? 'page' : undefined}>{t.terms}</a>
      </nav>
      <main className="public-main stack">
        {route.name === 'home' && (
          <>
            <Lazy t={t}><LandingTop {...landingProps} /></Lazy>

            {import.meta.env.DEV && (
            <section className="demo">
              <div className="between">
                <div>
                  <h3>{t.demoTitle}</h3>
                  <small>{t.demoNote}</small>
                </div>
                <div className="row">
                  {(['Patient', 'Doctor', 'Receptionist', 'PlatformAdmin'] as const).map((r) => (
                    <button type="button" key={r} className="btn outline small" onClick={() => void demoLogin(ctx, r)}>
                      {r === 'Patient' ? t.patient : r === 'Doctor' ? t.doctor
                        : r === 'Receptionist' ? t.receptionist : t.admin}
                    </button>
                  ))}
                </div>
              </div>
            </section>
            )}

            <section ref={directoryRef} className="stack">
              <div>
                <h2>{t.findDoctor}</h2>
                <p className="muted">{t.heroText}</p>
              </div>
              <Directory key={dirFilter.nonce} ctx={ctx} initialQuery={dirFilter.query} initialSpecId={dirFilter.specId} />
            </section>

            <Lazy t={t}><LandingBottom {...landingProps} /></Lazy>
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
        <div className="row justify-center"><Brand t={t} wordmark /></div>
        <div className="muted">{t.tagline}</div>
        <div className="row justify-center">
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

function PublicStaticPage({ ctx, which }: { ctx: Ctx; which: StaticKey }) {
  const { t, lang } = ctx;
  const page = staticPages[lang][which];
  return (
    <article className="card prose">
      <a href="#/" className="link">← {t.back}</a>
      <h1>{page.title}</h1>
      <p className="lead">{page.intro}</p>
      {page.sections.map((s) => (
        <section key={s.heading}>
          <h2>{s.heading}</h2>
          {s.body.map((p) => <p key={p.slice(0, 40)}>{p}</p>)}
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
      ctx.showToast(errorText(t, err));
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
          <div className="grid two gap-12">
            <div><label htmlFor="fld-app-1">{t.fullName}</label>
              <input id="fld-app-1" required minLength={2} maxLength={150} value={form.fullName} onChange={set('fullName')} /></div>
            <div><label htmlFor="fld-app-2">{t.email}</label>
              <input autoComplete="email" id="fld-app-2" className="align-start" required type="email" dir="ltr"
                value={form.email} onChange={set('email')} /></div>
          </div>
          <div className="grid two gap-12">
            <div><label htmlFor="fld-app-3">{t.phone}</label>
              <input autoComplete="tel" id="fld-app-3" type="tel" maxLength={20} value={form.phone} onChange={set('phone')} /></div>
            <div><label htmlFor="fld-app-4">{t.subject}</label>
              <input id="fld-app-4" required minLength={2} maxLength={150} value={form.subject} onChange={set('subject')} /></div>
          </div>
          <div><label htmlFor="fld-app-5">{t.message}</label>
            <textarea id="fld-app-5" required minLength={5} maxLength={2000} rows={5}
              value={form.message} onChange={set('message')} /></div>
          <button type="submit" className="btn" disabled={sending}>{t.sendMessage}</button>
        </form>
        <div className="card stack">
          <h2>{t.contactInfo}</h2>
          {ctx.clinics.map((c) => (
            <div key={c.id} className="contact-clinic">
              <strong><Icon name="clinic" size={16} /> {c.name}</strong>
              <div className="muted">{c.address}</div>
              {c.phone && <div dir="ltr" className="align-start">{c.phone}</div>}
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
    const abort = new AbortController();
    api<PublicDoctorProfile>(`/api/public/doctors/${id}`, { signal: abort.signal })
      .then((d) => { if (alive) setDoc(d); })
      .catch((e) => {
        if (e instanceof DOMException && e.name === 'AbortError') return;
        if (alive) setError(errorText(t, e));
      });
    return () => { alive = false; abort.abort(); };
  }, [id, t]);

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
        <div className="stack gap-6 flex-1">
          <div>
            <div className="eyebrow primary-text">{t.doctorProfile}</div>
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
                  {c.clinicPhone && <div className="muted align-start" dir="ltr">{c.clinicPhone}</div>}
                </div>
                <div className="between">
                  <div className="price">{money(c.price, t)}
                    <small>{c.durationMinutes} {t.minutes} · {t.consultation}</small>
                  </div>
                  <div className="row">
                    <a className="btn outline small" href={`#/clinic/${c.clinicId}`}>{t.clinicProfile}</a>
                    <button type="button" className="btn" onClick={() => openBooking(ctx, card)}>{t.bookNow}</button>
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
                <strong className="rating-big">{doc.rating}</strong>
                <div>
                  <Stars value={doc.rating} />
                  <div className="muted">{doc.reviewCount} {t.reviews}</div>
                </div>
              </div>
              <div className="stack gap-8">
                {doc.ratingBreakdown.map((b) => {
                  const pct = doc.reviewCount ? Math.round((b.count / doc.reviewCount) * 100) : 0;
                  return (
                    <div key={b.stars} className="row breakdown-row">
                      <span className="stars-mini">{b.stars} ★</span>
                      <div className="bar-track flex-1 mt-0">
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
          ) : doc.reviews.map((r) => (
            <div key={`${r.patientName}-${r.createdAt}`} className="review-item">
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
    const abort = new AbortController();
    api<PublicClinicProfile>(`/api/public/clinics/${id}`, { signal: abort.signal })
      .then((c) => { if (alive) setClinic(c); })
      .catch((e) => {
        if (e instanceof DOMException && e.name === 'AbortError') return;
        if (alive) setError(errorText(t, e));
      });
    return () => { alive = false; abort.abort(); };
  }, [id, t]);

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
        <div className="stat-icon stat-icon-lg">
          <Icon name="clinic" size={34} />
        </div>
        <div className="stack gap-6 flex-1">
          <div className="eyebrow primary-text">{t.clinicProfile}</div>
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
                      <button type="button" className="btn" onClick={() => openBooking(ctx, card)}>{t.bookNow}</button>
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
              {clinic.schedules.map((s) => (
                <tr key={`${s.doctorId}-${s.dayOfWeek}-${s.startTime}`}>
                  <td><a className="link" href={`#/doctor/${s.doctorId}`}>{s.doctorName}</a></td>
                  <td>{days[s.dayOfWeek] ?? s.dayOfWeek}</td>
                  <td className="align-start" dir="ltr">{s.startTime} – {s.endTime}</td>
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
    const data = await post<AuthResponse>('/api/auth/demo', { role },
      { suppressUnauthorizedHandler: true });
    await ctx.afterAuth(parseAuthResponse(data));
  } catch (e) {
    ctx.showToast(errorText(ctx.t, e));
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
  const [busy, setBusy] = useState(false);
  const [showPwd, setShowPwd] = useState(false);
  const [error, setError] = useState('');
  const set = (k: string) => (e: React.ChangeEvent<HTMLInputElement>) =>
    setForm({ ...form, [k]: e.target.value });
  async function submit(e: React.FormEvent) {
    e.preventDefault();
    if (busy) return;
    setBusy(true); setError('');
    try {
      const data = register
        ? await post<AuthResponse>('/api/auth/register', form,
            { suppressUnauthorizedHandler: true })
        : await post<AuthResponse>('/api/auth/login',
            { email: form.email, password: form.password },
            { suppressUnauthorizedHandler: true });
      await ctx.afterAuth(parseAuthResponse(data));
      ctx.showToast(t.welcomeBack);
    } catch (err) {
      setError(errorText(t, err));
    } finally {
      setBusy(false);
    }
  }
  return (
    <form onSubmit={submit}>
      {register && (
        <>
          <div><label htmlFor="auth-name">{t.fullName}</label>
            <input id="auth-name" required autoComplete="name" value={form.fullName} onChange={set('fullName')} /></div>
          <div><label htmlFor="auth-phone">{t.phone}</label>
            <input id="auth-phone" required type="tel" inputMode="tel" autoComplete="tel" value={form.phone} onChange={set('phone')} placeholder="01xxxxxxxxx" dir="ltr" className="align-start" /></div>
        </>
      )}
      <div><label htmlFor="auth-email">{t.email}</label>
        <input id="auth-email" required type="email" autoComplete="email" value={form.email} onChange={set('email')}
          placeholder="you@example.com" dir="ltr" className="align-start" /></div>
      <div><label htmlFor="auth-password">{t.password}</label>
        <div className="password-field">
          <input id="auth-password" required type={showPwd ? 'text' : 'password'} value={form.password} onChange={set('password')}
            autoComplete={register ? 'new-password' : 'current-password'}
            minLength={register ? 12 : undefined} maxLength={256}
            aria-describedby={register ? 'auth-password-hint' : undefined} />
          <button type="button" className="password-toggle" aria-pressed={showPwd}
            onClick={() => setShowPwd(!showPwd)}>{showPwd ? t.hidePassword : t.showPassword}</button>
        </div>
        {register && <small id="auth-password-hint" className="field-hint">{t.passwordHint}</small>}
      </div>
      {error && <p className="field-error" role="alert">{error}</p>}
      <button type="submit" className="btn" disabled={busy}>
        {busy ? (register ? t.creatingAccount : t.signingIn) : (register ? t.createAccount : t.signIn)}
      </button>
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
      ctx.showToast(errorText(t, err));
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
      ctx.showToast(errorText(t, err));
    }
  }

  if (!resp) {
    return (
      <form onSubmit={request}>
        <p className="muted">{t.forgotHint}</p>
        <div><label htmlFor="forgot-email">{t.email}</label>
          <input id="forgot-email" required type="email" autoComplete="email" value={email} onChange={(e) => setEmail(e.target.value)}
            placeholder="you@example.com" dir="ltr" className="align-start" /></div>
        <button type="submit" className="btn" disabled={busy}>{t.sendResetLink}</button>
        <button type="button" className="link" onClick={() => openAuth(ctx, false)}>{t.backToSignIn}</button>
      </form>
    );
  }

  return (
    <div className="stack">
      <p className="notice">{resp.demo ? t.demoResetNote : t.forgotSent}</p>
      {import.meta.env.DEV && resp.demo && (
        <div className="receipt">
          <small>{t.resetToken}</small>
          <div className="token-box" dir="ltr">{token}</div>
        </div>
      )}
      <form onSubmit={reset}>
        <div><label htmlFor="reset-token">{t.resetToken}</label>
          <input id="reset-token" required autoComplete="off" value={token} onChange={(e) => setToken(e.target.value)} dir="ltr" /></div>
        <div><label htmlFor="reset-new">{t.newPassword}</label>
          <input id="reset-new" required type="password" minLength={12} maxLength={256} autoComplete="new-password" value={pwd}
            onChange={(e) => setPwd(e.target.value)} placeholder={t.passwordHint} dir="ltr" /></div>
        <div><label htmlFor="reset-confirm">{t.confirmPassword}</label>
          <input id="reset-confirm" required type="password" minLength={12} maxLength={256} autoComplete="new-password" value={pwd2}
            onChange={(e) => setPwd2(e.target.value)} dir="ltr" /></div>
        <button type="submit" className="btn" disabled={busy}>{t.resetSubmit}</button>
      </form>
      <button type="button" className="link" onClick={() => openAuth(ctx, false)}>{t.backToSignIn}</button>
    </div>
  );
}

function Directory({ ctx, initialQuery = '', initialSpecId = '' }: {
  ctx: Ctx;
  initialQuery?: string;
  initialSpecId?: string;
}) {
  const { t, lang } = ctx;
  // Landing hero search / specialty cards seed these via initial props and a
  // remount key in PublicPage, so repeat searches re-apply cleanly.
  const [search, setSearch] = useState(initialQuery);
  const [specId, setSpecId] = useState(initialSpecId);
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
      <div className="results-bar">
        <strong>{visible.length} {t.doctors}</strong>
        {(search || specId || clinicId) && (
          <button type="button" className="btn outline small"
            onClick={() => { setSearch(''); setSpecId(''); setClinicId(''); }}>{t.clearFilters}</button>
        )}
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
          <button type="button" className="btn" onClick={() => openBooking(ctx, d)}>
            {ctx.role === 'Receptionist' ? t.walkIn : t.bookNow}
          </button>
        </div>
      </div>
    </article>
  );
}

function openBooking(ctx: Ctx, d: DoctorCard, rescheduleFrom?: Appointment) {
  if (!ctx.user) { ctx.setPendingBooking(d); openAuth(ctx, false); return; }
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
  const [visitReason, setVisitReason] = useState('');
  const [step, setStep] = useState<1 | 2 | 3>(1);
  const [busy, setBusy] = useState(false);
  const [loadError, setLoadError] = useState(false);
  const [reloadKey, setReloadKey] = useState(0);
  // One idempotency key per form instance, reused on retry (H6).
  const [idempotencyKey] = useState(() => newKey('book'));
  const walkInMode = ctx.role === 'Receptionist';
  const onlinePayAllowed = ctx.role === 'Patient' && !rescheduleFrom && !walkInMode &&
    ctx.onlinePaymentsEnabled && avail?.onlinePaymentsEnabled === true;

  const showToast = ctx.showToast;
  useEffect(() => {
    const abort = new AbortController();
    setLoadError(false);
    api<Availability>(`/api/public/availability?doctorId=${doctor.doctorId}&clinicId=${doctor.clinicId}`,
      { signal: abort.signal })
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
      .catch((e) => {
        if (e instanceof DOMException && e.name === 'AbortError') return;
        setLoadError(true);
      });
    return () => abort.abort();
  }, [doctor.doctorId, doctor.clinicId, showToast, t, reloadKey]);

  useEffect(() => {
    if (ctx.patients.length && !patientId) setPatientId(String(ctx.patients[0].id));
  }, [ctx.patients, patientId]);

  if (!avail) return loadError ? (
    <div className="empty">
      <p className="field-error" role="alert">{t.loadFailed}</p>
      <button type="button" className="btn" onClick={() => setReloadKey((k) => k + 1)}>{t.retry}</button>
    </div>
  ) : <p className="muted" role="status">{t.loading}</p>;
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
    if (busy) return;
    if (!slot) { ctx.showToast(t.chooseTime); return; }
    setBusy(true);
    try {
      let created: Appointment | null = null;
      if (rescheduleFrom) {
        await post(`/api/appointments/${rescheduleFrom.id}/reschedule`,
          { sessionID: slot.sessionId, startMinutes: slot.start });
      } else if (walkInMode) {
        await post('/api/appointments', {
          sessionID: slot.sessionId, startMinutes: slot.start, visitReason: visitReason.trim() || undefined,
          walkInName: walkIn.name, walkInPhone: walkIn.phone, paymentMethod: 'Cash',
          idempotencyKey,
        });
      } else {
        created = await post<Appointment>('/api/appointments', {
          sessionID: slot.sessionId, startMinutes: slot.start,
          patientID: Number(patientId), paymentMethod: payMethod, visitReason: visitReason.trim(),
          idempotencyKey,
        });
      }
      ctx.setModal(null);
      if (created && payMethod === 'Online') {
        ctx.showToast(t.holdCreated);
        ctx.go('appointments');
        openPayOnline(ctx, created);
        return;
      }
      if (created) {
        ctx.setModal({
          title: t.bookingDoneTitle,
          body: (
            <div className="stack" style={{ textAlign: 'center' }}>
              <div className="success-mark" aria-hidden="true">✓</div>
              <div>
                <h2>{created.doctorName}</h2>
                <p className="muted">{created.clinicName}</p>
                <p><strong>{fmtDate(created.date, lang)} · {fmtTime(created.startMinutes, lang)}</strong></p>
                {created.queueNumber !== null && (
                  <p>{t.queueNumberLabel}: <strong>{created.queueNumber}</strong></p>
                )}
                <p className="muted">{t.payAtClinic} · {money(created.price, t)}</p>
              </div>
              <button type="button" className="btn" onClick={() => { ctx.setModal(null); ctx.go('appointments'); }}>
                {t.viewMyBookings}
              </button>
            </div>
          ),
        });
      } else {
        ctx.showToast(t.bookedOk);
        ctx.go('appointments');
      }
    } catch (err) {
      ctx.showToast(errorText(t, err));
    } finally {
      setBusy(false);
    }
  }

  const selectedPatient = ctx.patients.find((p) => String(p.id) === patientId);
  const stepTitles = [t.bookingStepSchedule, t.bookingStepPatient, t.bookingStepReview];
  function nextStep() {
    if (step === 1 && !slot) { ctx.showToast(t.chooseTime); return; }
    if (step === 2 && walkInMode && (!walkIn.name.trim() || !walkIn.phone.trim())) { ctx.showToast(t.patientName); return; }
    if (step === 2 && !walkInMode && !rescheduleFrom && !patientId) { ctx.showToast(t.whoFor); return; }
    setStep((current) => current < 3 ? (current + 1) as 1 | 2 | 3 : current);
  }

  return (
    <form className="booking-flow" onSubmit={submit}>
      <div className="booking-provider">
        <div className="avatar big">{initials(doctor.doctorName)}</div>
        <div className="booking-provider-main">
          <div className="between wrap-row">
            <div><h3>{doctor.doctorName}</h3><div className="specialty">{specialtyName(doctor.specialty, lang)}</div></div>
            <div className="booking-price"><strong>{money(avail.price, t)}</strong><small>{duration} {t.minutes} · {t.consultation}</small></div>
          </div>
          <small>{doctor.clinicName} · {doctor.clinicAddress}</small>
        </div>
      </div>
      <div className="booking-stepper" aria-label={t.bookAppointment}>
        {stepTitles.map((title, index) => {
          const number = index + 1;
          return <button type="button" disabled={number >= step}
            className={`booking-step ${step === number ? 'active' : ''} ${step > number ? 'done' : ''}`} key={title}
            aria-current={step === number ? 'step' : undefined}
            onClick={() => { if (number < step) setStep(number as 1 | 2 | 3); }}>
            <span>{step > number ? '✓' : number}</span><small>{title}</small>
          </button>;
        })}
      </div>

      {step === 1 && <div className="booking-panel stack">
        <div><span className="eyebrow dark-eyebrow">{t.bookingStepSchedule}</span><h2>{t.selectDate}</h2><p className="muted">{t.bookingScheduleHint}</p></div>
        <div>
          <span className="field-label">{t.selectDate}</span>
          <div className="days">
            {days.map((day) => {
              const dt = new Date(day + 'T12:00:00');
              const loc = lang === 'ar' ? 'ar-EG' : 'en-GB';
              const hasSlots = avail.sessions.filter((x) => x.date === day).some((sess) => {
                if (sess.capacity !== null && sess.bookedCount >= sess.capacity) return false;
                for (let m = sess.startMinutes; m + duration <= sess.endMinutes; m += duration) {
                  if (sess.date === avail.today && m <= avail.nowMinutes) continue;
                  if (sess.busy.some((b) => b.startMinutes < m + duration
                    && b.startMinutes + b.durationMinutes > m)) continue;
                  return true;
                }
                return false;
              });
              return <button type="button" key={day} disabled={!hasSlots}
                aria-pressed={day === date}
                className={`day ${day === date ? 'active' : ''}`}
                onClick={() => { setDate(day); setSlot(null); }}>
                {dt.toLocaleDateString(loc, { weekday: 'short' })}<b>{dt.toLocaleDateString(loc, { day: 'numeric' })}</b>
                {dt.toLocaleDateString(loc, { month: 'short' })}
                {!hasSlots && <span className="day-full">{t.fullDay}</span>}
              </button>;
            })}
          </div>
        </div>
        <div>
          <span className="field-label">{t.availableTimes}</span>
          {slots.length === 0 ? <p className="muted">{t.noTimes}</p> : <div className="slots booking-slots">
            {slots.map((s) => <button type="button" key={`${s.sessionId}-${s.start}`}
              aria-pressed={slot?.sessionId === s.sessionId && slot?.start === s.start}
              className={`slot ${slot?.sessionId === s.sessionId && slot?.start === s.start ? 'active' : ''}`}
              onClick={() => setSlot(s)}>{fmtTime(s.start, lang)}</button>)}
          </div>}
        </div>
        {slot && <div className="booking-selection"><Icon name="check" size={17} /><span>{fmtDate(date, lang)} · {fmtTime(slot.start, lang)} · {duration} {t.minutes}</span></div>}
      </div>}

      {step === 2 && <div className="booking-panel stack">
        <div><span className="eyebrow dark-eyebrow">{t.bookingStepPatient}</span><h2>{walkInMode ? t.patientName : t.whoFor}</h2><p className="muted">{t.bookingPatientHint}</p></div>
        {walkInMode ? <div className="booking-form-grid">
          <div><label htmlFor="booking-walkin-name">{t.patientName}</label><input id="booking-walkin-name" required autoComplete="name" value={walkIn.name} onChange={(e) => setWalkIn({ ...walkIn, name: e.target.value })} /></div>
          <div><label htmlFor="booking-walkin-phone">{t.phone}</label><input id="booking-walkin-phone" required type="tel" autoComplete="tel" value={walkIn.phone} onChange={(e) => setWalkIn({ ...walkIn, phone: e.target.value })} /></div>
        </div> : !rescheduleFrom && <div><label htmlFor="booking-patient">{t.whoFor}</label>
          <select id="booking-patient" required value={patientId} onChange={(e) => setPatientId(e.target.value)}>
            {ctx.patients.map((p) => <option key={p.id} value={p.id}>{p.fullName} · {relationshipLabel(p.relationshipType, t)}</option>)}
          </select>
        </div>}
        {ctx.role === 'Patient' && !rescheduleFrom && <div className="booking-reason-field">
          <label htmlFor="booking-visit-reason">{t.visitReasonLabel} <small className="muted">({t.optional})</small></label>
          <textarea id="booking-visit-reason" maxLength={500} rows={3} value={visitReason} dir="auto"
            placeholder={t.visitReasonPlaceholder} onChange={(e) => setVisitReason(e.target.value)} />
          <small className="muted">{t.visitReasonHint}</small>
        </div>}
        {onlinePayAllowed && <div><span className="field-label">{t.paymentMethodLabel}</span><div className="choice-grid">
          <button type="button" className={`choice ${payMethod === 'Cash' ? 'active' : ''}`} onClick={() => setPayMethod('Cash')}><strong>{t.payCashOption}</strong><small>{t.payAtClinic}</small></button>
          <button type="button" className={`choice ${payMethod === 'Online' ? 'active' : ''}`} onClick={() => setPayMethod('Online')}><strong>{t.payOnlineOption}</strong><small>{t.payOnlineHint}</small></button>
        </div></div>}
        {ctx.role === 'Patient' && !rescheduleFrom && avail && (!ctx.onlinePaymentsEnabled || !avail.onlinePaymentsEnabled) && <p className="muted" role="status">{t.cashOnlyPilot}</p>}
      </div>}

      {step === 3 && <div className="booking-panel stack">
        <div><span className="eyebrow dark-eyebrow">{t.bookingStepReview}</span><h2>{t.bookingReviewTitle}</h2><p className="muted">{t.bookingSecureHint}</p></div>
        <div className="booking-review-grid">
          <div><small>{t.doctor}</small><strong>{doctor.doctorName}</strong><span>{doctor.clinicName}</span></div>
          <div><small>{t.dateTime}</small><strong>{date ? fmtDate(date, lang) : '—'}</strong><span>{slot ? fmtTime(slot.start, lang) : '—'} · {duration} {t.minutes}</span></div>
          <div><small>{t.whoFor}</small><strong>{walkInMode ? walkIn.name || '—' : selectedPatient?.fullName || '—'}</strong><span>{walkInMode ? walkIn.phone || '—' : selectedPatient ? relationshipLabel(selectedPatient.relationshipType, t) : '—'}</span></div>
          <div><small>{t.paymentMethodLabel}</small><strong>{payMethod === 'Online' ? t.payOnlineOption : t.payCashOption}</strong><span>{money(avail.price, t)}</span></div>
          {ctx.role === 'Patient' && !rescheduleFrom && <div className="booking-review-wide"><small>{t.visitReasonLabel}</small><strong className="wrap-text">{visitReason || '—'}</strong></div>}
        </div>
        <div className="receipt booking-total">
          <div className="between"><span>{t.fee}</span><strong>{money(avail.price, t)}</strong></div>
          {onlinePayAllowed && payMethod === 'Online' && avail.collectionModel === 'BookingDeposit' ? <>
            <div className="between"><span>{t.payOnlineNow}</span><strong>{money(avail.requiredOnlineAmount, t)}</strong></div>
            <div className="between"><span>{t.payAtClinicBalance}</span><strong>{money(avail.clinicBalanceAmount, t)}</strong></div>
            <small>{t.depositIncluded}</small>
          </> : <small>{onlinePayAllowed && payMethod === 'Online' ? t.payOnlineHint : `${t.payAtClinic} · ${duration} ${t.minutes}`}</small>}
        </div>
      </div>}

      <div className="booking-flow-footer">
        {step > 1 ? <button type="button" className="btn outline" onClick={() => setStep((current) => (current - 1) as 1 | 2 | 3)}>{t.bookingBack}</button> : <span className="booking-secure-note">{t.bookingSecureHint}</span>}
        {step < 3 ? <button type="button" className="btn" disabled={step === 1 && !slot} onClick={nextStep}>
            {step === 1 && !slot ? t.chooseTime : t.bookingContinue}</button>
          : <button type="submit" className="btn" disabled={busy}>{rescheduleFrom ? t.reschedule : onlinePayAllowed && payMethod === 'Online' ? t.payNow : t.confirmBooking}</button>}
      </div>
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
      {sidebarOpen && (
        <button type="button" className="sidebar-backdrop" aria-label={t.close}
          onClick={() => setSidebarOpen(false)} />
      )}
      <aside className={sidebarOpen ? 'open' : ''}>
        <Brand t={t} wordmark />
        <div className="nav-label">{roleLabel}</div>
        {user && user.roles.length > 1 && (
          <div className="role-switcher">
            <label htmlFor="role-switcher">{t.switchRole}</label>
            <select id="role-switcher" value={role}
              onChange={(e) => ctx.switchRole(e.target.value)}>
              {user.roles.map((r) => (
                <option key={r} value={r}>{roleName(r, t)}</option>
              ))}
            </select>
          </div>
        )}
        {menu.map(([p, icon, label]) => (
          <button type="button" key={p} className={`nav ${page === p ? 'active' : ''}`}
            aria-current={page === p ? 'page' : undefined}
            onClick={() => ctx.go(p)}>
            <Icon name={icon} />{t[label]}
          </button>
        ))}
        <div className="spacer" />
        <div className="nav-label">{t.profile}</div>
        <button type="button" className="nav" onClick={() => openProfile(ctx, signOut)}>
          <Icon name="family" />{t.profile}
        </button>
        <button type="button" className="nav" onClick={toggleLang}>
          <Icon name="search" />{t.langToggle}
        </button>
        <button type="button" className="nav" onClick={signOut}>
          <Icon name="logout" />{t.signOut}
        </button>
        <button type="button" className="nav mobile" onClick={() => setSidebarOpen(false)}>{t.close}</button>
      </aside>

      <div className="workspace">
        <header className="topbar">
          <div className="row">
            <button type="button" className="mobile icon-btn" aria-label={t.menuLabel}
              aria-expanded={sidebarOpen}
              onClick={() => setSidebarOpen(!sidebarOpen)}>
              <Icon name="menu" size={23} />
            </button>
            <strong>{pageTitle}</strong>
          </div>
          <div className="row">
            <button type="button" className="icon-btn" aria-label={t.notifications} onClick={() => ctx.go('notifications')}>
              <Icon name="bell" />
              {unread > 0 && <span className="badge">{unread}</span>}
            </button>
            <button type="button" className="user" onClick={() => openProfile(ctx, signOut)}>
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
      <nav className="bottom-nav" aria-label={roleLabel}>
        {menu.slice(0, 5).map(([p, icon, label]) => (
          <button type="button" key={p} className={page === p ? 'active' : ''}
            aria-current={page === p ? 'page' : undefined}
            onClick={() => ctx.go(p)}>
            <Icon name={icon} />{t[label]}
          </button>
        ))}
      </nav>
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
          <p className="muted align-start" dir="ltr">{user!.email}</p>
        </div>
        <div className="receipt">{t.accountRole}: {roleLabel}</div>
        <button type="button" className="btn light" onClick={() => ctx.setModal({
          title: t.notificationPreferences, body: <NotificationPreferencesForm ctx={ctx} />
        })}>{t.notificationPreferences}</button>
        <button type="button" className="btn outline" onClick={signOut}>{t.signOut}</button>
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
    const abort = new AbortController();
    void api<{ preferredLanguage: 'ar' | 'en'; emailRemindersEnabled: boolean; emailUpdatesEnabled: boolean }>(
      '/api/notifications/preferences', { signal: abort.signal }).then((p) => {
        setLanguage(p.preferredLanguage); setReminders(p.emailRemindersEnabled); setUpdates(p.emailUpdatesEnabled);
      }).catch(() => { /* keep defaults */ }).finally(() => {
        if (!abort.signal.aborted) setLoaded(true);
      });
    return () => abort.abort();
  }, []);
  async function save() {
    setSaving(true);
    try {
      await put('/api/notifications/preferences', {
        preferredLanguage: language, emailRemindersEnabled: reminders, emailUpdatesEnabled: updates
      });
      ctx.setLang(language);
      ctx.showToast(t.savePreferences);
    } catch (e) { ctx.showToast(errorText(ctx.t, e)); }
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
    <button type="button" className="btn" disabled={saving} onClick={() => void save()}>{t.savePreferences}</button>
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
              <button type="button" className="btn" onClick={() => ctx.go('find')}>{t.bookAppointment}</button>
            )}
          </div>
          {ctx.role === 'Patient' && <PatientVisitStatusBanner ctx={ctx} />}
          <AppointmentList ctx={ctx} list={ctx.appointments} />
        </>
      );
    case 'family': return <FamilyPage ctx={ctx} />;
    case 'history': return <PatientHistoryPage ctx={ctx} />;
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
        ? <Lazy t={t}><ReceptionFollowUpQueue t={t} lang={ctx.lang} clinics={ctx.clinics} showToast={ctx.showToast} refresh={ctx.refresh} /></Lazy>
        : <Dashboard ctx={ctx} />;
    case 'schedules': return <AdminSchedulesPage ctx={ctx} />;
    case 'assignments': return <AdminAssignmentsPage ctx={ctx} />;
    case 'receptionists': return <AdminReceptionistsPage ctx={ctx} />;
    case 'users': return <AdminUsersPage ctx={ctx} />;
    case 'reviews': return <AdminReviewsPage ctx={ctx} />;
    case 'inbox': return <AdminInboxPage ctx={ctx} />;
    case 'auditlogs': return ctx.role === 'PlatformAdmin' ? <Lazy t={t}><AuditLogsPage t={t} lang={ctx.lang} /></Lazy> : null;
    case 'reports': return <ReportsPage ctx={ctx} />;
    default: return <Dashboard ctx={ctx} />;
  }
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
          <div className="between mt-10">
            <span>{t.fee}</span><strong className="amount-big">{money(a.price, t)}</strong>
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
  const [idempotencyKey] = useState(() => newKey(`pay-${a.id}`));
  const [busy, setBusy] = useState(false);
  async function pay() {
    if (busy) return;
    setBusy(true);
    try {
      // One idempotency key per modal session: a retried click never double-charges.
      await post(`/api/appointments/${a.id}/pay-online`, { idempotencyKey });
      ctx.setModal(null);
      ctx.showToast(t.payOnlineSuccess);
      await ctx.refresh();
    } catch (e) {
      setBusy(false);
      ctx.showToast(errorText(ctx.t, e));
      await ctx.refresh();
    }
  }
  return (
    <button type="button" className="btn" disabled={busy} onClick={() => void pay()}>
      <Icon name="money" size={17} /> {t.confirmPay}
    </button>
  );
}

function Dashboard({ ctx }: { ctx: Ctx }) {
  const { t, lang, role, user } = ctx;
  if (role === 'Doctor') return <DoctorWorkspace ctx={ctx} />;
  const today = cairoToday();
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
    action = <button type="button" className="btn white" onClick={() => ctx.go('find')}>
      <Icon name="plus" size={17} /> {t.bookAppointment}</button>;
    description = t.descPatient;
  } else if (role === 'Doctor') {
    stats = (<>
      <Stat title={t.todaysVisits} value={String(current.length)} icon="calendar" />
      <Stat title={t.waiting} value={String(current.filter((x) => x.status === 'CheckedIn').length)} icon="queue" />
      <Stat title={t.inConsultation} value={String(current.filter((x) => x.status === 'InConsultation').length)} icon="doctor" />
      <Stat title={t.completedToday} value={String(current.filter((x) => x.status === 'Completed').length)} icon="check" />
    </>);
    action = <button type="button" className="btn white" onClick={() => ctx.go('queue')}>{t.openQueue}</button>;
    description = t.descDoctor;
  } else if (role === 'Receptionist') {
    stats = (<>
      <Stat title={t.todaysVisits} value={String(current.length)} icon="calendar" />
      <Stat title={t.waiting} value={String(current.filter((x) => x.status === 'CheckedIn').length)} icon="queue" />
      <Stat title={t.cashCollected} value={money(revenue, t)} icon="money" />
      <Stat title={t.completedVisits} value={String(completed.length)} icon="check" />
    </>);
    action = <button type="button" className="btn white" onClick={() => ctx.go('walkin')}>
      <Icon name="plus" size={17} /> {t.newWalkIn}</button>;
    description = t.descReception;
  } else {
    stats = (<>
      <Stat title={t.totalDoctors} value={String(ctx.reports?.totalDoctors ?? new Set(ctx.doctors.map((d) => d.doctorId)).size)} icon="doctor" />
      <Stat title={t.totalClinics} value={String(ctx.reports?.totalClinics ?? ctx.clinics.length)} icon="clinic" />
      <Stat title={t.totalAppointments} value={String(ctx.reports?.totalAppointments ?? a.length)} icon="calendar" />
      <Stat title={t.revenue} value={money(ctx.reports?.revenue ?? revenue, t)} icon="money" />
    </>);
    action = <button type="button" className="btn white" onClick={() => ctx.go('reports')}>{t.viewReports}</button>;
    description = t.descAdmin;
  }

  const first = user!.fullName.replace(/^د\.\s*/, '').split(' ')[0];
  const roleLabel = role === 'Patient' ? t.patient : role === 'Doctor' ? t.doctor
    : role === 'Receptionist' ? t.receptionist : t.admin;
  return (
    <div className={`dashboard-page ${role === 'Patient' ? 'patient-dashboard' : ''}`}>
      <section className={`hero dashboard-hero ${role.toLowerCase()}-hero`}>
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
        <>
          <section className="card patient-next-card" aria-label={t.upcomingAppointments}>
            <div className="patient-next-copy">
              <span className="eyebrow dark-eyebrow">{t.upcomingAppointments}</span>
              {upcoming[0] ? (
                <>
                  <h2>{fmtDate(upcoming[0].date, lang)} · {fmtTime(upcoming[0].startMinutes, lang)}</h2>
                  <p>{upcoming[0].doctorName} · {upcoming[0].clinicName}</p>
                </>
              ) : (
                <>
                  <h2>{t.noAppointments}</h2>
                  <p>{t.noAppointmentsHint}</p>
                </>
              )}
            </div>
            <div className="row patient-next-actions">
              <button type="button" className="btn" onClick={() => ctx.go('find')}>
                <Icon name="plus" size={17} /> {t.bookAppointment}
              </button>
              <button type="button" className="btn outline" onClick={() => ctx.go('appointments')}>{t.viewAll}</button>
            </div>
          </section>
          <Lazy t={t}><PatientFollowUpsCard t={t} lang={lang} showToast={ctx.showToast} refresh={ctx.refresh} /></Lazy>
        </>
      )}
      <div className="between dashboard-section-heading">
        <h2>{role === 'Patient' ? t.upcomingAppointments : t.todaysAppointments}</h2>
        <button type="button" className="link" onClick={() => ctx.go('appointments')}>{t.viewAll}</button>
      </div>
      <AppointmentList ctx={ctx}
        list={(role === 'Patient' ? upcoming : current).slice(0, 6)} />
      {role === 'Patient' && (
        <>
          <div className="between">
            <h2>{t.exploreDoctors}</h2>
            <button type="button" className="link" onClick={() => ctx.go('find')}>{t.viewAll}</button>
          </div>
          <div className="grid">
            {ctx.doctors.slice(0, 3).map((d) => (
              <DoctorCardView key={`${d.doctorId}-${d.clinicId}`} ctx={ctx} d={d} />
            ))}
          </div>
        </>
      )}
    </div>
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
  const [addendum, setAddendum] = useState('');
  const [busy, setBusy] = useState(false);
  const [wsView, setWsView] = useState<'today' | 'cases'>('today');
  const [briefToken, setBriefToken] = useState(0);
  const [selectedCaseId, setSelectedCaseId] = useState<number | null>(null);
  const chartSectionRef = useRef<HTMLDivElement | null>(null);

  const clinicalErrorText = useCallback((e: unknown, fallback: string) => {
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
    return code && map[code] ? map[code] : errorText(t, e, fallback);
  }, [t]);

  const overviewRequestRef = useRef(0);
  const loadOverview = useCallback(async () => {
    const requestId = ++overviewRequestRef.current;
    setOverviewLoading(true);
    setOverviewError(false);
    try {
      const data = await api<DoctorWorkspaceOverview>('/api/doctor-workspace/overview');
      if (requestId === overviewRequestRef.current) setOverview(data);
    } catch (e) {
      if (requestId !== overviewRequestRef.current) return;
      setOverviewError(true);
      showToast(errorText(t, e, t.overviewFailed));
    } finally {
      if (requestId === overviewRequestRef.current) setOverviewLoading(false);
    }
  }, [showToast, t]);

  useEffect(() => { void loadOverview(); }, [loadOverview]);

  const chartRequestRef = useRef(0);
  const reloadChart = useCallback(async (id: number, selectAppointment?: number | null) => {
    const requestId = ++chartRequestRef.current;
    setChartLoading(true);
    setChartError(false);
    try {
      const chart = await api<DoctorTimeline>(`/api/doctor-workspace/patients/${id}/timeline`);
      // Stale response for a previously selected patient: never apply (H3).
      if (requestId !== chartRequestRef.current || chart.patient.id !== id) return;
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
      if (requestId !== chartRequestRef.current) return;
      setChartError(true);
      setTimeline(null);
      setPatientId(null);
      showToast(clinicalErrorText(e, t.chartUnavailable));
    } finally {
      if (requestId === chartRequestRef.current) setChartLoading(false);
    }
  }, [showToast, clinicalErrorText, t]);

  const activeNote = timeline?.notes.find((n) => n.appointmentId === appointmentId);
  const activeEncounter = timeline?.encounters.find((e) => e.appointmentId === appointmentId);
  const noteEditable = !activeNote || activeNote.status === 'Draft';
  const noteDirty = appointmentId !== null && noteEditable && body !== (activeNote?.body ?? '');
  const dirty = noteDirty || addendum.trim().length > 0 || caseLabel.trim().length > 0;

  useEffect(() => {
    if (!dirty) return;
    const handler = (e: BeforeUnloadEvent) => { e.preventDefault(); e.returnValue = ''; };
    window.addEventListener('beforeunload', handler);
    return () => window.removeEventListener('beforeunload', handler);
  }, [dirty]);

  // PC merge: chart sits below the overview; scroll to it on patient open.
  useEffect(() => {
    if (patientId === null) return;
    const raf = window.requestAnimationFrame(() => {
      chartSectionRef.current?.scrollIntoView({ behavior: 'smooth', block: 'start' });
    });
    return () => window.cancelAnimationFrame(raf);
  }, [patientId]);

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
      showToast(clinicalErrorText(e, t.clinicalSaveFailed));
      return false;
    } finally { setBusy(false); }
  }

  const timeLabel = (iso: string) => cairoDateTime(iso, lang);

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
    } catch (e) { showToast(clinicalErrorText(e, t.noFollowUpSlots)); }
  }

  function openFulfillFollowUp(item: DoctorFollowUp) {
    ctx.setModal({
      title: t.followUpFulfillNext,
      body: <Lazy t={t}><FulfillFollowUpForm t={t} lang={lang} item={item} showToast={showToast}
        onDone={async () => {
          ctx.setModal(null);
          await loadOverview();
          if (patientId !== null) await reloadChart(patientId, appointmentId);
          setBriefToken((n) => n + 1);
        }} /></Lazy>,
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


  const queueCurrent = overview?.queue.current ?? null;
  const queueNext = overview?.queue.next ?? [];
  const overdueFollowUps = overview ? overview.followUps.filter(({ item }) => item.isOverdue) : [];
  const dueTodayFollowUps = overview
    ? overview.followUps.filter(({ item }) => !item.isOverdue && cairoParts(item.dueAtUtc).date === overview.date)
    : [];
  const upcomingFollowUps = overview
    ? overview.followUps.filter(({ item }) => !item.isOverdue && cairoParts(item.dueAtUtc).date !== overview.date)
    : [];

  const openCaseCount = timeline?.cases.filter((c) => c.status !== 'Closed').length ?? 0;
  const activeFollowUpCount = timeline?.followUps.filter((f) =>
    ['NeedsScheduling', 'NeedsRescheduling', 'MissedAppointment', 'Scheduled'].includes(f.status)).length ?? 0;

  return <div className="stack doctor-workspace">
    <section className="hero dashboard-hero doctor-hero">
      <div className="hero-content"><div className="eyebrow">{overview ? fmtDate(overview.date, lang) : ''} · {t.doctor}</div>
        <h1>{t.clinicalWorkspace}</h1><p>{t.clinicalPrivacy}</p>
        <div className="row doctor-hero-actions">
          <button type="button" className="btn white" onClick={() => ctx.go('queue')}>
            <Icon name="queue" size={16} /> {t.openQueue}
          </button>
          <button type="button" className="btn hero-ghost" onClick={() => void loadOverview()} disabled={overviewLoading}>
            {t.wsRefresh}
          </button>
        </div>
      </div><div className="hero-art"><Icon name="doctor" size={92} /></div>
    </section>
    <div className="stats doctor-stat-grid">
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
      <Lazy t={t}><DoctorCaseRegistry t={t} lang={lang} showToast={showToast}
        onOpenPatient={openPatient}
        onRefreshWorkspace={async () => { await loadOverview(); }}
        initialCaseId={selectedCaseId} /></Lazy>
    ) : (<>
    {overviewLoading && !overview ? <div className="card empty" role="status">{t.loading}</div>
      : overviewError && !overview ? <div className="card empty" role="alert"><h3>{t.overviewFailed}</h3>
          <div className="row justify-center">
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

    <div ref={chartSectionRef} id="doctor-patient-chart" className="doctor-chart-anchor">
    {patientId === null ? (
      <div className="card empty"><Icon name="doctor" size={42} />
        <h3>{t.patientTimeline}</h3><p>{t.selectPatientForChart}</p></div>
    ) : chartLoading && !timeline ? (
      <div className="card empty" role="status">{t.loadingChart}</div>
    ) : chartError || !timeline ? (
      <div className="card empty" role="alert"><h3>{t.chartLoadFailed}</h3>
        <div className="row justify-center">
          <button type="button" className="btn small" onClick={() => void reloadChart(patientId)}>{t.wsRetry}</button>
          <button type="button" className="btn small light"
            onClick={() => { setPatientId(null); setChartError(false); }}>{t.closeChart}</button>
        </div>
      </div>
    ) : (
      <section className="card stack patient-chart" aria-label={t.patientTimeline}>
        <div className="between chart-header">
          <div className="chart-patient-heading">
            <div className="avatar big">{initials(timeline.patient.name)}</div>
            <div><h2>{timeline.patient.name}</h2>
              <small>{t.patientTimeline} · {t.timezoneCairo}</small></div>
          </div>
          <div className="row">
            <button type="button" className="btn small outline" disabled={busy || chartLoading}
              onClick={() => { if (confirmDiscard()) void reloadChart(patientId, appointmentId); }}>{t.wsRefresh}</button>
            <button type="button" className="btn small light" onClick={closeChart}>{t.closeChart}</button>
          </div>
        </div>
        {patientId !== null && (
          <Lazy t={t}><PreVisitBriefCard t={t} lang={lang} patientId={patientId} refreshToken={briefToken} /></Lazy>
        )}
        <div className="chart-summary-strip" aria-label={t.patientTimeline}>
          <div><strong>{timeline.encounters.length}</strong><span>{t.visitHistory}</span></div>
          <div><strong>{openCaseCount}</strong><span>{t.openCases}</span></div>
          <div><strong>{activeFollowUpCount}</strong><span>{t.openFollowUps}</span></div>
        </div>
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
            <div className="encounter-list history-rail">
              {timeline.encounters.map((e) => (
                <button type="button" key={e.appointmentId}
                  className={`card encounter ${appointmentId === e.appointmentId ? 'active' : ''}`}
                  aria-pressed={appointmentId === e.appointmentId}
                  onClick={() => selectEncounter(e.appointmentId)}>
                  <strong>{fmtDate(e.date, lang)} · {fmtTime(e.startMinutes, lang)}</strong><br />
                  <small>{e.clinicName} · {statusName(e.status, lang)}</small>
                  {e.reason && <span className="encounter-reason"><strong>{t.visitReasonLabel}</strong> {e.reason}</span>}
                </button>
              ))}
            </div>
          )}
          {!activeEncounter ? <p className="muted">{t.noNotes}</p> : (
            <div className="grid two chart-panels patient-chart-grid">
              <div className="stack clinical-note-panel">
                <div className="between">
                  <h3>{t.clinicalNote}</h3>
                  <span className={`badge ${activeNote?.status === 'Finalized' ? '' : 'warn'}`} role="status" aria-live="polite">
                    {activeNote?.status === 'Finalized' ? t.noteFinal : noteDirty ? t.noteUnsaved : activeNote ? t.noteSaved : t.noteNew}
                  </span>
                </div>
                <small>{fmtDate(activeEncounter.date, lang)} · {fmtTime(activeEncounter.startMinutes, lang)} · {activeEncounter.clinicName}</small>
                {activeEncounter.reason ? (
                  <p className="history-reason clinical-visit-reason"><strong>{t.visitReasonLabel}</strong> {activeEncounter.reason}</p>
                ) : (
                  <p className="muted clinical-visit-reason">{t.visitReasonNotProvided}</p>
                )}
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
              <div className="stack clinical-meta-panel">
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
            <Lazy t={t}><VisitWrapUpPanel t={t} lang={lang} doctorId={timeline.doctorId ?? overview?.doctorId ?? 0}
              clinicId={activeEncounter.clinicId} appointmentId={activeEncounter.appointmentId}
              cases={timeline.cases} followUps={timeline.followUps}
              noteExists={!!activeNote} noteEditable={noteEditable}
              noteStatus={activeNote?.status ?? null} noteBody={body} noteVersion={version}
              showToast={showToast}
              onDone={async () => {
                await loadOverview();
                if (patientId !== null) await reloadChart(patientId, appointmentId);
                setBriefToken((n) => n + 1);
              }} /></Lazy>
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
                <Lazy t={t}><FollowUpComposer t={t} lang={lang} appointmentId={appointmentId} caseId={followCaseId}
                  doctorId={timeline.doctorId ?? overview?.doctorId ?? 0} clinicId={activeEncounter.clinicId}
                  showToast={showToast}
                  onCreated={async () => {
                    await loadOverview();
                    if (patientId !== null) await reloadChart(patientId, appointmentId);
                    setBriefToken((n) => n + 1);
                  }} /></Lazy>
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
    </div>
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
      <Lazy t={t}><SlotPicker t={t} lang={lang} slots={slots} selected={selected} onSelect={setSelected} /></Lazy>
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
    ctx.showToast(errorText(ctx.t, e));
  }
}

function AppointmentActions({ ctx, a }: { ctx: Ctx; a: Appointment }) {
  const { t, role } = ctx;
  const today = cairoToday();
  const [busy, setBusy] = useState(false);
  const buttons: React.ReactNode[] = [];
  const transition = (label: string, status: string, style = '') => (
    <button type="button" key={status + label} className={`btn small ${style}`} disabled={busy}
      onClick={() => {
        if (busy) return;
        if (status === 'Cancelled'
          && !window.confirm(`${t.confirmCancel}\n${a.patientName} · ${a.doctorName}`)) return;
        if (status === 'NoShow'
          && !window.confirm(`${t.confirmNoShow}\n${a.patientName}`)) return;
        setBusy(true);
        void act(ctx, () => post(`/api/appointments/${a.id}/status`, { status }))
          .finally(() => setBusy(false));
      }}>{label}</button>
  );

  if (role === 'Patient') {
    if (a.status === 'Pending' && a.paymentStatus === 'Pending') {
      if (ctx.onlinePaymentsEnabled) {
        buttons.push(
          <button type="button" key="pay-online" className="btn small"
            onClick={() => openPayOnline(ctx, a)}>{t.payNow}</button>);
      }
      buttons.push(transition(t.cancel, 'Cancelled', 'danger'));
    }
    if (a.status === 'Confirmed' && !a.hasCapturedFunds) {
      buttons.push(transition(t.cancel, 'Cancelled', 'danger'));
      const doctor = ctx.doctors.find((d) => d.doctorId === a.doctorId && d.clinicId === a.clinicId);
      if (doctor) {
        buttons.push(
          <button type="button" key="reschedule" className="btn small outline"
            onClick={() => openBooking(ctx, doctor, a)}>{t.reschedule}</button>);
      }
    }
    if (a.date === today && ['CheckedIn', 'InConsultation'].includes(a.status)) {
      buttons.push(
        <button type="button" key="track-turn" className="btn small"
          onClick={() => ctx.go('queue')}>{t.trackTurn}</button>);
    }
    if (a.status === 'Completed' && !a.rating) {
      buttons.push(
        <button type="button" key="review" className="btn small"
          onClick={() => openReview(ctx, a)}>{t.review}</button>);
    }
    if (a.rating) buttons.push(<span key="rating" className="rating">★ {a.rating}</span>);
  }
  if (role === 'Receptionist') {
    if (a.status === 'Pending') {
      buttons.push(
        <button type="button" key="cash" className="btn light small"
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
        <button type="button" key="cash" className="btn light small"
          onClick={() => openCash(ctx, a)}>{t.collectCash}</button>);
    }
  }
  if (role === 'Doctor' && a.date === today) {
    if (a.status === 'CheckedIn') buttons.push(transition(t.startVisit, 'InConsultation'));
    if (a.status === 'InConsultation') buttons.push(transition(t.complete, 'Completed'));
  }
  if (buttons.length === 0) {
    buttons.push(
      <button type="button" key="details" className="btn small outline"
        onClick={() => openDetails(ctx, a)}>{t.details}</button>);
  }
  return <>{buttons}</>;
}

function PatientVisitStatusBanner({ ctx }: { ctx: Ctx }) {
  const { t, lang } = ctx;
  const active = ctx.appointments.find((a) => a.date === cairoToday() &&
    ['CheckedIn', 'InConsultation'].includes(a.status));
  if (!active) return null;
  return (
    <section className="card live-visit-banner" aria-live="polite">
      <div className="live-visit-icon"><Icon name="queue" size={22} /></div>
      <div className="live-visit-copy">
        <span className="eyebrow dark-eyebrow">{t.trackTurn}</span>
        <h2>{active.doctorName}</h2>
        <p>{active.clinicName} · {fmtTime(active.startMinutes, lang)} · {t.ticket} #{active.queueNumber ?? '—'}</p>
      </div>
      <div className="row live-visit-actions">
        <span className={`badge ${active.status}`}>{statusName(active.status, lang)}</span>
        <button type="button" className="btn" onClick={() => ctx.go('queue')}>{t.trackTurn}</button>
      </div>
    </section>
  );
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
        {ctx.role === 'Patient' && a.date === cairoToday() && ['CheckedIn', 'InConsultation'].includes(a.status) && (
          <button type="button" className="btn" onClick={() => { ctx.setModal(null); ctx.go('queue'); }}>
            <Icon name="queue" size={17} /> {t.trackTurn}
          </button>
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
        <button type="button" className="btn"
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
        <label htmlFor="fld-app-6">{t.rating}</label>
        <select id="fld-app-6" value={rating} onChange={(e) => setRating(Number(e.target.value))}>
          {[5, 4, 3, 2, 1].map((n) => (
            <option key={n} value={n}>{'★'.repeat(n)} · {n}/5</option>
          ))}
        </select>
      </div>
      <div>
        <label htmlFor="fld-app-7">{t.comment}</label>
        <textarea id="fld-app-7" maxLength={1000} rows={4} value={comment}
          onChange={(e) => setComment(e.target.value)}
          placeholder={t.commentPlaceholder} />
      </div>
      <button type="submit" className="btn">{t.submitReview}</button>
    </form>
  );
}

function PatientHistoryPage({ ctx }: { ctx: Ctx }) {
  const { t, lang } = ctx;
  const [selectedId, setSelectedId] = useState<number | null>(ctx.patients[0]?.id ?? null);
  const [history, setHistory] = useState<PatientHistory | null>(null);
  const [loading, setLoading] = useState(true);
  const [failed, setFailed] = useState(false);

  const showToast = ctx.showToast;
  const requestRef = useRef(0);
  const load = useCallback(async (id: number | null) => {
    const requestId = ++requestRef.current;
    setLoading(true); setFailed(false);
    try {
      const query = id ? `?patientId=${id}` : '';
      const result = await api<PatientHistory>(`/api/patients/history${query}`);
      // Ignore stale responses and identity mismatches (H3).
      if (requestId !== requestRef.current) return;
      if (id != null && result.patient && result.patient.id !== id) return;
      setHistory(result);
      if (result.patient) setSelectedId(result.patient.id);
    } catch (e) {
      if (requestId !== requestRef.current) return;
      setFailed(true);
      showToast(errorText(t, e, t.patientHistoryUnavailable));
    } finally {
      if (requestId === requestRef.current) setLoading(false);
    }
  }, [showToast, t]);

  useEffect(() => { void load(selectedId); }, [load, selectedId]);

  const noteByAppointment = new Map((history?.notes ?? []).map((note) => [note.appointmentId, note]));
  return (
    <div className="patient-history-page stack">
      <div className="between history-page-heading">
        <div>
          <span className="eyebrow dark-eyebrow">{t.patientTimeline}</span>
          <h1>{t.visitHistory}</h1>
          <p className="muted">{t.patientHistoryHint}</p>
        </div>
        {ctx.patients.length > 1 && (
          <label className="history-patient-picker">{t.patientName}
            <select value={selectedId ?? ''} onChange={(e) => setSelectedId(Number(e.target.value))}>
              {ctx.patients.map((p) => <option key={p.id} value={p.id}>{p.fullName}</option>)}
            </select>
          </label>
        )}
      </div>
      {loading && !history ? <div className="card empty" role="status">{t.loadingChart}</div>
        : failed || !history || !history.patient ? (
          <div className="card empty" role="alert"><h3>{t.patientHistoryUnavailable}</h3>
            <button type="button" className="btn small" onClick={() => void load(selectedId)}>{t.wsRetry}</button>
          </div>
        ) : (
          <>
            <div className="history-overview-grid">
              <section className="card history-profile-card">
                <div className="avatar big">{initials(history.patient.fullName)}</div>
                <div><h2>{history.patient.fullName}</h2>
                  <p className="muted">{history.patient.relationshipType ?? t.patient}</p></div>
              </section>
              <section className="card chart-summary-strip history-stat-card">
                <div><strong>{history.encounters.length}</strong><span>{t.visitHistory}</span></div>
                <div><strong>{history.notes.length}</strong><span>{t.clinicalNote}</span></div>
                <div><strong>{history.followUps.filter((f) => !['Completed', 'Cancelled'].includes(f.status)).length}</strong><span>{t.openFollowUps}</span></div>
              </section>
            </div>
            <div className="history-content-grid">
              <section className="card stack patient-history-timeline">
                <div className="between"><div><h2>{t.visitHistory}</h2><small className="muted">{t.patientTimeline}</small></div>
                  <button type="button" className="btn small outline" onClick={() => void load(selectedId)}>{t.wsRefresh}</button></div>
                {history.encounters.length === 0 ? <p className="muted">{t.noEncounters}</p> : history.encounters.map((visit) => {
                  const note = noteByAppointment.get(visit.appointmentId);
                  return <article className="history-entry" key={visit.appointmentId}>
                    <div className="history-entry-marker" aria-hidden="true" />
                    <div className="history-entry-body">
                      <div className="between wrap-row">
                        <div><strong>{fmtDate(visit.date, lang)} · {fmtTime(visit.startMinutes, lang)}</strong>
                          <p className="muted">{visit.doctorName} · {visit.clinicName}</p></div>
                        <span className="badge Completed">{statusName(visit.status, lang)}</span>
                      </div>
                      {visit.reason && <p className="history-reason">{visit.reason}</p>}
                      {note ? <div className="history-note">
                        <div className="between"><strong>{t.clinicalNote}</strong><small>{fmtDate(note.finalizedAtUtc.slice(0, 10), lang)}</small></div>
                        <p className="wrap-text">{note.body}</p>
                        {note.addenda.length > 0 && <small className="muted">{t.addendumHistory}: {note.addenda.length}</small>}
                      </div> : <p className="muted history-no-note">{t.noNotes}</p>}
                    </div>
                  </article>;
                })}
              </section>
              <section className="card stack history-followups">
                <div><h2>{t.openFollowUps}</h2><small className="muted">{t.followUpSelfHint}</small></div>
                {history.followUps.length === 0 ? <p className="muted">{t.noFollowUps}</p> : history.followUps.map((followUp) => (
                  <div className="receipt stack tight" key={followUp.id}>
                    <div className="between wrap-row"><strong>{cairoDateTime(followUp.dueAtUtc, lang)}</strong>
                      <span className={`badge ${followUpBadge(followUp.status)}`}>{followUpLabel(followUp.status, t)}</span></div>
                    <p className="wrap-text">{followUp.plan}</p>
                    <small className="muted">{followUp.doctorName} · {followUp.clinicName}</small>
                    {followUp.bookedAppointmentId && <small>{t.bookedAppointment} #{followUp.bookedAppointmentId}</small>}
                  </div>
                ))}
                <button type="button" className="btn light" onClick={() => ctx.go('appointments')}>{t.appointments}</button>
              </section>
            </div>
          </>
        )}
    </div>
  );
}

function FamilyPage({ ctx }: { ctx: Ctx }) {
  const { t } = ctx;
  return (
    <>
      <div className="between">
        <h1>{t.family}</h1>
        <button type="button" className="btn" onClick={() => ctx.setModal({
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
            <button type="button" className="btn light" onClick={() => ctx.go('find')}>{t.bookAppointment}</button>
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
      <div><label htmlFor="fld-app-8">{t.relationship}</label>
        <select id="fld-app-8" value={relationshipType} onChange={(e) => setRelationshipType(e.target.value)}>
          <option value="Son">{t.son}</option>
          <option value="Daughter">{t.daughter}</option>
        </select></div>
      <button type="submit" className="btn">{t.save}</button>
    </form>
  );
}

function QueuePage({ ctx }: { ctx: Ctx }) {
  // Split so hooks order never depends on role (M12).
  if (ctx.role === 'Patient') return <PatientQueueDashboard ctx={ctx} />;
  return <StaffQueuePage ctx={ctx} />;
}

function ConnectionStatus({ t, status, onRetry }: {
  t: Dict; status: QueueConnectionStatus; onRetry: () => void;
}) {
  const label = status === 'Connected' ? t.connectionLive
    : status === 'Reconnecting' ? t.connectionReconnecting : t.connectionOffline;
  return (
    <p className="muted connection-status" role="status">
      <span aria-hidden="true">{status === 'Connected' ? '● ' : '○ '}</span>{label}
      {status !== 'Connected' && (
        <button type="button" className="btn small light" onClick={onRetry}>
          {t.retryConnection}
        </button>
      )}
    </p>
  );
}

function StaffQueuePage({ ctx }: { ctx: Ctx }) {
  const { t } = ctx;
  const today = cairoToday();
  const list = ctx.appointments
    .filter((a) => a.date === today && ['Confirmed', 'CheckedIn', 'InConsultation'].includes(a.status))
    .sort((x, y) => x.sessionId - y.sessionId || (x.queueNumber ?? 0) - (y.queueNumber ?? 0));
  const sessionIds = Array.from(new Set(list.map((a) => a.sessionId)));
  const [snapshots, setSnapshots] = useState<QueueSnapshot[]>([]);
  const [loading, setLoading] = useState(true);
  const [error, setError] = useState(false);
  const sessionKey = sessionIds.join(',');
  const refreshSnapshots = useCallback(async () => {
    const ids = sessionKey ? sessionKey.split(',').map(Number) : [];
    // allSettled: one failing session must not blank the others (M12);
    // snapshots are runtime-validated at the boundary (M14).
    const results = await Promise.allSettled(ids.map(async (id) =>
      parseQueueSnapshot(await api<unknown>(`/api/queues/sessions/${id}`))));
    const rows = results
      .filter((r): r is PromiseFulfilledResult<QueueSnapshot> => r.status === 'fulfilled')
      .map((r) => r.value);
    setSnapshots((prev) => {
      const failedIds = new Set(ids.filter((id) => !rows.some((r) => r.doctorSessionId === id)));
      const kept = prev.filter((q) => failedIds.has(q.doctorSessionId));
      return [...rows, ...kept].sort((a, b) => a.doctorSessionId - b.doctorSessionId);
    });
    setError(results.some((r) => r.status === 'rejected'));
    setLoading(false);
  }, [sessionKey]);
  useEffect(() => {
    void refreshSnapshots();
    const interval = window.setInterval(() => void refreshSnapshots(), 30000);
    const visible = () => { if (document.visibilityState === 'visible') void refreshSnapshots(); };
    document.addEventListener('visibilitychange', visible);
    return () => { window.clearInterval(interval); document.removeEventListener('visibilitychange', visible); };
  }, [refreshSnapshots]);
  const refreshTimer = useRef<number | undefined>(undefined);
  const scheduleRefresh = useCallback(() => {
    // Coalesce bursts of SignalR events into one REST refresh (M12).
    window.clearTimeout(refreshTimer.current);
    refreshTimer.current = window.setTimeout(() => { void refreshSnapshots(); }, 300);
  }, [refreshSnapshots]);
  useEffect(() => () => window.clearTimeout(refreshTimer.current), []);
  const realtime = useQueueRealtime({
    enabled: !!ctx.user,
    sessionIds,
    onStaffUpdate: scheduleRefresh,
    onResync: refreshSnapshots,
  });
  const active = (snapshot: QueueSnapshot) => snapshot.entries.find((e) => e.status === 'InConsultation')
    ?? snapshot.entries.find((e) => e.status === 'Called');
  async function queueAction(path: string) {
    try { await post(path, {}); await refreshSnapshots(); }
    catch (e) { ctx.showToast(errorText(ctx.t, e)); }
  }
  return (
    <>
      <div className="between">
        <h1>{t.liveQueue}</h1>
        <button type="button" className="btn light" onClick={() => void refreshSnapshots()}>{t.refreshQueue}</button>
      </div>
      <ConnectionStatus t={t} status={realtime.status} onRetry={realtime.refresh} />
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
                {snapshot.status === 'NotStarted' && ctx.role !== 'Doctor' && <button type="button" className="btn light" onClick={() => void queueAction(`/api/queues/sessions/${snapshot.doctorSessionId}/open`)}>{t.openQueueState}</button>}
                {snapshot.status === 'Open' && <button type="button" className="btn light" onClick={() => void queueAction(`/api/queues/sessions/${snapshot.doctorSessionId}/pause`)}>{t.pauseQueueState}</button>}
                {snapshot.status === 'Paused' && <button type="button" className="btn light" onClick={() => void queueAction(`/api/queues/sessions/${snapshot.doctorSessionId}/resume`)}>{t.resumeQueueState}</button>}
                {snapshot.status === 'Open' && !serving && snapshot.entries.some((entry) => entry.status === 'Waiting') && <button type="button" className="btn" onClick={() => void queueAction(`/api/queues/sessions/${snapshot.doctorSessionId}/call-next`)}>{t.callNext}</button>}
                {serving?.status === 'Called' && ctx.role === 'Doctor' && <button type="button" className="btn" onClick={() => void queueAction(`/api/queues/entries/${serving.id}/start`)}>{t.startVisit}</button>}
                {serving?.status === 'InConsultation' && ctx.role === 'Doctor' && <button type="button" className="btn" onClick={() => void queueAction(`/api/queues/entries/${serving.id}/complete`)}>{t.complete}</button>}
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
  return t.unknownStatus;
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

  const devicesRequestRef = useRef(0);
  const loadDevices = useCallback(async () => {
    const requestId = ++devicesRequestRef.current;
    try {
      const rows = await api<QueueDisplayDeviceRow[]>(`/api/queues/sessions/${sessionId}/displays`);
      if (requestId !== devicesRequestRef.current) return;
      setDevices(rows);
      setError('');
    } catch {
      if (requestId !== devicesRequestRef.current) return;
      setError(t.displayLoadFailed);
    } finally {
      if (requestId === devicesRequestRef.current) setLoading(false);
    }
  }, [sessionId, t.displayLoadFailed]);

  useEffect(() => {
    if (!open) return;
    setLoading(true);
    void loadDevices();
  }, [open, loadDevices]);

  async function createPairing(event: React.FormEvent) {
    event.preventDefault();
    if (working) return;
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
  const visits = ctx.appointments.filter((a) => a.date === cairoToday() && ['CheckedIn', 'InConsultation'].includes(a.status));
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
      if (row.appointmentId !== appointment.id || !row.waitEstimate
        || typeof row.waitEstimate.queueVersion !== 'number') return;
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
  const realtime = useQueueRealtime({
    enabled: !!ctx.user, appointmentId: appointment.id,
    onPatientUpdate: () => { void refresh(); }, onResync: refresh,
  });
  return <section className="card" aria-live="polite">
    <div className="between"><div><h2>{appointment.doctorName}</h2><p className="muted">{appointment.clinicName} · {t.ticket} #{data?.ticketNumber ?? appointment.queueNumber ?? '—'}</p></div>
      <button type="button" className="btn light" onClick={() => void refresh()}>{t.refreshQueue}</button></div>
    <ConnectionStatus t={t} status={realtime.status} onRetry={realtime.refresh} />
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
  return status === 'Open' ? t.open : t.unknownStatus;
}

function queueEntryLabel(status: string, t: Dict): string {
  if (status === 'Waiting') return t.waiting;
  if (status === 'InConsultation') return t.inConsultation;
  if (status === 'Called') return t.called;
  if (status === 'Completed') return t.completedToday;
  return t.unknownStatus;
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
        <button type="button" className="btn light"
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
      ctx.showToast(errorText(ctx.t, e));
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
            <button type="button" className="btn light" disabled={syncing} onClick={() => void sync()}>
              {t.syncSessions}
            </button>
            <button type="button" className="btn" onClick={() => ctx.setModal({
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
  const [date, setDate] = useState(cairoToday());
  const [startTime, setStartTime] = useState('09:00');
  const [endTime, setEndTime] = useState('13:00');
  return (
    <form onSubmit={(e) => {
      e.preventDefault();
      const [doctorID, clinicID] = assignment.split(',').map(Number);
      void act(ctx, () => post('/api/admin/sessions',
        { doctorID, clinicID, date, startTime, endTime }), t.save);
    }}>
      <div><label htmlFor="fld-app-9">{t.doctorAndClinic}</label>
        <select id="fld-app-9" value={assignment} onChange={(e) => setAssignment(e.target.value)}>
          {ctx.doctors.map((d) => (
            <option key={`${d.doctorId}-${d.clinicId}`} value={`${d.doctorId},${d.clinicId}`}>
              {d.doctorName} — {d.clinicName}
            </option>
          ))}
        </select></div>
      <div><label htmlFor="fld-app-10">{t.sessionDate}</label>
        <input id="fld-app-10" required type="date" value={date} onChange={(e) => setDate(e.target.value)} /></div>
      <div><label htmlFor="fld-app-11">{t.startTime}</label>
        <input id="fld-app-11" required type="time" value={startTime} onChange={(e) => setStartTime(e.target.value)} /></div>
      <div><label htmlFor="fld-app-12">{t.endTime}</label>
        <input id="fld-app-12" required type="time" value={endTime} onChange={(e) => setEndTime(e.target.value)} /></div>
      <button type="submit" className="btn">{t.save}</button>
    </form>
  );
}

function useFetch<T>(path: string, ctx: Ctx) {
  const [data, setData] = useState<T | null>(null);
  const [version, setVersion] = useState(0);
  const toastRef = useRef(ctx.showToast);
  const dictRef = useRef(ctx.t);
  useEffect(() => { toastRef.current = ctx.showToast; dictRef.current = ctx.t; });
  useEffect(() => {
    const abort = new AbortController();
    api<T>(path, { signal: abort.signal })
      .then((r) => setData(r))
      .catch((e) => {
        if (e instanceof DOMException && e.name === 'AbortError') return;
        toastRef.current(errorText(dictRef.current, e));
      });
    return () => abort.abort();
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
      ctx.showToast(errorText(ctx.t, e));
    }
  }
  return (
    <>
      <div className="between">
        <h1>{t.doctors}</h1>
        <div className="row">
          <button type="button" className="btn outline" onClick={() => ctx.setModal({
            title: t.addSpecialization, body: <SpecializationForm ctx={ctx} />,
          })}>{t.addSpecialization}</button>
          <button type="button" className="btn" onClick={() => ctx.setModal({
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
                  <td className="align-start" dir="ltr">{d.email}</td>
                  <td className="align-start" dir="ltr">{d.phone}</td>
                  <td><span className={`badge ${d.isActive ? '' : 'inactive'}`}>
                    {d.isActive ? t.active : t.inactive}</span></td>
                  <td>
                    <button type="button" className={`btn small ${d.isActive ? 'danger' : 'light'}`}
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
      <div><label htmlFor="fld-app-13">{t.fullName}</label>
        <input id="fld-app-13" required value={form.fullName} onChange={set('fullName')} /></div>
      <div><label htmlFor="fld-app-14">{t.email}</label>
        <input autoComplete="email" id="fld-app-14" required type="email" value={form.email} onChange={set('email')} dir="ltr" /></div>
      <div><label htmlFor="fld-app-15">{t.phone}</label>
        <input autoComplete="tel" id="fld-app-15" required type="tel" value={form.phone} onChange={set('phone')} /></div>
      <div><label htmlFor="fld-app-16">{t.doctorPasswordHint}</label>
        <input autoComplete="new-password" id="fld-app-16" type="password" required minLength={12} maxLength={256} value={form.password} onChange={set('password')} /></div>
      <div><label htmlFor="fld-app-17">{t.subtitle}</label>
        <input id="fld-app-17" value={form.subtitle} onChange={set('subtitle')} /></div>
      <div><label htmlFor="fld-app-18">{t.specialty}</label>
        <select id="fld-app-18" value={form.specializationID} onChange={set('specializationID', true)}>
          {ctx.specs.map((s) => (
            <option key={s.id} value={s.id}>{specialtyName(s.name, lang)}</option>
          ))}
        </select></div>
      <div><label htmlFor="fld-app-19">{t.clinic}</label>
        <select id="fld-app-19" value={form.clinicID} onChange={set('clinicID', true)}>
          {ctx.clinics.map((c) => <option key={c.id} value={c.id}>{c.name}</option>)}
        </select></div>
      <div><label htmlFor="fld-app-20">{t.price}</label>
        <input id="fld-app-20" required type="number" min={0} value={form.price} onChange={set('price', true)} /></div>
      <div><label htmlFor="fld-app-21">{t.duration}</label>
        <input id="fld-app-21" required type="number" min={5} max={240} value={form.durationMinutes}
          onChange={set('durationMinutes', true)} /></div>
      <button type="submit" className="btn">{t.save}</button>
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
      <div><label htmlFor="fld-app-22">{t.specializationName}</label>
        <input id="fld-app-22" required value={name} onChange={(e) => setName(e.target.value)} dir="ltr" /></div>
      <button type="submit" className="btn">{t.save}</button>
    </form>
  );
}

function AdminClinics({ ctx }: { ctx: Ctx }) {
  const { t } = ctx;
  return (
    <>
      <div className="between">
        <h1>{t.clinics}</h1>
        <button type="button" className="btn" onClick={() => ctx.setModal({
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
            <button type="button" className="btn secondary" onClick={() => ctx.setModal({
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
    <button type="submit" className="btn" disabled={busy || (!cash && !(online && ctx.onlinePaymentsEnabled))}>{t.save}</button>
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
      <div><label htmlFor="fld-app-23">{t.address}</label>
        <input id="fld-app-23" required value={form.address} onChange={set('address')} /></div>
      <div><label htmlFor="fld-app-24">{t.phone}</label>
        <input autoComplete="tel" id="fld-app-24" type="tel" value={form.phone} onChange={set('phone')} /></div>
      <button type="submit" className="btn">{t.save}</button>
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
        <div className="stack mt-16">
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
  const { t } = ctx;
  const { data, reload } = useFetch<AssignmentRow[]>('/api/admin/assignments', ctx);
  async function toggle(row: AssignmentRow) {
    try {
      await post(`/api/admin/assignments/${row.doctorId}/${row.clinicId}/active`, { isActive: !row.isActive });
      await reload();
      await ctx.refresh();
    } catch (e) {
      ctx.showToast(errorText(ctx.t, e));
    }
  }
  return (
    <>
      <div className="between">
        <h1>{t.assignments}</h1>
        <button type="button" className="btn" onClick={() => ctx.setModal({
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
                      <button type="button" className={`btn small ${a.isActive ? 'danger' : 'light'}`}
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
      ctx.showToast(errorText(t, err));
    } finally {
      setBusy(false);
    }
  }
  return (
    <form onSubmit={submit}>
      <div><label htmlFor="fld-app-25">{t.doctor}</label>
        <select id="fld-app-25" required value={doctorId} onChange={(e) => setDoctorId(e.target.value)}>
          <option value="" disabled>{t.chooseDoctor}</option>
          {(docs ?? []).map((d) => (
            <option key={d.doctorId} value={d.doctorId}>
              {d.fullName} · {specialtyName(d.specialty, lang)}
            </option>
          ))}
        </select></div>
      <div><label htmlFor="fld-app-26">{t.clinic}</label>
        <select id="fld-app-26" required value={clinicId} onChange={(e) => setClinicId(e.target.value)}>
          {ctx.clinics.map((c) => <option key={c.id} value={c.id}>{c.name}</option>)}
        </select></div>
      <div><label htmlFor="fld-app-27">{t.price}</label>
        <input id="fld-app-27" required type="number" min={0} step="0.01" value={price} onChange={(e) => setPrice(e.target.value)} /></div>
      <div><label htmlFor="fld-app-28">{t.duration}</label>
        <input id="fld-app-28" required type="number" min={5} max={240} value={durationMinutes}
          onChange={(e) => setDurationMinutes(e.target.value)} /></div>
      <button type="submit" className="btn" disabled={busy}>{t.save}</button>
    </form>
  );
}

function AdminReceptionistsPage({ ctx }: { ctx: Ctx }) {
  const { t } = ctx;
  const { data, reload } = useFetch<ReceptionistRow[]>('/api/admin/receptionists', ctx);
  async function toggle(r: ReceptionistRow) {
    try {
      await post(`/api/admin/receptionists/${r.id}/active`, { isActive: !r.isActive });
      await reload();
    } catch (e) {
      ctx.showToast(errorText(ctx.t, e));
    }
  }
  return (
    <>
      <div className="between">
        <h1>{t.receptionists}</h1>
        <button type="button" className="btn" onClick={() => ctx.setModal({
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
                  <td className="align-start" dir="ltr">{r.email}</td>
                  <td className="align-start" dir="ltr">{r.phone ?? '—'}</td>
                  <td>{r.clinics.map((c) => <span key={c.clinicId} className="badge outline-badge">{c.clinicName}</span>)}</td>
                  <td><span className={`badge ${r.isActive ? '' : 'inactive'}`}>
                    {r.isActive ? t.active : t.inactive}</span></td>
                  <td>
                    <button type="button" className={`btn small ${r.isActive ? 'danger' : 'light'}`}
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
      ctx.showToast(errorText(t, err));
    } finally {
      setBusy(false);
    }
  }
  return (
    <form onSubmit={submit}>
      <div><label htmlFor="fld-app-29">{t.fullName}</label>
        <input id="fld-app-29" required minLength={2} maxLength={150} value={form.fullName} onChange={set('fullName')} /></div>
      <div><label htmlFor="fld-app-30">{t.email}</label>
        <input autoComplete="email" id="fld-app-30" className="align-start" required type="email" value={form.email} onChange={set('email')} dir="ltr" /></div>
      <div><label htmlFor="fld-app-31">{t.phone}</label>
        <input autoComplete="tel" id="fld-app-31" className="align-start" required type="tel" minLength={7} maxLength={20} value={form.phone} onChange={set('phone')} dir="ltr" /></div>
      <div><label htmlFor="fld-app-32">{t.receptionistPasswordHint}</label>
        <input autoComplete="new-password" id="fld-app-32" type="password" required minLength={12} maxLength={256} value={form.password} onChange={set('password')} dir="ltr" /></div>
      <div><label htmlFor="fld-app-33">{t.clinic}</label>
        <select id="fld-app-33" value={form.clinicID} onChange={set('clinicID', true)}>
          {ctx.clinics.map((c) => <option key={c.id} value={c.id}>{c.name}</option>)}
        </select></div>
      <button type="submit" className="btn" disabled={busy}>{t.save}</button>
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
      ctx.showToast(errorText(ctx.t, e));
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
                  <td className="align-start" dir="ltr">{u.email}</td>
                  <td className="align-start" dir="ltr">{u.phone ?? '—'}</td>
                  <td>{u.roles.map((r) => (
                    <span key={r} className="badge outline-badge me-4">{roleName(r, t)}</span>
                  ))}</td>
                  <td><small>{fmtDateTime(u.createdAt, lang)}</small></td>
                  <td><small>{fmtDateTime(u.lastLoginAt, lang)}</small></td>
                  <td><span className={`badge ${u.isActive ? '' : 'inactive'}`}>
                    {u.isActive ? t.active : t.inactive}</span></td>
                  <td>
                    <button type="button" className={`btn small ${u.isActive ? 'danger' : 'light'}`}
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
      ctx.showToast(errorText(ctx.t, e));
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
                  <td className="comment-cell">{r.comment || '—'}</td>
                  <td><span className={`badge ${r.isVisible ? '' : 'inactive'}`}>
                    {r.isVisible ? t.reviewVisible : t.reviewHidden}</span></td>
                  <td>
                    <button type="button" className={`btn small ${r.isVisible ? 'danger' : 'light'}`}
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
      ctx.showToast(errorText(ctx.t, e));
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
                  <div className="row gap-8">
                    <span>{m.fullName}</span>
                    <small dir="ltr">· {m.email}</small>
                    {m.phone && <small dir="ltr">· {m.phone}</small>}
                  </div>
                </div>
                <div className="row">
                  <small>{fmtDateTime(m.createdAt, lang)}</small>
                  {m.isRead ? <span className="badge inactive">{t.readLabel}</span> : (
                    <button type="button" className="btn small" onClick={() => void markRead(m)}>{t.markRead}</button>
                  )}
                </div>
              </div>
              <p className="pre-wrap">{m.message}</p>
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
      ctx.showToast(errorText(ctx.t, e));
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
      ctx.showToast(errorText(ctx.t, e));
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
      ctx.showToast(errorText(ctx.t, e));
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
          <button type="button" className="btn light" disabled={syncing} onClick={() => void sync()}>{t.syncSessions}</button>
          <button type="button" className="btn" onClick={() => ctx.setModal({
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
                  <td className="align-start" dir="ltr">{s.startTime} – {s.endTime}</td>
                  <td>{s.slotDurationMinutes} {t.minutes}</td>
                  <td>{s.maxPatients ?? '—'}</td>
                  <td>
                    <div className="row">
                      <button type="button" className="btn small outline" onClick={() => ctx.setModal({
                        title: t.editSchedule, body: <ScheduleForm ctx={ctx} initial={s} onSaved={reload} />,
                      })}>{t.edit}</button>
                      <button type="button" className="btn small danger" onClick={() => void removeSchedule(s)}>{t.delete}</button>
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
        <button type="button" className="btn outline" onClick={() => ctx.setModal({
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
                  <td className="align-start" dir="ltr">
                    {ex.startTime && ex.endTime ? `${ex.startTime} – ${ex.endTime}` : '—'}
                  </td>
                  <td>{ex.reason || '—'}</td>
                  <td>
                    <button type="button" className="btn small danger" onClick={() => void removeException(ex)}>{t.delete}</button>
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
      ctx.showToast(errorText(t, err));
    } finally {
      setBusy(false);
    }
  }
  return (
    <form onSubmit={submit}>
      <div><label htmlFor="fld-app-34">{t.doctorAndClinic}</label>
        <select id="fld-app-34" required value={assignment} onChange={(e) => setAssignment(e.target.value)}>
          {options.map((o) => <option key={o.value} value={o.value}>{o.label}</option>)}
        </select></div>
      <div><label htmlFor="fld-app-35">{t.dayOfWeek}</label>
        <select id="fld-app-35" value={dayOfWeek} onChange={(e) => setDayOfWeek(e.target.value)}>
          {days.map((d, i) => <option key={d} value={i}>{d}</option>)}
        </select></div>
      <div className="grid two gap-12">
        <div><label htmlFor="fld-app-36">{t.startTime}</label>
          <input id="fld-app-36" required type="time" value={startTime} onChange={(e) => setStartTime(e.target.value)} /></div>
        <div><label htmlFor="fld-app-37">{t.endTime}</label>
          <input id="fld-app-37" required type="time" value={endTime} onChange={(e) => setEndTime(e.target.value)} /></div>
      </div>
      <div className="grid two gap-12">
        <div><label htmlFor="fld-app-38">{t.slotDuration}</label>
          <input id="fld-app-38" required type="number" min={5} max={240} value={slotDurationMinutes}
            onChange={(e) => setSlotDurationMinutes(e.target.value)} /></div>
        <div><label htmlFor="fld-app-39">{t.maxPatients}</label>
          <input id="fld-app-39" type="number" min={1} value={maxPatients} placeholder="—"
            onChange={(e) => setMaxPatients(e.target.value)} /></div>
      </div>
      <p className="muted">{t.scheduleHint}</p>
      <button type="submit" className="btn" disabled={busy}>{t.save}</button>
    </form>
  );
}

function ExceptionForm({ ctx, onSaved }: { ctx: Ctx; onSaved: () => void }) {
  const { t } = ctx;
  const options = AssignmentSelectOptions(ctx);
  const [assignment, setAssignment] = useState(options[0]?.value ?? '');
  const [date, setDate] = useState(cairoToday());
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
      ctx.showToast(errorText(t, err));
    } finally {
      setBusy(false);
    }
  }
  return (
    <form onSubmit={submit}>
      <div><label htmlFor="fld-app-40">{t.doctorAndClinic}</label>
        <select id="fld-app-40" required value={assignment} onChange={(e) => setAssignment(e.target.value)}>
          {options.map((o) => <option key={o.value} value={o.value}>{o.label}</option>)}
        </select></div>
      <div><label htmlFor="fld-app-41">{t.sessionDate}</label>
        <input id="fld-app-41" required type="date" min={cairoToday()} value={date} onChange={(e) => setDate(e.target.value)} /></div>
      <div><label htmlFor="fld-app-42">{t.exceptionType}</label>
        <select id="fld-app-42" value={type} onChange={(e) => setType(e.target.value as 'off' | 'block' | 'extra')}>
          <option value="off">{t.exceptionDayOff}</option>
          <option value="block">{t.exceptionBlock}</option>
          <option value="extra">{t.exceptionExtra}</option>
        </select></div>
      {type !== 'off' && (
        <div className="grid two gap-12">
          <div><label htmlFor="fld-app-43">{t.startTime}</label>
            <input id="fld-app-43" required type="time" value={startTime} onChange={(e) => setStartTime(e.target.value)} /></div>
          <div><label htmlFor="fld-app-44">{t.endTime}</label>
            <input id="fld-app-44" required type="time" value={endTime} onChange={(e) => setEndTime(e.target.value)} /></div>
        </div>
      )}
      <div><label htmlFor="fld-app-45">{t.reason}</label>
        <input id="fld-app-45" maxLength={300} value={reason} onChange={(e) => setReason(e.target.value)}
          placeholder={t.reasonPlaceholder} /></div>
      <button type="submit" className="btn" disabled={busy}>{t.save}</button>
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
        <button type="button" className="btn light" onClick={() => void ctx.refresh()}>{t.refreshQueue}</button>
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
                  <td className="align-start" dir="ltr">{s.startTime} – {s.endTime}</td>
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
                  <td className="align-start" dir="ltr">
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
                <td className="align-start" dir="ltr">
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
        <select className="width-auto" value={status} aria-label={t.paymentStatus}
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
                      <button type="button" className="btn small danger" onClick={() => ctx.setModal({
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
  const [idempotencyKey] = useState(() => newKey(`refund-${p.paymentId}`));

  async function submit(e: React.FormEvent) {
    e.preventDefault();
    const value = Number(amount);
    if (!Number.isFinite(value) || value <= 0) { ctx.showToast(t.refundAmount); return; }
    setBusy(true);
    try {
      // Same idempotency key across retries of this modal prevents duplicate refunds.
      await post(`/api/admin/payments/${p.paymentId}/refund`, {
        amount: value, idempotencyKey, reason: reason || undefined,
      });
      ctx.setModal(null);
      ctx.showToast(t.refundDone);
      onSaved();
      await ctx.refresh();
    } catch (err) {
      ctx.showToast(errorText(t, err));
    } finally {
      setBusy(false);
    }
  }
  return (
    <form onSubmit={submit}>
      <div className="receipt stack gap-6">
        <div className="between"><span>{t.amount}</span><strong>{money(p.amount, t)}</strong></div>
        <div className="between"><span>{t.refundedAmountShort}</span><span>{money(p.refundedAmount, t)}</span></div>
        <div className="between"><span>{t.refundable}</span><strong>{money(p.refundableAmount, t)}</strong></div>
      </div>
      <div>
        <label htmlFor="fld-app-46">{t.refundAmount}</label>
        <input id="fld-app-46" required type="number" min={0.01} max={p.refundableAmount} step="0.01"
          value={amount} onChange={(e) => setAmount(e.target.value)} dir="ltr" />
        <button type="button" className="link mt-6"
          onClick={() => setAmount(String(p.refundableAmount))}>{t.refundAll}</button>
      </div>
      <div><label htmlFor="fld-app-47">{t.refundReason}</label>
        <input id="fld-app-47" maxLength={300} value={reason} onChange={(e) => setReason(e.target.value)}
          placeholder={t.refundReasonPlaceholder} /></div>
      <button type="submit" className="btn danger" disabled={busy}>{t.confirmRefund}</button>
    </form>
  );
}
