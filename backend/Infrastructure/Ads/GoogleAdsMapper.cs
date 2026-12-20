using System.Globalization;
using Dashboard.Application.DTOs;
using Dashboard.Domain.Enums;
using Google.Ads.GoogleAds.V26.Enums;
using Google.Ads.GoogleAds.V26.Resources;
using Google.Ads.GoogleAds.V26.Services;

namespace Dashboard.Infrastructure.Ads;

/// <summary>
/// Encapsulates Google Ads GAQL queries, customer ID normalization/formatting,
/// micros conversion, and mapping from Google Ads SDK V26 responses into
/// platform-independent canonical synchronization models.
/// </summary>
public static class GoogleAdsMapper
{
    public const string DirectAndMccAdvertiserQuery = @"
        SELECT
            customer_client.id,
            customer_client.descriptive_name,
            customer_client.manager,
            customer_client.level,
            customer_client.currency_code,
            customer_client.status,
            customer_client.test_account
        FROM customer_client
        WHERE customer_client.level <= 1
          AND customer_client.manager = FALSE
          AND customer_client.status = 'ENABLED'
          AND customer_client.hidden = FALSE";

    public const string AccountDetailsQuery = @"
        SELECT
            customer.id,
            customer.descriptive_name,
            customer.currency_code,
            customer.time_zone
        FROM customer
        LIMIT 1";

    public const string CampaignsQuery = @"
        SELECT
            campaign.id,
            campaign.name,
            campaign.status,
            campaign.advertising_channel_type,
            campaign.start_date_time,
            campaign.end_date_time
        FROM campaign";

    public const string AdGroupsQuery = @"
        SELECT
            ad_group.id,
            ad_group.name,
            ad_group.status,
            ad_group.type,
            campaign.id
        FROM ad_group";

    public const string AdsQuery = @"
        SELECT
            ad_group_ad.ad.id,
            ad_group_ad.ad.name,
            ad_group_ad.ad.type,
            ad_group_ad.ad.final_urls,
            ad_group_ad.ad.responsive_search_ad.headlines,
            ad_group_ad.ad.responsive_search_ad.descriptions,
            ad_group_ad.ad.expanded_text_ad.headline_part1,
            ad_group_ad.ad.expanded_text_ad.description,
            ad_group_ad.status,
            ad_group_ad.policy_summary.approval_status,
            ad_group.id,
            campaign.id
        FROM ad_group_ad";

    public const string AssetGroupsQuery = @"
        SELECT
            asset_group.id,
            asset_group.name,
            asset_group.status,
            campaign.id
        FROM asset_group";

    public static string BuildDailyMetricsQuery(DateOnly startDate, DateOnly endDate) => $@"
        SELECT
            ad_group_ad.ad.id,
            ad_group.id,
            campaign.id,
            segments.date,
            metrics.impressions,
            metrics.clicks,
            metrics.cost_micros,
            metrics.conversions,
            metrics.conversions_value
        FROM ad_group_ad
        WHERE segments.date BETWEEN '{startDate:yyyy-MM-dd}' AND '{endDate:yyyy-MM-dd}'";

    public static string BuildDailyAssetGroupMetricsQuery(DateOnly startDate, DateOnly endDate) => $@"
        SELECT
            asset_group.id,
            campaign.id,
            segments.date,
            metrics.impressions,
            metrics.clicks,
            metrics.cost_micros,
            metrics.conversions,
            metrics.conversions_value
        FROM asset_group
        WHERE segments.date BETWEEN '{startDate:yyyy-MM-dd}' AND '{endDate:yyyy-MM-dd}'";

    public static string? NormalizeCustomerId(string? rawCustomerId)
    {
        if (string.IsNullOrWhiteSpace(rawCustomerId))
            return null;

        var input = rawCustomerId.Trim();
        if (input.StartsWith("customers/", StringComparison.OrdinalIgnoreCase))
            input = input[10..];

        var digits = new string(input.Where(c => c is not ('-' or ' ')).ToArray());
        return digits.Length is >= 1 and <= 15 && digits.All(char.IsAsciiDigit) ? digits : null;
    }

    public static string FormatCustomerId(string customerId)
    {
        var normalized = NormalizeCustomerId(customerId) ?? customerId;
        return normalized.Length == 10
            ? $"{normalized[..3]}-{normalized[3..6]}-{normalized[6..]}"
            : normalized;
    }

