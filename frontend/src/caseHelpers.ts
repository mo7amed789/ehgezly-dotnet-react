import type { Dict, Lang } from './i18n';

export function cairoDateTime(iso: string, lang: Lang): string {
  return new Date(iso).toLocaleString(lang === 'ar' ? 'ar-EG' : 'en-GB', {
    dateStyle: 'medium', timeStyle: 'short', timeZone: 'Africa/Cairo',
  });
}

export function cairoDateLabel(day: string, lang: Lang): string {
  return new Date(day + 'T12:00:00').toLocaleDateString(lang === 'ar' ? 'ar-EG' : 'en-GB', {
    weekday: 'short', day: 'numeric', month: 'short',
  });
}

export function cairoTime(minutes: number, lang: Lang): string {
  const h = Math.floor(minutes / 60);
  const m = String(minutes % 60).padStart(2, '0');
  const suffix = lang === 'ar' ? (h >= 12 ? 'م' : 'ص') : h >= 12 ? 'PM' : 'AM';
  return `${h % 12 || 12}:${m} ${suffix}`;
}

export function cairoParts(iso: string): { date: string; minutes: number } {
  const parts = new Intl.DateTimeFormat('en-GB', {
    timeZone: 'Africa/Cairo', year: 'numeric', month: '2-digit',
    day: '2-digit', hour: '2-digit', minute: '2-digit', hourCycle: 'h23',
  }).formatToParts(new Date(iso));
  const get = (type: string) => parts.find((part) => part.type === type)?.value ?? '00';
  return {
    date: `${get('year')}-${get('month')}-${get('day')}`,
    minutes: Number(get('hour')) * 60 + Number(get('minute')),
  };
}

export function cairoInputToUtc(value: string): string {
  const [date, time] = value.split('T');
  const [year, month, day] = date.split('-').map(Number);
  const [hour, minute] = time.split(':').map(Number);
  const wallClockAsUtc = Date.UTC(year, month - 1, day, hour, minute);
  const parts = new Intl.DateTimeFormat('en-GB', {
    timeZone: 'Africa/Cairo', year: 'numeric', month: '2-digit',
    day: '2-digit', hour: '2-digit', minute: '2-digit', hourCycle: 'h23',
  }).formatToParts(new Date(wallClockAsUtc));
  const get = (type: string) => Number(parts.find((part) => part.type === type)?.value ?? '0');
  const renderedWallAsUtc = Date.UTC(get('year'), get('month') - 1, get('day'), get('hour'), get('minute'));
  return new Date(wallClockAsUtc - (renderedWallAsUtc - wallClockAsUtc)).toISOString();
}

export function caseStatusLabel(status: string, t: Dict): string {
  switch (status) {
    case 'Open': return t.caseOpen;
    case 'Monitoring': return t.caseStatusMonitoring;
    case 'NeedsFollowUp': return t.caseStatusNeedsFollowUp;
    case 'Closed': return t.caseClosed;
    case 'AttentionRequired': return t.wsAttentionRequired;
    default: return status;
  }
}

export function casePriorityLabel(priority: string, t: Dict): string {
  switch (priority) {
    case 'Routine': return t.casePriorityRoutine;
    case 'Watch': return t.casePriorityWatch;
    case 'PriorityFollowUp': return t.casePriorityPriorityFollowUp;
    default: return priority;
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
    default: return status;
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
    default: return eventType;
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
  return code && map[code] ? map[code] : (e instanceof Error && e.message ? e.message : t.clinicalSaveFailed);
}
