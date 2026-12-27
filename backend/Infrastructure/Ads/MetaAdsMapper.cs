using System.Globalization;
using System.Text.Json.Serialization;
using Dashboard.Application.DTOs;
using Dashboard.Domain.Enums;

namespace Dashboard.Infrastructure.Ads;

/// <summary>
/// Encapsulates Meta Marketing API field lists, ID normalization/formatting,
/// safe string-typed numeric/date parsing, separate purchase/lead extraction,
/// and mapping from Meta Graph API responses into canonical synchronization models.
/// </summary>
public static class MetaAdsMapper
{
    public const int ActiveAccountStatus = 1;
    public const string AccountMetadataFields = "id,account_id,name,currency,timezone_name";
    public const string AdAccountDiscoveryFields = "id,account_id,name,currency,timezone_name,account_status,business";
    public const string CampaignsFields = "id,name,status,effective_status,objective,buying_type,start_time,stop_time";
    public const string AdSetsFields = "id,campaign_id,name,status,effective_status,optimization_goal";
    public const string AdsFields = "id,adset_id,campaign_id,name,status,effective_status,creative{title,body,call_to_action_type,image_url,thumbnail_url,video_id,object_story_spec}";
    public const string DailyInsightsFields = "ad_id,adset_id,campaign_id,date_start,impressions,inline_link_clicks,spend,actions,action_values";

    // Priority order ensures overlapping Meta attribution aliases are never double-counted.
    private static readonly string[] PurchaseActionTypes =
    {
        "purchase",
        "omni_purchase",
        "offsite_conversion.fb_pixel_purchase"
    };

    private static readonly string[] LeadActionTypes =
    {
        "lead",
        "omni_complete_registration",
        "offsite_conversion.fb_pixel_lead"
    };

    public static string? NormalizeAccountId(string? rawAccountId)
    {
        if (string.IsNullOrWhiteSpace(rawAccountId))
            return null;

        var trimmed = rawAccountId.Trim();
        if (trimmed.StartsWith("act_", StringComparison.OrdinalIgnoreCase))
            trimmed = trimmed[4..];

        var digits = new string(trimmed.Where(c => c is not (' ' or '-')).ToArray());
        return digits.Length is >= 1 and <= 32 && digits.All(char.IsAsciiDigit)
            ? digits
            : null;
    }

    public static string FormatAccountId(string accountId)
    {
        var normalized = NormalizeAccountId(accountId);
        return normalized is not null ? $"act_{normalized}" : accountId;
    }

    public static CanonicalDiscoveredAccount? MapDiscoveredAccount(MetaAdAccountItem? item)
    {
        if (item is null || item.AccountStatus != ActiveAccountStatus)
            return null;

        var normalizedId = NormalizeAccountId(item.AccountId ?? item.Id);
        if (string.IsNullOrEmpty(normalizedId))
            return null;

        var formattedId = FormatAccountId(normalizedId);
        var accountName = !string.IsNullOrWhiteSpace(item.Name)
            ? item.Name.Trim()
            : $"Meta Ad Account ({formattedId})";

        return new CanonicalDiscoveredAccount
        {
            ExternalAccountId = normalizedId,
            FormattedAccountId = formattedId,
            AccountName = accountName,
            IsManager = false,
            CurrencyCode = string.IsNullOrWhiteSpace(item.Currency) ? null : item.Currency.Trim(),
            TimeZone = string.IsNullOrWhiteSpace(item.TimeZoneName) ? null : item.TimeZoneName.Trim(),
            ManagerAccountId = string.IsNullOrWhiteSpace(item.Business?.Id) ? null : item.Business.Id.Trim(),
            Level = 0
        };
    }

    public static CanonicalAccountMetadata? MapAccountMetadata(MetaAdAccountItem? item, string fallbackAccountId)
    {
        if (item is null)
            return null;

        var normalizedId = NormalizeAccountId(item.AccountId ?? item.Id) ?? NormalizeAccountId(fallbackAccountId) ?? fallbackAccountId;
        var formattedId = FormatAccountId(normalizedId);

        return new CanonicalAccountMetadata
        {
            ExternalAccountId = normalizedId,
            FormattedExternalId = formattedId,
            AccountName = !string.IsNullOrWhiteSpace(item.Name)
                ? item.Name.Trim()
                : $"Meta Ad Account ({formattedId})",
            CurrencyCode = string.IsNullOrWhiteSpace(item.Currency) ? string.Empty : item.Currency.Trim(),
            TimeZone = string.IsNullOrWhiteSpace(item.TimeZoneName) ? null : item.TimeZoneName.Trim()
        };
    }

