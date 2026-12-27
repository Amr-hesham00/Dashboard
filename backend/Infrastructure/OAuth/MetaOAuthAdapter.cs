using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Dashboard.Application.DTOs;
using Dashboard.Application.Interfaces.Services;
using Dashboard.Domain.Enums;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace Dashboard.Infrastructure.OAuth;

/// <summary>
/// Meta (Facebook Login / Graph API) OAuth 2.0 adapter implementing authorization URL generation,
/// short-lived to long-lived user access token exchange, authenticated user profile lookup,
/// granted permissions retrieval, best-effort permission revocation, and safe error mapping.
/// Never logs access tokens, authorization codes, app secrets, or full query-string URLs.
/// </summary>
public sealed class MetaOAuthAdapter : IPlatformOAuthAdapter
{
    public const string DefaultApiVersion = "v27.0";
    public const string AuthorizationBaseUrl = "https://www.facebook.com";
    public const string GraphApiBaseUrl = "https://graph.facebook.com";

    // Default Meta long-lived user token lifetime (60 days) used if Meta omits expires_in.
    public const int DefaultLongLivedTokenLifetimeSeconds = 5_184_000;

    // Distinct Data Protection purpose string for Meta tokens.
    public const string MetaTokenProtectionPurpose = "Dashboard.MetaOAuth.Tokens.v1";

    public const string AdsReadScope = "ads_read";
    public const string BusinessManagementScope = "business_management";

    private readonly HttpClient _httpClient;
    private readonly IConfiguration _configuration;
    private readonly ILogger<MetaOAuthAdapter> _logger;

    public MetaOAuthAdapter(
        HttpClient httpClient,
        IConfiguration configuration,
        ILogger<MetaOAuthAdapter> logger)
    {
        _httpClient = httpClient ?? throw new ArgumentNullException(nameof(httpClient));
        _configuration = configuration ?? throw new ArgumentNullException(nameof(configuration));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public PlatformType PlatformType => PlatformType.MetaAds;
    public string TokenProtectionPurpose => MetaTokenProtectionPurpose;
    public bool UsesPkce => false;
    public bool RequiresRefreshTokenOnConnect => false;
    public bool SupportsRefreshToken => false;
    public bool SupportsRevocation => true;
    public IReadOnlyList<string> RequiredScopes { get; } = new[]
    {
        AdsReadScope,
        BusinessManagementScope
    };

    public string ApiVersion => NormalizeApiVersion(_configuration["MetaAds:ApiVersion"]);

    public string BuildAuthorizationUrl(OAuthAuthorizationUrlRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);

        var appId = _configuration["MetaOAuth:AppId"];
        var redirectUri = _configuration["MetaOAuth:RedirectUri"];

        if (string.IsNullOrWhiteSpace(appId) || string.IsNullOrWhiteSpace(redirectUri))
        {
            throw new InvalidOperationException("MetaOAuth:AppId and MetaOAuth:RedirectUri must be configured.");
        }

        var query = new Dictionary<string, string?>
        {
            ["client_id"] = appId,
            ["redirect_uri"] = redirectUri,
            ["response_type"] = "code",
            ["scope"] = string.Join(",", RequiredScopes),
            ["state"] = request.State,
            ["auth_type"] = "rerequest"
        };

        return QueryHelpers.AddQueryString($"{AuthorizationBaseUrl}/{ApiVersion}/dialog/oauth", query);
    }

