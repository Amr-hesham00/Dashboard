using Dashboard.Application.DTOs;
using Dashboard.Domain.Enums;

namespace Dashboard.Application.Interfaces.Services;

/// <summary>
/// Platform-independent synchronization orchestrator that coordinates validation,
/// distributed locking, window planning, chunked metrics retrieval via keyed
/// <see cref="IPlatformAdsAdapter"/> implementations, canonical persistence,
/// checkpointing, backfill, inactivity recovery, and error handling.
/// </summary>
public interface IPlatformSyncService
{
    /// <summary>Synchronizes the specified platform by platform ID.</summary>
    Task<PlatformSyncResultDto> SynchronizePlatformAsync(
        int platformId,
        CancellationToken cancellationToken = default);

    /// <summary>Synchronizes the specified platform belonging to the specified Dashboard client.</summary>
    Task<PlatformSyncResultDto> SynchronizePlatformAsync(
        int clientId,
        int platformId,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Synchronizes the specified platform belonging to the specified Dashboard client,
    /// optionally enforcing that the platform matches <paramref name="expectedPlatformType"/>.
    /// </summary>
    Task<PlatformSyncResultDto> SynchronizePlatformAsync(
        int clientId,
        int platformId,
        PlatformType? expectedPlatformType,
        CancellationToken cancellationToken = default);
}
