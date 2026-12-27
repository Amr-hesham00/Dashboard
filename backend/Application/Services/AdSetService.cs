using Dashboard.Application.DTOs;
using Dashboard.Application.Interfaces;
using Dashboard.Application.Interfaces.Services;
using Dashboard.Domain.Entities;

namespace Dashboard.Application.Services;
public class AdSetService : IAdSetService

{
    private readonly IUnitOfWork _unitOfWork;

    public AdSetService(IUnitOfWork unitOfWork)
    {
        _unitOfWork = unitOfWork;
    }

    public async Task<AdSetDTO?> GetByIdAsync(int id)
    {
        //var adset = await _unitOfWork.AdSet.GetById(id);
        //if (adset == null)
        //    return null;

        //var ads = await _unitOfWork.Ad.GetByAdSetIdAsync(id);
        //var metrics = await _unitOfWork.AdDailyMetrics.GetByAdSetIdAsync(id);


        return new AdSetDTO();
    }
    public async Task<IEnumerable<AdSetDTO>?> GetAdSetsByClientIdAsync(int clientId)
    {
        var client = await _unitOfWork.Client.GetById(clientId);
        if (client == null)
            return null;

        var adSets = await _unitOfWork.AdSet.GetByClientIdAsync(clientId);
        return new List<AdSetDTO> { };
    }
    public async Task<(bool Success, string Message)> DeleteAdSetAsync(int id)
    {
        var adSet = await _unitOfWork.AdSet.GetById(id);
        if (adSet == null)
        {
            return (false, "Ad set not found.");
        }

        _unitOfWork.AdSet.Delete(adSet);
        await _unitOfWork.Complete();

        return (true, "Ad set deleted successfully.");
    }

    //under progress
    public async Task<CampPageDTO?> GetByCampaignIdAsync(
    int campaignId,
    DateOnly startDate,
    DateOnly endDate)
    {
        if (endDate < startDate)
            throw new ArgumentException(
                "End date must be on or after start date.",
                nameof(endDate));

        var campaign = await _unitOfWork.Campaign.GetById(campaignId);

        if (campaign is null)
            return null;

        bool isPMax = string.Equals(campaign.ChannelType, "PERFORMANCE_MAX", StringComparison.OrdinalIgnoreCase) ||
                      string.Equals(campaign.ChannelType, "PerformanceMax", StringComparison.OrdinalIgnoreCase);

        if (isPMax)
        {
            var assetGroups = await _unitOfWork.AssetGroup.GetByCampaignIdAsync(campaignId, startDate, endDate);
            return MapAssetGroupsToDTO(campaign, assetGroups, startDate, endDate);
        }

        var adSets = await _unitOfWork.AdSet.GetByCampaignIdAsync(campaignId, startDate, endDate);

        if (!adSets.Any())
        {
            var assetGroups = await _unitOfWork.AssetGroup.GetByCampaignIdAsync(campaignId, startDate, endDate);
            if (assetGroups.Any())
            {
                return MapAssetGroupsToDTO(campaign, assetGroups, startDate, endDate);
            }
        }

        return MapToDTO(campaign, adSets, startDate, endDate);
    }


    //public async Task<CampPageDTO?> GetByCampaignIdAsync(int campaignId, DateOnly startDate, DateOnly endDate)
    //{
    //    var campaign = await _unitOfWork.Campaign.GetById(campaignId);
    //    if (campaign == null)
    //        return null;

    //    var adSets = await _unitOfWork.AdSet.GetByCampaignIdAsync(campaignId, startDate, endDate);

    //    return MapToDTO(adSets);

