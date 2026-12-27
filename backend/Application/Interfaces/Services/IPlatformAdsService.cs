using Dashboard.Application.DTOs;
using Dashboard.Application.Helpers;
using Dashboard.Domain.Enums;

namespace Dashboard.Application.Interfaces.Services;

/// <summary>
/// Platform-specific advertising service boundary defining account discovery,
/// account metadata retrieval, account ID normalization, campaign hierarchy and
/// daily metrics retrieval, error classification, and synchronization policy.
/// Uses canonical models as the boundary between Application and Infrastructure.
/// </summary>
public interface IPlatformAdsService
{
    /// <summary>The advertising platform handled by this service.</summary>
    PlatformType PlatformType { get; }

    /// <summary>
    /// Returns true if this service supports full data synchronization through <see cref="IPlatformSyncService"/>.
    /// Services implemented for discovery/connection only return false so sync requests fail cleanly.
    /// </summary>
    bool SupportsSync => true;

    /// <summary>Platform-specific synchronization policy (window lengths, chunking, lock duration, retries).</summary>
    PlatformSyncPolicy SyncPolicy { get; }

    /// <summary>
    /// Validates that the retrieved OAuth credentials contain the token(s) required by this platform
    /// (for example, Google Ads requires a refresh token while other platforms may require only an access token).
    /// </summary>
    bool HasRequiredCredentials(PlatformOAuthCredentialsResult credentials);

    /// <summary>Normalizes a raw external account identifier, or returns null if invalid.</summary>
    string? NormalizeAccountId(string? rawAccountId);

    /// <summary>Formats a normalized external account identifier for display/external ID storage.</summary>
    string FormatAccountId(string accountId);

    /// <summary>Discovers all selectable advertiser accounts accessible with the supplied OAuth credentials.</summary>
    Task<IReadOnlyList<CanonicalDiscoveredAccount>> DiscoverAccessibleAccountsAsync(
        PlatformAdapterCredentials credentials,
        CancellationToken cancellationToken = default);

    /// <summary>Retrieves account-level metadata (name, currency, timezone) for the target ad account.</summary>
    Task<CanonicalAccountMetadata?> GetAccountMetadataAsync(
        PlatformSyncAccountContext context,
        CancellationToken cancellationToken = default);

    /// <summary>Retrieves campaigns for the target ad account in canonical form.</summary>
    Task<IReadOnlyList<CanonicalCampaignRecord>> GetCampaignsAsync(
        PlatformSyncAccountContext context,
        CancellationToken cancellationToken = default);

    /// <summary>Retrieves ad sets / ad groups for the target ad account in canonical form.</summary>
    Task<IReadOnlyList<CanonicalAdSetRecord>> GetAdSetsAsync(
        PlatformSyncAccountContext context,
        CancellationToken cancellationToken = default);

    /// <summary>Retrieves ads for the target ad account in canonical form.</summary>
    Task<IReadOnlyList<CanonicalAdRecord>> GetAdsAsync(
        PlatformSyncAccountContext context,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Retrieves asset groups for campaign types that use them (e.g. Google Performance Max).
    /// Platforms without asset groups return an empty list by default.
    /// </summary>
    Task<IReadOnlyList<CanonicalAssetGroupRecord>> GetAssetGroupsAsync(
        PlatformSyncAccountContext context,
        CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<CanonicalAssetGroupRecord>>(Array.Empty<CanonicalAssetGroupRecord>());

    /// <summary>Retrieves daily ad performance metrics for the inclusive date range in canonical form.</summary>
    Task<IReadOnlyList<CanonicalDailyMetricRecord>> GetDailyMetricsAsync(
        PlatformSyncAccountContext context,
        DateOnly startDate,
        DateOnly endDate,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Retrieves daily asset group performance metrics for the inclusive date range in canonical form.
    /// Platforms without asset groups return an empty list by default.
    /// </summary>
    Task<IReadOnlyList<CanonicalDailyAssetGroupMetricRecord>> GetDailyAssetGroupMetricsAsync(
        PlatformSyncAccountContext context,
        DateOnly startDate,
        DateOnly endDate,
        CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<CanonicalDailyAssetGroupMetricRecord>>(Array.Empty<CanonicalDailyAssetGroupMetricRecord>());

    /// <summary>Returns true if the exception represents a transient platform failure that should be retried.</summary>
    bool IsTransientException(Exception exception);

    /// <summary>Returns true if the exception is a recognized platform/transport failure that should be classified.</summary>
    bool IsProviderException(Exception exception);

    /// <summary>Classifies a platform exception into a stable application error code.</summary>
    string ClassifyErrorCode(Exception exception);

    /// <summary>Returns a safe, user-friendly message for an error code.</summary>
    string GetUserErrorMessage(string? errorCode, string? fallback = null);
}

