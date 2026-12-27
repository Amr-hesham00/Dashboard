using Dashboard.Domain.Enums;
using System.ComponentModel.DataAnnotations;
using System.Text.Json.Serialization;

namespace Dashboard.Application.DTOs;

/// <summary>
/// Result of starting authorization. If the user already has a valid connection, HasToken is true,
/// ErrorCode is "already_connected", and AuthorizationUrl/State are null to prevent reconnecting.
/// </summary>
public record GoogleOAuthStartResult(string? AuthorizationUrl, string? State, bool HasToken = false, string? ErrorCode = null)
{
    public bool AlreadyConnected => HasToken || ErrorCode == GoogleOAuthErrorCodes.AlreadyConnected;
    public bool hasToken => HasToken;
}

/// <summary>Raw values received on the OAuth callback plus the browser-binding cookie value.</summary>
public record GoogleOAuthCallbackRequest(string? Code, string? State, string? Error, string? BrowserState);

/// <summary>
/// Outcome of the callback. Contains no tokens or codes; ErrorCode is one of <see cref="GoogleOAuthErrorCodes"/>.
/// </summary>
public record GoogleOAuthCallbackResult(bool Success, string? ErrorCode)
{
    public static GoogleOAuthCallbackResult Ok() => new(true, null);
    public static GoogleOAuthCallbackResult Fail(string errorCode) => new(false, errorCode);
}

/// <summary>
/// Internal-only decrypted OAuth credentials for backend Google Ads API calls.
/// Never serialized to API responses or exposed to the frontend.
/// </summary>
public record GoogleOAuthValidCredentialsResult(
    bool Success,
    int? ConnectionId = null,
    string? AccessToken = null,
    string? RefreshToken = null,
    DateTimeOffset? AccessTokenExpiresAt = null,
    string? ErrorCode = null)
{
    public static GoogleOAuthValidCredentialsResult Ok(
        int connectionId,
        string accessToken,
        string refreshToken,
        DateTimeOffset expiresAt) =>
        new(true, connectionId, accessToken, refreshToken, expiresAt, null);

    public static GoogleOAuthValidCredentialsResult Fail(string errorCode) =>
        new(false, null, null, null, null, errorCode);
}

/// <summary>Successful response from https://oauth2.googleapis.com/token.</summary>
public class GoogleTokenResponse
{
    [JsonPropertyName("access_token")]
    public string? AccessToken { get; set; }

    [JsonPropertyName("refresh_token")]
    public string? RefreshToken { get; set; }

    [JsonPropertyName("expires_in")]
    public int ExpiresIn { get; set; }

    [JsonPropertyName("token_type")]
    public string? TokenType { get; set; }

    [JsonPropertyName("scope")]
    public string? Scope { get; set; }
}

/// <summary>Error response from the Google token endpoint.</summary>
public class GoogleTokenErrorResponse
{
    [JsonPropertyName("error")]
    public string? Error { get; set; }
}

/// <summary>Safe, fixed error codes passed back.</summary>
public static class GoogleOAuthErrorCodes
{
    // Google-defined errors (authorization redirect or token endpoint)
    public const string AccessDenied = OAuthErrorCodes.AccessDenied;
    public const string InvalidRequest = OAuthErrorCodes.InvalidRequest;
    public const string RedirectUriMismatch = "redirect_uri_mismatch";
    public const string InvalidClient = OAuthErrorCodes.InvalidClient;
    public const string InvalidGrant = OAuthErrorCodes.InvalidGrant;
    public const string AdminPolicyEnforced = "admin_policy_enforced";
    public const string OrgInternal = "org_internal";
    public const string DisallowedUserAgent = "disallowed_useragent";
    public const string DeletedClient = "deleted_client";