    public async Task<OAuthTokenExchangeResult> ExchangeCodeAsync(
        OAuthCodeExchangeRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        var appId = _configuration["MetaOAuth:AppId"];
        var appSecret = _configuration["MetaOAuth:AppSecret"];
        var redirectUri = _configuration["MetaOAuth:RedirectUri"];

        if (string.IsNullOrWhiteSpace(appId) ||
            string.IsNullOrWhiteSpace(appSecret) ||
            string.IsNullOrWhiteSpace(redirectUri))
        {
            _logger.LogError("Meta OAuth is not fully configured (MetaOAuth:AppId/AppSecret/RedirectUri).");
            return OAuthTokenExchangeResult.Fail(OAuthErrorCodes.NotConfigured);
        }

        var apiVersion = ApiVersion;

        // 1. Exchange authorization code for short-lived user access token
        var shortLivedUrl = QueryHelpers.AddQueryString(
            $"{GraphApiBaseUrl}/{apiVersion}/oauth/access_token",
            new Dictionary<string, string?>
            {
                ["client_id"] = appId,
                ["client_secret"] = appSecret,
                ["redirect_uri"] = redirectUri,
                ["code"] = request.Code
            });

        var shortLivedResult = await FetchTokenAsync(shortLivedUrl, "short-lived token exchange", request.UserId, cancellationToken);
        if (!shortLivedResult.Success || string.IsNullOrEmpty(shortLivedResult.AccessToken))
        {
            return OAuthTokenExchangeResult.Fail(shortLivedResult.ErrorCode ?? OAuthErrorCodes.AuthorizationFailed);
        }

        // 2. Exchange short-lived user token for long-lived (~60-day) user access token
        var longLivedUrl = QueryHelpers.AddQueryString(
            $"{GraphApiBaseUrl}/{apiVersion}/oauth/access_token",
            new Dictionary<string, string?>
            {
                ["grant_type"] = "fb_exchange_token",
                ["client_id"] = appId,
                ["client_secret"] = appSecret,
                ["fb_exchange_token"] = shortLivedResult.AccessToken
            });

        var longLivedResult = await FetchTokenAsync(longLivedUrl, "long-lived token exchange", request.UserId, cancellationToken);
        if (!longLivedResult.Success || string.IsNullOrEmpty(longLivedResult.AccessToken))
        {
            return OAuthTokenExchangeResult.Fail(longLivedResult.ErrorCode ?? OAuthErrorCodes.AuthorizationFailed);
        }

        var appSecretProof = ComputeAppSecretProof(longLivedResult.AccessToken, appSecret);

        // 3. Retrieve authenticated user's basic profile (/me?fields=id,name) to validate token identity
        var profileResult = await FetchUserProfileAsync(apiVersion, longLivedResult.AccessToken, appSecretProof, request.UserId, cancellationToken);
        if (!profileResult.Success)
        {
            return OAuthTokenExchangeResult.Fail(profileResult.ErrorCode ?? OAuthErrorCodes.AuthorizationFailed);
        }

        // 4. Retrieve granted permissions (/me/permissions) because Meta omits scopes from /oauth/access_token
        var permissionsResult = await FetchGrantedPermissionsAsync(apiVersion, longLivedResult.AccessToken, appSecretProof, request.UserId, cancellationToken);
        if (!permissionsResult.Success)
        {
            return OAuthTokenExchangeResult.Fail(permissionsResult.ErrorCode ?? OAuthErrorCodes.AuthorizationFailed);
        }

        var expiresIn = longLivedResult.ExpiresInSeconds > 0
            ? longLivedResult.ExpiresInSeconds
            : DefaultLongLivedTokenLifetimeSeconds;

        var grantedScopeCsv = string.Join(",", permissionsResult.GrantedScopes);

        _logger.LogInformation(
            "Meta OAuth exchange completed for user {UserId} (profileVerified: {ProfileVerified}, grantedPermissions: {PermissionCount}).",
            request.UserId,
            !string.IsNullOrEmpty(profileResult.Id),
            permissionsResult.GrantedScopes.Count);

        return OAuthTokenExchangeResult.Ok(new OAuthTokenSet(
            longLivedResult.AccessToken,
            RefreshToken: null,
            expiresIn,
            grantedScopeCsv));
    }

    public Task<OAuthTokenExchangeResult> RefreshTokenAsync(
        OAuthTokenRefreshRequest request,
        CancellationToken cancellationToken = default) =>
        Task.FromResult(OAuthTokenExchangeResult.Fail(OAuthErrorCodes.InvalidGrant));

    public async Task RevokeTokenAsync(
        OAuthTokenRevocationRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        if (string.IsNullOrEmpty(request.Token))
            return;

        var appSecret = _configuration["MetaOAuth:AppSecret"];
        var query = new Dictionary<string, string?>
        {
            ["access_token"] = request.Token
        };

        if (!string.IsNullOrWhiteSpace(appSecret))
        {
            query["appsecret_proof"] = ComputeAppSecretProof(request.Token, appSecret);
        }

        var revokeUrl = QueryHelpers.AddQueryString($"{GraphApiBaseUrl}/{ApiVersion}/me/permissions", query);

        try
        {
            using var response = await _httpClient.DeleteAsync(revokeUrl, cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                _logger.LogWarning(
                    "Meta permission revocation returned HTTP {StatusCode} for user {UserId}; proceeding with local deletion.",
                    (int)response.StatusCode,
                    request.UserId);
            }
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            _logger.LogWarning(
                "Meta permission revocation request failed for user {UserId} ({ExceptionType}); proceeding with local deletion.",
                request.UserId,
                ex.GetType().Name);
        }
    }

