using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using Dashboard.Application.DTOs;
using Dashboard.Application.Helpers;
using Dashboard.Application.Interfaces;
using Dashboard.Application.Interfaces.Repositories;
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

public class Phase5MetaOAuthTests
{
    private const string TestAppId = "123456789012345";
    private const string TestAppSecret = "meta_test_app_secret_98765";
    private const string TestRedirectUri = "https://localhost:7284/api/integrations/meta-ads/callback";
    private const string TestUserId = "meta-test-user-001";
    private const string TestApiVersion = "v27.0";

    private readonly FakeTimeProvider _timeProvider = new(new DateTimeOffset(2026, 12, 21, 10, 0, 0, TimeSpan.Zero));
    private readonly IDataProtectionProvider _dataProtectionProvider = new EphemeralDataProtectionProvider();
    private readonly IConfiguration _configuration = new ConfigurationBuilder()
        .AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["MetaOAuth:AppId"] = TestAppId,
            ["MetaOAuth:AppSecret"] = TestAppSecret,
            ["MetaOAuth:RedirectUri"] = TestRedirectUri,
            ["MetaAds:ApiVersion"] = TestApiVersion
        })
        .Build();

    private (AppDbContext Db, UnitOfWork Uow) CreateInMemoryUow()
    {
        var options = new DbContextOptionsBuilder<AppDbContext>()
            .UseInMemoryDatabase($"Phase5MetaOAuth_{Guid.NewGuid():N}")
            .Options;

        var db = new AppDbContext(options);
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

        return (db, uow);
    }

    private static HttpResponseMessage JsonResponse(HttpStatusCode statusCode, object body) =>
        new(statusCode)
        {
            Content = JsonContent.Create(body)
        };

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

    [Fact]
    public void BuildAuthorizationUrl_GeneratesValidMetaDialogUrlWithoutPkce()
    {
        var adapter = new MetaOAuthAdapter(
            new HttpClient(new Mock<HttpMessageHandler>().Object),
            _configuration,
            Mock.Of<ILogger<MetaOAuthAdapter>>());

        var url = adapter.BuildAuthorizationUrl(new OAuthAuthorizationUrlRequest("csrf-state-123"));
        var uri = new Uri(url);
        var query = QueryHelpers.ParseQuery(uri.Query);

        Assert.Equal("https://www.facebook.com/v27.0/dialog/oauth", $"{uri.Scheme}://{uri.Host}{uri.AbsolutePath}");
        Assert.Equal(TestAppId, query["client_id"].ToString());
        Assert.Equal(TestRedirectUri, query["redirect_uri"].ToString());
        Assert.Equal("code", query["response_type"].ToString());
        Assert.Equal("ads_read,business_management", query["scope"].ToString());
        Assert.Equal("csrf-state-123", query["state"].ToString());
        Assert.Equal("rerequest", query["auth_type"].ToString());
        Assert.False(query.ContainsKey("code_challenge"));
        Assert.False(adapter.UsesPkce);
        Assert.False(adapter.RequiresRefreshTokenOnConnect);
        Assert.False(adapter.SupportsRefreshToken);
        Assert.True(adapter.SupportsRevocation);
    }

    [Fact]
    public async Task ExchangeCodeAsync_PerformsShortToLongLivedExchange_ProfileLookup_AndPermissionsCheck()
    {
        var requestedUrls = new List<Uri>();
        const string shortToken = "EAAB_short_lived_token";
        const string longToken = "EAAB_long_lived_token_60d";
        var expectedProof = Convert.ToHexStringLower(
            HMACSHA256.HashData(Encoding.UTF8.GetBytes(TestAppSecret), Encoding.UTF8.GetBytes(longToken)));

        var handler = CreateRoutingHandler(req =>
        {
            var uri = req.RequestUri!;
            requestedUrls.Add(uri);
            var query = QueryHelpers.ParseQuery(uri.Query);

            if (uri.AbsolutePath == "/v27.0/oauth/access_token" && !query.ContainsKey("grant_type"))
            {
                Assert.Equal("auth_code_xyz", query["code"].ToString());
                Assert.Equal(TestAppId, query["client_id"].ToString());
                Assert.Equal(TestAppSecret, query["client_secret"].ToString());
                Assert.Equal(TestRedirectUri, query["redirect_uri"].ToString());
                return JsonResponse(HttpStatusCode.OK, new { access_token = shortToken, token_type = "bearer", expires_in = 3600 });
            }

            if (uri.AbsolutePath == "/v27.0/oauth/access_token" && query["grant_type"] == "fb_exchange_token")
            {
                Assert.Equal(shortToken, query["fb_exchange_token"].ToString());
                return JsonResponse(HttpStatusCode.OK, new { access_token = longToken, token_type = "bearer", expires_in = 5183999 });
            }

            if (uri.AbsolutePath == "/v27.0/me")
            {
                Assert.Equal("id,name", query["fields"].ToString());
                Assert.Equal(longToken, query["access_token"].ToString());
                Assert.Equal(expectedProof, query["appsecret_proof"].ToString());
                return JsonResponse(HttpStatusCode.OK, new { id = "999888777", name = "Meta Advertiser" });
            }

            if (uri.AbsolutePath == "/v27.0/me/permissions")
            {
                Assert.Equal(longToken, query["access_token"].ToString());
                Assert.Equal(expectedProof, query["appsecret_proof"].ToString());
                return JsonResponse(HttpStatusCode.OK, new
                {
                    data = new[]
                    {
                        new { permission = "ads_read", status = "granted" },
                        new { permission = "business_management", status = "granted" },
                        new { permission = "public_profile", status = "granted" },
                        new { permission = "email", status = "declined" }
                    }
                });
            }

            return JsonResponse(HttpStatusCode.NotFound, new { error = new { code = 100 } });
        });

        var adapter = new MetaOAuthAdapter(
            new HttpClient(handler.Object),
            _configuration,
            Mock.Of<ILogger<MetaOAuthAdapter>>());

        var result = await adapter.ExchangeCodeAsync(new OAuthCodeExchangeRequest("auth_code_xyz", null, TestUserId));

        Assert.True(result.Success);
        Assert.NotNull(result.Tokens);
        Assert.Equal(longToken, result.Tokens!.AccessToken);
        Assert.Null(result.Tokens.RefreshToken);
        Assert.Equal(5183999, result.Tokens.ExpiresInSeconds);
        Assert.Equal("ads_read,business_management,public_profile", result.Tokens.Scope);
        Assert.Equal(4, requestedUrls.Count);
    }

    [Fact]
    public async Task HandleCallback_MissingBusinessManagementScope_FailsWithScopeNotGranted()
    {
        var (_, uow) = CreateInMemoryUow();
        var stateStore = new OAuthStateStore(_timeProvider);

        var handler = CreateRoutingHandler(req =>
        {
            var path = req.RequestUri!.AbsolutePath;
            if (path == "/v27.0/oauth/access_token")
                return JsonResponse(HttpStatusCode.OK, new { access_token = "tok", expires_in = 5184000 });
            if (path == "/v27.0/me")
                return JsonResponse(HttpStatusCode.OK, new { id = "100", name = "User" });
            if (path == "/v27.0/me/permissions")
                return JsonResponse(HttpStatusCode.OK, new
                {
                    data = new[]
                    {
                        new { permission = "ads_read", status = "granted" },
                        new { permission = "business_management", status = "declined" }
                    }
                });
            return JsonResponse(HttpStatusCode.BadRequest, new { });
        });

        var adapter = new MetaOAuthAdapter(new HttpClient(handler.Object), _configuration, Mock.Of<ILogger<MetaOAuthAdapter>>());
        var connectionService = PlatformConnectionService.CreateWithAdapters(
            new[] { adapter },
            uow,
            _dataProtectionProvider,
            stateStore,
            _timeProvider,
            Mock.Of<ILogger<PlatformConnectionService>>());

        var start = await connectionService.StartAuthorizationAsync(PlatformType.MetaAds, TestUserId);
        var callback = await connectionService.HandleCallbackAsync(
            PlatformType.MetaAds,
            new OAuthCallbackRequest("valid_code", start.State, null, null));

        Assert.False(callback.Success);
        Assert.Equal(OAuthErrorCodes.ScopeNotGranted, callback.ErrorCode);
    }

    [Theory]
    [InlineData(190, null, OAuthErrorCodes.InvalidGrant)]
    [InlineData(100, 36008, OAuthErrorCodes.InvalidGrant)]
    [InlineData(100, null, OAuthErrorCodes.InvalidRequest)]
    [InlineData(200, null, OAuthErrorCodes.ScopeNotGranted)]
    [InlineData(10, null, OAuthErrorCodes.ScopeNotGranted)]
    [InlineData(999, null, OAuthErrorCodes.AuthorizationFailed)]
    public async Task ExchangeCodeAsync_MapsMetaErrorsSafely(int metaCode, int? subcode, string expectedErrorCode)
    {
        var handler = CreateRoutingHandler(_ =>
            JsonResponse(HttpStatusCode.BadRequest, new
            {
                error = new { code = metaCode, error_subcode = subcode, message = "secret_echo_do_not_expose" }
            }));

        var adapter = new MetaOAuthAdapter(new HttpClient(handler.Object), _configuration, Mock.Of<ILogger<MetaOAuthAdapter>>());
        var result = await adapter.ExchangeCodeAsync(new OAuthCodeExchangeRequest("bad_code", null, TestUserId));

        Assert.False(result.Success);
        Assert.Equal(expectedErrorCode, result.ErrorCode);
    }

    [Fact]
    public async Task DisconnectAsync_CallsMetaPermissionsDeleteAndRemovesConnection()
    {
        var (db, uow) = CreateInMemoryUow();
        var stateStore = new OAuthStateStore(_timeProvider);
        bool revokeCalled = false;

        var handler = CreateRoutingHandler(req =>
        {
            if (req.Method == HttpMethod.Delete && req.RequestUri!.AbsolutePath == "/v27.0/me/permissions")
            {
                var query = QueryHelpers.ParseQuery(req.RequestUri.Query);
                Assert.Equal("EAAB_stored_token", query["access_token"].ToString());
                Assert.True(query.ContainsKey("appsecret_proof"));
                revokeCalled = true;
                return JsonResponse(HttpStatusCode.OK, new { success = true });
            }

            if (req.RequestUri!.AbsolutePath == "/v27.0/oauth/access_token")
                return JsonResponse(HttpStatusCode.OK, new { access_token = "EAAB_stored_token", expires_in = 5184000 });
            if (req.RequestUri.AbsolutePath == "/v27.0/me")
                return JsonResponse(HttpStatusCode.OK, new { id = "101", name = "Advertiser" });
            if (req.RequestUri.AbsolutePath == "/v27.0/me/permissions")
                return JsonResponse(HttpStatusCode.OK, new
                {
                    data = new[]
                    {
                        new { permission = "ads_read", status = "granted" },
                        new { permission = "business_management", status = "granted" }
                    }
                });

            return JsonResponse(HttpStatusCode.NotFound, new { });
        });

        var adapter = new MetaOAuthAdapter(new HttpClient(handler.Object), _configuration, Mock.Of<ILogger<MetaOAuthAdapter>>());
        var connectionService = PlatformConnectionService.CreateWithAdapters(
            new[] { adapter },
            uow,
            _dataProtectionProvider,
            stateStore,
            _timeProvider,
            Mock.Of<ILogger<PlatformConnectionService>>());

        var start = await connectionService.StartAuthorizationAsync(PlatformType.MetaAds, TestUserId);
        var callback = await connectionService.HandleCallbackAsync(
            PlatformType.MetaAds,
            new OAuthCallbackRequest("code_1", start.State, null, null));
        Assert.True(callback.Success);

        var disconnected = await connectionService.DisconnectAsync(PlatformType.MetaAds, TestUserId);

        Assert.True(disconnected);
        Assert.True(revokeCalled);
        Assert.Empty(db.OAuthConnections);
    }

    [Fact]
    public async Task DiscoverAndSelectAccounts_FollowsPagination_FiltersActiveOnly_AndPersistsTimezone()
    {
        var (db, uow) = CreateInMemoryUow();
        var stateStore = new OAuthStateStore(_timeProvider);
        int adAccountPagesCalled = 0;

        const string page2Url = "https://graph.facebook.com/v27.0/me/adaccounts?after=cursor_page_2&access_token=EAAB_meta_tok";

        var metaOAuthHandler = CreateRoutingHandler(req =>
        {
            var path = req.RequestUri!.AbsolutePath;
            if (path == "/v27.0/oauth/access_token")
                return JsonResponse(HttpStatusCode.OK, new { access_token = "EAAB_meta_tok", expires_in = 5184000 });
            if (path == "/v27.0/me")
                return JsonResponse(HttpStatusCode.OK, new { id = "555", name = "Owner" });
            if (path == "/v27.0/me/permissions")
                return JsonResponse(HttpStatusCode.OK, new
                {
                    data = new[]
                    {
                        new { permission = "ads_read", status = "granted" },
                        new { permission = "business_management", status = "granted" }
                    }
                });
            return JsonResponse(HttpStatusCode.NotFound, new { });
        });

        var metaAdsHandler = CreateRoutingHandler(req =>
        {
            adAccountPagesCalled++;
            var query = QueryHelpers.ParseQuery(req.RequestUri!.Query);
            if (!query.ContainsKey("after"))
            {
                return JsonResponse(HttpStatusCode.OK, new
                {
                    data = new object[]
                    {
                        new
                        {
                            id = "act_111222333",
                            account_id = "111222333",
                            name = "Brand Egypt",
                            currency = "EGP",
                            timezone_name = "Africa/Cairo",
                            account_status = 1,
                            business = new { id = "900100" }
                        },
                        new
                        {
                            id = "act_444555666",
                            account_id = "444555666",
                            name = "Disabled Account",
                            currency = "USD",
                            timezone_name = "UTC",
                            account_status = 2
                        }
                    },
                    paging = new { next = page2Url }
                });
            }

            return JsonResponse(HttpStatusCode.OK, new
            {
                data = new object[]
                {
                    new
                    {
                        id = "act_777888999",
                        account_id = "777888999",
                        name = "Alpha Global",
                        currency = "USD",
                        timezone_name = "America/New_York",
                        account_status = 1
                    },
                    new
                    {
                        id = "act_333444555",
                        account_id = "333444555",
                        name = "Unsettled Account",
                        currency = "USD",
                        timezone_name = "UTC",
                        account_status = 3
                    }
                }
            });
        });

        var oauthAdapter = new MetaOAuthAdapter(new HttpClient(metaOAuthHandler.Object), _configuration, Mock.Of<ILogger<MetaOAuthAdapter>>());
        var metaAdsService = new MetaAdsService(new HttpClient(metaAdsHandler.Object), _configuration, Mock.Of<ILogger<MetaAdsService>>());

        Assert.True(metaAdsService.SupportsSync);
        Assert.Equal("111222333", metaAdsService.NormalizeAccountId("act_111222333"));
        Assert.Equal("act_111222333", metaAdsService.FormatAccountId("111222333"));

        var connectionService = PlatformConnectionService.CreateWithAdapters(
            new IPlatformOAuthAdapter[] { oauthAdapter },
            uow,
            _dataProtectionProvider,
            stateStore,
            _timeProvider,
            Mock.Of<ILogger<PlatformConnectionService>>(),
            new IPlatformAdsService[] { metaAdsService });

        var client = new Client
        {
            CompanyName = "Brand Corp",
            ManagerId = TestUserId,
            UnitCurrency = Currency.USD,
            Website = "https://brand.example.com",
            Email = "ops@brand.example.com",
            Phone = "+201000000000",
            Country = "EG",
            BusinessModel = BusinessModel.Ecommerce,
            Status = ClientStatus.Active,
            CreatedAt = _timeProvider.GetUtcNow()
        };
        await db.client.AddAsync(client);
        await db.SaveChangesAsync();

        var start = await connectionService.StartAuthorizationAsync(PlatformType.MetaAds, TestUserId);
        var callback = await connectionService.HandleCallbackAsync(
            PlatformType.MetaAds,
            new OAuthCallbackRequest("code_ok", start.State, null, null));
        Assert.True(callback.Success);

        var discovery = await connectionService.DiscoverAccessibleAccountsAsync(PlatformType.MetaAds, TestUserId);
        Assert.True(discovery.Success);
        Assert.Equal(2, adAccountPagesCalled);
        Assert.Equal(2, discovery.Accounts.Count);
        Assert.Equal("Alpha Global", discovery.Accounts[0].AccountName);
        Assert.Equal("America/New_York", discovery.Accounts[0].TimeZone);
        Assert.Equal("Brand Egypt", discovery.Accounts[1].AccountName);
        Assert.Equal("Africa/Cairo", discovery.Accounts[1].TimeZone);
        Assert.Equal("900100", discovery.Accounts[1].ManagerAccountId);

        var selection = await connectionService.SelectAndAssociateAccountAsync(
            PlatformType.MetaAds,
            TestUserId,
            client.Id,
            "act_111222333");

        Assert.True(selection.Success);
        Assert.Equal("111222333", selection.ExternalAccountId);
        Assert.Equal("act_111222333", selection.FormattedAccountId);
        Assert.Equal("Africa/Cairo", selection.TimeZone);
        Assert.Equal("EGP", selection.Currency);

        var savedPlatform = await db.platform.SingleAsync(p => p.ClientId == client.Id && p.PlatformType == PlatformType.MetaAds);
        Assert.Equal("111222333", savedPlatform.ExternalAccountId);
        Assert.Equal("Africa/Cairo", savedPlatform.TimeZone);
        Assert.Equal("900100", savedPlatform.ManagerAccountId);
    }

    [Fact]
    public async Task PlatformSyncService_RejectsSyncCleanly_WhenAdapterSupportsSyncIsFalse()
    {
        var platform = new Platform
        {
            Id = 77,
            ClientId = 10,
            PlatformType = PlatformType.TikTokAds,
            Status = PlatformStatus.Connected,
            ExternalAccountId = "111222333"
        };

        var platformRepo = new Mock<IPlatformRepo>();
        platformRepo.Setup(r => r.GetByIdWithDetailsAsync(77)).ReturnsAsync(platform);

        var uow = new Mock<IUnitOfWork>();
        uow.SetupGet(x => x.Platform).Returns(platformRepo.Object);

        var stubAdapter = new Mock<IPlatformAdsService>();
        stubAdapter.SetupGet(a => a.PlatformType).Returns(PlatformType.TikTokAds);
        stubAdapter.SetupGet(a => a.SupportsSync).Returns(false);

        var syncService = PlatformSyncService.CreateWithServices(
            new[] { stubAdapter.Object },
            Mock.Of<IPlatformConnectionService>(),
            uow.Object,
            new PlatformSyncPersister(uow.Object),
            _timeProvider,
            Mock.Of<ILogger<PlatformSyncService>>());

        var result = await syncService.SynchronizePlatformAsync(10, 77);

        Assert.False(result.Success);
        Assert.Equal(OAuthErrorCodes.UnsupportedPlatform, result.ErrorCode);
        platformRepo.Verify(r => r.TryAcquireSyncLockAsync(It.IsAny<int>(), It.IsAny<DateTimeOffset>(), It.IsAny<DateTimeOffset>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task ExpiredMetaToken_TriggersReconnectOnSameConnection_PreservingClientAndHistory()
    {
        var (db, uow) = CreateInMemoryUow();
        var stateStore = new OAuthStateStore(_timeProvider);
        string currentToken = "EAAB_token_v1";

        var handler = CreateRoutingHandler(req =>
        {
            var path = req.RequestUri!.AbsolutePath;
            if (path == "/v27.0/oauth/access_token")
                return JsonResponse(HttpStatusCode.OK, new { access_token = currentToken, expires_in = 5184000 });
            if (path == "/v27.0/me")
                return JsonResponse(HttpStatusCode.OK, new { id = "555", name = "Owner" });
            if (path == "/v27.0/me/permissions")
                return JsonResponse(HttpStatusCode.OK, new
                {
                    data = new[]
                    {
                        new { permission = "ads_read", status = "granted" },
                        new { permission = "business_management", status = "granted" }
                    }
                });
            return JsonResponse(HttpStatusCode.NotFound, new { });
        });

        var adapter = new MetaOAuthAdapter(new HttpClient(handler.Object), _configuration, Mock.Of<ILogger<MetaOAuthAdapter>>());
        var connectionService = PlatformConnectionService.CreateWithAdapters(
            new[] { adapter },
            uow,
            _dataProtectionProvider,
            stateStore,
            _timeProvider,
            Mock.Of<ILogger<PlatformConnectionService>>());

        var start1 = await connectionService.StartAuthorizationAsync(PlatformType.MetaAds, TestUserId);
        Assert.True((await connectionService.HandleCallbackAsync(PlatformType.MetaAds, new OAuthCallbackRequest("c1", start1.State, null, null))).Success);
        var originalId = (await db.OAuthConnections.SingleAsync(c => c.UserId == TestUserId && c.PlatformType == PlatformType.MetaAds)).Id;

        var client = new Client
        {
            CompanyName = "Keep Me Co",
            ManagerId = TestUserId,
            UnitCurrency = Currency.USD,
            Website = "https://keepme.example.com",
            Email = "ops@keepme.example.com",
            Phone = "+15550199",
            Country = "US",
            BusinessModel = BusinessModel.Lead,
            Status = ClientStatus.Active,
            CreatedAt = _timeProvider.GetUtcNow()
        };
        await db.client.AddAsync(client);
        await db.SaveChangesAsync();

        var platform = new Platform
        {
            ClientId = client.Id,
            PlatformType = PlatformType.MetaAds,
            Status = PlatformStatus.Connected,
            Currency = Currency.USD,
            ExternalAccountId = "222333444",
            OAuthConnectionId = originalId,
            CreatedAt = _timeProvider.GetUtcNow()
        };
        await db.platform.AddAsync(platform);
        await db.SaveChangesAsync();

        // Advance past 60-day token expiry
        _timeProvider.Advance(TimeSpan.FromDays(61));
        currentToken = "EAAB_token_v2_reauthorized";

        Assert.Null(await connectionService.GetConnectionAsync(PlatformType.MetaAds, TestUserId));
        var expiredCreds = await connectionService.GetValidCredentialsAsync(PlatformType.MetaAds, TestUserId);
        Assert.False(expiredCreds.Success);
        Assert.Equal(OAuthErrorCodes.InvalidGrant, expiredCreds.ErrorCode);

        var start2 = await connectionService.StartAuthorizationAsync(PlatformType.MetaAds, TestUserId);
        Assert.False(start2.AlreadyConnected);
        Assert.True((await connectionService.HandleCallbackAsync(PlatformType.MetaAds, new OAuthCallbackRequest("c2", start2.State, null, null))).Success);

        var refreshedCreds = await connectionService.GetValidCredentialsAsync(PlatformType.MetaAds, TestUserId);
        Assert.True(refreshedCreds.Success);
        Assert.Equal(originalId, refreshedCreds.ConnectionId);
        Assert.Equal("EAAB_token_v2_reauthorized", refreshedCreds.AccessToken);

        var retainedPlatform = await db.platform.SingleAsync(p => p.Id == platform.Id);
        Assert.Equal(originalId, retainedPlatform.OAuthConnectionId);
        Assert.Equal("222333444", retainedPlatform.ExternalAccountId);
    }

    [Fact]
    public void KeyedDiRegistration_ResolvesMetaOAuthAndMetaAdsService()
    {
        var services = new ServiceCollection();
        services.AddSingleton(_configuration);
        services.AddLogging();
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

        Assert.IsType<MetaOAuthAdapter>(scope.ServiceProvider.GetKeyedService<IPlatformOAuthAdapter>(PlatformType.MetaAds));
        Assert.IsType<MetaAdsService>(scope.ServiceProvider.GetKeyedService<IPlatformAdsService>(PlatformType.MetaAds));
    }
}