    // Application-defined errors
    public const string AlreadyConnected = OAuthErrorCodes.AlreadyConnected;
    public const string NotConnected = OAuthErrorCodes.NotConnected;
    public const string InvalidState = OAuthErrorCodes.InvalidState;
    public const string ScopeNotGranted = OAuthErrorCodes.ScopeNotGranted;
    public const string MissingRefreshToken = OAuthErrorCodes.MissingRefreshToken;
    public const string NotConfigured = OAuthErrorCodes.NotConfigured;
    public const string AuthorizationFailed = OAuthErrorCodes.AuthorizationFailed;

    // Account discovery & selection errors
    public const string DiscoveryFailed = OAuthErrorCodes.DiscoveryFailed;
    public const string InvalidCustomerId = OAuthErrorCodes.InvalidAccountId;
    public const string UnauthorizedCustomerAccount = OAuthErrorCodes.UnauthorizedAccount;
    public const string ManagerAccountNotAllowed = OAuthErrorCodes.ManagerAccountNotAllowed;
    public const string ClientNotFound = OAuthErrorCodes.ClientNotFound;
    public const string UnauthorizedClient = OAuthErrorCodes.UnauthorizedClient;
    public const string CustomerAlreadyLinked = OAuthErrorCodes.AccountAlreadyLinked;
    public const string AccountAssociationImmutable = OAuthErrorCodes.AccountAssociationImmutable;
    public const string UnsupportedCustomerCurrency = OAuthErrorCodes.UnsupportedCurrency;

    // Synchronization errors
    public const string PlatformNotFound = OAuthErrorCodes.PlatformNotFound;
    public const string PlatformNotConnected = OAuthErrorCodes.PlatformNotConnected;
    public const string SyncAlreadyInProgress = OAuthErrorCodes.SyncAlreadyInProgress;
    public const string SyncFailed = OAuthErrorCodes.SyncFailed;

    private static readonly HashSet<string> GoogleErrors = new(StringComparer.Ordinal)
    {
        AccessDenied, InvalidRequest, RedirectUriMismatch, InvalidClient, InvalidGrant,
        AdminPolicyEnforced, OrgInternal, DisallowedUserAgent, DeletedClient
    };

    private static readonly Dictionary<string, string> UserMessages = new(StringComparer.Ordinal)
    {
        // Google-defined errors
        [AccessDenied] = "You denied access to your Google account.",
        [InvalidRequest] = "The Google authorization request was invalid. Please try again.",
        [RedirectUriMismatch] = "Google authentication failed due to a redirect URL mismatch.",
        [InvalidClient] = "Google authentication configuration is invalid.",
        [InvalidGrant] = "Your Google authorization has expired. Please reconnect your account.",
        [AdminPolicyEnforced] = "Your organization doesn't allow this app to access Google Ads.",
        [OrgInternal] = "This app is only available to users within the configured organization.",
        [DisallowedUserAgent] = "This browser isn't supported for Google sign-in. Please use a standard browser.",
        [DeletedClient] = "The Google authentication app is no longer available.",

        // Application-defined OAuth errors
        [AlreadyConnected] = "Your Google account is already connected.",
        [NotConnected] = "Google Ads isn't connected. Please connect your Google account first.",
        [InvalidState] = "Your sign-in session expired. Please try connecting again.",
        [ScopeNotGranted] = "Required Google Ads permissions were not granted.",
        [MissingRefreshToken] = "Google didn't provide a refresh token. Please reconnect your account.",
        [NotConfigured] = "Google Ads integration isn't configured correctly.",
        [AuthorizationFailed] = "Your Google authorization is invalid or expired. Please reconnect your account.",

        // Account discovery & selection errors
        [DiscoveryFailed] = "Couldn't retrieve your Google Ads accounts. Please try again.",
        [InvalidCustomerId] = "The Google Ads account ID is invalid.",
        [UnauthorizedCustomerAccount] = "You don't have access to this Google Ads account.",
        [ManagerAccountNotAllowed] = "Please select a Google Ads customer account, not a manager account.",
        [ClientNotFound] = "The selected client could not be found.",
        [UnauthorizedClient] = "You don't have permission to access this client.",
        [CustomerAlreadyLinked] = "This Google Ads account is already connected to another client.",
        [AccountAssociationImmutable] = "This client is permanently associated with another Google Ads account.",
        [UnsupportedCustomerCurrency] = "This Google Ads account uses an unsupported currency.",

        // Synchronization errors
        [PlatformNotFound] = "Google Ads platform configuration was not found for this client.",
        [PlatformNotConnected] = "Google Ads isn't connected.",
        [SyncAlreadyInProgress] = "A Google Ads sync is already running.",
        [SyncFailed] = "Google Ads synchronization failed. Please try again."
    };

