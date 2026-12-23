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
