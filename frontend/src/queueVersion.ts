export type VersionDecision = 'apply' | 'ignore' | 'resync';

/**
 * Client-side monotonic queue version rule shared by staff, patient and display views.
 * Duplicate/stale versions are ignored; a version gap means an event was missed, so the
 * caller must fetch an authoritative REST snapshot instead of applying the out-of-order payload.
 */
export function decideQueueVersion(
  currentVersion: number | null | undefined,
  incomingVersion: number,
): VersionDecision {
  if (!Number.isFinite(incomingVersion) || incomingVersion < 0) return 'ignore';
  if (currentVersion == null) return 'apply';
  if (incomingVersion <= currentVersion) return 'ignore';
  if (incomingVersion === currentVersion + 1) return 'apply';
  return 'resync';
}

/**
 * Per-session version tracking (H4): each doctor session (or patient
 * appointment) has an independent version counter, so versions must never be
 * compared across sessions. Pure logic, unit-tested.
 */
export class VersionTracker {
  private versions = new Map<number, number>();

  current(id: number): number | null {
    return this.versions.get(id) ?? null;
  }

  /** Decide for an incoming event; on apply/resync the version is adopted (never lowered). */
  decide(id: number, incomingVersion: number): VersionDecision {
    const decision = decideQueueVersion(this.current(id), incomingVersion);
    if (decision !== 'ignore') this.adopt(id, incomingVersion);
    return decision;
  }

  /** Adopt an authoritative (REST/subscribe) version; never moves backwards (M4). */
  adopt(id: number, version: number): number | null {
    if (!Number.isFinite(version) || version < 0) return this.current(id);
    const current = this.current(id);
    if (current == null || version > current) this.versions.set(id, version);
    return this.current(id);
  }

  reset(id?: number): void {
    if (id == null) this.versions.clear();
    else this.versions.delete(id);
  }
}
