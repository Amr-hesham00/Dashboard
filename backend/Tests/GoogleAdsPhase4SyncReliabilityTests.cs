using Dashboard.Application.DTOs;
using Dashboard.Application.Interfaces;
using Dashboard.Application.Interfaces.Services;
using Dashboard.Application.Services;
using Dashboard.Domain.Entities;
using Dashboard.Domain.Enums;
using Dashboard.Infrastructure;
using Dashboard.Infrastructure.OAuth;
using Dashboard.Infrastructure.Repositories;
using Grpc.Core;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using Moq;
using Moq.Protected;
using System.Net;
using System.Net.Http.Json;
using Xunit;

namespace Dashboard.Tests;

/// <summary>
/// SQL Server relational verification tests for Phase 4:
/// PartiallySucceeded status, end-date-tolerant chunk resumption, safe invalidation when start date advances,
/// cancellation partial progress representation, and strict completion timestamp semantics.
/// </summary>
public sealed class GoogleAdsPhase4SyncReliabilityTests : IAsyncLifetime
{
    private const string TestClientId = "243100354746-ts5ocku0ekqb382ccgvmktd4dtlijmvs.apps.googleusercontent.com";
    private const string TestClientSecret = "mock_super_secret_client_key_12345";
    private const string TestRedirectUri = "https://localhost:3000/api/google-ads/callback";
    private const string ManagerUserId = "phase4-manager-user";

    private readonly string _databaseName;
    private readonly string _connectionString;
    private readonly FakeTimeProvider _timeProvider;
    private readonly IConfiguration _configuration;
    private readonly IDataProtectionProvider _dataProtectionProvider;
    private readonly OAuthStateStore _stateStore;

    public GoogleAdsPhase4SyncReliabilityTests()
    {
        _databaseName = $"Dashboard_Phase4SyncTest_{Guid.NewGuid():N}";
        _connectionString = $"Server=(localdb)\\MSSQLLocalDB;Database={_databaseName};Trusted_Connection=True;MultipleActiveResultSets=true;TrustServerCertificate=True;";
        _timeProvider = new FakeTimeProvider(new DateTimeOffset(2026, 12, 2, 10, 0, 0, TimeSpan.Zero));

        var settings = new Dictionary<string, string?>
        {
            ["GoogleOAuth:ClientId"] = TestClientId,
            ["GoogleOAuth:ClientSecret"] = TestClientSecret,
            ["GoogleOAuth:RedirectUri"] = TestRedirectUri,
            ["GoogleAds:DeveloperToken"] = "test-dev-token-phase4"
        };

        _configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(settings)
            .Build();

        _dataProtectionProvider = new EphemeralDataProtectionProvider();
        _stateStore = new OAuthStateStore(_timeProvider);
    }

    public async Task InitializeAsync()
    {
        await using var db = CreateDbContext();
        await db.Database.MigrateAsync();

        db.Users.Add(new AppUser
        {
            Id = ManagerUserId,
            UserName = "phase4@example.com",
            NormalizedUserName = "PHASE4@EXAMPLE.COM",
            Email = "phase4@example.com",
            NormalizedEmail = "PHASE4@EXAMPLE.COM",
            FirstName = "Phase4",
            LastName = "Manager",
            EmailConfirmed = true,
            Role = Roles.Admin
        });
        await db.SaveChangesAsync();
    }

    public async Task DisposeAsync()
    {
        await using var db = CreateDbContext();
        await db.Database.EnsureDeletedAsync();
    }

    private AppDbContext CreateDbContext()
    {
        var options = new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlServer(_connectionString)
            .Options;
        return new AppDbContext(options);
    }

    private sealed class Phase4TestableGoogleAdsService : GoogleAdsService
    {
        public Func<string, GoogleAdsAccountDetailsDto?> QueryAccountDetailsFunc { get; set; } =
            customerId => new GoogleAdsAccountDetailsDto
            {
                CustomerId = customerId,
                DescriptiveName = $"Account {customerId}",
                CurrencyCode = "SAR",
                TimeZone = "Asia/Riyadh"
            };

