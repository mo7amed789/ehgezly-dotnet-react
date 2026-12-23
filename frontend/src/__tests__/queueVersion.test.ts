import { describe, expect, it } from 'vitest';
import { decideQueueVersion, VersionTracker } from '../queueVersion';

describe('decideQueueVersion', () => {
  it('applies the first version', () => {
    expect(decideQueueVersion(null, 5)).toBe('apply');
    expect(decideQueueVersion(undefined, 0)).toBe('apply');
  });
  it('ignores duplicates and stale versions', () => {
    expect(decideQueueVersion(5, 5)).toBe('ignore');
    expect(decideQueueVersion(5, 4)).toBe('ignore');
  });
  it('applies the next version and resyncs on a gap', () => {
    expect(decideQueueVersion(5, 6)).toBe('apply');
    expect(decideQueueVersion(5, 9)).toBe('resync');
  });
  it('ignores invalid versions', () => {
    expect(decideQueueVersion(5, Number.NaN)).toBe('ignore');
    expect(decideQueueVersion(5, -1)).toBe('ignore');
    expect(decideQueueVersion(null, Number.POSITIVE_INFINITY)).toBe('ignore');
  });
});

describe('VersionTracker (per-session map, H4)', () => {
  it('tracks sessions independently', () => {
    const tracker = new VersionTracker();
    expect(tracker.decide(1, 40)).toBe('apply');
    // A different session at a much lower version must not be ignored.
    expect(tracker.decide(2, 12)).toBe('apply');
    expect(tracker.decide(2, 13)).toBe('apply');
    expect(tracker.decide(1, 40)).toBe('ignore');
    expect(tracker.current(1)).toBe(40);
    expect(tracker.current(2)).toBe(13);
  });
  it('resyncs only the session with the gap', () => {
    const tracker = new VersionTracker();
    tracker.decide(1, 10);
    tracker.decide(2, 10);
    expect(tracker.decide(1, 15)).toBe('resync');
    expect(tracker.decide(2, 11)).toBe('apply');
  });
  it('never moves a version backwards on adopt (M4)', () => {
    const tracker = new VersionTracker();
    tracker.decide(7, 20);
    expect(tracker.adopt(7, 15)).toBe(20);
    expect(tracker.adopt(7, 25)).toBe(25);
    expect(tracker.adopt(7, Number.NaN)).toBe(25);
  });
  it('resets one or all sessions', () => {
    const tracker = new VersionTracker();
    tracker.decide(1, 3);
    tracker.decide(2, 4);
    tracker.reset(1);
    expect(tracker.current(1)).toBeNull();
    expect(tracker.current(2)).toBe(4);
    tracker.reset();
    expect(tracker.current(2)).toBeNull();
  });
});
