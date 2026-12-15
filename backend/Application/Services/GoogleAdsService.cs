using Dashboard.Application.DTOs;
using Dashboard.Application.Interfaces;
using Dashboard.Application.Interfaces.Services;
using Dashboard.Domain.Entities;
using Dashboard.Domain.Enums;
using Google.Ads.Gax.Config;
using Google.Ads.GoogleAds.Config;
using Google.Ads.GoogleAds.Lib;
using Google.Ads.GoogleAds.V26.Enums;
using Google.Ads.GoogleAds.V26.Errors;
using Grpc.Core;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using System.Globalization;

namespace Dashboard.Application.Services;

/// <summary>
/// Implements Google Ads customer account discovery, Client association, and read-only
/// GAQL data retrieval, persistence, incremental synchronization, and weekly backfill.
/// </summary>
public class GoogleAdsService : IGoogleAdsService
{
    public const int InitialImportMonths = 6;
    public const int AutoRecoveryLimitDays = 90;
    public const int BackfillWindowDays = 30;
    public const int BackfillIntervalDays = 7;
    public const int MaxDateChunkDays = 7;
    public static readonly TimeSpan SyncLockDuration = TimeSpan.FromMinutes(5);

    private static readonly PlatformSyncPolicy SyncPolicy = new()
    {
        InitialImportMonths = InitialImportMonths,
        AutoRecoveryLimitDays = AutoRecoveryLimitDays,
        BackfillWindowDays = BackfillWindowDays,
        BackfillIntervalDays = BackfillIntervalDays,
        MaxDateChunkDays = MaxDateChunkDays,
        SyncLockDuration = SyncLockDuration
    };

    private const string DirectAndMccAdvertiserQuery = @"
        SELECT
            customer_client.id,
            customer_client.descriptive_name,
            customer_client.manager,
            customer_client.level,
            customer_client.currency_code,
            customer_client.status
        FROM customer_client
        WHERE customer_client.level <= 1
          AND customer_client.manager = FALSE
          AND customer_client.status = 'ENABLED'
          AND customer_client.hidden = FALSE";

    private const string AccountDetailsQuery = @"
        SELECT
            customer.id,
            customer.descriptive_name,
            customer.currency_code,
            customer.time_zone
        FROM customer
        LIMIT 1";

    private const string CampaignsQuery = @"
        SELECT
            campaign.id,
            campaign.name,
            campaign.status,
            campaign.advertising_channel_type,
            campaign.start_date_time,
            campaign.end_date_time
        FROM campaign";

    private const string AdGroupsQuery = @"
        SELECT
            ad_group.id,
            ad_group.name,
            ad_group.status,
            ad_group.type,
            campaign.id
        FROM ad_group";

    private const string AdsQuery = @"
        SELECT
            ad_group_ad.ad.id,
            ad_group_ad.ad.name,
            ad_group_ad.ad.type,
            ad_group_ad.ad.final_urls,
            ad_group_ad.ad.responsive_search_ad.headlines,
            ad_group_ad.ad.responsive_search_ad.descriptions,
            ad_group_ad.ad.expanded_text_ad.headline_part1,
            ad_group_ad.ad.expanded_text_ad.description,
            ad_group_ad.status,
            ad_group_ad.policy_summary.approval_status,
            ad_group.id,
            campaign.id
        FROM ad_group_ad";

    private const string AssetGroupsQuery = @"
        SELECT
            asset_group.id,
            asset_group.name,
            asset_group.status,
            campaign.id
        FROM asset_group";

    private readonly IGoogleOAuthService _googleOAuthService;
    private readonly IUnitOfWork _unitOfWork;
    private readonly IConfiguration _configuration;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<GoogleAdsService> _logger;
    private readonly PlatformSyncPersister _persister;

    public GoogleAdsService(
        IGoogleOAuthService googleOAuthService,
        IUnitOfWork unitOfWork,
        IConfiguration configuration,
        TimeProvider timeProvider,
        ILogger<GoogleAdsService> logger,
        PlatformSyncPersister? persister = null)
    {
        _googleOAuthService = googleOAuthService;
        _unitOfWork = unitOfWork;
        _configuration = configuration;
        _timeProvider = timeProvider;
        _logger = logger;
        _persister = persister ?? new PlatformSyncPersister(unitOfWork);
    }

    public async Task<GoogleAdsConnectionStatusDto> GetConnectionStatusAsync(
        string userId,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(userId))
            throw new ArgumentException("A Dashboard user ID is required.", nameof(userId));

        var connection = await _unitOfWork.OAuthConnection.GetByUserIdAsync(userId, PlatformType.GoogleAds);
        if (connection is null || string.IsNullOrEmpty(connection.RefreshTokenEncrypted))
        {
            return new GoogleAdsConnectionStatusDto { Connected = false };
        }

        var linkedPlatforms = await _unitOfWork.Platform.GetByOAuthConnectionIdAsync(connection.Id);
        var linkedDtos = linkedPlatforms
            .Where(p => p.PlatformType == PlatformType.GoogleAds &&
                        p.Status == PlatformStatus.Connected &&
                        !string.IsNullOrEmpty(p.ExternalAccountId))
            .Select(p =>
            {
                var formattedCustomerId = FormatCustomerId(p.ExternalAccountId!);
                return new GoogleAdsAccountAssociationDto
                {
                    PlatformId = p.Id,
                    ClientId = p.ClientId,
                    ClientName = p.Client?.CompanyName ?? $"Client #{p.ClientId}",
                    ExternalId = p.Client?.ExternalId ?? formattedCustomerId,
                    CustomerId = p.ExternalAccountId!,
                    FormattedCustomerId = formattedCustomerId,
                    AccountName = !string.IsNullOrWhiteSpace(p.AccountName)
                        ? p.AccountName!
                        : $"Google Ads Account ({formattedCustomerId})",
                    LoginCustomerId = p.ManagerAccountId,
                    Currency = p.Currency.ToString(),
                    TimeZone = p.TimeZone,
                    Status = p.Status.ToString(),
                    GoogleAdsConnectionId = p.OAuthConnectionId ?? connection.Id,
                    LastSyncedAt = p.LastSyncedAt,
                    LastBackfillAt = p.LastBackfillAt
                };
            })
            .ToList();