        public Func<string, IReadOnlyList<GoogleAdsCampaignRecordDto>> QueryCampaignsFunc { get; set; } =
            _ => new List<GoogleAdsCampaignRecordDto>
            {
                new() { ExternalId = "camp-search-1", Name = "Search Campaign", Status = CampaignStatus.Active, ChannelType = "SEARCH" }
            };

        public Func<string, IReadOnlyList<GoogleAdsAdGroupRecordDto>> QueryAdGroupsFunc { get; set; } =
            _ => new List<GoogleAdsAdGroupRecordDto>
            {
                new() { ExternalId = "ag-1", CampaignExternalId = "camp-search-1", Name = "AdGroup 1", Status = AdSetStatus.Active }
            };

        public Func<string, IReadOnlyList<GoogleAdsAdRecordDto>> QueryAdsFunc { get; set; } =
            _ => new List<GoogleAdsAdRecordDto>
            {
                new() { ExternalId = "ad-1", AdGroupExternalId = "ag-1", CampaignExternalId = "camp-search-1", Name = "Ad 1", Headline = "Headline 1", Status = AdStatus.Active }
            };

        public Func<string, DateOnly, DateOnly, Task<IReadOnlyList<GoogleAdsDailyMetricRecordDto>>> QueryDailyMetricsFunc { get; set; } =
            (_, start, end) =>
            {
                var rows = new List<GoogleAdsDailyMetricRecordDto>();
                for (var d = start; d <= end; d = d.AddDays(1))
                {
                    rows.Add(new GoogleAdsDailyMetricRecordDto
                    {
                        AdExternalId = "ad-1",
                        AdGroupExternalId = "ag-1",
                        CampaignExternalId = "camp-search-1",
                        Date = d,
                        Impressions = 100,
                        Clicks = 10,
                        CostMicros = 15_000_000L,
                        Conversions = 1,
                        ConversionsValue = 50.0
                    });
                }
                return Task.FromResult<IReadOnlyList<GoogleAdsDailyMetricRecordDto>>(rows);
            };

        public List<(DateOnly StartDate, DateOnly EndDate)> RecordedAdMetricQueries { get; } = new();

        public Phase4TestableGoogleAdsService(
            IPlatformConnectionService connectionService,
            IUnitOfWork unitOfWork,
            IConfiguration configuration,
            TimeProvider timeProvider,
            ILogger<GoogleAdsService> logger)
            : base(connectionService, unitOfWork, configuration, timeProvider, logger)
        {
        }

        protected override Task<GoogleAdsAccountDetailsDto?> QueryAccountDetailsAsync(
            string refreshToken, string? accessToken, string customerId, string? loginCustomerId, CancellationToken cancellationToken) =>
            Task.FromResult(QueryAccountDetailsFunc(customerId));

        protected override Task<IReadOnlyList<GoogleAdsCampaignRecordDto>> QueryCampaignsAsync(
            string refreshToken, string? accessToken, string customerId, string? loginCustomerId, CancellationToken cancellationToken) =>
            Task.FromResult(QueryCampaignsFunc(customerId));

        protected override Task<IReadOnlyList<GoogleAdsAdGroupRecordDto>> QueryAdGroupsAsync(
            string refreshToken, string? accessToken, string customerId, string? loginCustomerId, CancellationToken cancellationToken) =>
            Task.FromResult(QueryAdGroupsFunc(customerId));

        protected override Task<IReadOnlyList<GoogleAdsAdRecordDto>> QueryAdsAsync(
            string refreshToken, string? accessToken, string customerId, string? loginCustomerId, CancellationToken cancellationToken) =>
            Task.FromResult(QueryAdsFunc(customerId));

        protected override async Task<IReadOnlyList<GoogleAdsDailyMetricRecordDto>> QueryDailyMetricsAsync(
            string refreshToken, string? accessToken, string customerId, string? loginCustomerId,
            DateOnly startDate, DateOnly endDate, CancellationToken cancellationToken)
        {
            RecordedAdMetricQueries.Add((startDate, endDate));
            return await QueryDailyMetricsFunc(customerId, startDate, endDate);
        }

