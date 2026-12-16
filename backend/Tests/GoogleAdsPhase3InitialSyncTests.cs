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
/// SQL Server relational verification tests for Phase 3 (6-month initial synchronization)
/// integrating with Phase 1 (timezone dates, atomic lock, transactions) and Phase 2 (7-day chunking,
/// immediate per-chunk persistence, durable retry progress).
/// </summary>
public sealed class GoogleAdsPhase3InitialSyncTests : IAsyncLifetime
{
    private const string TestClientId = "243100354746-ts5ocku0ekqb382ccgvmktd4dtlijmvs.apps.googleusercontent.com";
    private const string TestClientSecret = "mock_super_secret_client_key_12345";
    private const string TestRedirectUri = "https://localhost:3000/api/google-ads/callback";
    private const string ManagerUserId = "phase3-manager-user";

    private readonly string _databaseName;
    private readonly string _connectionString;
    private readonly FakeTimeProvider _timeProvider;
    private readonly IConfiguration _configuration;
    private readonly IDataProtectionProvider _dataProtectionProvider;
    private readonly OAuthStateStore _stateStore;

    public GoogleAdsPhase3InitialSyncTests()
    {
        _databaseName = $"Dashboard_Phase3SyncTest_{Guid.NewGuid():N}";
        _connectionString = $"Server=(localdb)\\MSSQLLocalDB;Database={_databaseName};Trusted_Connection=True;MultipleActiveResultSets=true;TrustServerCertificate=True;";
        _timeProvider = new FakeTimeProvider(new DateTimeOffset(2026, 12, 1, 10, 0, 0, TimeSpan.Zero));

        var settings = new Dictionary<string, string?>
        {
            ["GoogleOAuth:ClientId"] = TestClientId,
            ["GoogleOAuth:ClientSecret"] = TestClientSecret,
            ["GoogleOAuth:RedirectUri"] = TestRedirectUri,
            ["GoogleAds:DeveloperToken"] = "test-dev-token-phase3"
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
            UserName = "phase3@example.com",
            NormalizedUserName = "PHASE3@EXAMPLE.COM",
            Email = "phase3@example.com",
            NormalizedEmail = "PHASE3@EXAMPLE.COM",
            FirstName = "Phase3",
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

    private sealed class Phase3TestableGoogleAdsService : GoogleAdsService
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
                new() { ExternalId = "camp-search-1", Name = "Search Campaign", Status = CampaignStatus.Active, ChannelType = "SEARCH" },
                new() { ExternalId = "camp-pmax-1", Name = "PMax Campaign", Status = CampaignStatus.Active, ChannelType = "PERFORMANCE_MAX" }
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

        public Func<string, IReadOnlyList<GoogleAdsAssetGroupRecordDto>> QueryAssetGroupsFunc { get; set; } =
            _ => new List<GoogleAdsAssetGroupRecordDto>
            {
                new() { ExternalId = "asg-1", CampaignExternalId = "camp-pmax-1", Name = "Asset Group 1", Status = AdSetStatus.Active }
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

        public Func<string, DateOnly, DateOnly, Task<IReadOnlyList<GoogleAdsDailyAssetGroupMetricRecordDto>>> QueryDailyAssetGroupMetricsFunc { get; set; } =
            (_, start, end) =>
            {
                var rows = new List<GoogleAdsDailyAssetGroupMetricRecordDto>();
                for (var d = start; d <= end; d = d.AddDays(1))
                {
                    rows.Add(new GoogleAdsDailyAssetGroupMetricRecordDto
                    {
                        AssetGroupExternalId = "asg-1",
                        CampaignExternalId = "camp-pmax-1",
                        Date = d,
                        Impressions = 200,
                        Clicks = 20,
                        CostMicros = 30_000_000L,
                        Conversions = 2,
                        ConversionsValue = 120.0
                    });
                }
                return Task.FromResult<IReadOnlyList<GoogleAdsDailyAssetGroupMetricRecordDto>>(rows);
            };

        public List<(DateOnly StartDate, DateOnly EndDate)> RecordedAdMetricQueries { get; } = new();
        public List<(DateOnly StartDate, DateOnly EndDate)> RecordedAssetGroupMetricQueries { get; } = new();

        public Phase3TestableGoogleAdsService(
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

        protected override Task<IReadOnlyList<GoogleAdsAssetGroupRecordDto>> QueryAssetGroupsAsync(
            string refreshToken, string? accessToken, string customerId, string? loginCustomerId, CancellationToken cancellationToken) =>
            Task.FromResult(QueryAssetGroupsFunc(customerId));

        protected override async Task<IReadOnlyList<GoogleAdsDailyMetricRecordDto>> QueryDailyMetricsAsync(
            string refreshToken, string? accessToken, string customerId, string? loginCustomerId,
            DateOnly startDate, DateOnly endDate, CancellationToken cancellationToken)
        {
            RecordedAdMetricQueries.Add((startDate, endDate));
            return await QueryDailyMetricsFunc(customerId, startDate, endDate);
        }

        protected override async Task<IReadOnlyList<GoogleAdsDailyAssetGroupMetricRecordDto>> QueryDailyAssetGroupMetricsAsync(
            string refreshToken, string? accessToken, string customerId, string? loginCustomerId,
            DateOnly startDate, DateOnly endDate, CancellationToken cancellationToken)
        {
            RecordedAssetGroupMetricQueries.Add((startDate, endDate));
            return await QueryDailyAssetGroupMetricsFunc(customerId, startDate, endDate);
        }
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
                    AccessToken = "ya29.phase3_token",
                    ExpiresIn = 3600,
                    TokenType = "Bearer"
                })
            });
        return mockHttp.Object;
    }

    private (AppDbContext Db, UnitOfWork Uow, Phase3TestableGoogleAdsService Service) CreateRelationalScope()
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
        var service = new Phase3TestableGoogleAdsService(
            connectionService,
            uow,
            _configuration,
            _timeProvider,
            Mock.Of<ILogger<GoogleAdsService>>());

        return (db, uow, service);
    }

    private async Task<(Client Client, Platform Platform)> SeedPlatformAsync(string customerId, string companyName)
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
            CreatedAt = _timeProvider.GetUtcNow()
        };
        db.platform.Add(platform);
        await db.SaveChangesAsync();

        return (client, platform);
    }

    [Theory]
    [InlineData(2026, 12, 1, 2026, 6, 2)]
    [InlineData(2026, 8, 31, 2026, 3, 1)]
    [InlineData(2026, 12, 31, 2026, 7, 1)]
    [InlineData(2026, 3, 1, 2025, 9, 2)]
    public void GetInitialSyncStartDate_CalculatesInclusiveSixMonthRange(
        int endYear, int endMonth, int endDay,
        int expectedStartYear, int expectedStartMonth, int expectedStartDay)
    {
        var accountToday = new DateOnly(endYear, endMonth, endDay);
        var expectedStart = new DateOnly(expectedStartYear, expectedStartMonth, expectedStartDay);

        var actualStart = GoogleAdsService.GetInitialSyncStartDate(accountToday);

        Assert.Equal(expectedStart, actualStart);
    }

    [Fact]
    public async Task InitialSync_CoversSixMonthsInSequential7DayChunks_PersistsEachChunkImmediately_AndPreservesIncrementalAndBackfillBehavior()
    {
        // Arrange: 2026-12-01 10:00 UTC (2026-12-01 13:00 Asia/Riyadh) -> 6-month inclusive range is 2026-06-02..2026-12-01 (183 days = 27 chunks)
        var (client, platform) = await SeedPlatformAsync("1757564917", "Six Month Initial Sync Client");
        var expectedToday = new DateOnly(2026, 12, 1);
        var expectedStart = GoogleAdsService.GetInitialSyncStartDate(expectedToday); // 2026-06-02
        var expectedTotalDays = expectedToday.DayNumber - expectedStart.DayNumber + 1; // 183
        var expectedChunks = GoogleAdsService.BuildDateChunks(expectedStart, expectedToday); // 27 chunks

        var (db1, uow1, service1) = CreateRelationalScope();
        await using (db1)
        using (uow1)
        {
            int expectedPersistedSoFar = 0;
            service1.QueryDailyMetricsFunc = async (_, start, end) =>
            {
                // Verify each previous chunk was committed immediately to SQL Server BEFORE fetching the next chunk!
                await using var probeDb = CreateDbContext();
                var committedSoFar = await probeDb.AdDailyMetrics
                    .AsNoTracking()
                    .CountAsync(m => m.Ad.Adset.Campaign.PlatformId == platform.Id);
                Assert.Equal(expectedPersistedSoFar, committedSoFar);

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

                expectedPersistedSoFar += rows.Count;
                return rows;
            };

            // Act 1: Initial 6-month sync
            var initialResult = await service1.SynchronizePlatformAsync(client.Id, platform.Id);

            // Assert 1: Covers exact 6-month range in 27 consecutive non-overlapping 7-day chunks
            Assert.True(initialResult.Success);
            Assert.True(initialResult.IsInitialImport);
            Assert.Equal(expectedStart, initialResult.SyncedFromDate);
            Assert.Equal(expectedToday, initialResult.SyncedToDate);
            Assert.Equal(expectedChunks.Count, service1.RecordedAdMetricQueries.Count);
            Assert.Equal(expectedChunks, service1.RecordedAdMetricQueries);
            Assert.Equal(expectedChunks, service1.RecordedAssetGroupMetricQueries);
        }

        // Verify all 183 days persisted for both Search and PMax + metadata updated
        await using (var verifyDb = CreateDbContext())
        {
            var dbPlatform = await verifyDb.platform.AsNoTracking().SingleAsync(p => p.Id == platform.Id);
            Assert.Equal(SyncStatus.Succeeded, dbPlatform.LastSyncStatus);
            Assert.Equal(_timeProvider.GetUtcNow(), dbPlatform.LastSyncedAt);
            Assert.Equal(_timeProvider.GetUtcNow(), dbPlatform.LastBackfillAt);
            Assert.Null(dbPlatform.SyncRangeStartDate);
            Assert.Null(dbPlatform.SyncRangeEndDate);
            Assert.Null(dbPlatform.LastCompletedChunkEndDate);

            Assert.Equal(expectedTotalDays, await verifyDb.AdDailyMetrics.CountAsync(m => m.Ad.Adset.Campaign.PlatformId == platform.Id));
            Assert.Equal(expectedTotalDays, await verifyDb.DailyAssetGroupMetrics.CountAsync(m => m.AssetGroup.Campaign.PlatformId == platform.Id));
        }

        // Act 2: Incremental sync after 2 days (backfill NOT due) -> must remain unchanged!
        _timeProvider.Advance(TimeSpan.FromDays(2)); // 2026-12-03
        var (db2, uow2, service2) = CreateRelationalScope();
        await using (db2)
        using (uow2)
        {
            var incResult = await service2.SynchronizePlatformAsync(client.Id, platform.Id);
            Assert.True(incResult.Success);
            Assert.False(incResult.IsInitialImport);
            Assert.False(incResult.BackfillExecuted);
            Assert.Equal(new DateOnly(2026, 12, 1), incResult.SyncedFromDate);
            Assert.Equal(new DateOnly(2026, 12, 3), incResult.SyncedToDate);
            var singleChunk = Assert.Single(service2.RecordedAdMetricQueries);
            Assert.Equal((new DateOnly(2026, 12, 1), new DateOnly(2026, 12, 3)), singleChunk);
        }

        // Act 3: Weekly 30-day backfill after 6 more days (total 8 days since LastBackfillAt) -> must remain unchanged!
        _timeProvider.Advance(TimeSpan.FromDays(6)); // 2026-12-09
        var (db3, uow3, service3) = CreateRelationalScope();
        await using (db3)
        using (uow3)
        {
            var backfillResult = await service3.SynchronizePlatformAsync(client.Id, platform.Id);
            var expectedBackfillEnd = new DateOnly(2026, 12, 9);
            var expectedBackfillStart = expectedBackfillEnd.AddDays(-(PlatformSyncPolicy.Default.BackfillWindowDays - 1)); // 2026-11-10
            Assert.True(backfillResult.Success);
            Assert.False(backfillResult.IsInitialImport);
            Assert.True(backfillResult.BackfillExecuted);
            Assert.Equal(expectedBackfillStart, backfillResult.SyncedFromDate);
            Assert.Equal(expectedBackfillEnd, backfillResult.SyncedToDate);
            Assert.Equal(5, service3.RecordedAdMetricQueries.Count);
        }
    }

    [Fact]
    public async Task InitialSixMonthSync_FailureAndCancellationMidSync_PreservesCommittedChunksAndResumesWithoutDuplicates()
    {
        // Arrange: 2026-12-01 -> 27 chunks covering 2026-06-02..2026-12-01
        var (client, platform) = await SeedPlatformAsync("9750530064", "Six Month Resume & Cancel Client");
        var expectedToday = new DateOnly(2026, 12, 1);
        var expectedStart = GoogleAdsService.GetInitialSyncStartDate(expectedToday);
        var allChunks = GoogleAdsService.BuildDateChunks(expectedStart, expectedToday);
        var failChunk = allChunks[9];   // 10th chunk fails with non-transient API error
        var cancelChunk = allChunks[19]; // 20th chunk cancels on retry #1

        // Act 1: Fail on 10th chunk (chunks 1..9 committed = 63 days)
        var (db1, uow1, service1) = CreateRelationalScope();
        await using (db1)
        using (uow1)
        {
            service1.QueryDailyMetricsFunc = (_, start, end) =>
            {
                if (start == failChunk.StartDate)
                {
                    throw new RpcException(new Status(StatusCode.PermissionDenied, "Simulated failure on 10th chunk."));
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
                        CostMicros = 15_000_000L
                    });
                }
                return Task.FromResult<IReadOnlyList<GoogleAdsDailyMetricRecordDto>>(rows);
            };

            var failedResult = await service1.SynchronizePlatformAsync(client.Id, platform.Id);
            Assert.False(failedResult.Success);
            Assert.Equal(10, service1.RecordedAdMetricQueries.Count);
        }

        // Verify metadata & persisted chunks after failure (chunks 1..9 committed, lock released, LastSyncedAt still null)
        await using (var verifyAfterFail = CreateDbContext())
        {
            var dbPlatform = await verifyAfterFail.platform.AsNoTracking().SingleAsync(p => p.Id == platform.Id);
            Assert.Equal(SyncStatus.PartiallySucceeded, dbPlatform.LastSyncStatus);
            Assert.Null(dbPlatform.LastSyncedAt);
            Assert.Null(dbPlatform.LastBackfillAt);
            Assert.Equal(expectedStart, dbPlatform.SyncRangeStartDate);
            Assert.Equal(expectedToday, dbPlatform.SyncRangeEndDate);
            Assert.Equal(allChunks[8].EndDate, dbPlatform.LastCompletedChunkEndDate);
            Assert.Equal(9 * 7, await verifyAfterFail.AdDailyMetrics.CountAsync(m => m.Ad.Adset.Campaign.PlatformId == platform.Id));
        }

        // Act 2: Retry #1 resumes at 10th chunk, commits chunks 10..19, then cancels on 20th chunk
        var (db2, uow2, service2) = CreateRelationalScope();
        await using (db2)
        using (uow2)
        {
            using var cts = new CancellationTokenSource();
            service2.QueryDailyMetricsFunc = (_, start, end) =>
            {
                if (start == cancelChunk.StartDate)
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
                        CostMicros = 15_000_000L
                    });
                }
                return Task.FromResult<IReadOnlyList<GoogleAdsDailyMetricRecordDto>>(rows);
            };

            await Assert.ThrowsAnyAsync<OperationCanceledException>(
                () => service2.SynchronizePlatformAsync(client.Id, platform.Id, cts.Token));

            // Skipped chunks 1..9, attempted chunks 10..20 (11 queries)
            Assert.Equal(11, service2.RecordedAdMetricQueries.Count);
            Assert.Equal(failChunk.StartDate, service2.RecordedAdMetricQueries.First().StartDate);
            Assert.Equal(cancelChunk.StartDate, service2.RecordedAdMetricQueries.Last().StartDate);
        }

        // Verify metadata after cancellation: lock released (not stuck InProgress), LastSyncedAt still null, chunks 1..19 committed
        await using (var verifyAfterCancel = CreateDbContext())
        {
            var dbPlatform = await verifyAfterCancel.platform.AsNoTracking().SingleAsync(p => p.Id == platform.Id);
            Assert.Equal(SyncStatus.PartiallySucceeded, dbPlatform.LastSyncStatus);
            Assert.Null(dbPlatform.LastSyncedAt);
            Assert.Null(dbPlatform.LastBackfillAt);
            Assert.Equal(allChunks[18].EndDate, dbPlatform.LastCompletedChunkEndDate);
            Assert.Equal(19 * 7, await verifyAfterCancel.AdDailyMetrics.CountAsync(m => m.Ad.Adset.Campaign.PlatformId == platform.Id));
        }

        // Act 3: Retry #2 skips chunks 1..19 and completes remaining chunks 20..27
        var (db3, uow3, service3) = CreateRelationalScope();
        await using (db3)
        using (uow3)
        {
            var finalResult = await service3.SynchronizePlatformAsync(client.Id, platform.Id);

            Assert.True(finalResult.Success);
            Assert.True(finalResult.IsInitialImport);
            Assert.Equal(allChunks.Count - 19, service3.RecordedAdMetricQueries.Count);
            Assert.Equal(cancelChunk.StartDate, service3.RecordedAdMetricQueries.First().StartDate);
            Assert.Equal(expectedToday, service3.RecordedAdMetricQueries.Last().EndDate);
        }

        // Assert final database state: exact 183 unique days, zero duplicates, Completed metadata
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

            var expectedTotalDays = expectedToday.DayNumber - expectedStart.DayNumber + 1;
            var adDates = await verifyFinal.AdDailyMetrics
                .Where(m => m.Ad.Adset.Campaign.PlatformId == platform.Id)
                .Select(m => m.Date)
                .ToListAsync();
            var agDates = await verifyFinal.DailyAssetGroupMetrics
                .Where(m => m.AssetGroup.Campaign.PlatformId == platform.Id)
                .Select(m => m.Date)
                .ToListAsync();

            Assert.Equal(expectedTotalDays, adDates.Count);
            Assert.Equal(expectedTotalDays, adDates.Distinct().Count());
            Assert.Equal(expectedTotalDays, agDates.Count);
            Assert.Equal(expectedTotalDays, agDates.Distinct().Count());
        }
    }
}

