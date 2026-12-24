export type Role = 'Patient' | 'Doctor' | 'Receptionist' | 'PlatformAdmin';

export interface UserInfo {
  id: number;
  fullName: string;
  email: string;
  roles: string[];
  mustChangePassword?: boolean;
  phone?: string;
  /** Doctor profile photo (https URL), when the account is a doctor. */
  photoUrl?: string | null;
  doctorSetup?: {
    approvalStatus: string;
    hasActiveAssignment: boolean;
    hasActiveSchedule: boolean;
    isVisibleToPatients: boolean;
    isBookable: boolean;
  } | null;
}

/** Login/register/demo response: session lives in the HttpOnly cookie, no token in body. */
export interface AuthResponse {
  user: UserInfo;
}

export type AppointmentStatus =
  | 'Pending' | 'Confirmed' | 'CheckedIn' | 'InConsultation'
  | 'Completed' | 'Cancelled' | 'NoShow' | 'Rescheduled';
export type QueueStatus = 'NotStarted' | 'Open' | 'Paused' | 'Closed';
export type QueueEntryStatus =
  | 'Waiting' | 'Called' | 'InConsultation' | 'Completed' | 'Cancelled' | 'NoShow' | 'Skipped';
export type PaymentStatus =
  | 'Pending' | 'Paid' | 'Failed' | 'Cancelled' | 'Refunded' | 'PartiallyRefunded';
export type FollowUpStatus =
  | 'Scheduled' | 'NeedsScheduling' | 'NeedsRescheduling'
  | 'MissedAppointment' | 'Completed' | 'Cancelled';
export type DisplayDeviceStatus = 'Pending' | 'Active' | 'Expired' | 'Revoked';

export interface DoctorCard {
  doctorId: number;
  doctorName: string;
  specializationId: number;
  specialty: string;
  subtitle: string | null;
  /** Doctor photo (https URL); null/absent renders initials. */
  photoUrl?: string | null;
  clinicId: number;
  clinicName: string;
  clinicAddress: string;
  price: number;
  durationMinutes: number;
  rating: number | null;
  reviewCount: number;
  /** Earliest bookable slot across the doctor's clinics (UTC ISO), null when none. */
  nextAvailableAt: string | null;
  nextAvailableClinicId: number | null;
  /** Optional clinic coordinates for the map/distance (null when unset). */
  latitude?: number | null;
  longitude?: number | null;
}

/**
 * One real location photo of a clinic (facade/entrance/nearby landmark),
 * owned or rights-cleared by the clinic — never pulled from Facebook or
 * Google. `sourceName`/`attribution` are shown publicly with the photo.
 * `kind` is one of Facade | Entrance | Landmark | Street | Other
 * (frontend normalises casing/synonyms defensively). Max 8 per clinic.
 */
export interface ClinicPhoto {
  id: number;
  url: string;
  sourceName: string | null;
  attribution: string | null;
  captionAr: string | null;
  captionEn: string | null;
  kind: string;
  sortOrder: number;
}

/**
 * Add-photo body for POST /api/doctor/clinics/{clinicId}/photos and
 * POST /api/admin/clinics/{clinicId}/photos. URL must be https and not a
 * Facebook/Google CDN link; sourceName and attribution are required.
 */
export interface ClinicPhotoRequest {
  url: string;
  sourceName: string;
  attribution: string;
  captionAr: string | null;
  captionEn: string | null;
  kind: string;
  sortOrder?: number;
}

export interface Clinic {
  id: number;
  name: string;
  address: string;
  phone: string | null;
  /** Present on admin payloads; public list only returns active clinics. */
  isActive?: boolean;
  email?: string | null;
  /** Optional WGS84 coordinates; both null when the location is unset. */
  latitude?: number | null;
  longitude?: number | null;
  photos?: ClinicPhoto[];
}

/** POST /api/admin/clinics and PUT /api/admin/clinics/{id} body. */
export interface AdminClinicRequest {
  name: string;
  address: string;
  phone: string | null;
  email: string | null;
  latitude: number | null;
  longitude: number | null;
  /** Location photos saved atomically with the clinic (max 8). On edit
   * this is the full desired set; omitted/empty means no photos. */
  photos?: ClinicPhotoRequest[];
}

export interface Specialization {
  id: number;
  name: string;
}

export interface AvailabilitySession {
  sessionId: number;
  date: string;
  startMinutes: number;
  endMinutes: number;
  capacity: number | null;
  bookedCount: number;
  isBookable?: boolean;
  source?: string;
  busy: { startMinutes: number; durationMinutes: number }[];
}

export interface Availability {
  durationMinutes: number;
  price: number;
  currency: string;
  collectionModel: string;
  requiredOnlineAmount: number;
  clinicBalanceAmount: number;
  onlinePaymentsEnabled: boolean;
  today: string;
  nowMinutes: number;
  sessions: AvailabilitySession[];
}

