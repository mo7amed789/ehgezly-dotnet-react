import { ApiError } from './api';
import type { Dict } from './i18n';

/**
 * Central server-error -> localized message mapping (M2). Raw server codes or
 * messages are never shown to the user; unknown failures get a generic
 * translated message. Clinical case codes keep their dedicated mapping in
 * caseHelpers.caseErrorText, which consults this map as a fallback.
 */
export function errorText(t: Dict, e: unknown, fallback?: string): string {
  const code = e instanceof ApiError ? e.code
    : e instanceof Error ? e.message : '';
  const map: Record<string, string> = {
    timeout: t.requestTimeout,
    network_error: t.networkError,
    invalid_response: t.invalidResponse,
    account_locked: t.accountLocked,
    invalid_credentials: t.invalidCredentials,
    unauthorized: t.sessionExpired,
    session_expired: t.sessionExpired,
    password_too_weak: t.passwordTooWeak,
    common_password: t.passwordTooWeak,
    password_policy: t.passwordTooWeak,
    password_change_required: t.passwordChangeRequired,
    csrf_header_required: t.genericError,
    email_already_registered: t.emailAlreadyRegistered,
    email_taken: t.emailAlreadyRegistered,
    phone_already_registered: t.phoneAlreadyRegistered,
    phone_taken: t.phoneAlreadyRegistered,
    appointment_slot_conflict: t.slotConflictGeneric,
    slot_conflict: t.slotConflictGeneric,
    forbidden: t.forbiddenError,
    booking_role_not_allowed: t.bookingRoleNotAllowed,
    no_show_booking_restricted: t.bookingRestrictedNoShow,
    too_many_active_bookings: t.tooManyActiveBookings,
    reception_clinic_not_assigned: t.receptionClinicNotAssigned,
    not_found: t.notFoundError,
    validation_failed: t.validationError,
    doctor_pending_approval: t.doctorPendingApproval,
    doctor_application_rejected: t.doctorApplicationRejected,
    identity_conflict: t.emailAlreadyRegistered,
  };
  if (code && map[code]) return map[code];
  if (e instanceof ApiError) {
    if (e.status === 401) return t.sessionExpired;
    if (e.status === 403) return t.forbiddenError;
    if (e.status === 404) return t.notFoundError;
    if (e.status === 409) return t.slotConflictGeneric;
    if (e.status === 422 || e.status === 400) return fallback ?? t.validationError;
    if (e.status === 429) return t.accountLocked;
    if (e.status === 0) return t.networkError;
  }
  return fallback ?? t.genericError;
}