        protected override Task<IReadOnlyList<string>> ListAccessibleCustomerResourceNamesAsync(
            string refreshToken, string? accessToken, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<string>>(new[] { "customers/5555555555" });

        protected override Task<IReadOnlyList<GoogleAdsCustomerAccountDto>> QueryDirectAdvertiserAccountsAsync(
            string refreshToken, string? accessToken, string rootCustomerId, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<GoogleAdsCustomerAccountDto>>(new[]
            {
                new GoogleAdsCustomerAccountDto
                {
                    CustomerId = rootCustomerId,
                    FormattedCustomerId = GoogleAdsService.FormatCustomerId(rootCustomerId),
                    DescriptiveName = $"Account {rootCustomerId}",
                    CurrencyCode = "SAR",
                    IsManager = false,
                    Level = 0
                }
            });
    }

    private static HttpMessageHandler CreateTokenHandler()
    {
        var mockHttp = new Mock<HttpMessageHandler>();
        mockHttp.Protected()
            .Setup<Task<HttpResponseMessage>>(
                "SendAsync",
                ItExpr.IsAny<HttpRequestMessage>(),
                ItExpr.IsAny<CancellationToken>())
            .ReturnsAsync(() => new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = JsonContent.Create(new GoogleTokenResponse
                {
                    AccessToken = "ya29.phase4_token",
                    ExpiresIn = 3600,
                    TokenType = "Bearer"
                })
            });
        return mockHttp.Object;
    }

    private (AppDbContext Db, UnitOfWork Uow, Phase4TestableGoogleAdsService Service) CreateRelationalScope()
    {
        var db = CreateDbContext();
        var uow = new UnitOfWork(
            db,
            new AdRepo(db),
            new AdSetRepo(db),
            new AssignmentRepo(db),
            new AssociateProfileRepo(db),
            new AssociateTeamRepo(db),
            new CampaignRepo(db),
            new ClientRepo(db),
            new PlatformRepo(db),
            new UserRepo(db),
            new RefreshTokenRepo(db),
            new ClientTargetRepo(db),
            new AdDailyMetricsRepo(db),
            new SearchTermRepo(db),
            new ExchangeRateRepo(db),
            new OAuthConnectionRepo(db),
            new AssetGroupRepo(db),
            new DailyAssetGroupMetricsRepo(db));

        var googleAdapter = new GoogleOAuthAdapter(
            new HttpClient(CreateTokenHandler()),
            _configuration,
            Mock.Of<ILogger<GoogleOAuthAdapter>>());
        var connectionService = PlatformConnectionService.CreateWithAdapters(
            new[] { googleAdapter },
            uow,
            _dataProtectionProvider,
            _stateStore,
            _timeProvider,
            Mock.Of<ILogger<PlatformConnectionService>>());
        var service = new Phase4TestableGoogleAdsService(
            connectionService,
            uow,
            _configuration,
            _timeProvider,
            Mock.Of<ILogger<GoogleAdsService>>());

        return (db, uow, service);
    }

    private async Task<(Client Client, Platform Platform)> SeedPlatformAsync(
        string customerId,
        string companyName,
        DateTimeOffset? lastSyncedAt = null,
        DateTimeOffset? lastBackfillAt = null)
    {
        await using var db = CreateDbContext();

        var existingConn = await db.OAuthConnections
            .FirstOrDefaultAsync(c => c.UserId == ManagerUserId && c.PlatformType == PlatformType.GoogleAds);
        if (existingConn is null)
        {
            var protector = _dataProtectionProvider.CreateProtector("Dashboard.GoogleOAuth.Tokens.v1");
            existingConn = new OAuthConnection
            {
                UserId = ManagerUserId,
                PlatformType = PlatformType.GoogleAds,
                AccessTokenEncrypted = protector.Protect("ya29.valid_access_token"),
                RefreshTokenEncrypted = protector.Protect("1//valid_refresh_token"),
                AccessTokenExpiresAt = _timeProvider.GetUtcNow().AddHours(1),
                Scopes = "https://www.googleapis.com/auth/adwords",
                CreatedAt = _timeProvider.GetUtcNow(),
                UpdatedAt = _timeProvider.GetUtcNow()
            };
            db.OAuthConnections.Add(existingConn);
            await db.SaveChangesAsync();
        }

        var client = new Client
        {
            CompanyName = companyName,
            Website = "https://example.com",
            Email = "client@example.com",
            Phone = "+966500000000",
            Country = "SA",
            ManagerId = ManagerUserId,
            BusinessModel = BusinessModel.Ecommerce,
            Status = ClientStatus.Active,
            UnitCurrency = Currency.USD,
            CreatedAt = _timeProvider.GetUtcNow()
        };
        db.client.Add(client);
        await db.SaveChangesAsync();

        var platform = new Platform
        {
            ClientId = client.Id,
            PlatformType = PlatformType.GoogleAds,
            Status = PlatformStatus.Connected,
            Currency = Currency.SAR,
            ExternalAccountId = customerId,
            AccountName = $"Account {customerId}",
            TimeZone = "Asia/Riyadh",
            OAuthConnectionId = existingConn.Id,
            LastSyncedAt = lastSyncedAt,
            LastBackfillAt = lastBackfillAt,
            CreatedAt = _timeProvider.GetUtcNow()
        };
        db.platform.Add(platform);
        await db.SaveChangesAsync();

        return (client, platform);
    }

