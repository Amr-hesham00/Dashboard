using Dashboard.Application.Interfaces.Repositories;
using Dashboard.Domain.Entities;
using Dashboard.Domain.Enums;
using Microsoft.EntityFrameworkCore;

namespace Dashboard.Infrastructure.Repositories;
public class PlatformRepo : GenericRepo<Platform>, IPlatformRepo
{
    public PlatformRepo(AppDbContext context) : base(context)
    {
    }

    public async Task<Platform?> GetByClientAndTypeAsync(int clientId, PlatformType platformType)
    {
        return await dbset
            .Include(p => p.Client)
            .Include(p => p.OAuthConnection)
            .FirstOrDefaultAsync(p => p.ClientId == clientId && p.PlatformType == platformType);
    }

    public async Task<Platform?> GetByExternalAccountIdAsync(PlatformType platformType, string externalAccountId)
    {
        return await dbset
            .Include(p => p.Client)
            .FirstOrDefaultAsync(p =>
                p.PlatformType == platformType &&
                p.ExternalAccountId == externalAccountId &&
                p.Status == PlatformStatus.Connected);
    }

    public async Task<List<Platform>> GetByOAuthConnectionIdAsync(int oauthConnectionId)
    {
        return await dbset
            .Include(p => p.Client)
            .Where(p => p.OAuthConnectionId == oauthConnectionId)
            .ToListAsync();
    }

    public async Task<Platform?> GetByIdWithDetailsAsync(int platformId)
    {
        return await dbset
            .Include(p => p.Client)
            .Include(p => p.OAuthConnection)
            .FirstOrDefaultAsync(p => p.Id == platformId);
    }

    public async Task<List<Platform>> GetByClientIdAsync(int clientId)
    {
        return await dbset
            .Include(p => p.Client)
            .Include(p => p.OAuthConnection)
            .Where(p => p.ClientId == clientId)
            .ToListAsync();
    }

    public async Task<List<Platform>> GetConnectedByTypeAsync(PlatformType platformType)
    {
        return await dbset
            .Include(p => p.Client)
            .Include(p => p.OAuthConnection)
            .Where(p => p.PlatformType == platformType &&
                        p.Status == PlatformStatus.Connected &&
                        p.ExternalAccountId != null)
            .ToListAsync();
    }

    public async Task<Guid?> TryAcquireSyncLockAsync(
        int platformId,
        DateTimeOffset utcNow,
        DateTimeOffset expiresAt,
        CancellationToken cancellationToken = default)
    {
        var lockToken = Guid.NewGuid();

        var rowsAffected = await dbset
            .Where(p => p.Id == platformId &&
                        p.PlatformType == PlatformType.GoogleAds &&
                        p.Status == PlatformStatus.Connected &&
                        (p.LastSyncStatus == null ||
                         p.LastSyncStatus != SyncStatus.InProgress ||
                         p.SyncLockExpiresAt == null ||
                         p.SyncLockExpiresAt <= utcNow))
            .ExecuteUpdateAsync(
                setters => setters
                    .SetProperty(p => p.LastSyncStatus, SyncStatus.InProgress)
                    .SetProperty(p => p.SyncLockExpiresAt, expiresAt)
                    .SetProperty(p => p.SyncLockToken, lockToken),
                cancellationToken);

        if (rowsAffected == 1)
        {
            var trackedEntry = context.ChangeTracker.Entries<Platform>() //to find a Platform entity that is already loaded and tracked in memory by the DbContext
                .FirstOrDefault(e => e.Entity.Id == platformId);

            if (trackedEntry is not null)
                await trackedEntry.ReloadAsync(cancellationToken); // refreshes a tracked entity's property values by overwriting them with the latest data from the database.

            return lockToken;
        }

        return null;
    }

    public async Task<bool> RenewSyncLockAsync(
        int platformId,
        Guid lockToken,
        DateTimeOffset newExpiresAt,
        CancellationToken cancellationToken = default)
    {
        var rowsAffected = await dbset
            .Where(p => p.Id == platformId &&
                        p.LastSyncStatus == SyncStatus.InProgress &&
                        p.SyncLockToken == lockToken)
            .ExecuteUpdateAsync(
                setters => setters.SetProperty(p => p.SyncLockExpiresAt, newExpiresAt),
                cancellationToken);

        return rowsAffected == 1;
    }

    public async Task<bool> ReleaseSyncLockAsync(
        int platformId,
        SyncStatus status,
        string? error,
        Guid? lockToken = null,
        CancellationToken cancellationToken = default)
    {
        var query = lockToken.HasValue
            ? dbset.Where(p => p.Id == platformId &&
                               p.LastSyncStatus == SyncStatus.InProgress &&
                               p.SyncLockToken == lockToken.Value)
            : dbset.Where(p => p.Id == platformId &&
                               (p.LastSyncStatus == null || p.LastSyncStatus != SyncStatus.InProgress));

        var rowsAffected = await query.ExecuteUpdateAsync(
            setters => setters
                .SetProperty(p => p.LastSyncStatus, status)
                .SetProperty(p => p.LastSyncError, error)
                .SetProperty(p => p.SyncLockExpiresAt, (DateTimeOffset?)null)
                .SetProperty(p => p.SyncLockToken, (Guid?)null),
            cancellationToken);

        return rowsAffected == 1;
    }

    public async Task<bool> RecordCompletedSyncChunkAsync(
        int platformId,
        DateOnly rangeStartDate,
        DateOnly rangeEndDate,
        DateOnly completedChunkEndDate,
        Guid lockToken,
        CancellationToken cancellationToken = default)
    {
        var rowsAffected = await dbset
            .Where(p => p.Id == platformId &&
                        p.LastSyncStatus == SyncStatus.InProgress &&
                        p.SyncLockToken == lockToken)
            .ExecuteUpdateAsync(
                setters => setters
                    .SetProperty(p => p.SyncRangeStartDate, rangeStartDate)
                    .SetProperty(p => p.SyncRangeEndDate, rangeEndDate)
                    .SetProperty(p => p.LastCompletedChunkEndDate, completedChunkEndDate),
                cancellationToken);

        return rowsAffected == 1;
    }

    /// <summary>
    /// Resets chunk progress for the specified <paramref name="platformId"/> by setting 
    /// <paramref name="rangeStartDate"/> and <paramref name="rangeEndDate"/> to the provided values (or <see langword="null"/>), 
    /// and setting <c>LastCompletedChunkEndDate</c> to <see langword="null"/>.
    /// </summary>
    public async Task<bool> ResetSyncChunkProgressAsync(
        int platformId,
        DateOnly? rangeStartDate,
        DateOnly? rangeEndDate,
        Guid lockToken,
        CancellationToken cancellationToken = default)
    {
        var rowsAffected = await dbset
            .Where(p => p.Id == platformId &&
                        p.LastSyncStatus == SyncStatus.InProgress &&
                        p.SyncLockToken == lockToken)
            .ExecuteUpdateAsync(
                setters => setters
                    .SetProperty(p => p.SyncRangeStartDate, rangeStartDate)
                    .SetProperty(p => p.SyncRangeEndDate, rangeEndDate)
                    .SetProperty(p => p.LastCompletedChunkEndDate, (DateOnly?)null),
                cancellationToken);

        return rowsAffected == 1;
    }
}
