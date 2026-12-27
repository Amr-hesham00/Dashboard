using Dashboard.Application.DTOs;
using Dashboard.Application.Helpers;
using Dashboard.Application.Interfaces;
using Dashboard.Application.Interfaces.Services;
using Dashboard.Domain.Entities;
using Dashboard.Domain.Enums;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Dashboard.Application.Services;

/// <summary>
/// Central platform-independent synchronization orchestrator.
/// Resolves platform-specific <see cref="IPlatformAdsService"/> implementations via
/// .NET 9 Keyed DI using <see cref="PlatformType"/>, and reuses the extracted
/// <see cref="SyncWindowPlanner"/>, <see cref="SyncRetryHelper"/>,
/// <see cref="SyncGapHelper"/>, and <see cref="PlatformSyncPersister"/> components.
/// </summary>
public sealed class PlatformSyncService : IPlatformSyncService
{
    private readonly IServiceProvider? _serviceProvider;
    private readonly IReadOnlyDictionary<PlatformType, IPlatformAdsService>? _adsServicesByPlatform;
    private readonly IPlatformConnectionService _connectionService;
    private readonly IUnitOfWork _unitOfWork;
    private readonly PlatformSyncPersister _persister;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<PlatformSyncService> _logger;

    public PlatformSyncService(
        IServiceProvider serviceProvider,
        IPlatformConnectionService connectionService,
        IUnitOfWork unitOfWork,
        PlatformSyncPersister persister,
        TimeProvider timeProvider,
        ILogger<PlatformSyncService> logger)
    {
        _serviceProvider = serviceProvider ?? throw new ArgumentNullException(nameof(serviceProvider));
        _connectionService = connectionService ?? throw new ArgumentNullException(nameof(connectionService));
        _unitOfWork = unitOfWork ?? throw new ArgumentNullException(nameof(unitOfWork));
        _persister = persister ?? throw new ArgumentNullException(nameof(persister));
        _timeProvider = timeProvider ?? throw new ArgumentNullException(nameof(timeProvider));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    private PlatformSyncService(
        IReadOnlyDictionary<PlatformType, IPlatformAdsService> adsServicesByPlatform,
        IPlatformConnectionService connectionService,
        IUnitOfWork unitOfWork,
        PlatformSyncPersister persister,
        TimeProvider timeProvider,
        ILogger<PlatformSyncService> logger)
    {
        _adsServicesByPlatform = adsServicesByPlatform;
        _connectionService = connectionService ?? throw new ArgumentNullException(nameof(connectionService));
        _unitOfWork = unitOfWork ?? throw new ArgumentNullException(nameof(unitOfWork));
        _persister = persister ?? throw new ArgumentNullException(nameof(persister));
        _timeProvider = timeProvider ?? throw new ArgumentNullException(nameof(timeProvider));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    /// <summary>
    /// Creates a <see cref="PlatformSyncService"/> bound to an explicit set of platform ads services
    /// (useful for unit tests without building a full DI container).
    /// </summary>
    public static PlatformSyncService CreateWithServices(
        IEnumerable<IPlatformAdsService> platformAdsServices,
        IPlatformConnectionService connectionService,
        IUnitOfWork unitOfWork,
        PlatformSyncPersister persister,
        TimeProvider timeProvider,
        ILogger<PlatformSyncService> logger)
    {
        ArgumentNullException.ThrowIfNull(platformAdsServices);

        var map = new Dictionary<PlatformType, IPlatformAdsService>();
        foreach (var service in platformAdsServices)
        {
            if (service is null)
                continue;
            map[service.PlatformType] = service;
        }

        return new PlatformSyncService(
            map,
            connectionService,
            unitOfWork,
            persister,
            timeProvider,
            logger);
    }

    public Task<PlatformSyncResultDto> SynchronizePlatformAsync(
        int platformId,
        CancellationToken cancellationToken = default) =>
        SynchronizePlatformAsync(0, platformId, expectedPlatformType: null, cancellationToken);

    public Task<PlatformSyncResultDto> SynchronizePlatformAsync(
        int clientId,
        int platformId,
        CancellationToken cancellationToken = default) =>
        SynchronizePlatformAsync(clientId, platformId, expectedPlatformType: null, cancellationToken);

    public async Task<PlatformSyncResultDto> SynchronizePlatformAsync(
        int clientId,
        int platformId,
        PlatformType? expectedPlatformType,
        CancellationToken cancellationToken = default)
    {
        // 1. Verify platform exists, belongs to the specified client, and is connected
        var platform = await _unitOfWork.Platform.GetByIdWithDetailsAsync(platformId)
                       ?? await _unitOfWork.Platform.GetById(platformId);

        if (platform is null)
        {
            var fallbackType = expectedPlatformType ?? PlatformType.GoogleAds;
            return PlatformSyncResultDto.Fail(
                platformId,
                clientId,
                fallbackType,
                OAuthErrorCodes.PlatformNotFound,
                OAuthErrorCodes.GetUserMessage(OAuthErrorCodes.PlatformNotFound));
        }

        if (clientId > 0 && platform.ClientId != clientId)
        {
            _logger.LogWarning(
                "Platform {PlatformId} does not belong to Client {ClientId} (belongs to Client {OwnerClientId}).",
                platformId, clientId, platform.ClientId);
            return PlatformSyncResultDto.Fail(
                platformId,
                clientId,
                expectedPlatformType ?? platform.PlatformType,
                OAuthErrorCodes.UnauthorizedClient,
                OAuthErrorCodes.GetUserMessage(OAuthErrorCodes.UnauthorizedClient));
        }

        if (expectedPlatformType.HasValue && platform.PlatformType != expectedPlatformType.Value)
        {
            return PlatformSyncResultDto.Fail(
                platform.Id,
                platform.ClientId,
                platform.PlatformType,
                OAuthErrorCodes.PlatformNotConnected,
                OAuthErrorCodes.GetUserMessage(OAuthErrorCodes.PlatformNotConnected));
        }

        if (platform.Status != PlatformStatus.Connected)
        {
            return PlatformSyncResultDto.Fail(
                platform.Id,
                platform.ClientId,
                platform.PlatformType,
                OAuthErrorCodes.PlatformNotConnected,
                OAuthErrorCodes.GetUserMessage(OAuthErrorCodes.PlatformNotConnected));
        }

        var adapter = TryResolveAdsService(platform.PlatformType);
        if (adapter is null)
        {
            return PlatformSyncResultDto.Fail(
                platform.Id,
                platform.ClientId,
                platform.PlatformType,
                OAuthErrorCodes.UnsupportedPlatform,
                $"No platform ads service is registered for platform '{platform.PlatformType}'.");
        }

        if (!adapter.SupportsSync)
        {
            return PlatformSyncResultDto.Fail(
                platform.Id,
                platform.ClientId,
                platform.PlatformType,
                OAuthErrorCodes.UnsupportedPlatform,
                $"{GetPlatformDisplayName(platform.PlatformType)} synchronization is not yet supported.");
        }

        var syncPolicy = adapter.SyncPolicy ?? PlatformSyncPolicy.Default;

        var externalAccountId = adapter.NormalizeAccountId(platform.ExternalAccountId);
        if (string.IsNullOrEmpty(externalAccountId))
        {
            return await MarkPlatformSyncFailedAsync(
                platform,
                OAuthErrorCodes.InvalidAccountId,
                adapter.GetUserErrorMessage(OAuthErrorCodes.InvalidAccountId));
        }

        // 2. Atomic cross-instance concurrency protection via LastSyncStatus + lease expiration + ownership token
        var lockNow = _timeProvider.GetUtcNow();
        var lockExpiresAt = lockNow + syncPolicy.SyncLockDuration;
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
                OAuthErrorCodes.SyncAlreadyInProgress,
                adapter.GetUserErrorMessage(OAuthErrorCodes.SyncAlreadyInProgress),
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
                    OAuthErrorCodes.NotConnected,
                    adapter.GetUserErrorMessage(OAuthErrorCodes.NotConnected),
                    lockToken: lockToken);
            }

            var credentials = await _connectionService.GetValidCredentialsAsync(
                platform.PlatformType,
                userId,
                cancellationToken);

            if (!credentials.Success || !adapter.HasRequiredCredentials(credentials))
            {
                var errCode = credentials.ErrorCode ?? OAuthErrorCodes.AuthorizationFailed;
                _logger.LogWarning(
                    "{PlatformType} sync failed for Platform {PlatformId} (Client {ClientId}) due to credential error {ErrorCode}.",
                    platform.PlatformType, platform.Id, platform.ClientId, errCode);
                return await MarkPlatformSyncFailedAsync(
                    platform,
                    errCode,
                    adapter.GetUserErrorMessage(errCode),
                    lockToken: lockToken);
            }

            var managerAccountId = adapter.NormalizeAccountId(platform.ManagerAccountId);
            var accountContext = new PlatformSyncAccountContext(
                externalAccountId,
                managerAccountId,
                new PlatformAdapterCredentials(credentials.AccessToken, credentials.RefreshToken),
                platform.Client?.BusinessModel);

            // 4. Retrieve account metadata and campaign hierarchy (with provider-classified transient retry)
            CanonicalAccountMetadata? accountMetadata;
            IReadOnlyList<CanonicalCampaignRecord> canonicalCampaigns;
            IReadOnlyList<CanonicalAdSetRecord> canonicalAdSets;
            IReadOnlyList<CanonicalAdRecord> canonicalAds;
            IReadOnlyList<CanonicalAssetGroupRecord> canonicalAssetGroups = Array.Empty<CanonicalAssetGroupRecord>();

            try
            {
                accountMetadata = await ExecuteWithRetryAsync(
                    ct => adapter.GetAccountMetadataAsync(accountContext, ct),
                    adapter,
                    externalAccountId,
                    "GetAccountMetadata",
                    syncPolicy,
                    cancellationToken);

                canonicalCampaigns = await ExecuteWithRetryAsync(
                    ct => adapter.GetCampaignsAsync(accountContext, ct),
                    adapter,
                    externalAccountId,
                    "GetCampaigns",
                    syncPolicy,
                    cancellationToken) ?? Array.Empty<CanonicalCampaignRecord>();

                canonicalAdSets = await ExecuteWithRetryAsync(
                    ct => adapter.GetAdSetsAsync(accountContext, ct),
                    adapter,
                    externalAccountId,
                    "GetAdSets",
                    syncPolicy,
                    cancellationToken) ?? Array.Empty<CanonicalAdSetRecord>();

                canonicalAds = await ExecuteWithRetryAsync(
                    ct => adapter.GetAdsAsync(accountContext, ct),
                    adapter,
                    externalAccountId,
                    "GetAds",
                    syncPolicy,
                    cancellationToken) ?? Array.Empty<CanonicalAdRecord>();

                bool hasPMax = canonicalCampaigns.Any(IsPerformanceMaxCampaign);
                if (hasPMax)
                {
                    canonicalAssetGroups = await ExecuteWithRetryAsync(
                        ct => adapter.GetAssetGroupsAsync(accountContext, ct),
                        adapter,
                        externalAccountId,
                        "GetAssetGroups",
                        syncPolicy,
                        cancellationToken) ?? Array.Empty<CanonicalAssetGroupRecord>();
                }
            }
            catch (Exception ex) when (adapter.IsProviderException(ex))
            {
                var errorCode = adapter.ClassifyErrorCode(ex);
                _logger.LogWarning(
                    ex,
                    "Failed to retrieve {PlatformType} account metadata for Platform {PlatformId} (Client {ClientId}, AccountId {AccountId}, ErrorCode {ErrorCode}).",
                    platform.PlatformType, platform.Id, platform.ClientId, externalAccountId, errorCode);
                return await MarkPlatformSyncFailedAsync(
                    platform,
                    errorCode,
                    adapter.GetUserErrorMessage(errorCode),
                    lockToken: lockToken);
            }

            // 5. Calculate date range using the account's timezone, consistent inclusive boundaries,
            //    and the configured automatic recovery limit (recording older missing periods as unrecovered gaps).
            var now = _timeProvider.GetUtcNow();
            var effectiveTimeZone = !string.IsNullOrWhiteSpace(accountMetadata?.TimeZone)
                ? accountMetadata.TimeZone
                : platform.TimeZone;

            var accountToday = SyncWindowPlanner.GetAccountReportingDate(now, effectiveTimeZone, _logger);
            bool isInitialImport = !platform.LastSyncedAt.HasValue;
            bool isBackfillDue = SyncWindowPlanner.IsBackfillDue(
                now,
                platform.LastBackfillAt,
                isInitialImport,
                syncPolicy);

            DateOnly? lastSyncDate = platform.LastSyncedAt.HasValue
                ? SyncWindowPlanner.GetAccountReportingDate(platform.LastSyncedAt.Value, effectiveTimeZone, _logger)
                : null;

            var windowPlan = SyncWindowPlanner.CalculateSyncWindowPlan(
                accountToday,
                lastSyncDate,
                isBackfillDue,
                platform.SyncRangeStartDate,
                platform.LastCompletedChunkEndDate,
                syncPolicy);

            DateOnly startDate = windowPlan.StartDate;

            // 6 & 7. Split reporting date range into consecutive chunks, fetching and persisting each chunk
            // sequentially in its own transaction with durable progress tracking for retry safety.
            var effectiveAccountId = accountMetadata?.ExternalAccountId ?? externalAccountId;
            var formattedExtId = !string.IsNullOrWhiteSpace(accountMetadata?.FormattedExternalId)
                ? accountMetadata.FormattedExternalId
                : adapter.FormatAccountId(effectiveAccountId);
            bool hasPMaxCampaigns = canonicalCampaigns.Any(IsPerformanceMaxCampaign);

            DateOnly effectiveRangeStart = windowPlan.EffectiveRangeStart;

            if (windowPlan.UsedValidCheckpoint)
            {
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

            var chunks = SyncWindowPlanner.BuildDateChunks(windowPlan.ResumeStartDate, accountToday, syncPolicy);

            int campaignsSyncedCount = 0;
            int adSetsSyncedCount = 0;
            int adsSyncedCount = 0;
            int assetGroupsSyncedCount = 0;
            int metricsUpsertedCount = 0;
            bool hierarchyPersistedInThisRun = false;

            foreach (var (chunkStart, chunkEnd) in chunks)
            {
                cancellationToken.ThrowIfCancellationRequested();

                await RenewSyncLockOrThrowAsync(platform, lockToken, syncPolicy, cancellationToken);

                IReadOnlyList<CanonicalDailyMetricRecord> canonicalMetrics;
                IReadOnlyList<CanonicalDailyAssetGroupMetricRecord> canonicalAssetGroupMetrics =
                    Array.Empty<CanonicalDailyAssetGroupMetricRecord>();

                try
                {
                    var fetchedMetrics = await ExecuteWithRetryAsync(
                        ct => adapter.GetDailyMetricsAsync(accountContext, chunkStart, chunkEnd, ct),
                        adapter,
                        externalAccountId,
                        $"GetDailyMetrics[{chunkStart:yyyy-MM-dd}..{chunkEnd:yyyy-MM-dd}]",
                        syncPolicy,
                        cancellationToken);

                    canonicalMetrics = fetchedMetrics is { Count: > 0 }
                        ? fetchedMetrics.Where(m => m.Date >= chunkStart && m.Date <= chunkEnd).ToList()
                        : Array.Empty<CanonicalDailyMetricRecord>();

                    if (hasPMaxCampaigns)
                    {
                        var fetchedAgMetrics = await ExecuteWithRetryAsync(
                            ct => adapter.GetDailyAssetGroupMetricsAsync(accountContext, chunkStart, chunkEnd, ct),
                            adapter,
                            externalAccountId,
                            $"GetDailyAssetGroupMetrics[{chunkStart:yyyy-MM-dd}..{chunkEnd:yyyy-MM-dd}]",
                            syncPolicy,
                            cancellationToken);

                        canonicalAssetGroupMetrics = fetchedAgMetrics is { Count: > 0 }
                            ? fetchedAgMetrics.Where(m => m.Date >= chunkStart && m.Date <= chunkEnd).ToList()
                            : Array.Empty<CanonicalDailyAssetGroupMetricRecord>();
                    }
                }
                catch (Exception ex) when (adapter.IsProviderException(ex))
                {
                    var errorCode = adapter.ClassifyErrorCode(ex);
                    _logger.LogWarning(
                        ex,
                        "Failed to retrieve {PlatformType} daily metrics for Platform {PlatformId} (Client {ClientId}, Range {ChunkStart}..{ChunkEnd}, ErrorCode {ErrorCode}).",
                        platform.PlatformType, platform.Id, platform.ClientId, chunkStart, chunkEnd, errorCode);
                    return await MarkPlatformSyncFailedAsync(
                        platform,
                        errorCode,
                        adapter.GetUserErrorMessage(errorCode),
                        hasPersistedChunks,
                        lockToken);
                }

                int chunkCampaigns = 0;
                int chunkAdSets = 0;
                int chunkAds = 0;
                int chunkAssetGroups = 0;
                int chunkMetricsUpserted = 0;
                bool shouldPersistHierarchy = !hierarchyPersistedInThisRun;

                await _unitOfWork.ExecuteInTransactionAsync(async ct =>
                {
                    ct.ThrowIfCancellationRequested();

                    // Atomically verify and extend lock ownership inside the transaction
                    await RenewSyncLockOrThrowAsync(platform, lockToken, syncPolicy, ct);

                    if (shouldPersistHierarchy)
                    {
                        await _persister.ApplyAccountMetadataAsync(platform, accountMetadata, formattedExtId);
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
            }

            // 8. Update final synchronization metadata ONLY after all required chunks have succeeded
            cancellationToken.ThrowIfCancellationRequested();

            List<UnrecoveredDateGapDto> unrecoveredGaps = new();

            await _unitOfWork.ExecuteInTransactionAsync(async ct =>
            {
                ct.ThrowIfCancellationRequested();

                await RenewSyncLockOrThrowAsync(platform, lockToken, syncPolicy, ct);

                if (!hierarchyPersistedInThisRun)
                {
                    await _persister.ApplyAccountMetadataAsync(platform, accountMetadata, formattedExtId);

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

            var displayPlatformName = GetPlatformDisplayName(platform.PlatformType);

            if (windowPlan.PendingUnrecoveredGaps.Count > 0)
            {
                _logger.LogWarning(
                    "{PlatformName} Platform {PlatformId} (Client {ClientId}) exceeded the {LimitDays}-day automatic recovery limit. Recovered {SyncStart}..{SyncEnd}; recorded unrecovered gap(s): {Gaps}.",
                    displayPlatformName,
                    platform.Id,
                    platform.ClientId,
                    syncPolicy.AutoRecoveryLimitDays,
                    effectiveRangeStart,
                    accountToday,
                    string.Join(", ", windowPlan.PendingUnrecoveredGaps.Select(g => $"{g.StartDate:yyyy-MM-dd}..{g.EndDate:yyyy-MM-dd}")));
            }

            _logger.LogInformation(
                "Successfully synchronized {PlatformName} Platform {PlatformId} for Client {ClientId}: Campaigns={Campaigns}, AdSets={AdSets}, Ads={Ads}, AssetGroups={AssetGroups}, Metrics={Metrics}, Dates={Start}..{End}, TimeZone={TimeZone}, Initial={Initial}, Backfill={Backfill}.",
                displayPlatformName,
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
                CustomerId = externalAccountId,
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
                    ? $"{displayPlatformName} data synchronized for the most recent {syncPolicy.AutoRecoveryLimitDays} days; older missing period recorded as unrecovered gap."
                    : $"{displayPlatformName} data synchronized successfully."
            };
        }
        catch (SyncLockLostException)
        {
            _logger.LogWarning(
                "{PlatformType} synchronization aborted because lock ownership was lost for Platform {PlatformId} (Client {ClientId}).",
                platform.PlatformType,
                platform.Id,
                platform.ClientId);

            return PlatformSyncResultDto.Fail(
                platform.Id,
                platform.ClientId,
                platform.PlatformType,
                OAuthErrorCodes.SyncAlreadyInProgress,
                adapter.GetUserErrorMessage(OAuthErrorCodes.SyncAlreadyInProgress),
                skippedBecauseRunning: true);
        }
        catch (OperationCanceledException)
        {
            _logger.LogWarning(
                "{PlatformType} synchronization was cancelled for Platform {PlatformId} (Client {ClientId}).",
                platform.PlatformType,
                platform.Id,
                platform.ClientId);

            await MarkPlatformSyncFailedAsync(
                platform,
                OAuthErrorCodes.SyncFailed,
                $"{GetPlatformDisplayName(platform.PlatformType)} synchronization was cancelled.",
                hasPersistedChunks,
                lockToken);

            throw;
        }
        catch (Exception ex)
        {
            _logger.LogError(
                ex,
                "Unexpected error during {PlatformType} synchronization for Platform {PlatformId} (Client {ClientId}).",
                platform.PlatformType,
                platform.Id,
                platform.ClientId);

            return await MarkPlatformSyncFailedAsync(
                platform,
                OAuthErrorCodes.SyncFailed,
                adapter.GetUserErrorMessage(OAuthErrorCodes.SyncFailed),
                hasPersistedChunks,
                lockToken);
        }
    }

    private IPlatformAdsService? TryResolveAdsService(PlatformType platformType)
    {
        if (_adsServicesByPlatform is not null && _adsServicesByPlatform.TryGetValue(platformType, out var explicitService))
            return explicitService;

        return _serviceProvider?.GetKeyedService<IPlatformAdsService>(platformType);
    }

    private Task<T> ExecuteWithRetryAsync<T>(
        Func<CancellationToken, Task<T>> operation,
        IPlatformAdsService platformAdsService,
        string accountIdentifier,
        string operationName,
        PlatformSyncPolicy policy,
        CancellationToken cancellationToken) =>
        SyncRetryHelper.ExecuteWithRetryAsync(
            operation,
            platformAdsService.IsTransientException,
            accountIdentifier,
            operationName,
            policy,
            _logger,
            cancellationToken: cancellationToken);

    private async Task RenewSyncLockOrThrowAsync(
        Platform platform,
        Guid lockToken,
        PlatformSyncPolicy policy,
        CancellationToken cancellationToken)
    {
        var newExpiresAt = _timeProvider.GetUtcNow() + policy.SyncLockDuration;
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

    private static bool IsPerformanceMaxCampaign(CanonicalCampaignRecord campaign) =>
        string.Equals(campaign.ChannelType, "PERFORMANCE_MAX", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(campaign.ChannelType, "PerformanceMax", StringComparison.OrdinalIgnoreCase);

    private static string GetPlatformDisplayName(PlatformType platformType) =>
        platformType switch
        {
            PlatformType.GoogleAds => "Google Ads",
            PlatformType.MetaAds => "Meta Ads",
            _ => platformType.ToString()
        };

    private static string Truncate(string value, int maxLength)
    {
        if (string.IsNullOrEmpty(value) || value.Length <= maxLength)
            return value;

        return value[..maxLength];
    }

    private sealed class SyncLockLostException : Exception
    {
        public SyncLockLostException(int platformId)
            : base($"Sync lock for platform '{platformId}' expired or was acquired by another process.")
        {
        }
    }
}

/// <summary>
/// Executes asynchronous synchronization operations with configurable retry attempts
/// for platform-classified transient failures.
/// </summary>
public static class SyncRetryHelper
{
    public static async Task<T> ExecuteWithRetryAsync<T>(
        Func<CancellationToken, Task<T>> operation,
        Func<Exception, bool> isTransientFailure,
        string accountIdentifier,
        string operationName,
        PlatformSyncPolicy? policy = null,
        ILogger? logger = null,
        int? maxAttempts = null,
        TimeSpan? baseDelay = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(operation);
        ArgumentNullException.ThrowIfNull(isTransientFailure);

        var effectivePolicy = policy ?? PlatformSyncPolicy.Default;
        var effectiveMaxAttempts = maxAttempts ?? effectivePolicy.MaxRetryAttempts;
        var effectiveBaseDelay = baseDelay ?? effectivePolicy.RetryBaseDelay;

        if (effectiveMaxAttempts < 1)
            throw new ArgumentOutOfRangeException(nameof(maxAttempts), "Max retry attempts must be at least 1.");

        int attempt = 0;
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            attempt++;
            try
            {
                return await operation(cancellationToken);
            }
            catch (Exception ex) when (attempt < effectiveMaxAttempts && isTransientFailure(ex))
            {
                var delay = TimeSpan.FromMilliseconds(effectiveBaseDelay.TotalMilliseconds * attempt);
                logger?.LogWarning(
                    "Transient failure on {Operation} for account {AccountIdentifier} (attempt {Attempt}/{MaxAttempts}, {ExceptionType}). Retrying in {DelayMs}ms.",
                    operationName,
                    accountIdentifier,
                    attempt,
                    effectiveMaxAttempts,
                    ex.GetType().Name,
                    (long)delay.TotalMilliseconds);

                await Task.Delay(delay, cancellationToken);
            }
        }
    }
}
