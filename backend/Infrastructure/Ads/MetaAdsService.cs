using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using Dashboard.Application.DTOs;
using Dashboard.Application.Helpers;
using Dashboard.Application.Interfaces.Services;
using Dashboard.Domain.Enums;
using Dashboard.Infrastructure.OAuth;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace Dashboard.Infrastructure.Ads;

/// <summary>
/// Meta Ads implementation of <see cref="IPlatformAdsService"/> encapsulating
/// Graph/Marketing API calls, cursor pagination, optional appsecret_proof signing,
/// rate-limit header inspection, canonical mapping delegation via <see cref="MetaAdsMapper"/>,
/// and transient/permanent error classification.
/// Never logs access tokens, app secrets, appsecret_proof values, or full query-string URLs.
/// </summary>
public sealed class MetaAdsService : IPlatformAdsService
{
    public const int ActiveAccountStatus = MetaAdsMapper.ActiveAccountStatus;
    private const int DiscoveryPageLimit = 100;
    private const int HierarchyPageLimit = 200;
    private const int InsightsPageLimit = 500;
    private const int MaxPages = 50;
    private const int RateLimitWarnThresholdPercent = 75;

    private static readonly HashSet<int> TransientErrorCodes = new()
    {
        1, 2, 4, 17, 32, 613, 80000, 80004
    };

    private static readonly PlatformSyncPolicy MetaSyncPolicy = new()
    {
        RetryBaseDelay = TimeSpan.FromSeconds(1)
    };

    private readonly HttpClient _httpClient;
    private readonly IConfiguration _configuration;
    private readonly ILogger<MetaAdsService> _logger;