    public static double ConvertMicrosToCurrency(long micros)
    {
        if (micros <= 0)
            return 0.0;

        return (double)Math.Round(micros / 1_000_000m, 6, MidpointRounding.AwayFromZero);
    }

    public static CanonicalDiscoveredAccount? MapDiscoveredAccount(
        CustomerClient? cc,
        string accessibleCustomerId)
    {
        if (cc is null ||
            cc.Manager ||
            cc.Level > 1 ||
            cc.Hidden ||
            cc.Status != CustomerStatusEnum.Types.CustomerStatus.Enabled)
        {
            return null;
        }

        var cid = cc.Id > 0
            ? cc.Id.ToString(CultureInfo.InvariantCulture)
            : NormalizeCustomerId(cc.ClientCustomer);

        if (string.IsNullOrEmpty(cid))
            return null;

        var formattedId = FormatCustomerId(cid);
        var displayName = !string.IsNullOrWhiteSpace(cc.DescriptiveName)
            ? cc.DescriptiveName
            : $"Google Ads Account ({formattedId})";

        return new CanonicalDiscoveredAccount
        {
            ExternalAccountId = cid,
            FormattedAccountId = formattedId,
            AccountName = displayName,
            IsManager = false,
            CurrencyCode = string.IsNullOrWhiteSpace(cc.CurrencyCode) ? null : cc.CurrencyCode,
            ManagerAccountId = cc.Level > 0 ? accessibleCustomerId : null,
            Level = cc.Level
        };
    }

    public static CanonicalAccountMetadata? MapAccountMetadata(
        Customer? cust,
        string fallbackCustomerId)
    {
        if (cust is null)
            return null;

        var cid = cust.Id > 0
            ? cust.Id.ToString(CultureInfo.InvariantCulture)
            : fallbackCustomerId;
        var formattedId = FormatCustomerId(cid);

        return new CanonicalAccountMetadata
        {
            ExternalAccountId = cid,
            FormattedExternalId = formattedId,
            AccountName = !string.IsNullOrWhiteSpace(cust.DescriptiveName)
                ? cust.DescriptiveName
                : $"Google Ads Account ({formattedId})",
            CurrencyCode = cust.CurrencyCode ?? string.Empty,
            TimeZone = string.IsNullOrWhiteSpace(cust.TimeZone) ? null : cust.TimeZone
        };
    }

    public static CanonicalCampaignRecord? MapCampaign(Google.Ads.GoogleAds.V26.Resources.Campaign? c)
    {
        if (c is null || c.Id <= 0)
            return null;

        var extId = c.Id.ToString(CultureInfo.InvariantCulture);
        return new CanonicalCampaignRecord
        {
            ExternalId = extId,
            Name = !string.IsNullOrWhiteSpace(c.Name) ? c.Name : $"Campaign #{extId}",
            Status = MapCampaignStatus(c.Status),
            Objective = MapCampaignObjective(c.AdvertisingChannelType),
            ChannelType = c.AdvertisingChannelType.ToString(),
            StartDate = ParseGoogleAdsDateTime(c.StartDateTime),
            EndDate = ParseGoogleAdsDateTime(c.EndDateTime)
        };
    }

    public static CanonicalAdSetRecord? MapAdSet(GoogleAdsRow row)
    {
        var ag = row.AdGroup;
        var camp = row.Campaign;
        if (ag is null || ag.Id <= 0)
            return null;

        var campaignExtId = camp is { Id: > 0 }
            ? camp.Id.ToString(CultureInfo.InvariantCulture)
            : ExtractTrailingResourceId(ag.Campaign);

        if (string.IsNullOrEmpty(campaignExtId))
            return null;

        var extId = ag.Id.ToString(CultureInfo.InvariantCulture);
        return new CanonicalAdSetRecord
        {
            ExternalId = extId,
            CampaignExternalId = campaignExtId,
            Name = !string.IsNullOrWhiteSpace(ag.Name) ? ag.Name : $"Ad Group #{extId}",
            Status = MapAdSetStatus(ag.Status),
            AudienceType = MapAdGroupAudienceType(ag.Type)
        };
    }

