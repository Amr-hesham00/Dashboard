using Dashboard.Domain.Enums;

namespace Dashboard.Application.DTOs;

/// <summary>
/// Platform-independent account metadata captured during synchronization.
/// </summary>
public sealed class CanonicalAccountMetadata
{
    public string? ExternalAccountId { get; init; }
    public string? FormattedExternalId { get; init; }
    public string? AccountName { get; init; }
    public string? CurrencyCode { get; init; }
    public string? TimeZone { get; init; }
}

/// <summary>
/// Platform-independent campaign record for canonical persistence.
/// </summary>
public sealed class CanonicalCampaignRecord
{
    public string ExternalId { get; init; } = null!;
    public string Name { get; init; } = null!;
    public CampaignStatus Status { get; init; } = CampaignStatus.Active;
    public CampaignObjective Objective { get; init; } = CampaignObjective.Traffic;
    public string? ChannelType { get; init; }
    public DateTimeOffset? StartDate { get; init; }
    public DateTimeOffset? EndDate { get; init; }
}

/// <summary>
/// Platform-independent ad set / ad group record for canonical persistence.
/// </summary>
public sealed class CanonicalAdSetRecord
{
    public string ExternalId { get; init; } = null!;
    public string CampaignExternalId { get; init; } = null!;
    public string Name { get; init; } = null!;
    public AdSetStatus Status { get; init; } = AdSetStatus.Active;
    public string AudienceType { get; init; } = "Search";
}

/// <summary>
/// Platform-independent ad creative record for canonical persistence.
/// </summary>
public sealed class CanonicalAdRecord
{
    public string ExternalId { get; init; } = null!;
    public string AdSetExternalId { get; init; } = null!;
    public string? CampaignExternalId { get; init; }
    public string Name { get; init; } = null!;
    public string Headline { get; init; } = null!;
    public string? Description { get; init; }
    public string? CTA { get; init; }
    public string? MediaUrl { get; init; }
    public MediaType? MediaType { get; init; } = Dashboard.Domain.Enums.MediaType.Image;
    public AdStatus Status { get; init; } = AdStatus.Active;
}

/// <summary>
/// Platform-independent daily performance metric for an ad in standard account currency units.
/// </summary>
public sealed class CanonicalDailyMetricRecord
{
    public string AdExternalId { get; init; } = null!;
    public string? AdSetExternalId { get; init; }
    public string? CampaignExternalId { get; init; }
    public DateOnly Date { get; init; }
    public long Impressions { get; init; }
    public long Clicks { get; init; }
    public double Spend { get; init; }
    public double Conversions { get; init; }
    public int? Purchases { get; init; }
    public int? Leads { get; init; }
    public double Revenue { get; init; }
}

/// <summary>
/// Platform-independent asset group record (used for campaign types such as Performance Max).
/// </summary>
public sealed class CanonicalAssetGroupRecord
{
    public string ExternalId { get; init; } = null!;
    public string CampaignExternalId { get; init; } = null!;
    public string Name { get; init; } = null!;
    public AdSetStatus Status { get; init; } = AdSetStatus.Active;
}

/// <summary>
/// Platform-independent daily performance metric for an asset group in standard account currency units.
/// </summary>
public sealed class CanonicalDailyAssetGroupMetricRecord
{
    public string AssetGroupExternalId { get; init; } = null!;
    public string? CampaignExternalId { get; init; }
    public DateOnly Date { get; init; }
    public long Impressions { get; init; }
    public long Clicks { get; init; }
    public double Spend { get; init; }
    public double Conversions { get; init; }
    public int? Purchases { get; init; }
    public int? Leads { get; init; }
    public double Revenue { get; init; }
}

/// <summary>
/// Platform-independent OAuth credentials passed to an ads adapter.
/// </summary>
public sealed record PlatformAdapterCredentials(
    string? AccessToken,
    string? RefreshToken);

/// <summary>
/// Platform-independent account context passed to an ads adapter during synchronization.
/// </summary>
public sealed record PlatformSyncAccountContext(
    string AccountId,
    string? ManagerAccountId,
    PlatformAdapterCredentials Credentials,
    BusinessModel? BusinessModel = null);

/// <summary>
/// Platform-independent discovered advertising account returned by an ads adapter.
/// </summary>
public sealed class CanonicalDiscoveredAccount
{
    public string ExternalAccountId { get; init; } = null!;
    public string FormattedAccountId { get; init; } = null!;
    public string AccountName { get; init; } = null!;
    public bool IsManager { get; init; }
    public bool CanSelect => !IsManager;
    public string? CurrencyCode { get; init; }
    public string? TimeZone { get; init; }
    public string? ManagerAccountId { get; init; }
    public long Level { get; init; }
    public int? AssociatedClientId { get; set; }
    public string? AssociatedClientName { get; set; }
}

/// <summary>
/// Counts of entities and metrics processed during a canonical sync persistence call.
/// </summary>
public readonly record struct CanonicalSyncPersistResult(
    int Campaigns,
    int AdSets,
    int Ads,
    int AssetGroups,
    int Metrics);
