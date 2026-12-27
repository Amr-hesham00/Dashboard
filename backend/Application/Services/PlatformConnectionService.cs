using System.Buffers.Text;
using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using Dashboard.Application.DTOs;
using Dashboard.Application.Helpers;
using Dashboard.Application.Interfaces;
using Dashboard.Application.Interfaces.Services;
using Dashboard.Domain.Entities;
using Dashboard.Domain.Enums;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Dashboard.Application.Services;

/// <summary>
/// Centralizes platform-independent OAuth connection, token encryption/refresh,
/// account association, and disconnection workflows. Provider-specific OAuth HTTP
/// calls and error mapping are delegated to <see cref="IPlatformOAuthAdapter"/>.
/// </summary>
public sealed class PlatformConnectionService : IPlatformConnectionService
{
    public const int AccessTokenExpiryBufferSeconds = 30;
    public const int DefaultAccessTokenLifetimeSeconds = 3600;
    private static readonly TimeSpan AccessTokenExpiryBuffer = TimeSpan.FromSeconds(AccessTokenExpiryBufferSeconds);

    private readonly IServiceProvider? _serviceProvider;
    private readonly IReadOnlyDictionary<PlatformType, IPlatformOAuthAdapter>? _adaptersByPlatform;
    private readonly IReadOnlyDictionary<PlatformType, IPlatformAdsService>? _adsServicesByPlatform;
    private readonly IUnitOfWork _unitOfWork;
    private readonly IDataProtectionProvider _dataProtectionProvider;
    private readonly OAuthStateStore _stateStore;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<PlatformConnectionService> _logger;
    private readonly ConcurrentDictionary<string, IDataProtector> _protectors = new(StringComparer.Ordinal);

    public PlatformConnectionService(
        IServiceProvider serviceProvider,
        IUnitOfWork unitOfWork,
        IDataProtectionProvider dataProtectionProvider,
        OAuthStateStore stateStore,
        TimeProvider timeProvider,
        ILogger<PlatformConnectionService> logger)
    {
        _serviceProvider = serviceProvider ?? throw new ArgumentNullException(nameof(serviceProvider));
        _unitOfWork = unitOfWork ?? throw new ArgumentNullException(nameof(unitOfWork));
        _dataProtectionProvider = dataProtectionProvider ?? throw new ArgumentNullException(nameof(dataProtectionProvider));
        _stateStore = stateStore ?? throw new ArgumentNullException(nameof(stateStore));
        _timeProvider = timeProvider ?? throw new ArgumentNullException(nameof(timeProvider));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    private PlatformConnectionService(
        IReadOnlyDictionary<PlatformType, IPlatformOAuthAdapter> adaptersByPlatform,
        IReadOnlyDictionary<PlatformType, IPlatformAdsService>? adsServicesByPlatform,
        IUnitOfWork unitOfWork,
        IDataProtectionProvider dataProtectionProvider,
        OAuthStateStore stateStore,
        TimeProvider timeProvider,
        ILogger<PlatformConnectionService> logger)
    {
        _adaptersByPlatform = adaptersByPlatform;
        _adsServicesByPlatform = adsServicesByPlatform;
        _unitOfWork = unitOfWork ?? throw new ArgumentNullException(nameof(unitOfWork));
        _dataProtectionProvider = dataProtectionProvider ?? throw new ArgumentNullException(nameof(dataProtectionProvider));
        _stateStore = stateStore ?? throw new ArgumentNullException(nameof(stateStore));
        _timeProvider = timeProvider ?? throw new ArgumentNullException(nameof(timeProvider));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    /// <summary>
    /// Creates a <see cref="PlatformConnectionService"/> bound to an explicit set of OAuth adapters
    /// and optional platform ads services (useful for unit tests without building a full DI container).
    /// </summary>
    public static PlatformConnectionService CreateWithAdapters(
        IEnumerable<IPlatformOAuthAdapter> adapters,
        IUnitOfWork unitOfWork,
        IDataProtectionProvider dataProtectionProvider,
        OAuthStateStore stateStore,
        TimeProvider timeProvider,
        ILogger<PlatformConnectionService> logger,
        IEnumerable<IPlatformAdsService>? adsServices = null)
    {
        ArgumentNullException.ThrowIfNull(adapters);

        var map = new Dictionary<PlatformType, IPlatformOAuthAdapter>();
        foreach (var adapter in adapters)
        {
            if (adapter is null)
                continue;
            map[adapter.PlatformType] = adapter;
        }

        Dictionary<PlatformType, IPlatformAdsService>? adsMap = null;
        if (adsServices is not null)
        {
            adsMap = new Dictionary<PlatformType, IPlatformAdsService>();
            foreach (var service in adsServices)
            {
                if (service is null)
                    continue;
                adsMap[service.PlatformType] = service;
            }
        }

        return new PlatformConnectionService(
            map,
            adsMap,
            unitOfWork,
            dataProtectionProvider,
            stateStore,
            timeProvider,
            logger);
    }

    public async Task<PlatformOAuthStartResult> StartAuthorizationAsync(
        PlatformType platformType,
        string userId,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(userId))
            throw new ArgumentException("A Dashboard user ID is required.", nameof(userId));

        var adapter = ResolveAdapter(platformType);

        // Prevent reconnecting if the user already has an active, valid connection
        var existing = await _unitOfWork.OAuthConnection.GetByUserAndPlatformAsync(userId, platformType);
        if (HasValidStoredConnection(existing, adapter))
        {
            _logger.LogWarning(
                "User {UserId} already has a valid {PlatformType} connection. Reconnecting is prevented.",
                userId,
                platformType);
            return PlatformOAuthStartResult.AlreadyConnectedResult();
        }

        string? codeVerifier = null;
        string? codeChallenge = null;
        string? codeChallengeMethod = null;

        if (adapter.UsesPkce)
        {
            codeVerifier = Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(32));
            codeChallenge = Base64Url.EncodeToString(SHA256.HashData(Encoding.ASCII.GetBytes(codeVerifier)));
            codeChallengeMethod = "S256";
        }

        var state = _stateStore.Create(platformType, userId, codeVerifier);
        var url = adapter.BuildAuthorizationUrl(
            new OAuthAuthorizationUrlRequest(state, codeChallenge, codeChallengeMethod));

        _logger.LogInformation("{PlatformType} OAuth authorization started for user {UserId}.", platformType, userId);
        return PlatformOAuthStartResult.Ok(url, state);
    }

