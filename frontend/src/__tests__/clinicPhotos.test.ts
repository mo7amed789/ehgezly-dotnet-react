import { describe, expect, it } from 'vitest';
import type { ClinicPhoto } from '../api';
import {
  MAX_CLINIC_PHOTOS, normalizePhotoKind, photoAltText, photoCaption,
  photoUrlProblem, sortClinicPhotos, validatePhotoInput,
} from '../clinicPhotos';
import {
  isDisplayableDoctorPhoto, isValidDoctorPhotoUrl, shouldShowDoctorPhoto,
} from '../doctorPhoto';

function photo(partial: Partial<ClinicPhoto>): ClinicPhoto {
  return {
    id: 1, url: 'https://clinic.example.com/front.jpg',
    sourceName: 'Clinic', attribution: '© Clinic',
    captionAr: null, captionEn: null, kind: 'Facade', sortOrder: 0,
    ...partial,
  };
}

describe('sortClinicPhotos', () => {
  it('orders by sortOrder then id and caps at 8', () => {
    const photos = Array.from({ length: 10 }, (_, i) =>
      photo({ id: i + 1, sortOrder: 10 - i, url: `https://clinic.example.com/${i}.jpg` }));
    const sorted = sortClinicPhotos(photos);
    expect(sorted).toHaveLength(MAX_CLINIC_PHOTOS);
    expect(sorted[0].id).toBe(10);
    expect(sorted.map((p) => p.sortOrder)).toEqual([1, 2, 3, 4, 5, 6, 7, 8]);
  });

  it('filters non-https, blocked-source and duplicate photos', () => {
    const sorted = sortClinicPhotos([
      photo({ id: 1 }),
      photo({ id: 1, url: 'https://clinic.example.com/dup.jpg' }),
      photo({ id: 2, url: 'http://clinic.example.com/insecure.jpg' }),
      photo({ id: 3, url: 'https://scontent.xx.fbcdn.net/pulled.jpg' }),
      photo({ id: 4, url: 'https://lh3.googleusercontent.com/pulled.jpg' }),
      photo({ id: 5, url: 'https://clinic.example.com/entrance.jpg', kind: 'Entrance' }),
    ]);
    expect(sorted.map((p) => p.id)).toEqual([1, 5]);
  });

  it('handles empty input as an empty gallery, never placeholders', () => {
    expect(sortClinicPhotos([])).toEqual([]);
    expect(sortClinicPhotos(null)).toEqual([]);
    expect(sortClinicPhotos(undefined)).toEqual([]);
  });
});

describe('photoUrlProblem (rights-safe validation)', () => {
  it('accepts a direct https photo URL', () => {
    expect(photoUrlProblem('https://clinic.example.com/front.jpg')).toBeNull();
  });

  it('rejects empty, http, malformed and credentialed URLs', () => {
    expect(photoUrlProblem('')).toBe('required');
    expect(photoUrlProblem('http://clinic.example.com/front.jpg')).toBe('notHttps');
    expect(photoUrlProblem('not a url')).toBe('invalid');
    expect(photoUrlProblem('https://user:pass@clinic.example.com/front.jpg')).toBe('invalid');
  });

  it('rejects Facebook/Google pulled imagery', () => {
    expect(photoUrlProblem('https://www.facebook.com/photo.php?fbid=1')).toBe('blockedSource');
    expect(photoUrlProblem('https://scontent-cai1-1.xx.fbcdn.net/v/x.jpg')).toBe('blockedSource');
    expect(photoUrlProblem('https://maps.googleapis.com/maps/api/streetview?x=1'))
      .toBe('blockedSource');
    expect(photoUrlProblem('https://lh5.googleusercontent.com/p/x.jpg')).toBe('blockedSource');
  });

  it('mirrors backend SafeImageUrl: no IP/localhost/internal/port/svg', () => {
    expect(photoUrlProblem('https://127.0.0.1/front.jpg')).toBe('invalid');
    expect(photoUrlProblem('https://localhost/front.jpg')).toBe('invalid');
    expect(photoUrlProblem('https://clinic.local/front.jpg')).toBe('invalid');
    expect(photoUrlProblem('https://clinic.example.com:8443/front.jpg')).toBe('invalid');
    expect(photoUrlProblem('https://clinic.example.com/front.svg')).toBe('invalid');
    expect(photoUrlProblem('https://clinic.example.com:443/front.jpg')).toBeNull();
  });
});