    [Fact]
    public async Task FirstChunkFails_WithoutAnyPersistedChunks_SetsStatusToFailedAndDoesNotAdvanceTimestamps()
    {
        var (client, platform) = await SeedPlatformAsync("1111111111", "First Chunk Fail Client");

        var (db, uow, service) = CreateRelationalScope();
        await using (db)
        using (uow)
        {
            service.QueryDailyMetricsFunc = (_, _, _) =>
                throw new RpcException(new Status(StatusCode.PermissionDenied, "Immediate failure on first chunk."));

            var result = await service.SynchronizePlatformAsync(client.Id, platform.Id);

            Assert.False(result.Success);
            Assert.Equal(SyncStatus.Failed.ToString(), result.SyncStatus);
        }

        await using var verifyDb = CreateDbContext();
        var dbPlatform = await verifyDb.platform.AsNoTracking().SingleAsync(p => p.Id == platform.Id);
        Assert.Equal(SyncStatus.Failed, dbPlatform.LastSyncStatus);
        Assert.Null(dbPlatform.LastSyncedAt);
        Assert.Null(dbPlatform.LastBackfillAt);
        Assert.Null(dbPlatform.LastCompletedChunkEndDate);
        Assert.Equal(0, await verifyDb.AdDailyMetrics.CountAsync(m => m.Ad.Adset.Campaign.PlatformId == platform.Id));
    }

