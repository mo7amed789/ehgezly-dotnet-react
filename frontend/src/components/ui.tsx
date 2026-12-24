import { useEffect, useRef } from 'react';
import type { Dict, Lang } from '../i18n';
import { fmtNextAvailable } from '../time';

/** Shared presentational components extracted from App.tsx (M5). */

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
  star: 'M12 3l2.7 5.6 6.1.8-4.4 4.3 1 6.1-5.4-2.9-5.4 2.9 1-6.1L3.2 9.4l6.1-.8z',
  shield: 'M12 3l7 3v6c0 4.5-3 7.5-7 9-4-1.5-7-4.5-7-9V6zM9 12l2 2 4-4',
  wallet: 'M3 7a2 2 0 0 1 2-2h13v3H5a2 2 0 0 0 0 4h16v7H5a2 2 0 0 1-2-2zM17 15.5h.01',
  users: 'M9 11a3.5 3.5 0 1 0 0-7 3.5 3.5 0 0 0 0 7M3 20v-1.5A4.5 4.5 0 0 1 7.5 14h3A4.5 4.5 0 0 1 15 18.5V20M16 4.5a3.5 3.5 0 0 1 0 6.5M18 14.3A4.5 4.5 0 0 1 21 18.5V20',
  settings: 'M12 15a3 3 0 1 0 0-6 3 3 0 0 0 0 6M12 2.5v3M12 18.5v3M2.5 12h3M18.5 12h3M5.3 5.3l2.1 2.1M16.6 16.6l2.1 2.1M18.7 5.3l-2.1 2.1M7.4 16.6l-2.1 2.1',
  file: 'M6 2.5h8L19 7.5v14H6zM14 2.5v5h5M9 13h6M9 17h6',
  chart2: 'M5 20v-6M11 20V6M17 20v-9M3 20h18',
  pin: 'M12 21s-6.5-5.3-6.5-10A6.5 6.5 0 0 1 12 4.5 6.5 6.5 0 0 1 18.5 11c0 4.7-6.5 10-6.5 10zM12 13.5a2.5 2.5 0 1 0 0-5 2.5 2.5 0 0 0 0 5',
  edit: 'M4 20h4L19.5 8.5a2.1 2.1 0 0 0-3-3L5 17zM13.5 6.5l3 3',
  trash: 'M4 7h16M9 7V4h6v3M6 7l1 13h10l1-13M10 11v6M14 11v6',
  eye: 'M2.5 12S6 5.5 12 5.5 21.5 12 21.5 12 18 18.5 12 18.5 2.5 12 2.5 12zM12 15a3 3 0 1 0 0-6 3 3 0 0 0 0 6',
  download: 'M12 3v12M6.5 10L12 15.5 17.5 10M4 20h16',
};

export function Icon({ name, size = 20 }: { name: string; size?: number }) {
  return (
    <svg viewBox="0 0 24 24" fill="none" stroke="currentColor" strokeWidth="1.7"
      strokeLinecap="round" strokeLinejoin="round" width={size} height={size} aria-hidden="true">
      <path d={paths[name] ?? paths.home} />
    </svg>
  );
}

export function Brand({ t, wordmark = false }: { t: Dict; wordmark?: boolean }) {
  if (wordmark) {
    return <div className="brand-wordmark">{t.brand}</div>;
  }
  return (
    <div className="brand">
      <div className="logo"><Icon name="heart" size={23} /></div>
      <div>{t.brand} <span className="en">{t.brandEn}</span></div>
    </div>
  );
}

export function Stars({ value }: { value: number }) {
  const rounded = Math.round(value);
  return (
    <span className="stars" role="img" aria-label={`${value} / 5`}>
      {'★'.repeat(Math.max(0, Math.min(5, rounded)))}
      <span className="stars-off">{'★'.repeat(Math.max(0, 5 - rounded))}</span>
    </span>
  );
}

export function Stat({ title, value, icon }: { title: string; value: string; icon: string }) {
  return (
    <div className="card stat">
      <div className="between stat-top">
        <span className="muted stat-title">{title}</span>
        <span className="stat-icon"><Icon name={icon} size={21} /></span>
      </div>
      <strong className="stat-value">{value}</strong>
    </div>
  );
}

