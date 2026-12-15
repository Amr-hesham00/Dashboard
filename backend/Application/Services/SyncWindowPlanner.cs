using Microsoft.Extensions.Logging;

namespace Dashboard.Application.Services;

public sealed record
    SyncWindowPlan(
    DateOnly StartDate,
    DateOnly EffectiveRangeStart,
    DateOnly ResumeStartDate,
    DateOnly EndDate,
    bool UsedValidCheckpoint,
    bool ShouldResetCheckpoint,
    IReadOnlyList<(DateOnly StartDate, DateOnly EndDate)> PendingUnrecoveredGaps);

/// <summary>
/// Platform-independent planner for reporting timezones, initial import ranges,
/// incremental sync windows, backfill schedules, inactivity recovery limits,
/// checkpoint resumption, and date chunking.
/// </summary>
public static class SyncWindowPlanner
{
    /// <summary>
    /// Converts <paramref name="timestamp"/> to the reporting date of the ad account
    /// in <paramref name="timeZoneId"/>, falling back to UTC if unrecognized or unspecified.
    /// </summary>
    public static DateOnly GetAccountReportingDate(
        DateTimeOffset timestamp,
        string? timeZoneId,
        ILogger? logger = null)
    {
        var timeZone = TimeZoneInfo.Utc;
        if (!string.IsNullOrWhiteSpace(timeZoneId))
        {
            if (TimeZoneInfo.TryFindSystemTimeZoneById(timeZoneId, out var resolved))
            {
                timeZone = resolved;
            }
            else
            {
                logger?.LogWarning(
                    "Unrecognized account timezone '{TimeZoneId}'; falling back to UTC for reporting date calculation.",
                    timeZoneId);
            }
        }

        var accountLocalTime = TimeZoneInfo.ConvertTime(timestamp, timeZone);
        return DateOnly.FromDateTime(accountLocalTime.DateTime);
    }

    /// <summary>
    /// Calculates the inclusive start date for an initial historical synchronization
    /// relative to the account's current reporting date.
    /// </summary>
    public static DateOnly GetInitialSyncStartDate(
        DateOnly accountToday,
        PlatformSyncPolicy? policy = null)
    {
        var effectivePolicy = policy ?? PlatformSyncPolicy.Default;
        return accountToday.AddMonths(-effectivePolicy.InitialImportMonths).AddDays(1);
    }

    /// <summary>
    /// Determines whether a rolling backfill window should be included in the current sync.
    /// </summary>
    public static bool IsBackfillDue(
        DateTimeOffset now,
        DateTimeOffset? lastBackfillAt,
        bool isInitialImport,
        PlatformSyncPolicy? policy = null)
    {
        var effectivePolicy = policy ?? PlatformSyncPolicy.Default;
        return isInitialImport ||
               !lastBackfillAt.HasValue ||
               (now - lastBackfillAt.Value) >= TimeSpan.FromDays(effectivePolicy.BackfillIntervalDays);
    }

