using System.ComponentModel.DataAnnotations;
using Dashboard.Domain.Enums;

namespace Dashboard.Application.DTOs;

/// <summary>
/// Platform-independent OAuth, account discovery, association, and synchronization error codes.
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

    // Account discovery & selection errors
    public const string DiscoveryFailed = "discovery_failed";
    public const string InvalidAccountId = "invalid_customer_id";
    public const string UnauthorizedAccount = "unauthorized_customer_account";
    public const string ManagerAccountNotAllowed = "manager_account_not_allowed";
    public const string ClientNotFound = "client_not_found";
    public const string UnauthorizedClient = "unauthorized_client";
    public const string AccountAlreadyLinked = "customer_already_linked";
    public const string AccountAssociationImmutable = "account_association_immutable";
    public const string UnsupportedCurrency = "unsupported_customer_currency";

    // Synchronization errors
    public const string PlatformNotFound = "platform_not_found";
    public const string PlatformNotConnected = "platform_not_connected";
    public const string SyncAlreadyInProgress = "sync_in_progress";
    public const string SyncFailed = "sync_failed";

    private static readonly Dictionary<string, string> UserMessages = new(StringComparer.Ordinal)
    {
        [AccessDenied] = "You denied access to your advertising account.",
        [InvalidRequest] = "The authorization request was invalid. Please try again.",
        [InvalidClient] = "Platform authentication configuration is invalid.",
        [InvalidGrant] = "Your platform authorization has expired. Please reconnect your account.",
        [AlreadyConnected] = "Your platform account is already connected.",
        [NotConnected] = "This platform isn't connected. Please connect your account first.",
        [InvalidState] = "Your sign-in session expired. Please try connecting again.",
        [ScopeNotGranted] = "Required platform permissions were not granted.",
        [MissingRefreshToken] = "The platform didn't provide a refresh token. Please reconnect your account.",
        [NotConfigured] = "This platform integration isn't configured correctly.",
        [AuthorizationFailed] = "Your platform authorization is invalid or expired. Please reconnect your account.",
        [UnsupportedPlatform] = "This advertising platform is not supported.",
        [DiscoveryFailed] = "Couldn't retrieve your advertising accounts. Please try again.",
        [InvalidAccountId] = "The advertising account ID is invalid.",
        [UnauthorizedAccount] = "You don't have access to this advertising account.",
        [ManagerAccountNotAllowed] = "Please select an advertising account, not a manager account.",
        [ClientNotFound] = "The selected client could not be found.",
        [UnauthorizedClient] = "You don't have permission to access this client.",
        [AccountAlreadyLinked] = "This advertising account is already connected to another client.",
        [AccountAssociationImmutable] = "This client is permanently associated with another advertising account.",
        [UnsupportedCurrency] = "This advertising account uses an unsupported currency.",
        [PlatformNotFound] = "Platform configuration was not found for this client.",
        [PlatformNotConnected] = "This platform isn't connected.",
        [SyncAlreadyInProgress] = "A synchronization is already running for this platform.",
        [SyncFailed] = "Platform synchronization failed. Please try again."
    };

    /// <summary>Returns a concise, platform-independent user message for an error code.</summary>
    public static string GetUserMessage(string? errorCode, string? fallback = null)
    {
        if (!string.IsNullOrWhiteSpace(errorCode) && UserMessages.TryGetValue(errorCode, out var message))
            return message;

        return string.IsNullOrWhiteSpace(fallback)
            ? "Something went wrong with the platform integration. Please try again."
            : fallback;
    }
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

/// <summary>Platform-independent details of a persisted association between a Dashboard Client and an ad account.</summary>
public sealed class PlatformAccountAssociationDto
{
    public int PlatformId { get; set; }
    public int ClientId { get; set; }
    public string ClientName { get; set; } = null!;
    public string PlatformType { get; set; } = null!;
    public string? ExternalId { get; set; }
    public string ExternalAccountId { get; set; } = null!;
    public string FormattedAccountId { get; set; } = null!;
    public string AccountName { get; set; } = null!;
    public string? ManagerAccountId { get; set; }
    public string Currency { get; set; } = null!;
    public string? TimeZone { get; set; }
    public string Status { get; set; } = null!;
    public int OAuthConnectionId { get; set; }
    public DateTimeOffset? LastSyncedAt { get; set; }
    public DateTimeOffset? LastBackfillAt { get; set; }
}

/// <summary>Platform-independent status of the authenticated user's OAuth connection and linked Client accounts.</summary>
public sealed class PlatformConnectionStatusDto
{
    public bool Connected { get; set; }
    public string PlatformType { get; set; } = null!;
    public DateTimeOffset? ConnectedAt { get; set; }
    public DateTimeOffset? UpdatedAt { get; set; }
    public List<PlatformAccountAssociationDto> LinkedAccounts { get; set; } = new();
}

/// <summary>Platform-independent request payload to associate a discovered ad account with a Dashboard Client.</summary>
public sealed class SelectPlatformAccountRequestDto
{
    [Required]
    public int ClientId { get; set; }

    [Required]
    public string AccountId { get; set; } = null!;
}

/// <summary>Platform-independent outcome of associating an ad account with a Dashboard Client.</summary>
public sealed class SelectPlatformAccountResultDto
{
    public bool Success { get; set; }
    public string? ErrorCode { get; set; }
    public string Message { get; set; } = null!;
    public PlatformAccountAssociationDto? Association { get; set; }

    public static SelectPlatformAccountResultDto Ok(
        PlatformAccountAssociationDto association,
        string message = "Advertising account associated with client successfully.") =>
        new() { Success = true, Message = message, Association = association };

    public static SelectPlatformAccountResultDto Fail(string errorCode, string message) =>
        new() { Success = false, ErrorCode = errorCode, Message = message };
}
