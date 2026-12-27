using System.Net;
using System.Net.Http.Json;
using Dashboard.Application.DTOs;
using Dashboard.Application.Helpers;
using Dashboard.Application.Interfaces.Services;
using Dashboard.Application.Services;
using Dashboard.Domain.Entities;
using Dashboard.Domain.Enums;
using Dashboard.Infrastructure;
using Dashboard.Infrastructure.Ads;
using Dashboard.Infrastructure.OAuth;
using Dashboard.Infrastructure.Repositories;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using Moq;
using Moq.Protected;

namespace Dashboard.Tests;

public class Phase5MetaAdsSyncTests : IAsyncLifetime
{
    private const string TestAppId = "1137594932217018";
    private const string TestAppSecret = "meta_sync_test_secret";
    private const string TestRedirectUri = "https://localhost:7057/api/integrations/meta-ads/callback";
    private const string TestApiVersion = "v27.0";
    private const string TestUserId = "meta-sync-manager-user";
    private const string TestAccountId = "123456789012345";

    private readonly string _databaseName;
    private readonly string _connectionString;
    private readonly FakeTimeProvider _timeProvider;
    private readonly IConfiguration _configuration;
    private readonly IDataProtectionProvider _dataProtectionProvider;

    public Phase5MetaAdsSyncTests()
    {
        _databaseName = $"Dashboard_MetaSyncTest_{Guid.NewGuid():N}";
        _connectionString = $"Server=(localdb)\\MSSQLLocalDB;Database={_databaseName};Trusted_Connection=True;MultipleActiveResultSets=true;TrustServerCertificate=True;";
        _timeProvider = new FakeTimeProvider(new DateTimeOffset(2026, 12, 21, 12, 0, 0, TimeSpan.Zero));
        _configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["MetaOAuth:AppId"] = TestAppId,
                ["MetaOAuth:AppSecret"] = TestAppSecret,
                ["MetaOAuth:RedirectUri"] = TestRedirectUri,
                ["MetaAds:ApiVersion"] = TestApiVersion
            })
            .Build();
        _dataProtectionProvider = new EphemeralDataProtectionProvider();
    }

    public async Task InitializeAsync()
    {
        await using var db = CreateDbContext();
        await db.Database.MigrateAsync();

        db.Users.Add(new AppUser
        {
            Id = TestUserId,
            UserName = "metasync@example.com",
            NormalizedUserName = "METASYNC@EXAMPLE.COM",
            Email = "metasync@example.com",
            NormalizedEmail = "METASYNC@EXAMPLE.COM",
            FirstName = "Meta",
            LastName = "Sync",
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

    private AppDbContext CreateDbContext() =>
        new(new DbContextOptionsBuilder<AppDbContext>().UseSqlServer(_connectionString).Options);

    private UnitOfWork CreateUnitOfWork(AppDbContext db) =>
        new(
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

    private static HttpResponseMessage JsonResponse(HttpStatusCode statusCode, object body) =>
        new(statusCode) { Content = JsonContent.Create(body) };

    private static Mock<HttpMessageHandler> CreateRoutingHandler(
        Func<HttpRequestMessage, HttpResponseMessage> responder)
    {
        var handler = new Mock<HttpMessageHandler>();
        handler.Protected()
            .Setup<Task<HttpResponseMessage>>(
                "SendAsync",
                ItExpr.IsAny<HttpRequestMessage>(),
                ItExpr.IsAny<CancellationToken>())
            .ReturnsAsync((HttpRequestMessage req, CancellationToken _) => responder(req));
        return handler;
    }

    private async Task<(Client Client, Platform MetaPlatform, Platform GooglePlatform)> SeedClientWithMetaAndGoogleAsync(
        BusinessModel businessModel,
        DateTimeOffset? lastSyncedAt = null,
        DateTimeOffset? lastBackfillAt = null)
    {
        await using var db = CreateDbContext();
        var protector = _dataProtectionProvider.CreateProtector(MetaOAuthAdapter.MetaTokenProtectionPurpose);

        var metaConn = new OAuthConnection
        {
            UserId = TestUserId,
            PlatformType = PlatformType.MetaAds,
            AccessTokenEncrypted = protector.Protect("EAAB_valid_meta_sync_token"),
            RefreshTokenEncrypted = string.Empty,
            AccessTokenExpiresAt = _timeProvider.GetUtcNow().AddDays(30),
            Scopes = "ads_read,business_management",
            CreatedAt = _timeProvider.GetUtcNow(),
            UpdatedAt = _timeProvider.GetUtcNow()
        };
        db.OAuthConnections.Add(metaConn);
        await db.SaveChangesAsync();

        var client = new Client
        {
            CompanyName = $"Meta Test {Guid.NewGuid():N}"[..20],
            Website = "https://meta-sync.example.com",
            Email = "ops@meta-sync.example.com",
            Phone = "+201000000000",
            Country = "EG",
            ManagerId = TestUserId,
            BusinessModel = businessModel,
            Status = ClientStatus.Active,
            UnitCurrency = Currency.USD,
            CreatedAt = _timeProvider.GetUtcNow()
        };
        db.client.Add(client);
        await db.SaveChangesAsync();

        var metaPlatform = new Platform
        {
            ClientId = client.Id,
            PlatformType = PlatformType.MetaAds,
            Status = PlatformStatus.Connected,
            Currency = Currency.EGP,
            ExternalAccountId = TestAccountId,
            AccountName = "Initial Meta Name",
            TimeZone = "Africa/Cairo",
            OAuthConnectionId = metaConn.Id,
            LastSyncedAt = lastSyncedAt,
            LastBackfillAt = lastBackfillAt,
            CreatedAt = _timeProvider.GetUtcNow()
        };
        var googlePlatform = new Platform
        {
            ClientId = client.Id,
            PlatformType = PlatformType.GoogleAds,
            Status = PlatformStatus.Connected,
            Currency = Currency.USD,
            ExternalAccountId = "1757564917",
            AccountName = "Unrelated Google Account",
            TimeZone = "UTC",
            LastSyncedAt = lastSyncedAt,
            CreatedAt = _timeProvider.GetUtcNow()
        };
        db.platform.AddRange(metaPlatform, googlePlatform);
        await db.SaveChangesAsync();

        return (client, metaPlatform, googlePlatform);
    }

    // ─── Mapper Unit Tests ────────────────────────────────────────────────

    [Fact]
    public void MetaAdsMapper_MapsCampaignsAdSetsAndAds_WithNullableFallbacks()
    {
        var campaign = MetaAdsMapper.MapCampaign(new MetaAdsMapper.MetaCampaignItem
        {
            Id = "cmp_1",
            Name = "Summer Sale",
            Status = "ACTIVE",
            EffectiveStatus = "CAMPAIGN_PAUSED",
            Objective = "OUTCOME_SALES",
            StartTime = "2026-11-01T00:00:00+0000"
        });
        Assert.NotNull(campaign);
        Assert.Equal("cmp_1", campaign!.ExternalId);
        Assert.Equal(CampaignStatus.Paused, campaign.Status);
        Assert.Equal(CampaignObjective.Sales, campaign.Objective);
        Assert.Equal("META", campaign.ChannelType);
        Assert.NotNull(campaign.StartDate);
        Assert.Null(campaign.EndDate);

        var adSet = MetaAdsMapper.MapAdSet(new MetaAdsMapper.MetaAdSetItem
        {
            Id = "as_1",
            CampaignId = "cmp_1",
            Name = null,
            EffectiveStatus = "ACTIVE",
            OptimizationGoal = "OFFSITE_CONVERSIONS"
        });
        Assert.NotNull(adSet);
        Assert.Equal("Ad Set #as_1", adSet!.Name);
        Assert.Equal(AdSetStatus.Active, adSet.Status);
        Assert.Equal("Conversions", adSet.AudienceType);

        var carouselAd = MetaAdsMapper.MapAd(new MetaAdsMapper.MetaAdItem
        {
            Id = "ad_1",
            AdSetId = "as_1",
            CampaignId = "cmp_1",
            Name = "Carousel Ad",
            EffectiveStatus = "ACTIVE",
            Creative = new MetaAdsMapper.MetaAdCreative
            {
                CallToActionType = "SHOP_NOW",
                ObjectStorySpec = new MetaAdsMapper.MetaObjectStorySpec
                {
                    LinkData = new MetaAdsMapper.MetaLinkData
                    {
                        Name = "Headline From LinkData",
                        Message = "Body From LinkData",
                        Picture = "https://cdn.example.com/img.jpg",
                        ChildAttachments = new List<object> { new { }, new { } }
                    }
                }
            }
        });
        Assert.NotNull(carouselAd);
        Assert.Equal("Headline From LinkData", carouselAd!.Headline);
        Assert.Equal("Body From LinkData", carouselAd.Description);
        Assert.Equal("SHOP_NOW", carouselAd.CTA);
        Assert.Equal("https://cdn.example.com/img.jpg", carouselAd.MediaUrl);
        Assert.Equal(MediaType.Carousel, carouselAd.MediaType);

        var videoAd = MetaAdsMapper.MapAd(new MetaAdsMapper.MetaAdItem
        {
            Id = "ad_2",
            AdSetId = "as_1",
            EffectiveStatus = "DISAPPROVED",
            Creative = new MetaAdsMapper.MetaAdCreative { VideoId = "vid_123" }
        });
        Assert.NotNull(videoAd);
        Assert.Equal(MediaType.Video, videoAd!.MediaType);
        Assert.Equal(AdStatus.Disapproved, videoAd.Status);

        // Missing required IDs safely return null
        Assert.Null(MetaAdsMapper.MapCampaign(new MetaAdsMapper.MetaCampaignItem { Name = "No ID" }));
        Assert.Null(MetaAdsMapper.MapAdSet(new MetaAdsMapper.MetaAdSetItem { Id = "as_x" }));
        Assert.Null(MetaAdsMapper.MapAd(new MetaAdsMapper.MetaAdItem { Id = "ad_x" }));
    }

    [Fact]
    public void MetaAdsMapper_MapsDailyMetrics_UsesInlineLinkClicks_StandardSpend_AndSeparatePurchasesAndLeads()
    {
        var insight = new MetaAdsMapper.MetaInsightItem
        {
            AdId = "ad_1",
            AdSetId = "as_1",
            CampaignId = "cmp_1",
            DateStart = "2026-12-20",
            Impressions = "12500",
            InlineLinkClicks = "340",
            Spend = "45.75", // Standard currency units (NOT micros)
            Actions = new List<MetaAdsMapper.MetaActionEntry>
            {
                // Overlapping purchase aliases -> must take highest priority ONLY (never sum 7 + 7 + 5)
                new() { ActionType = "offsite_conversion.fb_pixel_purchase", Value = "5" },
                new() { ActionType = "omni_purchase", Value = "7" },
                new() { ActionType = "purchase", Value = "7" },
                // Overlapping lead aliases -> must take highest priority ONLY (never sum 12 + 9)
                new() { ActionType = "omni_complete_registration", Value = "9" },
                new() { ActionType = "lead", Value = "12" }
            },
            ActionValues = new List<MetaAdsMapper.MetaActionEntry>
            {
                new() { ActionType = "omni_purchase", Value = "890.50" },
                new() { ActionType = "purchase", Value = "890.50" }
            }
        };

        // Ecommerce client -> Purchases=7, Leads=12, Conversions=7 (NOT 19!), Revenue=890.50
        var ecom = MetaAdsMapper.MapDailyMetric(insight, BusinessModel.Ecommerce);
        Assert.NotNull(ecom);
        Assert.Equal(12500, ecom!.Impressions);
        Assert.Equal(340, ecom.Clicks);
        Assert.Equal(45.75, ecom.Spend, 4);
        Assert.Equal(7, ecom.Purchases);
        Assert.Equal(12, ecom.Leads);
        Assert.Equal(7, ecom.Conversions);
        Assert.Equal(890.50, ecom.Revenue, 4);

        // Lead client -> Purchases=7, Leads=12, Conversions=12 (NOT 19!)
        var lead = MetaAdsMapper.MapDailyMetric(insight, BusinessModel.Lead);
        Assert.NotNull(lead);
        Assert.Equal(7, lead!.Purchases);
        Assert.Equal(12, lead.Leads);
        Assert.Equal(12, lead.Conversions);

        // Missing/null metrics default safely to 0 without failing
        var sparse = MetaAdsMapper.MapDailyMetric(new MetaAdsMapper.MetaInsightItem
        {
            AdId = "ad_2",
            DateStart = "2026-12-20"
        }, BusinessModel.Ecommerce);
        Assert.NotNull(sparse);
        Assert.Equal(0, sparse!.Impressions);
        Assert.Equal(0, sparse.Clicks);
        Assert.Equal(0.0, sparse.Spend);
        Assert.Equal(0, sparse.Purchases);
        Assert.Equal(0, sparse.Leads);
        Assert.Equal(0, sparse.Conversions);
        Assert.Equal(0.0, sparse.Revenue);

        // Invalid date returns null
        Assert.Null(MetaAdsMapper.MapDailyMetric(new MetaAdsMapper.MetaInsightItem { AdId = "ad_2", DateStart = "bad" }));
    }

    // ─── Service Unit Tests (Pagination, Errors, Retries) ─────────────────

    [Fact]
    public async Task MetaAdsService_FetchesPaginatedHierarchyAndDailyInsights_WithInlineLinkClicksRequested()
    {
        var requestedFields = new List<string>();
        var handler = CreateRoutingHandler(req =>
        {
            var uri = req.RequestUri!;
            var query = QueryHelpers.ParseQuery(uri.Query);
            if (query.TryGetValue("fields", out var fields))
                requestedFields.Add(fields.ToString());

            if (uri.AbsolutePath == $"/v27.0/act_{TestAccountId}/campaigns")
            {
                if (!query.ContainsKey("after"))
                {
                    return JsonResponse(HttpStatusCode.OK, new
                    {
                        data = new[] { new { id = "c1", name = "Camp 1", effective_status = "ACTIVE", objective = "OUTCOME_SALES" } },
                        paging = new { next = $"https://graph.facebook.com/v27.0/act_{TestAccountId}/campaigns?after=p2" }
                    });
                }
                return JsonResponse(HttpStatusCode.OK, new
                {
                    data = new[] { new { id = "c2", name = "Camp 2", effective_status = "PAUSED", objective = "OUTCOME_LEADS" } }
                });
            }

            if (uri.AbsolutePath == $"/v27.0/act_{TestAccountId}/insights")
            {
                Assert.Equal("ad", query["level"].ToString());
                Assert.Equal("1", query["time_increment"].ToString());
                Assert.Contains("inline_link_clicks", query["fields"].ToString());
                Assert.DoesNotContain(",clicks,", query["fields"].ToString());
                return JsonResponse(HttpStatusCode.OK, new
                {
                    data = new[]
                    {
                        new
                        {
                            ad_id = "ad1",
                            adset_id = "as1",
                            campaign_id = "c1",
                            date_start = "2026-12-20",
                            impressions = "500",
                            inline_link_clicks = "25",
                            spend = "19.99",
                            actions = new[] { new { action_type = "purchase", value = "2" }, new { action_type = "lead", value = "4" } },
                            action_values = new[] { new { action_type = "purchase", value = "200.00" } }
                        }
                    }
                });
            }

            return JsonResponse(HttpStatusCode.NotFound, new { });
        });

        var service = new MetaAdsService(new HttpClient(handler.Object), _configuration, Mock.Of<ILogger<MetaAdsService>>());
        var context = new PlatformSyncAccountContext(
            TestAccountId,
            null,
            new PlatformAdapterCredentials("tok", null),
            BusinessModel.Ecommerce);

        Assert.True(service.SupportsSync);

        var campaigns = await service.GetCampaignsAsync(context);
        Assert.Equal(2, campaigns.Count);
        Assert.Equal("c1", campaigns[0].ExternalId);
        Assert.Equal("c2", campaigns[1].ExternalId);

        var metrics = await service.GetDailyMetricsAsync(context, new DateOnly(2026, 12, 19), new DateOnly(2026, 12, 21));
        Assert.Single(metrics);
        Assert.Equal(25, metrics[0].Clicks);
        Assert.Equal(19.99, metrics[0].Spend, 4);
        Assert.Equal(2, metrics[0].Purchases);
        Assert.Equal(4, metrics[0].Leads);
        Assert.Equal(2, metrics[0].Conversions);
        Assert.Equal(200.0, metrics[0].Revenue, 4);
    }

    [Theory]
    [InlineData(HttpStatusCode.TooManyRequests, 4, false, true, OAuthErrorCodes.SyncFailed)]
    [InlineData(HttpStatusCode.BadRequest, 17, false, true, OAuthErrorCodes.SyncFailed)]
    [InlineData(HttpStatusCode.BadRequest, 80004, false, true, OAuthErrorCodes.SyncFailed)]
    [InlineData(HttpStatusCode.BadRequest, 613, false, true, OAuthErrorCodes.SyncFailed)]
    [InlineData(HttpStatusCode.ServiceUnavailable, 2, true, true, OAuthErrorCodes.SyncFailed)]
    [InlineData(HttpStatusCode.Unauthorized, 190, false, false, OAuthErrorCodes.InvalidGrant)]
    [InlineData(HttpStatusCode.Forbidden, 200, false, false, OAuthErrorCodes.UnauthorizedAccount)]
    public void MetaAdsService_ClassifiesRateLimitsTransientAndAuthErrors(
        HttpStatusCode status,
        int metaCode,
        bool isTransientFlag,
        bool expectedTransient,
        string expectedErrorCode)
    {
        var service = new MetaAdsService(
            new HttpClient(new Mock<HttpMessageHandler>().Object),
            _configuration,
            Mock.Of<ILogger<MetaAdsService>>());

        var ex = new MetaAdsService.MetaApiException(status, metaCode, null, isTransientFlag);
        Assert.Equal(expectedTransient, service.IsTransientException(ex));
        Assert.True(service.IsProviderException(ex));
        Assert.Equal(expectedErrorCode, service.ClassifyErrorCode(ex));
    }

    // ─── End-to-End PlatformSyncService Relational Test ───────────────────

    [Fact]
    public async Task FullSynchronization_RetriesTransientRateLimit_PersistsSeparatePurchasesAndLeads_AndIsolatesGooglePlatform()
    {
        var lastSync = _timeProvider.GetUtcNow().AddDays(-1);
        var (client, metaPlatform, googlePlatform) = await SeedClientWithMetaAndGoogleAsync(
            BusinessModel.Ecommerce,
            lastSyncedAt: lastSync,
            lastBackfillAt: lastSync);

        int insightsAttempts = 0;

        var handler = CreateRoutingHandler(req =>
        {
            var path = req.RequestUri!.AbsolutePath;
            if (path == $"/v27.0/act_{TestAccountId}")
            {
                return JsonResponse(HttpStatusCode.OK, new
                {
                    id = $"act_{TestAccountId}",
                    account_id = TestAccountId,
                    name = "Updated Meta Brand Account",
                    currency = "EGP",
                    timezone_name = "Africa/Cairo"
                });
            }

            if (path == $"/v27.0/act_{TestAccountId}/campaigns")
            {
                return JsonResponse(HttpStatusCode.OK, new
                {
                    data = new[]
                    {
                        new { id = "mc-1", name = "Meta Sales Campaign", effective_status = "ACTIVE", objective = "OUTCOME_SALES" }
                    }
                });
            }

            if (path == $"/v27.0/act_{TestAccountId}/adsets")
            {
                return JsonResponse(HttpStatusCode.OK, new
                {
                    data = new[]
                    {
                        new { id = "mas-1", campaign_id = "mc-1", name = "Broad EG", effective_status = "ACTIVE", optimization_goal = "OFFSITE_CONVERSIONS" }
                    }
                });
            }

            if (path == $"/v27.0/act_{TestAccountId}/ads")
            {
                return JsonResponse(HttpStatusCode.OK, new
                {
                    data = new[]
                    {
                        new
                        {
                            id = "mad-1",
                            adset_id = "mas-1",
                            campaign_id = "mc-1",
                            name = "Hero Video",
                            effective_status = "ACTIVE",
                            creative = new { title = "Big Sale", body = "Limited Offer", call_to_action_type = "SHOP_NOW", video_id = "v999" }
                        }
                    }
                });
            }

            if (path == $"/v27.0/act_{TestAccountId}/insights")
            {
                insightsAttempts++;
                if (insightsAttempts == 1)
                {
                    // Simulate transient Meta rate limit (code 80004) on first attempt
                    var rateLimited = JsonResponse(HttpStatusCode.TooManyRequests, new
                    {
                        error = new { code = 80004, is_transient = true }
                    });
                    rateLimited.Headers.TryAddWithoutValidation("x-business-use-case-usage", "{\"123\":[{\"call_count\":92}]}");
                    return rateLimited;
                }

                return JsonResponse(HttpStatusCode.OK, new
                {
                    data = new[]
                    {
                        new
                        {
                            ad_id = "mad-1",
                            adset_id = "mas-1",
                            campaign_id = "mc-1",
                            date_start = "2026-12-20",
                            impressions = "10000",
                            inline_link_clicks = "210",
                            spend = "125.50",
                            actions = new[]
                            {
                                new { action_type = "purchase", value = "6" },
                                new { action_type = "lead", value = "11" }
                            },
                            action_values = new[]
                            {
                                new { action_type = "purchase", value = "1800.25" }
                            }
                        }
                    }
                });
            }

            return JsonResponse(HttpStatusCode.NotFound, new { });
        });

        await using var db = CreateDbContext();
        using var uow = CreateUnitOfWork(db);

        var oauthAdapter = new MetaOAuthAdapter(new HttpClient(new Mock<HttpMessageHandler>().Object), _configuration, Mock.Of<ILogger<MetaOAuthAdapter>>());
        var metaAdsService = new MetaAdsService(new HttpClient(handler.Object), _configuration, Mock.Of<ILogger<MetaAdsService>>());

        var connectionService = PlatformConnectionService.CreateWithAdapters(
            new IPlatformOAuthAdapter[] { oauthAdapter },
            uow,
            _dataProtectionProvider,
            new OAuthStateStore(_timeProvider),
            _timeProvider,
            Mock.Of<ILogger<PlatformConnectionService>>(),
            new IPlatformAdsService[] { metaAdsService });

        var syncService = PlatformSyncService.CreateWithServices(
            new IPlatformAdsService[] { metaAdsService },
            connectionService,
            uow,
            new PlatformSyncPersister(uow),
            _timeProvider,
            Mock.Of<ILogger<PlatformSyncService>>());

        var result = await syncService.SynchronizePlatformAsync(client.Id, metaPlatform.Id, PlatformType.MetaAds);

        Assert.True(result.Success);
        Assert.Equal(2, insightsAttempts); // retried once after 80004 rate limit
        Assert.Equal(1, result.CampaignsSynced);
        Assert.Equal(1, result.AdSetsSynced);
        Assert.Equal(1, result.AdsSynced);
        Assert.Equal(1, result.DailyMetricsUpserted);

        await using var verifyDb = CreateDbContext();
        var updatedMeta = await verifyDb.platform.AsNoTracking().SingleAsync(p => p.Id == metaPlatform.Id);
        Assert.Equal("Updated Meta Brand Account", updatedMeta.AccountName);
        Assert.Equal(Currency.EGP, updatedMeta.Currency);
        Assert.Equal("Africa/Cairo", updatedMeta.TimeZone);
        Assert.Equal(SyncStatus.Succeeded, updatedMeta.LastSyncStatus);

        var metric = await verifyDb.AdDailyMetrics
            .Include(m => m.Ad)
            .SingleAsync(m => m.Ad.Adset.Campaign.PlatformId == metaPlatform.Id);
        Assert.Equal(10000, metric.Impressions);
        Assert.Equal(210, metric.Clicks);
        Assert.Equal(125.50, metric.Spend, 4);
        Assert.Equal(6, metric.Purchases);
        Assert.Equal(11, metric.Leads);
        Assert.Equal(6, metric.Conversions); // Ecommerce compatibility: Purchases only, NOT 17
        Assert.Equal(1800.25, metric.Revenue, 4);

        // Unrelated Google Ads platform on the same client was untouched
        var untouchedGoogle = await verifyDb.platform.AsNoTracking().SingleAsync(p => p.Id == googlePlatform.Id);
        Assert.Equal(lastSync, untouchedGoogle.LastSyncedAt);
        Assert.Null(untouchedGoogle.LastSyncStatus);
        Assert.Equal("Unrelated Google Account", untouchedGoogle.AccountName);
    }

    [Fact]
    public async Task ReportingServices_ExposeNullablePurchasesAndLeadsSeparately_WithoutDoubleCountingOrAffectingGoogle()
    {
        var (client, metaPlatform, googlePlatform) = await SeedClientWithMetaAndGoogleAsync(BusinessModel.Ecommerce);
        var startDate = new DateOnly(2026, 12, 18);
        var endDate = new DateOnly(2026, 12, 20);

        int metaCampaignId, metaAdSetId;
        await using (var seedDb = CreateDbContext())
        {
            var metaCamp = new Campaign
            {
                PlatformId = metaPlatform.Id,
                ExternalId = "mc-rep",
                Name = "Meta Reporting Camp",
                Status = CampaignStatus.Active,
                Objective = CampaignObjective.Sales,
                Currency = Currency.USD,
                ChannelType = "META",
                StartDate = _timeProvider.GetUtcNow().AddDays(-10),
                CreatedAt = _timeProvider.GetUtcNow().AddDays(-10)
            };
            var googleCamp = new Campaign
            {
                PlatformId = googlePlatform.Id,
                ExternalId = "gc-rep",
                Name = "Google Reporting Camp",
                Status = CampaignStatus.Active,
                Objective = CampaignObjective.Traffic,
                Currency = Currency.USD,
                ChannelType = "SEARCH",
                StartDate = _timeProvider.GetUtcNow().AddDays(-10),
                CreatedAt = _timeProvider.GetUtcNow().AddDays(-10)
            };
            seedDb.campaign.AddRange(metaCamp, googleCamp);
            await seedDb.SaveChangesAsync();
            metaCampaignId = metaCamp.Id;

            var metaAdSet = new AdSet { CampaignId = metaCamp.Id, ExternalId = "mas-rep", Name = "Meta AdSet", AudienceType = "Conversions", AgeRange = "All", Gender = AdSetGender.All, Status = AdSetStatus.Active, StartDate = metaCamp.StartDate };
            var googleAdSet = new AdSet { CampaignId = googleCamp.Id, ExternalId = "gas-rep", Name = "Google AdSet", AudienceType = "Search", AgeRange = "All", Gender = AdSetGender.All, Status = AdSetStatus.Active, StartDate = googleCamp.StartDate };
            seedDb.adset.AddRange(metaAdSet, googleAdSet);
            await seedDb.SaveChangesAsync();
            metaAdSetId = metaAdSet.Id;

            var metaAd = new Ad { AdSetId = metaAdSet.Id, ExternalId = "mad-rep", Name = "Meta Ad", Headline = "H1", Status = AdStatus.Active, CreatedAt = metaCamp.StartDate };
            var googleAd = new Ad { AdSetId = googleAdSet.Id, ExternalId = "gad-rep", Name = "Google Ad", Headline = "GH1", Status = AdStatus.Active, CreatedAt = googleCamp.StartDate };
            seedDb.ad.AddRange(metaAd, googleAd);
            await seedDb.SaveChangesAsync();

            seedDb.AdDailyMetrics.AddRange(
                new AdDailyMetrics { AdId = metaAd.Id, Date = new DateOnly(2026, 12, 18), Impressions = 1000, Clicks = 20, Conversions = 8, Purchases = 8, Leads = 15, Spend = 50, Revenue = 400 },
                new AdDailyMetrics { AdId = metaAd.Id, Date = new DateOnly(2026, 12, 19), Impressions = 2000, Clicks = 40, Conversions = 12, Purchases = 12, Leads = 20, Spend = 100, Revenue = 600 },
                // Google Ads rows leave Purchases & Leads null
                new AdDailyMetrics { AdId = googleAd.Id, Date = new DateOnly(2026, 12, 18), Impressions = 500, Clicks = 15, Conversions = 3, Purchases = null, Leads = null, Spend = 30, Revenue = 150 }
            );
            await seedDb.SaveChangesAsync();
        }

        await using var db = CreateDbContext();
        using var uow = CreateUnitOfWork(db);
        var exchangeRateService = new Mock<IExchangeRateService>();
        exchangeRateService
            .Setup(x => x.GetCrossRateLookupAsync(It.IsAny<Currency>(), It.IsAny<Currency>(), It.IsAny<DateOnly>(), It.IsAny<DateOnly>()))
            .ReturnsAsync(new Dictionary<DateOnly, double>());

        var campaignService = new CampaignService(uow, exchangeRateService.Object);
        var adSetService = new AdSetService(uow);
        var adService = new AdService(uow);

        // Meta platform page: Purchases=20, Leads=35, Conversions=20 (never 55)
        var metaPage = await campaignService.GetCampaignsByPlatformAsync(client.Id, metaPlatform.Id, startDate, endDate);
        Assert.NotNull(metaPage);
        Assert.Equal(20, metaPage!.Purchases);
        Assert.Equal(35, metaPage.Leads);
        Assert.Equal(20, metaPage.Conversions);
        Assert.Equal(20, metaPage.CampRow.Single().Purchases);
        Assert.Equal(35, metaPage.CampRow.Single().Leads);

        // Google platform page: Purchases=null, Leads=null, Conversions=3
        var googlePage = await campaignService.GetCampaignsByPlatformAsync(client.Id, googlePlatform.Id, startDate, endDate);
        Assert.NotNull(googlePage);
        Assert.Null(googlePage!.Purchases);
        Assert.Null(googlePage.Leads);
        Assert.Equal(3, googlePage.Conversions);

        // Client overview page: PlatformRows preserve Meta=(20,35) vs Google=(null,null)
        var clientPage = await campaignService.GetForOverviewAsync(client.Id, startDate, endDate);
        Assert.NotNull(clientPage);
        var metaRow = clientPage!.PlatformRow!.Single(r => r.PlatformId == metaPlatform.Id);
        var googleRow = clientPage.PlatformRow!.Single(r => r.PlatformId == googlePlatform.Id);
        Assert.Equal(20, metaRow.Purchases);
        Assert.Equal(35, metaRow.Leads);
        Assert.Null(googleRow.Purchases);
        Assert.Null(googleRow.Leads);
        Assert.Equal(20, clientPage.Purchases);
        Assert.Equal(35, clientPage.Leads);

        // Campaign detail & AdSet detail match exact daily totals without double-counting
        var campPage = await adSetService.GetByCampaignIdAsync(metaCampaignId, startDate, endDate);
        Assert.NotNull(campPage);
        Assert.Equal(20, campPage!.Purchases);
        Assert.Equal(35, campPage.Leads);
        Assert.Equal(20, campPage.AdsetRows.Single().Purchases);
        Assert.Equal(35, campPage.AdsetRows.Single().Leads);

        var adSetPage = await adService.GetByAdSetIdAsync(metaAdSetId, startDate, endDate);
        Assert.NotNull(adSetPage);
        Assert.Equal(20, adSetPage!.Purchases);
        Assert.Equal(35, adSetPage.Leads);
        Assert.Equal(20, adSetPage.AdRow.Single().Purchases);
        Assert.Equal(35, adSetPage.AdRow.Single().Leads);
    }

    [Fact]
    public void MetaAdsService_DistinguishesHttpTimeoutFromCallerCancellation()
    {
        var service = new MetaAdsService(
            new HttpClient(new Mock<HttpMessageHandler>().Object),
            _configuration,
            Mock.Of<ILogger<MetaAdsService>>());

        var callerCancel = new TaskCanceledException("Canceled by caller.");
        Assert.False(service.IsProviderException(callerCancel));
        Assert.False(service.IsTransientException(callerCancel));

        var httpTimeout = new TaskCanceledException("Request timed out.", new TimeoutException());
        Assert.True(service.IsProviderException(httpTimeout));
        Assert.True(service.IsTransientException(httpTimeout));
    }

    [Fact]
    public void CombinedKeyedDi_ResolvesBothGoogleAndMetaAdaptersAndServicesWithoutConflict()
    {
        var services = new ServiceCollection();
        services.AddSingleton(_configuration);
        services.AddLogging();
        services.AddHttpClient<GoogleOAuthAdapter>();
        services.AddKeyedScoped<IPlatformOAuthAdapter, GoogleOAuthAdapter>(
            PlatformType.GoogleAds,
            (sp, _) => sp.GetRequiredService<GoogleOAuthAdapter>());
        services.AddKeyedScoped<IPlatformAdsService, GoogleAdsService>(PlatformType.GoogleAds);
        services.AddHttpClient<MetaOAuthAdapter>();
        services.AddKeyedScoped<IPlatformOAuthAdapter, MetaOAuthAdapter>(
            PlatformType.MetaAds,
            (sp, _) => sp.GetRequiredService<MetaOAuthAdapter>());
        services.AddHttpClient<MetaAdsService>();
        services.AddKeyedScoped<IPlatformAdsService, MetaAdsService>(
            PlatformType.MetaAds,
            (sp, _) => sp.GetRequiredService<MetaAdsService>());

        using var provider = services.BuildServiceProvider();
        using var scope = provider.CreateScope();

        Assert.IsType<GoogleOAuthAdapter>(scope.ServiceProvider.GetKeyedService<IPlatformOAuthAdapter>(PlatformType.GoogleAds));
        Assert.IsType<MetaOAuthAdapter>(scope.ServiceProvider.GetKeyedService<IPlatformOAuthAdapter>(PlatformType.MetaAds));
        Assert.IsType<GoogleAdsService>(scope.ServiceProvider.GetKeyedService<IPlatformAdsService>(PlatformType.GoogleAds));
        Assert.IsType<MetaAdsService>(scope.ServiceProvider.GetKeyedService<IPlatformAdsService>(PlatformType.MetaAds));
    }
}