    [Fact]
    public async Task PartialFailureThenEndDateAdvances_SetsPartiallySucceeded_AndResumesFromCheckpointWithoutRefetching()
    {
        // Arrange: Seed platform synced up to Nov 3, backfill due, current date Dec 2 -> range Nov 3 .. Dec 2 (30-day backfill window)
        var oldSyncTime = new DateTimeOffset(2026, 11, 3, 10, 0, 0, TimeSpan.Zero);
        var (client, platform) = await SeedPlatformAsync("2222222222", "End Date Advance Resume Client", oldSyncTime, oldSyncTime);

        // First attempt on Dec 2: Nov 3..9 and Nov 10..16 succeed; Nov 17..23 fails
        var (db1, uow1, service1) = CreateRelationalScope();
        await using (db1)
        using (uow1)
        {
            service1.QueryDailyMetricsFunc = (_, start, end) =>
            {
                if (start == new DateOnly(2026, 11, 17))
                {
                    throw new RpcException(new Status(StatusCode.PermissionDenied, "Simulated failure on Nov 17-23."));
                }

                var rows = new List<GoogleAdsDailyMetricRecordDto>();
                for (var d = start; d <= end; d = d.AddDays(1))
                {
                    rows.Add(new GoogleAdsDailyMetricRecordDto
                    {
                        AdExternalId = "ad-1",
                        AdGroupExternalId = "ag-1",
                        CampaignExternalId = "camp-search-1",
                        Date = d,
                        Impressions = 100,
                        Clicks = 10,
                        CostMicros = 10_000_000L
                    });
                }
                return Task.FromResult<IReadOnlyList<GoogleAdsDailyMetricRecordDto>>(rows);
            };

            var firstResult = await service1.SynchronizePlatformAsync(client.Id, platform.Id);

            Assert.False(firstResult.Success);
            Assert.Equal(SyncStatus.PartiallySucceeded.ToString(), firstResult.SyncStatus);
        }

        // Verify DB after partial failure: PartiallySucceeded, checkpoint = Nov 16, timestamps NOT advanced
        await using (var verifyMid = CreateDbContext())
        {
            var dbPlatform = await verifyMid.platform.AsNoTracking().SingleAsync(p => p.Id == platform.Id);
            Assert.Equal(SyncStatus.PartiallySucceeded, dbPlatform.LastSyncStatus);
            Assert.Contains("2026-11-17..2026-11-23", dbPlatform.LastSyncError ?? string.Empty);
            Assert.Equal(oldSyncTime, dbPlatform.LastSyncedAt);
            Assert.Equal(oldSyncTime, dbPlatform.LastBackfillAt);
            Assert.Equal(new DateOnly(2026, 11, 3), dbPlatform.SyncRangeStartDate);
            Assert.Equal(new DateOnly(2026, 12, 2), dbPlatform.SyncRangeEndDate);
            Assert.Equal(new DateOnly(2026, 11, 16), dbPlatform.LastCompletedChunkEndDate);
            Assert.Equal(14, await verifyMid.AdDailyMetrics.CountAsync(m => m.Ad.Adset.Campaign.PlatformId == platform.Id));
        }

        // Advance reporting date to Dec 3 -> new range is Nov 4 .. Dec 3 (SyncRangeStartDate Nov 3 <= Nov 4 and checkpoint Nov 16 >= Nov 4)
        _timeProvider.Advance(TimeSpan.FromDays(1));
        var (db2, uow2, service2) = CreateRelationalScope();
        await using (db2)
        using (uow2)
        {
            var retryResult = await service2.SynchronizePlatformAsync(client.Id, platform.Id);

            Assert.True(retryResult.Success);
            Assert.Equal(SyncStatus.Succeeded.ToString(), retryResult.SyncStatus);

            // Must resume from Nov 17 through Dec 3 without re-fetching Nov 3..16!
            Assert.Equal(
                new[]
                {
                    (new DateOnly(2026, 11, 17), new DateOnly(2026, 11, 23)),
                    (new DateOnly(2026, 11, 24), new DateOnly(2026, 11, 30)),
                    (new DateOnly(2026, 12, 1), new DateOnly(2026, 12, 3))
                },
                service2.RecordedAdMetricQueries);
        }

        await using (var verifyFinal = CreateDbContext())
        {
            var dbPlatform = await verifyFinal.platform.AsNoTracking().SingleAsync(p => p.Id == platform.Id);
            Assert.Equal(SyncStatus.Succeeded, dbPlatform.LastSyncStatus);
            Assert.Null(dbPlatform.LastSyncError);
            Assert.Equal(_timeProvider.GetUtcNow(), dbPlatform.LastSyncedAt);
            Assert.Equal(_timeProvider.GetUtcNow(), dbPlatform.LastBackfillAt);
            Assert.Null(dbPlatform.SyncRangeStartDate);
            Assert.Null(dbPlatform.SyncRangeEndDate);
            Assert.Null(dbPlatform.LastCompletedChunkEndDate);

            // Nov 3..16 (14 days) + Nov 17..Dec 3 (17 days) = 31 unique days
            var dates = await verifyFinal.AdDailyMetrics
                .Where(m => m.Ad.Adset.Campaign.PlatformId == platform.Id)
                .Select(m => m.Date)
                .ToListAsync();
            Assert.Equal(31, dates.Count);
            Assert.Equal(31, dates.Distinct().Count());
        }
    }

