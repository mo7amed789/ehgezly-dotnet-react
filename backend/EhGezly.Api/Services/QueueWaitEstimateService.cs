using EhGezly.Api.Data;
using EhGezly.Api.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace EhGezly.Api.Services;

public sealed class QueueWaitEstimateOptions
{
    public int LookbackDays { get; set; } = 90;
    public int MaxSamples { get; set; } = 200;
    public int MinimumSamples { get; set; } = 8;
    public int DefaultConsultationMinutes { get; set; } = 20;
    public int MinConsultationMinutes { get; set; } = 5;
    public int MaxConsultationMinutes { get; set; } = 120;
    public int MaxEstimateMinutes { get; set; } = 480;
}

public sealed record QueueWaitEstimate(
    string QueueStatus,
    string EntryStatus,
    int TicketNumber,
    int PatientsAhead,
    int? MinWaitMinutes,
    int? ExpectedWaitMinutes,
    int? MaxWaitMinutes,
    string Confidence,
    DateTime GeneratedAtUtc,
    long QueueVersion,
    string Timezone);

/// <summary>
/// Deterministic operational estimate from completed queue consultations for the same
/// doctor and clinic. Uses bounded, no-tracking history reads; no estimate is persisted.
/// Percentiles use nearest-rank (ceil(p*n)-1); median averages the middle pair and rounds
/// away from zero. Results are non-negative, capped and rounded to whole minutes.
/// </summary>
public sealed class QueueWaitEstimateService(AppDbContext db,
    IOptions<QueueWaitEstimateOptions> options, TimeProvider clock)
{
    private readonly QueueWaitEstimateOptions _options = options.Value;

    public static void Validate(QueueWaitEstimateOptions value)
    {
        if (value.LookbackDays is < 1 or > 3650 || value.MaxSamples is < 1 or > 5000 ||
            value.MinimumSamples is < 1 || value.MinimumSamples > value.MaxSamples ||
            value.MinConsultationMinutes is < 1 || value.MaxConsultationMinutes < value.MinConsultationMinutes ||
            value.DefaultConsultationMinutes < value.MinConsultationMinutes ||
            value.DefaultConsultationMinutes > value.MaxConsultationMinutes || value.MaxEstimateMinutes < 1)
            throw new InvalidOperationException("Queue:WaitEstimate settings are outside the supported safe bounds.");
    }

    public async Task<IReadOnlyDictionary<int, QueueWaitEstimate>> ForSessionAsync(
        int doctorId, int clinicId, SessionQueue queue, IReadOnlyList<QueueEntry> entries,
        CancellationToken ct = default)
    {
        var now = clock.GetUtcNow().UtcDateTime;
        var durations = await LoadDurationsAsync(doctorId, clinicId, now, ct);
        var statistics = BuildStatistics(durations);
        var orderedWaiting = entries.Where(x => x.Status == ClinicQueueStates.Waiting)
            .OrderBy(x => x.Appointment.AppointmentTime)
            .ThenBy(x => x.JoinedAtUtc)
            .ThenBy(x => x.TicketNumber)
            .ToList();
        // The queue state machine normally allows one active ticket, but sum any called
        // and in-consultation rows so each active patient is counted exactly once.
        var activeEntries = entries
            .Where(x => x.Status is ClinicQueueStates.Called or ClinicQueueStates.InConsultation)
            .ToList();

        // B-49: index map + active-work sums computed once (was O(n^2)).
        var waitingIndex = orderedWaiting.Select((x, i) => (x.Id, i)).ToDictionary(x => x.Id, x => x.i);
        double ActiveSum(double estimate) => activeEntries.Sum(active =>
            ActiveWorkMinutes(active, estimate,
                active.ConsultationStartedAtUtc is { } started
                    ? Math.Max(0, (now - DateTime.SpecifyKind(started, DateTimeKind.Utc)).TotalMinutes) : 0));
        var activeMinTotal = ActiveSum(statistics.P20);
        var activeExpectedTotal = ActiveSum(statistics.Median);
        var activeMaxTotal = ActiveSum(statistics.P80);

        var result = new Dictionary<int, QueueWaitEstimate>(entries.Count);
        foreach (var entry in entries)
        {
            var waitingAhead = 0;
            var activeAhead = 0;
            if (entry.Status == ClinicQueueStates.Waiting)
            {
                waitingAhead = waitingIndex.GetValueOrDefault(entry.Id);
                activeAhead = activeEntries.Count;
            }
            var ahead = waitingAhead + activeAhead;

            int? min = null, expected = null, max = null;
            var confidence = statistics.Confidence;
            if (queue.Status == ClinicQueueStates.Open && entry.Status == ClinicQueueStates.Waiting)
            {
                double activeMin = activeMinTotal, activeExpected = activeExpectedTotal, activeMax = activeMaxTotal;
                // Each active patient is in activeAhead exactly once; waitingAhead excludes
                // them so active work is never charged twice against a waiting patient.
                min = RoundAndCap(activeMin + waitingAhead * statistics.P20);
                expected = RoundAndCap(activeExpected + waitingAhead * statistics.Median);
                max = RoundAndCap(activeMax + waitingAhead * statistics.P80);
                if (min > expected) min = expected;
                if (max < expected) max = expected;
            }

            result[entry.Id] = new QueueWaitEstimate(queue.Status, entry.Status, entry.TicketNumber,
                ahead, min, expected, max, confidence, now, queue.Version, "Africa/Cairo");
        }
        return result;
    }

    public static QueueWaitEstimate WithoutEntry(string queueStatus, string entryStatus, long version,
        DateTime generatedAtUtc) => new(queueStatus, entryStatus, 0, 0, null, null, null,
        "none", generatedAtUtc, version, "Africa/Cairo");

    private async Task<List<double>> LoadDurationsAsync(int doctorId, int clinicId, DateTime now,
        CancellationToken ct)
    {
        var cutoff = now.AddDays(-_options.LookbackDays);
        var samples = await db.QueueEntries.AsNoTracking()
            .Where(x => x.DoctorId == doctorId && x.Status == ClinicQueueStates.Completed &&
                x.ConsultationStartedAtUtc != null && x.ConsultationCompletedAtUtc != null &&
                x.ConsultationCompletedAtUtc >= cutoff && x.ConsultationCompletedAtUtc <= now &&
                x.SessionQueue.DoctorSession.ClinicID == clinicId)
            .OrderByDescending(x => x.ConsultationCompletedAtUtc)
            // Low-11: fetch extra so outlier filtering does not starve the sample.
            .Take(Math.Min(5000, _options.MaxSamples * 3))
            .Select(x => new { Started = x.ConsultationStartedAtUtc, Completed = x.ConsultationCompletedAtUtc })
            .ToListAsync(ct);

        return samples.Select(x => (x.Completed!.Value - x.Started!.Value).TotalMinutes)
            .Where(minutes => double.IsFinite(minutes) && minutes >= _options.MinConsultationMinutes &&
                              minutes <= _options.MaxConsultationMinutes)
            .Take(_options.MaxSamples)
            .OrderBy(x => x).ToList();
    }

    private EstimateStatistics BuildStatistics(List<double> sorted)
    {
        if (sorted.Count < _options.MinimumSamples)
        {
            var fallback = Math.Clamp(_options.DefaultConsultationMinutes,
                _options.MinConsultationMinutes, _options.MaxConsultationMinutes);
            return new EstimateStatistics(fallback, fallback, fallback, sorted.Count == 0 ? "none" : "low");
        }

        var middle = sorted.Count / 2;
        var median = sorted.Count % 2 == 0
            ? Math.Round((sorted[middle - 1] + sorted[middle]) / 2d, MidpointRounding.AwayFromZero)
            : sorted[middle];
        var p20 = NearestRank(sorted, .20);
        var p80 = NearestRank(sorted, .80);
        // Low-11: "high" needs enough samples AND a tight spread, not count alone.
        var confidence = sorted.Count >= 50 && median > 0 && (p80 - p20) / median <= 0.5
            ? "high" : "medium";
        return new EstimateStatistics(p20, median, p80, confidence);
    }

    private static double NearestRank(IReadOnlyList<double> sorted, double percentile)
    {
        var index = Math.Clamp((int)Math.Ceiling(percentile * sorted.Count) - 1, 0, sorted.Count - 1);
        return sorted[index];
    }

    private static double ActiveWorkMinutes(QueueEntry? active, double durationEstimate, double elapsed)
    {
        if (active is null) return 0;
        if (active.Status == ClinicQueueStates.Called) return durationEstimate;
        if (active.Status != ClinicQueueStates.InConsultation) return 0;
        // Estimate elapsed work by subtracting elapsed wall time from median duration;
        // never charge a second full consultation to a patient already being seen.
        return Math.Max(0, durationEstimate - elapsed);
    }

    private int RoundAndCap(double minutes) => (int)Math.Clamp(
        Math.Round(minutes, MidpointRounding.AwayFromZero), 0, _options.MaxEstimateMinutes);

    private sealed record EstimateStatistics(double P20, double Median, double P80, string Confidence);
}