    public async Task<OAuthCallbackResult> HandleCallbackAsync(
        PlatformType platformType,
        OAuthCallbackRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        // 1. Validate state first (always consumed, single-use, and bound to expected platform)
        if (string.IsNullOrEmpty(request.State))
        {
            _logger.LogWarning("{PlatformType} OAuth callback rejected: missing state.", platformType);
            return OAuthCallbackResult.Fail(OAuthErrorCodes.InvalidState);
        }

        var pending = _stateStore.Consume(request.State, platformType);
        if (pending is null)
        {
            _logger.LogWarning(
                "{PlatformType} OAuth callback rejected: unknown, expired, cross-platform, or reused state.",
                platformType);
            return OAuthCallbackResult.Fail(OAuthErrorCodes.InvalidState);
        }

        var adapter = ResolveAdapter(platformType);

        // 2. If the browser-binding cookie is present, verify it matches the state
        if (!string.IsNullOrEmpty(request.BrowserState) && !FixedTimeEquals(request.State, request.BrowserState))
        {
            _logger.LogWarning(
                "{PlatformType} OAuth callback rejected for user {UserId}: state not bound to this browser.",
                platformType,
                pending.UserId);
            return OAuthCallbackResult.Fail(OAuthErrorCodes.InvalidState);
        }

        var userId = pending.UserId; // identity comes only from the server-side transaction

        // Prevent reconnecting if user already has an active, valid connection
        var existing = await _unitOfWork.OAuthConnection.GetByUserAndPlatformAsync(userId, platformType);
        if (HasValidStoredConnection(existing, adapter))
        {
            _logger.LogWarning(
                "{PlatformType} OAuth callback rejected: user {UserId} already has a valid connection.",
                platformType,
                userId);
            return OAuthCallbackResult.Fail(OAuthErrorCodes.AlreadyConnected);
        }

        // 3. Provider returned an error (e.g. access_denied)
        if (!string.IsNullOrEmpty(request.Error))
        {
            var errorCode = adapter.MapAuthorizationError(request.Error);
            _logger.LogWarning(
                "{PlatformType} OAuth authorization returned error {ErrorCode} for user {UserId}.",
                platformType,
                errorCode,
                userId);
            return OAuthCallbackResult.Fail(errorCode);
        }

        if (string.IsNullOrEmpty(request.Code))
        {
            _logger.LogWarning("{PlatformType} OAuth callback for user {UserId} had no authorization code.", platformType, userId);
            return OAuthCallbackResult.Fail(OAuthErrorCodes.InvalidRequest);
        }

        // 4. Exchange the code via the provider adapter
        var exchangeResult = await adapter.ExchangeCodeAsync(
            new OAuthCodeExchangeRequest(request.Code, pending.CodeVerifier, userId),
            cancellationToken);

        if (!exchangeResult.Success || exchangeResult.Tokens is null)
            return OAuthCallbackResult.Fail(exchangeResult.ErrorCode ?? OAuthErrorCodes.AuthorizationFailed);

        var tokens = exchangeResult.Tokens;

        // 5. Granular consent: verify all required scopes were granted when scope info is returned
        if (adapter.RequiredScopes.Count > 0 && tokens.Scope != null)
        {
            var grantedScopes = tokens.Scope.Split(new[] { ' ', ',' }, StringSplitOptions.RemoveEmptyEntries);
            foreach (var requiredScope in adapter.RequiredScopes)
            {
                if (!grantedScopes.Contains(requiredScope, StringComparer.Ordinal))
                {
                    _logger.LogWarning(
                        "{PlatformType} OAuth for user {UserId}: required scope was not granted.",
                        platformType,
                        userId);
                    return OAuthCallbackResult.Fail(OAuthErrorCodes.ScopeNotGranted);
                }
            }
        }

        // 6. Encrypt and persist connection
        return await SaveConnectionAsync(platformType, adapter, userId, tokens);
    }