    public MetaAdsService(
        HttpClient httpClient,
        IConfiguration configuration,
        ILogger<MetaAdsService> logger)
    {
        _httpClient = httpClient ?? throw new ArgumentNullException(nameof(httpClient));
        _configuration = configuration ?? throw new ArgumentNullException(nameof(configuration));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public PlatformType PlatformType => PlatformType.MetaAds;

    public bool SupportsSync => true;

    public PlatformSyncPolicy SyncPolicy => MetaSyncPolicy;

    public bool HasRequiredCredentials(PlatformOAuthCredentialsResult credentials) =>
        credentials is not null && !string.IsNullOrEmpty(credentials.AccessToken);

    public string? NormalizeAccountId(string? rawAccountId) =>
        MetaAdsMapper.NormalizeAccountId(rawAccountId);

    public string FormatAccountId(string accountId) =>
        MetaAdsMapper.FormatAccountId(accountId);

    public async Task<IReadOnlyList<CanonicalDiscoveredAccount>> DiscoverAccessibleAccountsAsync(
        PlatformAdapterCredentials credentials,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(credentials);
        var accessToken = RequireAccessToken(credentials.AccessToken, "Meta Ad Account discovery");

        var url = BuildGraphUrl(
            "me/adaccounts",
            accessToken,
            new Dictionary<string, string?>
            {
                ["fields"] = MetaAdsMapper.AdAccountDiscoveryFields,
                ["limit"] = DiscoveryPageLimit.ToString()
            });

        var items = await FetchAllPagesAsync<MetaAdsMapper.MetaAdAccountItem>(url, "ad account discovery", cancellationToken);

        var discoveredById = new Dictionary<string, CanonicalDiscoveredAccount>(StringComparer.Ordinal);
        foreach (var item in items)
        {
            var mapped = MetaAdsMapper.MapDiscoveredAccount(item);
            if (mapped is not null)
            {
                discoveredById[mapped.ExternalAccountId] = mapped;
            }
        }

        return discoveredById.Values
            .OrderBy(a => a.AccountName, StringComparer.OrdinalIgnoreCase)
            .ThenBy(a => a.ExternalAccountId, StringComparer.Ordinal)
            .ToList();
    }

    public async Task<CanonicalAccountMetadata?> GetAccountMetadataAsync(
        PlatformSyncAccountContext context,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(context);
        cancellationToken.ThrowIfCancellationRequested();

        var accessToken = RequireAccessToken(context.Credentials.AccessToken, "Meta account metadata retrieval");
        var actId = FormatAccountId(context.AccountId);

        var url = BuildGraphUrl(
            actId,
            accessToken,
            new Dictionary<string, string?>
            {
                ["fields"] = MetaAdsMapper.AccountMetadataFields
            });

        using var response = await _httpClient.GetAsync(url, cancellationToken);
        InspectRateLimitHeaders(response, "account metadata");

        if (!response.IsSuccessStatusCode)
        {
            await ThrowMetaApiExceptionAsync(response, "account metadata", cancellationToken);
        }

        var item = await response.Content.ReadFromJsonAsync<MetaAdsMapper.MetaAdAccountItem>(cancellationToken);
        return MetaAdsMapper.MapAccountMetadata(item, context.AccountId);
    }

    public async Task<IReadOnlyList<CanonicalCampaignRecord>> GetCampaignsAsync(
        PlatformSyncAccountContext context,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(context);
        var accessToken = RequireAccessToken(context.Credentials.AccessToken, "Meta campaign retrieval");
        var actId = FormatAccountId(context.AccountId);

        var url = BuildGraphUrl(
            $"{actId}/campaigns",
            accessToken,
            new Dictionary<string, string?>
            {
                ["fields"] = MetaAdsMapper.CampaignsFields,
                ["limit"] = HierarchyPageLimit.ToString()
            });

        var items = await FetchAllPagesAsync<MetaAdsMapper.MetaCampaignItem>(url, "campaigns", cancellationToken);
        return items
            .Select(MetaAdsMapper.MapCampaign)
            .Where(c => c is not null)
            .Select(c => c!)
            .ToList();
    }

    public async Task<IReadOnlyList<CanonicalAdSetRecord>> GetAdSetsAsync(
        PlatformSyncAccountContext context,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(context);
        var accessToken = RequireAccessToken(context.Credentials.AccessToken, "Meta ad set retrieval");
        var actId = FormatAccountId(context.AccountId);

        var url = BuildGraphUrl(
            $"{actId}/adsets",
            accessToken,
            new Dictionary<string, string?>
            {
                ["fields"] = MetaAdsMapper.AdSetsFields,
                ["limit"] = HierarchyPageLimit.ToString()
            });

        var items = await FetchAllPagesAsync<MetaAdsMapper.MetaAdSetItem>(url, "ad sets", cancellationToken);
        return items
            .Select(MetaAdsMapper.MapAdSet)
            .Where(a => a is not null)
            .Select(a => a!)
            .ToList();
    }

    public async Task<IReadOnlyList<CanonicalAdRecord>> GetAdsAsync(
        PlatformSyncAccountContext context,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(context);
        var accessToken = RequireAccessToken(context.Credentials.AccessToken, "Meta ad retrieval");
        var actId = FormatAccountId(context.AccountId);

        var url = BuildGraphUrl(
            $"{actId}/ads",
            accessToken,
            new Dictionary<string, string?>
            {
                ["fields"] = MetaAdsMapper.AdsFields,
                ["limit"] = HierarchyPageLimit.ToString()
            });

        var items = await FetchAllPagesAsync<MetaAdsMapper.MetaAdItem>(url, "ads", cancellationToken);
        return items
            .Select(MetaAdsMapper.MapAd)
            .Where(a => a is not null)
            .Select(a => a!)
            .ToList();
    }

    public async Task<IReadOnlyList<CanonicalDailyMetricRecord>> GetDailyMetricsAsync(
        PlatformSyncAccountContext context,
        DateOnly startDate,
        DateOnly endDate,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(context);
        var accessToken = RequireAccessToken(context.Credentials.AccessToken, "Meta daily insights retrieval");
        var actId = FormatAccountId(context.AccountId);

        var timeRange = JsonSerializer.Serialize(new
        {
            since = startDate.ToString("yyyy-MM-dd"),
            until = endDate.ToString("yyyy-MM-dd")
        });

        var url = BuildGraphUrl(
            $"{actId}/insights",
            accessToken,
            new Dictionary<string, string?>
            {
                ["level"] = "ad",
                ["time_increment"] = "1",
                ["time_range"] = timeRange,
                ["fields"] = MetaAdsMapper.DailyInsightsFields,
                ["limit"] = InsightsPageLimit.ToString()
            });

        var items = await FetchAllPagesAsync<MetaAdsMapper.MetaInsightItem>(url, "daily insights", cancellationToken);
        return items
            .Select(i => MetaAdsMapper.MapDailyMetric(i, context.BusinessModel))
            .Where(m => m is not null)
            .Select(m => m!)
            .ToList();
    }

    public bool IsTransientException(Exception exception)
    {
        if (exception is MetaApiException metaEx)
        {
            if (metaEx.IsTransient)
                return true;

            if (metaEx.MetaErrorCode.HasValue && TransientErrorCodes.Contains(metaEx.MetaErrorCode.Value))
                return true;

            return metaEx.StatusCode is HttpStatusCode.TooManyRequests
                or HttpStatusCode.InternalServerError
                or HttpStatusCode.BadGateway
                or HttpStatusCode.ServiceUnavailable
                or HttpStatusCode.GatewayTimeout;
        }

        return exception is HttpRequestException or TaskCanceledException { InnerException: TimeoutException };
    }

    public bool IsProviderException(Exception exception) =>
        exception is MetaApiException or HttpRequestException or JsonException or InvalidOperationException
            or TaskCanceledException { InnerException: TimeoutException };

    public string ClassifyErrorCode(Exception exception)
    {
        if (exception is MetaApiException metaEx)
        {
            if (metaEx.MetaErrorCode == 190)
                return OAuthErrorCodes.InvalidGrant;

            if (metaEx.MetaErrorCode is 10 or 200 or 294)
                return OAuthErrorCodes.UnauthorizedAccount;

            return OAuthErrorCodes.SyncFailed;
        }

        return OAuthErrorCodes.SyncFailed;
    }

    public string GetUserErrorMessage(string? errorCode, string? fallback = null) =>
        OAuthErrorCodes.GetUserMessage(errorCode, fallback);

    private string RequireAccessToken(string? accessToken, string operation)
    {
        if (string.IsNullOrEmpty(accessToken))
        {
            throw new InvalidOperationException($"A Meta OAuth access token is required for {operation}.");
        }

        return accessToken;
    }

    private string BuildGraphUrl(
        string relativePath,
        string accessToken,
        Dictionary<string, string?> parameters)
    {
        var apiVersion = MetaOAuthAdapter.NormalizeApiVersion(_configuration["MetaAds:ApiVersion"]);
        var appSecret = _configuration["MetaOAuth:AppSecret"];

        var query = new Dictionary<string, string?>(parameters, StringComparer.Ordinal)
        {
            ["access_token"] = accessToken
        };

        if (!string.IsNullOrWhiteSpace(appSecret))
        {
            query["appsecret_proof"] = MetaOAuthAdapter.ComputeAppSecretProof(accessToken, appSecret);
        }

        return QueryHelpers.AddQueryString($"{MetaOAuthAdapter.GraphApiBaseUrl}/{apiVersion}/{relativePath}", query);
    }

    private async Task<List<TItem>> FetchAllPagesAsync<TItem>(
        string initialUrl,
        string operationName,
        CancellationToken cancellationToken)
    {
        var results = new List<TItem>();
        var visitedUrls = new HashSet<string>(StringComparer.Ordinal);
        string? nextUrl = initialUrl;
        int pageCount = 0;

        while (!string.IsNullOrWhiteSpace(nextUrl) && pageCount < MaxPages)
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (!visitedUrls.Add(nextUrl))
            {
                _logger.LogWarning("Meta API {Operation} stopped after detecting a repeated pagination URL.", operationName);
                break;
            }

            pageCount++;

            using var response = await _httpClient.GetAsync(nextUrl, cancellationToken);
            InspectRateLimitHeaders(response, operationName);

            if (!response.IsSuccessStatusCode)
            {
                await ThrowMetaApiExceptionAsync(response, operationName, cancellationToken);
            }

            var page = await response.Content.ReadFromJsonAsync<MetaAdsMapper.MetaPageResponse<TItem>>(cancellationToken);
            if (page?.Data is { Count: > 0 })
            {
                results.AddRange(page.Data);
            }

            nextUrl = page?.Paging?.Next;
        }

        if (pageCount >= MaxPages && !string.IsNullOrWhiteSpace(nextUrl))
        {
            _logger.LogWarning("Meta API {Operation} reached maximum page limit ({MaxPages}).", operationName, MaxPages);
        }

        return results;
    }