    public static CanonicalCampaignRecord? MapCampaign(MetaCampaignItem? item)
    {
        if (item is null || string.IsNullOrWhiteSpace(item.Id))
            return null;

        var extId = item.Id.Trim();
        var effectiveStatus = !string.IsNullOrWhiteSpace(item.EffectiveStatus)
            ? item.EffectiveStatus
            : item.Status;

        return new CanonicalCampaignRecord
        {
            ExternalId = extId,
            Name = !string.IsNullOrWhiteSpace(item.Name) ? item.Name.Trim() : $"Campaign #{extId}",
            Status = MapCampaignStatus(effectiveStatus),
            Objective = MapCampaignObjective(item.Objective),
            ChannelType = "META",
            StartDate = ParseMetaDateTime(item.StartTime),
            EndDate = ParseMetaDateTime(item.StopTime)
        };
    }

    public static CanonicalAdSetRecord? MapAdSet(MetaAdSetItem? item)
    {
        if (item is null || string.IsNullOrWhiteSpace(item.Id) || string.IsNullOrWhiteSpace(item.CampaignId))
            return null;

        var extId = item.Id.Trim();
        var effectiveStatus = !string.IsNullOrWhiteSpace(item.EffectiveStatus)
            ? item.EffectiveStatus
            : item.Status;

        return new CanonicalAdSetRecord
        {
            ExternalId = extId,
            CampaignExternalId = item.CampaignId.Trim(),
            Name = !string.IsNullOrWhiteSpace(item.Name) ? item.Name.Trim() : $"Ad Set #{extId}",
            Status = MapAdSetStatus(effectiveStatus),
            AudienceType = MapOptimizationGoal(item.OptimizationGoal)
        };
    }

    public static CanonicalAdRecord? MapAd(MetaAdItem? item)
    {
        if (item is null || string.IsNullOrWhiteSpace(item.Id) || string.IsNullOrWhiteSpace(item.AdSetId))
            return null;

        var extId = item.Id.Trim();
        var creative = item.Creative;
        var linkData = creative?.ObjectStorySpec?.LinkData;
        var videoData = creative?.ObjectStorySpec?.VideoData;

        var headline = FirstNonEmpty(
            creative?.Title,
            linkData?.Name,
            videoData?.Title,
            item.Name,
            $"Ad #{extId}")!;

        var description = FirstNonEmpty(
            creative?.Body,
            linkData?.Message,
            videoData?.Message);

        var mediaUrl = FirstNonEmpty(
            creative?.ImageUrl,
            creative?.ThumbnailUrl,
            linkData?.Picture,
            videoData?.ImageUrl);

        var mediaType = ResolveMediaType(creative, linkData, videoData);
        var effectiveStatus = !string.IsNullOrWhiteSpace(item.EffectiveStatus)
            ? item.EffectiveStatus
            : item.Status;

        return new CanonicalAdRecord
        {
            ExternalId = extId,
            AdSetExternalId = item.AdSetId.Trim(),
            CampaignExternalId = string.IsNullOrWhiteSpace(item.CampaignId) ? null : item.CampaignId.Trim(),
            Name = !string.IsNullOrWhiteSpace(item.Name) ? item.Name.Trim() : headline,
            Headline = headline,
            Description = description,
            CTA = string.IsNullOrWhiteSpace(creative?.CallToActionType) ? null : creative.CallToActionType.Trim(),
            MediaUrl = mediaUrl,
            MediaType = mediaType,
            Status = MapAdStatus(effectiveStatus)
        };
    }