    /// <summary>
    /// Computes the synchronization date window and any unrecovered date gaps, enforcing
    /// the configured automatic recovery limit after a prior sync while preserving genuine
    /// partial-sync checkpoints so recoverable dates are not misclassified as unrecovered.
    /// </summary>
    public static SyncWindowPlan CalculateSyncWindowPlan(
        DateOnly accountToday,
        DateOnly? lastSyncDate,
        bool isBackfillDue,
        DateOnly? checkpointRangeStart,
        DateOnly? checkpointLastCompletedEnd,
        PlatformSyncPolicy? policy = null)
    {
        var effectivePolicy = policy ?? PlatformSyncPolicy.Default;

        bool hasAnyCheckpoint = checkpointRangeStart.HasValue || checkpointLastCompletedEnd.HasValue;
        bool hasValidBounds =
            checkpointRangeStart.HasValue &&
            checkpointLastCompletedEnd.HasValue &&
            checkpointLastCompletedEnd.Value >= checkpointRangeStart.Value &&
            checkpointLastCompletedEnd.Value <= accountToday;

        if (!lastSyncDate.HasValue)
        {
            var initialStart = GetInitialSyncStartDate(accountToday, effectivePolicy);
            if (initialStart > accountToday) initialStart = accountToday;

            bool useCheckpoint = hasValidBounds &&
                checkpointRangeStart!.Value <= initialStart &&
                checkpointLastCompletedEnd!.Value >= initialStart;

            return useCheckpoint
                ? new(initialStart, checkpointRangeStart!.Value, checkpointLastCompletedEnd!.Value.AddDays(1), accountToday, true, false, Array.Empty<(DateOnly, DateOnly)>())
                : new(initialStart, initialStart, initialStart, accountToday, false, hasAnyCheckpoint, Array.Empty<(DateOnly, DateOnly)>());
        }

        var lastSync = lastSyncDate.Value > accountToday ? accountToday : lastSyncDate.Value;
        var recoveryLimitStart = accountToday.AddDays(-(effectivePolicy.AutoRecoveryLimitDays - 1));
        if (recoveryLimitStart > accountToday) recoveryLimitStart = accountToday;

        var backfillStart = accountToday.AddDays(-(effectivePolicy.BackfillWindowDays - 1));
        var desiredStart = isBackfillDue && backfillStart < lastSync ? backfillStart : lastSync;
        if (desiredStart > accountToday) desiredStart = accountToday;

        var pendingGaps = new List<(DateOnly StartDate, DateOnly EndDate)>();

        if (hasValidBounds && checkpointLastCompletedEnd!.Value >= lastSync)
        {
            var cpStart = checkpointRangeStart!.Value;
            var cpEnd = checkpointLastCompletedEnd.Value;
            bool contiguousWithLastSync = cpStart <= lastSync.AddDays(1);

            if (!contiguousWithLastSync && lastSync.AddDays(1) <= cpStart.AddDays(-1))
                pendingGaps.Add((lastSync.AddDays(1), cpStart.AddDays(-1)));

            if (accountToday.DayNumber - cpEnd.DayNumber <= effectivePolicy.AutoRecoveryLimitDays)
            {
                if (!contiguousWithLastSync || cpStart <= desiredStart || accountToday.DayNumber - lastSync.DayNumber > effectivePolicy.AutoRecoveryLimitDays)
                    return new(cpStart, cpStart, cpEnd.AddDays(1), accountToday, true, false, pendingGaps);

                pendingGaps.Clear();
                return new(desiredStart, desiredStart, desiredStart, accountToday, false, true, pendingGaps);
            }

            if (cpEnd.AddDays(1) <= recoveryLimitStart.AddDays(-1))
                pendingGaps.Add((cpEnd.AddDays(1), recoveryLimitStart.AddDays(-1)));

            return new(recoveryLimitStart, recoveryLimitStart, recoveryLimitStart, accountToday, false, true, pendingGaps);
        }

        if (accountToday.DayNumber - lastSync.DayNumber > effectivePolicy.AutoRecoveryLimitDays)
        {
            if (lastSync.AddDays(1) <= recoveryLimitStart.AddDays(-1))
                pendingGaps.Add((lastSync.AddDays(1), recoveryLimitStart.AddDays(-1)));

            return new(recoveryLimitStart, recoveryLimitStart, recoveryLimitStart, accountToday, false, hasAnyCheckpoint, pendingGaps);
        }

        return new(desiredStart, desiredStart, desiredStart, accountToday, false, hasAnyCheckpoint, pendingGaps);
    }

    /// <summary>
    /// Splits the inclusive date range from <paramref name="startDate"/> to <paramref name="endDate"/>
    /// into consecutive chunks (each chunk is up to <paramref name="chunkDays"/> days,
    /// or <see cref="PlatformSyncPolicy.MaxDateChunkDays"/> when omitted).
    /// </summary>
    public static IReadOnlyList<(DateOnly StartDate, DateOnly EndDate)> BuildDateChunks(
        DateOnly startDate,
        DateOnly endDate,
        PlatformSyncPolicy? policy = null,
        int? chunkDays = null)
    {
        var effectivePolicy = policy ?? PlatformSyncPolicy.Default;
        var effectiveChunkDays = chunkDays ?? effectivePolicy.MaxDateChunkDays;

        if (effectiveChunkDays < 1)
            throw new ArgumentOutOfRangeException(nameof(chunkDays), "Chunk size must be at least 1 day.");

        if (startDate > endDate)
            return Array.Empty<(DateOnly StartDate, DateOnly EndDate)>();

        var chunks = new List<(DateOnly StartDate, DateOnly EndDate)>();
        var cursor = startDate;
        while (cursor <= endDate)
        {
            var chunkEnd = cursor.AddDays(effectiveChunkDays - 1);
            if (chunkEnd > endDate)
            {
                chunkEnd = endDate;
            }

            chunks.Add((cursor, chunkEnd));
            cursor = chunkEnd.AddDays(1);
        }

        return chunks;
    }
}