    private void InspectRateLimitHeaders(HttpResponseMessage response, string operationName)
    {
        if (response.Headers.TryGetValues("x-ad-account-usage", out var adAccountValues))
        {
            LogHighUsageHeader("x-ad-account-usage", adAccountValues.FirstOrDefault(), operationName);
        }

        if (response.Headers.TryGetValues("x-business-use-case-usage", out var bucValues))
        {
            LogHighUsageHeader("x-business-use-case-usage", bucValues.FirstOrDefault(), operationName);
        }
    }

    private void LogHighUsageHeader(string headerName, string? rawJson, string operationName)
    {
        if (string.IsNullOrWhiteSpace(rawJson))
            return;

        try
        {
            using var doc = JsonDocument.Parse(rawJson);
            var maxPct = FindMaxUsagePercent(doc.RootElement);
            if (maxPct >= RateLimitWarnThresholdPercent)
            {
                _logger.LogWarning(
                    "Meta API rate limit header {HeaderName} reported high utilization ({MaxPercent}%) during {Operation}.",
                    headerName,
                    maxPct,
                    operationName);
            }
        }
        catch (JsonException)
        {
            // Ignore malformed rate-limit header.
        }
    }

    private static int FindMaxUsagePercent(JsonElement element)
    {
        int max = 0;
        if (element.ValueKind == JsonValueKind.Object)
        {
            foreach (var prop in element.EnumerateObject())
            {
                if (prop.Name is "acc_id_util_pct" or "call_count" or "total_cputime" or "total_time" &&
                    prop.Value.ValueKind == JsonValueKind.Number &&
                    prop.Value.TryGetInt32(out var val))
                {
                    if (val > max) max = val;
                }
                else
                {
                    var nested = FindMaxUsagePercent(prop.Value);
                    if (nested > max) max = nested;
                }
            }
        }
        else if (element.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in element.EnumerateArray())
            {
                var nested = FindMaxUsagePercent(item);
                if (nested > max) max = nested;
            }
        }