export interface PublicCapabilities {
  onlinePaymentsEnabled: boolean;
}

export interface Appointment {
  id: number;
  sessionId: number;
  doctorId: number;
  clinicId: number;
  patientId: number;
  patientName: string;
  patientPhone: string | null;
  doctorName: string;
  specialty: string;
  clinicName: string;
  date: string;
  startMinutes: number;
  durationMinutes: number;
  price: number;
  queueNumber: number | null;
  status: AppointmentStatus;
  paymentId: number | null;
  paymentMethod: string | null;
  paymentStatus: PaymentStatus | null;
  paid: boolean;
  hasCapturedFunds: boolean;
  paymentAmount: number | null;
  financial: {
    consultationAmountMinor: number;
    requiredOnlineAmountMinor: number;
    grossCapturedMinor: number;
    confirmedRefundedMinor: number;
    netCapturedMinor: number;
    outstandingBalanceMinor: number;
    currency: string;
    collectionModel: string;
    financialStatus: string;
    bookingPaymentRequirement: string;
    hasCapturedFunds: boolean;
    fullyPaid: boolean;
  };
  refundedAmount: number;
  holdExpiresAt: string | null;
  rating: number | null;
  rescheduledFromId: number | null;
  /** No-show policy: patient must confirm attendance before the deadline. */
  attendanceConfirmedAtUtc: string | null;
  attendanceConfirmationDeadlineUtc: string | null;
  attendanceConfirmationRequired: boolean;
}

/** GET /api/appointments/no-show-standing */
export interface NoShowStanding {
  activePoints: number;
  restrictedUntilUtc: string | null;
  maxActiveBookings: number | null;
}

export interface DoctorQueuePatient {
  appointmentId: number; patientId: number; clinicId: number; patientName: string; clinicName: string;
  startMinutes: number; ticketNumber: number; entryStatus: QueueEntryStatus;
}

export interface DoctorWorkspaceOverview {
  doctorId: number;
  date: string;
  appointments: {
    appointmentId: number; patientId: number; clinicId: number; patientName: string; clinicName: string;
    date: string; startMinutes: number; status: AppointmentStatus; queueNumber: number | null;
    queueEntryStatus: QueueEntryStatus | null;
  }[];
  queue: { current: DoctorQueuePatient | null; next: DoctorQueuePatient[] };
  followUps: { patientName: string; patientId: number; item: DoctorFollowUp }[];
  cases: { caseId: number; patientId: number; clinicId: number; patientName: string; label: string;
    title: string; status: string; priority: string; updatedAtUtc: string }[];
}

export interface DoctorFollowUp {
  id: number; caseId: number | null; patientId: number; doctorId: number; clinicId: number;
  sourceAppointmentId: number; bookedAppointmentId: number | null;
  lastMissedAppointmentId?: number | null; lastMissedAtUtc?: string | null; lastMissedKind?: string | null;
  dueAtUtc: string; plan: string; status: FollowUpStatus; isMissed?: boolean; isOverdue: boolean;
  createdAtUtc: string; updatedAtUtc: string;
}

export interface DoctorTimeline {
  doctorId: number;
  patient: { id: number; name: string; dateOfBirth: string | null; genderId: number | null };
  encounters: { appointmentId: number; clinicId: number; clinicName: string; date: string; startMinutes: number;
    status: string; reason: string | null }[];
  cases: { caseId: number; clinicId: number; label: string; title: string; status: string;
    priority: string; summary: string; ongoingPlan: string; version: number; createdAtUtc: string;
    updatedAtUtc: string; closedAtUtc: string | null; closedOutcome: string | null;
    reopenCount: number; lastReopenedAtUtc: string | null }[];
  notes: { noteId: number; appointmentId: number; careCaseId: number | null; clinicId: number; body: string;
    status: string; version: number; authorUserId: number; createdAtUtc: string; updatedAtUtc: string;
    finalizedAtUtc: string | null; addenda: { addendumId: number; body: string; authorUserId: number; createdAtUtc: string }[] }[];
  followUps: DoctorFollowUp[];
}

export interface QueueWaitEstimate {
  queueStatus: QueueStatus;
  entryStatus: QueueEntryStatus;
  ticketNumber: number;
  patientsAhead: number;
  minWaitMinutes: number | null;
  expectedWaitMinutes: number | null;
  maxWaitMinutes: number | null;
  confidence: 'high' | 'low' | 'none';
  generatedAtUtc: string;
  queueVersion: number;
  timezone: string;
}

export interface QueueEntrySnapshot {
  id: number;
  ticketNumber: number;
  status: QueueEntryStatus;
  appointmentId: number;
  /** Staff snapshots only; absent/null on patient-facing payloads. */
  patientName?: string | null;
  joinedAtUtc: string;
  waitEstimate: QueueWaitEstimate;
}

