import { useState } from 'react';
import type { Dict } from '../i18n';

/** Arabic-aware search normalization: diacritics/tatweel dropped, letter variants unified. */
export function normalizeSearchText(value: string): string {
  return value
    .toLowerCase()
    .replace(/[ً-ٰٟـ]/g, '')
    .replace(/[إأآ]/g, 'ا')
    .replace(/ى/g, 'ي')
    .replace(/ة/g, 'ه')
    .trim();
}

export function matchesSearch(haystack: string, query: string): boolean {
  const q = normalizeSearchText(query);
  if (!q) return true;
  return normalizeSearchText(haystack).includes(q);
}

export interface PagedSearch<T> {
  query: string;
  setQuery: (q: string) => void;
  /** Rows after search filtering (all pages). */
  filtered: T[];
  /** Rows for the current page. */
  pageRows: T[];
  page: number;
  setPage: (p: number) => void;
  totalPages: number;
}

/**
 * Client-side search + pagination for admin tables. `searchText` builds the
 * searchable string for a row; page clamps automatically when rows shrink.
 */
export function usePagedSearch<T>(
  rows: T[],
  searchText: (row: T) => string,
  pageSize = 10,
): PagedSearch<T> {
  const [query, setQueryState] = useState('');
  const [page, setPage] = useState(1);
  const filtered = rows.filter((row) => matchesSearch(searchText(row), query));
  const totalPages = Math.max(1, Math.ceil(filtered.length / pageSize));
  const safePage = Math.min(page, totalPages);
  const pageRows = filtered.slice((safePage - 1) * pageSize, safePage * pageSize);
  const setQuery = (q: string) => { setQueryState(q); setPage(1); };
  return { query, setQuery, filtered, pageRows, page: safePage, setPage, totalPages };
}

export function TablePagination({ t, page, totalPages, total, onPage }: {
  t: Dict;
  page: number;
  totalPages: number;
  total: number;
  onPage: (p: number) => void;
}) {
  if (totalPages <= 1) return null;
  return (
    <nav className="table-pagination" aria-label={`${t.paginationPage} ${page} ${t.paginationOf} ${totalPages}`}>
      <button type="button" className="btn outline small" disabled={page <= 1}
        onClick={() => onPage(page - 1)}>{t.paginationPrev}</button>
      <span aria-live="polite">
        {t.paginationPage} {page} {t.paginationOf} {totalPages} · {total} {t.searchResults}
      </span>
      <button type="button" className="btn outline small" disabled={page >= totalPages}
        onClick={() => onPage(page + 1)}>{t.paginationNext}</button>
    </nav>
  );
}

/** Search box + result count + pagination bar rendered above an admin table. */
export function AdminTableControls({ t, controls, placeholder }: {
  t: Dict;
  controls: PagedSearch<unknown> | {
    query: string; setQuery: (q: string) => void;
    filtered: unknown[]; page: number; setPage: (p: number) => void; totalPages: number;
  };
  placeholder?: string;
}) {
  const label = placeholder ?? t.adminSearch;
  return (
    <div className="admin-table-controls">
      <input type="search" value={controls.query} placeholder={label} aria-label={label}
        onChange={(e) => controls.setQuery(e.target.value)} />
      <span className="muted" aria-live="polite">
        {controls.filtered.length} {t.searchResults}
      </span>
      <TablePagination t={t} page={controls.page} totalPages={controls.totalPages}
        total={controls.filtered.length} onPage={controls.setPage} />
    </div>
  );
}
