using Xunit;

// SchedulingService.LastSyncUtc is process-wide state; run tests sequentially so the
// timestamp and failure-path assertions are deterministic. (Known tradeoff: suite is
// slower; parallelizing requires isolating that static state first.)
[assembly: CollectionBehavior(DisableTestParallelization = true)]