export interface QueueSnapshot {
  id: number;
  doctorSessionId: number;
  status: QueueStatus;
  version: number;
  queueVersion: number;
  nextTicketNumber: number;
  currentTicketNumber: number | null;
  generatedAtUtc: string;
  entries: QueueEntrySnapshot[];
}

/** Round 6E waiting-room display DTO: operational ticket data only, never patient PII. */
export interface QueueDisplaySnapshot {
  sessionId: number;
  queueVersion: number;
  queueStatus: QueueStatus;
  updatedAtUtc: string;
  clinicName: string;
  doctorName: string;
  roomLabel: string | null;
  currentTicketNumber: number | null;
  currentEntryStatus: QueueEntryStatus | null;
  upcomingTicketNumbers: number[];
}

export interface QueueDisplayDeviceRow {
  id: number;
  label: string | null;
  createdAtUtc: string;
  pairedAtUtc: string | null;
  expiresAtUtc: string | null;
  revokedAtUtc: string | null;
  lastSeenAtUtc: string | null;
  status: DisplayDeviceStatus;
}

export interface DisplayPairingCreated {
  deviceId: number;
  sessionId: number;
  code: string;
  expiresAtUtc: string;
}

export type FamilyRelationship =
  | 'Son' | 'Daughter' | 'Father' | 'Mother' | 'Spouse' | 'Brother' | 'Sister';

export interface PatientProfile {
  id: number;
  fullName: string;
  relationshipType: string | null;
  phone: string | null;
}

export interface PatientHistory {
  patients: PatientProfile[];
  patient: PatientProfile | null;
  encounters: {
    appointmentId: number; date: string; startMinutes: number; doctorName: string;
    clinicName: string; reason: string | null; status: string;
  }[];
  notes: {
    appointmentId: number; body: string; finalizedAtUtc: string;
    addenda: { body: string; createdAtUtc: string }[];
  }[];
  followUps: {
    id: number; dueAtUtc: string; plan: string; status: string; doctorName: string;
    clinicName: string; bookedAppointmentId: number | null;
  }[];
}

export interface AppNotification {
  id: number;
  title: string;
  body: string;
  isRead: boolean;
  createdAt: string;
  relatedAppointmentId: number | null;
}

export interface SessionRow {
  sessionId: number;
  doctorId: number;
  clinicId: number;
  doctorName: string;
  clinicName: string;
  date: string;
  startMinutes: number;
  endMinutes: number;
  capacity: number | null;
  bookedCount: number;
  isBookable?: boolean;
  source?: string;
}

export interface Reports {
  totalAppointments: number;
  totalDoctors: number;
  totalClinics: number;
  totalPatients: number;
  totalUsers: number;
  revenue: number;
  grossRevenue: number;
  refundedTotal: number;
  onlineDeposits?: number;
  cashCollected?: number;
  outstandingClinicBalances?: number;
  pendingRefundReservations?: number;
  reconciliationExceptions?: number;
  paidCount: number;
  pendingHolds: number;
  byStatus: { status: string; count: number }[];
  byClinic: {
    clinicId: number;
    clinicName: string;
    appointments: number;
    completed: number;
    revenue: number;
  }[];
}

// ---------- V2.1: schedules, exceptions, admin, payments, public profiles ----------

export interface Schedule {
  scheduleId: number;
  doctorId: number;
  clinicId: number;
  doctorName: string;
  clinicName: string;
  dayOfWeek: number;
  startTime: string;
  endTime: string;
  slotDurationMinutes: number;
  maxPatients: number | null;
  isActive: boolean;
}

export interface ScheduleException {
  exceptionId: number;
  doctorId: number;
  clinicId: number;
  doctorName: string;
  clinicName: string;
  date: string;
  startTime: string | null;
  endTime: string | null;
  isAvailable: boolean;
  reason: string | null;
}

export interface SchedulesResponse {
  schedules: Schedule[];
  exceptions: ScheduleException[];
}

export interface SessionSyncSummary {
  added: number;
  updated: number;
  adopted: number;
  removed: number;
  kept: number;
  expiredHolds?: number;
}

export interface AdminUser {
  id: number;
  fullName: string;
  email: string;
  phone: string | null;
  isActive: boolean;
  roles: string[];
  createdAt: string;
  lastLoginAt: string | null;
}

export interface AdminDoctor {
  doctorId: number;
  userId: number;
  fullName: string;
  email: string;
  phone: string | null;
  specializationId: number;
  specialty: string;
  subtitle: string | null;
  photoUrl?: string | null;
  isActive: boolean;
}

export interface ReceptionistRow {
  id: number;
  userId: number;
  fullName: string;
  email: string;
  phone: string | null;
  isActive: boolean;
  clinics: { clinicId: number; clinicName: string }[];
  createdAt: string;
}

