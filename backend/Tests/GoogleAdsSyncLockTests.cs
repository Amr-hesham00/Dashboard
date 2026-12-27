using Dashboard.Application.DTOs;
using Dashboard.Application.Helpers;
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
/// SQL Server relational tests for Google Ads sync lock acquisition, expiration recovery,
/// long-running renewal, lock release, crash resumption, and stale-owner fencing.
/// </summary>
public sealed class GoogleAdsSyncLockTests : IAsyncLifetime
{
    private const string TestClientId = "243100354746-ts5ocku0ekqb382ccgvmktd4dtlijmvs.apps.googleusercontent.com";
    private const string TestClientSecret = "mock_super_secret_client_key_12345";
    private const string TestRedirectUri = "https://localhost:3000/api/google-ads/callback";
    private const string ManagerUserId = "sync-lock-manager-user";

    private readonly string _databaseName;
    private readonly string _connectionString;
    private readonly FakeTimeProvider _timeProvider;
    private readonly IConfiguration _configuration;
    private readonly IDataProtectionProvider _dataProtectionProvider;
    private readonly OAuthStateStore _stateStore;

    public GoogleAdsSyncLockTests()
    {
        _databaseName = $"Dashboard_SyncLockTest_{Guid.NewGuid():N}";
        _connectionString = $"Server=(localdb)\\MSSQLLocalDB;Database={_databaseName};Trusted_Connection=True;MultipleActiveResultSets=true;TrustServerCertificate=True;";
        _timeProvider = new FakeTimeProvider(new DateTimeOffset(2026, 12, 2, 10, 0, 0, TimeSpan.Zero));

        var settings = new Dictionary<string, string?>
        {
            ["GoogleOAuth:ClientId"] = TestClientId,
            ["GoogleOAuth:ClientSecret"] = TestClientSecret,
            ["GoogleOAuth:RedirectUri"] = TestRedirectUri,
            ["GoogleAds:DeveloperToken"] = "test-dev-token-lock"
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
            UserName = "synclock@example.com",
            NormalizedUserName = "SYNCLOCK@EXAMPLE.COM",
            Email = "synclock@example.com",
            NormalizedEmail = "SYNCLOCK@EXAMPLE.COM",
            FirstName = "Sync",
            LastName = "Lock",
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

    private static List<GoogleAdsDailyMetricRecordDto> BuildDailyRows(DateOnly start, DateOnly end, long impressions)
    {
        var rows = new List<GoogleAdsDailyMetricRecordDto>();
        for (var d = start; d <= end; d = d.AddDays(1))
        {
            rows.Add(new GoogleAdsDailyMetricRecordDto
            {
                AdExternalId = "ad-1",
                AdGroupExternalId = "ag-1",
                CampaignExternalId = "camp-1",
                Date = d,
                Impressions = impressions,
                Clicks = 10,
                CostMicros = 10_000_000L,
                Conversions = 1,
                ConversionsValue = 50.0
            });
        }
        return rows;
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
                    AccessToken = "ya29.lock_test_token",
                    ExpiresIn = 3600,
                    TokenType = "Bearer"
                })
            });
        return mockHttp.Object;
    }

    private (AppDbContext Db, UnitOfWork Uow, TestGoogleAdsPlatformHarness Service) CreateRelationalScope()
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

        var service = new TestGoogleAdsPlatformHarness
        {
            QueryAccountDetailsFunc = customerId => new GoogleAdsAccountDetailsDto
            {
                CustomerId = customerId,
                DescriptiveName = $"Account {customerId}",
                CurrencyCode = "SAR",
                TimeZone = "Asia/Riyadh"
            },
            QueryCampaignsFunc = _ => new List<GoogleAdsCampaignRecordDto>
            {
                new() { ExternalId = "camp-1", Name = "Search Campaign", Status = CampaignStatus.Active, ChannelType = "SEARCH" }
            },
            QueryAdGroupsFunc = _ => new List<GoogleAdsAdGroupRecordDto>
            {
                new() { ExternalId = "ag-1", CampaignExternalId = "camp-1", Name = "AdGroup 1", Status = AdSetStatus.Active }
            },
            QueryAdsFunc = _ => new List<GoogleAdsAdRecordDto>
            {
                new() { ExternalId = "ad-1", AdGroupExternalId = "ag-1", CampaignExternalId = "camp-1", Name = "Ad 1", Headline = "Headline 1", Status = AdStatus.Active }
            },
            QueryDailyMetricsFunc = (_, start, end) =>
                Task.FromResult<IReadOnlyList<GoogleAdsDailyMetricRecordDto>>(BuildDailyRows(start, end, impressions: 100))
        };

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
            Mock.Of<ILogger<PlatformConnectionService>>(),
            new IPlatformAdsService[] { service });
        service.AttachServices(connectionService, uow, _timeProvider);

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
    public async Task NewSynchronization_AcquiresLockWithExpirationAndToken()
    {
        var lastSync = _timeProvider.GetUtcNow().AddDays(-1);
        var (client, platform) = await SeedPlatformAsync("1000000001", "Acquire Lock Client", lastSync, lastSync);

        var entered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        var (db, uow, service) = CreateRelationalScope();
        await using (db)
        using (uow)
        {
            service.QueryDailyMetricsFunc = async (_, start, end) =>
            {
                entered.TrySetResult(true);
                await release.Task;
                return BuildDailyRows(start, end, 100);
            };

            var syncTask = service.SynchronizePlatformAsync(client.Id, platform.Id);
            await entered.Task;

            await using var inspectDb = CreateDbContext();
            var lockedPlatform = await inspectDb.platform.AsNoTracking().SingleAsync(p => p.Id == platform.Id);
            Assert.Equal(SyncStatus.InProgress, lockedPlatform.LastSyncStatus);
            Assert.NotNull(lockedPlatform.SyncLockToken);
            Assert.Equal(_timeProvider.GetUtcNow() + PlatformSyncPolicy.Default.SyncLockDuration, lockedPlatform.SyncLockExpiresAt);

            release.SetResult(true);
            var result = await syncTask;
            Assert.True(result.Success);
        }
    }

    [Fact]
    public async Task ConcurrentSynchronization_WhileLockIsValid_RejectsSecondRequest()
    {
        var lastSync = _timeProvider.GetUtcNow().AddDays(-1);
        var (client, platform) = await SeedPlatformAsync("1000000002", "Reject Valid Lock Client", lastSync, lastSync);

        var entered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        var (db1, uow1, service1) = CreateRelationalScope();
        await using (db1)
        using (uow1)
        {
            service1.QueryDailyMetricsFunc = async (_, start, end) =>
            {
                entered.TrySetResult(true);
                await release.Task;
                return BuildDailyRows(start, end, 100);
            };

            var firstTask = service1.SynchronizePlatformAsync(client.Id, platform.Id);
            await entered.Task;

            // Advance 2 minutes (still within 5-minute lock window)
            _timeProvider.Advance(TimeSpan.FromMinutes(2));

            var (db2, uow2, service2) = CreateRelationalScope();
            await using (db2)
            using (uow2)
            {
                var secondResult = await service2.SynchronizePlatformAsync(client.Id, platform.Id);
                Assert.False(secondResult.Success);
                Assert.True(secondResult.SkippedBecauseRunning);
                Assert.Equal(GoogleOAuthErrorCodes.SyncAlreadyInProgress, secondResult.ErrorCode);
            }

            release.SetResult(true);
            var firstResult = await firstTask;
            Assert.True(firstResult.Success);
        }
    }

    [Fact]
    public async Task ExpiredLock_AllowsNewSynchronizationToAcquireLockAndComplete()
    {
        var lastSync = _timeProvider.GetUtcNow().AddDays(-1);
        var (client, platform) = await SeedPlatformAsync("1000000003", "Expired Lock Client", lastSync, lastSync);

        var abandonedToken = Guid.NewGuid();
        var expiredAt = _timeProvider.GetUtcNow().AddMinutes(-1);

        await using (var seedLockDb = CreateDbContext())
        {
            await seedLockDb.platform
                .Where(p => p.Id == platform.Id)
                .ExecuteUpdateAsync(s => s
                    .SetProperty(p => p.LastSyncStatus, SyncStatus.InProgress)
                    .SetProperty(p => p.SyncLockToken, abandonedToken)
                    .SetProperty(p => p.SyncLockExpiresAt, expiredAt));
        }

        var (db, uow, service) = CreateRelationalScope();
        await using (db)
        using (uow)
        {
            var result = await service.SynchronizePlatformAsync(client.Id, platform.Id);

            Assert.True(result.Success);
            Assert.Equal(SyncStatus.Succeeded.ToString(), result.SyncStatus);
        }

        await using var verifyDb = CreateDbContext();
        var dbPlatform = await verifyDb.platform.AsNoTracking().SingleAsync(p => p.Id == platform.Id);
        Assert.Equal(SyncStatus.Succeeded, dbPlatform.LastSyncStatus);
        Assert.Null(dbPlatform.SyncLockToken);
        Assert.Null(dbPlatform.SyncLockExpiresAt);
    }

    [Fact]
    public async Task LongRunningSynchronization_RenewsLockAcrossChunks()
    {
        // 16 days -> 3 chunks (7 + 7 + 2 days)
        var lastSync = _timeProvider.GetUtcNow().AddDays(-15);
        var recentBackfill = _timeProvider.GetUtcNow().AddDays(-1);
        var (client, platform) = await SeedPlatformAsync("1000000004", "Long Running Renewal Client", lastSync, recentBackfill);

        var observedTokens = new List<Guid?>();
        var observedExpirations = new List<DateTimeOffset?>();

        var (db, uow, service) = CreateRelationalScope();
        await using (db)
        using (uow)
        {
            service.QueryDailyMetricsFunc = async (_, start, end) =>
            {
                await using var inspectDb = CreateDbContext();
                var current = await inspectDb.platform.AsNoTracking().SingleAsync(p => p.Id == platform.Id);
                observedTokens.Add(current.SyncLockToken);
                observedExpirations.Add(current.SyncLockExpiresAt);

                // Simulate a chunk taking 3 minutes (3 chunks * 3m = 9m > 5m initial TTL)
                _timeProvider.Advance(TimeSpan.FromMinutes(3));
                return BuildDailyRows(start, end, 100);
            };

            var result = await service.SynchronizePlatformAsync(client.Id, platform.Id);
            Assert.True(result.Success);
        }

        Assert.Equal(3, observedTokens.Count);
        Assert.All(observedTokens, t => Assert.NotNull(t));
        Assert.Single(observedTokens.Distinct());

        // Each chunk renewed SyncLockExpiresAt forward past the previous expiration
        Assert.True(observedExpirations[1] > observedExpirations[0]);
        Assert.True(observedExpirations[2] > observedExpirations[1]);

        await using var verifyDb = CreateDbContext();
        var finalPlatform = await verifyDb.platform.AsNoTracking().SingleAsync(p => p.Id == platform.Id);
        Assert.Equal(SyncStatus.Succeeded, finalPlatform.LastSyncStatus);
        Assert.Null(finalPlatform.SyncLockToken);
        Assert.Null(finalPlatform.SyncLockExpiresAt);
    }

    [Fact]
    public async Task FailedSynchronization_ReleasesLockAndClearsExpiration()
    {
        var lastSync = _timeProvider.GetUtcNow().AddDays(-1);
        var (client, platform) = await SeedPlatformAsync("1000000005", "Failed Release Lock Client", lastSync, lastSync);

        var (db1, uow1, service1) = CreateRelationalScope();
        await using (db1)
        using (uow1)
        {
            service1.QueryDailyMetricsFunc = (_, _, _) =>
                throw new RpcException(new Status(StatusCode.Unavailable, "Simulated API error"));

            var failResult = await service1.SynchronizePlatformAsync(client.Id, platform.Id);
            Assert.False(failResult.Success);
            Assert.Equal(SyncStatus.Failed.ToString(), failResult.SyncStatus);
        }

        await using (var verifyDb = CreateDbContext())
        {
            var dbPlatform = await verifyDb.platform.AsNoTracking().SingleAsync(p => p.Id == platform.Id);
            Assert.Equal(SyncStatus.Failed, dbPlatform.LastSyncStatus);
            Assert.Null(dbPlatform.SyncLockToken);
            Assert.Null(dbPlatform.SyncLockExpiresAt);
        }

        // Subsequent retry acquires immediately without waiting for expiration
        var (db2, uow2, service2) = CreateRelationalScope();
        await using (db2)
        using (uow2)
        {
            var retryResult = await service2.SynchronizePlatformAsync(client.Id, platform.Id);
            Assert.True(retryResult.Success);
        }
    }

    [Fact]
    public async Task SuccessfulSynchronization_ReleasesLockAndClearsExpiration()
    {
        var lastSync = _timeProvider.GetUtcNow().AddDays(-1);
        var (client, platform) = await SeedPlatformAsync("1000000006", "Success Release Lock Client", lastSync, lastSync);

        var (db, uow, service) = CreateRelationalScope();
        await using (db)
        using (uow)
        {
            var result = await service.SynchronizePlatformAsync(client.Id, platform.Id);
            Assert.True(result.Success);
            Assert.Equal(SyncStatus.Succeeded.ToString(), result.SyncStatus);
        }

        await using var verifyDb = CreateDbContext();
        var dbPlatform = await verifyDb.platform.AsNoTracking().SingleAsync(p => p.Id == platform.Id);
        Assert.Equal(SyncStatus.Succeeded, dbPlatform.LastSyncStatus);
        Assert.Null(dbPlatform.SyncLockToken);
        Assert.Null(dbPlatform.SyncLockExpiresAt);
    }

    [Fact]
    public async Task CrashRecoveryAfterCommittedChunks_PreservesChunksAndResumesFromCheckpoint()
    {
        // Range: Nov 18 .. Dec 2 (15 days = 3 chunks: Nov 18..24, Nov 25..Dec 1, Dec 2..2)
        var oldSyncTime = new DateTimeOffset(2026, 11, 18, 10, 0, 0, TimeSpan.Zero);
        var recentBackfill = _timeProvider.GetUtcNow().AddDays(-1);
        var (client, platform) = await SeedPlatformAsync("1000000007", "Crash Recovery Client", oldSyncTime, recentBackfill);

        var chunk2Reached = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var neverRelease = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        // Start sync 1: chunk 1 (Nov 18..24) commits durably, then process "crashes" on chunk 2 without releasing lock
        var (db1, uow1, service1) = CreateRelationalScope();
        await using (db1)
        using (uow1)
        {
            int chunkCalls = 0;
            service1.QueryDailyMetricsFunc = async (_, start, end) =>
            {
                chunkCalls++;
                if (chunkCalls == 2)
                {
                    chunk2Reached.TrySetResult(true);
                    await neverRelease.Task;
                }
                return BuildDailyRows(start, end, 100);
            };

            var crashedTask = service1.SynchronizePlatformAsync(client.Id, platform.Id);
            await chunk2Reached.Task;

            // Verify chunk 1 data & checkpoint exist while lock is still abandoned as InProgress
            await using (var midDb = CreateDbContext())
            {
                var dbPlatform = await midDb.platform.AsNoTracking().SingleAsync(p => p.Id == platform.Id);
                Assert.Equal(SyncStatus.InProgress, dbPlatform.LastSyncStatus);
                Assert.NotNull(dbPlatform.SyncLockToken);
                Assert.Equal(new DateOnly(2026, 11, 24), dbPlatform.LastCompletedChunkEndDate);
                Assert.Equal(7, await midDb.AdDailyMetrics.CountAsync(m => m.Ad.Adset.Campaign.PlatformId == platform.Id));
            }

            // Advance past the 5-minute lock expiration so recovery can take over
            _timeProvider.Advance(TimeSpan.FromMinutes(6));

            var (db2, uow2, service2) = CreateRelationalScope();
            await using (db2)
            using (uow2)
            {
                var recoveryResult = await service2.SynchronizePlatformAsync(client.Id, platform.Id);

                Assert.True(recoveryResult.Success);
                Assert.Equal(SyncStatus.Succeeded.ToString(), recoveryResult.SyncStatus);

                // Must resume from Nov 25 without re-fetching Nov 18..24
                Assert.Equal(
                    new[]
                    {
                        (new DateOnly(2026, 11, 25), new DateOnly(2026, 12, 1)),
                        (new DateOnly(2026, 12, 2), new DateOnly(2026, 12, 2))
                    },
                    service2.RecordedAdMetricQueries);
            }

            await using (var verifyDb = CreateDbContext())
            {
                var finalPlatform = await verifyDb.platform.AsNoTracking().SingleAsync(p => p.Id == platform.Id);
                Assert.Equal(SyncStatus.Succeeded, finalPlatform.LastSyncStatus);
                Assert.Null(finalPlatform.SyncLockToken);
                Assert.Null(finalPlatform.SyncLockExpiresAt);
                Assert.Null(finalPlatform.LastCompletedChunkEndDate);

                // Nov 18..Dec 2 = 15 unique days preserved
                var dates = await verifyDb.AdDailyMetrics
                    .Where(m => m.Ad.Adset.Campaign.PlatformId == platform.Id)
                    .Select(m => m.Date)
                    .ToListAsync();
                Assert.Equal(15, dates.Count);
                Assert.Equal(15, dates.Distinct().Count());
            }

            neverRelease.TrySetCanceled();
            try
            {
                await crashedTask;
            }
            catch (OperationCanceledException)
            {
            }
        }
    }

    [Fact]
    public async Task StaleProcess_CannotWriteDataOrReleaseLockAfterNewOwnerAcquiresExpiredLock()
    {
        var lastSync = _timeProvider.GetUtcNow().AddDays(-1);
        var (client, platform) = await SeedPlatformAsync("1000000008", "Stale Process Fencing Client", lastSync, lastSync);

        var oldEntered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var oldRelease = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var newEntered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var newRelease = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        var (dbOld, uowOld, oldService) = CreateRelationalScope();
        await using (dbOld)
        using (uowOld)
        {
            oldService.QueryDailyMetricsFunc = async (_, start, end) =>
            {
                oldEntered.TrySetResult(true);
                await oldRelease.Task;
                // Distinct stale value (999) that must NEVER be persisted
                return BuildDailyRows(start, end, impressions: 999);
            };

            var oldTask = oldService.SynchronizePlatformAsync(client.Id, platform.Id);
            await oldEntered.Task;

            // Expire old lock
            _timeProvider.Advance(TimeSpan.FromMinutes(6));

            var (dbNew, uowNew, newService) = CreateRelationalScope();
            await using (dbNew)
            using (uowNew)
            {
                newService.QueryDailyMetricsFunc = async (_, start, end) =>
                {
                    newEntered.TrySetResult(true);
                    await newRelease.Task;
                    return BuildDailyRows(start, end, impressions: 250);
                };

                var newTask = newService.SynchronizePlatformAsync(client.Id, platform.Id);
                await newEntered.Task;

                Guid? newOwnerToken;
                await using (var inspectDb = CreateDbContext())
                {
                    var lockedByNew = await inspectDb.platform.AsNoTracking().SingleAsync(p => p.Id == platform.Id);
                    newOwnerToken = lockedByNew.SyncLockToken;
                    Assert.Equal(SyncStatus.InProgress, lockedByNew.LastSyncStatus);
                    Assert.NotNull(newOwnerToken);
                }

                // Wake up stale process while new process holds the lock
                oldRelease.SetResult(true);
                var oldResult = await oldTask;

                Assert.False(oldResult.Success);
                Assert.True(oldResult.SkippedBecauseRunning);
                Assert.Equal(GoogleOAuthErrorCodes.SyncAlreadyInProgress, oldResult.ErrorCode);

                // New owner's lock and DB must be completely untouched by old process
                await using (var inspectAfterOldDb = CreateDbContext())
                {
                    var stillLockedByNew = await inspectAfterOldDb.platform.AsNoTracking().SingleAsync(p => p.Id == platform.Id);
                    Assert.Equal(SyncStatus.InProgress, stillLockedByNew.LastSyncStatus);
                    Assert.Equal(newOwnerToken, stillLockedByNew.SyncLockToken);
                    Assert.Equal(0, await inspectAfterOldDb.AdDailyMetrics.CountAsync(m => m.Ad.Adset.Campaign.PlatformId == platform.Id));
                }

                // Release new owner and verify its data persists cleanly
                newRelease.SetResult(true);
                var newResult = await newTask;
                Assert.True(newResult.Success);
            }
        }

        await using var verifyDb = CreateDbContext();
        var metrics = await verifyDb.AdDailyMetrics
            .Where(m => m.Ad.Adset.Campaign.PlatformId == platform.Id)
            .ToListAsync();
        Assert.NotEmpty(metrics);
        Assert.All(metrics, m => Assert.Equal(250, m.Impressions));
    }

    [Fact]
    public async Task StaleProcessFailure_CannotReleaseNewerOwnersLock()
    {
        var lastSync = _timeProvider.GetUtcNow().AddDays(-1);
        var (client, platform) = await SeedPlatformAsync("1000000009", "Stale Failure Fencing Client", lastSync, lastSync);

        var oldEntered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var oldRelease = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var newEntered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var newRelease = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        var (dbOld, uowOld, oldService) = CreateRelationalScope();
        await using (dbOld)
        using (uowOld)
        {
            oldService.QueryDailyMetricsFunc = async (_, _, _) =>
            {
                oldEntered.TrySetResult(true);
                await oldRelease.Task;
                throw new RpcException(new Status(StatusCode.Unavailable, "Stale process failed after losing lock."));
            };

            var oldTask = oldService.SynchronizePlatformAsync(client.Id, platform.Id);
            await oldEntered.Task;

            _timeProvider.Advance(TimeSpan.FromMinutes(6));

            var (dbNew, uowNew, newService) = CreateRelationalScope();
            await using (dbNew)
            using (uowNew)
            {
                newService.QueryDailyMetricsFunc = async (_, start, end) =>
                {
                    newEntered.TrySetResult(true);
                    await newRelease.Task;
                    return BuildDailyRows(start, end, impressions: 300);
                };

                var newTask = newService.SynchronizePlatformAsync(client.Id, platform.Id);
                await newEntered.Task;

                Guid? newOwnerToken;
                await using (var inspectDb = CreateDbContext())
                {
                    var lockedByNew = await inspectDb.platform.AsNoTracking().SingleAsync(p => p.Id == platform.Id);
                    newOwnerToken = lockedByNew.SyncLockToken;
                }

                // Stale process fails and calls MarkPlatformSyncFailedAsync -> must NOT release new owner's lock
                oldRelease.SetResult(true);
                var oldResult = await oldTask;
                Assert.False(oldResult.Success);

                await using (var verifyMidDb = CreateDbContext())
                {
                    var dbPlatform = await verifyMidDb.platform.AsNoTracking().SingleAsync(p => p.Id == platform.Id);
                    Assert.Equal(SyncStatus.InProgress, dbPlatform.LastSyncStatus);
                    Assert.Equal(newOwnerToken, dbPlatform.SyncLockToken);
                    Assert.Null(dbPlatform.LastSyncError);
                }

                newRelease.SetResult(true);
                var newResult = await newTask;
                Assert.True(newResult.Success);
            }
        }
    }

    [Fact]
    public async Task SyncLock_ProtectsMetaAdsAndIsolatesLocksPerPlatform()
    {
        var (client, googlePlatform) = await SeedPlatformAsync("1000000010", "Multi-Platform Lock Client");

        int metaPlatformId;
        await using (var seedDb = CreateDbContext())
        {
            var metaPlatform = new Platform
            {
                ClientId = client.Id,
                PlatformType = PlatformType.MetaAds,
                Status = PlatformStatus.Connected,
                Currency = Currency.USD,
                ExternalAccountId = "9876543210",
                AccountName = "Meta Test Account",
                TimeZone = "UTC",
                CreatedAt = _timeProvider.GetUtcNow()
            };
            seedDb.platform.Add(metaPlatform);
            await seedDb.SaveChangesAsync();
            metaPlatformId = metaPlatform.Id;
        }

        var now = _timeProvider.GetUtcNow();
        var expiresAt = now.AddMinutes(5);

        await using var db1 = CreateDbContext();
        var repo1 = new PlatformRepo(db1);
        await using var db2 = CreateDbContext();
        var repo2 = new PlatformRepo(db2);

        // Meta lock acquisition succeeds
        var metaToken = await repo1.TryAcquireSyncLockAsync(metaPlatformId, now, expiresAt);
        Assert.NotNull(metaToken);

        // Concurrent Meta lock acquisition while valid is rejected
        Assert.Null(await repo2.TryAcquireSyncLockAsync(metaPlatformId, now.AddMinutes(1), expiresAt.AddMinutes(1)));

        // Google lock on the SAME client is independent and succeeds
        var googleToken = await repo2.TryAcquireSyncLockAsync(googlePlatform.Id, now, expiresAt);
        Assert.NotNull(googleToken);

        // Wrong token cannot renew or release Meta lock
        var wrongToken = Guid.NewGuid();
        Assert.False(await repo2.RenewSyncLockAsync(metaPlatformId, wrongToken, expiresAt.AddMinutes(5)));
        Assert.False(await repo2.ReleaseSyncLockAsync(metaPlatformId, SyncStatus.Failed, "stale error", wrongToken));

        // Valid owner can renew and release Meta lock
        Assert.True(await repo1.RenewSyncLockAsync(metaPlatformId, metaToken.Value, expiresAt.AddMinutes(5)));

        // Expired lock can be taken over by a new owner, fencing out the previous owner
        var takeoverToken = await repo2.TryAcquireSyncLockAsync(metaPlatformId, expiresAt.AddMinutes(6), expiresAt.AddMinutes(11));
        Assert.NotNull(takeoverToken);
        Assert.NotEqual(metaToken.Value, takeoverToken.Value);
        Assert.False(await repo1.ReleaseSyncLockAsync(metaPlatformId, SyncStatus.Failed, "old owner", metaToken.Value));
        Assert.True(await repo2.ReleaseSyncLockAsync(metaPlatformId, SyncStatus.Succeeded, null, takeoverToken.Value));

        // Clean up Google lock
        Assert.True(await repo2.ReleaseSyncLockAsync(googlePlatform.Id, SyncStatus.Succeeded, null, googleToken.Value));
    }
}
