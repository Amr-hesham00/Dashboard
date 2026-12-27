using Dashboard.Application.DTOs;
using Dashboard.Application.Helpers;
using Dashboard.Application.Interfaces;
using Dashboard.Application.Interfaces.Services;
using Dashboard.Application.Services;
using Dashboard.Domain.Enums;
using Dashboard.Infrastructure.Ads;
using Google.Ads.GoogleAds.V26.Errors;
using Grpc.Core;
using Microsoft.Extensions.Logging.Abstractions;

namespace Dashboard.Tests;

/// <summary>
/// Test double implementing <see cref="IPlatformAdsService"/> and delegating all
/// connection, discovery, association, and synchronization workflows directly to
/// <see cref="PlatformConnectionService"/> and <see cref="PlatformSyncService"/>.
/// </summary>
internal sealed class TestGoogleAdsPlatformHarness : IPlatformAdsService
{
    public Func<string, string?, IReadOnlyList<string>> ListAccessibleFunc { get; set; } =
        (_, _) => Array.Empty<string>();

    public Func<string, IReadOnlyList<GoogleAdsCustomerAccountDto>> QueryDirectAccountsFunc { get; set; } =
        _ => Array.Empty<GoogleAdsCustomerAccountDto>();

    public Func<string, GoogleAdsAccountDetailsDto?> QueryAccountDetailsFunc { get; set; } =
        _ => null;

    public Func<string, IReadOnlyList<GoogleAdsCampaignRecordDto>> QueryCampaignsFunc { get; set; } =
        _ => Array.Empty<GoogleAdsCampaignRecordDto>();

    public Func<string, IReadOnlyList<GoogleAdsAdGroupRecordDto>> QueryAdGroupsFunc { get; set; } =
        _ => Array.Empty<GoogleAdsAdGroupRecordDto>();

    public Func<string, IReadOnlyList<GoogleAdsAdRecordDto>> QueryAdsFunc { get; set; } =
        _ => Array.Empty<GoogleAdsAdRecordDto>();

    public Func<string, IReadOnlyList<GoogleAdsAssetGroupRecordDto>> QueryAssetGroupsFunc { get; set; } =
        _ => Array.Empty<GoogleAdsAssetGroupRecordDto>();

    public Func<string, DateOnly, DateOnly, Task<IReadOnlyList<GoogleAdsDailyMetricRecordDto>>> QueryDailyMetricsFunc { get; set; } =
        (_, _, _) => Task.FromResult<IReadOnlyList<GoogleAdsDailyMetricRecordDto>>(Array.Empty<GoogleAdsDailyMetricRecordDto>());

    public Func<string, DateOnly, DateOnly, Task<IReadOnlyList<GoogleAdsDailyAssetGroupMetricRecordDto>>> QueryDailyAssetGroupMetricsFunc { get; set; } =
        (_, _, _) => Task.FromResult<IReadOnlyList<GoogleAdsDailyAssetGroupMetricRecordDto>>(Array.Empty<GoogleAdsDailyAssetGroupMetricRecordDto>());

    public List<string> QueriedAccessibleCustomerIds { get; } = new();
    public List<(string CustomerId, DateOnly StartDate, DateOnly EndDate)> RecordedMetricQueries { get; } = new();
    public List<(DateOnly StartDate, DateOnly EndDate)> RecordedAdMetricQueries { get; } = new();
    public List<(DateOnly StartDate, DateOnly EndDate)> RecordedAssetGroupMetricQueries { get; } = new();

    private IPlatformConnectionService? _connectionService;
    private PlatformSyncService? _syncService;

    public void AttachServices(
        IPlatformConnectionService connectionService,
        IUnitOfWork unitOfWork,
        TimeProvider timeProvider)
    {
        _connectionService = connectionService;
        _syncService = PlatformSyncService.CreateWithServices(
            new IPlatformAdsService[] { this },
            connectionService,
            unitOfWork,
            new PlatformSyncPersister(unitOfWork),
            timeProvider,
            NullLogger<PlatformSyncService>.Instance);
    }

    public PlatformSyncService SyncService =>
        _syncService ?? throw new InvalidOperationException("Call AttachServices before using SyncService.");