    public static CanonicalAdRecord? MapAd(GoogleAdsRow row)
    {
        var aga = row.AdGroupAd;
        var ad = aga?.Ad;
        if (aga is null || ad is null || ad.Id <= 0)
            return null;

        var adGroupExtId = row.AdGroup is { Id: > 0 }
            ? row.AdGroup.Id.ToString(CultureInfo.InvariantCulture)
            : ExtractTrailingResourceId(aga.AdGroup);

        if (string.IsNullOrEmpty(adGroupExtId))
            return null;

        var campaignExtId = row.Campaign is { Id: > 0 }
            ? row.Campaign.Id.ToString(CultureInfo.InvariantCulture)
            : null;

        var extId = ad.Id.ToString(CultureInfo.InvariantCulture);
        var headline = ExtractAdHeadline(ad, extId);
        var description = ExtractAdDescription(ad);
        var finalUrl = ad.FinalUrls is { Count: > 0 } ? ad.FinalUrls[0] : null;
        var approvalStatus = aga.PolicySummary?.ApprovalStatus
                             ?? PolicyApprovalStatusEnum.Types.PolicyApprovalStatus.Unspecified;

        return new CanonicalAdRecord
        {
            ExternalId = extId,
            AdSetExternalId = adGroupExtId,
            CampaignExternalId = campaignExtId,
            Name = !string.IsNullOrWhiteSpace(ad.Name) ? ad.Name : headline,
            Headline = headline,
            Description = description,
            MediaUrl = finalUrl,
            MediaType = MapAdMediaType(ad.Type),
            Status = MapAdStatus(aga.Status, approvalStatus)
        };
    }

    public static CanonicalAssetGroupRecord? MapAssetGroup(GoogleAdsRow row)
    {
        var ag = row.AssetGroup;
        if (ag is null || ag.Id <= 0)
            return null;

        var campaignExtId = row.Campaign is { Id: > 0 }
            ? row.Campaign.Id.ToString(CultureInfo.InvariantCulture)
            : ExtractTrailingResourceId(ag.Campaign);

        if (string.IsNullOrEmpty(campaignExtId))
            return null;

        var extId = ag.Id.ToString(CultureInfo.InvariantCulture);
        return new CanonicalAssetGroupRecord
        {
            ExternalId = extId,
            CampaignExternalId = campaignExtId,
            Name = !string.IsNullOrWhiteSpace(ag.Name) ? ag.Name : $"Asset Group #{extId}",
            Status = MapAssetGroupStatus(ag.Status)
        };
    }

    public static CanonicalDailyMetricRecord? MapDailyMetric(GoogleAdsRow row)
    {
        var ad = row.AdGroupAd?.Ad;
        var segments = row.Segments;
        var metrics = row.Metrics;
        if (ad is null || ad.Id <= 0 || segments is null || metrics is null)
            return null;

        if (!DateOnly.TryParseExact(segments.Date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var reportDate))
            return null;

        var adGroupExtId = row.AdGroup is { Id: > 0 }
            ? row.AdGroup.Id.ToString(CultureInfo.InvariantCulture)
            : ExtractTrailingResourceId(row.AdGroupAd?.AdGroup);

        var campaignExtId = row.Campaign is { Id: > 0 }
            ? row.Campaign.Id.ToString(CultureInfo.InvariantCulture)
            : null;

        return new CanonicalDailyMetricRecord
        {
            AdExternalId = ad.Id.ToString(CultureInfo.InvariantCulture),
            AdSetExternalId = adGroupExtId,
            CampaignExternalId = campaignExtId,
            Date = reportDate,
            Impressions = metrics.Impressions,
            Clicks = metrics.Clicks,
            Spend = ConvertMicrosToCurrency(metrics.CostMicros),
            Conversions = metrics.Conversions,
            Revenue = metrics.ConversionsValue
        };
    }

    public static CanonicalDailyAssetGroupMetricRecord? MapDailyAssetGroupMetric(GoogleAdsRow row)
    {
        var ag = row.AssetGroup;
        var segments = row.Segments;
        var metrics = row.Metrics;
        if (ag is null || ag.Id <= 0 || segments is null || metrics is null)
            return null;

        if (!DateOnly.TryParseExact(segments.Date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var reportDate))
            return null;

        var campaignExtId = row.Campaign is { Id: > 0 }
            ? row.Campaign.Id.ToString(CultureInfo.InvariantCulture)
            : ExtractTrailingResourceId(ag.Campaign);

        return new CanonicalDailyAssetGroupMetricRecord
        {
            AssetGroupExternalId = ag.Id.ToString(CultureInfo.InvariantCulture),
            CampaignExternalId = campaignExtId,
            Date = reportDate,
            Impressions = metrics.Impressions,
            Clicks = metrics.Clicks,
            Spend = ConvertMicrosToCurrency(metrics.CostMicros),
            Conversions = metrics.Conversions,
            Revenue = metrics.ConversionsValue
        };
    }