    public string MapAuthorizationError(string? providerError) =>
        providerError?.Trim().ToLowerInvariant() switch
        {
            OAuthErrorCodes.AccessDenied => OAuthErrorCodes.AccessDenied,
            OAuthErrorCodes.InvalidRequest => OAuthErrorCodes.InvalidRequest,
            OAuthErrorCodes.InvalidClient => OAuthErrorCodes.InvalidClient,
            OAuthErrorCodes.InvalidGrant => OAuthErrorCodes.InvalidGrant,
            OAuthErrorCodes.ScopeNotGranted => OAuthErrorCodes.ScopeNotGranted,
            _ => OAuthErrorCodes.AuthorizationFailed
        };

    public static string MapGraphErrorCode(int? code, int? subcode = null)
    {
        if (code == 190)
            return OAuthErrorCodes.InvalidGrant;

        if (code == 100 && subcode is 36007 or 36008 or 36009)
            return OAuthErrorCodes.InvalidGrant;

        if (code == 100)
            return OAuthErrorCodes.InvalidRequest;

        if (code is 10 or 200 or 294)
            return OAuthErrorCodes.ScopeNotGranted;

        return OAuthErrorCodes.AuthorizationFailed;
    }

    public static string ComputeAppSecretProof(string accessToken, string appSecret)
    {
        var keyBytes = Encoding.UTF8.GetBytes(appSecret);
        var tokenBytes = Encoding.UTF8.GetBytes(accessToken);
        var hashBytes = HMACSHA256.HashData(keyBytes, tokenBytes);
        return Convert.ToHexStringLower(hashBytes);
    }

    public static string NormalizeApiVersion(string? configuredVersion)
    {
        if (string.IsNullOrWhiteSpace(configuredVersion))
            return DefaultApiVersion;

        var trimmed = configuredVersion.Trim();
        return trimmed.StartsWith('v') ? trimmed : $"v{trimmed}";
    }

    private async Task<(bool Success, string? AccessToken, int ExpiresInSeconds, string? ErrorCode)> FetchTokenAsync(
        string url,
        string operationName,
        string userId,
        CancellationToken cancellationToken)
    {
        try
        {
            using var response = await _httpClient.GetAsync(url, cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                var errorCode = await ReadMappedGraphErrorAsync(response, operationName, userId, cancellationToken);
                return (false, null, 0, errorCode);
            }

            var payload = await response.Content.ReadFromJsonAsync<MetaTokenResponse>(cancellationToken);
            if (payload is null || string.IsNullOrEmpty(payload.AccessToken))
            {
                _logger.LogWarning("Meta {Operation} for user {UserId} returned no access token.", operationName, userId);
                return (false, null, 0, OAuthErrorCodes.AuthorizationFailed);
            }

            return (true, payload.AccessToken, payload.ExpiresIn, null);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException)
        {
            _logger.LogWarning(
                "Meta {Operation} for user {UserId} failed ({ExceptionType}).",
                operationName,
                userId,
                ex.GetType().Name);
            return (false, null, 0, OAuthErrorCodes.AuthorizationFailed);
        }
    }