    // ─── IPlatformAdsService implementation ────────────────────────────────────────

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
        var accessibleResourceNames = ListAccessibleFunc(credentials.RefreshToken!, credentials.AccessToken);
        var accessibleIds = accessibleResourceNames
            .Select(GoogleAdsMapper.NormalizeCustomerId)
            .Where(id => !string.IsNullOrEmpty(id))
            .Select(id => id!)
            .Distinct(StringComparer.Ordinal)
            .ToList();

        var discovered = new Dictionary<string, CanonicalDiscoveredAccount>(StringComparer.Ordinal);
        foreach (var accessibleId in accessibleIds)
        {
            QueriedAccessibleCustomerIds.Add(accessibleId);
            IReadOnlyList<GoogleAdsCustomerAccountDto> directAccounts;
            try
            {
                directAccounts = QueryDirectAccountsFunc(accessibleId);
            }
            catch (Exception ex) when (ex is GoogleAdsException or RpcException)
            {
                continue;
            }

            foreach (var account in directAccounts)
            {
                if (account.IsManager || account.Level > 1)
                    continue;

                var canonical = new CanonicalDiscoveredAccount
                {
                    ExternalAccountId = account.CustomerId,
                    FormattedAccountId = account.FormattedCustomerId,
                    AccountName = account.DescriptiveName,
                    IsManager = account.IsManager,
                    CurrencyCode = account.CurrencyCode,
                    ManagerAccountId = account.ManagerCustomerId,
                    Level = account.Level
                };

                if (!discovered.ContainsKey(canonical.ExternalAccountId) || canonical.Level == 0)
                {
                    discovered[canonical.ExternalAccountId] = canonical;
                }
            }
        }