        return max;
    }

    private async Task ThrowMetaApiExceptionAsync(
        HttpResponseMessage response,
        string operationName,
        CancellationToken cancellationToken)
    {
        int? metaCode = null;
        int? metaSubcode = null;
        bool isTransient = false;

        try
        {
            var errPayload = await response.Content.ReadFromJsonAsync<MetaGraphErrorEnvelope>(cancellationToken);
            metaCode = errPayload?.Error?.Code;
            metaSubcode = errPayload?.Error?.ErrorSubcode;
            isTransient = errPayload?.Error?.IsTransient ?? false;
        }
        catch (Exception)
        {
            // Non-JSON body; preserve HTTP status only.
        }

        _logger.LogWarning(
            "Meta API {Operation} failed: HTTP {StatusCode}, metaCode {MetaCode}, metaSubcode {MetaSubcode}, transient {IsTransient}.",
            operationName,
            (int)response.StatusCode,
            metaCode,
            metaSubcode,
            isTransient);

        throw new MetaApiException(response.StatusCode, metaCode, metaSubcode, isTransient);
    }

    public sealed class MetaApiException : Exception
    {
        public MetaApiException(HttpStatusCode statusCode, int? metaErrorCode, int? metaErrorSubcode, bool isTransient)
            : base($"Meta Graph API request failed with HTTP {(int)statusCode} (code: {metaErrorCode?.ToString() ?? "unknown"}).")
        {
            StatusCode = statusCode;
            MetaErrorCode = metaErrorCode;
            MetaErrorSubcode = metaErrorSubcode;
            IsTransient = isTransient;
        }

        public HttpStatusCode StatusCode { get; }
        public int? MetaErrorCode { get; }
        public int? MetaErrorSubcode { get; }
        public bool IsTransient { get; }
    }

    private sealed class MetaGraphErrorEnvelope
    {
        [JsonPropertyName("error")]
        public MetaGraphErrorBody? Error { get; set; }
    }

    private sealed class MetaGraphErrorBody
    {
        [JsonPropertyName("code")]
        public int? Code { get; set; }

        [JsonPropertyName("error_subcode")]
        public int? ErrorSubcode { get; set; }

        [JsonPropertyName("is_transient")]
        public bool? IsTransient { get; set; }
    }
}