    /// <summary>Maps a provider error string to a known code; anything unrecognised becomes authorization_failed.</summary>
    public static string FromGoogle(string? error) =>
        error != null && GoogleErrors.Contains(error) ? error : AuthorizationFailed;

    /// <summary>Returns a concise, user-friendly message for an error code without exposing technical details.</summary>
    public static string GetUserMessage(string? errorCode, string? fallback = null)
    {
        if (!string.IsNullOrWhiteSpace(errorCode) && UserMessages.TryGetValue(errorCode, out var message))
            return message;

        return string.IsNullOrWhiteSpace(fallback)
            ? "Something went wrong with Google Ads. Please try again."
            : fallback;
    }
}

/// <summary>
/// Represents a discovered Google Ads customer account (either an Advertiser account or a Manager/MCC account).
/// </summary>
public class GoogleAdsCustomerAccountDto
{
    /// <summary>Normalized 10-digit Google Ads Customer ID (digits only, e.g. "1757564917").</summary>
    public string CustomerId { get; set; } = null!;

    /// <summary>Human-friendly formatted Customer ID (e.g. "175-756-4917").</summary>
    public string FormattedCustomerId { get; set; } = null!;

    /// <summary>Descriptive account name set in Google Ads.</summary>
    public string DescriptiveName { get; set; } = null!;

    /// <summary>True if this is a Google Ads Manager (MCC) account; false if it is an Advertiser account.</summary>
    public bool IsManager { get; set; }

    /// <summary>True only when the account is an Advertiser account that can be selected for a Dashboard Client.</summary>
    public bool CanSelect => !IsManager;

    /// <summary>ISO 4217 currency code of the account (e.g. "USD", "EGP", "EUR").</summary>
    public string? CurrencyCode { get; set; }

    /// <summary>
    /// If discovered underneath a Manager (MCC) account, the Manager Customer ID used as login-customer-id.
    /// Null if accessed directly as a standalone customer.
    /// </summary>
    public string? ManagerCustomerId { get; set; }

    /// <summary>Formatted parent Manager Customer ID (e.g. "111-222-3333") if accessed through an MCC.</summary>
    public string? FormattedManagerCustomerId { get; set; }

    /// <summary>Parent Manager (MCC) account descriptive name if accessed through an MCC.</summary>
    public string? ManagerAccountName { get; set; }

    /// <summary>Clear access type indicator: "Direct Access" or "Via MCC".</summary>
    public string? AccessType { get; set; }

    /// <summary>Access role of the authenticated user on the account ("Admin", "Standard", "Read-only", "Email-only", "Billing").</summary>
    public string? AccessRole { get; set; }

    /// <summary>Hierarchy depth relative to the root accessible account (0 for root, 1+ for child accounts).</summary>
    public long Level { get; set; }

    /// <summary>If already associated with a Dashboard Client, the Client ID.</summary>
    public int? AssociatedClientId { get; set; }

    /// <summary>If already associated with a Dashboard Client, the Client's company name.</summary>
    public string? AssociatedClientName { get; set; }
}

/// <summary>Result of discovering accessible Google Ads customer accounts for the authenticated user.</summary>
public class GoogleAdsDiscoveryResultDto
{
    public bool Success { get; set; }
    public bool Connected { get; set; }
    public string? ErrorCode { get; set; }
    public string? Message { get; set; }
    public List<GoogleAdsCustomerAccountDto> Accounts { get; set; } = new();
}

