using Dashboard.Application.DTOs;
using Dashboard.Application.Interfaces;
using Dashboard.Domain.Entities;
using Dashboard.Domain.Enums;

namespace Dashboard.Application.Helpers;

/// <summary>
/// Persists canonical platform synchronization metadata, campaign hierarchy,
/// optional asset groups, and daily performance metrics into the application database.
/// Designed to operate within caller-managed transaction boundaries.
/// </summary>
public sealed class PlatformSyncPersister
{
    private readonly IUnitOfWork _unitOfWork;

    public PlatformSyncPersister(IUnitOfWork unitOfWork)
    {
        _unitOfWork = unitOfWork;
    }

    public async Task ApplyAccountMetadataAsync(
        Platform platform,
        CanonicalAccountMetadata? accountMetadata,
        string? fallbackFormattedExternalId = null)
    {
        ArgumentNullException.ThrowIfNull(platform);

        if (accountMetadata is not null)
        {
            if (!string.IsNullOrWhiteSpace(accountMetadata.CurrencyCode) &&
                Enum.TryParse<Currency>(accountMetadata.CurrencyCode, ignoreCase: true, out var accountCurrency))
            {
                platform.Currency = accountCurrency;
            }

            if (!string.IsNullOrWhiteSpace(accountMetadata.AccountName))
            {
                platform.AccountName = accountMetadata.AccountName;
            }

            if (!string.IsNullOrWhiteSpace(accountMetadata.TimeZone))
            {
                platform.TimeZone = accountMetadata.TimeZone;
            }
        }

        var formattedExtId = !string.IsNullOrWhiteSpace(accountMetadata?.FormattedExternalId)
            ? accountMetadata.FormattedExternalId
            : fallbackFormattedExternalId;

        if (!string.IsNullOrWhiteSpace(formattedExtId))
        {
            if (platform.Client != null)
            {
                platform.Client.ExternalId = formattedExtId;
            }
            else
            {
                var client = await _unitOfWork.Client.GetById(platform.ClientId);
                if (client is not null && client.ExternalId != formattedExtId)
                {
                    client.ExternalId = formattedExtId;
                    _unitOfWork.Client.Update(client);
                }
            }
        }

        _unitOfWork.Platform.Update(platform);
        await _unitOfWork.Complete();
    }

    /// <summary>
    /// Updates <paramref name="platform"/> sync state upon successful completion of all required chunks.
    /// </summary>
    public static void FinalizePlatformSyncMetadata(
        Platform platform,
        DateTimeOffset now,
        bool isBackfillDue)
    {
        ArgumentNullException.ThrowIfNull(platform);

        platform.LastSyncedAt = now;
        if (isBackfillDue)
        {
            platform.LastBackfillAt = now;
        }

        platform.LastSyncStatus = SyncStatus.Succeeded;
        platform.LastSyncError = null;
        platform.SyncLockExpiresAt = null;
        platform.SyncLockToken = null;
        platform.SyncRangeStartDate = null;
        platform.SyncRangeEndDate = null;
        platform.LastCompletedChunkEndDate = null;
    }

