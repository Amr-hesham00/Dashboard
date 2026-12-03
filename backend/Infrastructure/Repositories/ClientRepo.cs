using Dashboard.Application.DTOs;
using Dashboard.Application.Interfaces.Repositories;
using Dashboard.Domain.Entities;
using Microsoft.EntityFrameworkCore;

namespace Dashboard.Infrastructure.Repositories;


public class ClientRepo : GenericRepo<Client>, IClientRepo

{
    public ClientRepo(AppDbContext context) : base(context)
    {
    }

    public override async Task<Client?> GetById(int clientId)
    {
        return await dbset
            .AsNoTracking()
            .Include(client => client.Target)
            .Include(client => client.Platforms)
            .FirstOrDefaultAsync(client => client.Id == clientId);
    }
    public async Task<List<Client>> GetClientsByUserAsync(string userId, string? role)
    {
        var query = dbset
            .AsNoTracking()
            .Include(c => c.Platforms)
                .ThenInclude(p => p.Campaigns)
            .Include(c => c.Target)
            .Include(c => c.Assignments)
            .AsSplitQuery()
            .AsQueryable();

        if (string.Equals(role, "Admin", StringComparison.OrdinalIgnoreCase))
            return await query.ToListAsync();

        if (string.Equals(role, "Manager", StringComparison.OrdinalIgnoreCase))
            return await query.Where(c => c.ManagerId == userId).ToListAsync();


        // Default / Associate: clients assigned to this associate or managed by this user
        return await query
            .Where(c => c.Assignments != null && c.Assignments.Any(a => a.AssociateId == userId))
            .ToListAsync();
    }

    public async Task<List<Client>> GetAllWithDetailsAsync()
    {
        return await dbset
            .AsNoTracking()
            .Include(c => c.Platforms)
                .ThenInclude(p => p.Campaigns)
            .Include(c => c.Target)
            .Include(c => c.Assignments)
            .AsSplitQuery()
            .ToListAsync();
    }

    public async Task<Client?> GetByIdWithDetailsAsync(int id)
    {
        return await dbset
            .AsNoTracking()
            .Include(c => c.Platforms)
                .ThenInclude(p => p.Campaigns)
            .Include(c => c.Target)
            .Include(c => c.Assignments)
            .AsSplitQuery()
            .FirstOrDefaultAsync(c => c.Id == id);
    }

    public async Task<Dictionary<int, PlatformMetricsRollupDTO>> GetPlatformMetricsRollupAsync(IEnumerable<int> platformIds)
    {
        var ids = platformIds?.Distinct().ToList() ?? new List<int>();
        var result = new Dictionary<int, PlatformMetricsRollupDTO>();
        if (ids.Count == 0)
            return result;

        var adMetrics = await context.AdDailyMetrics
            .AsNoTracking()
            .Where(m => ids.Contains(m.Ad.Adset.Campaign.PlatformId))
            .GroupBy(m => m.Ad.Adset.Campaign.PlatformId)
            .Select(g => new PlatformMetricsRollupDTO
            {
                PlatformId = g.Key,
                Impressions = g.Sum(m => m.Impressions),
                Clicks = g.Sum(m => m.Clicks),
                Conversions = g.Sum(m => m.Conversions),
                Spend = g.Sum(m => m.Spend),
                Revenue = g.Sum(m => m.Revenue)
            })
            .ToListAsync();

        foreach (var item in adMetrics)
        {
            result[item.PlatformId] = item;
        }

        var agMetrics = await context.DailyAssetGroupMetrics
            .AsNoTracking()
            .Where(m => ids.Contains(m.AssetGroup.Campaign.PlatformId))
            .GroupBy(m => m.AssetGroup.Campaign.PlatformId)
            .Select(g => new PlatformMetricsRollupDTO
            {
                PlatformId = g.Key,
                Impressions = g.Sum(m => m.Impressions),
                Clicks = g.Sum(m => m.Clicks),
                Conversions = g.Sum(m => m.Conversions),
                Spend = g.Sum(m => m.Spend),
                Revenue = g.Sum(m => m.Revenue)
            })
            .ToListAsync();

        foreach (var item in agMetrics)
        {
            if (result.TryGetValue(item.PlatformId, out var existing))
            {
                existing.Impressions += item.Impressions;
                existing.Clicks += item.Clicks;
                existing.Conversions += item.Conversions;
                existing.Spend += item.Spend;
                existing.Revenue += item.Revenue;
            }
            else
            {
                result[item.PlatformId] = item;
            }
        }

        return result;
    }

    public async Task<IEnumerable<ClientLookupDTO>?> GetClientLookupAsync(string userId)
    {
        return await dbset
            .AsNoTracking()
            .Where(c => c.ManagerId == userId)
            .OrderBy(c => c.CompanyName)
            .Select(c => new ClientLookupDTO
            {
                ClientId = c.Id,
                ExternalId = c.ExternalId,
                CompanyName = c.CompanyName
            })
            .ToListAsync();
    }
}
