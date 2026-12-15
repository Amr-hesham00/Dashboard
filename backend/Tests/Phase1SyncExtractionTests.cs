using Dashboard.Application.DTOs;
using Dashboard.Application.Interfaces;
using Dashboard.Application.Services;
using Dashboard.Domain.Entities;
using Dashboard.Domain.Enums;
using Dashboard.Infrastructure;
using Dashboard.Infrastructure.Repositories;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Moq;

namespace Dashboard.Tests;

public class Phase1SyncExtractionTests
{
    [Fact]
    public void GoogleAdsService_StaticWindowHelpers_ForwardToSyncWindowPlannerIdentically()
    {
        var timestamp = new DateTimeOffset(2026, 12, 2, 22, 30, 0, TimeSpan.Zero);
        var accountToday = GoogleAdsService.GetAccountReportingDate(timestamp, "Asia/Riyadh");
        Assert.Equal(SyncWindowPlanner.GetAccountReportingDate(timestamp, "Asia/Riyadh"), accountToday);
        Assert.Equal(new DateOnly(2026, 12, 3), accountToday);

        var initialStart = GoogleAdsService.GetInitialSyncStartDate(accountToday);
        Assert.Equal(SyncWindowPlanner.GetInitialSyncStartDate(accountToday), initialStart);

        var plan1 = GoogleAdsService.CalculateSyncWindowPlan(
            accountToday,
            lastSyncDate: new DateOnly(2026, 8, 1),
            isBackfillDue: true,
            checkpointRangeStart: null,
            checkpointLastCompletedEnd: null);
        var plan2 = SyncWindowPlanner.CalculateSyncWindowPlan(
            accountToday,
            lastSyncDate: new DateOnly(2026, 8, 1),
            isBackfillDue: true,
            checkpointRangeStart: null,
            checkpointLastCompletedEnd: null);
        Assert.Equal(plan2.StartDate, plan1.StartDate);
        Assert.Equal(plan2.EffectiveRangeStart, plan1.EffectiveRangeStart);
        Assert.Equal(plan2.ResumeStartDate, plan1.ResumeStartDate);
        Assert.Equal(plan2.EndDate, plan1.EndDate);
        Assert.Equal(plan2.UsedValidCheckpoint, plan1.UsedValidCheckpoint);
        Assert.Equal(plan2.ShouldResetCheckpoint, plan1.ShouldResetCheckpoint);
        Assert.Equal(plan2.PendingUnrecoveredGaps, plan1.PendingUnrecoveredGaps);

        var chunks1 = GoogleAdsService.BuildDateChunks(initialStart, accountToday);
        var chunks2 = SyncWindowPlanner.BuildDateChunks(initialStart, accountToday);
        Assert.Equal(chunks2, chunks1);
    }

    [Fact]
    public void SyncWindowPlanner_RespectsCustomPlatformSyncPolicy()
    {
        var policy = new PlatformSyncPolicy
        {
            InitialImportMonths = 3,
            AutoRecoveryLimitDays = 30,
            BackfillWindowDays = 14,
            BackfillIntervalDays = 3,
            MaxDateChunkDays = 5
        };

        var accountToday = new DateOnly(2026, 12, 10);
        Assert.Equal(new DateOnly(2026, 9, 11), SyncWindowPlanner.GetInitialSyncStartDate(accountToday, policy));

        var plan = SyncWindowPlanner.CalculateSyncWindowPlan(
            accountToday,
            lastSyncDate: new DateOnly(2026, 10, 1), // 70 days ago > 30-day limit
            isBackfillDue: false,
            checkpointRangeStart: null,
            checkpointLastCompletedEnd: null,
            policy);

        Assert.Equal(new DateOnly(2026, 11, 11), plan.StartDate);
        var gap = Assert.Single(plan.PendingUnrecoveredGaps);
        Assert.Equal((new DateOnly(2026, 10, 2), new DateOnly(2026, 11, 10)), gap);

        var chunks = SyncWindowPlanner.BuildDateChunks(new DateOnly(2026, 12, 1), accountToday, policy);
        Assert.Equal(
            new[]
            {
                (new DateOnly(2026, 12, 1), new DateOnly(2026, 12, 5)),
                (new DateOnly(2026, 12, 6), new DateOnly(2026, 12, 10))
            },
            chunks);
    }

    [Fact]
    public async Task SyncRetryHelper_RetriesOnlyTransientFailuresUpToConfiguredMaxAttempts()
    {
        int transientAttempts = 0;
        var result = await SyncRetryHelper.ExecuteWithRetryAsync(
            _ =>
            {
                transientAttempts++;
                if (transientAttempts < 3)
                    throw new TimeoutException("Transient timeout");
                return Task.FromResult("ok");
            },
            ex => ex is TimeoutException,
            "acc-1",
            "TestOp",
            maxAttempts: 4,
            logger: Mock.Of<ILogger>(),
            baseDelay: TimeSpan.FromMilliseconds(1));

        Assert.Equal("ok", result);
        Assert.Equal(3, transientAttempts);

        int nonTransientAttempts = 0;
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            SyncRetryHelper.ExecuteWithRetryAsync<string>(
                _ =>
                {
                    nonTransientAttempts++;
                    throw new InvalidOperationException("Permanent error");
                },
                ex => ex is TimeoutException,
                "acc-1",
                "TestOp",
                maxAttempts: 4,
                logger: Mock.Of<ILogger>(),
                baseDelay: TimeSpan.FromMilliseconds(1)));

