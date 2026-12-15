namespace Dashboard.Application.Services;

/// <summary>
/// Configurable synchronization policy parameters for an ad platform integration.
/// </summary>
public sealed class PlatformSyncPolicy
{
    public static PlatformSyncPolicy Default { get; } = new();

    public int InitialImportMonths { get; init; } = 6;
    public int AutoRecoveryLimitDays { get; init; } = 90;
    public int BackfillWindowDays { get; init; } = 30;
    public int BackfillIntervalDays { get; init; } = 7;
    public int MaxDateChunkDays { get; init; } = 7;
    public TimeSpan SyncLockDuration { get; init; } = TimeSpan.FromMinutes(5);
    public int MaxRetryAttempts { get; init; } = 3;
    public TimeSpan RetryBaseDelay { get; init; } = TimeSpan.FromMilliseconds(150);
}