        return Task.FromResult<IReadOnlyList<CanonicalDiscoveredAccount>>(
            discovered.Values
                .OrderBy(a => a.AccountName, StringComparer.OrdinalIgnoreCase)
                .ThenBy(a => a.ExternalAccountId, StringComparer.Ordinal)
                .ToList());
    }

    public Task<CanonicalAccountMetadata?> GetAccountMetadataAsync(
        PlatformSyncAccountContext context,
        CancellationToken cancellationToken = default)
    {
        var details = QueryAccountDetailsFunc(context.AccountId);
        if (details is null)
            return Task.FromResult<CanonicalAccountMetadata?>(null);

        return Task.FromResult<CanonicalAccountMetadata?>(new CanonicalAccountMetadata
        {
            ExternalAccountId = details.CustomerId,
            FormattedExternalId = GoogleAdsMapper.FormatCustomerId(details.CustomerId ?? context.AccountId),
            AccountName = details.DescriptiveName,
            CurrencyCode = details.CurrencyCode,
            TimeZone = details.TimeZone
        });
    }

    public Task<IReadOnlyList<CanonicalCampaignRecord>> GetCampaignsAsync(
        PlatformSyncAccountContext context,
        CancellationToken cancellationToken = default)
    {
        var records = QueryCampaignsFunc(context.AccountId);
        return Task.FromResult<IReadOnlyList<CanonicalCampaignRecord>>(records.Select(r => new CanonicalCampaignRecord
        {
            ExternalId = r.ExternalId,
            Name = r.Name,
            Status = r.Status,
            Objective = r.Objective,
            ChannelType = r.ChannelType,
            StartDate = r.StartDate,
            EndDate = r.EndDate
        }).ToList());
    }

    public Task<IReadOnlyList<CanonicalAdSetRecord>> GetAdSetsAsync(
        PlatformSyncAccountContext context,
        CancellationToken cancellationToken = default)
    {
        var records = QueryAdGroupsFunc(context.AccountId);
        return Task.FromResult<IReadOnlyList<CanonicalAdSetRecord>>(records.Select(r => new CanonicalAdSetRecord
        {
            ExternalId = r.ExternalId,
            CampaignExternalId = r.CampaignExternalId,
            Name = r.Name,
            Status = r.Status,
            AudienceType = r.AudienceType
        }).ToList());
    }

    public Task<IReadOnlyList<CanonicalAdRecord>> GetAdsAsync(
        PlatformSyncAccountContext context,
        CancellationToken cancellationToken = default)
    {
        var records = QueryAdsFunc(context.AccountId);
        return Task.FromResult<IReadOnlyList<CanonicalAdRecord>>(records.Select(r => new CanonicalAdRecord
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
        }).ToList());
    }

    public Task<IReadOnlyList<CanonicalAssetGroupRecord>> GetAssetGroupsAsync(
        PlatformSyncAccountContext context,
        CancellationToken cancellationToken = default)
    {
        var records = QueryAssetGroupsFunc(context.AccountId);
        return Task.FromResult<IReadOnlyList<CanonicalAssetGroupRecord>>(records.Select(r => new CanonicalAssetGroupRecord
        {
            ExternalId = r.ExternalId,
            CampaignExternalId = r.CampaignExternalId,
            Name = r.Name,
            Status = r.Status
        }).ToList());
    }

    public async Task<IReadOnlyList<CanonicalDailyMetricRecord>> GetDailyMetricsAsync(
        PlatformSyncAccountContext context,
        DateOnly startDate,
        DateOnly endDate,
        CancellationToken cancellationToken = default)
    {
        RecordedMetricQueries.Add((context.AccountId, startDate, endDate));
        RecordedAdMetricQueries.Add((startDate, endDate));
        var records = await QueryDailyMetricsFunc(context.AccountId, startDate, endDate);
        return records.Select(r => new CanonicalDailyMetricRecord
        {
            AdExternalId = r.AdExternalId,
            AdSetExternalId = r.AdGroupExternalId,
            CampaignExternalId = r.CampaignExternalId,
            Date = r.Date,
            Impressions = r.Impressions,
            Clicks = r.Clicks,
            Spend = GoogleAdsMapper.ConvertMicrosToCurrency(r.CostMicros),
            Conversions = r.Conversions,
            Revenue = r.ConversionsValue
        }).ToList();
    }

    public async Task<IReadOnlyList<CanonicalDailyAssetGroupMetricRecord>> GetDailyAssetGroupMetricsAsync(
        PlatformSyncAccountContext context,
        DateOnly startDate,
        DateOnly endDate,
        CancellationToken cancellationToken = default)
    {
        RecordedAssetGroupMetricQueries.Add((startDate, endDate));
        var records = await QueryDailyAssetGroupMetricsFunc(context.AccountId, startDate, endDate);
        return records.Select(r => new CanonicalDailyAssetGroupMetricRecord
        {
            AssetGroupExternalId = r.AssetGroupExternalId,
            CampaignExternalId = r.CampaignExternalId,
            Date = r.Date,
            Impressions = r.Impressions,
            Clicks = r.Clicks,
            Spend = GoogleAdsMapper.ConvertMicrosToCurrency(r.CostMicros),
            Conversions = r.Conversions,
            Revenue = r.ConversionsValue
        }).ToList();
    }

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

    // ─── Convenience forwarding methods matching test calls ────────────────────────

    public async Task<GoogleAdsConnectionStatusDto> GetConnectionStatusAsync(
        string userId,
        CancellationToken cancellationToken = default)
    {
        var conn = await _connectionService!.GetConnectionAsync(PlatformType.GoogleAds, userId, cancellationToken);
        if (conn is null)
            return new GoogleAdsConnectionStatusDto { Connected = false };

        var linked = await _connectionService.GetLinkedPlatformsAsync(PlatformType.GoogleAds, userId, cancellationToken);
        return new GoogleAdsConnectionStatusDto
        {
            Connected = true,
            ConnectedAt = conn.CreatedAt,
            UpdatedAt = conn.UpdatedAt,
            LinkedAccounts = linked.Select(p =>
            {
                var formatted = _connectionService.FormatAccountId(PlatformType.GoogleAds, p.ExternalAccountId!);
                return new GoogleAdsAccountAssociationDto
                {
                    PlatformId = p.Id,
                    ClientId = p.ClientId,
                    ClientName = p.Client?.CompanyName ?? $"Client #{p.ClientId}",
                    ExternalId = p.Client?.ExternalId ?? formatted,
                    CustomerId = p.ExternalAccountId!,
                    FormattedCustomerId = formatted,
                    AccountName = !string.IsNullOrWhiteSpace(p.AccountName) ? p.AccountName! : $"Google Ads Account ({formatted})",
                    LoginCustomerId = p.ManagerAccountId,
                    Currency = p.Currency.ToString(),
                    TimeZone = p.TimeZone,
                    Status = p.Status.ToString(),
                    GoogleAdsConnectionId = p.OAuthConnectionId ?? conn.Id,
                    LastSyncedAt = p.LastSyncedAt,
                    LastBackfillAt = p.LastBackfillAt
                };
            }).ToList()
        };
    }

    public async Task<GoogleAdsDiscoveryResultDto> DiscoverAccessibleAccountsAsync(
        string userId,
        CancellationToken cancellationToken = default)
    {
        var res = await _connectionService!.DiscoverAccessibleAccountsAsync(PlatformType.GoogleAds, userId, cancellationToken);
        return new GoogleAdsDiscoveryResultDto
        {
            Success = res.Success,
            Connected = res.Connected,
            ErrorCode = res.ErrorCode,
            Message = res.Message,
            Accounts = res.Accounts.Select(a => new GoogleAdsCustomerAccountDto
            {
                CustomerId = a.ExternalAccountId,
                FormattedCustomerId = a.FormattedAccountId,
                DescriptiveName = a.AccountName,
                IsManager = a.IsManager,
                CurrencyCode = a.CurrencyCode,
                ManagerCustomerId = a.ManagerAccountId,
                Level = a.Level,
                AssociatedClientId = a.AssociatedClientId,
                AssociatedClientName = a.AssociatedClientName
            }).ToList()
        };
    }

    public async Task<SelectGoogleAdsAccountResultDto> AssociateAccountWithClientAsync(
        string userId,
        SelectGoogleAdsAccountRequestDto request,
        CancellationToken cancellationToken = default)
    {
        var res = await _connectionService!.SelectAndAssociateAccountAsync(
            PlatformType.GoogleAds,
            userId,
            request.ClientId,
            request.CustomerId,
            cancellationToken);

        if (!res.Success || !res.PlatformId.HasValue)
            return SelectGoogleAdsAccountResultDto.Fail(res.ErrorCode ?? GoogleOAuthErrorCodes.AuthorizationFailed, res.Message);

        return SelectGoogleAdsAccountResultDto.Ok(new GoogleAdsAccountAssociationDto
        {
            PlatformId = res.PlatformId.Value,
            ClientId = res.ClientId,
            ClientName = res.ClientName ?? $"Client #{res.ClientId}",
            ExternalId = res.ExternalId,
            CustomerId = res.ExternalAccountId!,
            FormattedCustomerId = res.FormattedAccountId!,
            AccountName = res.AccountName!,
            LoginCustomerId = res.ManagerAccountId,
            Currency = res.Currency ?? string.Empty,
            TimeZone = res.TimeZone,
            Status = res.Status ?? PlatformStatus.Connected.ToString(),
            GoogleAdsConnectionId = res.OAuthConnectionId ?? 0,
            LastSyncedAt = res.LastSyncedAt,
            LastBackfillAt = res.LastBackfillAt
        });
    }

    public async Task<DisconnectGoogleAdsClientResultDto> DisconnectClientAccountAsync(
        string userId,
        int clientId,
        CancellationToken cancellationToken = default)
    {
        var res = await _connectionService!.DisconnectClientAccountAsync(PlatformType.GoogleAds, userId, clientId, cancellationToken);
        if (!res.Success)
            return DisconnectGoogleAdsClientResultDto.Fail(clientId, res.ErrorCode ?? GoogleOAuthErrorCodes.ClientNotFound, res.Message ?? string.Empty);

        var msg = (res.Message ?? string.Empty).Replace("GoogleAds ", "Google Ads ", StringComparison.Ordinal);
        return DisconnectGoogleAdsClientResultDto.Ok(res.ClientId, msg);
    }

    public Task<PlatformSyncResultDto> SynchronizePlatformAsync(
        int platformId,
        CancellationToken cancellationToken = default) =>
        SyncService.SynchronizePlatformAsync(0, platformId, PlatformType.GoogleAds, cancellationToken);

    public Task<PlatformSyncResultDto> SynchronizePlatformAsync(
        int clientId,
        int platformId,
        CancellationToken cancellationToken = default) =>
        SyncService.SynchronizePlatformAsync(clientId, platformId, PlatformType.GoogleAds, cancellationToken);
}
