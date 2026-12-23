import { useCallback, useEffect, useRef, useState } from 'react';
import {
  displayRequest,
  getDisplayAuth,
  setDisplayAuth,
  type DisplayAuthState,
  type QueueDisplaySnapshot,
} from './api';
import { dict, type Dict, type Lang } from './i18n';
import { useQueueDisplayRealtime, type DisplayConnectionStatus } from './queueDisplayRealtime';

const LANG_KEY = 'ehgezly-display-lang';
const STALE_AFTER_MS = 45000;

function normalizeCode(value: string): string {
  return value.toUpperCase().replace(/[\s-]/g, '');
}

function queueStateLabel(status: string, t: Dict): string {
  if (status === 'Open') return t.displayQueueOpen;
  if (status === 'Paused') return t.displayQueuePaused;
  if (status === 'Closed') return t.displayQueueClosed;
  return t.displayQueueNotStarted;
}

function queueStateCue(status: string): string {
  if (status === 'Open') return '✓';
  if (status === 'Paused') return '❚❚';
  if (status === 'Closed') return '✕';
  if (status === 'Disconnected') return '⚠';
  return '◷';
}

function entryStateLabel(status: string | null, t: Dict): string {
  if (status === 'Called') return t.called;
  if (status === 'InConsultation') return t.inConsultation;
  return status ? t.unknownStatus : '';
}

function formatClock(ms: number, lang: Lang): string {
  return new Date(ms).toLocaleTimeString(lang === 'ar' ? 'ar-EG' : 'en-GB', {
    hour: '2-digit', minute: '2-digit', second: '2-digit',
  });
}

/**
 * Round 6E standalone waiting-room display (`/display`). It never renders the staff/patient
 * app shell, never reads the staff JWT, and only consumes the privacy-safe display DTO.
 */
