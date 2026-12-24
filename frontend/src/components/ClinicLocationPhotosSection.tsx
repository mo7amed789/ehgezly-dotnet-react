import { useState } from 'react';
import type { ClinicPhotoRequest } from '../api';
import type { Dict, Lang } from '../i18n';
import { isValidCoordinates, parseGoogleMapsLink } from '../clinicGeo';
import {
  MAX_CLINIC_PHOTOS, isDisplayablePhotoUrl, validatePhotoInput,
} from '../clinicPhotos';
import {
  PhotoDraftForm, emptyPhotoDraft, photoKindLabel, photoProblemText,
  type PhotoDraftFields,
} from './ClinicPhotos';
import { Icon } from './ui';

/**
 * Optional "clinic location & arrival photos" section inside the add/edit
 * clinic forms (doctor and admin). Everything here is optional and never
 * blocks creating the clinic:
 * - coordinates typed manually, extracted from a pasted Google Maps link,
 *   or filled from the device's current location (geolocation only fills
 *   the fields; nothing is sent until the clinic form itself is saved);
 * - up to 8 real location photos (https + source/attribution + kind)
 *   with instant preview and removal, sent atomically with the clinic
 *   create/edit request by the parent form.
 */
export function ClinicLocationPhotosSection({
  t, lang, idPrefix, latitude, longitude, onCoordinatesChange,
  photos, onPhotosChange, disabled,
}: {
  t: Dict;
  lang: Lang;
  idPrefix: string;
  latitude: string;
  longitude: string;
  onCoordinatesChange: (latitude: string, longitude: string) => void;
  photos: ClinicPhotoRequest[];
  onPhotosChange: (photos: ClinicPhotoRequest[]) => void;
  disabled?: boolean;
}) {
  const [mapsLink, setMapsLink] = useState('');
  const [linkMessage, setLinkMessage] = useState('');
  const [linkError, setLinkError] = useState(false);
  const [geoMessage, setGeoMessage] = useState('');
  const [geoError, setGeoError] = useState(false);
  const [locating, setLocating] = useState(false);
  const [draft, setDraft] = useState<PhotoDraftFields>(emptyPhotoDraft);
  const [photoError, setPhotoError] = useState('');

  function extractFromLink() {
    const point = parseGoogleMapsLink(mapsLink);
    if (!point) {
      setLinkError(true);
      setLinkMessage(t.clinicMapsLinkFailed);
      return;
    }
    onCoordinatesChange(String(point.lat), String(point.lng));
    setLinkError(false);
    setLinkMessage(t.clinicMapsLinkExtracted);
  }

  function useMyLocation() {
    if (!('geolocation' in navigator) || !navigator.geolocation) {
      setGeoError(true);
      setGeoMessage(t.clinicMapLocationUnsupported);
      return;
    }
    setLocating(true);
    setGeoError(false);
    setGeoMessage(t.clinicMapLocating);
    navigator.geolocation.getCurrentPosition(
      (position) => {
        setLocating(false);
        const { latitude: lat, longitude: lng } = position.coords;
        if (!isValidCoordinates(lat, lng)) {
          setGeoError(true);
          setGeoMessage(t.clinicMapLocationUnavailable);
          return;
        }
        // Fills the fields only — sent solely when the doctor/admin saves.
        onCoordinatesChange(lat.toFixed(7), lng.toFixed(7));
        setGeoError(false);
        setGeoMessage(t.clinicMapsLinkExtracted);
      },
      (error) => {
        setLocating(false);
        setGeoError(true);
        if (error.code === error.PERMISSION_DENIED) setGeoMessage(t.clinicMapLocationDenied);
        else if (error.code === error.TIMEOUT) setGeoMessage(t.clinicMapLocationTimeout);
        else setGeoMessage(t.clinicMapLocationUnavailable);
      },
      { enableHighAccuracy: false, timeout: 10000, maximumAge: 60000 },
    );
  }

  function addPhoto() {
    const problem = validatePhotoInput(draft, photos.length);
    if (problem) { setPhotoError(photoProblemText(t, problem)); return; }
    setPhotoError('');
    onPhotosChange([...photos, {
      url: draft.url.trim(),
      sourceName: draft.sourceName.trim(),
      attribution: draft.attribution.trim(),
      captionAr: draft.captionAr.trim() || null,
      captionEn: draft.captionEn.trim() || null,
      kind: draft.kind,
      sortOrder: photos.length,
    }]);
    setDraft(emptyPhotoDraft);
  }

  const draftPreview = isDisplayablePhotoUrl(draft.url) ? draft.url.trim() : null;

  return (
    <fieldset className="clinic-location-photos" disabled={disabled}>
      <legend>{t.clinicLocationPhotosSection}</legend>
      <p className="muted">{t.clinicLocationPhotosHint}</p>

      <div>
        <label htmlFor={`${idPrefix}-maps-link`}>{t.clinicMapsLink}</label>
        <div className="row clinic-maps-link-row">
          <input id={`${idPrefix}-maps-link`} type="url" inputMode="url"
            dir="ltr" className="align-start flex-1"
            placeholder="https://www.google.com/maps/@30.0444,31.2357,17z"
            value={mapsLink} onChange={(e) => setMapsLink(e.target.value)} />
          <button type="button" className="btn outline clinic-map-btn"
            onClick={extractFromLink}>
            {t.clinicMapsLinkExtract}
          </button>
        </div>
        <small className="muted">{t.clinicMapsLinkHint}</small>
        {linkMessage && (
          <p className={linkError ? 'field-error' : 'muted'} role="status" aria-live="polite">
            {linkMessage}
          </p>
        )}
      </div>

      <div className="grid two gap-12">
        <div>
          <label htmlFor={`${idPrefix}-latitude`}>{t.clinicLatitude}</label>
          <input id={`${idPrefix}-latitude`} type="text" inputMode="decimal"
            dir="ltr" className="align-start" placeholder="30.0444"
            value={latitude}
            onChange={(e) => onCoordinatesChange(e.target.value, longitude)} />
        </div>
        <div>
          <label htmlFor={`${idPrefix}-longitude`}>{t.clinicLongitude}</label>
          <input id={`${idPrefix}-longitude`} type="text" inputMode="decimal"
            dir="ltr" className="align-start" placeholder="31.2357"
            value={longitude}
            onChange={(e) => onCoordinatesChange(latitude, e.target.value)} />
        </div>
      </div>
      <div>
        <button type="button" className="btn light clinic-map-btn"
          aria-busy={locating} disabled={locating} onClick={useMyLocation}>
          <Icon name="pin" size={16} /> {t.clinicUseMyLocation}
        </button>
        <small className="muted clinic-geo-hint">{t.clinicUseMyLocationHint}</small>
        {geoMessage && (
          <p className={geoError ? 'field-error' : 'muted'} role="status" aria-live="polite">
            {geoMessage}
          </p>
        )}
      </div>

      <div className="clinic-photos-form">
        <div className="between">
          <strong>{t.clinicPhotosTitle}</strong>
          <span className="muted">
            {t.clinicPhotoCount
              .replace('{count}', String(photos.length))
              .replace('{max}', String(MAX_CLINIC_PHOTOS))}
          </span>
        </div>
        <p className="muted">{t.clinicPhotoRightsHint}</p>

        {photos.length > 0 && (
          <ul className="clinic-photo-manage-list">
            {photos.map((photo, i) => (
              <li key={`${photo.url}-${i}`} className="clinic-photo-manage-item">
                <img src={photo.url} loading="lazy" decoding="async"
                  referrerPolicy="no-referrer"
                  alt={(lang === 'ar' ? photo.captionAr : photo.captionEn)
                    || photoKindLabel(t, photo.kind)} />
                <div className="clinic-photo-manage-main">
                  <strong>{photoKindLabel(t, photo.kind)}</strong>
                  <span className="muted">
                    {t.clinicPhotoSourceLine.replace('{source}', photo.sourceName)}
                    {' · '}
                    {t.clinicPhotoAttributionLine.replace('{attribution}', photo.attribution)}
                  </span>
                </div>
                <button type="button" className="btn small danger clinic-map-btn"
                  aria-label={`${t.clinicPhotoDelete} — ${photoKindLabel(t, photo.kind)}`}
                  onClick={() => onPhotosChange(
                    photos.filter((_, j) => j !== i)
                      .map((p, j) => ({ ...p, sortOrder: j })))}>
                  {t.clinicPhotoDelete}
                </button>
              </li>
            ))}
          </ul>
        )}

        {photos.length < MAX_CLINIC_PHOTOS ? (
          <>
            <PhotoDraftForm t={t} idPrefix={idPrefix} draft={draft} onChange={setDraft} />
            {draftPreview && (
              <figure className="clinic-photo-preview">
                <img src={draftPreview} loading="lazy" decoding="async"
                  referrerPolicy="no-referrer"
                  alt={(lang === 'ar' ? draft.captionAr : draft.captionEn)
                    || photoKindLabel(t, draft.kind)} />
                <span className="clinic-photo-kind">{photoKindLabel(t, draft.kind)}</span>
              </figure>
            )}
            {photoError && <p className="field-error" role="alert">{photoError}</p>}
            <button type="button" className="btn outline clinic-map-btn" onClick={addPhoto}>
              <Icon name="plus" size={16} /> {t.clinicPhotoAdd}
            </button>
          </>
        ) : (
          <p className="muted">{t.clinicPhotoLimitReached}</p>
        )}
      </div>
    </fieldset>
  );
}