    /// <summary>
    /// Direct database persistence: updates existing records, inserts new discoveries,
    /// preserves original account currency, and avoids duplicate metrics.
    /// Enforces mutually exclusive hierarchies for standard AdSets/Ads vs. Performance Max AssetGroups.
    /// </summary>
    public async Task<CanonicalSyncPersistResult> PersistSyncDataAsync(
        Platform platform,
        IReadOnlyList<CanonicalCampaignRecord> incomingCampaigns,
        IReadOnlyList<CanonicalAdSetRecord> incomingAdSets,
        IReadOnlyList<CanonicalAdRecord> incomingAds,
        IReadOnlyList<CanonicalDailyMetricRecord> incomingMetrics,
        DateOnly startDate,
        DateOnly endDate,
        DateTimeOffset now,
        IReadOnlyList<CanonicalAssetGroupRecord>? incomingAssetGroups = null,
        IReadOnlyList<CanonicalDailyAssetGroupMetricRecord>? incomingAssetGroupMetrics = null)
    {
        ArgumentNullException.ThrowIfNull(platform);
        ArgumentNullException.ThrowIfNull(incomingCampaigns);
        ArgumentNullException.ThrowIfNull(incomingAdSets);
        ArgumentNullException.ThrowIfNull(incomingAds);
        ArgumentNullException.ThrowIfNull(incomingMetrics);

        var assetGroupsInput = incomingAssetGroups ?? Array.Empty<CanonicalAssetGroupRecord>();
        var assetGroupMetricsInput = incomingAssetGroupMetrics ?? Array.Empty<CanonicalDailyAssetGroupMetricRecord>();

        // A. Upsert Campaigns
        var existingCampaigns = await _unitOfWork.Campaign.GetTrackedByPlatformIdAsync(platform.Id)
                                ?? new List<Campaign>();
        var campaignsByExtId = existingCampaigns
            .Where(c => !string.IsNullOrEmpty(c.ExternalId))
            .GroupBy(c => c.ExternalId!, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);

        bool campaignsChanged = false;
        foreach (var c in existingCampaigns)
        {
            if (c.Currency != platform.Currency)
            {
                c.Currency = platform.Currency;
                campaignsChanged = true;
            }
        }

        int campaignsSynced = 0;
        foreach (var rec in incomingCampaigns.Where(r => !string.IsNullOrWhiteSpace(r.ExternalId)))
        {
            var extId = rec.ExternalId.Trim();
            var name = Truncate(string.IsNullOrWhiteSpace(rec.Name) ? $"Campaign #{extId}" : rec.Name.Trim(), 200);

            if (campaignsByExtId.TryGetValue(extId, out var camp))
            {
                camp.Name = name;
                camp.Status = rec.Status;
                camp.Objective = rec.Objective;
                if (!string.IsNullOrWhiteSpace(rec.ChannelType))
                {
                    camp.ChannelType = rec.ChannelType;
                }
                camp.Currency = platform.Currency;
                if (rec.StartDate.HasValue) camp.StartDate = rec.StartDate.Value;
                camp.EndDate = rec.EndDate;
            }
            else
            {
                camp = new Campaign
                {
                    PlatformId = platform.Id,
                    ExternalId = extId,
                    Name = name,
                    Status = rec.Status,
                    Objective = rec.Objective,
                    ChannelType = rec.ChannelType,
                    Currency = platform.Currency,
                    StartDate = rec.StartDate ?? now,
                    EndDate = rec.EndDate,
                    CreatedAt = now
                };
                await _unitOfWork.Campaign.Create(camp);
                campaignsByExtId[extId] = camp;
            }

            campaignsChanged = true;
            campaignsSynced++;
        }

        if (campaignsChanged)
        {
            await _unitOfWork.Complete();
        }

        // B. Upsert AdSets - non-Performance Max hierarchy only
        var adSetsByExtId = new Dictionary<string, AdSet>(StringComparer.Ordinal);
        int adSetsSynced = 0;
        if (incomingAdSets.Count > 0 || incomingAds.Count > 0)
        {
            var existingAdSets = await _unitOfWork.AdSet.GetTrackedByPlatformIdAsync(platform.Id)
                                 ?? new List<AdSet>();
            adSetsByExtId = existingAdSets
                .Where(a => !string.IsNullOrEmpty(a.ExternalId))
                .GroupBy(a => a.ExternalId!, StringComparer.Ordinal)
                .ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);

            foreach (var rec in incomingAdSets.Where(r => !string.IsNullOrWhiteSpace(r.ExternalId) && !string.IsNullOrWhiteSpace(r.CampaignExternalId)))
            {
                var extId = rec.ExternalId.Trim();
                var campExtId = rec.CampaignExternalId.Trim();
                if (!campaignsByExtId.TryGetValue(campExtId, out var parentCamp))
                    continue;

                // MUTUAL EXCLUSIVITY RULE: Never create AdSets under a Performance Max campaign
                if (IsPerformanceMaxChannel(parentCamp.ChannelType))
                    continue;

                var name = Truncate(string.IsNullOrWhiteSpace(rec.Name) ? $"Ad Group #{extId}" : rec.Name.Trim(), 200);
                var audience = Truncate(string.IsNullOrWhiteSpace(rec.AudienceType) ? "Search" : rec.AudienceType.Trim(), 100);

                if (adSetsByExtId.TryGetValue(extId, out var adSet))
                {
                    adSet.CampaignId = parentCamp.Id;
                    adSet.Name = name;
                    adSet.Status = rec.Status;
                    adSet.AudienceType = audience;
                }
                else
                {
                    adSet = new AdSet
                    {
                        CampaignId = parentCamp.Id,
                        ExternalId = extId,
                        Name = name,
                        AudienceType = audience,
                        AgeRange = "All",
                        Gender = AdSetGender.All,
                        Status = rec.Status,
                        StartDate = parentCamp.StartDate != default ? parentCamp.StartDate : now,
                        EndDate = parentCamp.EndDate
                    };
                    await _unitOfWork.AdSet.Create(adSet);
                    adSetsByExtId[extId] = adSet;
                }

                adSetsSynced++;
            }

            if (adSetsSynced > 0)
            {
                await _unitOfWork.Complete();
            }
        }

