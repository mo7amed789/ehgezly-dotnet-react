import { useEffect, useId, useMemo, useState } from 'react';
import { api, del, post, type ClinicPhoto, type ClinicPhotoRequest } from '../api';
import type { Dict, Lang } from '../i18n';
import { errorText } from '../errorText';
import {
  CLINIC_PHOTO_KINDS, MAX_CLINIC_PHOTOS, normalizePhotoKind, photoAltText,
  photoCaption, sortClinicPhotos, validatePhotoInput,
  type ClinicPhotoKind, type PhotoInputProblem,
} from '../clinicPhotos';
import { useConfirm } from './ConfirmDialog';
import { Icon } from './ui';

/**
 * Real clinic location photos: gallery for patients + management for the
 * doctor/admin. No placeholder or stock imagery — an empty gallery says
 * "no location photos yet", every photo shows its source/attribution,
 * and images lazy-load with alt text from the caption or photo kind.
 */

export function photoKindLabel(t: Dict, kind: string): string {
  const normalized: ClinicPhotoKind = normalizePhotoKind(kind);
  if (normalized === 'Facade') return t.clinicPhotoKindFacade;
  if (normalized === 'Entrance') return t.clinicPhotoKindEntrance;
  if (normalized === 'Landmark') return t.clinicPhotoKindLandmark;
  if (normalized === 'Street') return t.clinicPhotoKindStreet;
  return t.clinicPhotoKindOther;
}

export function photoProblemText(t: Dict, problem: PhotoInputProblem): string {
  if (problem === 'required') return t.clinicPhotoUrlRequired;
  if (problem === 'notHttps') return t.clinicPhotoUrlNotHttps;
  if (problem === 'blockedSource') return t.clinicPhotoUrlBlockedSource;
  if (problem === 'sourceRequired') return t.clinicPhotoSourceRequired;
  if (problem === 'attributionRequired') return t.clinicPhotoAttributionRequired;
  if (problem === 'kindInvalid') return t.clinicPhotoKindInvalid;
  if (problem === 'limitReached') return t.clinicPhotoLimitReached;
  return t.clinicPhotoUrlInvalid;
}

export function ClinicPhotoGallery({ t, lang, photos, clinicName }: {
  t: Dict;
  lang: Lang;
  photos: ClinicPhoto[] | null | undefined;
  clinicName: string;
}) {
  const headingId = useId();
  const sorted = useMemo(() => sortClinicPhotos(photos), [photos]);
  const [index, setIndex] = useState(0);
  const [brokenIds, setBrokenIds] = useState<ReadonlySet<number>>(new Set());

  // Reset to the first photo when the clinic/photo set changes
  // (adjust-state-during-render pattern, no effect needed).
  const setKey = sorted.map((p) => p.id).join('|');
  const [lastSetKey, setLastSetKey] = useState(setKey);
  if (setKey !== lastSetKey) {
    setLastSetKey(setKey);
    setIndex(0);
  }

  if (sorted.length === 0) {
    return (
      <div className="clinic-photos" aria-labelledby={headingId}>
        <h3 id={headingId}><Icon name="pin" size={18} /> {t.clinicPhotosTitle}</h3>
        <div className="clinic-map-fallback">
          <span className="clinic-map-fallback-icon"><Icon name="clinic" size={30} /></span>
          <p><strong>{t.clinicPhotosEmpty}</strong><br />{t.clinicPhotosEmptyHint}</p>
        </div>
      </div>
    );
  }

  const current = sorted[Math.min(index, sorted.length - 1)];
  const caption = photoCaption(current, lang);
  const kindLabel = photoKindLabel(t, current.kind);
  const broken = brokenIds.has(current.id);
  const go = (next: number) =>
    setIndex(((next % sorted.length) + sorted.length) % sorted.length);

  return (
    <div className="clinic-photos" aria-labelledby={headingId}>
      <div className="between">
        <h3 id={headingId}><Icon name="pin" size={18} /> {t.clinicPhotosTitle}</h3>
        <span className="muted" aria-live="polite">
          {t.clinicPhotoCounter
            .replace('{current}', String(Math.min(index, sorted.length - 1) + 1))
            .replace('{total}', String(sorted.length))}
        </span>
      </div>

      <figure className="clinic-photo-main">
        {broken ? (
          <div className="clinic-photo-broken" role="img"
            aria-label={photoAltText(current, lang, kindLabel, clinicName)}>
            <Icon name="clinic" size={34} />
            <span>{t.clinicPhotoLoadFailed}</span>
          </div>
        ) : (
          <img src={current.url} loading="lazy" decoding="async"
            referrerPolicy="no-referrer"
            alt={photoAltText(current, lang, kindLabel, clinicName)}
            onError={() => setBrokenIds((prev) => new Set(prev).add(current.id))} />
        )}
        <span className="clinic-photo-kind">{kindLabel}</span>
        {sorted.length > 1 && (
          <>
            <button type="button" className="clinic-photo-nav clinic-photo-prev"
              aria-label={t.clinicPhotoPrevious} onClick={() => go(index - 1)}>‹</button>
            <button type="button" className="clinic-photo-nav clinic-photo-next"
              aria-label={t.clinicPhotoNext} onClick={() => go(index + 1)}>›</button>
          </>
        )}
        <figcaption className="clinic-photo-caption">
          {caption && <span>{caption}</span>}
          <span className="muted">
            {current.sourceName && (
              <>{t.clinicPhotoSourceLine.replace('{source}', current.sourceName)}</>
            )}
            {current.sourceName && current.attribution && ' · '}
            {current.attribution && (
              <>{t.clinicPhotoAttributionLine.replace('{attribution}', current.attribution)}</>
            )}
          </span>
        </figcaption>
      </figure>

      {sorted.length > 1 && (
        <div className="clinic-photo-thumbs" role="group" aria-label={t.clinicPhotosTitle}>
          {sorted.map((photo, i) => (
            <button key={photo.id} type="button"
              className={`clinic-photo-thumb${i === index ? ' active' : ''}`}
              aria-label={`${photoKindLabel(t, photo.kind)} — ${i + 1}`}
              aria-pressed={i === index}
              onClick={() => setIndex(i)}>
              <img src={photo.url} loading="lazy" decoding="async"
                referrerPolicy="no-referrer" alt="" />
            </button>
          ))}
        </div>
      )}
    </div>
  );
}

