using System.Net.Http.Json;
using System.Text.Json;
using Dashboard.Application.DTOs;
using Dashboard.Application.Interfaces.Services;
using Dashboard.Domain.Enums;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace Dashboard.Infrastructure.OAuth;

/// <summary>
/// Google OAuth 2.0 web-server adapter implementing provider-specific URL generation,
/// code exchange, token refresh, token revocation, and error mapping.
/// </summary>
public sealed class GoogleOAuthAdapter : IPlatformOAuthAdapter
{
    public const string AuthorizationEndpoint = "https://accounts.google.com/o/oauth2/v2/auth";
    public const string TokenEndpoint = "https://oauth2.googleapis.com/token";
    public const string RevocationEndpoint = "https://oauth2.googleapis.com/revoke";
    public const string GoogleAdsScope = "https://www.googleapis.com/auth/adwords";

    // Data Protection purpose string; changing it makes existing stored tokens unreadable.
    public const string LegacyTokenProtectionPurpose = "Dashboard.GoogleOAuth.Tokens.v1";

    private readonly HttpClient _httpClient;
    private readonly IConfiguration _configuration;
    private readonly ILogger<GoogleOAuthAdapter> _logger;

    public GoogleOAuthAdapter(
        HttpClient httpClient,
        IConfiguration configuration,
        ILogger<GoogleOAuthAdapter> logger)
    {
        _httpClient = httpClient;
        _configuration = configuration;
        _logger = logger;
    }

    public PlatformType PlatformType => PlatformType.GoogleAds;
    public string TokenProtectionPurpose => LegacyTokenProtectionPurpose;
    public bool UsesPkce => true;
    public bool RequiresRefreshTokenOnConnect => true;
    public bool SupportsRefreshToken => true;
    public bool SupportsRevocation => true;
    public IReadOnlyList<string> RequiredScopes { get; } = new[] { GoogleAdsScope };

    public string BuildAuthorizationUrl(OAuthAuthorizationUrlRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);

        var clientId = _configuration["GoogleOAuth:ClientId"];
        var redirectUri = _configuration["GoogleOAuth:RedirectUri"];

        if (string.IsNullOrWhiteSpace(clientId) || string.IsNullOrWhiteSpace(redirectUri))
        {
            throw new InvalidOperationException($"{clientId} or {redirectUri} is not configured.");
        }

        var query = new Dictionary<string, string?>
        {
            ["client_id"] = clientId,
            ["redirect_uri"] = redirectUri,
            ["response_type"] = "code",
            ["scope"] = GoogleAdsScope,
            ["state"] = request.State,
            ["access_type"] = "offline",
            ["prompt"] = "select_account consent",
        };

        if (!string.IsNullOrWhiteSpace(request.CodeChallenge))
        {
            query["code_challenge"] = request.CodeChallenge;
            query["code_challenge_method"] = string.IsNullOrWhiteSpace(request.CodeChallengeMethod)
                ? "S256"
                : request.CodeChallengeMethod;
        }