        // C. Upsert Ads - non-Performance Max hierarchy only
        var adsByExtId = new Dictionary<string, Ad>(StringComparer.Ordinal);
        int adsSynced = 0;
        if (incomingAds.Count > 0 || incomingMetrics.Count > 0)
        {
            var existingAds = await _unitOfWork.Ad.GetTrackedByPlatformIdAsync(platform.Id)
                              ?? new List<Ad>();
            adsByExtId = existingAds
                .Where(a => !string.IsNullOrEmpty(a.ExternalId))
                .GroupBy(a => a.ExternalId!, StringComparer.Ordinal)
                .ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);

            foreach (var rec in incomingAds.Where(r => !string.IsNullOrWhiteSpace(r.ExternalId) && !string.IsNullOrWhiteSpace(r.AdSetExternalId)))
            {
                var extId = rec.ExternalId.Trim();
                var adSetExtId = rec.AdSetExternalId.Trim();
                if (!adSetsByExtId.TryGetValue(adSetExtId, out var parentAdSet))
                    continue;

                var headline = Truncate(!string.IsNullOrWhiteSpace(rec.Headline) ? rec.Headline.Trim() : $"Ad #{extId}", 200);
                var name = Truncate(!string.IsNullOrWhiteSpace(rec.Name) ? rec.Name.Trim() : headline, 200);
                var description = string.IsNullOrWhiteSpace(rec.Description) ? null : Truncate(rec.Description.Trim(), 1000);
                var cta = string.IsNullOrWhiteSpace(rec.CTA) ? null : Truncate(rec.CTA.Trim(), 100);
                var mediaUrl = string.IsNullOrWhiteSpace(rec.MediaUrl) ? null : Truncate(rec.MediaUrl.Trim(), 500);
                var mediaType = rec.MediaType ?? MediaType.Image;

                if (adsByExtId.TryGetValue(extId, out var ad))
                {
                    ad.Name = name;
                    ad.Headline = headline;
                    ad.Description = description;
                    ad.CTA = cta;
                    ad.MediaURL = mediaUrl;
                    ad.MediaType = mediaType;
                    ad.Status = rec.Status;
                }
                else
                {
                    ad = new Ad
                    {
                        AdSetId = parentAdSet.Id,
                        ExternalId = extId,
                        Name = name,
                        Headline = headline,
                        Description = description,
                        CTA = cta,
                        MediaURL = mediaUrl,
                        MediaType = mediaType,
                        Status = rec.Status,
                        CreatedAt = now
                    };
                    await _unitOfWork.Ad.Create(ad);
                    adsByExtId[extId] = ad;
                }

                adsSynced++;
            }