/** Add-photo fields shared by the manager and the clinic form section. */
export interface PhotoDraftFields {
  url: string;
  sourceName: string;
  attribution: string;
  kind: string;
  captionAr: string;
  captionEn: string;
}

export const emptyPhotoDraft: PhotoDraftFields = {
  url: '', sourceName: '', attribution: '', kind: 'Facade',
  captionAr: '', captionEn: '',
};

export function PhotoDraftForm({ t, idPrefix, draft, onChange, disabled }: {
  t: Dict;
  idPrefix: string;
  draft: PhotoDraftFields;
  onChange: (draft: PhotoDraftFields) => void;
  disabled?: boolean;
}) {
  const set = (field: keyof PhotoDraftFields) =>
    (e: React.ChangeEvent<HTMLInputElement | HTMLSelectElement>) =>
      onChange({ ...draft, [field]: e.target.value });
  return (
    <div className="clinic-photo-draft">
      <div>
        <label htmlFor={`${idPrefix}-photo-url`}>{t.clinicPhotoUrl}</label>
        <input id={`${idPrefix}-photo-url`} type="url" inputMode="url"
          dir="ltr" className="align-start" placeholder="https://…"
          disabled={disabled} value={draft.url} onChange={set('url')} />
      </div>
      <div className="grid two gap-12">
        <div>
          <label htmlFor={`${idPrefix}-photo-source`}>{t.clinicPhotoSourceName}</label>
          <input id={`${idPrefix}-photo-source`} disabled={disabled}
            value={draft.sourceName} onChange={set('sourceName')} />
        </div>
        <div>
          <label htmlFor={`${idPrefix}-photo-attribution`}>{t.clinicPhotoAttribution}</label>
          <input id={`${idPrefix}-photo-attribution`} disabled={disabled}
            value={draft.attribution} onChange={set('attribution')} />
        </div>
      </div>
      <div className="grid two gap-12">
        <div>
          <label htmlFor={`${idPrefix}-photo-kind`}>{t.clinicPhotoKind}</label>
          <select id={`${idPrefix}-photo-kind`} disabled={disabled}
            value={draft.kind} onChange={set('kind')}>
            {CLINIC_PHOTO_KINDS.map((kind) => (
              <option key={kind} value={kind}>{photoKindLabel(t, kind)}</option>
            ))}
          </select>
        </div>
        <div>
          <label htmlFor={`${idPrefix}-photo-caption-ar`}>{t.clinicPhotoCaptionAr}</label>
          <input id={`${idPrefix}-photo-caption-ar`} disabled={disabled}
            value={draft.captionAr} onChange={set('captionAr')} />
        </div>
      </div>
      <div>
        <label htmlFor={`${idPrefix}-photo-caption-en`}>{t.clinicPhotoCaptionEn}</label>
        <input id={`${idPrefix}-photo-caption-en`} disabled={disabled}
          value={draft.captionEn} onChange={set('captionEn')} />
      </div>
    </div>
  );
}

/**
 * Standalone management for an existing clinic (doctor "my clinics" and
 * admin clinics): list, add (https + source/attribution + kind), delete.
 * Endpoints: GET/POST {basePath}, DELETE {basePath}/{photoId}, where
 * basePath is /api/doctor/clinics/{id}/photos or /api/admin/clinics/{id}/photos.
 */