    private static CampPageDTO MapToDTO(
       Campaign campaign,
       IEnumerable<AdSet> adSets,
       DateOnly startDate,
       DateOnly endDate)
    {
        var adSetList = adSets.ToList();

        // Collect the selected period's metrics from every ad in the campaign.
        var metrics = adSetList
            .SelectMany(adSet => adSet.Ads)
            .SelectMany(ad => ad.DailyMetrics)
            .ToList();

        var total = SumMetrics(metrics);
        var byDate = metrics.ToLookup(metric => metric.Date);

        // Chart: combine all ads' metrics for each date.
        var points = new List<ChartPoint>();
        int dayCount = endDate.DayNumber - startDate.DayNumber + 1;

        for (int i = 0; i < dayCount; i++)
        {
            var date = startDate.AddDays(i);
            var daily = SumMetrics(byDate[date]);

            points.Add(new ChartPoint
            {
                Date = date,
                Spend = daily.Spend,
                Revenue = daily.Revenue,
                Conversions = daily.Conversions,
                Purchases = daily.Purchases,
                Leads = daily.Leads,
                ROAS = Divide(daily.Revenue, daily.Spend),
                CPA = Divide(daily.Spend, daily.Conversions),
                CTR = Divide(daily.Clicks, daily.Impressions) * 100,
                Impressions = (int)daily.Impressions,
                Clicks = (int)daily.Clicks,
                CPC = Divide(daily.Spend, daily.Clicks),
                CPM = Divide(daily.Spend, daily.Impressions) * 1000,
                ConversionRate = Divide(daily.Conversions, daily.Clicks) * 100
            });
        }

        // Table: combine each ad set's ads into one row.
        var rows = new List<TableRow>();

        foreach (var adSet in adSetList)
        {
            var adSetMetrics = adSet.Ads
                .SelectMany(ad => ad.DailyMetrics);

            var adSetTotal = SumMetrics(adSetMetrics);

            rows.Add(new TableRow
            {
                Id = adSet.Id,
                Name = adSet.Name,
                Status = adSet.Status,
                Spend = adSetTotal.Spend,
                Revenue = adSetTotal.Revenue,
                Impressions = adSetTotal.Impressions,
                Clicks = adSetTotal.Clicks,
                Conversions = adSetTotal.Conversions,
                Purchases = adSetTotal.Purchases,
                Leads = adSetTotal.Leads,
                CPA = Divide(adSetTotal.Spend, adSetTotal.Conversions),
                ROAS = Divide(adSetTotal.Revenue, adSetTotal.Spend),
                CTR = Divide(adSetTotal.Clicks, adSetTotal.Impressions) * 100,
                CPC = Divide(adSetTotal.Spend, adSetTotal.Clicks),
                CPM = Divide(adSetTotal.Spend, adSetTotal.Impressions) * 1000,
                ConversionRate = Divide(adSetTotal.Conversions, adSetTotal.Clicks) * 100
            });
        }

        return new CampPageDTO
        {
            ClientId = campaign.Platform?.ClientId ?? 0,
            ClientName = campaign.Platform?.Client?.CompanyName ?? "",
            CampName = campaign.Name,
            Status = campaign.Status.ToString(),
            CampPlatform = campaign.Platform?.PlatformType.ToString() ?? "",
            Currency = campaign.Platform?.Currency ?? campaign.Currency,
            CurrencyName = (campaign.Platform?.Currency ?? campaign.Currency).ToString(),
            ChannelType = campaign.ChannelType,

            Spend = total.Spend,
            Revenue = total.Revenue,
            Impressions = total.Impressions,
            Clicks = total.Clicks,
            Conversions = total.Conversions,
            Purchases = total.Purchases,
            Leads = total.Leads,

            CPA = Divide(total.Spend, total.Conversions),
            ROAS = Divide(total.Revenue, total.Spend),
            CTR = Divide(total.Clicks, total.Impressions) * 100,
            CPC = Divide(total.Spend, total.Clicks),
            CPM = Divide(total.Spend, total.Impressions) * 1000,
            ConversionRate = Divide(total.Conversions, total.Clicks) * 100,

            // Valid only when Conversions counts completed orders.
            AOV = Divide(total.Revenue, total.Conversions),

            Points = points,
            AdsetRows = rows
        };
    }


    public static (double Spend, double Revenue, int Impressions, int Clicks, int Conversions, int? Purchases, int? Leads) SumMetrics(IEnumerable<AdDailyMetrics> metrics)
    {
        var total = (
            Spend: 0.0,
            Revenue: 0.0,
            Impressions: 0,
            Clicks: 0,
            Conversions: 0,
            Purchases: (int?)null,
            Leads: (int?)null
        );

        foreach (var metric in metrics)
        {
            total.Spend += metric.Spend;
            total.Revenue += metric.Revenue;
            total.Impressions += metric.Impressions;
            total.Clicks += metric.Clicks;
            total.Conversions += metric.Conversions;
            if (metric.Purchases.HasValue)
                total.Purchases = (total.Purchases ?? 0) + metric.Purchases.Value;
            if (metric.Leads.HasValue)
                total.Leads = (total.Leads ?? 0) + metric.Leads.Value;
        }

        return total;
    }