    public async Task<PlatformOAuthCredentialsResult> GetValidCredentialsAsync(
        PlatformType platformType,
        string userId,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(userId))
            throw new ArgumentException("A Dashboard user ID is required.", nameof(userId));

        var adapter = ResolveAdapter(platformType);
        var protector = GetProtector(adapter);

        var connection = await _unitOfWork.OAuthConnection.GetByUserAndPlatformAsync(userId, platformType);
        if (!HasStoredToken(connection, adapter))
        {
            return PlatformOAuthCredentialsResult.Fail(OAuthErrorCodes.NotConnected);
        }

        string? refreshToken = null;
        string? accessToken = null;
        try
        {
            if (!string.IsNullOrEmpty(connection!.RefreshTokenEncrypted))
            {
                refreshToken = protector.Unprotect(connection.RefreshTokenEncrypted);
            }

            if (!string.IsNullOrEmpty(connection.AccessTokenEncrypted))
            {
                accessToken = protector.Unprotect(connection.AccessTokenEncrypted);
            }
        }
        catch (CryptographicException)
        {
            _logger.LogWarning("Failed to decrypt stored {PlatformType} OAuth tokens for user {UserId}.", platformType, userId);
            return PlatformOAuthCredentialsResult.Fail(OAuthErrorCodes.InvalidGrant);
        }

        var now = _timeProvider.GetUtcNow();

        // If access token is still valid (with configured safety buffer), reuse it directly
        if (!string.IsNullOrEmpty(accessToken) &&
            connection.AccessTokenExpiresAt > now.Add(AccessTokenExpiryBuffer))
        {
            return PlatformOAuthCredentialsResult.Ok(
                connection.Id,
                accessToken,
                refreshToken,
                connection.AccessTokenExpiresAt);
        }

        if (!adapter.SupportsRefreshToken || string.IsNullOrEmpty(refreshToken))
        {
            return PlatformOAuthCredentialsResult.Fail(OAuthErrorCodes.InvalidGrant);
        }

        // Refresh the expired access token using the stored refresh token
        var refreshResult = await adapter.RefreshTokenAsync(
            new OAuthTokenRefreshRequest(refreshToken, userId),
            cancellationToken);

        if (!refreshResult.Success || refreshResult.Tokens is null || string.IsNullOrEmpty(refreshResult.Tokens.AccessToken))
        {
            return PlatformOAuthCredentialsResult.Fail(refreshResult.ErrorCode ?? OAuthErrorCodes.AuthorizationFailed);
        }

        var refreshedTokens = refreshResult.Tokens;
        var expiresIn = refreshedTokens.ExpiresInSeconds > 0
            ? refreshedTokens.ExpiresInSeconds
            : DefaultAccessTokenLifetimeSeconds;

        connection.AccessTokenEncrypted = protector.Protect(refreshedTokens.AccessToken);
        connection.AccessTokenExpiresAt = now.AddSeconds(expiresIn);
        connection.UpdatedAt = now;

        if (!string.IsNullOrEmpty(refreshedTokens.RefreshToken))
        {
            refreshToken = refreshedTokens.RefreshToken;
            connection.RefreshTokenEncrypted = protector.Protect(refreshToken);
        }

        _unitOfWork.OAuthConnection.Update(connection);
        await _unitOfWork.Complete();

        _logger.LogInformation("Refreshed expired {PlatformType} OAuth access token for user {UserId}.", platformType, userId);

