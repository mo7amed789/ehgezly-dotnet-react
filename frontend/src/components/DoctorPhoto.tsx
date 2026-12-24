import { useState } from 'react';
import type { Dict } from '../i18n';
import { initials } from '../time';
import { isValidDoctorPhotoUrl, shouldShowDoctorPhoto } from '../doctorPhoto';

/**
 * Doctor avatar: the real photo when present and loadable, initials
 * otherwise (missing URL, invalid URL, or image load failure).
 * Square-cropped safely with object-fit, lazy-loaded, alt = doctor name.
 */
export function DoctorAvatar({ name, photoUrl, className = 'avatar big' }: {
  name: string;
  photoUrl?: string | null;
  className?: string;
}) {
  // Key the failure flag on the URL so a corrected URL retries.
  const [failedUrl, setFailedUrl] = useState<string | null>(null);
  const showPhoto = shouldShowDoctorPhoto(photoUrl, failedUrl === photoUrl);
  if (!showPhoto) {
    return <div className={className} aria-hidden="true">{initials(name)}</div>;
  }
  return (
    <div className={`${className} avatar-photo`}>
      <img src={photoUrl ?? undefined} alt={name} loading="lazy" decoding="async"
        referrerPolicy="no-referrer"
        onError={() => setFailedUrl(photoUrl ?? null)} />
    </div>
  );
}

/** Optional doctor photo URL field with instant preview (invite/admin/profile). */
export function DoctorPhotoField({ t, id, value, onChange, doctorName }: {
  t: Dict;
  id: string;
  value: string;
  onChange: (value: string) => void;
  doctorName: string;
}) {
  const invalid = value.trim() !== '' && !isValidDoctorPhotoUrl(value);
  return (
    <div className="doctor-photo-field">
      <label htmlFor={id}>{t.doctorPhoto}</label>
      <div className="row doctor-photo-row">
        <DoctorAvatar name={doctorName || t.doctor} photoUrl={invalid ? null : value || null} />
        <input id={id} type="url" inputMode="url" dir="ltr"
          className="align-start flex-1" placeholder="https://…"
          value={value} onChange={(e) => onChange(e.target.value)}
          aria-invalid={invalid || undefined}
          aria-describedby={`${id}-hint`} />
      </div>
      <small id={`${id}-hint`} className="muted">{t.doctorPhotoHint}</small>
      {invalid && <p className="field-error" role="alert">{t.doctorPhotoUrlInvalid}</p>}
    </div>
  );
}