    public static CanonicalDailyMetricRecord? MapDailyMetric(
        MetaInsightItem? item,
        BusinessModel? businessModel = null)
    {
        if (item is null || string.IsNullOrWhiteSpace(item.AdId) || string.IsNullOrWhiteSpace(item.DateStart))
            return null;

        if (!DateOnly.TryParseExact(
                item.DateStart.Trim(),
                "yyyy-MM-dd",
                CultureInfo.InvariantCulture,
                DateTimeStyles.None,
                out var date))
        {
            return null;
        }

        // Meta spend is already in standard account currency units (never divide by 1,000,000).
        var spend = ParseNonNegativeDouble(item.Spend);
        var impressions = ParseNonNegativeLong(item.Impressions);
        // Use inline_link_clicks exclusively (never broad all-clicks).
        var linkClicks = ParseNonNegativeLong(item.InlineLinkClicks);

        // Keep purchases and leads strictly separate; never sum different action types together.
        var purchases = (int)Math.Clamp(
            Math.Round(ExtractFirstActionValue(item.Actions, PurchaseActionTypes), MidpointRounding.AwayFromZero),
            0,
            int.MaxValue);
        var leads = (int)Math.Clamp(
            Math.Round(ExtractFirstActionValue(item.Actions, LeadActionTypes), MidpointRounding.AwayFromZero),
            0,
            int.MaxValue);
        var purchaseRevenue = Math.Max(0.0, ExtractFirstActionValue(item.ActionValues, PurchaseActionTypes));

        // Populate legacy Conversions according to Client.BusinessModel compatibility without combining.
        var conversions = businessModel == BusinessModel.Lead ? leads : purchases;

        return new CanonicalDailyMetricRecord
        {
            AdExternalId = item.AdId.Trim(),
            AdSetExternalId = string.IsNullOrWhiteSpace(item.AdSetId) ? null : item.AdSetId.Trim(),
            CampaignExternalId = string.IsNullOrWhiteSpace(item.CampaignId) ? null : item.CampaignId.Trim(),
            Date = date,
            Impressions = impressions,
            Clicks = linkClicks,
            Spend = spend,
            Conversions = conversions,
            Purchases = purchases,
            Leads = leads,
            Revenue = purchaseRevenue
        };
    }

    public static double ExtractFirstActionValue(
        IReadOnlyList<MetaActionEntry>? entries,
        IReadOnlyList<string> priorityActionTypes)
    {
        if (entries is null || entries.Count == 0)
            return 0.0;

        foreach (var actionType in priorityActionTypes)
        {
            var match = entries.FirstOrDefault(e =>
                !string.IsNullOrWhiteSpace(e.ActionType) &&
                string.Equals(e.ActionType.Trim(), actionType, StringComparison.OrdinalIgnoreCase));

            if (match is not null)
                return ParseNonNegativeDouble(match.Value);
        }

        return 0.0;
    }

    public static CampaignStatus MapCampaignStatus(string? status) =>
        status?.Trim().ToUpperInvariant() switch
        {
            "ACTIVE" => CampaignStatus.Active,
            "PAUSED" or "CAMPAIGN_PAUSED" or "ADSET_PAUSED" => CampaignStatus.Paused,
            "PENDING_REVIEW" or "IN_PROCESS" or "PREAPPROVED" => CampaignStatus.PendingReview,
            "DISAPPROVED" or "WITH_ISSUES" => CampaignStatus.Rejected,
            "ARCHIVED" or "DELETED" => CampaignStatus.Archived,
            "COMPLETED" => CampaignStatus.Completed,
            _ => CampaignStatus.Draft
        };

    public static CampaignObjective MapCampaignObjective(string? objective) =>
        objective?.Trim().ToUpperInvariant() switch
        {
            "OUTCOME_AWARENESS" or "BRAND_AWARENESS" or "REACH" => CampaignObjective.Awareness,
            "OUTCOME_TRAFFIC" or "LINK_CLICKS" => CampaignObjective.Traffic,
            "OUTCOME_ENGAGEMENT" or "POST_ENGAGEMENT" or "PAGE_LIKES" or "EVENT_RESPONSES" or "VIDEO_VIEWS" or "MESSAGES" => CampaignObjective.Engagement,
            "OUTCOME_LEADS" or "LEAD_GENERATION" => CampaignObjective.Leads,
            "OUTCOME_APP_PROMOTION" or "APP_INSTALLS" => CampaignObjective.AppPromotion,
            "OUTCOME_SALES" or "CONVERSIONS" or "PRODUCT_CATALOG_SALES" or "STORE_VISITS" => CampaignObjective.Sales,
            _ => CampaignObjective.Traffic
        };

