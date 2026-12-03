using Dashboard.Domain.Entities;
using Dashboard.Domain.Enums;

namespace Dashboard.Application.Interfaces.Repositories;
public interface IPlatformRepo : IGenericRepo<Platform>
{
    Task<Platform?> GetByClientAndTypeAsync(int clientId, PlatformType platformType);
    Task<Platform?> GetByExternalAccountIdAsync(PlatformType platformType, string externalAccountId);
    Task<List<Platform>> GetByOAuthConnectionIdAsync(int oauthConnectionId);
    Task<Platform?> GetByIdWithDetailsAsync(int platformId);
    Task<List<Platform>> GetByClientIdAsync(int clientId);
    Task<List<Platform>> GetConnectedByTypeAsync(PlatformType platformType);
    Task<bool> TryAcquireSyncLockAsync(int platformId, CancellationToken cancellationToken = default);
    Task ReleaseSyncLockAsync(int platformId, SyncStatus status, string? error, CancellationToken cancellationToken = default);
    Task RecordCompletedSyncChunkAsync(int platformId, DateOnly rangeStartDate, DateOnly rangeEndDate, DateOnly completedChunkEndDate, CancellationToken cancellationToken = default);
    Task ResetSyncChunkProgressAsync(int platformId, DateOnly? rangeStartDate = null, DateOnly? rangeEndDate = null, CancellationToken cancellationToken = default);
    Task CompleteIncrementalSyncAsync(int platformId, DateTimeOffset syncedAt, DateOnly? backfillRangeStartDate, DateOnly? backfillRangeEndDate, DateOnly? lastCompletedBackfillChunkEndDate, CancellationToken cancellationToken = default);
    Task RecordCompletedBackfillChunkAsync(int platformId, DateOnly rangeStartDate, DateOnly rangeEndDate, DateOnly completedChunkEndDate, CancellationToken cancellationToken = default);
    Task ResetBackfillChunkProgressAsync(int platformId, DateOnly? rangeStartDate = null, DateOnly? rangeEndDate = null, CancellationToken cancellationToken = default);
}