        return QueryHelpers.AddQueryString(AuthorizationEndpoint, query);
    }

    public Task<OAuthTokenExchangeResult> ExchangeCodeAsync(
        OAuthCodeExchangeRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        var clientId = _configuration["GoogleOAuth:ClientId"];
        var clientSecret = _configuration["GoogleOAuth:ClientSecret"];
        var redirectUri = _configuration["GoogleOAuth:RedirectUri"];

        if (string.IsNullOrWhiteSpace(clientId) ||
            string.IsNullOrWhiteSpace(clientSecret) ||
            string.IsNullOrWhiteSpace(redirectUri))
        {
            _logger.LogError("Google OAuth is not fully configured (GoogleOAuth:ClientId/ClientSecret/RedirectUri).");
            return Task.FromResult(OAuthTokenExchangeResult.Fail(OAuthErrorCodes.NotConfigured));
        }

        var fields = new Dictionary<string, string>
        {
            ["code"] = request.Code,
            ["client_id"] = clientId,
            ["client_secret"] = clientSecret,
            ["redirect_uri"] = redirectUri, // must equal the value used in the authorization request
            ["grant_type"] = "authorization_code",
        };

        if (!string.IsNullOrEmpty(request.CodeVerifier))
        {
            fields["code_verifier"] = request.CodeVerifier;
        }

        return PostTokenRequestAsync(fields, "token exchange", request.UserId, cancellationToken);
    }

    public Task<OAuthTokenExchangeResult> RefreshTokenAsync(
        OAuthTokenRefreshRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        var clientId = _configuration["GoogleOAuth:ClientId"];
        var clientSecret = _configuration["GoogleOAuth:ClientSecret"];

        if (string.IsNullOrWhiteSpace(clientId) || string.IsNullOrWhiteSpace(clientSecret))
        {
            _logger.LogError("Google OAuth is not fully configured (GoogleOAuth:ClientId/ClientSecret).");
            return Task.FromResult(OAuthTokenExchangeResult.Fail(OAuthErrorCodes.NotConfigured));
        }

        var fields = new Dictionary<string, string>
        {
            ["client_id"] = clientId,
            ["client_secret"] = clientSecret,
            ["refresh_token"] = request.RefreshToken,
            ["grant_type"] = "refresh_token",
        };

        return PostTokenRequestAsync(fields, "access token refresh", request.UserId, cancellationToken);
    }

    public async Task RevokeTokenAsync(
        OAuthTokenRevocationRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        if (string.IsNullOrEmpty(request.Token))
            return;

        try
        {
            using var content = new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["token"] = request.Token
            });

            using var response = await _httpClient.PostAsync(RevocationEndpoint, content, cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                _logger.LogWarning(
                    "Google token revocation returned HTTP {StatusCode} for user {UserId}; proceeding with local deletion.",
                    (int)response.StatusCode,
                    request.UserId);
            }
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            _logger.LogWarning(
                "Google token revocation request failed for user {UserId} ({ExceptionType}); proceeding with local deletion.",
                request.UserId,
                ex.GetType().Name);
        }
    }

    public string MapAuthorizationError(string? providerError) =>
        GoogleOAuthErrorCodes.FromGoogle(providerError);

    private async Task<OAuthTokenExchangeResult> PostTokenRequestAsync(
        Dictionary<string, string> formFields,
        string operationName,
        string userId,
        CancellationToken cancellationToken)
    {
        using var content = new FormUrlEncodedContent(formFields);

        try
        {
            using var response = await _httpClient.PostAsync(TokenEndpoint, content, cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                string? googleError = null;
                try
                {
                    googleError = (await response.Content.ReadFromJsonAsync<GoogleTokenErrorResponse>(cancellationToken))?.Error;
                }
                catch (Exception) { /* non-JSON body; ignore */ }

                var errorCode = MapAuthorizationError(googleError);
                _logger.LogWarning(
                    "Google {Operation} failed for user {UserId}: HTTP {StatusCode}, error {ErrorCode}.",
                    operationName,
                    userId,
                    (int)response.StatusCode,
                    errorCode);
                return OAuthTokenExchangeResult.Fail(errorCode);
            }

            var tokens = await response.Content.ReadFromJsonAsync<GoogleTokenResponse>(cancellationToken);
            if (tokens is null || string.IsNullOrEmpty(tokens.AccessToken))
            {
                _logger.LogWarning("Google {Operation} for user {UserId} returned no access token.", operationName, userId);
                return OAuthTokenExchangeResult.Fail(OAuthErrorCodes.AuthorizationFailed);
            }

            return OAuthTokenExchangeResult.Ok(new OAuthTokenSet(
                tokens.AccessToken,
                tokens.RefreshToken,
                tokens.ExpiresIn,
                tokens.Scope));
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException)
        {
            // Log only the exception type; messages could in theory echo request data.
            _logger.LogWarning(
                "Google {Operation} for user {UserId} failed: {ExceptionType}.",
                operationName,
                userId,
                ex.GetType().Name);
            return OAuthTokenExchangeResult.Fail(OAuthErrorCodes.AuthorizationFailed);
        }
    }
}
