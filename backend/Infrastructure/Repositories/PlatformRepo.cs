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

    public async Task<bool> TryAcquireSyncLockAsync(int platformId, CancellationToken cancellationToken = default)
    {
        var rowsAffected = await dbset
            .Where(p => p.Id == platformId &&
                        p.PlatformType == PlatformType.GoogleAds &&
                        p.Status == PlatformStatus.Connected &&
                        (p.LastSyncStatus == null || p.LastSyncStatus != SyncStatus.InProgress))
            .ExecuteUpdateAsync(
                setters => setters.SetProperty(p => p.LastSyncStatus, SyncStatus.InProgress),
                cancellationToken);

        if (rowsAffected == 1)
        {
            var trackedEntry = context.ChangeTracker.Entries<Platform>()
                .FirstOrDefault(e => e.Entity.Id == platformId);
            if (trackedEntry is not null)
            {
                await trackedEntry.ReloadAsync(cancellationToken);
            }
        }

        return rowsAffected == 1;
    }

    public async Task ReleaseSyncLockAsync(
        int platformId,
        SyncStatus status,
        string? error,
        CancellationToken cancellationToken = default)
    {
        await dbset
            .Where(p => p.Id == platformId)
            .ExecuteUpdateAsync(
                setters => setters
                    .SetProperty(p => p.LastSyncStatus, status)
                    .SetProperty(p => p.LastSyncError, error),
                cancellationToken);
    }

    public async Task RecordCompletedSyncChunkAsync(
        int platformId,
        DateOnly rangeStartDate,
        DateOnly rangeEndDate,
        DateOnly completedChunkEndDate,
        CancellationToken cancellationToken = default)
    {
        await dbset
            .Where(p => p.Id == platformId)
            .ExecuteUpdateAsync(
                setters => setters
                    .SetProperty(p => p.SyncRangeStartDate, rangeStartDate)
                    .SetProperty(p => p.SyncRangeEndDate, rangeEndDate)
                    .SetProperty(p => p.LastCompletedChunkEndDate, completedChunkEndDate),
                cancellationToken);
    }
    /// <summary>
    ///  resets chunk progress by setting the <param name="rangeStartDate"></param>,  <param name="rangeEndDate"></param>
    ///  to the provided values or null and LastCompletedChunkEndDate to null for the specified platform <param name="platformId"></param>.
    /// </summary>
    /// <returns></returns>
    public async Task ResetSyncChunkProgressAsync(
        int platformId,
        DateOnly? rangeStartDate = null,
        DateOnly? rangeEndDate = null,
        CancellationToken cancellationToken = default)
    {
        await dbset
            .Where(p => p.Id == platformId)
            .ExecuteUpdateAsync(
                setters => setters
                    .SetProperty(p => p.SyncRangeStartDate, rangeStartDate)
                    .SetProperty(p => p.SyncRangeEndDate, rangeEndDate)
                    .SetProperty(p => p.LastCompletedChunkEndDate, (DateOnly?)null),
                cancellationToken);
    }

    public async Task CompleteIncrementalSyncAsync(
        int platformId,
        DateTimeOffset syncedAt,
        DateOnly? backfillRangeStartDate,
        DateOnly? backfillRangeEndDate,
        DateOnly? lastCompletedBackfillChunkEndDate,
        CancellationToken cancellationToken = default)
    {
        await dbset
            .Where(p => p.Id == platformId)
            .ExecuteUpdateAsync(
                setters => setters
                    .SetProperty(p => p.LastSyncedAt, syncedAt)
                    .SetProperty(p => p.SyncRangeStartDate, (DateOnly?)null)
                    .SetProperty(p => p.SyncRangeEndDate, (DateOnly?)null)
                    .SetProperty(p => p.LastCompletedChunkEndDate, (DateOnly?)null)
                    .SetProperty(p => p.BackfillRangeStartDate, backfillRangeStartDate)
                    .SetProperty(p => p.BackfillRangeEndDate, backfillRangeEndDate)
                    .SetProperty(p => p.LastCompletedBackfillChunkEndDate, lastCompletedBackfillChunkEndDate),
                cancellationToken);
    }

    public async Task RecordCompletedBackfillChunkAsync(
        int platformId,
        DateOnly rangeStartDate,
        DateOnly rangeEndDate,
        DateOnly completedChunkEndDate,
        CancellationToken cancellationToken = default)
    {
        await dbset
            .Where(p => p.Id == platformId)
            .ExecuteUpdateAsync(
                setters => setters
                    .SetProperty(p => p.BackfillRangeStartDate, rangeStartDate)
                    .SetProperty(p => p.BackfillRangeEndDate, rangeEndDate)
                    .SetProperty(p => p.LastCompletedBackfillChunkEndDate, completedChunkEndDate),
                cancellationToken);
    }

    public async Task ResetBackfillChunkProgressAsync(
        int platformId,
        DateOnly? rangeStartDate = null,
        DateOnly? rangeEndDate = null,
        CancellationToken cancellationToken = default)
    {
        await dbset
            .Where(p => p.Id == platformId)
            .ExecuteUpdateAsync(
                setters => setters
                    .SetProperty(p => p.BackfillRangeStartDate, rangeStartDate)
                    .SetProperty(p => p.BackfillRangeEndDate, rangeEndDate)
                    .SetProperty(p => p.LastCompletedBackfillChunkEndDate, (DateOnly?)null),
                cancellationToken);
    }
}
