import { describe, expect, it } from 'vitest';
import { matchesSearch, normalizeSearchText } from '../components/AdminTable';
import { cairoToday, fmtNextAvailable } from '../time';

const labels = { today: 'اليوم', tomorrow: 'غدًا' };

function cairoDatePlus(days: number): string {
  const [y, m, d] = cairoToday().split('-').map(Number);
  return new Date(Date.UTC(y, m - 1, d + days)).toISOString().slice(0, 10);
}

describe('fmtNextAvailable', () => {
  it('labels today and tomorrow in Cairo time', () => {
    expect(fmtNextAvailable(`${cairoDatePlus(0)}T10:00:00+02:00`, 'ar', labels))
      .toMatch(/^اليوم · /);
    expect(fmtNextAvailable(`${cairoDatePlus(1)}T10:00:00+02:00`, 'ar', labels))
      .toMatch(/^غدًا · /);
    expect(fmtNextAvailable(`${cairoDatePlus(0)}T10:00:00+02:00`, 'en',
      { today: 'Today', tomorrow: 'Tomorrow' })).toMatch(/^Today · /);
  });

  it('uses a short date for later slots and null for missing/invalid', () => {
    const later = fmtNextAvailable(`${cairoDatePlus(10)}T10:00:00+02:00`, 'en',
      { today: 'Today', tomorrow: 'Tomorrow' });
    expect(later).not.toMatch(/^(Today|Tomorrow)/);
    expect(later).toContain('·');
    expect(fmtNextAvailable(null, 'ar', labels)).toBeNull();
    expect(fmtNextAvailable(undefined, 'ar', labels)).toBeNull();
    expect(fmtNextAvailable('not-a-date', 'ar', labels)).toBeNull();
  });
});

describe('admin/appointment search normalization', () => {
  it('matches Arabic text ignoring diacritics and letter variants', () => {
    expect(matchesSearch('د. أحمد الشريف — عيادة النصر', 'احمد')).toBe(true);
    expect(matchesSearch('عيادة النَّصر', 'النصر')).toBe(true);
    expect(matchesSearch('مستشفى الشفاء', 'المستشفي')).toBe(false);
    expect(matchesSearch('مستشفى الشفاء', 'مستشفي')).toBe(true);
  });

  it('matches case-insensitively and treats empty query as match-all', () => {
    expect(matchesSearch('Dr. Sara Adel', 'sara')).toBe(true);
    expect(matchesSearch('anything', '  ')).toBe(true);
    expect(matchesSearch('anything', 'xyz')).toBe(false);
    expect(normalizeSearchText('  إبراهيم  ')).toBe('ابراهيم');
  });
});