        Assert.Equal(1, nonTransientAttempts);
    }

    [Fact]
    public async Task PlatformSyncPersister_UpsertsCanonicalHierarchyAndMetrics_WithoutDuplicates_AndEnforcesPMaxExclusivity()
    {
        var dbOptions = new DbContextOptionsBuilder<AppDbContext>()
            .UseInMemoryDatabase($"PersisterTest_{Guid.NewGuid():N}")
            .Options;

        await using var db = new AppDbContext(dbOptions);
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

        var now = new DateTimeOffset(2026, 12, 1, 12, 0, 0, TimeSpan.Zero);
        var client = new Client
        {
            CompanyName = "Canonical Test Client",
            ManagerId = "mgr-1",
            UnitCurrency = Currency.USD,
            Website = "https://example.com",
            Email = "client@example.com",
            Phone = "+1234567890",
            Country = "US",
            BusinessModel = BusinessModel.Ecommerce,
            Status = ClientStatus.Active,
            CreatedAt = now
        };
        db.client.Add(client);
        await db.SaveChangesAsync();

        var platform = new Platform
        {
            ClientId = client.Id,
            PlatformType = PlatformType.GoogleAds,
            Status = PlatformStatus.Connected,
            Currency = Currency.USD,
            ExternalAccountId = "1234567890",
            CreatedAt = now
        };
        db.platform.Add(platform);
        await db.SaveChangesAsync();

        var persister = new PlatformSyncPersister(uow);
        await persister.ApplyAccountMetadataAsync(
            platform,
            new CanonicalAccountMetadata
            {
                ExternalAccountId = "1234567890",
                FormattedExternalId = "123-456-7890",
                AccountName = "Canonical Account",
                CurrencyCode = "EUR",
                TimeZone = "Europe/Berlin"
            });

        Assert.Equal(Currency.EUR, platform.Currency);
        Assert.Equal("Canonical Account", platform.AccountName);
        Assert.Equal("Europe/Berlin", platform.TimeZone);
        Assert.Equal("123-456-7890", client.ExternalId);

        var campaigns = new[]
        {
            new CanonicalCampaignRecord { ExternalId = "c-search", Name = "Search", ChannelType = "SEARCH", Status = CampaignStatus.Active },
            new CanonicalCampaignRecord { ExternalId = "c-pmax", Name = "PMax", ChannelType = "PERFORMANCE_MAX", Status = CampaignStatus.Active }
        };
        var adSets = new[]
        {
            new CanonicalAdSetRecord { ExternalId = "as-1", CampaignExternalId = "c-search", Name = "AdSet 1", Status = AdSetStatus.Active },
            new CanonicalAdSetRecord { ExternalId = "as-invalid-pmax", CampaignExternalId = "c-pmax", Name = "Invalid PMax AdSet", Status = AdSetStatus.Active }
        };
        var ads = new[]
        {
            new CanonicalAdRecord { ExternalId = "ad-1", AdSetExternalId = "as-1", CampaignExternalId = "c-search", Name = "Ad 1", Headline = "Buy Now", Status = AdStatus.Active }
        };
        var metricsDate = new DateOnly(2026, 11, 30);
        var metrics = new[]
        {
            new CanonicalDailyMetricRecord { AdExternalId = "ad-1", Date = metricsDate, Impressions = 500, Clicks = 25, Spend = 12.345678, Conversions = 3, Revenue = 150.5 }
        };

        var firstPersist = await persister.PersistSyncDataAsync(
            platform,
            campaigns,
            adSets,
            ads,
            metrics,
            metricsDate,
            metricsDate,
            now);

        Assert.Equal(2, firstPersist.Campaigns);
        Assert.Equal(1, firstPersist.AdSets);
        Assert.Equal(1, firstPersist.Ads);
        Assert.Equal(0, firstPersist.AssetGroups);
        Assert.Equal(1, firstPersist.Metrics);

        // Re-run with updated spend and AssetGroups (including invalid AssetGroup under Search campaign)
        var assetGroups = new[]
        {
            new CanonicalAssetGroupRecord { ExternalId = "ag-1", CampaignExternalId = "c-pmax", Name = "Asset Group 1", Status = AdSetStatus.Active },
            new CanonicalAssetGroupRecord { ExternalId = "ag-invalid-search", CampaignExternalId = "c-search", Name = "Invalid Search AssetGroup", Status = AdSetStatus.Active }
        };
        var updatedMetrics = new[]
        {
            new CanonicalDailyMetricRecord { AdExternalId = "ad-1", Date = metricsDate, Impressions = 600, Clicks = 30, Spend = 20.5, Conversions = 4, Revenue = 200.0 }
        };
        var agMetrics = new[]
        {
            new CanonicalDailyAssetGroupMetricRecord { AssetGroupExternalId = "ag-1", Date = metricsDate, Impressions = 1000, Clicks = 50, Spend = 30.25, Conversions = 5, Revenue = 300.0 }
        };

        var secondPersist = await persister.PersistSyncDataAsync(
            platform,
            campaigns,
            adSets,
            ads,
            updatedMetrics,
            metricsDate,
            metricsDate,
            now,
            assetGroups,
            agMetrics);

        Assert.Equal(1, secondPersist.AssetGroups);
        Assert.Equal(2, secondPersist.Metrics);

        Assert.Equal(2, await db.campaign.CountAsync());
        Assert.Equal(1, await db.adset.CountAsync());
        Assert.Equal(1, await db.ad.CountAsync());
        Assert.Equal(1, await db.AssetGroups.CountAsync());

        var storedAdMetric = await db.AdDailyMetrics.SingleAsync();
        Assert.Equal(600, storedAdMetric.Impressions);
        Assert.Equal(20.5, storedAdMetric.Spend);

        var storedAgMetric = await db.DailyAssetGroupMetrics.SingleAsync();
        Assert.Equal(1000, storedAgMetric.Impressions);
        Assert.Equal(30.25, storedAgMetric.Spend);
    }
}