    public static CampaignStatus MapCampaignStatus(CampaignStatusEnum.Types.CampaignStatus status) =>
        status switch
        {
            CampaignStatusEnum.Types.CampaignStatus.Enabled => CampaignStatus.Active,
            CampaignStatusEnum.Types.CampaignStatus.Paused => CampaignStatus.Paused,
            CampaignStatusEnum.Types.CampaignStatus.Removed => CampaignStatus.Archived,
            _ => CampaignStatus.Draft
        };

    public static CampaignObjective MapCampaignObjective(AdvertisingChannelTypeEnum.Types.AdvertisingChannelType channelType) =>
        channelType switch
        {
            AdvertisingChannelTypeEnum.Types.AdvertisingChannelType.Search => CampaignObjective.Traffic,
            AdvertisingChannelTypeEnum.Types.AdvertisingChannelType.Display => CampaignObjective.Awareness,
            AdvertisingChannelTypeEnum.Types.AdvertisingChannelType.Video => CampaignObjective.Awareness,
            AdvertisingChannelTypeEnum.Types.AdvertisingChannelType.Shopping => CampaignObjective.Sales,
            AdvertisingChannelTypeEnum.Types.AdvertisingChannelType.PerformanceMax => CampaignObjective.Sales,
            AdvertisingChannelTypeEnum.Types.AdvertisingChannelType.MultiChannel => CampaignObjective.AppPromotion,
            AdvertisingChannelTypeEnum.Types.AdvertisingChannelType.LocalServices => CampaignObjective.Leads,
            AdvertisingChannelTypeEnum.Types.AdvertisingChannelType.DemandGen => CampaignObjective.Engagement,
            _ => CampaignObjective.Traffic
        };

    public static AdSetStatus MapAdSetStatus(AdGroupStatusEnum.Types.AdGroupStatus status) =>
        status switch
        {
            AdGroupStatusEnum.Types.AdGroupStatus.Enabled => AdSetStatus.Active,
            AdGroupStatusEnum.Types.AdGroupStatus.Paused => AdSetStatus.Paused,
            AdGroupStatusEnum.Types.AdGroupStatus.Removed => AdSetStatus.Completed,
            _ => AdSetStatus.Paused
        };

    public static AdSetStatus MapAssetGroupStatus(AssetGroupStatusEnum.Types.AssetGroupStatus status) =>
        status switch
        {
            AssetGroupStatusEnum.Types.AssetGroupStatus.Enabled => AdSetStatus.Active,
            AssetGroupStatusEnum.Types.AssetGroupStatus.Paused => AdSetStatus.Paused,
            AssetGroupStatusEnum.Types.AssetGroupStatus.Removed => AdSetStatus.Completed,
            _ => AdSetStatus.Paused
        };

    public static string MapAdGroupAudienceType(AdGroupTypeEnum.Types.AdGroupType adGroupType) =>
        adGroupType switch
        {
            AdGroupTypeEnum.Types.AdGroupType.SearchStandard
                or AdGroupTypeEnum.Types.AdGroupType.SearchDynamicAds => "Search",
            AdGroupTypeEnum.Types.AdGroupType.DisplayStandard => "Display",
            AdGroupTypeEnum.Types.AdGroupType.ShoppingProductAds
                or AdGroupTypeEnum.Types.AdGroupType.ShoppingSmartAds
                or AdGroupTypeEnum.Types.AdGroupType.ShoppingComparisonListingAds => "Shopping",
            AdGroupTypeEnum.Types.AdGroupType.VideoBumper
                or AdGroupTypeEnum.Types.AdGroupType.VideoTrueViewInStream
                or AdGroupTypeEnum.Types.AdGroupType.VideoTrueViewInDisplay
                or AdGroupTypeEnum.Types.AdGroupType.VideoNonSkippableInStream
                or AdGroupTypeEnum.Types.AdGroupType.VideoResponsive
                or AdGroupTypeEnum.Types.AdGroupType.VideoEfficientReach => "Video",
            _ => "General"
        };