/// <summary>Request payload to associate a selected Google Ads advertiser account with a Dashboard Client.</summary>
public class SelectGoogleAdsAccountRequestDto
{
    [Required]
    public int ClientId { get; set; }

    [Required]
    public string CustomerId { get; set; } = null!;

    /// <summary>Optional login manager customer ID if accessed through an MCC.</summary>
    public string? ManagerCustomerId { get; set; }
}

/// <summary>Details of a persisted association between a Dashboard Client and a Google Ads Advertiser account.</summary>
public class GoogleAdsAccountAssociationDto
{
    public int PlatformId { get; set; }
    public int ClientId { get; set; }
    public string ClientName { get; set; } = null!;
    public string? ExternalId { get; set; }
    public string CustomerId { get; set; } = null!;
    public string FormattedCustomerId { get; set; } = null!;
    public string AccountName { get; set; } = null!;
    public string? LoginCustomerId { get; set; }
    public string Currency { get; set; } = null!;
    public string? TimeZone { get; set; }
    public string Status { get; set; } = null!;
    public int GoogleAdsConnectionId { get; set; }
    public DateTimeOffset? LastSyncedAt { get; set; }
    public DateTimeOffset? LastBackfillAt { get; set; }
}

/// <summary>Outcome of associating a Google Ads customer account with a Dashboard Client.</summary>
public class SelectGoogleAdsAccountResultDto
{
    public bool Success { get; set; }
    public string? ErrorCode { get; set; }
    public string Message { get; set; } = null!;
    public GoogleAdsAccountAssociationDto? Association { get; set; }

    public static SelectGoogleAdsAccountResultDto Ok(GoogleAdsAccountAssociationDto association, string message = "Google Ads account associated with client successfully.") =>
        new() { Success = true, Message = message, Association = association };

    public static SelectGoogleAdsAccountResultDto Fail(string errorCode, string message) =>
        new() { Success = false, ErrorCode = errorCode, Message = message };
}

/// <summary>Status of the authenticated user's Google Ads OAuth connection and linked Client accounts.</summary>
public class GoogleAdsConnectionStatusDto
{
    public bool Connected { get; set; }
    public DateTimeOffset? ConnectedAt { get; set; }
    public DateTimeOffset? UpdatedAt { get; set; }
    public List<GoogleAdsAccountAssociationDto> LinkedAccounts { get; set; } = new();
}

/// <summary>Outcome of disconnecting a single Dashboard Client's Google Ads account association (without revoking user OAuth).</summary>
public class DisconnectGoogleAdsClientResultDto
{
    public bool Success { get; set; }
    public string? ErrorCode { get; set; }
    public string Message { get; set; } = null!;
    public int ClientId { get; set; }

    public static DisconnectGoogleAdsClientResultDto Ok(int clientId, string message = "Google Ads account disconnected from client successfully.") =>
        new() { Success = true, ClientId = clientId, Message = message };

    public static DisconnectGoogleAdsClientResultDto Fail(int clientId, string errorCode, string message) =>
        new() { Success = false, ClientId = clientId, ErrorCode = errorCode, Message = message };
}

// ─── Google Ads Data Retrieval & Synchronization DTOs ─────────────────────────────

public class GoogleAdsAccountDetailsDto
{
    public string CustomerId { get; set; } = null!;
    public string DescriptiveName { get; set; } = null!;
    public string CurrencyCode { get; set; } = null!;
    public string? TimeZone { get; set; }
}