            if (adsSynced > 0)
            {
                await _unitOfWork.Complete();
            }
        }

        // D. Upsert Daily Performance Metrics for Ads in Original Account Currency without duplicates
        int metricsUpserted = 0;
        if (incomingMetrics.Count > 0)
        {
            var (queryStart, queryEnd) = ResolveMetricQueryRange(incomingMetrics.Select(m => m.Date), startDate, endDate);
            var existingMetrics = await _unitOfWork.AdDailyMetrics.GetTrackedByPlatformAndDateRangeAsync(platform.Id, queryStart, queryEnd)
                                  ?? new List<AdDailyMetrics>();
            var metricsByAdAndDate = existingMetrics.ToDictionary(m => (m.AdId, m.Date), m => m);

            foreach (var rec in incomingMetrics)
            {
                if (string.IsNullOrWhiteSpace(rec.AdExternalId))
                    continue;

                if (!adsByExtId.TryGetValue(rec.AdExternalId.Trim(), out var ad) || ad.Id <= 0)
                    continue;

                var (impressions, clicks, conversions, spend, revenue) = NormalizeMetricValues(
                    rec.Impressions,
                    rec.Clicks,
                    rec.Conversions,
                    rec.Spend,
                    rec.Revenue);

                var purchases = rec.Purchases.HasValue
                    ? (int?)Math.Clamp(rec.Purchases.Value, 0, int.MaxValue)
                    : null;
                var leads = rec.Leads.HasValue
                    ? (int?)Math.Clamp(rec.Leads.Value, 0, int.MaxValue)
                    : null;

                if (metricsByAdAndDate.TryGetValue((ad.Id, rec.Date), out var existingMetric))
                {
                    existingMetric.Impressions = impressions;
                    existingMetric.Clicks = clicks;
                    existingMetric.Conversions = conversions;
                    existingMetric.Purchases = purchases;
                    existingMetric.Leads = leads;
                    existingMetric.Spend = spend;
                    existingMetric.Revenue = revenue;
                }
                else
                {
                    var newMetric = new AdDailyMetrics
                    {
                        AdId = ad.Id,
                        Date = rec.Date,
                        Impressions = impressions,
                        Clicks = clicks,
                        Conversions = conversions,
                        Purchases = purchases,
                        Leads = leads,
                        Spend = spend,
                        Revenue = revenue
                    };
                    await _unitOfWork.AdDailyMetrics.Create(newMetric);
                    metricsByAdAndDate[(ad.Id, rec.Date)] = newMetric;
                }

                metricsUpserted++;
            }

            await _unitOfWork.Complete();
        }

        // E. Upsert AssetGroups - Performance Max hierarchy only
        var assetGroupsByExtId = new Dictionary<string, AssetGroup>(StringComparer.Ordinal);
        int assetGroupsSynced = 0;
        if (assetGroupsInput.Count > 0 || assetGroupMetricsInput.Count > 0)
        {
            var existingAssetGroups = await _unitOfWork.AssetGroup.GetTrackedByPlatformIdAsync(platform.Id)
                                      ?? new List<AssetGroup>();
            assetGroupsByExtId = existingAssetGroups
                .Where(a => !string.IsNullOrEmpty(a.ExternalId))
                .GroupBy(a => a.ExternalId!, StringComparer.Ordinal)
                .ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);

            foreach (var rec in assetGroupsInput.Where(r => !string.IsNullOrWhiteSpace(r.ExternalId) && !string.IsNullOrWhiteSpace(r.CampaignExternalId)))
            {
                var extId = rec.ExternalId.Trim();
                var campExtId = rec.CampaignExternalId.Trim();
                if (!campaignsByExtId.TryGetValue(campExtId, out var parentCamp))
                    continue;

                // MUTUAL EXCLUSIVITY RULE: Never create AssetGroups under non-Performance Max campaigns
                if (!IsPerformanceMaxChannel(parentCamp.ChannelType))
                    continue;

                var name = Truncate(string.IsNullOrWhiteSpace(rec.Name) ? $"Asset Group #{extId}" : rec.Name.Trim(), 200);

                if (assetGroupsByExtId.TryGetValue(extId, out var assetGroup))
                {
                    assetGroup.CampaignId = parentCamp.Id;
                    assetGroup.Name = name;
                    assetGroup.Status = rec.Status;
                }
                else
                {
                    assetGroup = new AssetGroup
                    {
                        CampaignId = parentCamp.Id,
                        ExternalId = extId,
                        Name = name,
                        Status = rec.Status,
                        StartDate = parentCamp.StartDate != default ? parentCamp.StartDate : now,
                        EndDate = parentCamp.EndDate
                    };
                    await _unitOfWork.AssetGroup.Create(assetGroup);
                    assetGroupsByExtId[extId] = assetGroup;
                }

                assetGroupsSynced++;
            }

            if (assetGroupsSynced > 0)
            {
                await _unitOfWork.Complete();
            }
        }

        // F. Upsert Daily Performance Metrics for AssetGroups in Original Account Currency without duplicates
        if (assetGroupMetricsInput.Count > 0)
        {
            var (queryStart, queryEnd) = ResolveMetricQueryRange(assetGroupMetricsInput.Select(m => m.Date), startDate, endDate);
            var existingAgMetrics = await _unitOfWork.DailyAssetGroupMetrics.GetTrackedByPlatformAndDateRangeAsync(platform.Id, queryStart, queryEnd)
                                    ?? new List<DailyAssetGroupMetrics>();
            var agMetricsByGroupAndDate = existingAgMetrics.ToDictionary(m => (m.AssetGroupId, m.Date), m => m);

            foreach (var rec in assetGroupMetricsInput)
            {
                if (string.IsNullOrWhiteSpace(rec.AssetGroupExternalId))
                    continue;

                if (!assetGroupsByExtId.TryGetValue(rec.AssetGroupExternalId.Trim(), out var ag) || ag.Id <= 0)
                    continue;

                var (impressions, clicks, conversions, spend, revenue) = NormalizeMetricValues(
                    rec.Impressions,
                    rec.Clicks,
                    rec.Conversions,
                    rec.Spend,
                    rec.Revenue);

                if (agMetricsByGroupAndDate.TryGetValue((ag.Id, rec.Date), out var existingAgMetric))
                {
                    existingAgMetric.Impressions = impressions;
                    existingAgMetric.Clicks = clicks;
                    existingAgMetric.Conversions = conversions;
                    existingAgMetric.Spend = spend;
                    existingAgMetric.Revenue = revenue;
                }
                else
                {
                    var newMetric = new DailyAssetGroupMetrics
                    {
                        AssetGroupId = ag.Id,
                        Date = rec.Date,
                        Impressions = impressions,
                        Clicks = clicks,
                        Conversions = conversions,
                        Spend = spend,
                        Revenue = revenue
                    };
                    await _unitOfWork.DailyAssetGroupMetrics.Create(newMetric);
                    agMetricsByGroupAndDate[(ag.Id, rec.Date)] = newMetric;
                }

                metricsUpserted++;
            }

            await _unitOfWork.Complete();
        }

        return new CanonicalSyncPersistResult(campaignsSynced, adSetsSynced, adsSynced, assetGroupsSynced, metricsUpserted);
    }

    private static bool IsPerformanceMaxChannel(string? channelType) =>
        string.Equals(channelType, "PERFORMANCE_MAX", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(channelType, "PerformanceMax", StringComparison.OrdinalIgnoreCase);

    private static (DateOnly Start, DateOnly End) ResolveMetricQueryRange(
        IEnumerable<DateOnly> dates,
        DateOnly defaultStart,
        DateOnly defaultEnd)
    {
        var queryStart = defaultStart;
        var queryEnd = defaultEnd;

        foreach (var date in dates)
        {
            if (date < queryStart) queryStart = date;
            if (date > queryEnd) queryEnd = date;
        }

        return (queryStart, queryEnd);
    }

    private static (int Impressions, int Clicks, int Conversions, double Spend, double Revenue) NormalizeMetricValues(
        long rawImpressions,
        long rawClicks,
        double rawConversions,
        double rawSpend,
        double rawRevenue)
    {
        var spend = Math.Round(Math.Max(0.0, rawSpend), 6, MidpointRounding.AwayFromZero);
        var revenue = Math.Round(Math.Max(0.0, rawRevenue), 6);
        var impressions = (int)Math.Clamp(rawImpressions, 0, int.MaxValue);
        var clicks = (int)Math.Clamp(rawClicks, 0, int.MaxValue);
        var conversions = (int)Math.Clamp((long)Math.Round(rawConversions), 0, int.MaxValue);

        return (impressions, clicks, conversions, spend, revenue);
    }

    private static string Truncate(string value, int maxLength)
    {
        if (string.IsNullOrEmpty(value) || value.Length <= maxLength)
            return value;

        return value[..maxLength];
    }
}