    public static AdStatus MapAdStatus(
        AdGroupAdStatusEnum.Types.AdGroupAdStatus status,
        PolicyApprovalStatusEnum.Types.PolicyApprovalStatus approvalStatus)
    {
        if (approvalStatus == PolicyApprovalStatusEnum.Types.PolicyApprovalStatus.Disapproved)
            return AdStatus.Disapproved;

        return status switch
        {
            AdGroupAdStatusEnum.Types.AdGroupAdStatus.Enabled => AdStatus.Active,
            AdGroupAdStatusEnum.Types.AdGroupAdStatus.Paused => AdStatus.Paused,
            AdGroupAdStatusEnum.Types.AdGroupAdStatus.Removed => AdStatus.Paused,
            _ => AdStatus.Pending
        };
    }

    public static MediaType MapAdMediaType(AdTypeEnum.Types.AdType adType) =>
        adType switch
        {
            AdTypeEnum.Types.AdType.VideoAd
                or AdTypeEnum.Types.AdType.VideoBumperAd
                or AdTypeEnum.Types.AdType.VideoNonSkippableInStreamAd
                or AdTypeEnum.Types.AdType.VideoTrueviewInStreamAd
                or AdTypeEnum.Types.AdType.VideoResponsiveAd
                or AdTypeEnum.Types.AdType.InFeedVideoAd
                or AdTypeEnum.Types.AdType.DemandGenVideoResponsiveAd => MediaType.Video,
            AdTypeEnum.Types.AdType.DemandGenCarouselAd => MediaType.Carousel,
            _ => MediaType.Image
        };

    public static string ExtractAdHeadline(Google.Ads.GoogleAds.V26.Resources.Ad ad, string fallbackId)
    {
        if (ad.ResponsiveSearchAd?.Headlines is { Count: > 0 })
        {
            var rsaHeadline = ad.ResponsiveSearchAd.Headlines
                .Select(h => h.Text)
                .FirstOrDefault(t => !string.IsNullOrWhiteSpace(t));
            if (!string.IsNullOrWhiteSpace(rsaHeadline))
                return Truncate(rsaHeadline.Trim(), 200);
        }

        if (!string.IsNullOrWhiteSpace(ad.ExpandedTextAd?.HeadlinePart1))
        {
            return Truncate(ad.ExpandedTextAd.HeadlinePart1.Trim(), 200);
        }

        if (!string.IsNullOrWhiteSpace(ad.Name))
        {
            return Truncate(ad.Name.Trim(), 200);
        }

        return $"Ad #{fallbackId}";
    }

    public static string? ExtractAdDescription(Google.Ads.GoogleAds.V26.Resources.Ad ad)
    {
        if (ad.ResponsiveSearchAd?.Descriptions is { Count: > 0 })
        {
            var rsaDesc = ad.ResponsiveSearchAd.Descriptions
                .Select(d => d.Text)
                .FirstOrDefault(t => !string.IsNullOrWhiteSpace(t));
            if (!string.IsNullOrWhiteSpace(rsaDesc))
                return Truncate(rsaDesc.Trim(), 1000);
        }

        if (!string.IsNullOrWhiteSpace(ad.ExpandedTextAd?.Description))
        {
            return Truncate(ad.ExpandedTextAd.Description.Trim(), 1000);
        }

        return null;
    }

    public static DateTimeOffset? ParseGoogleAdsDateTime(string? rawDateTime)
    {
        if (string.IsNullOrWhiteSpace(rawDateTime))
            return null;

        if (DateTimeOffset.TryParse(
            rawDateTime.Trim(),
            CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
            out var parsed))
        {
            return parsed;
        }

        return null;
    }

    public static string? ExtractTrailingResourceId(string? resourceName)
    {
        if (string.IsNullOrWhiteSpace(resourceName))
            return null;

        var lastSlash = resourceName.LastIndexOf('/');
        var candidate = lastSlash >= 0 ? resourceName[(lastSlash + 1)..] : resourceName;
        return NormalizeCustomerId(candidate);
    }

    private static string Truncate(string value, int maxLength)
    {
        if (string.IsNullOrEmpty(value) || value.Length <= maxLength)
            return value;

        return value[..maxLength];
    }
}
