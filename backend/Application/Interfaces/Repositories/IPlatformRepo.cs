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
    Task<Guid?> TryAcquireSyncLockAsync(int platformId, DateTimeOffset utcNow, DateTimeOffset expiresAt, CancellationToken cancellationToken = default);
    Task<bool> RenewSyncLockAsync(int platformId, Guid lockToken, DateTimeOffset newExpiresAt, CancellationToken cancellationToken = default);
    Task<bool> ReleaseSyncLockAsync(int platformId, SyncStatus status, string? error, Guid? lockToken = null, CancellationToken cancellationToken = default);
    Task<bool> RecordCompletedSyncChunkAsync(int platformId, DateOnly rangeStartDate, DateOnly rangeEndDate, DateOnly completedChunkEndDate, Guid lockToken, CancellationToken cancellationToken = default);
    Task<bool> ResetSyncChunkProgressAsync(int platformId, DateOnly? rangeStartDate, DateOnly? rangeEndDate, Guid lockToken, CancellationToken cancellationToken = default);
}
