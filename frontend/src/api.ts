export interface UserInfo {
  id: number;
  fullName: string;
  email: string;
  roles: string[];
}

export interface DoctorCard {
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
}

export interface Clinic {
  id: number;
  name: string;
  address: string;
  phone: string | null;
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
  status: string;
  paymentId: number | null;
  paymentMethod: string | null;
  paymentStatus: string | null;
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
}

export interface DoctorQueuePatient {
  appointmentId: number; patientId: number; clinicId: number; patientName: string; clinicName: string;
  startMinutes: number; ticketNumber: number; entryStatus: string;
}

export interface DoctorWorkspaceOverview {
  doctorId: number;
  date: string;
  appointments: {
    appointmentId: number; patientId: number; clinicId: number; patientName: string; clinicName: string;
    date: string; startMinutes: number; status: string; queueNumber: number | null;
    queueEntryStatus: string | null;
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
  dueAtUtc: string; plan: string; status: string; isMissed?: boolean; isOverdue: boolean;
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
  queueStatus: string;
  entryStatus: string;
  ticketNumber: number;
  patientsAhead: number;
  minWaitMinutes: number | null;
  expectedWaitMinutes: number | null;
  maxWaitMinutes: number | null;
  confidence: 'high' | 'low' | 'none' | string;
  generatedAtUtc: string;
  queueVersion: number;
  timezone: string;
}

export interface QueueEntrySnapshot {
  id: number;
  ticketNumber: number;
  status: string;
  appointmentId: number;
  joinedAtUtc: string;
  waitEstimate: QueueWaitEstimate;
}

export interface QueueSnapshot {
  id: number;
  doctorSessionId: number;
  status: string;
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
  queueStatus: string;
  updatedAtUtc: string;
  clinicName: string;
  doctorName: string;
  roomLabel: string | null;
  currentTicketNumber: number | null;
  currentEntryStatus: string | null;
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
  status: 'Pending' | 'Active' | 'Expired' | 'Revoked' | string;
}

export interface DisplayPairingCreated {
  deviceId: number;
  sessionId: number;
  code: string;
  expiresAtUtc: string;
}

export interface PatientProfile {
  id: number;
  fullName: string;
  relationshipType: string | null;
  phone: string | null;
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
  appointmentStatus: string | null;
  method: string | null;
  status: string;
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
  ratingBreakdown: { stars: number; count: number }[];
  clinics: {
    clinicId: number;
    clinicName: string;
    clinicAddress: string;
    clinicPhone: string | null;
    price: number;
    durationMinutes: number;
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
  }[];
  schedules: {
    doctorId: number;
    doctorName: string;
    dayOfWeek: number;
    startTime: string;
    endTime: string;
  }[];
}

export interface ForgotPasswordResponse {
  ok: boolean;
  message: string;
  demo: { token: string; expiresInMinutes: number; note: string } | null;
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

const TOKEN_KEY = 'ehgezly-token';

export function getToken(): string | null {
  return localStorage.getItem(TOKEN_KEY);
}
export function setToken(token: string | null) {
  if (token) localStorage.setItem(TOKEN_KEY, token);
  else localStorage.removeItem(TOKEN_KEY);
}

export async function api<T>(path: string, options: RequestInit = {}): Promise<T> {
  const headers: Record<string, string> = { 'Content-Type': 'application/json' };
  const token = getToken();
  if (token) headers.Authorization = `Bearer ${token}`;
  const res = await fetch(path, { ...options, headers });
  const data = await res.json().catch(() => ({}));
  if (!res.ok) {
    const msg =
      (data as { error?: string }).error ??
      Object.values((data as { errors?: Record<string, string[]> }).errors ?? {})
        .flat()
        .join(' ') ??
      `Request failed (${res.status})`;
    throw new Error(msg || `Request failed (${res.status})`);
  }
  return data as T;
}

export const post = <T,>(path: string, body: unknown) =>
  api<T>(path, { method: 'POST', body: JSON.stringify(body) });

export const put = <T,>(path: string, body: unknown) =>
  api<T>(path, { method: 'PUT', body: JSON.stringify(body) });

export const del = <T,>(path: string) =>
  api<T>(path, { method: 'DELETE' });

// ----- Round 6E: waiting-room display credential storage and REST helpers -----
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

/** Error carrying the HTTP status; never includes credentials or request headers. */
export class DisplayApiError extends Error {
  status: number;
  constructor(message: string, status: number) {
    super(message);
    this.name = 'DisplayApiError';
    this.status = status;
  }
}

/** Display-only REST request. It sends same-origin cookies, never staff/patient bearer auth. */
export async function displayRequest<T>(
  path: string,
  options: RequestInit = {},
): Promise<T> {
  const headers: Record<string, string> = { 'Content-Type': 'application/json' };
  const res = await fetch(path, { ...options, headers, cache: 'no-store', credentials: 'same-origin' });
  const data = await res.json().catch(() => ({}));
  if (!res.ok) {
    const msg = (data as { error?: string }).error ?? `Request failed (${res.status})`;
    throw new DisplayApiError(msg, res.status);
  }
  return data as T;
}

export function fetchDisplaySnapshot(): Promise<QueueDisplaySnapshot> {
  return displayRequest<QueueDisplaySnapshot>('/api/display/snapshot', { method: 'GET' });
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