    public static AdSetStatus MapAdSetStatus(string? status) =>
        status?.Trim().ToUpperInvariant() switch
        {
            "ACTIVE" => AdSetStatus.Active,
            "ARCHIVED" or "DELETED" or "COMPLETED" => AdSetStatus.Completed,
            _ => AdSetStatus.Paused
        };

    public static AdStatus MapAdStatus(string? status) =>
        status?.Trim().ToUpperInvariant() switch
        {
            "ACTIVE" => AdStatus.Active,
            "DISAPPROVED" or "WITH_ISSUES" => AdStatus.Disapproved,
            "PENDING_REVIEW" or "PENDING_BILLING_INFO" or "IN_PROCESS" or "PREAPPROVED" => AdStatus.Pending,
            _ => AdStatus.Paused
        };

    public static string MapOptimizationGoal(string? goal) =>
        goal?.Trim().ToUpperInvariant() switch
        {
            "OFFSITE_CONVERSIONS" or "VALUE" => "Conversions",
            "LINK_CLICKS" or "LANDING_PAGE_VIEWS" => "Traffic",
            "LEAD_GENERATION" or "QUALITY_LEAD" => "Leads",
            "REACH" or "IMPRESSIONS" or "AD_RECALL_LIFT" => "Awareness",
            "POST_ENGAGEMENT" or "THRUPLAY" or "VIDEO_VIEWS" or "PAGE_LIKES" or "CONVERSATIONS" => "Engagement",
            "APP_INSTALLS" or "IN_APP_VALUE" => "App Promotion",
            _ => "Meta"
        };

    public static MediaType ResolveMediaType(
        MetaAdCreative? creative,
        MetaLinkData? linkData,
        MetaVideoData? videoData)
    {
        if (linkData?.ChildAttachments is { Count: > 0 })
            return MediaType.Carousel;

        if (!string.IsNullOrWhiteSpace(creative?.VideoId) || videoData is not null)
            return MediaType.Video;

        return MediaType.Image;
    }

    public static long ParseNonNegativeLong(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return 0;

        if (long.TryParse(raw.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed))
            return Math.Max(0, parsed);

        if (double.TryParse(raw.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var dbl) &&
            double.IsFinite(dbl))
        {
            return (long)Math.Clamp(Math.Round(dbl, MidpointRounding.AwayFromZero), 0, long.MaxValue);
        }

        return 0;
    }

    public static double ParseNonNegativeDouble(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return 0.0;

        if (double.TryParse(raw.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed) &&
            double.IsFinite(parsed))
        {
            return Math.Max(0.0, parsed);
        }

        return 0.0;
    }

    public static DateTimeOffset? ParseMetaDateTime(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return null;

        if (DateTimeOffset.TryParse(
                raw.Trim(),
                CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
                out var parsed))
        {
            return parsed;
        }

        return null;
    }

    private static string? FirstNonEmpty(params string?[] candidates) =>
        candidates.FirstOrDefault(c => !string.IsNullOrWhiteSpace(c))?.Trim();

    // ─── Graph API Response DTOs ─────────────────────────────────────────

    public sealed class MetaPageResponse<T>
    {
        [JsonPropertyName("data")]
        public List<T>? Data { get; set; }

        [JsonPropertyName("paging")]
        public MetaPaging? Paging { get; set; }
    }

    public sealed class MetaPaging
    {
        [JsonPropertyName("next")]
        public string? Next { get; set; }
    }

    public sealed class MetaAdAccountItem
    {
        [JsonPropertyName("id")]
        public string? Id { get; set; }

        [JsonPropertyName("account_id")]
        public string? AccountId { get; set; }

        [JsonPropertyName("name")]
        public string? Name { get; set; }

        [JsonPropertyName("currency")]
        public string? Currency { get; set; }

        [JsonPropertyName("timezone_name")]
        public string? TimeZoneName { get; set; }

        [JsonPropertyName("account_status")]
        public int AccountStatus { get; set; }

        [JsonPropertyName("business")]
        public MetaBusinessRef? Business { get; set; }
    }

    public sealed class MetaBusinessRef
    {
        [JsonPropertyName("id")]
        public string? Id { get; set; }
    }

    public sealed class MetaCampaignItem
    {
        [JsonPropertyName("id")]
        public string? Id { get; set; }

        [JsonPropertyName("name")]
        public string? Name { get; set; }