/** Honest empty state for lists/sections with no data yet. */
export function EmptyState({ icon, title, text, action }: {
  icon?: string;
  title: string;
  text?: string;
  action?: React.ReactNode;
}) {
  return (
    <div className="card empty empty-state">
      {icon && <span className="empty-state-icon"><Icon name={icon} size={42} /></span>}
      <h3>{title}</h3>
      {text && <p>{text}</p>}
      {action && <div className="empty-state-action">{action}</div>}
    </div>
  );
}

/** Decorative loading placeholder shaped like a content card. */
export function SkeletonCard({ lines = 3 }: { lines?: number }) {
  const count = Math.max(1, Math.min(6, lines));
  return (
    <div className="card skeleton-card" aria-hidden="true">
      <div className="skeleton-card-top">
        <span className="skeleton-avatar" />
        <span className="skeleton-lines">
          <span className="skeleton-line skeleton-line-wide" />
          <span className="skeleton-line skeleton-line-short" />
        </span>
      </div>
      {Array.from({ length: count }, (_, i) => (
        <span key={i}
          className={`skeleton-line${i === count - 1 ? ' skeleton-line-short' : ''}`} />
      ))}
    </div>
  );
}

const FOCUSABLE = 'a[href], button:not([disabled]), input:not([disabled]), ' +
  'select:not([disabled]), textarea:not([disabled]), [tabindex]:not([tabindex="-1"])';

/**
 * Accessible modal (M7): initial focus, focus trap, Escape to close, and
 * focus restored to the opener on unmount.
 */
export function Modal({ title, closeLabel, onClose, children }: {
  title: string;
  closeLabel: string;
  onClose: () => void;
  children: React.ReactNode;
}) {
  const panelRef = useRef<HTMLElement>(null);
  const onCloseRef = useRef(onClose);
  useEffect(() => { onCloseRef.current = onClose; }, [onClose]);

  useEffect(() => {
    const opener = document.activeElement instanceof HTMLElement
      ? document.activeElement : null;
    const panel = panelRef.current;
    const first = panel?.querySelector<HTMLElement>(FOCUSABLE);
    (first ?? panel)?.focus();

    const onKey = (e: KeyboardEvent) => {
      // A ConfirmDialog overlay owns the keyboard while it is open.
      if (document.querySelector('.confirm-bg')) return;
      if (e.key === 'Escape') {
        e.preventDefault();
        onCloseRef.current();
        return;
      }
      if (e.key !== 'Tab' || !panel) return;
      const items = [...panel.querySelectorAll<HTMLElement>(FOCUSABLE)]
        .filter((el) => el.offsetParent !== null || el === document.activeElement);
      if (items.length === 0) return;
      const firstEl = items[0];
      const lastEl = items[items.length - 1];
      if (e.shiftKey && document.activeElement === firstEl) {
        e.preventDefault();
        lastEl.focus();
      } else if (!e.shiftKey && document.activeElement === lastEl) {
        e.preventDefault();
        firstEl.focus();
      }
    };
    document.addEventListener('keydown', onKey, true);
    return () => {
      document.removeEventListener('keydown', onKey, true);
      opener?.focus?.();
    };
  }, []);

  return (
    <div className="modal-bg" onClick={(e) => { if (e.target === e.currentTarget) onClose(); }}>
      <section ref={panelRef} className="modal" role="dialog" aria-modal="true"
        aria-label={title} tabIndex={-1}>
        <div className="between">
          <h2>{title}</h2>
          <button type="button" className="close" aria-label={closeLabel} onClick={onClose}>×</button>
        </div>
        {children}
      </section>
    </div>
  );
}

/** "Next available" chip for doctor cards (directory, landing, profiles). */
export function NextAvailableChip({ t, lang, iso }: {
  t: Dict; lang: Lang; iso: string | null | undefined;
}) {
  const label = fmtNextAvailable(iso, lang, { today: t.todayLabel, tomorrow: t.tomorrowLabel });
  if (!label) {
    return <span className="next-available none"><Icon name="clock" size={15} /> {t.noNextAvailable}</span>;
  }
  return (
    <span className="next-available">
      <Icon name="clock" size={15} /> {t.nextAvailable}: {label}
    </span>
  );
}