export interface AssignmentRow {
  doctorId: number;
  doctorName: string;
  doctorActive: boolean;
  clinicId: number;
  clinicName: string;
  clinicActive: boolean;
  price: number;
  durationMinutes: number;
  maxPatientsPerDay: number | null;
  isActive: boolean;
}

export interface ReviewRow {
  reviewId: number;
  appointmentId: number;
  rating: number;
  comment: string | null;
  isVisible: boolean;
  createdAt: string;
  patientName: string;
  doctorName: string;
  clinicName: string;
  date: string;
}

export interface ContactMessageRow {
  id: number;
  fullName: string;
  email: string;
  phone: string | null;
  subject: string;
  message: string;
  isRead: boolean;
  createdAt: string;
}

export interface PaymentRefundRow {
  refundId: number;
  amount: number;
  reason: string | null;
  createdAt: string;
}

export interface PaymentRow {
  paymentId: number;
  appointmentId: number;
  patientName: string | null;
  doctorName: string | null;
  clinicName: string | null;
  date: string | null;
  startMinutes: number;
  appointmentStatus: AppointmentStatus | null;
  method: string | null;
  status: PaymentStatus;
  amount: number;
  refundedAmount: number;
  refundableAmount: number;
  paidAt: string | null;
  transactionReference: string | null;
  createdAt: string;
  refunds: PaymentRefundRow[] | null;
}

export interface AdminPaymentsResponse {
  summary: {
    count: number;
    grossCollected: number;
    refundedTotal: number;
    netCollected: number;
    pending: number;
  };
  payments: PaymentRow[];
}

export interface PublicDoctorProfile {
  doctorId: number;
  doctorName: string;
  specializationId: number;
  specialty: string;
  subtitle: string | null;
  achievement: string | null;
  practiceStartDate: string | null;
  photoUrl: string | null;
  rating: number | null;
  reviewCount: number;
  nextAvailableAt?: string | null;
  nextAvailableClinicId?: number | null;
  ratingBreakdown: { stars: number; count: number }[];
  clinics: {
    clinicId: number;
    clinicName: string;
    clinicAddress: string;
    clinicPhone: string | null;
    price: number;
    durationMinutes: number;
    nextAvailableAt?: string | null;
    latitude?: number | null;
    longitude?: number | null;
  }[];
  reviews: {
    rating: number;
    comment: string | null;
    createdAt: string;
    patientName: string;
  }[];
}

export interface PublicClinicProfile {
  clinicId: number;
  name: string;
  address: string;
  phone: string | null;
  email: string | null;
  /** Optional WGS84 coordinates; both null when the location is unset. */
  latitude?: number | null;
  longitude?: number | null;
  /** Real location photos (max 8), ordered by sortOrder. */
  photos?: ClinicPhoto[];
  doctors: {
    doctorId: number;
    doctorName: string;
    specializationId: number;
    specialty: string;
    subtitle: string | null;
    clinicId: number;
    clinicName: string;
    clinicAddress: string;
    price: number;
    durationMinutes: number;
    rating: number | null;
    reviewCount: number;
    nextAvailableAt?: string | null;
    nextAvailableClinicId?: number | null;
    latitude?: number | null;
    longitude?: number | null;
    photoUrl?: string | null;
  }[];
  schedules: {
    doctorId: number;
    doctorName: string;
    dayOfWeek: number;
    startTime: string;
    endTime: string;
  }[];
}

/**
 * POST /api/auth/password-reset/request { email } — always returns the same
 * generic acknowledgement whether or not the email is registered. No email
 * is sent (SMTP was removed by product decision): reception/admin issue a
 * secret one-time reset link instead, see AdminPasswordResetLink.
 */
export interface PasswordResetRequestResponse {
  ok?: boolean;
  message?: string;
}

/**
 * POST /api/admin/users/{id}/password-reset-link — one-time secret link the
 * admin copies and hands to the user through a trusted channel. `resetPath`
 * is app-relative (e.g. `/#resetPassword=<token>`); it is shown once only.
 */
export interface AdminPasswordResetLink {
  resetPath: string;
  expiresAtUtc: string;
}

/** POST /api/reception/patients/{patientId}/password-reset-link — same
 * one-time secret link, scoped to patients of the receptionist's clinics. */
export type ReceptionPasswordResetLink = AdminPasswordResetLink;

/** GET /api/admin/no-show-strikes — ids only, no patient names (PII). */
export interface NoShowStrikeRow {
  id: number;
  userId: number;
  patientId: number;
  appointmentId: number;
  kind: 'LateCancel' | 'AutoCancelUnconfirmed' | 'NoShow' | 'QueueNoShow' | 'AutoNoShow';
  points: number;
  createdAtUtc: string;
  expiresAtUtc: string;
  revokedAtUtc: string | null;
  revokedByUserId: number | null;
  revokeReason: string | null;
}