        [JsonPropertyName("status")]
        public string? Status { get; set; }

        [JsonPropertyName("effective_status")]
        public string? EffectiveStatus { get; set; }

        [JsonPropertyName("objective")]
        public string? Objective { get; set; }

        [JsonPropertyName("buying_type")]
        public string? BuyingType { get; set; }

        [JsonPropertyName("start_time")]
        public string? StartTime { get; set; }

        [JsonPropertyName("stop_time")]
        public string? StopTime { get; set; }
    }

    public sealed class MetaAdSetItem
    {
        [JsonPropertyName("id")]
        public string? Id { get; set; }

        [JsonPropertyName("campaign_id")]
        public string? CampaignId { get; set; }

        [JsonPropertyName("name")]
        public string? Name { get; set; }

        [JsonPropertyName("status")]
        public string? Status { get; set; }

        [JsonPropertyName("effective_status")]
        public string? EffectiveStatus { get; set; }

        [JsonPropertyName("optimization_goal")]
        public string? OptimizationGoal { get; set; }
    }

    public sealed class MetaAdItem
    {
        [JsonPropertyName("id")]
        public string? Id { get; set; }

        [JsonPropertyName("adset_id")]
        public string? AdSetId { get; set; }

        [JsonPropertyName("campaign_id")]
        public string? CampaignId { get; set; }

        [JsonPropertyName("name")]
        public string? Name { get; set; }

        [JsonPropertyName("status")]
        public string? Status { get; set; }

        [JsonPropertyName("effective_status")]
        public string? EffectiveStatus { get; set; }

        [JsonPropertyName("creative")]
        public MetaAdCreative? Creative { get; set; }
    }

    public sealed class MetaAdCreative
    {
        [JsonPropertyName("title")]
        public string? Title { get; set; }

        [JsonPropertyName("body")]
        public string? Body { get; set; }

        [JsonPropertyName("call_to_action_type")]
        public string? CallToActionType { get; set; }

        [JsonPropertyName("image_url")]
        public string? ImageUrl { get; set; }

        [JsonPropertyName("thumbnail_url")]
        public string? ThumbnailUrl { get; set; }

        [JsonPropertyName("video_id")]
        public string? VideoId { get; set; }

        [JsonPropertyName("object_story_spec")]
        public MetaObjectStorySpec? ObjectStorySpec { get; set; }
    }

    public sealed class MetaObjectStorySpec
    {
        [JsonPropertyName("link_data")]
        public MetaLinkData? LinkData { get; set; }

        [JsonPropertyName("video_data")]
        public MetaVideoData? VideoData { get; set; }
    }

    public sealed class MetaLinkData
    {
        [JsonPropertyName("name")]
        public string? Name { get; set; }

        [JsonPropertyName("message")]
        public string? Message { get; set; }

        [JsonPropertyName("picture")]
        public string? Picture { get; set; }

        [JsonPropertyName("child_attachments")]
        public List<object>? ChildAttachments { get; set; }
    }

    public sealed class MetaVideoData
    {
        [JsonPropertyName("title")]
        public string? Title { get; set; }

        [JsonPropertyName("message")]
        public string? Message { get; set; }

        [JsonPropertyName("image_url")]
        public string? ImageUrl { get; set; }
    }

    public sealed class MetaInsightItem
    {
        [JsonPropertyName("ad_id")]
        public string? AdId { get; set; }

        [JsonPropertyName("adset_id")]
        public string? AdSetId { get; set; }

        [JsonPropertyName("campaign_id")]
        public string? CampaignId { get; set; }

        [JsonPropertyName("date_start")]
        public string? DateStart { get; set; }

        [JsonPropertyName("impressions")]
        public string? Impressions { get; set; }

        [JsonPropertyName("inline_link_clicks")]
        public string? InlineLinkClicks { get; set; }

        [JsonPropertyName("spend")]
        public string? Spend { get; set; }

        [JsonPropertyName("actions")]
        public List<MetaActionEntry>? Actions { get; set; }

        [JsonPropertyName("action_values")]
        public List<MetaActionEntry>? ActionValues { get; set; }
    }

    public sealed class MetaActionEntry
    {
        [JsonPropertyName("action_type")]
        public string? ActionType { get; set; }

        [JsonPropertyName("value")]
        public string? Value { get; set; }
    }
}