public class GoogleAdsCampaignRecordDto
{
    public string ExternalId { get; set; } = null!;
    public string Name { get; set; } = null!;
    public CampaignStatus Status { get; set; } = CampaignStatus.Active;
    public CampaignObjective Objective { get; set; } = CampaignObjective.Traffic;
    public string? ChannelType { get; set; }
    public bool IsPerformanceMax =>
        string.Equals(ChannelType, "PERFORMANCE_MAX", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(ChannelType, "PerformanceMax", StringComparison.OrdinalIgnoreCase);
    public DateTimeOffset? StartDate { get; set; }
    public DateTimeOffset? EndDate { get; set; }
}

public class GoogleAdsAssetGroupRecordDto
{
    public string ExternalId { get; set; } = null!;
    public string CampaignExternalId { get; set; } = null!;
    public string Name { get; set; } = null!;
    public AdSetStatus Status { get; set; } = AdSetStatus.Active;
}

public class GoogleAdsDailyAssetGroupMetricRecordDto
{
    public string AssetGroupExternalId { get; set; } = null!;
    public string? CampaignExternalId { get; set; }
    public DateOnly Date { get; set; }
    public long Impressions { get; set; }
    public long Clicks { get; set; }
    public long CostMicros { get; set; }
    public double Conversions { get; set; }
    public double ConversionsValue { get; set; }
}

public class GoogleAdsAdGroupRecordDto
{
    public string ExternalId { get; set; } = null!;
    public string CampaignExternalId { get; set; } = null!;
    public string Name { get; set; } = null!;
    public AdSetStatus Status { get; set; } = AdSetStatus.Active;
    public string AudienceType { get; set; } = "Search";
}

public class GoogleAdsAdRecordDto
{
    public string ExternalId { get; set; } = null!;
    public string AdGroupExternalId { get; set; } = null!;
    public string? CampaignExternalId { get; set; }
    public string Name { get; set; } = null!;
    public string Headline { get; set; } = null!;
    public string? Description { get; set; }
    public string? CTA { get; set; }
    public string? MediaUrl { get; set; }
    public MediaType? MediaType { get; set; } = Dashboard.Domain.Enums.MediaType.Image;
    public AdStatus Status { get; set; } = AdStatus.Active;
}

public class GoogleAdsDailyMetricRecordDto
{
    public string AdExternalId { get; set; } = null!;
    public string? AdGroupExternalId { get; set; }
    public string? CampaignExternalId { get; set; }
    public DateOnly Date { get; set; }
    public long Impressions { get; set; }
    public long Clicks { get; set; }
    public long CostMicros { get; set; }
    public double Conversions { get; set; }
    public double ConversionsValue { get; set; }
}

public class PlatformSyncResultDto
{
    public bool Success { get; set; }
    public int PlatformId { get; set; }
    public int ClientId { get; set; }
    public string PlatformType { get; set; } = Dashboard.Domain.Enums.PlatformType.GoogleAds.ToString();
    public string? ExternalId { get; set; }
    public string? CustomerId { get; set; }
    public string? Currency { get; set; }
    public string? TimeZone { get; set; }
    public bool IsInitialImport { get; set; }
    public bool IsReconnectionSync { get; set; }
    public bool BackfillExecuted { get; set; }
    public bool SkippedBecauseRunning { get; set; }
    public int CampaignsSynced { get; set; }
    public int AdSetsSynced { get; set; }
    public int AdsSynced { get; set; }
    public int AssetGroupsSynced { get; set; }
    public int DailyMetricsUpserted { get; set; }
    public DateOnly? SyncedFromDate { get; set; }
    public DateOnly? SyncedToDate { get; set; }
    public DateTimeOffset? LastSyncedAt { get; set; }
    public DateTimeOffset? LastBackfillAt { get; set; }
    public List<UnrecoveredDateGapDto> UnrecoveredGaps { get; set; } = new();
    public string? SyncStatus { get; set; }
    public string? ErrorCode { get; set; }
    public string Message { get; set; } = null!;

    public static PlatformSyncResultDto Fail(
        int platformId,
        int clientId,
        PlatformType platformType,
        string errorCode,
        string message,
        bool skippedBecauseRunning = false,
        string? syncStatus = null) =>
        new()
        {
            Success = false,
            PlatformId = platformId,
            ClientId = clientId,
            PlatformType = platformType.ToString(),
            ErrorCode = errorCode,
            Message = message,
            SkippedBecauseRunning = skippedBecauseRunning,
            SyncStatus = syncStatus
        };
}
