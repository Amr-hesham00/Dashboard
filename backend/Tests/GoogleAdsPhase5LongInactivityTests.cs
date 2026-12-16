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
/// Phase 5 verification tests:
/// - 90-day automatic recovery limit after long inactivity (>90 days)
/// - Recording older missing periods as unrecovered date gaps in Platform.UnrecoveredSyncGapsJson
/// - Duplicate, overlapping, and adjacent gap normalization
/// - Failure/partial-sync preservation & retry idempotency
/// - Distinguishing genuine interrupted recoverable syncs from long inactivity
/// </summary>
public sealed class GoogleAdsPhase5LongInactivityTests : IAsyncLifetime
{
    private const string TestClientId = "243100354746-ts5ocku0ekqb382ccgvmktd4dtlijmvs.apps.googleusercontent.com";
    private const string TestClientSecret = "mock_super_secret_client_key_12345";
    private const string TestRedirectUri = "https://localhost:3000/api/google-ads/callback";
    private const string ManagerUserId = "phase5-manager-user";

    private readonly string _databaseName;
    private readonly string _connectionString;
    private readonly FakeTimeProvider _timeProvider;
    private readonly IConfiguration _configuration;
    private readonly IDataProtectionProvider _dataProtectionProvider;
    private readonly OAuthStateStore _stateStore;

    public GoogleAdsPhase5LongInactivityTests()
    {
        _databaseName = $"Dashboard_Phase5SyncTest_{Guid.NewGuid():N}";
        _connectionString = $"Server=(localdb)\\MSSQLLocalDB;Database={_databaseName};Trusted_Connection=True;MultipleActiveResultSets=true;TrustServerCertificate=True;";
        _timeProvider = new FakeTimeProvider(new DateTimeOffset(2026, 6, 1, 10, 0, 0, TimeSpan.Zero));

        var settings = new Dictionary<string, string?>
        {
            ["GoogleOAuth:ClientId"] = TestClientId,
            ["GoogleOAuth:ClientSecret"] = TestClientSecret,
            ["GoogleOAuth:RedirectUri"] = TestRedirectUri,
            ["GoogleAds:DeveloperToken"] = "test-dev-token-phase5"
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
            UserName = "phase5@example.com",
            NormalizedUserName = "PHASE5@EXAMPLE.COM",
            Email = "phase5@example.com",
            NormalizedEmail = "PHASE5@EXAMPLE.COM",
            FirstName = "Phase5",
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

    private sealed class Phase5TestableGoogleAdsService : GoogleAdsService
    {
        public Func<string, GoogleAdsAccountDetailsDto?> QueryAccountDetailsFunc { get; set; } =
            customerId => new GoogleAdsAccountDetailsDto
            {
                CustomerId = customerId,
                DescriptiveName = $"Account {customerId}",
                CurrencyCode = "SAR",
                TimeZone = "UTC"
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

        public Phase5TestableGoogleAdsService(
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
                    AccessToken = "ya29.phase5_token",
                    ExpiresIn = 3600,
                    TokenType = "Bearer"
                })
            });
        return mockHttp.Object;
    }

    private (AppDbContext Db, UnitOfWork Uow, Phase5TestableGoogleAdsService Service) CreateRelationalScope()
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
        var service = new Phase5TestableGoogleAdsService(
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
            TimeZone = "UTC",
            OAuthConnectionId = existingConn.Id,
            LastSyncedAt = lastSyncedAt,
            LastBackfillAt = lastBackfillAt,
            CreatedAt = _timeProvider.GetUtcNow()
        };
        db.platform.Add(platform);
        await db.SaveChangesAsync();

