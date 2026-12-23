import type { Dict } from './i18n';
import { errorText } from './errorText';

// Cairo date/time helpers live in ./time (single source, Low 3); re-exported
// under their historical names for existing callers.
export { cairoDateTime, cairoInputToUtc, cairoParts } from './time';
export { fmtDate as cairoDateLabel, fmtTime as cairoTime } from './time';

export function caseStatusLabel(status: string, t: Dict): string {
  switch (status) {
    case 'Open': return t.caseOpen;
    case 'Monitoring': return t.caseStatusMonitoring;
    case 'NeedsFollowUp': return t.caseStatusNeedsFollowUp;
    case 'Closed': return t.caseClosed;
    case 'AttentionRequired': return t.wsAttentionRequired;
    default: return t.unknownStatus;
  }
}

export function casePriorityLabel(priority: string, t: Dict): string {
  switch (priority) {
    case 'Routine': return t.casePriorityRoutine;
    case 'Watch': return t.casePriorityWatch;
    case 'PriorityFollowUp': return t.casePriorityPriorityFollowUp;
    default: return t.unknownStatus;
  }
}

export function caseStatusBadge(status: string): string {
  if (status === 'Closed') return 'inactive';
  if (status === 'NeedsFollowUp') return 'warn';
  if (status === 'Monitoring') return 'info-badge';
  return '';
}

export function casePriorityBadge(priority: string): string {
  if (priority === 'PriorityFollowUp') return 'danger-badge';
  if (priority === 'Watch') return 'warn';
  return 'muted-badge';
}

export function followUpLabel(status: string, t: Dict): string {
  switch (status) {
    case 'Scheduled': return t.followUpScheduled;
    case 'NeedsScheduling': return t.followUpNeedsScheduling;
    case 'NeedsRescheduling': return t.followUpNeedsRescheduling;
    case 'MissedAppointment': return t.followUpMissedAppointment;
    case 'Completed': return t.followUpCompleted;
    case 'Cancelled': return t.followUpCancelled;
    default: return t.unknownStatus;
  }
}

export function followUpBadge(status: string): string {
  switch (status) {
    case 'Scheduled': return 'info-badge';
    case 'NeedsScheduling': return 'warn';
    case 'NeedsRescheduling': return 'warn';
    case 'MissedAppointment': return 'danger-badge';
    case 'Cancelled': return 'danger-badge';
    default: return 'muted-badge';
  }
}

export function milestoneStatusLabel(status: string, t: Dict): string {
  if (status === 'Completed') return t.caseMilestoneCompleted;
  if (status === 'Cancelled') return t.caseMilestoneCancelled;
  return t.caseMilestonePending;
}

export function caseEventLabel(eventType: string, t: Dict): string {
  switch (eventType) {
    case 'Created': return t.caseEventCreated;
    case 'Updated': return t.caseEventUpdated;
    case 'StatusChanged': return t.caseEventStatus;
    case 'PriorityChanged': return t.caseEventPriority;
    case 'Closed': return t.caseEventClosed;
    case 'Reopened': return t.caseEventReopened;
    default: return t.unknownStatus;
  }
}

export function caseErrorText(t: Dict, e: unknown): string {
  const code = e instanceof Error ? e.message : '';
  const map: Record<string, string> = {
    case_version_conflict: t.caseConflict,
    case_already_closed: t.caseAlreadyClosed,
    case_not_closed: t.caseNotClosed,
    case_outcome_required: t.caseOutcomeRequired,
    case_label_invalid: t.caseLabelInvalid,
    case_priority_invalid: t.caseLabelInvalid,
    case_text_too_long: t.caseTextTooLong,
    milestone_title_invalid: t.milestoneInvalid,
    milestone_status_invalid: t.milestoneInvalid,
    milestone_terminal: t.milestoneTerminal,
    case_closed: t.caseClosedConflict,
    case_closed_reopen_first: t.caseClosedConflict,
    case_not_found: t.caseNotFound,
    milestone_not_found: t.recordUnavailable,
    encounter_not_found: t.recordUnavailable,
    note_not_found: t.recordUnavailable,
    follow_up_not_found: t.recordUnavailable,
    follow_up_not_schedulable: t.followUpAlreadyBooked,
    appointment_slot_conflict: t.slotConflict,
    follow_up_invalid: t.followUpInvalid,
    note_version_conflict: t.noteConflict,
    note_finalized_use_addendum: t.noteFinalImmutable,
    note_already_finalized: t.noteFinalImmutable,
    complete_appointment_first: t.completeAppointmentFirst,
    follow_up_terminal: t.followUpTerminal,
    wrap_up_concurrency_conflict: t.caseConflict,
    case_concurrency_conflict: t.caseConflict,
    link_concurrency_conflict: t.caseConflict,
  };
  return code && map[code] ? map[code] : errorText(t, e, t.clinicalSaveFailed);
}
