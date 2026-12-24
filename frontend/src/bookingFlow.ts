export type BookingStep = 1 | 2 | 3;

/**
 * The booking form must never create an appointment from a form submit.
 * Implicit submission (Enter in a select/input, mobile keyboard "go")
 * only advances to the next step; on the review step it does nothing.
 * Creating the appointment requires the explicit confirm-button click.
 */
export function bookingFormSubmitAction(step: BookingStep): 'advance' | 'stay' {
  return step < 3 ? 'advance' : 'stay';
}

export function nextBookingStep(step: BookingStep): BookingStep {
  return step < 3 ? ((step + 1) as BookingStep) : step;
}

export function previousBookingStep(step: BookingStep): BookingStep {
  return step > 1 ? ((step - 1) as BookingStep) : step;
}

/**
 * The confirm button replaces "Continue" in the same footer spot, so it
 * stays disabled briefly after the review step appears. A tap/double-tap
 * aimed at "Continue" can never land on "Confirm appointment".
 */
export const REVIEW_CONFIRM_DELAY_MS = 700;

export function canConfirmBooking(args: {
  step: BookingStep;
  reviewShownAt: number | null;
  now: number;
  busy: boolean;
}): boolean {
  if (args.step !== 3 || args.busy || args.reviewShownAt === null) return false;
  return args.now - args.reviewShownAt >= REVIEW_CONFIRM_DELAY_MS;
}