        return new GoogleAdsConnectionStatusDto
        {
            Connected = true,
            ConnectedAt = connection.CreatedAt,
            UpdatedAt = connection.UpdatedAt,
            LinkedAccounts = linkedDtos
        };
    }

    public async Task<GoogleAdsDiscoveryResultDto> DiscoverAccessibleAccountsAsync(
        string userId,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(userId))
            throw new ArgumentException("A Dashboard user ID is required.", nameof(userId));

        // 1. Resolve active OAuth credentials
        var credentials = await _googleOAuthService.GetValidCredentialsAsync(userId, cancellationToken);
        if (!credentials.Success || string.IsNullOrEmpty(credentials.RefreshToken))
        {
            var errCode = credentials.ErrorCode ?? GoogleOAuthErrorCodes.NotConnected;
            _logger.LogWarning(
                "Google Ads account discovery failed for user {UserId} due to credential error {ErrorCode}.",
                userId, errCode);
            return new GoogleAdsDiscoveryResultDto
            {
                Success = false,
                Connected = errCode != GoogleOAuthErrorCodes.NotConnected,
                ErrorCode = errCode,
                Message = GoogleOAuthErrorCodes.GetUserMessage(errCode)
            };
        }

        // 2. Discover accessible customer resource names
        IReadOnlyList<string> accessibleResourceNames;
        try
        {
            accessibleResourceNames = await ListAccessibleCustomerResourceNamesAsync(
                credentials.RefreshToken,
                credentials.AccessToken,
                cancellationToken);
        }
        catch (Exception ex) when (ex is GoogleAdsException or RpcException or InvalidOperationException)
        {
            _logger.LogWarning(ex, "Failed to list accessible Google Ads customers for user {UserId}.", userId);
            return new GoogleAdsDiscoveryResultDto
            {
                Success = false,
                Connected = true,
                ErrorCode = GoogleOAuthErrorCodes.DiscoveryFailed,
                Message = GoogleOAuthErrorCodes.GetUserMessage(GoogleOAuthErrorCodes.DiscoveryFailed)
            };
        }

        var discoveredByCustomerId = new Dictionary<string, GoogleAdsCustomerAccountDto>(StringComparer.Ordinal);
        var accessibleCustomerIds = accessibleResourceNames
            .Select(NormalizeCustomerId)
            .Where(id => !string.IsNullOrEmpty(id))
            .Select(id => id!)
            .Distinct(StringComparer.Ordinal)
            .ToList();

        // 3. Query direct advertiser accounts (level <= 1, manager = false)
        foreach (var accessibleCustomerId in accessibleCustomerIds)
        {
            IReadOnlyList<GoogleAdsCustomerAccountDto> directAccounts;
            try
            {
                directAccounts = await QueryDirectAdvertiserAccountsAsync(
                    credentials.RefreshToken,
                    credentials.AccessToken,
                    accessibleCustomerId,
                    cancellationToken);
            }
            catch (Exception ex) when (ex is GoogleAdsException or RpcException)
            {
                _logger.LogWarning(
                    "Could not query customer_client for accessible customer {CustomerId} for user {UserId}: {ExceptionType}.",
                    accessibleCustomerId, userId, ex.GetType().Name);
                continue;
            }

            foreach (var account in directAccounts)
            {
                if (account.IsManager || account.Level > 1)
                    continue;

                AddOrUpdateDiscoveredAccount(discoveredByCustomerId, account);
            }
        }

        // 4. Cross-reference with existing linked Platforms for current client associations
        if (credentials.ConnectionId.HasValue)
        {
            var linkedPlatforms = await _unitOfWork.Platform.GetByOAuthConnectionIdAsync(credentials.ConnectionId.Value);
            foreach (var platform in linkedPlatforms)
            {
                if (platform.PlatformType == PlatformType.GoogleAds &&
                    platform.Status == PlatformStatus.Connected &&
                    !string.IsNullOrEmpty(platform.ExternalAccountId) &&
                    discoveredByCustomerId.TryGetValue(platform.ExternalAccountId, out var dto))
                {
                    dto.AssociatedClientId = platform.ClientId;
                    dto.AssociatedClientName = platform.Client?.CompanyName;
                }
            }
        }

        // 5. Order alphabetically by account name
        var accounts = discoveredByCustomerId.Values
            .OrderBy(a => a.DescriptiveName, StringComparer.OrdinalIgnoreCase)
            .ThenBy(a => a.CustomerId, StringComparer.Ordinal)
            .ToList();

        _logger.LogInformation(
            "Discovered {AdvertiserCount} selectable Google Ads advertiser accounts for user {UserId}.",
            accounts.Count,
            userId);

        return new GoogleAdsDiscoveryResultDto
        {
            Success = true,
            Connected = true,
            Accounts = accounts
        };
    }

    public async Task<SelectGoogleAdsAccountResultDto> AssociateAccountWithClientAsync(
        string userId,
        SelectGoogleAdsAccountRequestDto request,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(userId))
            throw new ArgumentException("A Dashboard user ID is required.", nameof(userId));

        if (request is null)
            throw new ArgumentNullException(nameof(request));

        // 1. Validate Customer ID
        var normalizedCustomerId = NormalizeCustomerId(request.CustomerId);
        if (string.IsNullOrEmpty(normalizedCustomerId))
        {
            return SelectGoogleAdsAccountResultDto.Fail(
                GoogleOAuthErrorCodes.InvalidCustomerId,
                GoogleOAuthErrorCodes.GetUserMessage(GoogleOAuthErrorCodes.InvalidCustomerId));
        }

        // 2. Validate client ownership / authorization
        var client = await _unitOfWork.Client.GetById(request.ClientId);
        if (client is null)
        {
            return SelectGoogleAdsAccountResultDto.Fail(
                GoogleOAuthErrorCodes.ClientNotFound,
                GoogleOAuthErrorCodes.GetUserMessage(GoogleOAuthErrorCodes.ClientNotFound));
        }

        if (!string.Equals(client.ManagerId, userId, StringComparison.Ordinal))
        {
            _logger.LogWarning(
                "User {UserId} attempted to associate a Google Ads account with unauthorized Client {ClientId} (owned by {ManagerId}).",
                userId, client.Id, client.ManagerId);
            return SelectGoogleAdsAccountResultDto.Fail(
                GoogleOAuthErrorCodes.UnauthorizedClient,
                GoogleOAuthErrorCodes.GetUserMessage(GoogleOAuthErrorCodes.UnauthorizedClient));
        }

        // 3. Enforce permanent one-to-one association between Client and its original Google Ads account
        var existingClientPlatform = await _unitOfWork.Platform.GetByClientAndTypeAsync(client.Id, PlatformType.GoogleAds);
        var originalCustomerId = NormalizeCustomerId(existingClientPlatform?.ExternalAccountId);
        if (!string.IsNullOrEmpty(originalCustomerId) &&
            !string.Equals(originalCustomerId, normalizedCustomerId, StringComparison.Ordinal))
        {
            _logger.LogWarning(
                "User {UserId} attempted to change Client {ClientId} Google Ads association from {OriginalCustomerId} to {RequestedCustomerId}.",
                userId, client.Id, originalCustomerId, normalizedCustomerId);

            return SelectGoogleAdsAccountResultDto.Fail(
                GoogleOAuthErrorCodes.AccountAssociationImmutable,
                GoogleOAuthErrorCodes.GetUserMessage(GoogleOAuthErrorCodes.AccountAssociationImmutable));
        }

        // 4. Ensure user has an active Google Ads connection
        var connection = await _unitOfWork.OAuthConnection.GetByUserIdAsync(userId, PlatformType.GoogleAds);
        if (connection is null || string.IsNullOrEmpty(connection.RefreshTokenEncrypted))
        {
            return SelectGoogleAdsAccountResultDto.Fail(
                GoogleOAuthErrorCodes.NotConnected,
                GoogleOAuthErrorCodes.GetUserMessage(GoogleOAuthErrorCodes.NotConnected));
        }

        // 4. Validate account accessibility via discovery
        var discovery = await DiscoverAccessibleAccountsAsync(userId, cancellationToken);
        if (!discovery.Success)
        {
            var errCode = discovery.ErrorCode ?? GoogleOAuthErrorCodes.DiscoveryFailed;
            return SelectGoogleAdsAccountResultDto.Fail(
                errCode,
                discovery.Message ?? GoogleOAuthErrorCodes.GetUserMessage(errCode));
        }

        var matchedAccount = discovery.Accounts
            .FirstOrDefault(a => string.Equals(a.CustomerId, normalizedCustomerId, StringComparison.Ordinal));

        if (matchedAccount is null)
        {
            _logger.LogWarning(
                "User {UserId} attempted to associate inaccessible Google Ads Customer ID {CustomerId} with Client {ClientId}.",
                userId, normalizedCustomerId, client.Id);
            return SelectGoogleAdsAccountResultDto.Fail(
                GoogleOAuthErrorCodes.UnauthorizedCustomerAccount,
                GoogleOAuthErrorCodes.GetUserMessage(GoogleOAuthErrorCodes.UnauthorizedCustomerAccount));
        }

        // 5. Prevent linking the same account to multiple clients
        var existingByAccountId = await _unitOfWork.Platform.GetByExternalAccountIdAsync(
            PlatformType.GoogleAds,
            normalizedCustomerId);

        if (existingByAccountId is not null && existingByAccountId.ClientId != client.Id)
        {
            _logger.LogWarning(
                "User {UserId} attempted to link Google Ads Customer ID {CustomerId} to Client {ClientId}, but it is already linked to Client {OtherClientId}.",
                userId, normalizedCustomerId, client.Id, existingByAccountId.ClientId);
            return SelectGoogleAdsAccountResultDto.Fail(
                GoogleOAuthErrorCodes.CustomerAlreadyLinked,
                GoogleOAuthErrorCodes.GetUserMessage(GoogleOAuthErrorCodes.CustomerAlreadyLinked));
        }

        // 6. Validate currency is supported by our system
        if (!Enum.TryParse<Currency>(matchedAccount.CurrencyCode, ignoreCase: true, out var currency))
        {
            _logger.LogWarning(
                "Cannot connect Google Ads account '{CustomerId}' with client '{CompanyName}' due to unsupported currency '{CurrencyCode}'.",
                matchedAccount.CustomerId,
                client.CompanyName,
                matchedAccount.CurrencyCode);

            return SelectGoogleAdsAccountResultDto.Fail(
                GoogleOAuthErrorCodes.UnsupportedCustomerCurrency,
                GoogleOAuthErrorCodes.GetUserMessage(GoogleOAuthErrorCodes.UnsupportedCustomerCurrency));
        }

        // 7. Persist association on the Client's Platform record (preserving LastSyncedAt & LastBackfillAt on reconnection)
        var platform = existingClientPlatform;
        if (platform is null)
        {
            platform = new Platform
            {
                ClientId = client.Id,
                PlatformType = PlatformType.GoogleAds,
                CreatedAt = _timeProvider.GetUtcNow()
            };
            await _unitOfWork.Platform.Create(platform);
        }
        else
        {
            _unitOfWork.Platform.Update(platform);
        }

        platform.Status = PlatformStatus.Connected;
        platform.Currency = currency;
        platform.ExternalAccountId = matchedAccount.CustomerId;
        platform.AccountName = matchedAccount.DescriptiveName;
        platform.ManagerAccountId = matchedAccount.ManagerCustomerId;
        platform.OAuthConnectionId = connection.Id;

        // Fetch and retain Google Ads Account ID as Client.ExternalId
        var clientExternalId = !string.IsNullOrWhiteSpace(matchedAccount.FormattedCustomerId)
            ? matchedAccount.FormattedCustomerId
            : FormatCustomerId(matchedAccount.CustomerId);

        if (platform.Client != null)
        {
            platform.Client.ExternalId = clientExternalId;
        }
        else
        {
            client.ExternalId = clientExternalId;
            _unitOfWork.Client.Update(client);
        }
        client.ExternalId = clientExternalId;

        await _unitOfWork.Complete();

        _logger.LogInformation(
            "Associated Google Ads advertiser account {CustomerId} (login manager: {LoginCustomerId}) with Client {ClientId} for user {UserId}.",
            matchedAccount.CustomerId,
            matchedAccount.ManagerCustomerId ?? "direct",
            client.Id,
            userId);

        var associationDto = new GoogleAdsAccountAssociationDto
        {
            PlatformId = platform.Id,
            ClientId = client.Id,
            ClientName = client.CompanyName,
            ExternalId = client.ExternalId,
            CustomerId = matchedAccount.CustomerId,
            FormattedCustomerId = matchedAccount.FormattedCustomerId,
            AccountName = matchedAccount.DescriptiveName,
            LoginCustomerId = matchedAccount.ManagerCustomerId,
            Currency = platform.Currency.ToString(),
            TimeZone = platform.TimeZone,
            Status = platform.Status.ToString(),
            GoogleAdsConnectionId = connection.Id,
            LastSyncedAt = platform.LastSyncedAt,
            LastBackfillAt = platform.LastBackfillAt
        };

        return SelectGoogleAdsAccountResultDto.Ok(associationDto);
    }

    public async Task<DisconnectGoogleAdsClientResultDto> DisconnectClientAccountAsync(
        string userId,
        int clientId,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(userId))
            throw new ArgumentException("A Dashboard user ID is required.", nameof(userId));

        var client = await _unitOfWork.Client.GetById(clientId);
        if (client is null)
        {
            return DisconnectGoogleAdsClientResultDto.Fail(
                clientId,
                GoogleOAuthErrorCodes.ClientNotFound,
                GoogleOAuthErrorCodes.GetUserMessage(GoogleOAuthErrorCodes.ClientNotFound));
        }

        if (!string.Equals(client.ManagerId, userId, StringComparison.Ordinal))
        {
            _logger.LogWarning(
                "User {UserId} attempted to disconnect Google Ads account from unauthorized Client {ClientId} (owned by {ManagerId}).",
                userId, client.Id, client.ManagerId);
            return DisconnectGoogleAdsClientResultDto.Fail(
                clientId,
                GoogleOAuthErrorCodes.UnauthorizedClient,
                GoogleOAuthErrorCodes.GetUserMessage(GoogleOAuthErrorCodes.UnauthorizedClient));
        }

        var platform = await _unitOfWork.Platform.GetByClientAndTypeAsync(client.Id, PlatformType.GoogleAds);
        if (platform is not null)
        {
            // Preserve ExternalAccountId, AccountName, ManagerAccountId, LastSyncedAt, LastBackfillAt,
            // chunk progress, and all synchronized database records so the 1-to-1 association survives disconnection and resumes cleanly
            platform.Status = PlatformStatus.NotConnected;
            platform.OAuthConnectionId = null;
            _unitOfWork.Platform.Update(platform);
            await _unitOfWork.Complete();
        }

        _logger.LogInformation(
            "Disconnected Google Ads account association for Client {ClientId} by user {UserId} (user OAuth connection and sync history preserved).",
            client.Id,
            userId);

        return DisconnectGoogleAdsClientResultDto.Ok(
            client.Id,
            $"Google Ads account disconnected from '{client.CompanyName}'.");
    }

    // ─── Simplified Google Ads Synchronization Implementation ───────────────────────

    public Task<PlatformSyncResultDto> SynchronizePlatformAsync(
        int platformId,
        CancellationToken cancellationToken = default)
    {
        return SynchronizePlatformAsync(0, platformId, cancellationToken);
    }

    /// <summary>
    /// Synchronizes one specified Google Ads platform belonging to one specified Dashboard client.
    /// Flow:
    /// 1. Receive Dashboard Client ID and Google Ads Platform ID.
    /// 2. Verify platform belongs to client and is a connected Google Ads account.
    /// 3. Retrieve valid OAuth credentials and Customer ID.
    /// 4. Retrieve missing Google Ads metadata (Account, Campaigns, Ad Groups, Ads).
    /// 5. Calculate date range (normal incremental sync + weekly 30-day backfill when due).
    /// 6. Retrieve daily performance metrics in 30-day chunks.
    /// 7. Persist or update the retrieved hierarchy and metrics in the database.
    /// 8. Update sync timestamps and return result.
    /// </summary>
    public async Task<PlatformSyncResultDto> SynchronizePlatformAsync(
        int clientId,
        int platformId,
        CancellationToken cancellationToken = default)
    {
        // 1. Verify platform exists, belongs to the specified client, and is Google Ads
        var platform = await _unitOfWork.Platform.GetByIdWithDetailsAsync(platformId)
                       ?? await _unitOfWork.Platform.GetById(platformId);

        if (platform is null)
        {
            return PlatformSyncResultDto.Fail(
                platformId,
                clientId,
                PlatformType.GoogleAds,
                GoogleOAuthErrorCodes.PlatformNotFound,
                GoogleOAuthErrorCodes.GetUserMessage(GoogleOAuthErrorCodes.PlatformNotFound));
        }

        if (clientId > 0 && platform.ClientId != clientId)
        {
            _logger.LogWarning(
                "Platform {PlatformId} does not belong to Client {ClientId} (belongs to Client {OwnerClientId}).",
                platformId, clientId, platform.ClientId);
            return PlatformSyncResultDto.Fail(
                platformId,
                clientId,
                PlatformType.GoogleAds,
                GoogleOAuthErrorCodes.UnauthorizedClient,
                GoogleOAuthErrorCodes.GetUserMessage(GoogleOAuthErrorCodes.UnauthorizedClient));
        }

        if (platform.PlatformType != PlatformType.GoogleAds)
        {
            return PlatformSyncResultDto.Fail(
                platform.Id,
                platform.ClientId,
                platform.PlatformType,
                GoogleOAuthErrorCodes.PlatformNotConnected,
                GoogleOAuthErrorCodes.GetUserMessage(GoogleOAuthErrorCodes.PlatformNotConnected));
        }

        if (platform.Status != PlatformStatus.Connected)
        {
            return PlatformSyncResultDto.Fail(
                platform.Id,
                platform.ClientId,
                platform.PlatformType,
                GoogleOAuthErrorCodes.PlatformNotConnected,
                GoogleOAuthErrorCodes.GetUserMessage(GoogleOAuthErrorCodes.PlatformNotConnected));
        }

        var customerId = NormalizeCustomerId(platform.ExternalAccountId);
        if (string.IsNullOrEmpty(customerId))
        {
            return await MarkPlatformSyncFailedAsync(
                platform,
                GoogleOAuthErrorCodes.InvalidCustomerId,
                GoogleOAuthErrorCodes.GetUserMessage(GoogleOAuthErrorCodes.InvalidCustomerId));
        }

        // 2. Atomic cross-instance concurrency protection via LastSyncStatus + lease expiration + ownership token
        var lockNow = _timeProvider.GetUtcNow();
        var lockExpiresAt = lockNow + SyncPolicy.SyncLockDuration;
        var acquiredToken = await _unitOfWork.Platform.TryAcquireSyncLockAsync(
            platform.Id,
            lockNow,
            lockExpiresAt,
            cancellationToken);
        if (!acquiredToken.HasValue)
        {
            return PlatformSyncResultDto.Fail(
                platform.Id,
                platform.ClientId,
                platform.PlatformType,
                GoogleOAuthErrorCodes.SyncAlreadyInProgress,
                GoogleOAuthErrorCodes.GetUserMessage(GoogleOAuthErrorCodes.SyncAlreadyInProgress),
                skippedBecauseRunning: true);
        }

        var lockToken = acquiredToken.Value;

        // Keep tracked entity aligned with the entity in the DB
        platform.LastSyncStatus = SyncStatus.InProgress;
        platform.SyncLockExpiresAt = lockExpiresAt;
        platform.SyncLockToken = lockToken;

        bool hasPersistedChunks = false;

        try
        {
            // 3. Resolve OAuth user & valid access/refresh tokens
            var userId = platform.OAuthConnection?.UserId;
            if (string.IsNullOrWhiteSpace(userId) && platform.OAuthConnectionId.HasValue)
            {
                var conn = await _unitOfWork.OAuthConnection.GetById(platform.OAuthConnectionId.Value);
                userId = conn?.UserId;
            }

            if (string.IsNullOrWhiteSpace(userId))
            {
                return await MarkPlatformSyncFailedAsync(
                    platform,
                    GoogleOAuthErrorCodes.NotConnected,
                    GoogleOAuthErrorCodes.GetUserMessage(GoogleOAuthErrorCodes.NotConnected),
                    lockToken: lockToken);
            }

            var credentials = await _googleOAuthService.GetValidCredentialsAsync(userId, cancellationToken);
            if (!credentials.Success || string.IsNullOrEmpty(credentials.RefreshToken))
            {
                var errCode = credentials.ErrorCode ?? GoogleOAuthErrorCodes.AuthorizationFailed;
                _logger.LogWarning(
                    "Google Ads sync failed for Platform {PlatformId} (Client {ClientId}) due to credential error {ErrorCode}.",
                    platform.Id, platform.ClientId, errCode);
                return await MarkPlatformSyncFailedAsync(
                    platform,
                    errCode,
                    GoogleOAuthErrorCodes.GetUserMessage(errCode),
                    lockToken: lockToken);
            }

            var loginCustomerId = NormalizeCustomerId(platform.ManagerAccountId);

            // 4. Retrieve Account Information, Campaigns, Ad Groups, and Ads "|metadata" (with transient retry)
            GoogleAdsAccountDetailsDto? accountDetails;
            IReadOnlyList<GoogleAdsCampaignRecordDto> campaignRecords;
            IReadOnlyList<GoogleAdsAdGroupRecordDto> adGroupRecords;
            IReadOnlyList<GoogleAdsAdRecordDto> adRecords;
            IReadOnlyList<GoogleAdsAssetGroupRecordDto> assetGroupRecords = Array.Empty<GoogleAdsAssetGroupRecordDto>();

            try
            {
                accountDetails = await ExecuteWithRetryAsync(
                    ct => QueryAccountDetailsAsync(credentials.RefreshToken, credentials.AccessToken, customerId, loginCustomerId, ct),
                    customerId,
                    "QueryAccountDetails",
                    cancellationToken);

                campaignRecords = await ExecuteWithRetryAsync(
                    ct => QueryCampaignsAsync(credentials.RefreshToken, credentials.AccessToken, customerId, loginCustomerId, ct),
                    customerId,
                    "QueryCampaigns",
                    cancellationToken) ?? Array.Empty<GoogleAdsCampaignRecordDto>();

                adGroupRecords = await ExecuteWithRetryAsync(
                    ct => QueryAdGroupsAsync(credentials.RefreshToken, credentials.AccessToken, customerId, loginCustomerId, ct),
                    customerId,
                    "QueryAdGroups",
                    cancellationToken) ?? Array.Empty<GoogleAdsAdGroupRecordDto>();

                adRecords = await ExecuteWithRetryAsync(
                    ct => QueryAdsAsync(credentials.RefreshToken, credentials.AccessToken, customerId, loginCustomerId, ct),
                    customerId,
                    "QueryAds",
                    cancellationToken) ?? Array.Empty<GoogleAdsAdRecordDto>();

                bool hasPMax = campaignRecords.Any(c => c.IsPerformanceMax);
                if (hasPMax)
                {
                    assetGroupRecords = await ExecuteWithRetryAsync(
                        ct => QueryAssetGroupsAsync(credentials.RefreshToken, credentials.AccessToken, customerId, loginCustomerId, ct),
                        customerId,
                        "QueryAssetGroups",
                        cancellationToken) ?? Array.Empty<GoogleAdsAssetGroupRecordDto>();
                }
            }
            catch (Exception ex) when (ex is GoogleAdsException or RpcException or InvalidOperationException or HttpRequestException)
            {
                var errorCode = ClassifyGoogleAdsException(ex);
                _logger.LogWarning(
                    ex,
                    "Failed to retrieve Google Ads account metadata for Platform {PlatformId} (Client {ClientId}, CustomerId {CustomerId}, ErrorCode {ErrorCode}).",
                    platform.Id, platform.ClientId, customerId, errorCode);
                return await MarkPlatformSyncFailedAsync(
                    platform,
                    errorCode,
                    GoogleOAuthErrorCodes.GetUserMessage(errorCode),
                    lockToken: lockToken);
            }

            // 5. Calculate date range using the Google Ads account's timezone, consistent inclusive boundaries,
            //    and the 90-day automatic recovery limit (recording older missing periods as unrecovered gaps).
            var now = _timeProvider.GetUtcNow();
            var effectiveTimeZone = !string.IsNullOrWhiteSpace(accountDetails?.TimeZone)
                ? accountDetails.TimeZone
                : platform.TimeZone;

            var accountToday = SyncWindowPlanner.GetAccountReportingDate(now, effectiveTimeZone, _logger);
            bool isInitialImport = !platform.LastSyncedAt.HasValue;
            bool isBackfillDue = SyncWindowPlanner.IsBackfillDue(
                now,
                platform.LastBackfillAt,
                isInitialImport,
                SyncPolicy);

            DateOnly? lastSyncDate = platform.LastSyncedAt.HasValue
                ? SyncWindowPlanner.GetAccountReportingDate(platform.LastSyncedAt.Value, effectiveTimeZone, _logger)
                : null;

            var windowPlan = SyncWindowPlanner.CalculateSyncWindowPlan(
                accountToday,
                lastSyncDate,
                isBackfillDue,
                platform.SyncRangeStartDate,
                platform.LastCompletedChunkEndDate,
                SyncPolicy);

            DateOnly startDate = windowPlan.StartDate;

            // 6 & 7. Split reporting date range into consecutive 7-day chunks, fetching and persisting each chunk
            // sequentially in its own transaction with durable progress tracking for retry safety.
            var effectiveCustomerId = accountDetails?.CustomerId ?? customerId;
            var formattedExtId = FormatCustomerId(effectiveCustomerId);
            bool hasPMaxCampaigns = campaignRecords.Any(c => c.IsPerformanceMax);

            var canonicalAccountMetadata = ToCanonicalAccountMetadata(accountDetails, formattedExtId);
            var canonicalCampaigns = ToCanonicalCampaigns(campaignRecords);
            var canonicalAdSets = ToCanonicalAdSets(adGroupRecords);
            var canonicalAds = ToCanonicalAds(adRecords);
            var canonicalAssetGroups = ToCanonicalAssetGroups(assetGroupRecords);

            DateOnly? completedThrough = null;
            DateOnly effectiveRangeStart = windowPlan.EffectiveRangeStart;

            if (windowPlan.UsedValidCheckpoint) // if chunks persisted, then it will be true
            {
                completedThrough = platform.LastCompletedChunkEndDate!.Value;
                hasPersistedChunks = true;
            }
            else if (windowPlan.ShouldResetCheckpoint || platform.SyncRangeEndDate.HasValue)
            {
                if (!await _unitOfWork.Platform.ResetSyncChunkProgressAsync(
                        platform.Id,
                        startDate,
                        accountToday,
                        lockToken,
                        cancellationToken))
                {
                    throw new SyncLockLostException(platform.Id);
                }

                platform.SyncRangeStartDate = startDate;
                platform.SyncRangeEndDate = accountToday;
                platform.LastCompletedChunkEndDate = null;
            }

            var chunks = SyncWindowPlanner.BuildDateChunks(windowPlan.ResumeStartDate, accountToday, SyncPolicy);

            int campaignsSyncedCount = 0;
            int adSetsSyncedCount = 0;
            int adsSyncedCount = 0;
            int assetGroupsSyncedCount = 0;
            int metricsUpsertedCount = 0;
            bool hierarchyPersistedInThisRun = false;

            foreach (var (chunkStart, chunkEnd) in chunks)
            {
                cancellationToken.ThrowIfCancellationRequested();

                await RenewSyncLockOrThrowAsync(platform, lockToken, cancellationToken);

                IReadOnlyList<GoogleAdsDailyMetricRecordDto> chunkMetrics;
                IReadOnlyList<GoogleAdsDailyAssetGroupMetricRecordDto> chunkAssetGroupMetrics =
                    Array.Empty<GoogleAdsDailyAssetGroupMetricRecordDto>();

                try
                {
                    var fetchedMetrics = await ExecuteWithRetryAsync(
                        ct => QueryDailyMetricsAsync(
                            credentials.RefreshToken,
                            credentials.AccessToken,
                            customerId,
                            loginCustomerId,
                            chunkStart,
                            chunkEnd,
                            ct),
                        customerId,
                        $"QueryDailyMetrics[{chunkStart:yyyy-MM-dd}..{chunkEnd:yyyy-MM-dd}]",
                        cancellationToken);

                    chunkMetrics = fetchedMetrics is { Count: > 0 }
                        ? fetchedMetrics.Where(m => m.Date >= chunkStart && m.Date <= chunkEnd).ToList()
                        : Array.Empty<GoogleAdsDailyMetricRecordDto>();

                    if (hasPMaxCampaigns)
                    {
                        var fetchedAgMetrics = await ExecuteWithRetryAsync(
                            ct => QueryDailyAssetGroupMetricsAsync(
                                credentials.RefreshToken,
                                credentials.AccessToken,
                                customerId,
                                loginCustomerId,
                                chunkStart,
                                chunkEnd,
                                ct),
                            customerId,
                            $"QueryDailyAssetGroupMetrics[{chunkStart:yyyy-MM-dd}..{chunkEnd:yyyy-MM-dd}]",
                            cancellationToken);

                        chunkAssetGroupMetrics = fetchedAgMetrics is { Count: > 0 }
                            ? fetchedAgMetrics.Where(m => m.Date >= chunkStart && m.Date <= chunkEnd).ToList()
                            : Array.Empty<GoogleAdsDailyAssetGroupMetricRecordDto>();
                    }
                }
                catch (Exception ex) when (ex is GoogleAdsException or RpcException or InvalidOperationException or HttpRequestException)
                {
                    var errorCode = ClassifyGoogleAdsException(ex);
                    _logger.LogWarning(
                        ex,
                        "Failed to retrieve Google Ads daily metrics for Platform {PlatformId} (Client {ClientId}, Range {ChunkStart}..{ChunkEnd}, ErrorCode {ErrorCode}).",
                        platform.Id, platform.ClientId, chunkStart, chunkEnd, errorCode);
                    return await MarkPlatformSyncFailedAsync(
                        platform,
                        errorCode,
                        GoogleOAuthErrorCodes.GetUserMessage(errorCode),
                        hasPersistedChunks,
                        lockToken);
                }

                int chunkCampaigns = 0;
                int chunkAdSets = 0;
                int chunkAds = 0;
                int chunkAssetGroups = 0;
                int chunkMetricsUpserted = 0;
                bool shouldPersistHierarchy = !hierarchyPersistedInThisRun;
                var canonicalMetrics = ToCanonicalDailyMetrics(chunkMetrics);
                var canonicalAssetGroupMetrics = ToCanonicalDailyAssetGroupMetrics(chunkAssetGroupMetrics);

                await _unitOfWork.ExecuteInTransactionAsync(async ct =>
                {
                    ct.ThrowIfCancellationRequested();

                    // Atomically verify and extend lock ownership inside the transaction (holds row lock until commit)
                    await RenewSyncLockOrThrowAsync(platform, lockToken, ct);

                    if (shouldPersistHierarchy)
                    {
                        await _persister.ApplyAccountMetadataAsync(platform, canonicalAccountMetadata, formattedExtId); // first 'inprogress' status save is here!!
                    }

                    var persistResult = await _persister.PersistSyncDataAsync(
                        platform,
                        shouldPersistHierarchy ? canonicalCampaigns : Array.Empty<CanonicalCampaignRecord>(),
                        shouldPersistHierarchy ? canonicalAdSets : Array.Empty<CanonicalAdSetRecord>(),
                        shouldPersistHierarchy ? canonicalAds : Array.Empty<CanonicalAdRecord>(),
                        canonicalMetrics,
                        chunkStart,
                        chunkEnd,
                        now,
                        shouldPersistHierarchy ? canonicalAssetGroups : Array.Empty<CanonicalAssetGroupRecord>(),
                        canonicalAssetGroupMetrics);

                    chunkCampaigns = persistResult.Campaigns;
                    chunkAdSets = persistResult.AdSets;
                    chunkAds = persistResult.Ads;
                    chunkAssetGroups = persistResult.AssetGroups;
                    chunkMetricsUpserted = persistResult.Metrics;

                    // Record chunk completion atomically in the same transaction under lock ownership
                    if (!await _unitOfWork.Platform.RecordCompletedSyncChunkAsync(
                            platform.Id,
                            effectiveRangeStart,
                            accountToday,
                            chunkEnd,
                            lockToken,
                            ct))
                    {
                        throw new SyncLockLostException(platform.Id);
                    }
                }, cancellationToken);

                platform.SyncRangeStartDate = effectiveRangeStart;
                platform.SyncRangeEndDate = accountToday;
                platform.LastCompletedChunkEndDate = chunkEnd;
                completedThrough = chunkEnd;
                hasPersistedChunks = true;

                if (shouldPersistHierarchy)
                {
                    campaignsSyncedCount = chunkCampaigns;
                    adSetsSyncedCount = chunkAdSets;
                    adsSyncedCount = chunkAds;
                    assetGroupsSyncedCount = chunkAssetGroups;
                    hierarchyPersistedInThisRun = true;
                }

                metricsUpsertedCount += chunkMetricsUpserted;

                // foreach end
            }

            // 8. Update final synchronization metadata ONLY after all required chunks have succeeded
            cancellationToken.ThrowIfCancellationRequested();

            List<UnrecoveredDateGapDto> unrecoveredGaps = new();

            await _unitOfWork.ExecuteInTransactionAsync(async ct =>
            {
                ct.ThrowIfCancellationRequested();

                await RenewSyncLockOrThrowAsync(platform, lockToken, ct);

                if (!hierarchyPersistedInThisRun)
                {
                    await _persister.ApplyAccountMetadataAsync(platform, canonicalAccountMetadata, formattedExtId);

                    var persistResult = await _persister.PersistSyncDataAsync(
                        platform,
                        canonicalCampaigns,
                        canonicalAdSets,
                        canonicalAds,
                        Array.Empty<CanonicalDailyMetricRecord>(),
                        startDate,
                        accountToday,
                        now,
                        canonicalAssetGroups,
                        Array.Empty<CanonicalDailyAssetGroupMetricRecord>());

                    campaignsSyncedCount = persistResult.Campaigns;
                    adSetsSyncedCount = persistResult.AdSets;
                    adsSyncedCount = persistResult.Ads;
                    assetGroupsSyncedCount = persistResult.AssetGroups;
                }

                unrecoveredGaps = SyncGapHelper.AddAndMergeGaps(
                    platform.UnrecoveredSyncGapsJson,
                    windowPlan.PendingUnrecoveredGaps,
                    now);
                platform.UnrecoveredSyncGapsJson = SyncGapHelper.SerializeGaps(unrecoveredGaps);

                PlatformSyncPersister.FinalizePlatformSyncMetadata(platform, now, isBackfillDue);
                _unitOfWork.Platform.Update(platform);
                await _unitOfWork.Complete();
            }, cancellationToken);

            if (windowPlan.PendingUnrecoveredGaps.Count > 0)
            {
                _logger.LogWarning(
                    "Google Ads Platform {PlatformId} (Client {ClientId}) exceeded the {LimitDays}-day automatic recovery limit. Recovered {SyncStart}..{SyncEnd}; recorded unrecovered gap(s): {Gaps}.",
                    platform.Id,
                    platform.ClientId,
                    AutoRecoveryLimitDays,
                    effectiveRangeStart,
                    accountToday,
                    string.Join(", ", windowPlan.PendingUnrecoveredGaps.Select(g => $"{g.StartDate:yyyy-MM-dd}..{g.EndDate:yyyy-MM-dd}")));
            }

            _logger.LogInformation(
                "Successfully synchronized Google Ads Platform {PlatformId} for Client {ClientId}: Campaigns={Campaigns}, AdSets={AdSets}, Ads={Ads}, AssetGroups={AssetGroups}, Metrics={Metrics}, Dates={Start}..{End}, TimeZone={TimeZone}, Initial={Initial}, Backfill={Backfill}.",
                platform.Id,
                platform.ClientId,
                campaignsSyncedCount,
                adSetsSyncedCount,
                adsSyncedCount,
                assetGroupsSyncedCount,
                metricsUpsertedCount,
                effectiveRangeStart,
                accountToday,
                effectiveTimeZone ?? "UTC",
                isInitialImport,
                isBackfillDue);

            return new PlatformSyncResultDto
            {
                Success = true,
                PlatformId = platform.Id,
                ClientId = platform.ClientId,
                PlatformType = platform.PlatformType.ToString(),
                ExternalId = platform.Client?.ExternalId ?? formattedExtId,
                CustomerId = customerId,
                Currency = platform.Currency.ToString(),
                TimeZone = platform.TimeZone,
                IsInitialImport = isInitialImport,
                IsReconnectionSync = !isInitialImport,
                BackfillExecuted = isBackfillDue,
                CampaignsSynced = campaignsSyncedCount,
                AdSetsSynced = adSetsSyncedCount,
                AdsSynced = adsSyncedCount,
                AssetGroupsSynced = assetGroupsSyncedCount,
                DailyMetricsUpserted = metricsUpsertedCount,
                SyncedFromDate = effectiveRangeStart,
                SyncedToDate = accountToday,
                LastSyncedAt = platform.LastSyncedAt,
                LastBackfillAt = platform.LastBackfillAt,
                UnrecoveredGaps = unrecoveredGaps,
                SyncStatus = SyncStatus.Succeeded.ToString(),
                Message = windowPlan.PendingUnrecoveredGaps.Count > 0
                    ? $"Google Ads data synchronized for the most recent {AutoRecoveryLimitDays} days; older missing period recorded as unrecovered gap."
                    : "Google Ads data synchronized successfully."
            };
        }
        catch (SyncLockLostException)
        {
            _logger.LogWarning(
                "Google Ads synchronization aborted because lock ownership was lost for Platform {PlatformId} (Client {ClientId}).",
                platform.Id,
                platform.ClientId);

            return PlatformSyncResultDto.Fail(
                platform.Id,
                platform.ClientId,
                platform.PlatformType,
                GoogleOAuthErrorCodes.SyncAlreadyInProgress,
                GoogleOAuthErrorCodes.GetUserMessage(GoogleOAuthErrorCodes.SyncAlreadyInProgress),
                skippedBecauseRunning: true);
        }
        catch (OperationCanceledException)
        {
            _logger.LogWarning(
                "Google Ads synchronization was cancelled for Platform {PlatformId} (Client {ClientId}).",
                platform.Id,
                platform.ClientId);

            await MarkPlatformSyncFailedAsync(
                platform,
                GoogleOAuthErrorCodes.SyncFailed,
                "Google Ads synchronization was cancelled.",
                hasPersistedChunks,
                lockToken);

            throw;
        }
        catch (Exception ex)
        {
            _logger.LogError(
                ex,
                "Unexpected error during Google Ads synchronization for Platform {PlatformId} (Client {ClientId}).",
                platform.Id,
                platform.ClientId);

            return await MarkPlatformSyncFailedAsync(
                platform,
                GoogleOAuthErrorCodes.SyncFailed,
                GoogleOAuthErrorCodes.GetUserMessage(GoogleOAuthErrorCodes.SyncFailed),
                hasPersistedChunks,
                lockToken);
        }
    }

    /// <summary>
    /// Converts <paramref name="timestamp"/>'s date to the reporting date of Google Ads account (<paramref name="timeZoneId"/>). If couldn't, use UTC as fallback.
    /// </summary>
    public static DateOnly GetAccountReportingDate(
        DateTimeOffset timestamp,
        string? timeZoneId,
        ILogger? logger = null)
        => SyncWindowPlanner.GetAccountReportingDate(timestamp, timeZoneId, logger);

    /// <summary>
    /// Calculates the inclusive start date for an initial 6-month historical synchronization
    /// relative to the account's current reporting date.
    /// </summary>
    public static DateOnly GetInitialSyncStartDate(DateOnly accountToday)
        => SyncWindowPlanner.GetInitialSyncStartDate(accountToday, SyncPolicy);

    /// <summary>
    /// Computes the synchronization date window and any unrecovered date gaps, enforcing
    /// the 90-day automatic recovery limit after a prior sync while preserving genuine
    /// partial-sync checkpoints so recoverable dates are not misclassified as unrecovered.
    /// </summary>
    public static SyncWindowPlan CalculateSyncWindowPlan(
        DateOnly accountToday,
        DateOnly? lastSyncDate,
        bool isBackfillDue,
        DateOnly? checkpointRangeStart,
        DateOnly? checkpointLastCompletedEnd)
        => SyncWindowPlanner.CalculateSyncWindowPlan(
            accountToday,
            lastSyncDate,
            isBackfillDue,
            checkpointRangeStart,
            checkpointLastCompletedEnd,
            SyncPolicy);

    /// <summary>
    /// splits the date range from <paramref name="startDate"/> to <paramref name="endDate"/> into consecutive chunks (each chunk is up to <paramref name="chunkDays"/> days). <br/>
    /// <paramref name="startDate"/> and <paramref name="endDate"/> are included within the range.
    /// </summary>
    public static IReadOnlyList<(DateOnly StartDate, DateOnly EndDate)> BuildDateChunks(
        DateOnly startDate,
        DateOnly endDate,
        int chunkDays = MaxDateChunkDays)
        => SyncWindowPlanner.BuildDateChunks(startDate, endDate, SyncPolicy, chunkDays);

    /// <summary>
    /// extends the synchronization lock for the specified <paramref name="platform"/>, throwing an exception if the lock is no longer held.
    /// </summary>
    private async Task RenewSyncLockOrThrowAsync(
        Platform platform,
        Guid lockToken,
        CancellationToken cancellationToken)
    {
        var newExpiresAt = _timeProvider.GetUtcNow() + SyncPolicy.SyncLockDuration;
        var renewed = await _unitOfWork.Platform.RenewSyncLockAsync(
            platform.Id,
            lockToken,
            newExpiresAt,
            cancellationToken);

        if (!renewed)
        {
            throw new SyncLockLostException(platform.Id);
        }

        platform.SyncLockExpiresAt = newExpiresAt;
    }

    private sealed class SyncLockLostException : Exception
    {
        public SyncLockLostException(int platformId)
            : base($"Sync lock for platform '{platformId}' expired or was acquired by another process.")
        {
        }
    }

    /// <summary>
    /// Converts Google Ads monetary values from micros (1,000,000 micros = 1 unit of original currency)
    /// into standard currency units without converting to USD or any other currency.
    /// </summary>
    public static double ConvertMicrosToCurrency(long micros)
    {
        if (micros <= 0)
            return 0.0;

        return (double)Math.Round(micros / 1_000_000m, 6, MidpointRounding.AwayFromZero);
    }

    private static CanonicalAccountMetadata? ToCanonicalAccountMetadata(
        GoogleAdsAccountDetailsDto? accountDetails,
        string formattedExtId)
    {
        if (accountDetails is null)
            return null;

        return new CanonicalAccountMetadata
        {
            ExternalAccountId = accountDetails.CustomerId,
            FormattedExternalId = formattedExtId,
            AccountName = accountDetails.DescriptiveName,
            CurrencyCode = accountDetails.CurrencyCode,
            TimeZone = accountDetails.TimeZone
        };
    }

    private static IReadOnlyList<CanonicalCampaignRecord> ToCanonicalCampaigns(
        IReadOnlyList<GoogleAdsCampaignRecordDto> records)
    {
        if (records.Count == 0)
            return Array.Empty<CanonicalCampaignRecord>();

        return records.Select(r => new CanonicalCampaignRecord
        {
            ExternalId = r.ExternalId,
            Name = r.Name,
            Status = r.Status,
            Objective = r.Objective,
            ChannelType = r.ChannelType,
            StartDate = r.StartDate,
            EndDate = r.EndDate
        }).ToList();
    }

    private static IReadOnlyList<CanonicalAdSetRecord> ToCanonicalAdSets(
        IReadOnlyList<GoogleAdsAdGroupRecordDto> records)
    {
        if (records.Count == 0)
            return Array.Empty<CanonicalAdSetRecord>();

        return records.Select(r => new CanonicalAdSetRecord
        {
            ExternalId = r.ExternalId,
            CampaignExternalId = r.CampaignExternalId,
            Name = r.Name,
            Status = r.Status,
            AudienceType = r.AudienceType
        }).ToList();
    }

    private static IReadOnlyList<CanonicalAdRecord> ToCanonicalAds(
        IReadOnlyList<GoogleAdsAdRecordDto> records)
    {
        if (records.Count == 0)
            return Array.Empty<CanonicalAdRecord>();

        return records.Select(r => new CanonicalAdRecord
        {
            ExternalId = r.ExternalId,
            AdSetExternalId = r.AdGroupExternalId,
            CampaignExternalId = r.CampaignExternalId,
            Name = r.Name,
            Headline = r.Headline,
            Description = r.Description,
            CTA = r.CTA,
            MediaUrl = r.MediaUrl,
            MediaType = r.MediaType,
            Status = r.Status
        }).ToList();
    }

    private static IReadOnlyList<CanonicalAssetGroupRecord> ToCanonicalAssetGroups(
        IReadOnlyList<GoogleAdsAssetGroupRecordDto> records)
    {
        if (records.Count == 0)
            return Array.Empty<CanonicalAssetGroupRecord>();

        return records.Select(r => new CanonicalAssetGroupRecord
        {
            ExternalId = r.ExternalId,
            CampaignExternalId = r.CampaignExternalId,
            Name = r.Name,
            Status = r.Status
        }).ToList();
    }

    private static IReadOnlyList<CanonicalDailyMetricRecord> ToCanonicalDailyMetrics(
        IReadOnlyList<GoogleAdsDailyMetricRecordDto> records)
    {
        if (records.Count == 0)
            return Array.Empty<CanonicalDailyMetricRecord>();

        return records.Select(r => new CanonicalDailyMetricRecord
        {
            AdExternalId = r.AdExternalId,
            AdSetExternalId = r.AdGroupExternalId,
            CampaignExternalId = r.CampaignExternalId,
            Date = r.Date,
            Impressions = r.Impressions,
            Clicks = r.Clicks,
            Spend = ConvertMicrosToCurrency(r.CostMicros),
            Conversions = r.Conversions,
            Revenue = r.ConversionsValue
        }).ToList();
    }

    private static IReadOnlyList<CanonicalDailyAssetGroupMetricRecord> ToCanonicalDailyAssetGroupMetrics(
        IReadOnlyList<GoogleAdsDailyAssetGroupMetricRecordDto> records)
    {
        if (records.Count == 0)
            return Array.Empty<CanonicalDailyAssetGroupMetricRecord>();

        return records.Select(r => new CanonicalDailyAssetGroupMetricRecord
        {
            AssetGroupExternalId = r.AssetGroupExternalId,
            CampaignExternalId = r.CampaignExternalId,
            Date = r.Date,
            Impressions = r.Impressions,
            Clicks = r.Clicks,
            Spend = ConvertMicrosToCurrency(r.CostMicros),
            Conversions = r.Conversions,
            Revenue = r.ConversionsValue
        }).ToList();
    }

    // ─── Protected virtual Google Ads SDK operations (mockable in unit tests) ─────────

    protected virtual Task<IReadOnlyList<string>> ListAccessibleCustomerResourceNamesAsync(
        string refreshToken,
        string? accessToken,
        CancellationToken cancellationToken)
    {
        var client = CreateGoogleAdsClient(refreshToken, loginCustomerId: null);
        var customerService = client.GetService(Google.Ads.GoogleAds.Services.V26.CustomerService);
        var resourceNames = customerService.ListAccessibleCustomers();
        return Task.FromResult<IReadOnlyList<string>>(resourceNames ?? Array.Empty<string>());
    }

    protected virtual Task<IReadOnlyList<GoogleAdsCustomerAccountDto>> QueryDirectAdvertiserAccountsAsync(
        string refreshToken,
        string? accessToken,
        string accessibleCustomerId,
        CancellationToken cancellationToken)
    {
        var client = CreateGoogleAdsClient(refreshToken, loginCustomerId: accessibleCustomerId);
        var googleAdsService = client.GetService(Google.Ads.GoogleAds.Services.V26.GoogleAdsService);

        var results = new List<GoogleAdsCustomerAccountDto>();
        var response = googleAdsService.Search(accessibleCustomerId, DirectAndMccAdvertiserQuery);

        foreach (var row in response)
        {
            var cc = row.CustomerClient;
            if (cc is null ||
                cc.Manager ||
                cc.Level > 1 ||
                cc.Hidden ||
                cc.Status != CustomerStatusEnum.Types.CustomerStatus.Enabled)
            {
                continue;
            }

            var cid = cc.Id > 0
                ? cc.Id.ToString(CultureInfo.InvariantCulture)
                : NormalizeCustomerId(cc.ClientCustomer);

            if (string.IsNullOrEmpty(cid))
                continue;

            var formattedId = FormatCustomerId(cid);
            var displayName = !string.IsNullOrWhiteSpace(cc.DescriptiveName)
                ? cc.DescriptiveName
                : $"Google Ads Account ({formattedId})";

            results.Add(new GoogleAdsCustomerAccountDto
            {
                CustomerId = cid,
                FormattedCustomerId = formattedId,
                DescriptiveName = displayName,
                IsManager = false,
                CurrencyCode = string.IsNullOrWhiteSpace(cc.CurrencyCode) ? null : cc.CurrencyCode,
                ManagerCustomerId = cc.Level > 0 ? accessibleCustomerId : null,
                Level = cc.Level
            });
        }

        return Task.FromResult<IReadOnlyList<GoogleAdsCustomerAccountDto>>(results);
    }

    protected virtual Task<GoogleAdsAccountDetailsDto?> QueryAccountDetailsAsync(
        string refreshToken,
        string? accessToken,
        string customerId,
        string? loginCustomerId,
        CancellationToken cancellationToken)
    {
        var client = CreateGoogleAdsClient(refreshToken, loginCustomerId);
        var googleAdsService = client.GetService(Google.Ads.GoogleAds.Services.V26.GoogleAdsService);
        var response = googleAdsService.Search(customerId, AccountDetailsQuery);

        foreach (var row in response)
        {
            var cust = row.Customer;
            if (cust is null)
                continue;

            var cid = cust.Id > 0
                ? cust.Id.ToString(CultureInfo.InvariantCulture)
                : customerId;

            return Task.FromResult<GoogleAdsAccountDetailsDto?>(new GoogleAdsAccountDetailsDto
            {
                CustomerId = cid,
                DescriptiveName = !string.IsNullOrWhiteSpace(cust.DescriptiveName)
                    ? cust.DescriptiveName
                    : $"Google Ads Account ({FormatCustomerId(cid)})",
                CurrencyCode = cust.CurrencyCode ?? string.Empty,
                TimeZone = string.IsNullOrWhiteSpace(cust.TimeZone) ? null : cust.TimeZone
            });
        }

        return Task.FromResult<GoogleAdsAccountDetailsDto?>(null);
    }

    protected virtual Task<IReadOnlyList<GoogleAdsCampaignRecordDto>> QueryCampaignsAsync(
        string refreshToken,
        string? accessToken,
        string customerId,
        string? loginCustomerId,
        CancellationToken cancellationToken)
    {
        var client = CreateGoogleAdsClient(refreshToken, loginCustomerId);
        var googleAdsService = client.GetService(Google.Ads.GoogleAds.Services.V26.GoogleAdsService);
        var response = googleAdsService.Search(customerId, CampaignsQuery);

        var results = new List<GoogleAdsCampaignRecordDto>();
        foreach (var row in response)
        {
            var c = row.Campaign;
            if (c is null || c.Id <= 0)
                continue;

            var extId = c.Id.ToString(CultureInfo.InvariantCulture);
            results.Add(new GoogleAdsCampaignRecordDto
            {
                ExternalId = extId,
                Name = !string.IsNullOrWhiteSpace(c.Name) ? c.Name : $"Campaign #{extId}",
                Status = MapCampaignStatus(c.Status),
                Objective = MapCampaignObjective(c.AdvertisingChannelType),
                ChannelType = c.AdvertisingChannelType.ToString(),
                StartDate = ParseGoogleAdsDateTime(c.StartDateTime),
                EndDate = ParseGoogleAdsDateTime(c.EndDateTime)
            });
        }

        return Task.FromResult<IReadOnlyList<GoogleAdsCampaignRecordDto>>(results);
    }

    protected virtual Task<IReadOnlyList<GoogleAdsAdGroupRecordDto>> QueryAdGroupsAsync(
        string refreshToken,
        string? accessToken,
        string customerId,
        string? loginCustomerId,
        CancellationToken cancellationToken)
    {
        var client = CreateGoogleAdsClient(refreshToken, loginCustomerId);
        var googleAdsService = client.GetService(Google.Ads.GoogleAds.Services.V26.GoogleAdsService);
        var response = googleAdsService.Search(customerId, AdGroupsQuery);

        var results = new List<GoogleAdsAdGroupRecordDto>();
        foreach (var row in response)
        {
            var ag = row.AdGroup;
            var camp = row.Campaign;
            if (ag is null || ag.Id <= 0)
                continue;

            var campaignExtId = camp is { Id: > 0 }
                ? camp.Id.ToString(CultureInfo.InvariantCulture)
                : ExtractTrailingResourceId(ag.Campaign);

            if (string.IsNullOrEmpty(campaignExtId))
                continue;

            var extId = ag.Id.ToString(CultureInfo.InvariantCulture);
            results.Add(new GoogleAdsAdGroupRecordDto
            {
                ExternalId = extId,
                CampaignExternalId = campaignExtId,
                Name = !string.IsNullOrWhiteSpace(ag.Name) ? ag.Name : $"Ad Group #{extId}",
                Status = MapAdSetStatus(ag.Status),
                AudienceType = MapAdGroupAudienceType(ag.Type)
            });
        }

        return Task.FromResult<IReadOnlyList<GoogleAdsAdGroupRecordDto>>(results);
    }

    protected virtual Task<IReadOnlyList<GoogleAdsAdRecordDto>> QueryAdsAsync(
        string refreshToken,
        string? accessToken,
        string customerId,
        string? loginCustomerId,
        CancellationToken cancellationToken)
    {
        var client = CreateGoogleAdsClient(refreshToken, loginCustomerId);
        var googleAdsService = client.GetService(Google.Ads.GoogleAds.Services.V26.GoogleAdsService);
        var response = googleAdsService.Search(customerId, AdsQuery);

        var results = new List<GoogleAdsAdRecordDto>();
        foreach (var row in response)
        {
            var aga = row.AdGroupAd;
            var ad = aga?.Ad;
            if (aga is null || ad is null || ad.Id <= 0)
                continue;

            var adGroupExtId = row.AdGroup is { Id: > 0 }
                ? row.AdGroup.Id.ToString(CultureInfo.InvariantCulture)
                : ExtractTrailingResourceId(aga.AdGroup);

            if (string.IsNullOrEmpty(adGroupExtId))
                continue;

            var campaignExtId = row.Campaign is { Id: > 0 }
                ? row.Campaign.Id.ToString(CultureInfo.InvariantCulture)
                : null;

            var extId = ad.Id.ToString(CultureInfo.InvariantCulture);
            var headline = ExtractAdHeadline(ad, extId);
            var description = ExtractAdDescription(ad);
            var finalUrl = ad.FinalUrls is { Count: > 0 } ? ad.FinalUrls[0] : null;
            var approvalStatus = aga.PolicySummary?.ApprovalStatus
                                 ?? PolicyApprovalStatusEnum.Types.PolicyApprovalStatus.Unspecified;

            results.Add(new GoogleAdsAdRecordDto
            {
                ExternalId = extId,
                AdGroupExternalId = adGroupExtId,
                CampaignExternalId = campaignExtId,
                Name = !string.IsNullOrWhiteSpace(ad.Name) ? ad.Name : headline,
                Headline = headline,
                Description = description,
                MediaUrl = finalUrl,
                MediaType = MapAdMediaType(ad.Type),
                Status = MapAdStatus(aga.Status, approvalStatus)
            });
        }

        return Task.FromResult<IReadOnlyList<GoogleAdsAdRecordDto>>(results);
    }

    protected virtual Task<IReadOnlyList<GoogleAdsDailyMetricRecordDto>> QueryDailyMetricsAsync(
        string refreshToken,
        string? accessToken,
        string customerId,
        string? loginCustomerId,
        DateOnly startDate,
        DateOnly endDate,
        CancellationToken cancellationToken)
    {
        var client = CreateGoogleAdsClient(refreshToken, loginCustomerId);
        var googleAdsService = client.GetService(Google.Ads.GoogleAds.Services.V26.GoogleAdsService);
        var gaql = BuildDailyMetricsQuery(startDate, endDate);
        var response = googleAdsService.Search(customerId, gaql);

        var results = new List<GoogleAdsDailyMetricRecordDto>();
        foreach (var row in response)
        {
            var ad = row.AdGroupAd?.Ad;
            var segments = row.Segments;
            var metrics = row.Metrics;
            if (ad is null || ad.Id <= 0 || segments is null || metrics is null)
                continue;

            if (!DateOnly.TryParseExact(segments.Date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var reportDate))
                continue;

            var adGroupExtId = row.AdGroup is { Id: > 0 }
                ? row.AdGroup.Id.ToString(CultureInfo.InvariantCulture)
                : ExtractTrailingResourceId(row.AdGroupAd?.AdGroup);

            var campaignExtId = row.Campaign is { Id: > 0 }
                ? row.Campaign.Id.ToString(CultureInfo.InvariantCulture)
                : null;

            results.Add(new GoogleAdsDailyMetricRecordDto
            {
                AdExternalId = ad.Id.ToString(CultureInfo.InvariantCulture),
                AdGroupExternalId = adGroupExtId,
                CampaignExternalId = campaignExtId,
                Date = reportDate,
                Impressions = metrics.Impressions,
                Clicks = metrics.Clicks,
                CostMicros = metrics.CostMicros,
                Conversions = metrics.Conversions,
                ConversionsValue = metrics.ConversionsValue
            });
        }

        return Task.FromResult<IReadOnlyList<GoogleAdsDailyMetricRecordDto>>(results);
    }

    public static string BuildDailyMetricsQuery(DateOnly startDate, DateOnly endDate)
    {
        return $@"
        SELECT
            ad_group_ad.ad.id,
            ad_group.id,
            campaign.id,
            segments.date,
            metrics.impressions,
            metrics.clicks,
            metrics.cost_micros,
            metrics.conversions,
            metrics.conversions_value
        FROM ad_group_ad
        WHERE segments.date BETWEEN '{startDate:yyyy-MM-dd}' AND '{endDate:yyyy-MM-dd}'";
    }

    protected virtual Task<IReadOnlyList<GoogleAdsAssetGroupRecordDto>> QueryAssetGroupsAsync(
        string refreshToken,
        string? accessToken,
        string customerId,
        string? loginCustomerId,
        CancellationToken cancellationToken)
    {
        var client = CreateGoogleAdsClient(refreshToken, loginCustomerId);
        var googleAdsService = client.GetService(Google.Ads.GoogleAds.Services.V26.GoogleAdsService);
        var response = googleAdsService.Search(customerId, AssetGroupsQuery);

        var results = new List<GoogleAdsAssetGroupRecordDto>();
        foreach (var row in response)
        {
            var ag = row.AssetGroup;
            if (ag is null || ag.Id <= 0)
                continue;

            var campaignExtId = row.Campaign is { Id: > 0 }
                ? row.Campaign.Id.ToString(CultureInfo.InvariantCulture)
                : ExtractTrailingResourceId(ag.Campaign);

            if (string.IsNullOrEmpty(campaignExtId))
                continue;

            var extId = ag.Id.ToString(CultureInfo.InvariantCulture);
            results.Add(new GoogleAdsAssetGroupRecordDto
            {
                ExternalId = extId,
                CampaignExternalId = campaignExtId,
                Name = !string.IsNullOrWhiteSpace(ag.Name) ? ag.Name : $"Asset Group #{extId}",
                Status = MapAssetGroupStatus(ag.Status)
            });
        }

        return Task.FromResult<IReadOnlyList<GoogleAdsAssetGroupRecordDto>>(results);
    }

    protected virtual Task<IReadOnlyList<GoogleAdsDailyAssetGroupMetricRecordDto>> QueryDailyAssetGroupMetricsAsync(
        string refreshToken,
        string? accessToken,
        string customerId,
        string? loginCustomerId,
        DateOnly startDate,
        DateOnly endDate,
        CancellationToken cancellationToken)
    {
        var client = CreateGoogleAdsClient(refreshToken, loginCustomerId);
        var googleAdsService = client.GetService(Google.Ads.GoogleAds.Services.V26.GoogleAdsService);
        var gaql = BuildDailyAssetGroupMetricsQuery(startDate, endDate);
        var response = googleAdsService.Search(customerId, gaql);

        var results = new List<GoogleAdsDailyAssetGroupMetricRecordDto>();
        foreach (var row in response)
        {
            var ag = row.AssetGroup;
            var segments = row.Segments;
            var metrics = row.Metrics;
            if (ag is null || ag.Id <= 0 || segments is null || metrics is null)
                continue;

            if (!DateOnly.TryParseExact(segments.Date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var reportDate))
                continue;

            var campaignExtId = row.Campaign is { Id: > 0 }
                ? row.Campaign.Id.ToString(CultureInfo.InvariantCulture)
                : ExtractTrailingResourceId(ag.Campaign);

            results.Add(new GoogleAdsDailyAssetGroupMetricRecordDto
            {
                AssetGroupExternalId = ag.Id.ToString(CultureInfo.InvariantCulture),
                CampaignExternalId = campaignExtId,
                Date = reportDate,
                Impressions = metrics.Impressions,
                Clicks = metrics.Clicks,
                CostMicros = metrics.CostMicros,
                Conversions = metrics.Conversions,
                ConversionsValue = metrics.ConversionsValue
            });
        }

        return Task.FromResult<IReadOnlyList<GoogleAdsDailyAssetGroupMetricRecordDto>>(results);
    }

    public static string BuildDailyAssetGroupMetricsQuery(DateOnly startDate, DateOnly endDate)
    {
        return $@"
        SELECT
            asset_group.id,
            campaign.id,
            segments.date,
            metrics.impressions,
            metrics.clicks,
            metrics.cost_micros,
            metrics.conversions,
            metrics.conversions_value
        FROM asset_group
        WHERE segments.date BETWEEN '{startDate:yyyy-MM-dd}' AND '{endDate:yyyy-MM-dd}'";
    }

    // ─── Retry & Error Classification Helpers ────────────────────────────────────────

    private Task<T> ExecuteWithRetryAsync<T>(
        Func<CancellationToken, Task<T>> operation,
        string customerId,
        string operationName,
        CancellationToken cancellationToken)
    {
        return SyncRetryHelper.ExecuteWithRetryAsync(
            operation,
            IsTransientGoogleAdsFailure,
            customerId,
            operationName,
            SyncPolicy,
            _logger,
            cancellationToken: cancellationToken);
    }

    private static bool IsTransientGoogleAdsFailure(Exception ex)
    {
        if (ex is RpcException rpcEx)
        {
            return rpcEx.StatusCode is StatusCode.Unavailable
                or StatusCode.DeadlineExceeded
                or StatusCode.ResourceExhausted
                or StatusCode.Internal
                or StatusCode.Aborted;
        }

        return ex is HttpRequestException;
    }

    private static string ClassifyGoogleAdsException(Exception ex)
    {
        if (ex is RpcException rpcEx)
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

    private async Task<PlatformSyncResultDto> MarkPlatformSyncFailedAsync(
        Platform platform,
        string errorCode,
        string message,
        bool hasPersistedChunks = false,
        Guid? lockToken = null)
    {
        var truncatedError = Truncate(message, 1000);
        var outcomeStatus = hasPersistedChunks ? SyncStatus.PartiallySucceeded : SyncStatus.Failed;

        var released = await _unitOfWork.Platform.ReleaseSyncLockAsync(
            platform.Id,
            outcomeStatus,
            truncatedError,
            lockToken,
            CancellationToken.None);

        if (released)
        {
            platform.LastSyncStatus = outcomeStatus;
            platform.LastSyncError = truncatedError;
            platform.SyncLockExpiresAt = null;
            platform.SyncLockToken = null;
        }
        else if (lockToken.HasValue)
        {
            _logger.LogWarning(
                "Skipped releasing sync lock for Platform {PlatformId} because lock ownership had already been lost.",
                platform.Id);
        }

        var result = PlatformSyncResultDto.Fail(
            platform.Id,
            platform.ClientId,
            platform.PlatformType,
            errorCode,
            message,
            syncStatus: released ? outcomeStatus.ToString() : null);
        result.UnrecoveredGaps = SyncGapHelper.ParseGaps(platform.UnrecoveredSyncGapsJson);
        return result;
    }

    // ─── Mapping & Parsing Helpers ───────────────────────────────────────────────────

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

    private static CampaignStatus MapCampaignStatus(CampaignStatusEnum.Types.CampaignStatus status)
    {
        return status switch
        {
            CampaignStatusEnum.Types.CampaignStatus.Enabled => CampaignStatus.Active,
            CampaignStatusEnum.Types.CampaignStatus.Paused => CampaignStatus.Paused,
            CampaignStatusEnum.Types.CampaignStatus.Removed => CampaignStatus.Archived,
            _ => CampaignStatus.Draft
        };
    }

    private static CampaignObjective MapCampaignObjective(AdvertisingChannelTypeEnum.Types.AdvertisingChannelType channelType)
    {
        return channelType switch
        {
            AdvertisingChannelTypeEnum.Types.AdvertisingChannelType.Search => CampaignObjective.Traffic,
            AdvertisingChannelTypeEnum.Types.AdvertisingChannelType.Display => CampaignObjective.Awareness,
            AdvertisingChannelTypeEnum.Types.AdvertisingChannelType.Video => CampaignObjective.Awareness,
            AdvertisingChannelTypeEnum.Types.AdvertisingChannelType.Shopping => CampaignObjective.Sales,
            AdvertisingChannelTypeEnum.Types.AdvertisingChannelType.PerformanceMax => CampaignObjective.Sales,
            AdvertisingChannelTypeEnum.Types.AdvertisingChannelType.MultiChannel => CampaignObjective.AppPromotion,
            AdvertisingChannelTypeEnum.Types.AdvertisingChannelType.LocalServices => CampaignObjective.Leads,
            AdvertisingChannelTypeEnum.Types.AdvertisingChannelType.DemandGen => CampaignObjective.Engagement,
            _ => CampaignObjective.Traffic
        };
    }

    private static AdSetStatus MapAdSetStatus(AdGroupStatusEnum.Types.AdGroupStatus status)
    {
        return status switch
        {
            AdGroupStatusEnum.Types.AdGroupStatus.Enabled => AdSetStatus.Active,
            AdGroupStatusEnum.Types.AdGroupStatus.Paused => AdSetStatus.Paused,
            AdGroupStatusEnum.Types.AdGroupStatus.Removed => AdSetStatus.Completed,
            _ => AdSetStatus.Paused
        };
    }

    private static AdSetStatus MapAssetGroupStatus(AssetGroupStatusEnum.Types.AssetGroupStatus status)
    {
        return status switch
        {
            AssetGroupStatusEnum.Types.AssetGroupStatus.Enabled => AdSetStatus.Active,
            AssetGroupStatusEnum.Types.AssetGroupStatus.Paused => AdSetStatus.Paused,
            AssetGroupStatusEnum.Types.AssetGroupStatus.Removed => AdSetStatus.Completed,
            _ => AdSetStatus.Paused
        };
    }

    private static string MapAdGroupAudienceType(AdGroupTypeEnum.Types.AdGroupType adGroupType)
    {
        return adGroupType switch
        {
            AdGroupTypeEnum.Types.AdGroupType.SearchStandard or AdGroupTypeEnum.Types.AdGroupType.SearchDynamicAds => "Search",
            AdGroupTypeEnum.Types.AdGroupType.DisplayStandard => "Display",
            AdGroupTypeEnum.Types.AdGroupType.ShoppingProductAds or AdGroupTypeEnum.Types.AdGroupType.ShoppingSmartAds or AdGroupTypeEnum.Types.AdGroupType.ShoppingComparisonListingAds => "Shopping",
            AdGroupTypeEnum.Types.AdGroupType.VideoBumper or AdGroupTypeEnum.Types.AdGroupType.VideoTrueViewInStream or AdGroupTypeEnum.Types.AdGroupType.VideoTrueViewInDisplay or AdGroupTypeEnum.Types.AdGroupType.VideoNonSkippableInStream or AdGroupTypeEnum.Types.AdGroupType.VideoResponsive or AdGroupTypeEnum.Types.AdGroupType.VideoEfficientReach => "Video",
            _ => "General"
        };
    }

    private static AdStatus MapAdStatus(
        AdGroupAdStatusEnum.Types.AdGroupAdStatus status,
        PolicyApprovalStatusEnum.Types.PolicyApprovalStatus approvalStatus)
    {
        if (approvalStatus == PolicyApprovalStatusEnum.Types.PolicyApprovalStatus.Disapproved)
            return AdStatus.Disapproved;

        return status switch
        {
            AdGroupAdStatusEnum.Types.AdGroupAdStatus.Enabled => AdStatus.Active,
            AdGroupAdStatusEnum.Types.AdGroupAdStatus.Paused => AdStatus.Paused,
            AdGroupAdStatusEnum.Types.AdGroupAdStatus.Removed => AdStatus.Paused,
            _ => AdStatus.Pending
        };
    }

    private static MediaType MapAdMediaType(AdTypeEnum.Types.AdType adType)
    {
        return adType switch
        {
            AdTypeEnum.Types.AdType.VideoAd
                or AdTypeEnum.Types.AdType.VideoBumperAd
                or AdTypeEnum.Types.AdType.VideoNonSkippableInStreamAd
                or AdTypeEnum.Types.AdType.VideoTrueviewInStreamAd
                or AdTypeEnum.Types.AdType.VideoResponsiveAd
                or AdTypeEnum.Types.AdType.InFeedVideoAd
                or AdTypeEnum.Types.AdType.DemandGenVideoResponsiveAd => MediaType.Video,
            AdTypeEnum.Types.AdType.DemandGenCarouselAd => MediaType.Carousel,
            _ => MediaType.Image
        };
    }

    private static string ExtractAdHeadline(Google.Ads.GoogleAds.V26.Resources.Ad ad, string fallbackId)
    {
        if (ad.ResponsiveSearchAd?.Headlines is { Count: > 0 })
        {
            var rsaHeadline = ad.ResponsiveSearchAd.Headlines
                .Select(h => h.Text)
                .FirstOrDefault(t => !string.IsNullOrWhiteSpace(t));
            if (!string.IsNullOrWhiteSpace(rsaHeadline))
                return Truncate(rsaHeadline.Trim(), 200);
        }

        if (!string.IsNullOrWhiteSpace(ad.ExpandedTextAd?.HeadlinePart1))
        {
            return Truncate(ad.ExpandedTextAd.HeadlinePart1.Trim(), 200);
        }

        if (!string.IsNullOrWhiteSpace(ad.Name))
        {
            return Truncate(ad.Name.Trim(), 200);
        }

        return $"Ad #{fallbackId}";
    }

    private static string? ExtractAdDescription(Google.Ads.GoogleAds.V26.Resources.Ad ad)
    {
        if (ad.ResponsiveSearchAd?.Descriptions is { Count: > 0 })
        {
            var rsaDesc = ad.ResponsiveSearchAd.Descriptions
                .Select(d => d.Text)
                .FirstOrDefault(t => !string.IsNullOrWhiteSpace(t));
            if (!string.IsNullOrWhiteSpace(rsaDesc))
                return Truncate(rsaDesc.Trim(), 1000);
        }

        if (!string.IsNullOrWhiteSpace(ad.ExpandedTextAd?.Description))
        {
            return Truncate(ad.ExpandedTextAd.Description.Trim(), 1000);
        }

        return null;
    }

    private static DateTimeOffset? ParseGoogleAdsDateTime(string? rawDateTime)
    {
        if (string.IsNullOrWhiteSpace(rawDateTime))
            return null;

        if (DateTimeOffset.TryParse(
            rawDateTime.Trim(),
            CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
            out var parsed))
        {
            return parsed;
        }

        return null;
    }

    private static string? ExtractTrailingResourceId(string? resourceName)
    {
        if (string.IsNullOrWhiteSpace(resourceName))
            return null;

        var lastSlash = resourceName.LastIndexOf('/');
        var candidate = lastSlash >= 0 ? resourceName[(lastSlash + 1)..] : resourceName;
        return NormalizeCustomerId(candidate);
    }

    private static string Truncate(string value, int maxLength)
    {
        if (string.IsNullOrEmpty(value) || value.Length <= maxLength)
            return value;

        return value[..maxLength];
    }

    private static void AddOrUpdateDiscoveredAccount(
        Dictionary<string, GoogleAdsCustomerAccountDto> map,
        GoogleAdsCustomerAccountDto incoming)
    {
        if (!map.TryGetValue(incoming.CustomerId, out var _))
        {
            map[incoming.CustomerId] = incoming;
            return;
        }

        // If discovered directly (level 0), prefer direct access over MCC access
        if (incoming.Level == 0)
        {
            map[incoming.CustomerId] = incoming;
        }
    }

    public static string? NormalizeCustomerId(string? rawCustomerId)
    {
        if (string.IsNullOrWhiteSpace(rawCustomerId))
            return null;

        var input = rawCustomerId.Trim();
        if (input.StartsWith("customers/", StringComparison.OrdinalIgnoreCase))
            input = input[10..];

        var digits = new string(input.Where(c => c is not ('-' or ' ')).ToArray());
        return digits.Length is >= 1 and <= 15 && digits.All(char.IsAsciiDigit) ? digits : null;
    }

    public static string FormatCustomerId(string customerId)
    {
        var normalized = NormalizeCustomerId(customerId) ?? customerId;
        return normalized.Length == 10
            ? $"{normalized[..3]}-{normalized[3..6]}-{normalized[6..]}"
            : normalized;
    }
}