        return (client, platform);
    }

    // ─── Unit Tests: SyncGapHelper (Deduplication, Overlapping, Adjacent) ────────────────────

    [Fact]
    public void SyncGapHelper_PreventsDuplicateGaps_AndSortsByStartDateWithoutMergingAdjacentOrOverlapping()
    {
        var t1 = new DateTimeOffset(2026, 9, 1, 10, 0, 0, TimeSpan.Zero);
        var t2 = new DateTimeOffset(2026, 10, 1, 10, 0, 0, TimeSpan.Zero);

        var initialJson = SyncGapHelper.SerializeGaps(new[]
        {
            new UnrecoveredDateGapDto { StartDate = new DateOnly(2026, 3, 2), EndDate = new DateOnly(2026, 4, 30), MissingDays = 60, DetectedAt = t1 }
        });

        // 1. Exact duplicate -> not re-added, original DetectedAt preserved
        var dupResult = SyncGapHelper.AddAndMergeGaps(
            initialJson,
            new[] { (new DateOnly(2026, 3, 2), new DateOnly(2026, 4, 30)) },
            t2);
        var single = Assert.Single(dupResult);
        Assert.Equal(t1, single.DetectedAt);
        Assert.Equal(60, single.MissingDays);

        // 2. Adjacent and overlapping gaps remain distinct and are sorted by StartDate
        var multiResult = SyncGapHelper.AddAndMergeGaps(
            SyncGapHelper.SerializeGaps(dupResult),
            new[]
            {
                (new DateOnly(2026, 5, 1), new DateOnly(2026, 5, 31)),  // adjacent
                (new DateOnly(2026, 2, 15), new DateOnly(2026, 3, 15))  // earlier & overlapping
            },
            t2);

        Assert.Equal(3, multiResult.Count);
        Assert.Equal(new DateOnly(2026, 2, 15), multiResult[0].StartDate);
        Assert.Equal(new DateOnly(2026, 3, 2), multiResult[1].StartDate);
        Assert.Equal(new DateOnly(2026, 5, 1), multiResult[2].StartDate);
    }

    // ─── Unit Tests: CalculateSyncWindowPlan Boundary Conditions ─────────────────────────────

    [Fact]
    public void CalculateSyncWindowPlan_Enforces90DayLimitOnlyWhenInactivityExceeds90Days()
    {
        var day0 = new DateOnly(2026, 6, 1);

        // Exactly 90 days since last sync -> NO unrecovered gap, full range recovered
        var at90 = GoogleAdsService.CalculateSyncWindowPlan(
            accountToday: day0.AddDays(90),
            lastSyncDate: day0,
            isBackfillDue: true,
            checkpointRangeStart: null,
            checkpointLastCompletedEnd: null);
        Assert.Equal(day0, at90.StartDate);
        Assert.Empty(at90.PendingUnrecoveredGaps);

        // 91 days since last sync -> 90 days recovered, 1 day gap
        var at91 = GoogleAdsService.CalculateSyncWindowPlan(
            accountToday: day0.AddDays(91),
            lastSyncDate: day0,
            isBackfillDue: true,
            checkpointRangeStart: null,
            checkpointLastCompletedEnd: null);
        Assert.Equal(day0.AddDays(2), at91.StartDate);
        var gap91 = Assert.Single(at91.PendingUnrecoveredGaps);
        Assert.Equal((day0.AddDays(1), day0.AddDays(1)), gap91);

        // 150 days since last sync -> 90 days recovered (Day 61..150), 60 days gap (Day 1..60)
        var at150 = GoogleAdsService.CalculateSyncWindowPlan(
            accountToday: day0.AddDays(150),
            lastSyncDate: day0,
            isBackfillDue: true,
            checkpointRangeStart: null,
            checkpointLastCompletedEnd: null);
        Assert.Equal(day0.AddDays(61), at150.StartDate);
        var gap150 = Assert.Single(at150.PendingUnrecoveredGaps);
        Assert.Equal((day0.AddDays(1), day0.AddDays(60)), gap150);
        Assert.Equal(60, gap150.EndDate.DayNumber - gap150.StartDate.DayNumber + 1);
    }

    // ─── Integration Tests: 150-Day Inactivity & Historical Storage Distinction ──────────────

    [Fact]
    public async Task SyncAfter150DaysInactivity_RecoversOnlyMostRecent90Days_Records60DayGap_AndPreservesOlderHistory()
    {
        // Arrange: Initial 6-month sync on 2026-06-01 (stores 183 days of history > 90 days!)
        var (client, platform) = await SeedPlatformAsync("1757564917", "150-Day Gap Client");

        var (db1, uow1, service1) = CreateRelationalScope();
        await using (db1)
        using (uow1)
        {
            var initialResult = await service1.SynchronizePlatformAsync(client.Id, platform.Id);
            Assert.True(initialResult.Success);
            Assert.True(initialResult.IsInitialImport);
            Assert.Empty(initialResult.UnrecoveredGaps);
        }

        var day0 = new DateOnly(2026, 6, 1);

        // Advance 150 days -> 2026-10-29
        _timeProvider.Advance(TimeSpan.FromDays(150));
        var day150 = DateOnly.FromDateTime(_timeProvider.GetUtcNow().UtcDateTime); // 2026-10-29
        var expectedRecoveryStart = day150.AddDays(-89); // 2026-08-01 (90 inclusive days: Aug 1..Oct 29)
        var expectedGapStart = day0.AddDays(1);          // 2026-06-02
        var expectedGapEnd = expectedRecoveryStart.AddDays(-1); // 2026-07-31 (60 days)

        // Act: Synchronize after 150 days of inactivity
        var (db2, uow2, service2) = CreateRelationalScope();
        await using (db2)
        using (uow2)
        {
            var syncResult = await service2.SynchronizePlatformAsync(client.Id, platform.Id);

            Assert.True(syncResult.Success);
            Assert.False(syncResult.IsInitialImport);
            Assert.Equal(expectedRecoveryStart, syncResult.SyncedFromDate);
            Assert.Equal(day150, syncResult.SyncedToDate);
            var resultGap = Assert.Single(syncResult.UnrecoveredGaps);
            Assert.Equal(expectedGapStart, resultGap.StartDate);
            Assert.Equal(expectedGapEnd, resultGap.EndDate);
            Assert.Equal(60, resultGap.MissingDays);

            // Verify ONLY the 90-day window was queried from Google Ads (in 7-day chunks)
            var queriedDates = service2.RecordedAdMetricQueries
                .SelectMany(q => Enumerable.Range(0, q.EndDate.DayNumber - q.StartDate.DayNumber + 1)
                    .Select(offset => q.StartDate.AddDays(offset)))
                .ToList();
            Assert.Equal(90, queriedDates.Count);
            Assert.Equal(expectedRecoveryStart, queriedDates.First());
            Assert.Equal(day150, queriedDates.Last());
        }

        // Verify DB: UnrecoveredSyncGapsJson recorded 60-day gap AND older 6-month historical data still stored
        await using (var verifyDb = CreateDbContext())
        {
            var dbPlatform = await verifyDb.platform.AsNoTracking().SingleAsync(p => p.Id == platform.Id);
            var storedGaps = SyncGapHelper.ParseGaps(dbPlatform.UnrecoveredSyncGapsJson);
            var gap = Assert.Single(storedGaps);
            Assert.Equal(expectedGapStart, gap.StartDate);
            Assert.Equal(expectedGapEnd, gap.EndDate);
            Assert.Equal(60, gap.MissingDays);

            // Historical metrics before the 90-day window (from initial 6-month import) were NOT deleted
            var oldestStoredDate = await verifyDb.AdDailyMetrics
                .Where(m => m.Ad.Adset.Campaign.PlatformId == platform.Id)
                .MinAsync(m => m.Date);
            Assert.True(oldestStoredDate < expectedRecoveryStart);
            Assert.Equal(GoogleAdsService.GetInitialSyncStartDate(day0), oldestStoredDate);

            // PlatformService also exposes the gap DTO
            var platformService = new PlatformService(new UnitOfWork(
                verifyDb,
                new AdRepo(verifyDb), new AdSetRepo(verifyDb), new AssignmentRepo(verifyDb),
                new AssociateProfileRepo(verifyDb), new AssociateTeamRepo(verifyDb), new CampaignRepo(verifyDb),
                new ClientRepo(verifyDb), new PlatformRepo(verifyDb), new UserRepo(verifyDb),
                new RefreshTokenRepo(verifyDb), new ClientTargetRepo(verifyDb), new AdDailyMetricsRepo(verifyDb),
                new SearchTermRepo(verifyDb), new ExchangeRateRepo(verifyDb), new OAuthConnectionRepo(verifyDb)));
            var platformDto = await platformService.GetPlatformByIdAsync(platform.Id);
            Assert.NotNull(platformDto);
            Assert.Single(platformDto!.UnrecoveredGaps);
            Assert.Equal(60, platformDto.UnrecoveredGaps[0].MissingDays);
        }
    }

    // ─── Integration Tests: Failure Handling & Retry Safety ──────────────────────────────────

    [Fact]
    public async Task PartialFailureDuring90DayRecovery_DoesNotPrematurelyRecordOrDuplicateGap_AndResumesAcrossMidnight()
    {
        // Arrange: Last synced on 2026-06-01; advance 150 days -> 2026-10-29
        var lastSyncTime = _timeProvider.GetUtcNow();
        var (client, platform) = await SeedPlatformAsync("2222222222", "Partial 90d Client", lastSyncTime, lastSyncTime);
        var day0 = DateOnly.FromDateTime(lastSyncTime.UtcDateTime);

        _timeProvider.Advance(TimeSpan.FromDays(150));
        var attempt1Today = DateOnly.FromDateTime(_timeProvider.GetUtcNow().UtcDateTime); // 2026-10-29
        var attempt1RecoveryStart = attempt1Today.AddDays(-89); // 2026-08-01
        var attempt1Chunks = GoogleAdsService.BuildDateChunks(attempt1RecoveryStart, attempt1Today);
        var failChunk = attempt1Chunks[4]; // fail on 5th chunk (4 chunks = 28 days persisted)

        // Act 1: Partial failure on chunk 5
        var (db1, uow1, service1) = CreateRelationalScope();
        await using (db1)
        using (uow1)
        {
            var defaultQuery = service1.QueryDailyMetricsFunc;
            service1.QueryDailyMetricsFunc = (cid, start, end) =>
            {
                if (start == failChunk.StartDate)
                    throw new RpcException(new Status(StatusCode.PermissionDenied, "Simulated failure on chunk 5"));
                return defaultQuery(cid, start, end);
            };

            var partialResult = await service1.SynchronizePlatformAsync(client.Id, platform.Id);
            Assert.False(partialResult.Success);
            Assert.Equal(SyncStatus.PartiallySucceeded.ToString(), partialResult.SyncStatus);
        }

        // Gap must NOT be prematurely recorded before sync finishes
        await using (var midDb = CreateDbContext())
        {
            var dbPlatform = await midDb.platform.AsNoTracking().SingleAsync(p => p.Id == platform.Id);
            Assert.Equal(SyncStatus.PartiallySucceeded, dbPlatform.LastSyncStatus);
            Assert.Equal(lastSyncTime, dbPlatform.LastSyncedAt);
            Assert.Null(dbPlatform.UnrecoveredSyncGapsJson);
            Assert.Equal(attempt1RecoveryStart, dbPlatform.SyncRangeStartDate);
            Assert.Equal(attempt1Chunks[3].EndDate, dbPlatform.LastCompletedChunkEndDate);
        }

        // Advance 2 days (now 2026-10-31, 152 days after day0) and retry
        _timeProvider.Advance(TimeSpan.FromDays(2));
        var attempt2Today = DateOnly.FromDateTime(_timeProvider.GetUtcNow().UtcDateTime);

        var (db2, uow2, service2) = CreateRelationalScope();
        await using (db2)
        using (uow2)
        {
            var retryResult = await service2.SynchronizePlatformAsync(client.Id, platform.Id);

            Assert.True(retryResult.Success);
            // Resumed from chunk 5 (did not re-fetch chunks 1..4) and covered through 2026-10-31
            Assert.Equal(failChunk.StartDate, service2.RecordedAdMetricQueries.First().StartDate);
            Assert.Equal(attempt2Today, service2.RecordedAdMetricQueries.Last().EndDate);
            Assert.Equal(attempt1RecoveryStart, retryResult.SyncedFromDate);
            Assert.Equal(attempt2Today, retryResult.SyncedToDate);

            // Gap is STILL 2026-06-02..2026-07-31 (60 days), NOT extended to Aug 2 because Aug 1..28 were already committed
            var retryGap = Assert.Single(retryResult.UnrecoveredGaps);
            Assert.Equal(day0.AddDays(1), retryGap.StartDate);
            Assert.Equal(attempt1RecoveryStart.AddDays(-1), retryGap.EndDate);
            Assert.Equal(60, retryGap.MissingDays);
        }

        // Act 3: Subsequent sync fails on chunk 1 -> previously recorded gap must remain intact and never be lost!
        _timeProvider.Advance(TimeSpan.FromDays(1));
        var (db3, uow3, service3) = CreateRelationalScope();
        await using (db3)
        using (uow3)
        {
            service3.QueryDailyMetricsFunc = (_, _, _) =>
                throw new RpcException(new Status(StatusCode.Unavailable, "Simulated failure"));

            var failedLater = await service3.SynchronizePlatformAsync(client.Id, platform.Id);
            Assert.False(failedLater.Success);
            Assert.Single(failedLater.UnrecoveredGaps);
        }

        await using (var finalDb = CreateDbContext())
        {
            var dbPlatform = await finalDb.platform.AsNoTracking().SingleAsync(p => p.Id == platform.Id);
            var gaps = SyncGapHelper.ParseGaps(dbPlatform.UnrecoveredSyncGapsJson);
            var gap = Assert.Single(gaps);
            Assert.Equal(60, gap.MissingDays);
        }
    }

    // ─── Integration Tests: Interrupted Recoverable Sync vs Long Inactivity ──────────────────

    [Fact]
    public async Task InterruptedRecoverableSync_ResumedAfter90DaysFromLastSyncedAt_DoesNotMarkRecoveredDatesAsUnrecovered()
    {
        // Arrange: Last synced on Day 0 (2026-06-01)
        var day0Time = _timeProvider.GetUtcNow();
        var (client, platform) = await SeedPlatformAsync("3333333333", "Interrupted Recoverable Client", day0Time, day0Time);
        var day0 = DateOnly.FromDateTime(day0Time.UtcDateTime);

        // Advance 80 days (within 90-day limit): sync starts for Day 0..Day 80, commits chunks 1..5 (Day 0..Day 34), then fails
        _timeProvider.Advance(TimeSpan.FromDays(80));
        var day80Chunks = GoogleAdsService.BuildDateChunks(day0, day0.AddDays(80));
        var failChunk = day80Chunks[5]; // fails on chunk 6; chunks 1..5 (35 days: Day 0..Day 34) commit

        var (db1, uow1, service1) = CreateRelationalScope();
        await using (db1)
        using (uow1)
        {
            var defaultQuery = service1.QueryDailyMetricsFunc;
            service1.QueryDailyMetricsFunc = (cid, start, end) =>
            {
                if (start == failChunk.StartDate)
                    throw new RpcException(new Status(StatusCode.PermissionDenied, "Mid-sync interruption"));
                return defaultQuery(cid, start, end);
            };

            var partialResult = await service1.SynchronizePlatformAsync(client.Id, platform.Id);
            Assert.False(partialResult.Success);
            Assert.Equal(SyncStatus.PartiallySucceeded.ToString(), partialResult.SyncStatus);
        }

        // Advance 15 more days -> now 95 days since LastSyncedAt (Day 0), but only 61 days since LastCompletedChunkEndDate (Day 34)
        _timeProvider.Advance(TimeSpan.FromDays(15));
        var day95 = DateOnly.FromDateTime(_timeProvider.GetUtcNow().UtcDateTime);

        // Act: Retry on Day 95
        var (db2, uow2, service2) = CreateRelationalScope();
        await using (db2)
        using (uow2)
        {
            var resumeResult = await service2.SynchronizePlatformAsync(client.Id, platform.Id);

            Assert.True(resumeResult.Success);
            Assert.Empty(resumeResult.UnrecoveredGaps);
            Assert.Equal(day0, resumeResult.SyncedFromDate);
            Assert.Equal(day95, resumeResult.SyncedToDate);
            Assert.Equal(day0.AddDays(35), service2.RecordedAdMetricQueries.First().StartDate);
        }

        await using var verifyDb = CreateDbContext();
        var dbPlatform = await verifyDb.platform.AsNoTracking().SingleAsync(p => p.Id == platform.Id);
        Assert.Null(dbPlatform.UnrecoveredSyncGapsJson);

        var storedDates = await verifyDb.AdDailyMetrics
            .Where(m => m.Ad.Adset.Campaign.PlatformId == platform.Id)
            .Select(m => m.Date)
            .ToListAsync();
        Assert.Equal(96, storedDates.Count);
        Assert.Equal(96, storedDates.Distinct().Count());
    }

    // ─── Integration Tests: Multiple Distinct Long-Inactivity Gaps ──────────────────────────

    [Fact]
    public async Task MultipleLongInactivityPeriods_PreservesAllDistinctGapsWithoutDuplication()
    {
        var day0Time = _timeProvider.GetUtcNow();
        var (client, platform) = await SeedPlatformAsync("4444444444", "Multi-Gap Client", day0Time, day0Time);
        var day0 = DateOnly.FromDateTime(day0Time.UtcDateTime);

        // Outage 1: 150 days -> 60-day gap
        _timeProvider.Advance(TimeSpan.FromDays(150));
        var (db1, uow1, service1) = CreateRelationalScope();
        await using (db1)
        using (uow1)
        {
            var res1 = await service1.SynchronizePlatformAsync(client.Id, platform.Id);
            Assert.True(res1.Success);
            Assert.Single(res1.UnrecoveredGaps);
        }

        // Normal sync 2 days later -> no new gap, first gap preserved
        _timeProvider.Advance(TimeSpan.FromDays(2));
        var (db2, uow2, service2) = CreateRelationalScope();
        await using (db2)
        using (uow2)
        {
            var res2 = await service2.SynchronizePlatformAsync(client.Id, platform.Id);
            Assert.True(res2.Success);
            Assert.Single(res2.UnrecoveredGaps);
        }

        // Outage 2: 120 days -> 30-day gap
        _timeProvider.Advance(TimeSpan.FromDays(120));
        var (db3, uow3, service3) = CreateRelationalScope();
        await using (db3)
        using (uow3)
        {
            var res3 = await service3.SynchronizePlatformAsync(client.Id, platform.Id);
            Assert.True(res3.Success);
            Assert.Equal(2, res3.UnrecoveredGaps.Count);
            Assert.Equal(60, res3.UnrecoveredGaps[0].MissingDays);
            Assert.Equal(30, res3.UnrecoveredGaps[1].MissingDays);
            Assert.Equal(day0.AddDays(1), res3.UnrecoveredGaps[0].StartDate);
        }
    }
}
