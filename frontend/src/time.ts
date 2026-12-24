import type { Dict, Lang } from './i18n';

/**
 * Single source of truth for Africa/Cairo date/time handling (Low 3 dedupe,
 * M11: "today" is always Cairo today, never the device timezone).
 */

export function cairoToday(now: Date = new Date()): string {
  const parts = new Intl.DateTimeFormat('en-CA', {
    timeZone: 'Africa/Cairo', year: 'numeric', month: '2-digit', day: '2-digit',
  }).formatToParts(now);
  const get = (type: string) => parts.find((part) => part.type === type)?.value ?? '00';
  return `${get('year')}-${get('month')}-${get('day')}`;
}

/** Minutes-from-midnight -> localized 12h label. */
export function fmtTime(minutes: number, lang: Lang): string {
  const h = Math.floor(minutes / 60);
  const m = String(minutes % 60).padStart(2, '0');
  const suffix = lang === 'ar' ? (h >= 12 ? 'م' : 'ص') : h >= 12 ? 'PM' : 'AM';
  return `${h % 12 || 12}:${m} ${suffix}`;
}

export function fmtDate(day: string, lang: Lang): string {
  return new Date(day + 'T12:00:00').toLocaleDateString(
    lang === 'ar' ? 'ar-EG' : 'en-GB',
    { weekday: 'short', day: 'numeric', month: 'short' });
}

export function cairoDateTime(iso: string, lang: Lang): string {
  return new Date(iso).toLocaleString(lang === 'ar' ? 'ar-EG' : 'en-GB', {
    dateStyle: 'medium', timeStyle: 'short', timeZone: 'Africa/Cairo',
  });
}

export function cairoParts(iso: string): { date: string; minutes: number } {
  const parts = new Intl.DateTimeFormat('en-GB', {
    timeZone: 'Africa/Cairo', year: 'numeric', month: '2-digit',
    day: '2-digit', hour: '2-digit', minute: '2-digit', hourCycle: 'h23',
  }).formatToParts(new Date(iso));
  const get = (type: string) => parts.find((part) => part.type === type)?.value ?? '00';
  return {
    date: `${get('year')}-${get('month')}-${get('day')}`,
    minutes: Number(get('hour')) * 60 + Number(get('minute')),
  };
}

/** datetime-local wall-clock value interpreted in Africa/Cairo -> UTC ISO string. */
export function cairoInputToUtc(value: string): string {
  const [date, time] = value.split('T');
  const [year, month, day] = date.split('-').map(Number);
  const [hour, minute] = time.split(':').map(Number);
  const wallClockAsUtc = Date.UTC(year, month - 1, day, hour, minute);
  const parts = new Intl.DateTimeFormat('en-GB', {
    timeZone: 'Africa/Cairo', year: 'numeric', month: '2-digit',
    day: '2-digit', hour: '2-digit', minute: '2-digit', hourCycle: 'h23',
  }).formatToParts(new Date(wallClockAsUtc));
  const get = (type: string) => Number(parts.find((part) => part.type === type)?.value ?? '0');
  const renderedWallAsUtc = Date.UTC(get('year'), get('month') - 1, get('day'), get('hour'), get('minute'));
  return new Date(wallClockAsUtc - (renderedWallAsUtc - wallClockAsUtc)).toISOString();
}

export function money(v: number, t: Dict): string {
  return `${Number(v).toLocaleString('en-EG')} ${t.egp}`;
}

export function minorMoney(v: number, t: Dict): string {
  return money(v / 100, t);
}

export function initials(name: string): string {
  return name.replace(/^د\.\s*/, '').replace(/^Dr\.\s*/, '')
    .split(' ').filter(Boolean).slice(0, 2).map((x) => x[0]).join('').toUpperCase();
}

/** Idempotency keys: crypto UUID when available. */
export function newKey(prefix: string): string {
  const c = globalThis.crypto as Crypto | undefined;
  if (c && typeof c.randomUUID === 'function') return `${prefix}-${c.randomUUID()}`;
  return `${prefix}-${Date.now()}-${Math.random().toString(36).slice(2)}`;
}

/**
 * "Next available" slot label in Africa/Cairo: اليوم/غدًا (Today/Tomorrow)
 * for near slots, otherwise a short date, always with the Cairo time.
 * Returns null for missing/invalid input so callers can show a fallback.
 */
export function fmtNextAvailable(
  iso: string | null | undefined,
  lang: Lang,
  labels: { today: string; tomorrow: string },
): string | null {
  if (!iso) return null;
  const when = new Date(iso);
  if (Number.isNaN(when.getTime())) return null;
  const { date, minutes } = cairoParts(iso);
  const today = cairoToday();
  const [y, m, d] = today.split('-').map(Number);
  const tomorrow = new Date(Date.UTC(y, m - 1, d + 1)).toISOString().slice(0, 10);
  const dayLabel = date === today ? labels.today
    : date === tomorrow ? labels.tomorrow
      : fmtDate(date, lang);
  return `${dayLabel} · ${fmtTime(minutes, lang)}`;
}
