using Xunit;

// SchedulingService.LastSyncUtc is process-wide state; run tests sequentially so the
// timestamp and failure-path assertions are deterministic.
[assembly: CollectionBehavior(DisableTestParallelization = true)]