        return PlatformOAuthCredentialsResult.Ok(
            connection.Id,
            refreshedTokens.AccessToken,
            refreshToken,
            connection.AccessTokenExpiresAt);
    }

    public async Task<bool> DisconnectAsync(
        PlatformType platformType,
        string userId,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(userId))
            throw new ArgumentException("A Dashboard user ID is required.", nameof(userId));

        var adapter = ResolveAdapter(platformType);

        var connection = await _unitOfWork.OAuthConnection.GetByUserAndPlatformAsync(userId, platformType);
        if (connection is null)
        {
            _logger.LogInformation(
                "{PlatformType} disconnect requested for user {UserId}, but no active connection exists.",
                platformType,
                userId);
            return false;
        }

        if (adapter.SupportsRevocation)
        {
            await RevokeTokenBestEffortAsync(adapter, connection, userId, cancellationToken);
        }

        // Unlink any platforms associated with this connection
        var linkedPlatforms = await _unitOfWork.Platform.GetByOAuthConnectionIdAsync(connection.Id);
        if (linkedPlatforms is { Count: > 0 })
        {
            foreach (var platform in linkedPlatforms)
            {
                platform.OAuthConnectionId = null;
                platform.Status = PlatformStatus.NotConnected;
                _unitOfWork.Platform.Update(platform);
            }
        }

        _unitOfWork.OAuthConnection.Delete(connection);
        await _unitOfWork.Complete();

        _logger.LogInformation("{PlatformType} connection disconnected and removed for user {UserId}.", platformType, userId);
        return true;
    }

    public async Task<OAuthConnection?> GetConnectionAsync(
        PlatformType platformType,
        string userId,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(userId))
            throw new ArgumentException("A Dashboard user ID is required.", nameof(userId));

        var adapter = ResolveAdapter(platformType);
        var connection = await _unitOfWork.OAuthConnection.GetByUserAndPlatformAsync(userId, platformType);
        return HasValidStoredConnection(connection, adapter) ? connection : null;
    }

    public async Task<IReadOnlyList<Platform>> GetLinkedPlatformsAsync(
        PlatformType platformType,
        string userId,
        CancellationToken cancellationToken = default)
    {
        var connection = await GetConnectionAsync(platformType, userId, cancellationToken);
        if (connection is null)
            return Array.Empty<Platform>();

        var linked = await _unitOfWork.Platform.GetByOAuthConnectionIdAsync(connection.Id);
        return linked
            .Where(p => p.PlatformType == platformType &&
                        p.Status == PlatformStatus.Connected &&
                        !string.IsNullOrEmpty(p.ExternalAccountId))
            .ToList();
    }

    public async Task<PlatformAccountAssociationResult> AssociateAccountWithClientAsync(
        PlatformAccountAssociationRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        if (string.IsNullOrWhiteSpace(request.UserId))
            throw new ArgumentException("A Dashboard user ID is required.", nameof(request));

        if (string.IsNullOrWhiteSpace(request.ExternalAccountId))
        {
            return PlatformAccountAssociationResult.Fail(
                OAuthErrorCodes.InvalidRequest,
                "An external account ID is required.");
        }

        var client = await _unitOfWork.Client.GetById(request.ClientId);
        if (client is null)
        {
            return PlatformAccountAssociationResult.Fail(
                OAuthErrorCodes.ClientNotFound,
                OAuthErrorCodes.GetUserMessage(OAuthErrorCodes.ClientNotFound));
        }

        if (!string.Equals(client.ManagerId, request.UserId, StringComparison.Ordinal))
        {
            _logger.LogWarning(
                "User {UserId} attempted to associate a {PlatformType} account with unauthorized Client {ClientId} (owned by {ManagerId}).",
                request.UserId,
                request.PlatformType,
                client.Id,
                client.ManagerId);
            return PlatformAccountAssociationResult.Fail(
                OAuthErrorCodes.UnauthorizedClient,
                OAuthErrorCodes.GetUserMessage(OAuthErrorCodes.UnauthorizedClient));
        }

        // Enforce permanent one-to-one association between Client and its original platform account
        var existingClientPlatform = await _unitOfWork.Platform.GetByClientAndTypeAsync(client.Id, request.PlatformType);
        if (!string.IsNullOrWhiteSpace(existingClientPlatform?.ExternalAccountId) &&
            !string.Equals(existingClientPlatform.ExternalAccountId, request.ExternalAccountId, StringComparison.Ordinal))
        {
            return PlatformAccountAssociationResult.Fail(
                OAuthErrorCodes.AccountAssociationImmutable,
                OAuthErrorCodes.GetUserMessage(OAuthErrorCodes.AccountAssociationImmutable));
        }

        var connection = await GetConnectionAsync(request.PlatformType, request.UserId, cancellationToken);
        if (connection is null)
        {
            return PlatformAccountAssociationResult.Fail(
                OAuthErrorCodes.NotConnected,
                OAuthErrorCodes.GetUserMessage(OAuthErrorCodes.NotConnected));
        }

        var existingByAccountId = await _unitOfWork.Platform.GetByExternalAccountIdAsync(
            request.PlatformType,
            request.ExternalAccountId);

        if (existingByAccountId is not null && existingByAccountId.ClientId != client.Id)
        {
            return PlatformAccountAssociationResult.Fail(
                OAuthErrorCodes.AccountAlreadyLinked,
                OAuthErrorCodes.GetUserMessage(OAuthErrorCodes.AccountAlreadyLinked));
        }

        if (!Enum.TryParse<Currency>(request.CurrencyCode, ignoreCase: true, out var currency))
        {
            return PlatformAccountAssociationResult.Fail(
                OAuthErrorCodes.UnsupportedCurrency,
                OAuthErrorCodes.GetUserMessage(OAuthErrorCodes.UnsupportedCurrency));
        }

        var platform = existingClientPlatform;
        if (platform is null)
        {
            platform = new Platform
            {
                ClientId = client.Id,
                PlatformType = request.PlatformType,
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
        platform.ExternalAccountId = request.ExternalAccountId;
        platform.AccountName = request.AccountName;
        platform.ManagerAccountId = request.ManagerAccountId;
        platform.TimeZone = request.TimeZone ?? platform.TimeZone;
        platform.OAuthConnectionId = connection.Id;

        if (!string.IsNullOrWhiteSpace(request.ClientExternalId))
        {
            if (platform.Client is not null)
            {
                platform.Client.ExternalId = request.ClientExternalId;
            }
            else
            {
                client.ExternalId = request.ClientExternalId;
                _unitOfWork.Client.Update(client);
            }
        }

        await _unitOfWork.Complete();

        return PlatformAccountAssociationResult.Ok(
            platform.Id,
            connection.Id,
            $"{request.PlatformType} account associated with client successfully.");
    }

    public async Task<PlatformClientDisconnectResult> DisconnectClientAccountAsync(
        PlatformType platformType,
        string userId,
        int clientId,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(userId))
            throw new ArgumentException("A Dashboard user ID is required.", nameof(userId));

        var client = await _unitOfWork.Client.GetById(clientId);
        if (client is null)
        {
            return PlatformClientDisconnectResult.Fail(
                clientId,
                OAuthErrorCodes.ClientNotFound,
                OAuthErrorCodes.GetUserMessage(OAuthErrorCodes.ClientNotFound));
        }

        if (!string.Equals(client.ManagerId, userId, StringComparison.Ordinal))
        {
            return PlatformClientDisconnectResult.Fail(
                clientId,
                OAuthErrorCodes.UnauthorizedClient,
                OAuthErrorCodes.GetUserMessage(OAuthErrorCodes.UnauthorizedClient));
        }

        var platform = await _unitOfWork.Platform.GetByClientAndTypeAsync(client.Id, platformType);
        if (platform is not null)
        {
            platform.Status = PlatformStatus.NotConnected;
            platform.OAuthConnectionId = null;
            _unitOfWork.Platform.Update(platform);
            await _unitOfWork.Complete();
        }

        return PlatformClientDisconnectResult.Ok(
            client.Id,
            $"{platformType} account disconnected from '{client.CompanyName}'.");
    }

    public async Task<PlatformAccountDiscoveryResult> DiscoverAccessibleAccountsAsync(
        PlatformType platformType,
        string userId,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(userId))
            throw new ArgumentException("A Dashboard user ID is required.", nameof(userId));

        var adsService = ResolveAdsService(platformType);

        var credentials = await GetValidCredentialsAsync(platformType, userId, cancellationToken);
        if (!credentials.Success || !adsService.HasRequiredCredentials(credentials))
        {
            var errCode = credentials.ErrorCode ?? OAuthErrorCodes.NotConnected;
            _logger.LogWarning(
                "{PlatformType} account discovery failed for user {UserId} due to credential error {ErrorCode}.",
                platformType, userId, errCode);
            return new PlatformAccountDiscoveryResult
            {
                Success = false,
                Connected = errCode != OAuthErrorCodes.NotConnected,
                ErrorCode = errCode,
                Message = adsService.GetUserErrorMessage(errCode)
            };
        }

        IReadOnlyList<CanonicalDiscoveredAccount> discovered;
        try
        {
            discovered = await adsService.DiscoverAccessibleAccountsAsync(
                new PlatformAdapterCredentials(credentials.AccessToken, credentials.RefreshToken),
                cancellationToken);
        }
        catch (Exception ex) when (adsService.IsProviderException(ex))
        {
            _logger.LogWarning(ex, "Failed to list accessible {PlatformType} accounts for user {UserId}.", platformType, userId);
            return new PlatformAccountDiscoveryResult
            {
                Success = false,
                Connected = true,
                ErrorCode = OAuthErrorCodes.DiscoveryFailed,
                Message = adsService.GetUserErrorMessage(OAuthErrorCodes.DiscoveryFailed)
            };
        }

        var discoveredById = discovered
            .Where(a => !a.IsManager && a.Level <= 1)
            .ToDictionary(a => a.ExternalAccountId, StringComparer.Ordinal);

        if (credentials.ConnectionId.HasValue)
        {
            var linkedPlatforms = await _unitOfWork.Platform.GetByOAuthConnectionIdAsync(credentials.ConnectionId.Value);
            foreach (var platform in linkedPlatforms)
            {
                if (platform.PlatformType == platformType &&
                    platform.Status == PlatformStatus.Connected &&
                    !string.IsNullOrEmpty(platform.ExternalAccountId) &&
                    discoveredById.TryGetValue(platform.ExternalAccountId, out var item))
                {
                    item.AssociatedClientId = platform.ClientId;
                    item.AssociatedClientName = platform.Client?.CompanyName;
                }
            }
        }

        var accounts = discoveredById.Values
            .OrderBy(a => a.AccountName, StringComparer.OrdinalIgnoreCase)
            .ThenBy(a => a.ExternalAccountId, StringComparer.Ordinal)
            .ToList();

        _logger.LogInformation(
            "Discovered {AdvertiserCount} selectable {PlatformType} advertiser accounts for user {UserId}.",
            accounts.Count,
            platformType,
            userId);

        return new PlatformAccountDiscoveryResult
        {
            Success = true,
            Connected = true,
            Accounts = accounts
        };
    }

    public async Task<PlatformAccountSelectionResult> SelectAndAssociateAccountAsync(
        PlatformType platformType,
        string userId,
        int clientId,
        string rawAccountId,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(userId))
            throw new ArgumentException("A Dashboard user ID is required.", nameof(userId));

        var adsService = ResolveAdsService(platformType);

        var normalizedAccountId = adsService.NormalizeAccountId(rawAccountId);
        if (string.IsNullOrEmpty(normalizedAccountId))
        {
            return PlatformAccountSelectionResult.Fail(
                clientId,
                OAuthErrorCodes.InvalidAccountId,
                adsService.GetUserErrorMessage(OAuthErrorCodes.InvalidAccountId));
        }

        var client = await _unitOfWork.Client.GetById(clientId);
        if (client is null)
        {
            return PlatformAccountSelectionResult.Fail(
                clientId,
                OAuthErrorCodes.ClientNotFound,
                adsService.GetUserErrorMessage(OAuthErrorCodes.ClientNotFound));
        }

        if (!string.Equals(client.ManagerId, userId, StringComparison.Ordinal))
        {
            _logger.LogWarning(
                "User {UserId} attempted to associate a {PlatformType} account with unauthorized Client {ClientId} (owned by {ManagerId}).",
                userId, platformType, client.Id, client.ManagerId);
            return PlatformAccountSelectionResult.Fail(
                clientId,
                OAuthErrorCodes.UnauthorizedClient,
                adsService.GetUserErrorMessage(OAuthErrorCodes.UnauthorizedClient));
        }

        var existingClientPlatform = await _unitOfWork.Platform.GetByClientAndTypeAsync(client.Id, platformType);
        var originalAccountId = adsService.NormalizeAccountId(existingClientPlatform?.ExternalAccountId);
        if (!string.IsNullOrEmpty(originalAccountId) &&
            !string.Equals(originalAccountId, normalizedAccountId, StringComparison.Ordinal))
        {
            return PlatformAccountSelectionResult.Fail(
                clientId,
                OAuthErrorCodes.AccountAssociationImmutable,
                adsService.GetUserErrorMessage(OAuthErrorCodes.AccountAssociationImmutable));
        }

        var connection = await GetConnectionAsync(platformType, userId, cancellationToken);
        if (connection is null)
        {
            return PlatformAccountSelectionResult.Fail(
                clientId,
                OAuthErrorCodes.NotConnected,
                adsService.GetUserErrorMessage(OAuthErrorCodes.NotConnected));
        }

        var discovery = await DiscoverAccessibleAccountsAsync(platformType, userId, cancellationToken);
        if (!discovery.Success)
        {
            var errCode = discovery.ErrorCode ?? OAuthErrorCodes.DiscoveryFailed;
            return PlatformAccountSelectionResult.Fail(
                clientId,
                errCode,
                discovery.Message ?? adsService.GetUserErrorMessage(errCode));
        }

        var matchedAccount = discovery.Accounts
            .FirstOrDefault(a => string.Equals(a.ExternalAccountId, normalizedAccountId, StringComparison.Ordinal));

        if (matchedAccount is null)
        {
            _logger.LogWarning(
                "User {UserId} attempted to associate inaccessible {PlatformType} account {AccountId} with Client {ClientId}.",
                userId, platformType, normalizedAccountId, client.Id);
            return PlatformAccountSelectionResult.Fail(
                clientId,
                OAuthErrorCodes.UnauthorizedAccount,
                adsService.GetUserErrorMessage(OAuthErrorCodes.UnauthorizedAccount));
        }

        var clientExternalId = !string.IsNullOrWhiteSpace(matchedAccount.FormattedAccountId)
            ? matchedAccount.FormattedAccountId
            : adsService.FormatAccountId(matchedAccount.ExternalAccountId);

        var association = await AssociateAccountWithClientAsync(
            new PlatformAccountAssociationRequest(
                platformType,
                userId,
                client.Id,
                matchedAccount.ExternalAccountId,
                matchedAccount.AccountName,
                matchedAccount.CurrencyCode ?? string.Empty,
                matchedAccount.ManagerAccountId,
                TimeZone: matchedAccount.TimeZone,
                ClientExternalId: clientExternalId),
            cancellationToken);

        if (!association.Success || !association.PlatformId.HasValue)
        {
            var errCode = association.ErrorCode ?? OAuthErrorCodes.AuthorizationFailed;
            return PlatformAccountSelectionResult.Fail(
                clientId,
                errCode,
                association.Message ?? adsService.GetUserErrorMessage(errCode));
        }

        var platform = await _unitOfWork.Platform.GetByClientAndTypeAsync(client.Id, platformType);
        var effectiveExternalId = client.ExternalId ?? clientExternalId;

        return new PlatformAccountSelectionResult
        {
            Success = true,
            Message = association.Message ?? $"{platformType} account associated with client successfully.",
            PlatformId = association.PlatformId.Value,
            ClientId = client.Id,
            ClientName = client.CompanyName,
            ExternalId = effectiveExternalId,
            ExternalAccountId = matchedAccount.ExternalAccountId,
            FormattedAccountId = matchedAccount.FormattedAccountId,
            AccountName = matchedAccount.AccountName,
            ManagerAccountId = matchedAccount.ManagerAccountId,
            Currency = platform?.Currency.ToString() ?? matchedAccount.CurrencyCode ?? string.Empty,
            TimeZone = platform?.TimeZone,
            Status = platform?.Status.ToString() ?? PlatformStatus.Connected.ToString(),
            OAuthConnectionId = association.OAuthConnectionId ?? connection.Id,
            LastSyncedAt = platform?.LastSyncedAt,
            LastBackfillAt = platform?.LastBackfillAt
        };
    }

    public string FormatAccountId(PlatformType platformType, string accountId)
    {
        var adsService = TryResolveAdsService(platformType);
        return adsService is not null ? adsService.FormatAccountId(accountId) : accountId;
    }

    private IPlatformAdsService ResolveAdsService(PlatformType platformType) =>
        TryResolveAdsService(platformType)
        ?? throw new NotSupportedException($"No platform ads service is registered for platform '{platformType}'.");

    private IPlatformAdsService? TryResolveAdsService(PlatformType platformType)
    {
        if (_adsServicesByPlatform is not null && _adsServicesByPlatform.TryGetValue(platformType, out var registered))
            return registered;

        return _serviceProvider?.GetKeyedService<IPlatformAdsService>(platformType);
    }

    private IPlatformOAuthAdapter ResolveAdapter(PlatformType platformType)
    {
        if (_adaptersByPlatform is not null && _adaptersByPlatform.TryGetValue(platformType, out var registered))
            return registered;

        var keyed = _serviceProvider?.GetKeyedService<IPlatformOAuthAdapter>(platformType);
        if (keyed is not null)
            return keyed;

        throw new NotSupportedException($"No OAuth adapter is registered for platform '{platformType}'.");
    }

    private IDataProtector GetProtector(IPlatformOAuthAdapter adapter) =>
        _protectors.GetOrAdd(
            adapter.TokenProtectionPurpose,
            purpose => _dataProtectionProvider.CreateProtector(purpose));

    private static bool HasStoredToken(OAuthConnection? connection, IPlatformOAuthAdapter adapter)
    {
        if (connection is null)
            return false;

        return adapter.RequiresRefreshTokenOnConnect
            ? !string.IsNullOrEmpty(connection.RefreshTokenEncrypted)
            : !string.IsNullOrEmpty(connection.AccessTokenEncrypted);
    }

    private bool HasValidStoredConnection(OAuthConnection? connection, IPlatformOAuthAdapter adapter)
    {
        if (!HasStoredToken(connection, adapter))
            return false;

        if (!adapter.SupportsRefreshToken &&
            connection!.AccessTokenExpiresAt <= _timeProvider.GetUtcNow().Add(AccessTokenExpiryBuffer))
        {
            return false;
        }

        return true;
    }

    private async Task RevokeTokenBestEffortAsync(
        IPlatformOAuthAdapter adapter,
        OAuthConnection connection,
        string userId,
        CancellationToken cancellationToken)
    {
        var protector = GetProtector(adapter);
        string? tokenToRevoke = null;
        try
        {
            var encryptedToken = !string.IsNullOrEmpty(connection.RefreshTokenEncrypted)
                ? connection.RefreshTokenEncrypted
                : connection.AccessTokenEncrypted;

            if (!string.IsNullOrEmpty(encryptedToken))
            {
                tokenToRevoke = protector.Unprotect(encryptedToken);
            }
        }
        catch (CryptographicException)
        {
            _logger.LogWarning(
                "Could not decrypt stored {PlatformType} token for revocation for user {UserId}; proceeding with local deletion.",
                adapter.PlatformType,
                userId);
            return;
        }

        if (string.IsNullOrEmpty(tokenToRevoke))
            return;

        await adapter.RevokeTokenAsync(new OAuthTokenRevocationRequest(tokenToRevoke, userId), cancellationToken);
    }

    private async Task<OAuthCallbackResult> SaveConnectionAsync(
        PlatformType platformType,
        IPlatformOAuthAdapter adapter,
        string userId,
        OAuthTokenSet tokens)
    {
        var protector = GetProtector(adapter);
        var now = _timeProvider.GetUtcNow();
        var existing = await _unitOfWork.OAuthConnection.GetByUserAndPlatformAsync(userId, platformType);
        bool hasNewRefreshToken = !string.IsNullOrEmpty(tokens.RefreshToken);

        if (existing is null)
        {
            if (adapter.RequiresRefreshTokenOnConnect && !hasNewRefreshToken)
            {
                // Without a refresh token the connection cannot be renewed – do not report success
                _logger.LogWarning(
                    "{PlatformType} OAuth for user {UserId}: no refresh token returned for a new connection.",
                    platformType,
                    userId);
                return OAuthCallbackResult.Fail(OAuthErrorCodes.MissingRefreshToken);
            }

            await _unitOfWork.OAuthConnection.Create(new OAuthConnection
            {
                UserId = userId,
                PlatformType = platformType,
                AccessTokenEncrypted = protector.Protect(tokens.AccessToken),
                RefreshTokenEncrypted = hasNewRefreshToken
                    ? protector.Protect(tokens.RefreshToken!)
                    : string.Empty,
                AccessTokenExpiresAt = now.AddSeconds(tokens.ExpiresInSeconds),
                Scopes = tokens.Scope,
                CreatedAt = now,
                UpdatedAt = now
            });
        }
        else
        {
            existing.AccessTokenEncrypted = protector.Protect(tokens.AccessToken);
            existing.AccessTokenExpiresAt = now.AddSeconds(tokens.ExpiresInSeconds);
            existing.Scopes = tokens.Scope ?? existing.Scopes;
            existing.UpdatedAt = now;

            // Preserve stored refresh token if provider omits it on re-authorization
            if (hasNewRefreshToken)
                existing.RefreshTokenEncrypted = protector.Protect(tokens.RefreshToken!);

            _unitOfWork.OAuthConnection.Update(existing);
        }

        await _unitOfWork.Complete();

        _logger.LogInformation(
            "{PlatformType} OAuth connection saved for user {UserId} (new refresh token: {HasNewRefreshToken}).",
            platformType,
            userId,
            hasNewRefreshToken);

        return OAuthCallbackResult.Ok();
    }

    private static bool FixedTimeEquals(string expected, string? actual)
    {
        if (string.IsNullOrEmpty(actual))
            return false;

        return CryptographicOperations.FixedTimeEquals(
            Encoding.UTF8.GetBytes(expected),
            Encoding.UTF8.GetBytes(actual));
    }
}