describe('validatePhotoInput', () => {
  const valid = {
    url: 'https://clinic.example.com/front.jpg', sourceName: 'Clinic',
    attribution: '© Clinic', kind: 'Facade', captionAr: '', captionEn: '',
  };

  it('accepts a complete photo and enforces the 8 limit', () => {
    expect(validatePhotoInput(valid, 0)).toBeNull();
    expect(validatePhotoInput(valid, MAX_CLINIC_PHOTOS)).toBe('limitReached');
  });

  it('requires source and attribution (shown publicly)', () => {
    expect(validatePhotoInput({ ...valid, sourceName: ' ' }, 0)).toBe('sourceRequired');
    expect(validatePhotoInput({ ...valid, attribution: '' }, 0)).toBe('attributionRequired');
  });

  it('rejects unknown kinds and blocked URLs', () => {
    expect(validatePhotoInput({ ...valid, kind: 'Selfie' }, 0)).toBe('kindInvalid');
    expect(validatePhotoInput(
      { ...valid, url: 'https://www.facebook.com/photo.php?fbid=1' }, 0))
      .toBe('blockedSource');
  });
});

describe('kind normalisation, caption and alt text', () => {
  it('normalises casing and synonyms', () => {
    expect(normalizePhotoKind('facade')).toBe('Facade');
    expect(normalizePhotoKind('ENTRANCE')).toBe('Entrance');
    expect(normalizePhotoKind('landmark')).toBe('Landmark');
    expect(normalizePhotoKind('street')).toBe('Street');
    expect(normalizePhotoKind('whatever')).toBe('Other');
    expect(normalizePhotoKind(null)).toBe('Other');
  });

  it('prefers the active-language caption with fallback', () => {
    const p = photo({ captionAr: 'مدخل العيادة', captionEn: 'Clinic entrance' });
    expect(photoCaption(p, 'ar')).toBe('مدخل العيادة');
    expect(photoCaption(p, 'en')).toBe('Clinic entrance');
    expect(photoCaption(photo({ captionEn: 'Only English' }), 'ar')).toBe('Only English');
  });

  it('alt falls back to kind + clinic name without a caption', () => {
    expect(photoAltText(photo({ captionAr: 'الواجهة' }), 'ar', 'واجهة', 'عيادة النور'))
      .toBe('الواجهة');
    expect(photoAltText(photo({}), 'ar', 'واجهة', 'عيادة النور'))
      .toBe('واجهة — عيادة النور');
  });
});

describe('doctor photo validation and fallback', () => {
  it('accepts empty and public https (backend contract)', () => {
    expect(isValidDoctorPhotoUrl('')).toBe(true);
    expect(isValidDoctorPhotoUrl('https://clinic.example.com/doctor.jpg')).toBe(true);
    // Internal paths are not accepted as new input (https only)…
    expect(isValidDoctorPhotoUrl('/images/doctor.jpg')).toBe(false);
    // …but a legacy stored internal path still renders.
    expect(isDisplayableDoctorPhoto('/images/doctor.jpg')).toBe(true);
  });

  it('rejects http, SVG, executables and protocol-relative URLs', () => {
    expect(isValidDoctorPhotoUrl('http://clinic.example.com/doctor.jpg')).toBe(false);
    expect(isValidDoctorPhotoUrl('https://clinic.example.com/doctor.svg')).toBe(false);
    expect(isValidDoctorPhotoUrl('/images/doctor.svg')).toBe(false);
    expect(isValidDoctorPhotoUrl('https://clinic.example.com/run.exe')).toBe(false);
    expect(isValidDoctorPhotoUrl('//evil.example.com/doctor.jpg')).toBe(false);
    expect(isValidDoctorPhotoUrl('https://127.0.0.1/doctor.jpg')).toBe(false);
    expect(isValidDoctorPhotoUrl('https://localhost/doctor.jpg')).toBe(false);
    expect(isValidDoctorPhotoUrl('https://clinic.example.com:8443/doctor.jpg')).toBe(false);
  });

  it('shows initials when missing, invalid or failed to load', () => {
    expect(shouldShowDoctorPhoto('https://clinic.example.com/doctor.jpg', false)).toBe(true);
    expect(shouldShowDoctorPhoto('https://clinic.example.com/doctor.jpg', true)).toBe(false);
    expect(shouldShowDoctorPhoto(null, false)).toBe(false);
    expect(shouldShowDoctorPhoto('', false)).toBe(false);
    expect(shouldShowDoctorPhoto('http://insecure.example.com/d.jpg', false)).toBe(false);
    expect(isDisplayableDoctorPhoto('/images/doctor.png')).toBe(true);
  });
});
