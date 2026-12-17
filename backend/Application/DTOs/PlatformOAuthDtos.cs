using Dashboard.Domain.Enums;

namespace Dashboard.Application.DTOs;

/// <summary>
/// Platform-independent OAuth and connection workflow error codes.
/// Values intentionally match existing Google OAuth error codes for backward compatibility.
/// </summary>
public static class OAuthErrorCodes
{
    public const string AccessDenied = "access_denied";
    public const string InvalidRequest = "invalid_request";
    public const string InvalidClient = "invalid_client";
    public const string InvalidGrant = "invalid_grant";

    public const string AlreadyConnected = "already_connected";
    public const string NotConnected = "not_connected";
    public const string InvalidState = "invalid_state";
    public const string ScopeNotGranted = "scope_not_granted";
    public const string MissingRefreshToken = "missing_refresh_token";
    public const string NotConfigured = "not_configured";
    public const string AuthorizationFailed = "authorization_failed";
    public const string UnsupportedPlatform = "unsupported_platform";

    public const string ClientNotFound = "client_not_found";
    public const string UnauthorizedClient = "unauthorized_client";
    public const string AccountAlreadyLinked = "customer_already_linked";
    public const string AccountAssociationImmutable = "account_association_immutable";
    public const string UnsupportedCurrency = "unsupported_customer_currency";
}

/// <summary>Result of initiating an OAuth authorization flow for a platform.</summary>
public sealed record PlatformOAuthStartResult(
    string? AuthorizationUrl,
    string? State,
    bool HasToken = false,
    string? ErrorCode = null)
{
    public bool AlreadyConnected => HasToken || ErrorCode == OAuthErrorCodes.AlreadyConnected;

    public static PlatformOAuthStartResult AlreadyConnectedResult() =>
        new(null, null, HasToken: true, ErrorCode: OAuthErrorCodes.AlreadyConnected);

    public static PlatformOAuthStartResult Ok(string authorizationUrl, string state) =>
        new(authorizationUrl, state, HasToken: false, ErrorCode: null);
}

/// <summary>Raw callback parameters received from an OAuth provider plus optional browser-binding state.</summary>
public sealed record OAuthCallbackRequest(
    string? Code,
    string? State,
    string? Error,
    string? BrowserState);

/// <summary>Outcome of processing an OAuth callback. Contains no raw tokens or codes.</summary>
public sealed record OAuthCallbackResult(bool Success, string? ErrorCode)
{
    public static OAuthCallbackResult Ok() => new(true, null);
    public static OAuthCallbackResult Fail(string errorCode) => new(false, errorCode);
}

/// <summary>Internal-only decrypted OAuth credentials for backend platform API calls.</summary>
public sealed record PlatformOAuthCredentialsResult(
    bool Success,
    int? ConnectionId = null,
    string? AccessToken = null,
    string? RefreshToken = null,
    DateTimeOffset? AccessTokenExpiresAt = null,
    string? ErrorCode = null)
{
    public static PlatformOAuthCredentialsResult Ok(
        int connectionId,
        string accessToken,
        string? refreshToken,
        DateTimeOffset expiresAt) =>
        new(true, connectionId, accessToken, refreshToken, expiresAt, null);

    public static PlatformOAuthCredentialsResult Fail(string errorCode) =>
        new(false, null, null, null, null, errorCode);
}

/// <summary>Inputs passed to an adapter to build a provider authorization URL.</summary>
public sealed record OAuthAuthorizationUrlRequest(
    string State,
    string? CodeChallenge = null,
    string? CodeChallengeMethod = null);

/// <summary>Inputs passed to an adapter to exchange an authorization code for tokens.</summary>
public sealed record OAuthCodeExchangeRequest(
    string Code,
    string? CodeVerifier,
    string UserId);

/// <summary>Inputs passed to an adapter to refresh an access token.</summary>
public sealed record OAuthTokenRefreshRequest(
    string RefreshToken,
    string UserId);