/** GET /api/admin/payments/attempts/reconciliation */
export interface ReconciliationAttemptRow {
  attemptId: number;
  appointmentId: number;
  purpose: string;
  provider: string;
  amountMinor: number;
  currency: string;
  status: string;
  failureCode: string | null;
  createdAtUtc: string;
  expiresAtUtc: string;
}

export interface AuditLogItem {
  id: number;
  occurredAtUtc: string;
  actorUserId: number | null;
  actorRole: string;
  action: string;
  entityType: string;
  entityId: string | null;
  outcome: 'Success' | 'Failure' | 'Denied';
  correlationId: string;
  ipAddress: string | null;
  details: Record<string, string | number | boolean | null> | null;
}

export interface AuditLogsResponse {
  page: number;
  pageSize: number;
  total: number;
  totalPages: number;
  items: AuditLogItem[];
}

// ----- Session transport: HttpOnly cookie `ehgezly-auth` set by the server (H1). -----
// No token is ever stored in localStorage/sessionStorage or read by JS. Every
// request sends same-origin credentials plus the CSRF header the server requires
// for cookie-authenticated mutations.

export class ApiError extends Error {
  status: number;
  code: string;
  constructor(code: string, status: number) {
    super(code);
    this.name = 'ApiError';
    this.code = code;
    this.status = status;
  }
}

type UnauthorizedHandler = () => void;
let unauthorizedHandler: UnauthorizedHandler | null = null;

/** App registers the central 401 handler (clear user state, show login, toast) (H2). */
export function setUnauthorizedHandler(handler: UnauthorizedHandler | null): void {
  unauthorizedHandler = handler;
}

export interface ApiOptions extends RequestInit {
  /** Per-request timeout; default 30s (M2). */
  timeoutMs?: number;
  /** Bootstrap/auth calls handle 401 themselves and must not trigger the central handler. */
  suppressUnauthorizedHandler?: boolean;
}

const DEFAULT_TIMEOUT_MS = 30000;

async function requestJson<T>(path: string, options: ApiOptions): Promise<T> {
  const { timeoutMs = DEFAULT_TIMEOUT_MS, suppressUnauthorizedHandler, signal, ...init } = options;
  const headers = new Headers(init.headers);
  headers.set('X-EhGezly-Client', 'web');
  const hasBody = init.body != null && init.body !== '';
  if (hasBody && !headers.has('Content-Type')) headers.set('Content-Type', 'application/json');

  const controller = new AbortController();
  let timedOut = false;
  const timer = setTimeout(() => { timedOut = true; controller.abort(); }, timeoutMs);
  const onCallerAbort = () => controller.abort();
  if (signal) {
    if (signal.aborted) controller.abort();
    else signal.addEventListener('abort', onCallerAbort, { once: true });
  }

  let res: Response;
  try {
    res = await fetch(path, {
      ...init,
      headers,
      credentials: 'same-origin',
      cache: 'no-store',
      signal: controller.signal,
    });
  } catch (e) {
    if (timedOut) throw new ApiError('timeout', 0);
    if (e instanceof DOMException && e.name === 'AbortError') throw e;
    throw new ApiError('network_error', 0);
  } finally {
    clearTimeout(timer);
    if (signal) signal.removeEventListener('abort', onCallerAbort);
  }

  if (res.status === 204) return undefined as T;
  const data: unknown = await res.json().catch(() => null);
  if (!res.ok) {
    const record = (data && typeof data === 'object') ? data as Record<string, unknown> : {};
    const code = typeof record.code === 'string' && record.code
      ? record.code
      : typeof record.error === 'string' && record.error
        ? record.error
        : res.status === 401 ? 'unauthorized'
          : res.status === 403 ? 'forbidden'
            : res.status === 404 ? 'not_found'
              : 'request_failed';
    if (res.status === 401 && !suppressUnauthorizedHandler) unauthorizedHandler?.();
    throw new ApiError(code, res.status);
  }
  return data as T;
}

export function api<T>(path: string, options: ApiOptions = {}): Promise<T> {
  return requestJson<T>(path, options);
}

export const post = <T,>(path: string, body: unknown, options: ApiOptions = {}) =>
  api<T>(path, { ...options, method: 'POST', body: JSON.stringify(body) });

export const put = <T,>(path: string, body: unknown, options: ApiOptions = {}) =>
  api<T>(path, { ...options, method: 'PUT', body: JSON.stringify(body) });

export const del = <T,>(path: string, options: ApiOptions = {}) =>
  api<T>(path, { ...options, method: 'DELETE' });

// ----- Runtime validation at critical boundaries (M14) -----

function isRecord(v: unknown): v is Record<string, unknown> {
  return typeof v === 'object' && v !== null && !Array.isArray(v);
}