    private async Task<(bool Success, string? Id, string? Name, string? ErrorCode)> FetchUserProfileAsync(
        string apiVersion,
        string accessToken,
        string appSecretProof,
        string userId,
        CancellationToken cancellationToken)
    {
        var url = QueryHelpers.AddQueryString(
            $"{GraphApiBaseUrl}/{apiVersion}/me",
            new Dictionary<string, string?>
            {
                ["fields"] = "id,name",
                ["access_token"] = accessToken,
                ["appsecret_proof"] = appSecretProof
            });

        try
        {
            using var response = await _httpClient.GetAsync(url, cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                var errorCode = await ReadMappedGraphErrorAsync(response, "user profile lookup", userId, cancellationToken);
                return (false, null, null, errorCode);
            }

            var payload = await response.Content.ReadFromJsonAsync<MetaUserProfileResponse>(cancellationToken);
            if (payload is null || string.IsNullOrWhiteSpace(payload.Id))
            {
                _logger.LogWarning("Meta user profile lookup for user {UserId} returned no user id.", userId);
                return (false, null, null, OAuthErrorCodes.AuthorizationFailed);
            }

            return (true, payload.Id, payload.Name, null);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException)
        {
            _logger.LogWarning(
                "Meta user profile lookup for user {UserId} failed ({ExceptionType}).",
                userId,
                ex.GetType().Name);
            return (false, null, null, OAuthErrorCodes.AuthorizationFailed);
        }
    }

    private async Task<(bool Success, IReadOnlyList<string> GrantedScopes, string? ErrorCode)> FetchGrantedPermissionsAsync(
        string apiVersion,
        string accessToken,
        string appSecretProof,
        string userId,
        CancellationToken cancellationToken)
    {
        var url = QueryHelpers.AddQueryString(
            $"{GraphApiBaseUrl}/{apiVersion}/me/permissions",
            new Dictionary<string, string?>
            {
                ["access_token"] = accessToken,
                ["appsecret_proof"] = appSecretProof
            });

        try
        {
            using var response = await _httpClient.GetAsync(url, cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                var errorCode = await ReadMappedGraphErrorAsync(response, "permissions lookup", userId, cancellationToken);
                return (false, Array.Empty<string>(), errorCode);
            }

            var payload = await response.Content.ReadFromJsonAsync<MetaPermissionsResponse>(cancellationToken);
            var granted = payload?.Data?
                .Where(p => !string.IsNullOrWhiteSpace(p.Permission) &&
                            string.Equals(p.Status, "granted", StringComparison.OrdinalIgnoreCase))
                .Select(p => p.Permission!.Trim())
                .Distinct(StringComparer.Ordinal)
                .ToList() ?? new List<string>();

            return (true, granted, null);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException)
        {
            _logger.LogWarning(
                "Meta permissions lookup for user {UserId} failed ({ExceptionType}).",
                userId,
                ex.GetType().Name);
            return (false, Array.Empty<string>(), OAuthErrorCodes.AuthorizationFailed);
        }
    }

    private async Task<string> ReadMappedGraphErrorAsync(
        HttpResponseMessage response,
        string operationName,
        string userId,
        CancellationToken cancellationToken)
    {
        int? metaCode = null;
        int? metaSubcode = null;

        try
        {
            var errPayload = await response.Content.ReadFromJsonAsync<MetaGraphErrorEnvelope>(cancellationToken);
            metaCode = errPayload?.Error?.Code;
            metaSubcode = errPayload?.Error?.ErrorSubcode;
        }
        catch (Exception)
        {
            // Non-JSON error response; fall back to default error mapping.
        }

        var mapped = MapGraphErrorCode(metaCode, metaSubcode);
        _logger.LogWarning(
            "Meta {Operation} failed for user {UserId}: HTTP {StatusCode}, metaCode {MetaCode}, metaSubcode {MetaSubcode}, mapped {ErrorCode}.",
            operationName,
            userId,
            (int)response.StatusCode,
            metaCode,
            metaSubcode,
            mapped);

        return mapped;
    }

    private sealed class MetaTokenResponse
    {
        [JsonPropertyName("access_token")]
        public string? AccessToken { get; set; }

        [JsonPropertyName("token_type")]
        public string? TokenType { get; set; }

        [JsonPropertyName("expires_in")]
        public int ExpiresIn { get; set; }
    }

    private sealed class MetaUserProfileResponse
    {
        [JsonPropertyName("id")]
        public string? Id { get; set; }

        [JsonPropertyName("name")]
        public string? Name { get; set; }
    }

    private sealed class MetaPermissionsResponse
    {
        [JsonPropertyName("data")]
        public List<MetaPermissionEntry>? Data { get; set; }
    }

    private sealed class MetaPermissionEntry
    {
        [JsonPropertyName("permission")]
        public string? Permission { get; set; }

        [JsonPropertyName("status")]
        public string? Status { get; set; }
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
    }
}
