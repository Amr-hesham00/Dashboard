using Dashboard.Application.DTOs;
using Dashboard.Application.Helpers;
using Dashboard.Application.Interfaces.Services;
using Dashboard.Domain.Enums;
using Google.Ads.Gax.Config;
using Google.Ads.GoogleAds.Config;
using Google.Ads.GoogleAds.Lib;
using Google.Ads.GoogleAds.V26.Errors;
using Google.Ads.GoogleAds.V26.Services;
using Grpc.Core;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace Dashboard.Infrastructure.Ads;

/// <summary>
/// Google Ads implementation of <see cref="IPlatformAdsService"/> encapsulating
/// Google Ads SDK client construction, GAQL execution, canonical mapping delegation
/// via <see cref="GoogleAdsMapper"/>, and Google/gRPC transient and permanent error classification.
/// </summary>
public sealed class GoogleAdsService : IPlatformAdsService
{
    private readonly IConfiguration _configuration;
    private readonly ILogger<GoogleAdsService> _logger;

    public GoogleAdsService(
        IConfiguration configuration,
        ILogger<GoogleAdsService> logger)
    {
        _configuration = configuration ?? throw new ArgumentNullException(nameof(configuration));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public PlatformType PlatformType => PlatformType.GoogleAds;

    public PlatformSyncPolicy SyncPolicy => PlatformSyncPolicy.Default;

    public bool HasRequiredCredentials(PlatformOAuthCredentialsResult credentials) =>
        credentials is not null && !string.IsNullOrEmpty(credentials.RefreshToken);

    public string? NormalizeAccountId(string? rawAccountId) =>
        GoogleAdsMapper.NormalizeCustomerId(rawAccountId);

    public string FormatAccountId(string accountId) =>
        GoogleAdsMapper.FormatCustomerId(accountId);

    public Task<IReadOnlyList<CanonicalDiscoveredAccount>> DiscoverAccessibleAccountsAsync(
        PlatformAdapterCredentials credentials,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(credentials);
        cancellationToken.ThrowIfCancellationRequested();

        if (string.IsNullOrEmpty(credentials.RefreshToken))
        {
            throw new InvalidOperationException("A Google OAuth refresh token is required for Google Ads discovery.");
        }

        var rootClient = CreateGoogleAdsClient(credentials.RefreshToken, loginCustomerId: null);
        var customerService = rootClient.GetService(Google.Ads.GoogleAds.Services.V26.CustomerService);
        var accessibleResourceNames = customerService.ListAccessibleCustomers() ?? Array.Empty<string>();

        var accessibleCustomerIds = accessibleResourceNames
            .Select(GoogleAdsMapper.NormalizeCustomerId)
            .Where(id => !string.IsNullOrEmpty(id))
            .Select(id => id!)
            .Distinct(StringComparer.Ordinal)
            .ToList();

        var discoveredByCustomerId = new Dictionary<string, CanonicalDiscoveredAccount>(StringComparer.Ordinal);

        foreach (var accessibleCustomerId in accessibleCustomerIds)
        {
            cancellationToken.ThrowIfCancellationRequested();

            try
            {
                var client = CreateGoogleAdsClient(credentials.RefreshToken, loginCustomerId: accessibleCustomerId);
                var googleAdsService = client.GetService(Google.Ads.GoogleAds.Services.V26.GoogleAdsService);
                var response = googleAdsService.Search(accessibleCustomerId, GoogleAdsMapper.DirectAndMccAdvertiserQuery);

                foreach (var row in response)
                {
                    var mapped = GoogleAdsMapper.MapDiscoveredAccount(row.CustomerClient, accessibleCustomerId);
                    if (mapped is null || mapped.IsManager || mapped.Level > 1)
                        continue;

                    // If discovered directly (level 0), prefer direct access over MCC access
                    if (!discoveredByCustomerId.ContainsKey(mapped.ExternalAccountId) || mapped.Level == 0)
                    {
                        discoveredByCustomerId[mapped.ExternalAccountId] = mapped;
                    }
                }
            }
            catch (Exception ex) when (ex is GoogleAdsException or RpcException)
            {
                _logger.LogWarning(
                    "Could not query customer_client for accessible customer {CustomerId}: {ExceptionType}.",
                    accessibleCustomerId,
                    ex.GetType().Name);
            }
        }

        var ordered = discoveredByCustomerId.Values
            .OrderBy(a => a.AccountName, StringComparer.OrdinalIgnoreCase)
            .ThenBy(a => a.ExternalAccountId, StringComparer.Ordinal)
            .ToList();

        return Task.FromResult<IReadOnlyList<CanonicalDiscoveredAccount>>(ordered);
    }

    public Task<CanonicalAccountMetadata?> GetAccountMetadataAsync(
        PlatformSyncAccountContext context,
        CancellationToken cancellationToken = default) =>
        Task.FromResult(SearchAndMap(
            context,
            GoogleAdsMapper.AccountDetailsQuery,
            row => GoogleAdsMapper.MapAccountMetadata(row.Customer, context.AccountId),
            cancellationToken).FirstOrDefault());

    public Task<IReadOnlyList<CanonicalCampaignRecord>> GetCampaignsAsync(
        PlatformSyncAccountContext context,
        CancellationToken cancellationToken = default) =>
        Task.FromResult(SearchAndMap(
            context,
            GoogleAdsMapper.CampaignsQuery,
            row => GoogleAdsMapper.MapCampaign(row.Campaign),
            cancellationToken));

    public Task<IReadOnlyList<CanonicalAdSetRecord>> GetAdSetsAsync(
        PlatformSyncAccountContext context,
        CancellationToken cancellationToken = default) =>
        Task.FromResult(SearchAndMap(
            context,
            GoogleAdsMapper.AdGroupsQuery,
            GoogleAdsMapper.MapAdSet,
            cancellationToken));

    public Task<IReadOnlyList<CanonicalAdRecord>> GetAdsAsync(
        PlatformSyncAccountContext context,
        CancellationToken cancellationToken = default) =>
        Task.FromResult(SearchAndMap(
            context,
            GoogleAdsMapper.AdsQuery,
            GoogleAdsMapper.MapAd,
            cancellationToken));

    public Task<IReadOnlyList<CanonicalAssetGroupRecord>> GetAssetGroupsAsync(
        PlatformSyncAccountContext context,
        CancellationToken cancellationToken = default) =>
        Task.FromResult(SearchAndMap(
            context,
            GoogleAdsMapper.AssetGroupsQuery,
            GoogleAdsMapper.MapAssetGroup,
            cancellationToken));

    public Task<IReadOnlyList<CanonicalDailyMetricRecord>> GetDailyMetricsAsync(
        PlatformSyncAccountContext context,
        DateOnly startDate,
        DateOnly endDate,
        CancellationToken cancellationToken = default) =>
        Task.FromResult(SearchAndMap(
            context,
            GoogleAdsMapper.BuildDailyMetricsQuery(startDate, endDate),
            GoogleAdsMapper.MapDailyMetric,
            cancellationToken));

    public Task<IReadOnlyList<CanonicalDailyAssetGroupMetricRecord>> GetDailyAssetGroupMetricsAsync(
        PlatformSyncAccountContext context,
        DateOnly startDate,
        DateOnly endDate,
        CancellationToken cancellationToken = default) =>
        Task.FromResult(SearchAndMap(
            context,
            GoogleAdsMapper.BuildDailyAssetGroupMetricsQuery(startDate, endDate),
            GoogleAdsMapper.MapDailyAssetGroupMetric,
            cancellationToken));

    public bool IsTransientException(Exception exception)
    {
        if (exception is RpcException rpcEx)
        {
            return rpcEx.StatusCode is StatusCode.Unavailable
                or StatusCode.DeadlineExceeded
                or StatusCode.ResourceExhausted
                or StatusCode.Internal
                or StatusCode.Aborted;
        }

        return exception is HttpRequestException;
    }

    public bool IsProviderException(Exception exception) =>
        exception is GoogleAdsException or RpcException or InvalidOperationException or HttpRequestException;

    public string ClassifyErrorCode(Exception exception)
    {
        if (exception is RpcException rpcEx)
        {
            return rpcEx.StatusCode switch
            {
                StatusCode.Unauthenticated => GoogleOAuthErrorCodes.AuthorizationFailed,
                StatusCode.PermissionDenied => GoogleOAuthErrorCodes.UnauthorizedCustomerAccount,
                _ => GoogleOAuthErrorCodes.SyncFailed
            };
        }

        return GoogleOAuthErrorCodes.SyncFailed;
    }

    public string GetUserErrorMessage(string? errorCode, string? fallback = null) =>
        GoogleOAuthErrorCodes.GetUserMessage(errorCode, fallback);

    private IReadOnlyList<T> SearchAndMap<T>(
        PlatformSyncAccountContext context,
        string gaql,
        Func<GoogleAdsRow, T?> map,
        CancellationToken cancellationToken) where T : class
    {
        ArgumentNullException.ThrowIfNull(context);
        cancellationToken.ThrowIfCancellationRequested();

        var client = CreateGoogleAdsClient(context.Credentials.RefreshToken!, context.ManagerAccountId);
        var googleAdsService = client.GetService(Google.Ads.GoogleAds.Services.V26.GoogleAdsService);
        var response = googleAdsService.Search(context.AccountId, gaql);

        var results = new List<T>();
        foreach (var row in response)
        {
            var mapped = map(row);
            if (mapped is not null)
                results.Add(mapped);
        }

        return results;
    }

    private GoogleAdsClient CreateGoogleAdsClient(string refreshToken, string? loginCustomerId)
    {
        var clientId = _configuration["GoogleOAuth:ClientId"];
        var clientSecret = _configuration["GoogleOAuth:ClientSecret"];

        if (string.IsNullOrWhiteSpace(clientId) || string.IsNullOrWhiteSpace(clientSecret))
        {
            throw new InvalidOperationException("Google OAuth ClientId and ClientSecret must be configured.");
        }

        var config = new GoogleAdsConfig
        {
            OAuth2Mode = OAuth2Flow.APPLICATION,
            OAuth2ClientId = clientId,
            OAuth2ClientSecret = clientSecret,
            OAuth2RefreshToken = refreshToken
        };

        var developerToken = _configuration["GoogleAds:DeveloperToken"]
                             ?? _configuration["GoogleOAuth:DeveloperToken"]
                             ?? _configuration["DeveloperToken"];
        if (!string.IsNullOrWhiteSpace(developerToken))
        {
            config.DeveloperToken = developerToken;
        }

        if (!string.IsNullOrWhiteSpace(loginCustomerId))
        {
            config.LoginCustomerId = loginCustomerId;
        }

        return new GoogleAdsClient(config);
    }
}
