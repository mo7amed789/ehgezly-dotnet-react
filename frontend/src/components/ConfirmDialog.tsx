import {
  createContext, useCallback, useContext, useEffect, useId, useRef, useState,
} from 'react';
import type { Dict } from '../i18n';

/**
 * Unified confirmation dialog replacing window.confirm / window.prompt.
 *
 * `useConfirm()` returns an async function:
 *   const ok = await confirm({ message, danger: true });
 *   const outcome = await confirm({ message, input: { label, required: true } });
 * Without `input` it resolves boolean; with `input` it resolves the entered
 * text, or null when cancelled. The dialog overlays the app modal (higher
 * z-index), traps focus, closes on Escape/backdrop, and restores focus.
 */
export interface ConfirmInputOptions {
  label: string;
  placeholder?: string;
  required?: boolean;
  initial?: string;
  maxLength?: number;
}

export interface ConfirmOptions {
  title?: string;
  message: string;
  confirmLabel?: string;
  cancelLabel?: string;
  danger?: boolean;
  input?: ConfirmInputOptions;
}

type ConfirmFn = {
  (options: ConfirmOptions & { input: ConfirmInputOptions }): Promise<string | null>;
  (options: ConfirmOptions): Promise<boolean>;
};

const ConfirmContext = createContext<ConfirmFn | null>(null);

export function useConfirm(): ConfirmFn {
  const fn = useContext(ConfirmContext);
  if (!fn) throw new Error('useConfirm must be used inside <ConfirmProvider>');
  return fn;
}

interface Pending {
  options: ConfirmOptions;
  resolve: (value: boolean | string | null) => void;
}

const FOCUSABLE = 'a[href], button:not([disabled]), input:not([disabled]), ' +
  'select:not([disabled]), textarea:not([disabled]), [tabindex]:not([tabindex="-1"])';

export function ConfirmProvider({ t, children }: { t: Dict; children: React.ReactNode }) {
  const [pending, setPending] = useState<Pending | null>(null);
  const pendingRef = useRef<Pending | null>(null);

  const confirmImpl = useCallback((options: ConfirmOptions) =>
    new Promise<boolean | string | null>((resolve) => {
      // A second request supersedes the first: cancel the stale one.
      pendingRef.current?.resolve(options.input ? null : false);
      const next: Pending = { options, resolve };
      pendingRef.current = next;
      setPending(next);
    }), []);
  const confirm = confirmImpl as ConfirmFn;

  const settle = useCallback((value: boolean | string | null) => {
    const current = pendingRef.current;
    pendingRef.current = null;
    setPending(null);
    current?.resolve(value);
  }, []);

  return (
    <ConfirmContext.Provider value={confirm}>
      {children}
      {pending && (
        <ConfirmDialog
          t={t}
          options={pending.options}
          onCancel={() => settle(pending.options.input ? null : false)}
          onConfirm={(text) => settle(pending.options.input ? text : true)}
        />
      )}
    </ConfirmContext.Provider>
  );
}

export function ConfirmDialog({ t, options, onCancel, onConfirm }: {
  t: Dict;
  options: ConfirmOptions;
  onCancel: () => void;
  onConfirm: (inputText: string) => void;
}) {
  const [text, setText] = useState(options.input?.initial ?? '');
  const panelRef = useRef<HTMLElement>(null);
  const cancelRef = useRef<HTMLButtonElement>(null);
  const inputRef = useRef<HTMLTextAreaElement>(null);
  const inputId = useId();
  const titleId = useId();
  const onCancelRef = useRef(onCancel);
  useEffect(() => { onCancelRef.current = onCancel; }, [onCancel]);

  useEffect(() => {
    const opener = document.activeElement instanceof HTMLElement
      ? document.activeElement : null;
    // Safe default focus: the text input when present, otherwise Cancel so
    // an accidental Enter never triggers a destructive action.
    (inputRef.current ?? cancelRef.current ?? panelRef.current)?.focus();
    const onKey = (e: KeyboardEvent) => {
      if (e.key === 'Escape') {
        e.preventDefault();
        e.stopPropagation();
        onCancelRef.current();
        return;
      }
      if (e.key !== 'Tab' || !panelRef.current) return;
      const items = [...panelRef.current.querySelectorAll<HTMLElement>(FOCUSABLE)]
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

  const inputInvalid = Boolean(options.input?.required && !text.trim());

  return (
    <div className="modal-bg confirm-bg"
      onClick={(e) => { if (e.target === e.currentTarget) onCancel(); }}>
      <section ref={panelRef} className="modal confirm-dialog" role="alertdialog"
        aria-modal="true" aria-labelledby={titleId} tabIndex={-1}>
        <h2 id={titleId}>{options.title ?? t.confirmDialogTitle}</h2>
        <p className="confirm-message">{options.message}</p>
        {options.input && (
          <div>
            <label htmlFor={inputId}>{options.input.label}</label>
            <textarea id={inputId} ref={inputRef} rows={3} value={text}
              maxLength={options.input.maxLength ?? 1000}
              placeholder={options.input.placeholder}
              aria-required={options.input.required || undefined}
              onChange={(e) => setText(e.target.value)} />
          </div>
        )}
        <div className="row confirm-actions">
          <button type="button" ref={cancelRef} className="btn outline"
            onClick={onCancel}>
            {options.cancelLabel ?? t.cancel}
          </button>
          <button type="button" disabled={inputInvalid}
            className={`btn ${options.danger ? 'danger-solid' : ''}`}
            onClick={() => onConfirm(text.trim())}>
            {options.confirmLabel ?? t.confirmAction}
          </button>
        </div>
      </section>
    </div>
  );
}