export function parseUserInfo(data: unknown): UserInfo {
  if (!isRecord(data)
    || typeof data.id !== 'number'
    || typeof data.fullName !== 'string'
    || typeof data.email !== 'string'
    || !Array.isArray(data.roles)
    || !data.roles.every((r) => typeof r === 'string')) {
    throw new ApiError('invalid_response', 0);
  }
  return {
    id: data.id,
    fullName: data.fullName,
    email: data.email,
    roles: data.roles as string[],
    mustChangePassword: data.mustChangePassword === true,
    phone: typeof data.phone === 'string' ? data.phone : undefined,
  };
}

export function parseAuthResponse(data: unknown): AuthResponse {
  if (!isRecord(data)) throw new ApiError('invalid_response', 0);
  return { user: parseUserInfo(data.user) };
}

/** Bootstrap: 401 = logged out; network/timeout errors propagate so the UI can retry. */
export async function fetchMe(): Promise<UserInfo> {
  const data = await api<unknown>('/api/me', { suppressUnauthorizedHandler: true });
  return parseUserInfo(data);
}

/** Extracts a safe download filename from Content-Disposition, if present. */
export function filenameFromContentDisposition(
  header: string | null, fallback: string,
): string {
  if (!header) return fallback;
  const star = header.match(/filename\*\s*=\s*UTF-8''([^;]+)/i);
  const plain = header.match(/filename\s*=\s*"?([^";]+)"?/i);
  const raw = star?.[1] ?? plain?.[1];
  if (!raw) return fallback;
  let name = raw.trim();
  try { name = decodeURIComponent(name); } catch { /* keep raw name */ }
  // Never let a server-supplied name escape the download folder.
  name = name.replace(/[\\/]/g, '_').replace(/^\.+/, '').trim();
  return name || fallback;
}

export interface DownloadedFile {
  blob: Blob;
  filename: string;
}

/**
 * Authenticated file download (same-origin cookie + CSRF header, like every
 * other request). Errors keep the unified ApiError shape so errorText works.
 */
export async function downloadFile(
  path: string, fallbackFilename: string, options: ApiOptions = {},
): Promise<DownloadedFile> {
  const { timeoutMs = DEFAULT_TIMEOUT_MS, suppressUnauthorizedHandler, signal, ...init } = options;
  const headers = new Headers(init.headers);
  headers.set('X-EhGezly-Client', 'web');
  const controller = new AbortController();
  let timedOut = false;
  const timer = setTimeout(() => { timedOut = true; controller.abort(); }, timeoutMs);
  const onCallerAbort = () => controller.abort();
  if (signal) {
    if (signal.aborted) controller.abort();
    else signal.addEventListener('abort', onCallerAbort, { once: true });
  }
  try {
    const res = await fetch(path, {
      ...init,
      headers,
      credentials: 'same-origin',
      cache: 'no-store',
      signal: controller.signal,
    });
    if (!res.ok) {
      const data: unknown = await res.json().catch(() => null);
      const record = isRecord(data) ? data : {};
      const code = typeof record.code === 'string' && record.code
        ? record.code
        : typeof record.error === 'string' && record.error
          ? record.error
          : res.status === 401 ? 'unauthorized'
            : res.status === 403 ? 'forbidden'
              : res.status === 404 ? 'not_found'
                : 'request_failed';
      if (res.status === 401 && !suppressUnauthorizedHandler) unauthorizedHandler?.();
      throw new ApiError(code, res.status);
    }
    return {
      blob: await res.blob(),
      filename: filenameFromContentDisposition(
        res.headers.get('Content-Disposition'), fallbackFilename),
    };
  } catch (e) {
    if (e instanceof ApiError) throw e;
    if (timedOut) throw new ApiError('timeout', 0);
    if (e instanceof DOMException && e.name === 'AbortError') throw e;
    throw new ApiError('network_error', 0);
  } finally {
    clearTimeout(timer);
    if (signal) signal.removeEventListener('abort', onCallerAbort);
  }
}

/** GET /api/admin/reports/export.csv?from&to — admin reports CSV export. */
export function downloadReportsCsv(from: string, to: string): Promise<DownloadedFile> {
  const q = new URLSearchParams();
  if (from) q.set('from', from);
  if (to) q.set('to', to);
  const qs = q.toString();
  return downloadFile(
    `/api/admin/reports/export.csv${qs ? `?${qs}` : ''}`, 'ehgezly-reports.csv');
}

export function parseQueueSnapshot(data: unknown): QueueSnapshot {
  if (!isRecord(data)
    || typeof data.doctorSessionId !== 'number'
    || typeof data.queueVersion !== 'number'
    || typeof data.status !== 'string'
    || !Array.isArray(data.entries)) {
    throw new ApiError('invalid_response', 0);
  }
  return data as unknown as QueueSnapshot;
}