    public static (double Spend, double Revenue, int Impressions, int Clicks, int Conversions, int? Purchases, int? Leads) SumMetrics(IEnumerable<DailyAssetGroupMetrics> metrics)
    {
        var total = (
            Spend: 0.0,
            Revenue: 0.0,
            Impressions: 0,
            Clicks: 0,
            Conversions: 0,
            Purchases: (int?)null,
            Leads: (int?)null
        );

        foreach (var metric in metrics)
        {
            total.Spend += metric.Spend;
            total.Revenue += metric.Revenue;
            total.Impressions += metric.Impressions;
            total.Clicks += metric.Clicks;
            total.Conversions += metric.Conversions;
        }

        return total;
    }

    private static CampPageDTO MapAssetGroupsToDTO(
       Campaign campaign,
       IEnumerable<AssetGroup> assetGroups,
       DateOnly startDate,
       DateOnly endDate)
    {
        var groupList = assetGroups.ToList();

        var metrics = groupList
            .SelectMany(ag => ag.DailyMetrics)
            .ToList();

        var total = SumMetrics(metrics);
        var byDate = metrics.ToLookup(metric => metric.Date);

        var points = new List<ChartPoint>();
        int dayCount = endDate.DayNumber - startDate.DayNumber + 1;

        for (int i = 0; i < dayCount; i++)
        {
            var date = startDate.AddDays(i);
            var daily = SumMetrics(byDate[date]);

            points.Add(new ChartPoint
            {
                Date = date,
                Spend = daily.Spend,
                Revenue = daily.Revenue,
                Conversions = daily.Conversions,
                Purchases = daily.Purchases,
                Leads = daily.Leads,
                ROAS = Divide(daily.Revenue, daily.Spend),
                CPA = Divide(daily.Spend, daily.Conversions),
                CTR = Divide(daily.Clicks, daily.Impressions) * 100,
                Impressions = (int)daily.Impressions,
                Clicks = (int)daily.Clicks,
                CPC = Divide(daily.Spend, daily.Clicks),
                CPM = Divide(daily.Spend, daily.Impressions) * 1000,
                ConversionRate = Divide(daily.Conversions, daily.Clicks) * 100
            });
        }

        var rows = new List<TableRow>();

        foreach (var ag in groupList)
        {
            var agTotal = SumMetrics(ag.DailyMetrics);

            rows.Add(new TableRow
            {
                Id = ag.Id,
                Name = ag.Name,
                Status = ag.Status,
                Spend = agTotal.Spend,
                Revenue = agTotal.Revenue,
                Impressions = agTotal.Impressions,
                Clicks = agTotal.Clicks,
                Conversions = agTotal.Conversions,
                CPA = Divide(agTotal.Spend, agTotal.Conversions),
                ROAS = Divide(agTotal.Revenue, agTotal.Spend),
                CTR = Divide(agTotal.Clicks, agTotal.Impressions) * 100,
                CPC = Divide(agTotal.Spend, agTotal.Clicks),
                CPM = Divide(agTotal.Spend, agTotal.Impressions) * 1000,
                ConversionRate = Divide(agTotal.Conversions, agTotal.Clicks) * 100
            });
        }

        return new CampPageDTO
        {
            ClientId = campaign.Platform?.ClientId ?? 0,
            ClientName = campaign.Platform?.Client?.CompanyName ?? "",
            CampName = campaign.Name,
            Status = campaign.Status.ToString(),
            CampPlatform = campaign.Platform?.PlatformType.ToString() ?? "",
            Currency = campaign.Platform?.Currency ?? campaign.Currency,
            CurrencyName = (campaign.Platform?.Currency ?? campaign.Currency).ToString(),
            ChannelType = campaign.ChannelType ?? "PERFORMANCE_MAX",

            Spend = total.Spend,
            Revenue = total.Revenue,
            Impressions = total.Impressions,
            Clicks = total.Clicks,
            Conversions = total.Conversions,
            Purchases = total.Purchases,
            Leads = total.Leads,

            CPA = Divide(total.Spend, total.Conversions),
            ROAS = Divide(total.Revenue, total.Spend),
            CTR = Divide(total.Clicks, total.Impressions) * 100,
            CPC = Divide(total.Spend, total.Clicks),
            CPM = Divide(total.Spend, total.Impressions) * 1000,
            ConversionRate = Divide(total.Conversions, total.Clicks) * 100,
            AOV = Divide(total.Revenue, total.Conversions),

            Points = points,
            AdsetRows = rows
        };
    }

    public static double Divide(double numerator, double denominator)
    {
        return denominator == 0 ? 0 : numerator / denominator;
    }
}