export default function QueueDisplayPage() {
  const [lang, setLang] = useState<Lang>(() => {
    try { return localStorage.getItem(LANG_KEY) === 'en' ? 'en' : 'ar'; } catch { return 'ar'; }
  });
  const t = dict[lang];
  const [auth, setAuth] = useState<DisplayAuthState | null>(() => getDisplayAuth());
  const authRef = useRef<DisplayAuthState | null>(auth);
  useEffect(() => { authRef.current = auth; }, [auth]);
  const [data, setData] = useState<QueueDisplaySnapshot | null>(null);
  const [lastSyncedAt, setLastSyncedAt] = useState<number | null>(null);
  const [notice, setNotice] = useState<'revoked' | 'expired' | null>(null);
  const [code, setCode] = useState('');
  const [pairing, setPairing] = useState(false);
  const [pairError, setPairError] = useState('');
  const [online, setOnline] = useState<boolean>(() => (typeof navigator === 'undefined' ? true : navigator.onLine));
  const [status, setStatus] = useState<DisplayConnectionStatus>('Disconnected');
  const [isFullscreen, setIsFullscreen] = useState(false);
  const [tick, setTick] = useState(() => Date.now());

  useEffect(() => {
    document.documentElement.lang = lang;
    document.documentElement.dir = lang === 'ar' ? 'rtl' : 'ltr';
    document.title = `${t.brand} — ${t.displayPairButton}`;
    try { localStorage.setItem(LANG_KEY, lang); } catch { /* storage unavailable */ }
  }, [lang, t.brand, t.displayPairButton]);

  useEffect(() => {
    const onOnline = () => { setOnline(true); setTick(Date.now()); };
    const onOffline = () => { setOnline(false); setTick(Date.now()); };
    window.addEventListener('online', onOnline);
    window.addEventListener('offline', onOffline);
    const timer = window.setInterval(() => setTick(Date.now()), 10000);
    const onFs = () => setIsFullscreen(Boolean(document.fullscreenElement));
    document.addEventListener('fullscreenchange', onFs);
    return () => {
      window.removeEventListener('online', onOnline);
      window.removeEventListener('offline', onOffline);
      window.clearInterval(timer);
      document.removeEventListener('fullscreenchange', onFs);
    };
  }, []);

  // Restore non-secret metadata through the HttpOnly cookie; never read a display credential.
  useEffect(() => {
    let active = true;
    void displayRequest<DisplayAuthState>('/api/display/session').then((session) => {
      if (!active || authRef.current) return;
      setDisplayAuth(session);
      setAuth(session);
    }).catch(() => { /* An unpaired TV stays on the pairing screen. */ });
    return () => { active = false; };
  }, []);

  // Changing/clearing the token or session always clears any previously displayed clinic data.
  const authSession = auth?.sessionId ?? null;
  useEffect(() => {
    setData(null);
    setLastSyncedAt(null);
  }, [authSession]);

  const onSnapshot = useCallback((payload: QueueDisplaySnapshot) => {
    const current = authRef.current;
    if (!current || payload.sessionId !== current.sessionId) return;
    setData(payload);
    setLastSyncedAt(Date.now());
    setTick(Date.now());
    setNotice(null);
  }, []);

  const onAccessDenied = useCallback(async (reason: 'revoked' | 'expired') => {
    // Await the delete so it can never land after a subsequent pairing POST (H5).
    await displayRequest<void>('/api/display/session', { method: 'DELETE' }).catch(() => {});
    setDisplayAuth(null);
    setAuth(null);
    setData(null);
    setLastSyncedAt(null);
    setNotice(reason === 'revoked' ? 'revoked' : 'expired');
  }, []);

  const realtime = useQueueDisplayRealtime({
    sessionId: authSession,
    onSnapshot,
    onStatus: setStatus,
    onAccessDenied,
  });

  async function submitPair(event: React.FormEvent) {
    event.preventDefault();
    setPairError('');
    // Drop the previous same-origin session cookie and data before attempting a new
    // pairing. The DELETE is awaited: if it landed after the pairing POST it would
    // delete the brand-new session cookie (H5).
    setPairing(true);
    await displayRequest<void>('/api/display/session', { method: 'DELETE' }).catch(() => {});
    setDisplayAuth(null);
    setAuth(null);
    setData(null);
    setLastSyncedAt(null);
    setNotice(null);
    const normalized = normalizeCode(code);
    if (normalized.length !== 8) {
      setPairError(t.displayInvalidCode);
      setPairing(false);
      return;
    }
    try {
      const paired = await displayRequest<DisplayAuthState>(
        '/api/display/session',
        { method: 'POST', body: JSON.stringify({ code: normalized }) },
      );
      const next: DisplayAuthState = {
        sessionId: paired.sessionId,
        expiresAtUtc: paired.expiresAtUtc,
      };
      setDisplayAuth(next);
      setAuth(next);
      setCode('');
    } catch {
      setPairError(t.displayInvalidCode);
    } finally {
      setPairing(false);
    }
  }

  async function toggleFullscreen() {
    try {
      if (document.fullscreenElement) await document.exitFullscreen();
      else await document.documentElement.requestFullscreen();
    } catch { /* fullscreen unsupported or denied by browser */ }
  }

  function toggleLang() {
    setLang((current) => (current === 'ar' ? 'en' : 'ar'));
  }

  const effectiveStatus: DisplayConnectionStatus | 'Disconnected' = !online ? 'Disconnected' : status;
  const stale = data != null && (effectiveStatus !== 'Connected' || lastSyncedAt == null ||
    tick - lastSyncedAt > STALE_AFTER_MS);
  let banner = '';
  if (!online) banner = t.displayOffline;
  else if (status === 'Reconnecting') banner = t.displayReconnecting;
  else if (status === 'Disconnected') banner = t.displayOffline;
  else if (stale) banner = t.displayStaleData;

  const brand = (
    <div className="tv-brand">
      <span className="tv-logo" aria-hidden="true">
        <svg viewBox="0 0 24 24" fill="none" stroke="currentColor" strokeWidth="1.8"
          strokeLinecap="round" strokeLinejoin="round" width="34" height="34">
          <path d="M20.8 5.6a5.5 5.5 0 0 0-7.8 0L12 6.7l-1.1-1.1a5.5 5.5 0 0 0-7.8 7.8L12 22l8.8-8.6a5.5 5.5 0 0 0 0-7.8M3 12h5l2-4 3 8 2-4h6" />
        </svg>
      </span>
      <span className="tv-brand-text">{t.brand} <span className="tv-brand-en">{t.brandEn}</span></span>
    </div>
  );

  const controls = (
    <div className="tv-controls">
      <button type="button" className="tv-btn" onClick={toggleLang}>{t.langToggle}</button>
      <button type="button" className="tv-btn" onClick={() => void toggleFullscreen()}>
        {isFullscreen ? t.displayExitFullscreen : t.displayFullscreen}
      </button>
    </div>
  );

  if (!auth) {
    return (
      <main className="tv-display tv-pair-screen">
        <div className="tv-shell tv-pair-shell">
          <header className="tv-header">
            {brand}
            {controls}
          </header>
          <section className="tv-pair-card" aria-labelledby="tv-pair-heading">
            {notice && (
              <div className="tv-alert" role="alert">
                <strong>{notice === 'revoked' ? t.displayAccessRevoked : t.displayExpiredTitle}</strong>
                <span>{t.displayExpiredHint}</span>
              </div>
            )}
            <h1 id="tv-pair-heading">{t.displayPairHeading}</h1>
            <p className="tv-muted">{t.displayPairHelp}</p>
            <form className="tv-pair-form" onSubmit={(e) => void submitPair(e)}>
              <label htmlFor="tv-pair-code">{t.displayEnterCode}</label>
              <input
                id="tv-pair-code"
                className="tv-code-input"
                value={code}
                onChange={(e) => { setCode(e.target.value); if (pairError) setPairError(''); }}
                placeholder="ABCD-EFGH"
                autoComplete="off"
                autoCapitalize="characters"
                spellCheck={false}
                maxLength={16}
                dir="ltr"
                aria-invalid={pairError ? true : undefined}
                aria-describedby={pairError ? 'tv-pair-error' : undefined}
              />
              {pairError && <p id="tv-pair-error" className="tv-form-error" role="alert">{pairError}</p>}
              <button type="submit" className="tv-btn tv-btn-primary tv-btn-wide" disabled={pairing}>
                {pairing ? t.displayConnecting : t.displayPairSubmit}
              </button>
            </form>
            <p className="tv-muted tv-small">{t.displayPairStaffHint}</p>
            <p className="tv-muted tv-small">{t.displayPrivacyNote}</p>
          </section>
        </div>
      </main>
    );
  }

  if (!data) {
    return (
      <main className="tv-display">
        <div className="tv-shell">
          <header className="tv-header">
            {brand}
            {controls}
          </header>
          {banner && (
            <div className="tv-banner" role="status">
              <span aria-hidden="true">⚠ </span><span>{banner}</span>
              <button type="button" className="tv-btn tv-btn-dark" onClick={realtime.retry}>{t.displayRetry}</button>
            </div>
          )}
          <section className="tv-loading" role="status" aria-live="polite">
            <p>{t.displayConnecting}</p>
          </section>
        </div>
      </main>
    );
  }

  const disconnectedState = effectiveStatus !== 'Connected' || stale;
  const stateCode = disconnectedState ? 'Disconnected' : data.queueStatus;
  const queueLabel = disconnectedState ? t.displayQueueDisconnected : queueStateLabel(data.queueStatus, t);
  const incoming = data.currentTicketNumber;
  const entryLabel = entryStateLabel(data.currentEntryStatus, t);

  return (
    <main className="tv-display">
      <div className="tv-shell">
        <header className="tv-header">
          {brand}
          {controls}
        </header>

        <div className="tv-meta">
          <div className="tv-context">
            <span className="tv-clinic">{data.clinicName}</span>
            <span className="tv-sep" aria-hidden="true">•</span>
            <span className="tv-doctor">{data.doctorName}</span>
            {data.roomLabel && (
              <span className="tv-room">{t.displayRoom}: {data.roomLabel}</span>
            )}
          </div>
          <div className="tv-status-group">
            <span className={`tv-state-badge tv-state-${stateCode.toLowerCase()}`} role="status">
              <span aria-hidden="true">{queueStateCue(stateCode === 'Disconnected' ? 'Disconnected' : data.queueStatus)}</span>
              <span>{t.displayQueueState}: {queueLabel}</span>
            </span>
            {lastSyncedAt != null && (
              <span className="tv-updated">{t.displayLastUpdated}: <span dir="ltr">{formatClock(lastSyncedAt, lang)}</span></span>
            )}
          </div>
        </div>

        {banner && (
          <div className="tv-banner" role="status">
            <span aria-hidden="true">⚠ </span><span>{banner}</span>
            <button type="button" className="tv-btn tv-btn-dark" onClick={realtime.retry}>{t.displayRetry}</button>
          </div>
        )}

        <div className="tv-main">
          <section className="tv-card tv-serving" aria-live="polite" aria-label={t.displayNowServing}>
            <h2 className="tv-label">{t.displayNowServing}</h2>
            {incoming != null ? (
              <>
                <div className="tv-ticket" dir="ltr">#{incoming}</div>
                {entryLabel && (
                  <div className={`tv-entry-state${data.currentEntryStatus === 'Called' ? ' is-called' : ''}`}>
                    <span aria-hidden="true">{data.currentEntryStatus === 'Called' ? '◉' : '▶'}</span>
                    <span>{entryLabel}</span>
                  </div>
                )}
              </>
            ) : (
              <div className="tv-idle">
                <div className="tv-idle-icon" aria-hidden="true">☺</div>
                <p className="tv-idle-title">{t.displayNoServing}</p>
                <p className="tv-muted">{t.displayIdleHint}</p>
              </div>
            )}
          </section>

          <section className="tv-card tv-upcoming" aria-label={t.displayUpcoming}>
            <h2 className="tv-label">{t.displayUpcoming}</h2>
            {data.upcomingTicketNumbers.length > 0 ? (
              <ol className="tv-upcoming-list">
                {data.upcomingTicketNumbers.map((ticket) => (
                  <li key={ticket} className="tv-upcoming-ticket" dir="ltr">#{ticket}</li>
                ))}
              </ol>
            ) : (
              <p className="tv-muted tv-empty">{t.displayNoUpcoming}</p>
            )}
          </section>
        </div>

        <footer className="tv-footer">
          <span>{t.displayPrivacyNote}</span>
          <span>{t.displayNoEta}</span>
        </footer>
      </div>
    </main>
  );
}