export function parseDisplaySnapshot(data: unknown): QueueDisplaySnapshot {
  if (!isRecord(data)
    || typeof data.sessionId !== 'number'
    || typeof data.queueVersion !== 'number'
    || typeof data.queueStatus !== 'string'
    || !Array.isArray(data.upcomingTicketNumbers)) {
    throw new ApiError('invalid_response', 0);
  }
  return data as unknown as QueueDisplaySnapshot;
}

// ----- Round 6E: waiting-room display session metadata and REST helpers -----
// Only non-secret display session metadata is held here. Credential: same-origin HttpOnly cookie.
let displayAuthMemory: DisplayAuthState | null = null;

export interface DisplayAuthState {
  sessionId: number;
  expiresAtUtc: string;
}

export function getDisplayAuth(): DisplayAuthState | null {
  return displayAuthMemory;
}

export function setDisplayAuth(auth: DisplayAuthState | null): void {
  displayAuthMemory = auth;
}

/** Display errors share the unified ApiError shape (status + code). */
export class DisplayApiError extends ApiError {
  constructor(message: string, status: number) {
    super(message, status);
    this.name = 'DisplayApiError';
  }
}

/** Display-only REST request: same-origin cookie, CSRF header, timeout; never a staff credential. */
export async function displayRequest<T>(
  path: string,
  options: ApiOptions = {},
): Promise<T> {
  try {
    return await requestJson<T>(path, { ...options, suppressUnauthorizedHandler: true });
  } catch (e) {
    if (e instanceof ApiError) throw new DisplayApiError(e.code, e.status);
    throw e;
  }
}

export async function fetchDisplaySnapshot(): Promise<QueueDisplaySnapshot> {
  const data = await displayRequest<unknown>('/api/display/snapshot', { method: 'GET' });
  return parseDisplaySnapshot(data);
}

// ----- Round 7B: longitudinal case management, follow-up reconciliation, safe handoffs -----

export type CaseStatus = 'Open' | 'Monitoring' | 'NeedsFollowUp' | 'Closed';
export type CasePriority = 'Routine' | 'Watch' | 'PriorityFollowUp';

export interface CaseClinicOption {
  clinicId: number;
  clinicName: string;
}

export interface CaseListItem {
  caseId: number;
  patientId: number;
  patientName: string;
  patientPhone: string | null;
  clinicId: number;
  clinicName: string;
  doctorId: number;
  title: string;
  status: CaseStatus | string;
  priority: CasePriority | string;
  version: number;
  lastVisitDate: string | null;
  nextFollowUpDueAtUtc: string | null;
  hasOverdueFollowUp: boolean;
  hasMissedFollowUp: boolean;
  pendingMilestoneCount: number;
  hasOverdueMilestone: boolean;
  needsAttention: boolean;
  updatedAtUtc: string;
  closedAtUtc: string | null;
}

export interface CaseListResponse {
  clinics: CaseClinicOption[];
  items: CaseListItem[];
  total: number;
}

export interface CaseHeader {
  caseId: number;
  patientId: number;
  doctorId: number;
  patientName: string;
  patientPhone: string | null;
  clinicId: number;
  clinicName: string;
  title: string;
  label: string;
  priority: CasePriority | string;
  summary: string;
  ongoingPlan: string;
  status: CaseStatus | string;
  version: number;
  sourceAppointmentId: number | null;
  createdAtUtc: string;
  updatedAtUtc: string;
  closedAtUtc: string | null;
  closedOutcome: string | null;
  reopenCount: number;
  lastReopenedAtUtc: string | null;
}

export interface CaseMilestone {
  milestoneId: number;
  caseId: number;
  title: string;
  description: string | null;
  targetDate: string;
  status: 'Pending' | 'Completed' | 'Cancelled' | string;
  linkedAppointmentId: number | null;
  createdAtUtc: string;
  updatedAtUtc: string;
  completedAtUtc: string | null;
  isOverdue: boolean;
}

export interface CaseEncounter {
  appointmentId: number;
  clinicId: number;
  date: string;
  startMinutes: number;
  status: string;
  reason: string | null;
  linkedAtUtc: string;
}

export interface CaseNote {
  noteId: number;
  appointmentId: number;
  clinicId: number;
  body: string;
  status: string;
  version: number;
  authorUserId: number;
  createdAtUtc: string;
  updatedAtUtc: string;
  finalizedAtUtc: string | null;
  addenda: { addendumId: number; body: string; authorUserId: number; createdAtUtc: string }[];
}

export interface CaseHistoryRow {
  historyId: number;
  eventType: string;
  fromStatus: string | null;
  toStatus: string | null;
  fromPriority: string | null;
  toPriority: string | null;
  outcome: string | null;
  actorUserId: number;
  createdAtUtc: string;
}

export interface CaseTimelineItem {
  kind: 'CaseEvent' | 'Encounter' | 'Note' | 'Addendum' | 'Milestone' | 'FollowUp' | 'FollowUpEvent' | string;
  atUtc: string;
  [key: string]: unknown;
}

