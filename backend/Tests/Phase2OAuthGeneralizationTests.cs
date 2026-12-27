using System.Net;
using System.Net.Http.Json;
using Dashboard.Application.DTOs;
using Dashboard.Application.Helpers;
using Dashboard.Application.Interfaces;
using Dashboard.Application.Interfaces.Repositories;
using Dashboard.Application.Interfaces.Services;
using Dashboard.Application.Services;
using Dashboard.Domain.Entities;
using Dashboard.Domain.Enums;
using Dashboard.Infrastructure;
using Dashboard.Infrastructure.OAuth;
using Dashboard.Infrastructure.Repositories;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using Moq;
using Moq.Protected;

namespace Dashboard.Tests;

public class Phase2OAuthGeneralizationTests
{
    private const string TestClientId = "243100354746-ts5ocku0ekqb382ccgvmktd4dtlijmvs.apps.googleusercontent.com";
    private const string TestClientSecret = "mock_super_secret_client_key_12345";
    private const string TestRedirectUri = "https://localhost:3000/api/google-ads/callback";
    private const string TestUserId = "user-phase2-001";

    private readonly FakeTimeProvider _timeProvider;
    private readonly IConfiguration _configuration;
    private readonly IDataProtectionProvider _dataProtectionProvider;

    public Phase2OAuthGeneralizationTests()
    {
        _timeProvider = new FakeTimeProvider(new DateTimeOffset(2026, 12, 15, 12, 0, 0, TimeSpan.Zero));
        _configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["GoogleOAuth:ClientId"] = TestClientId,
                ["GoogleOAuth:ClientSecret"] = TestClientSecret,
                ["GoogleOAuth:RedirectUri"] = TestRedirectUri
            })
            .Build();
        _dataProtectionProvider = new EphemeralDataProtectionProvider();
    }

    private (AppDbContext Db, UnitOfWork Uow) CreateInMemoryUow()
    {
        var dbOptions = new DbContextOptionsBuilder<AppDbContext>()
            .UseInMemoryDatabase($"Phase2OAuth_{Guid.NewGuid():N}")
            .Options;

        var db = new AppDbContext(dbOptions);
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

    [Fact]
    public void OAuthStateStore_ValidatesPlatformTypeAndPreventsCrossPlatformReplay()
    {
        var store = new OAuthStateStore(_timeProvider);

        var googleState = store.Create(PlatformType.GoogleAds, TestUserId, "pkce-verifier-123");
        Assert.False(string.IsNullOrWhiteSpace(googleState));

        // Cross-platform replay attempt (GoogleAds state sent to MetaAds callback) is rejected
        var crossPlatformConsume = store.Consume(googleState, PlatformType.MetaAds);
        Assert.Null(crossPlatformConsume);

        // State was atomically invalidated on replay attempt so even subsequent Google consume fails
        Assert.Null(store.Consume(googleState, PlatformType.GoogleAds));

        // Valid single-use consume for matching platform (with optional null verifier)
        var nonPkceState = store.Create(PlatformType.MetaAds, TestUserId);
        var consumed = store.Consume(nonPkceState, PlatformType.MetaAds);
        Assert.NotNull(consumed);
        Assert.Equal(PlatformType.MetaAds, consumed.PlatformType);
        Assert.Equal(TestUserId, consumed.UserId);
        Assert.Null(consumed.CodeVerifier);

        // Reuse is rejected
        Assert.Null(store.Consume(nonPkceState, PlatformType.MetaAds));
    }

    [Fact]
    public async Task PlatformConnectionService_RejectsCrossPlatformStateReplayOnCallback()
    {
        var (_, uow) = CreateInMemoryUow();
        var stateStore = new OAuthStateStore(_timeProvider);

        var httpHandler = new Mock<HttpMessageHandler>();
        var googleAdapter = new GoogleOAuthAdapter(
            new HttpClient(httpHandler.Object),
            _configuration,
            Mock.Of<ILogger<GoogleOAuthAdapter>>());

        var metaAdapter = new FakeNonPkceAdapter(PlatformType.MetaAds);

        var connectionService = PlatformConnectionService.CreateWithAdapters(
            new IPlatformOAuthAdapter[] { googleAdapter, metaAdapter },
            uow,
            _dataProtectionProvider,
            stateStore,
            _timeProvider,
            Mock.Of<ILogger<PlatformConnectionService>>());

        // Start Google OAuth
        var googleStart = await connectionService.StartAuthorizationAsync(PlatformType.GoogleAds, TestUserId);
        Assert.False(string.IsNullOrWhiteSpace(googleStart.State));

        // Replay Google state against MetaAds callback
        var replayResult = await connectionService.HandleCallbackAsync(
            PlatformType.MetaAds,
            new OAuthCallbackRequest("auth_code", googleStart.State, null, null));

        Assert.False(replayResult.Success);
        Assert.Equal(OAuthErrorCodes.InvalidState, replayResult.ErrorCode);
        Assert.Equal(0, metaAdapter.ExchangeCalls);
    }

    [Fact]
    public async Task GoogleOAuth_ExistingEncryptedTokensWithLegacyPurpose_RemainDecryptableAndRefreshCleanly()
    {
        var (db, uow) = CreateInMemoryUow();
        var stateStore = new OAuthStateStore(_timeProvider);

        // Encrypt tokens directly using the legacy Data Protection purpose string
        var legacyProtector = _dataProtectionProvider.CreateProtector("Dashboard.GoogleOAuth.Tokens.v1");
        const string originalRefreshToken = "1//legacy_refresh_token_abc";
        const string cachedAccessToken = "ya29.legacy_cached_access";
        const string refreshedAccessToken = "ya29.new_refreshed_access";

        await db.OAuthConnections.AddAsync(new OAuthConnection
        {
            UserId = TestUserId,
            PlatformType = PlatformType.GoogleAds,
            AccessTokenEncrypted = legacyProtector.Protect(cachedAccessToken),
            RefreshTokenEncrypted = legacyProtector.Protect(originalRefreshToken),
            AccessTokenExpiresAt = _timeProvider.GetUtcNow().AddMinutes(10),
            Scopes = GoogleOAuthAdapter.GoogleAdsScope,
            CreatedAt = _timeProvider.GetUtcNow().AddDays(-5),
            UpdatedAt = _timeProvider.GetUtcNow().AddDays(-5)
        });
        await db.SaveChangesAsync();

        int refreshRequests = 0;
        var handler = new Mock<HttpMessageHandler>();
        handler.Protected()
            .Setup<Task<HttpResponseMessage>>(
                "SendAsync",
                ItExpr.Is<HttpRequestMessage>(req =>
                    req.RequestUri != null &&
                    req.RequestUri.AbsoluteUri == GoogleOAuthAdapter.TokenEndpoint),
                ItExpr.IsAny<CancellationToken>())
            .Callback(() => refreshRequests++)
            .ReturnsAsync(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = JsonContent.Create(new GoogleTokenResponse
                {
                    AccessToken = refreshedAccessToken,
                    ExpiresIn = 3600
                })
            });

        var googleAdapter = new GoogleOAuthAdapter(
            new HttpClient(handler.Object),
            _configuration,
            Mock.Of<ILogger<GoogleOAuthAdapter>>());
        Assert.Equal("Dashboard.GoogleOAuth.Tokens.v1", googleAdapter.TokenProtectionPurpose);

        var connectionService = PlatformConnectionService.CreateWithAdapters(
            new[] { googleAdapter },
            uow,
            _dataProtectionProvider,
            stateStore,
            _timeProvider,
            Mock.Of<ILogger<PlatformConnectionService>>());

        // 1. Cached access token is valid (> 30s buffer): decrypted without HTTP refresh
        var validCreds = await connectionService.GetValidCredentialsAsync(PlatformType.GoogleAds, TestUserId);
        Assert.True(validCreds.Success);
        Assert.Equal(cachedAccessToken, validCreds.AccessToken);
        Assert.Equal(originalRefreshToken, validCreds.RefreshToken);
        Assert.Equal(0, refreshRequests);

        // 2. Advance within 30s safety buffer -> triggers refresh and persists newly encrypted token
        _timeProvider.Advance(TimeSpan.FromMinutes(9).Add(TimeSpan.FromSeconds(40)));
        var refreshedCreds = await connectionService.GetValidCredentialsAsync(PlatformType.GoogleAds, TestUserId);
        Assert.True(refreshedCreds.Success);
        Assert.Equal(refreshedAccessToken, refreshedCreds.AccessToken);
        Assert.Equal(originalRefreshToken, refreshedCreds.RefreshToken);
        Assert.Equal(1, refreshRequests);

        var updatedEntity = await db.OAuthConnections.FirstAsync(c => c.UserId == TestUserId);
        Assert.Equal(refreshedAccessToken, legacyProtector.Unprotect(updatedEntity.AccessTokenEncrypted));
    }

    [Fact]
    public async Task PlatformConnectionService_SupportsNonPkceAdapterWithoutRefreshOrRevocation()
    {
        var (db, uow) = CreateInMemoryUow();
        var stateStore = new OAuthStateStore(_timeProvider);
        var metaAdapter = new FakeNonPkceAdapter(PlatformType.MetaAds);

        var connectionService = PlatformConnectionService.CreateWithAdapters(
            new IPlatformOAuthAdapter[] { metaAdapter },
            uow,
            _dataProtectionProvider,
            stateStore,
            _timeProvider,
            Mock.Of<ILogger<PlatformConnectionService>>());

        // 1. Start auth: no PKCE challenge passed
        var start = await connectionService.StartAuthorizationAsync(PlatformType.MetaAds, TestUserId);
        Assert.False(start.AlreadyConnected);
        Assert.NotNull(start.State);
        Assert.Null(metaAdapter.LastUrlRequest?.CodeChallenge);

        // 2. Callback without refresh token succeeds because policy does not require refresh token
        var callback = await connectionService.HandleCallbackAsync(
            PlatformType.MetaAds,
            new OAuthCallbackRequest("meta_code", start.State, null, null));
        Assert.True(callback.Success);

        var stored = await db.OAuthConnections.SingleAsync(c => c.UserId == TestUserId && c.PlatformType == PlatformType.MetaAds);
        var metaProtector = _dataProtectionProvider.CreateProtector(metaAdapter.TokenProtectionPurpose);
        Assert.Equal("meta_access_token", metaProtector.Unprotect(stored.AccessTokenEncrypted));
        Assert.Equal(string.Empty, stored.RefreshTokenEncrypted);

        // 3. Credentials retrieval returns access token when valid
        var creds = await connectionService.GetValidCredentialsAsync(PlatformType.MetaAds, TestUserId);
        Assert.True(creds.Success);
        Assert.Equal("meta_access_token", creds.AccessToken);

        // 4. Disconnect skips revocation when SupportsRevocation is false and deletes connection
        var disconnected = await connectionService.DisconnectAsync(PlatformType.MetaAds, TestUserId);
        Assert.True(disconnected);
        Assert.Equal(0, metaAdapter.RevokeCalls);
        Assert.Empty(db.OAuthConnections);
    }

    [Fact]
    public async Task KeyedDiResolution_WiresGoogleOAuthThroughPlatformConnectionService()
    {
        var (db, _) = CreateInMemoryUow();

        var services = new ServiceCollection();
        services.AddSingleton(_configuration);
        services.AddSingleton<TimeProvider>(_timeProvider);
        services.AddSingleton<OAuthStateStore>();
        services.AddDataProtection();
        services.AddLogging();
        services.AddSingleton(db);
        services.AddScoped<IAdRepo, AdRepo>();
        services.AddScoped<IAdSetRepo, AdSetRepo>();
        services.AddScoped<IAssignmentRepo, AssignmentRepo>();
        services.AddScoped<IAssociateProfileRepo, AssociateProfileRepo>();
        services.AddScoped<IAssociateTeamRepo, AssociateTeamRepo>();
        services.AddScoped<ICampaignRepo, CampaignRepo>();
        services.AddScoped<IClientRepo, ClientRepo>();
        services.AddScoped<IPlatformRepo, PlatformRepo>();
        services.AddScoped<IUserRepo, UserRepo>();
        services.AddScoped<IRefreshTokenRepo, RefreshTokenRepo>();
        services.AddScoped<IClientTargetRepo, ClientTargetRepo>();
        services.AddScoped<IAdDailyMetricsRepo, AdDailyMetricsRepo>();
        services.AddScoped<ISearchTermRepo, SearchTermRepo>();
        services.AddScoped<IExchangeRateRepo, ExchangeRateRepo>();
        services.AddScoped<IOAuthConnectionRepo, OAuthConnectionRepo>();
        services.AddScoped<IAssetGroupRepo, AssetGroupRepo>();
        services.AddScoped<IDailyAssetGroupMetricsRepo, DailyAssetGroupMetricsRepo>();
        services.AddScoped<IUnitOfWork, UnitOfWork>();
        services.AddHttpClient<GoogleOAuthAdapter>();
        services.AddKeyedScoped<IPlatformOAuthAdapter, GoogleOAuthAdapter>(
            PlatformType.GoogleAds,
            (sp, _) => sp.GetRequiredService<GoogleOAuthAdapter>());
        services.AddScoped<IPlatformConnectionService, PlatformConnectionService>();

        await using var provider = services.BuildServiceProvider();
        using var scope = provider.CreateScope();

        var keyedAdapter = scope.ServiceProvider.GetKeyedService<IPlatformOAuthAdapter>(PlatformType.GoogleAds);
        Assert.IsType<GoogleOAuthAdapter>(keyedAdapter);
        Assert.Null(scope.ServiceProvider.GetKeyedService<IPlatformOAuthAdapter>(PlatformType.MetaAds));

        var connectionService = scope.ServiceProvider.GetRequiredService<IPlatformConnectionService>();
        var startResult = await connectionService.StartAuthorizationAsync(PlatformType.GoogleAds, TestUserId);
        Assert.False(startResult.HasToken);
        Assert.NotNull(startResult.AuthorizationUrl);
        Assert.StartsWith(GoogleOAuthAdapter.AuthorizationEndpoint, startResult.AuthorizationUrl);
    }

    [Fact]
    public async Task PlatformConnectionService_AssociatesAndDisconnectsClientAccount_PreservingImmutabilityAndHistory()
    {
        var (db, uow) = CreateInMemoryUow();
        var stateStore = new OAuthStateStore(_timeProvider);
        var googleAdapter = new GoogleOAuthAdapter(
            new HttpClient(new Mock<HttpMessageHandler>().Object),
            _configuration,
            Mock.Of<ILogger<GoogleOAuthAdapter>>());

        var connectionService = PlatformConnectionService.CreateWithAdapters(
            new[] { googleAdapter },
            uow,
            _dataProtectionProvider,
            stateStore,
            _timeProvider,
            Mock.Of<ILogger<PlatformConnectionService>>());

        var client = new Client
        {
            CompanyName = "Acme Corp",
            ManagerId = TestUserId,
            UnitCurrency = Currency.USD,
            Website = "https://acme.example.com",
            Email = "ops@acme.example.com",
            Phone = "+15550100",
            Country = "US",
            BusinessModel = BusinessModel.Ecommerce,
            Status = ClientStatus.Active,
            CreatedAt = _timeProvider.GetUtcNow()
        };
        await db.client.AddAsync(client);

        var protector = _dataProtectionProvider.CreateProtector(GoogleOAuthAdapter.LegacyTokenProtectionPurpose);
        var conn = new OAuthConnection
        {
            UserId = TestUserId,
            PlatformType = PlatformType.GoogleAds,
            AccessTokenEncrypted = protector.Protect("access"),
            RefreshTokenEncrypted = protector.Protect("refresh"),
            AccessTokenExpiresAt = _timeProvider.GetUtcNow().AddHours(1),
            CreatedAt = _timeProvider.GetUtcNow(),
            UpdatedAt = _timeProvider.GetUtcNow()
        };
        await db.OAuthConnections.AddAsync(conn);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        var associate = await connectionService.AssociateAccountWithClientAsync(
            new PlatformAccountAssociationRequest(
                PlatformType.GoogleAds,
                TestUserId,
                client.Id,
                ExternalAccountId: "1757564917",
                AccountName: "Acme Ads",
                CurrencyCode: "USD",
                ManagerAccountId: "3674643588",
                ClientExternalId: "175-756-4917"));

        Assert.True(associate.Success);
        Assert.Equal(conn.Id, associate.OAuthConnectionId);

        // Immutability prevents associating a different external account to the same client
        var immutableFailure = await connectionService.AssociateAccountWithClientAsync(
            new PlatformAccountAssociationRequest(
                PlatformType.GoogleAds,
                TestUserId,
                client.Id,
                ExternalAccountId: "9998887776",
                AccountName: "Other Ads",
                CurrencyCode: "USD"));

        Assert.False(immutableFailure.Success);
        Assert.Equal(OAuthErrorCodes.AccountAssociationImmutable, immutableFailure.ErrorCode);

        // Disconnecting client account unlinks OAuthConnectionId while preserving ExternalAccountId
        var disconnect = await connectionService.DisconnectClientAccountAsync(PlatformType.GoogleAds, TestUserId, client.Id);
        Assert.True(disconnect.Success);

        var platform = await db.platform.SingleAsync(p => p.ClientId == client.Id);
        Assert.Equal(PlatformStatus.NotConnected, platform.Status);
        Assert.Null(platform.OAuthConnectionId);
        Assert.Equal("1757564917", platform.ExternalAccountId);
    }

    [Fact]
    public async Task PlatformConnectionService_ExpiredNonRefreshableToken_AllowsReauthorizationWithoutLosingClientOrHistory()
    {
        var (db, uow) = CreateInMemoryUow();
        var stateStore = new OAuthStateStore(_timeProvider);
        var metaAdapter = new FakeNonPkceAdapter(PlatformType.MetaAds);

        var connectionService = PlatformConnectionService.CreateWithAdapters(
            new IPlatformOAuthAdapter[] { metaAdapter },
            uow,
            _dataProtectionProvider,
            stateStore,
            _timeProvider,
            Mock.Of<ILogger<PlatformConnectionService>>());

        // 1. Initial connection (no refresh token, 60-day access token)
        var initialStart = await connectionService.StartAuthorizationAsync(PlatformType.MetaAds, TestUserId);
        var initialCallback = await connectionService.HandleCallbackAsync(
            PlatformType.MetaAds,
            new OAuthCallbackRequest("initial_code", initialStart.State, null, null));
        Assert.True(initialCallback.Success);

        var initialConn = await db.OAuthConnections.SingleAsync(c => c.UserId == TestUserId && c.PlatformType == PlatformType.MetaAds);
        var originalConnectionId = initialConn.Id;

        // 2. Seed client, linked Meta platform, and historical campaign/adset/ad/metrics
        var client = new Client
        {
            CompanyName = "Meta Client Co",
            ManagerId = TestUserId,
            UnitCurrency = Currency.USD,
            Website = "https://meta-client.example.com",
            Email = "ops@meta-client.example.com",
            Phone = "+15550101",
            Country = "US",
            BusinessModel = BusinessModel.Ecommerce,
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
            ExternalAccountId = "1234567890",
            AccountName = "Meta Client Ad Account",
            OAuthConnectionId = originalConnectionId,
            CreatedAt = _timeProvider.GetUtcNow()
        };
        await db.platform.AddAsync(platform);
        await db.SaveChangesAsync();

        var campaign = new Campaign
        {
            PlatformId = platform.Id,
            ExternalId = "meta-camp-1",
            Name = "Historical Campaign",
            Objective = CampaignObjective.Sales,
            Currency = Currency.USD,
            Status = CampaignStatus.Active,
            StartDate = _timeProvider.GetUtcNow().AddDays(-30),
            CreatedAt = _timeProvider.GetUtcNow().AddDays(-30)
        };
        await db.campaign.AddAsync(campaign);
        await db.SaveChangesAsync();

        var adSet = new AdSet
        {
            CampaignId = campaign.Id,
            ExternalId = "meta-adset-1",
            Name = "Historical AdSet",
            AudienceType = "Meta",
            AgeRange = "All",
            Gender = AdSetGender.All,
            Status = AdSetStatus.Active,
            StartDate = _timeProvider.GetUtcNow().AddDays(-30)
        };
        await db.adset.AddAsync(adSet);
        await db.SaveChangesAsync();

        var ad = new Ad
        {
            AdSetId = adSet.Id,
            ExternalId = "meta-ad-1",
            Name = "Historical Ad",
            Headline = "Shop Now",
            Status = AdStatus.Active,
            CreatedAt = _timeProvider.GetUtcNow().AddDays(-30)
        };
        await db.ad.AddAsync(ad);
        await db.SaveChangesAsync();

        var metric = new AdDailyMetrics
        {
            AdId = ad.Id,
            Date = new DateOnly(2026, 12, 1),
            Impressions = 1000,
            Clicks = 50,
            Conversions = 5,
            Spend = 25.5,
            Revenue = 150.0
        };
        await db.AdDailyMetrics.AddAsync(metric);
        await db.SaveChangesAsync();

        // 3. Advance past 60-day token expiry
        _timeProvider.Advance(TimeSpan.FromDays(61));
        metaAdapter.NextAccessToken = "meta_reauthorized_access_token";

        // Expired non-refreshable connection reports null status and InvalidGrant credentials
        Assert.Null(await connectionService.GetConnectionAsync(PlatformType.MetaAds, TestUserId));
        var expiredCreds = await connectionService.GetValidCredentialsAsync(PlatformType.MetaAds, TestUserId);
        Assert.False(expiredCreds.Success);
        Assert.Equal(OAuthErrorCodes.InvalidGrant, expiredCreds.ErrorCode);

        // 4. Reauthorization is allowed and updates the existing OAuthConnection row in place
        var reauthStart = await connectionService.StartAuthorizationAsync(PlatformType.MetaAds, TestUserId);
        Assert.False(reauthStart.AlreadyConnected);
        Assert.NotNull(reauthStart.AuthorizationUrl);

        var reauthCallback = await connectionService.HandleCallbackAsync(
            PlatformType.MetaAds,
            new OAuthCallbackRequest("reauth_code", reauthStart.State, null, null));
        Assert.True(reauthCallback.Success);

        // 5. Verify same connection row ID, refreshed credentials, and intact client/history
        var connections = await db.OAuthConnections.Where(c => c.UserId == TestUserId && c.PlatformType == PlatformType.MetaAds).ToListAsync();
        Assert.Single(connections);
        Assert.Equal(originalConnectionId, connections[0].Id);

        var newCreds = await connectionService.GetValidCredentialsAsync(PlatformType.MetaAds, TestUserId);
        Assert.True(newCreds.Success);
        Assert.Equal(originalConnectionId, newCreds.ConnectionId);
        Assert.Equal("meta_reauthorized_access_token", newCreds.AccessToken);

        var persistedPlatform = await db.platform.SingleAsync(p => p.Id == platform.Id);
        Assert.Equal(PlatformStatus.Connected, persistedPlatform.Status);
        Assert.Equal(originalConnectionId, persistedPlatform.OAuthConnectionId);
        Assert.Equal(1, await db.campaign.CountAsync(c => c.PlatformId == platform.Id));
        Assert.Equal(1, await db.AdDailyMetrics.CountAsync(m => m.AdId == ad.Id));
    }

    private sealed class FakeNonPkceAdapter : IPlatformOAuthAdapter
    {
        public FakeNonPkceAdapter(PlatformType platformType)
        {
            PlatformType = platformType;
            TokenProtectionPurpose = $"Dashboard.{platformType}.Tokens.v1";
        }

        public PlatformType PlatformType { get; }
        public string TokenProtectionPurpose { get; }
        public bool UsesPkce => false;
        public bool RequiresRefreshTokenOnConnect => false;
        public bool SupportsRefreshToken => false;
        public bool SupportsRevocation => false;
        public string NextAccessToken { get; set; } = "meta_access_token";
        public OAuthAuthorizationUrlRequest? LastUrlRequest { get; private set; }
        public int ExchangeCalls { get; private set; }
        public int RevokeCalls { get; private set; }

        public string BuildAuthorizationUrl(OAuthAuthorizationUrlRequest request)
        {
            LastUrlRequest = request;
            return $"https://example.test/oauth?state={Uri.EscapeDataString(request.State)}";
        }

        public Task<OAuthTokenExchangeResult> ExchangeCodeAsync(
            OAuthCodeExchangeRequest request,
            CancellationToken cancellationToken = default)
        {
            ExchangeCalls++;
            return Task.FromResult(OAuthTokenExchangeResult.Ok(
                new OAuthTokenSet(NextAccessToken, null, 5184000, "ads_read")));
        }

        public Task<OAuthTokenExchangeResult> RefreshTokenAsync(
            OAuthTokenRefreshRequest request,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(OAuthTokenExchangeResult.Fail(OAuthErrorCodes.AuthorizationFailed));

        public Task RevokeTokenAsync(
            OAuthTokenRevocationRequest request,
            CancellationToken cancellationToken = default)
        {
            RevokeCalls++;
            return Task.CompletedTask;
        }

        public string MapAuthorizationError(string? providerError) =>
            string.IsNullOrEmpty(providerError) ? OAuthErrorCodes.AuthorizationFailed : providerError;
    }
}