    [Fact]
    public async Task CancellationAfterPersistingChunks_SetsPartiallySucceededAndPreservesCheckpoint()
    {
        var (client, platform) = await SeedPlatformAsync("3333333333", "Cancellation Partial Client");

        var (db, uow, service) = CreateRelationalScope();
        await using (db)
        using (uow)
        {
            using var cts = new CancellationTokenSource();
            int chunksSeen = 0;
            service.QueryDailyMetricsFunc = (_, start, end) =>
            {
                chunksSeen++;
                if (chunksSeen == 3)
                {
                    cts.Cancel();
                    cts.Token.ThrowIfCancellationRequested();
                }

                var rows = new List<GoogleAdsDailyMetricRecordDto>();
                for (var d = start; d <= end; d = d.AddDays(1))
                {
                    rows.Add(new GoogleAdsDailyMetricRecordDto
                    {
                        AdExternalId = "ad-1",
                        AdGroupExternalId = "ag-1",
                        CampaignExternalId = "camp-search-1",
                        Date = d,
                        Impressions = 100,
                        Clicks = 10,
                        CostMicros = 10_000_000L
                    });
                }
                return Task.FromResult<IReadOnlyList<GoogleAdsDailyMetricRecordDto>>(rows);
            };

            await Assert.ThrowsAnyAsync<OperationCanceledException>(
                () => service.SynchronizePlatformAsync(client.Id, platform.Id, cts.Token));
        }

        await using var verifyDb = CreateDbContext();
        var dbPlatform = await verifyDb.platform.AsNoTracking().SingleAsync(p => p.Id == platform.Id);
        Assert.Equal(SyncStatus.PartiallySucceeded, dbPlatform.LastSyncStatus);
        Assert.Contains("cancelled", dbPlatform.LastSyncError ?? string.Empty, StringComparison.OrdinalIgnoreCase);
        Assert.Null(dbPlatform.LastSyncedAt);
        Assert.Null(dbPlatform.LastBackfillAt);
        Assert.NotNull(dbPlatform.LastCompletedChunkEndDate);
        Assert.Equal(14, await verifyDb.AdDailyMetrics.CountAsync(m => m.Ad.Adset.Campaign.PlatformId == platform.Id));
    }

    [Fact]
    public async Task StartDateMovesBeyondCheckpoint_InvalidatesCheckpointSafelyAndSyncsFullNewRange()
    {
        // Arrange: Seed platform with an old stale checkpoint (Oct 1..Oct 7) while LastSyncedAt is Nov 25 (so new range starts Nov 25 > Oct 7)
        var lastSync = new DateTimeOffset(2026, 11, 25, 10, 0, 0, TimeSpan.Zero);
        var recentBackfill = new DateTimeOffset(2026, 11, 30, 10, 0, 0, TimeSpan.Zero);
        var (client, platform) = await SeedPlatformAsync("4444444444", "Invalidated Checkpoint Client", lastSync, recentBackfill);

        await using (var seedCheckpointDb = CreateDbContext())
        {
            await seedCheckpointDb.platform
                .Where(p => p.Id == platform.Id)
                .ExecuteUpdateAsync(s => s
                    .SetProperty(p => p.LastSyncStatus, SyncStatus.PartiallySucceeded)
                    .SetProperty(p => p.SyncRangeStartDate, new DateOnly(2026, 10, 1))
                    .SetProperty(p => p.SyncRangeEndDate, new DateOnly(2026, 10, 15))
                    .SetProperty(p => p.LastCompletedChunkEndDate, new DateOnly(2026, 10, 7)));
        }

        var (db, uow, service) = CreateRelationalScope();
        await using (db)
        using (uow)
        {
            var result = await service.SynchronizePlatformAsync(client.Id, platform.Id);

            Assert.True(result.Success);
            Assert.Equal(SyncStatus.Succeeded.ToString(), result.SyncStatus);

            // Must NOT reuse stale Oct 7 checkpoint; must sync Nov 25..Dec 2 (8 days = 2 chunks)
            Assert.Equal(
                new[]
                {
                    (new DateOnly(2026, 11, 25), new DateOnly(2026, 12, 1)),
                    (new DateOnly(2026, 12, 2), new DateOnly(2026, 12, 2))
                },
                service.RecordedAdMetricQueries);
        }

        await using var verifyDb = CreateDbContext();
        var dbPlatform = await verifyDb.platform.AsNoTracking().SingleAsync(p => p.Id == platform.Id);
        Assert.Equal(SyncStatus.Succeeded, dbPlatform.LastSyncStatus);
        Assert.Equal(_timeProvider.GetUtcNow(), dbPlatform.LastSyncedAt);
        Assert.Equal(recentBackfill, dbPlatform.LastBackfillAt); // Backfill was not due so LastBackfillAt stayed unchanged
        Assert.Null(dbPlatform.LastCompletedChunkEndDate);
    }