/// <summary>Inputs passed to an adapter to revoke an OAuth token.</summary>
public sealed record OAuthTokenRevocationRequest(
    string Token,
    string UserId);

/// <summary>Normalized OAuth tokens returned by a platform adapter.</summary>
public sealed record OAuthTokenSet(
    string AccessToken,
    string? RefreshToken,
    int ExpiresInSeconds,
    string? Scope);

/// <summary>Outcome of a provider code exchange or token refresh request.</summary>
public sealed record OAuthTokenExchangeResult(
    bool Success,
    OAuthTokenSet? Tokens = null,
    string? ErrorCode = null)
{
    public static OAuthTokenExchangeResult Ok(OAuthTokenSet tokens) =>
        new(true, tokens, null);

    public static OAuthTokenExchangeResult Fail(string errorCode) =>
        new(false, null, errorCode);
}

/// <summary>Platform-independent request to associate a discovered ad account with a Dashboard Client.</summary>
public sealed record PlatformAccountAssociationRequest(
    PlatformType PlatformType,
    string UserId,
    int ClientId,
    string ExternalAccountId,
    string AccountName,
    string CurrencyCode,
    string? ManagerAccountId = null,
    string? TimeZone = null,
    string? ClientExternalId = null);

/// <summary>Outcome of associating an ad account with a Dashboard Client.</summary>
public sealed record PlatformAccountAssociationResult(
    bool Success,
    int? PlatformId = null,
    int? OAuthConnectionId = null,
    string? ErrorCode = null,
    string? Message = null)
{
    public static PlatformAccountAssociationResult Ok(int platformId, int oauthConnectionId, string message) =>
        new(true, platformId, oauthConnectionId, null, message);

    public static PlatformAccountAssociationResult Fail(string errorCode, string message) =>
        new(false, null, null, errorCode, message);
}

/// <summary>Outcome of disconnecting a Dashboard Client's platform account association.</summary>
public sealed record PlatformClientDisconnectResult(
    bool Success,
    int ClientId,
    string? ErrorCode = null,
    string? Message = null)
{
    public static PlatformClientDisconnectResult Ok(int clientId, string message) =>
        new(true, clientId, null, message);

    public static PlatformClientDisconnectResult Fail(int clientId, string errorCode, string message) =>
        new(false, clientId, errorCode, message);
}

/// <summary>Platform-independent outcome of discovering accessible ad accounts for a connected user.</summary>
public sealed class PlatformAccountDiscoveryResult
{
    public bool Success { get; init; }
    public bool Connected { get; init; }
    public string? ErrorCode { get; init; }
    public string? Message { get; init; }
    public IReadOnlyList<CanonicalDiscoveredAccount> Accounts { get; init; } = Array.Empty<CanonicalDiscoveredAccount>();
}

/// <summary>Platform-independent outcome of validating and associating a discovered ad account with a Dashboard Client.</summary>
public sealed class PlatformAccountSelectionResult
{
    public bool Success { get; init; }
    public string? ErrorCode { get; init; }
    public string Message { get; init; } = null!;
    public int? PlatformId { get; init; }
    public int ClientId { get; init; }
    public string? ClientName { get; init; }
    public string? ExternalId { get; init; }
    public string? ExternalAccountId { get; init; }
    public string? FormattedAccountId { get; init; }
    public string? AccountName { get; init; }
    public string? ManagerAccountId { get; init; }
    public string? Currency { get; init; }
    public string? TimeZone { get; init; }
    public string? Status { get; init; }
    public int? OAuthConnectionId { get; init; }
    public DateTimeOffset? LastSyncedAt { get; init; }
    public DateTimeOffset? LastBackfillAt { get; init; }

    public static PlatformAccountSelectionResult Fail(int clientId, string errorCode, string message) =>
        new() { Success = false, ClientId = clientId, ErrorCode = errorCode, Message = message };
}
