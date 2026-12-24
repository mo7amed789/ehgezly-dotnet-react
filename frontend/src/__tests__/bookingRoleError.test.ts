import { describe, expect, it } from 'vitest';
import { ApiError } from '../api';
import { dict } from '../i18n';
import { errorText } from '../errorText';

// Regression 2026-12-24: confirming a booking from a doctor/admin account
// showed only the generic "no permission" toast. Specific server codes
// must map to specific, actionable messages in both languages.
describe('booking 403 codes explain themselves', () => {
  it('booking_role_not_allowed is not the generic forbidden message', () => {
    for (const lang of ['ar', 'en'] as const) {
      const msg = errorText(dict[lang], new ApiError('booking_role_not_allowed', 403));
      expect(msg).toBe(dict[lang].bookingRoleNotAllowed);
      expect(msg).not.toBe(dict[lang].forbiddenError);
    }
  });

  it('no-show restriction and booking cap have their own messages', () => {
    expect(errorText(dict.ar, new ApiError('no_show_booking_restricted', 403)))
      .toBe(dict.ar.bookingRestrictedNoShow);
    expect(errorText(dict.en, new ApiError('too_many_active_bookings', 409)))
      .toBe(dict.en.tooManyActiveBookings);
    expect(errorText(dict.ar, new ApiError('reception_clinic_not_assigned', 403)))
      .toBe(dict.ar.receptionClinicNotAssigned);
  });
});
