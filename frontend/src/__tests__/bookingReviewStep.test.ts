import { describe, expect, it } from 'vitest';
import {
  bookingFormSubmitAction, canConfirmBooking, nextBookingStep,
  previousBookingStep, REVIEW_CONFIRM_DELAY_MS,
} from '../bookingFlow';

describe('booking review step cannot be skipped', () => {
  it('form submit from step 1 or 2 only advances, never confirms', () => {
    expect(bookingFormSubmitAction(1)).toBe('advance');
    expect(bookingFormSubmitAction(2)).toBe('advance');
    // Even on the review step a form submit (Enter) does not book;
    // only the explicit confirm click does.
    expect(bookingFormSubmitAction(3)).toBe('stay');
  });

  it('continue walks 1 -> 2 -> 3 and stops on review; back preserves order', () => {
    expect(nextBookingStep(1)).toBe(2);
    expect(nextBookingStep(2)).toBe(3);
    expect(nextBookingStep(3)).toBe(3);
    expect(previousBookingStep(3)).toBe(2);
    expect(previousBookingStep(2)).toBe(1);
    expect(previousBookingStep(1)).toBe(1);
  });

  it('confirm is blocked until the review step has visibly settled', () => {
    const shownAt = 10_000;
    expect(canConfirmBooking({ step: 2, reviewShownAt: shownAt, now: shownAt + 5_000, busy: false })).toBe(false);
    expect(canConfirmBooking({ step: 3, reviewShownAt: shownAt, now: shownAt, busy: false })).toBe(false);
    expect(canConfirmBooking({
      step: 3, reviewShownAt: shownAt, now: shownAt + REVIEW_CONFIRM_DELAY_MS - 1, busy: false,
    })).toBe(false);
    expect(canConfirmBooking({
      step: 3, reviewShownAt: shownAt, now: shownAt + REVIEW_CONFIRM_DELAY_MS, busy: false,
    })).toBe(true);
  });

  it('confirm is blocked while a booking request is in flight', () => {
    expect(canConfirmBooking({ step: 3, reviewShownAt: 0, now: 60_000, busy: true })).toBe(false);
    expect(canConfirmBooking({ step: 3, reviewShownAt: null, now: 60_000, busy: false })).toBe(false);
  });
});