    [Fact]
    public async Task DisconnectAndReconnectAfterPartialInitialSync_PreservesCheckpointAndResumesWithoutRefetching()
    {
        // Arrange: New platform with no prior LastSyncedAt (initial 6-month import)
        var (client, platform) = await SeedPlatformAsync("5555555555", "Partial Initial Disconnect Client");
        var accountToday = GoogleAdsService.GetAccountReportingDate(_timeProvider.GetUtcNow(), "Asia/Riyadh");
        var initialStart = GoogleAdsService.GetInitialSyncStartDate(accountToday);
        var allChunks = GoogleAdsService.BuildDateChunks(initialStart, accountToday);
        Assert.True(allChunks.Count > 3);

        // Act 1: Partial initial sync fails on chunk 3 (after chunks 1 and 2 commit)
        var (db1, uow1, service1) = CreateRelationalScope();
        await using (db1)
        using (uow1)
        {
            int callCount = 0;
            var defaultQuery = service1.QueryDailyMetricsFunc;
            service1.QueryDailyMetricsFunc = (cid, start, end) =>
            {
                callCount++;
                if (callCount == 3)
                    throw new RpcException(new Status(StatusCode.InvalidArgument, "Simulated mid-initial-sync failure"));
                return defaultQuery(cid, start, end);
            };

            var partialResult = await service1.SynchronizePlatformAsync(client.Id, platform.Id);
            Assert.False(partialResult.Success);
            Assert.Equal(SyncStatus.PartiallySucceeded.ToString(), partialResult.SyncStatus);
            Assert.Equal(3, service1.RecordedAdMetricQueries.Count);
        }

        // Act 2: Disconnect client Google Ads association, then reconnect the same account
        var (db2, uow2, service2) = CreateRelationalScope();
        await using (db2)
        using (uow2)
        {
            var disconnectResult = await service2.DisconnectClientAccountAsync(ManagerUserId, client.Id);
            Assert.True(disconnectResult.Success);

            await using (var midDb = CreateDbContext())
            {
                var disconnectedPlatform = await midDb.platform.AsNoTracking().SingleAsync(p => p.Id == platform.Id);
                Assert.Equal(PlatformStatus.NotConnected, disconnectedPlatform.Status);
                Assert.Null(disconnectedPlatform.LastSyncedAt);
                Assert.Equal(allChunks[1].EndDate, disconnectedPlatform.LastCompletedChunkEndDate);
            }

            var reconnectResult = await service2.AssociateAccountWithClientAsync(
                ManagerUserId,
                new SelectGoogleAdsAccountRequestDto { ClientId = client.Id, CustomerId = "5555555555" });
            Assert.True(reconnectResult.Success);
        }

        // Act 3: Resume sync after reconnect — must skip chunks 1 & 2 and only fetch chunk 3..end
        var (db3, uow3, service3) = CreateRelationalScope();
        await using (db3)
        using (uow3)
        {
            var resumeResult = await service3.SynchronizePlatformAsync(client.Id, platform.Id);
            Assert.True(resumeResult.Success);
            Assert.Equal(SyncStatus.Succeeded.ToString(), resumeResult.SyncStatus);
            Assert.Equal(allChunks.Skip(2).ToList(), service3.RecordedAdMetricQueries);
        }

        await using var verifyDb = CreateDbContext();
        var finalPlatform = await verifyDb.platform.AsNoTracking().SingleAsync(p => p.Id == platform.Id);
        Assert.Equal(SyncStatus.Succeeded, finalPlatform.LastSyncStatus);
        Assert.Equal(_timeProvider.GetUtcNow(), finalPlatform.LastSyncedAt);
        Assert.Null(finalPlatform.LastCompletedChunkEndDate);
    }
}