export interface CaseDetail {
  header: CaseHeader;
  milestones: CaseMilestone[];
  encounters: CaseEncounter[];
  notes: CaseNote[];
  followUps: DoctorFollowUp[];
  history: CaseHistoryRow[];
  timeline: CaseTimelineItem[];
}

export interface FollowUpSlot {
  sessionId: number;
  date: string;
  startMinutes: number;
  durationMinutes: number;
}

export interface FollowUpPreset {
  key: string;
  date: string;
  dueAtUtc: string;
}

export interface FollowUpPresetsResponse {
  generatedAtUtc: string;
  timezone: string;
  presets: FollowUpPreset[];
}

export interface PatientBrief {
  patient: { id: number; name: string };
  generatedAtUtc: string;
  activeCases: {
    caseId: number; title: string; label: string; clinicId: number; clinicName: string;
    status: string; priority: string; summary: string; ongoingPlan: string; version: number;
    updatedAtUtc: string; pendingMilestoneCount: number;
  }[];
  pendingMilestones: {
    milestoneId: number; caseId: number; caseTitle: string | null; title: string;
    description: string | null; targetDate: string; status: string;
    linkedAppointmentId: number | null; isOverdue: boolean;
  }[];
  followUps: (DoctorFollowUp & {
    lastMissedAtUtc: string | null; lastMissedKind: string | null; isMissed: boolean;
    isDueSoon: boolean; caseTitle: string | null; sourceAppointmentId: number;
    patientId: number; doctorId: number; clinicId: number;
  })[];
  lastFinalizedNote: {
    noteId: number; appointmentId: number; finalizedAtUtc: string; preview: string;
  } | null;
}

/** Receptionist DTO: scheduling identifiers only — never clinical content. */
export interface ReceptionFollowUp {
  followUpId: number;
  clinicId: number;
  doctorId: number;
  doctorName: string;
  patientId: number;
  patientName: string;
  patientPhone: string | null;
  recommendedAtUtc: string;
  status: string;
  linkedAppointmentId: number | null;
}

/** Patient DTO: minimal scheduling fields only — zero clinical content. */
export interface PatientFollowUp {
  followUpId: number;
  clinicId: number;
  clinicName: string;
  doctorId: number;
  doctorName: string;
  recommendedAtUtc: string;
  status: string;
  linkedAppointmentId: number | null;
}

export interface WrapUpRequest {
  caseId?: number | null;
  newCaseTitle?: string | null;
  casePriority?: string | null;
  caseSummary?: string | null;
  caseOngoingPlan?: string | null;
  noteBody?: string | null;
  noteVersion?: number | null;
  finalizeNote?: boolean;
  completeMilestoneIds?: number[];
  fulfillFollowUpId?: number | null;
  nextFollowUpDueAtUtc?: string | null;
  nextFollowUpPlan?: string | null;
  nextFollowUpBookNow?: { sessionId: number; startMinutes: number } | null;
}


export interface DoctorApplication {
  doctorId: number;
  userId: number;
  fullName: string;
  email: string;
  phone: string;
  specializationId: number;
  specialty: string;
  licenseNumber: string | null;
  bio: string | null;
  experienceYears: number | null;
  approvalStatus: string;
  rejectionReason: string | null;
  requestedClinicId: number | null;
  requestedClinicName: string | null;
  requestedClinicAddress: string | null;
  requestsNewClinic: boolean;
  createdAt: string;
  reviewedAtUtc: string | null;
}

/** A clinic linked to the signed-in doctor (GET /api/doctor/clinics). */
export interface MyClinic {
  clinicId: number;
  name: string;
  address: string;
  city: string | null;
  phone: string | null;
  email: string | null;
  clinicActive: boolean;
  isCreator: boolean;
  canEditClinicDetails: boolean;
  assignmentActive: boolean;
  price: number;
  durationMinutes: number;
  maxPatientsPerDay: number | null;
  workingDays: number[];
  startTime: string | null;
  endTime: string | null;
  /** Optional WGS84 coordinates; both null when the location is unset. */
  latitude?: number | null;
  longitude?: number | null;
  photos?: ClinicPhoto[];
}

/** POST /api/doctor/clinics and PUT /api/doctor/clinics/{id} body. */
export interface DoctorClinicRequest {
  name: string;
  address: string;
  city: string | null;
  phone: string | null;
  price: number;
  durationMinutes: number;
  maxPatientsPerDay: number | null;
  workingDays: number[];
  startTime: string;
  endTime: string;
  latitude: number | null;
  longitude: number | null;
  /** Location photos saved atomically with the clinic (max 8). On edit
   * this is the full desired set; omitted/empty means no photos. */
  photos?: ClinicPhotoRequest[];
}