export function ClinicPhotoManager({ t, lang, basePath, clinicName, showToast }: {
  t: Dict;
  lang: Lang;
  basePath: string;
  clinicName: string;
  showToast: (message: string) => void;
}) {
  const confirm = useConfirm();
  const [photos, setPhotos] = useState<ClinicPhoto[] | null>(null);
  const [draft, setDraft] = useState<PhotoDraftFields>(emptyPhotoDraft);
  const [error, setError] = useState('');
  const [busy, setBusy] = useState(false);

  async function reload() {
    const data = await api<ClinicPhoto[]>(basePath);
    setPhotos(sortClinicPhotos(data));
  }

  useEffect(() => {
    let alive = true;
    api<ClinicPhoto[]>(basePath)
      .then((data) => { if (alive) setPhotos(sortClinicPhotos(data)); })
      .catch((e) => { if (alive) { setPhotos([]); setError(errorText(t, e)); } });
    return () => { alive = false; };
    // t identity changes with language; refetching then is harmless.
  }, [basePath, t]);

  async function addPhoto() {
    if (busy || photos === null) return;
    const problem = validatePhotoInput(draft, photos.length);
    if (problem) { setError(photoProblemText(t, problem)); return; }
    setBusy(true); setError('');
    const body: ClinicPhotoRequest = {
      url: draft.url.trim(),
      sourceName: draft.sourceName.trim(),
      attribution: draft.attribution.trim(),
      captionAr: draft.captionAr.trim() || null,
      captionEn: draft.captionEn.trim() || null,
      kind: draft.kind,
      sortOrder: photos.length,
    };
    try {
      await post(basePath, body);
      await reload();
      setDraft(emptyPhotoDraft);
      showToast(t.clinicPhotoAdded);
    } catch (e) {
      setError(errorText(t, e));
    } finally { setBusy(false); }
  }

  async function deletePhoto(photo: ClinicPhoto) {
    if (!await confirm({
      message: t.clinicPhotoConfirmDelete, confirmLabel: t.clinicPhotoDelete, danger: true,
    })) return;
    setBusy(true); setError('');
    try {
      await del(`${basePath}/${photo.id}`);
      await reload();
      showToast(t.clinicPhotoDeleted);
    } catch (e) {
      setError(errorText(t, e));
    } finally { setBusy(false); }
  }

  if (photos === null) return <p className="muted" role="status">{t.loading}</p>;

  return (
    <div className="stack clinic-photo-manager">
      <p className="muted">{t.clinicPhotoRightsHint}</p>
      <p className="muted">
        {t.clinicPhotoCount
          .replace('{count}', String(photos.length))
          .replace('{max}', String(MAX_CLINIC_PHOTOS))}
      </p>

      {photos.length === 0 ? (
        <div className="clinic-map-fallback">
          <p><strong>{t.clinicPhotosEmpty}</strong><br />{t.clinicPhotosEmptyHint}</p>
        </div>
      ) : (
        <ul className="clinic-photo-manage-list">
          {photos.map((photo) => (
            <li key={photo.id} className="clinic-photo-manage-item">
              <img src={photo.url} loading="lazy" decoding="async"
                referrerPolicy="no-referrer"
                alt={photoAltText(photo, lang, photoKindLabel(t, photo.kind), clinicName)} />
              <div className="clinic-photo-manage-main">
                <strong>{photoKindLabel(t, photo.kind)}</strong>
                {photoCaption(photo, lang) && <span>{photoCaption(photo, lang)}</span>}
                <span className="muted">
                  {photo.sourceName && t.clinicPhotoSourceLine.replace('{source}', photo.sourceName)}
                  {photo.sourceName && photo.attribution && ' · '}
                  {photo.attribution && t.clinicPhotoAttributionLine.replace('{attribution}', photo.attribution)}
                </span>
              </div>
              <button type="button" className="btn small danger clinic-map-btn"
                disabled={busy} onClick={() => void deletePhoto(photo)}>
                {t.clinicPhotoDelete}
              </button>
            </li>
          ))}
        </ul>
      )}

      <PhotoDraftForm t={t} idPrefix="manage" draft={draft} onChange={setDraft}
        disabled={busy || photos.length >= MAX_CLINIC_PHOTOS} />
      {photos.length >= MAX_CLINIC_PHOTOS && (
        <p className="muted">{t.clinicPhotoLimitReached}</p>
      )}
      {error && <p className="field-error" role="alert">{error}</p>}
      <button type="button" className="btn clinic-map-btn"
        disabled={busy || photos.length >= MAX_CLINIC_PHOTOS}
        onClick={() => void addPhoto()}>
        <Icon name="plus" size={16} /> {t.clinicPhotoAdd}
      </button>
    </div>
  );
}
