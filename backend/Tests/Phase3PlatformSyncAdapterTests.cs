using System.Reflection;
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
using Google.Ads.GoogleAds.V26.Common;
using Google.Ads.GoogleAds.V26.Enums;
using Google.Ads.GoogleAds.V26.Resources;
using Google.Ads.GoogleAds.V26.Services;
using Grpc.Core;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using Moq;

namespace Dashboard.Tests;

public class Phase3PlatformSyncAdapterTests
{
    private readonly FakeTimeProvider _timeProvider = new(new DateTimeOffset(2026, 12, 15, 12, 0, 0, TimeSpan.Zero));
    private readonly IConfiguration _configuration = new ConfigurationBuilder()
        .AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["GoogleOAuth:ClientId"] = "test-client-id",
            ["GoogleOAuth:ClientSecret"] = "test-client-secret",
            ["GoogleOAuth:RedirectUri"] = "https://localhost:3000/api/google-ads/callback",
            ["GoogleAds:DeveloperToken"] = "test-dev-token"
        })
        .Build();

    [Fact]
    public void ApplicationAssembly_HasNoGoogleAdsSdkOrGrpcDependency()
    {
        var referencedAssemblies = typeof(PlatformSyncService).Assembly.GetReferencedAssemblies();

        Assert.DoesNotContain(referencedAssemblies, a =>
            a.Name is not null &&
            (a.Name.StartsWith("Google.Ads", StringComparison.OrdinalIgnoreCase) ||
             a.Name.StartsWith("Grpc.", StringComparison.OrdinalIgnoreCase)));
    }

    [Fact]
    public void KeyedDiResolution_WiresGoogleAdsService_And_PlatformSyncService()
    {
        var dbOptions = new DbContextOptionsBuilder<AppDbContext>()
            .UseInMemoryDatabase($"Phase3Di_{Guid.NewGuid():N}")
            .Options;
        using var db = new AppDbContext(dbOptions);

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
        services.AddKeyedScoped<IPlatformAdsService, Dashboard.Infrastructure.Ads.GoogleAdsService>(
            PlatformType.GoogleAds);
        services.AddScoped<IPlatformConnectionService, PlatformConnectionService>();
        services.AddScoped<PlatformSyncPersister>();
        services.AddScoped<IPlatformSyncService, PlatformSyncService>();

        using var provider = services.BuildServiceProvider();
        using var scope = provider.CreateScope();

        var googleAdsPlatformService = scope.ServiceProvider.GetKeyedService<IPlatformAdsService>(PlatformType.GoogleAds);
        Assert.IsType<Dashboard.Infrastructure.Ads.GoogleAdsService>(googleAdsPlatformService);
        Assert.Null(scope.ServiceProvider.GetKeyedService<IPlatformAdsService>(PlatformType.MetaAds));

        var syncService = scope.ServiceProvider.GetRequiredService<IPlatformSyncService>();
        Assert.IsType<PlatformSyncService>(syncService);

        var connectionService = scope.ServiceProvider.GetRequiredService<IPlatformConnectionService>();
        Assert.IsType<PlatformConnectionService>(connectionService);
    }

    [Fact]
    public void GoogleAdsService_ClassifiesTransientAndPermanentErrorsAccurately()
    {
        var service = new Dashboard.Infrastructure.Ads.GoogleAdsService(_configuration, Mock.Of<ILogger<Dashboard.Infrastructure.Ads.GoogleAdsService>>());

        Assert.True(service.IsTransientException(new RpcException(new Status(StatusCode.Unavailable, "unavailable"))));
        Assert.True(service.IsTransientException(new RpcException(new Status(StatusCode.DeadlineExceeded, "timeout"))));
        Assert.True(service.IsTransientException(new RpcException(new Status(StatusCode.ResourceExhausted, "quota"))));
        Assert.True(service.IsTransientException(new RpcException(new Status(StatusCode.Internal, "internal"))));
        Assert.True(service.IsTransientException(new RpcException(new Status(StatusCode.Aborted, "aborted"))));
        Assert.True(service.IsTransientException(new HttpRequestException("network")));
        Assert.False(service.IsTransientException(new RpcException(new Status(StatusCode.PermissionDenied, "denied"))));
        Assert.False(service.IsTransientException(new RpcException(new Status(StatusCode.InvalidArgument, "bad"))));

        Assert.Equal(
            GoogleOAuthErrorCodes.AuthorizationFailed,
            service.ClassifyErrorCode(new RpcException(new Status(StatusCode.Unauthenticated, "unauth"))));
        Assert.Equal(
            GoogleOAuthErrorCodes.UnauthorizedCustomerAccount,
            service.ClassifyErrorCode(new RpcException(new Status(StatusCode.PermissionDenied, "denied"))));
        Assert.Equal(
            GoogleOAuthErrorCodes.SyncFailed,
            service.ClassifyErrorCode(new RpcException(new Status(StatusCode.Unavailable, "unavailable"))));
    }

    [Fact]
    public void GoogleAdsMapper_MapsSdkResourcesToCanonicalModels()
    {
        Assert.Equal("1757564917", GoogleAdsMapper.NormalizeCustomerId("customers/175-756-4917"));
        Assert.Equal("175-756-4917", GoogleAdsMapper.FormatCustomerId("1757564917"));
        Assert.Equal(12.345678, GoogleAdsMapper.ConvertMicrosToCurrency(12_345_678L));
        Assert.Equal(0.0, GoogleAdsMapper.ConvertMicrosToCurrency(-500L));

        var customer = new Customer
        {
            Id = 1757564917,
            DescriptiveName = "Acme Store",
            CurrencyCode = "SAR",
            TimeZone = "Asia/Riyadh"
        };
        var metadata = GoogleAdsMapper.MapAccountMetadata(customer, "1757564917");
        Assert.NotNull(metadata);
        Assert.Equal("1757564917", metadata!.ExternalAccountId);
        Assert.Equal("175-756-4917", metadata.FormattedExternalId);
        Assert.Equal("Acme Store", metadata.AccountName);
        Assert.Equal("SAR", metadata.CurrencyCode);
        Assert.Equal("Asia/Riyadh", metadata.TimeZone);

        var sdkCampaign = new Google.Ads.GoogleAds.V26.Resources.Campaign
        {
            Id = 101,
            Name = "PMax Spring",
            Status = CampaignStatusEnum.Types.CampaignStatus.Enabled,
            AdvertisingChannelType = AdvertisingChannelTypeEnum.Types.AdvertisingChannelType.PerformanceMax
        };
        var campaign = GoogleAdsMapper.MapCampaign(sdkCampaign);
        Assert.NotNull(campaign);
        Assert.Equal("101", campaign!.ExternalId);
        Assert.Equal(CampaignStatus.Active, campaign.Status);
        Assert.Equal(CampaignObjective.Sales, campaign.Objective);
        Assert.Equal("PerformanceMax", campaign.ChannelType);

        var adRow = new GoogleAdsRow
        {
            Campaign = new Google.Ads.GoogleAds.V26.Resources.Campaign { Id = 101 },
            AdGroup = new AdGroup { Id = 202 },
            AdGroupAd = new AdGroupAd
            {
                Status = AdGroupAdStatusEnum.Types.AdGroupAdStatus.Enabled,
                Ad = new Google.Ads.GoogleAds.V26.Resources.Ad
                {
                    Id = 303,
                    Type = AdTypeEnum.Types.AdType.ResponsiveSearchAd,
                    ResponsiveSearchAd = new ResponsiveSearchAdInfo
                    {
                        Headlines = { new AdTextAsset { Text = "Spring Deals" } },
                        Descriptions = { new AdTextAsset { Text = "Save 20% today" } }
                    }
                }
            }
        };
        var ad = GoogleAdsMapper.MapAd(adRow);
        Assert.NotNull(ad);
        Assert.Equal("303", ad!.ExternalId);
        Assert.Equal("202", ad.AdSetExternalId);
        Assert.Equal("Spring Deals", ad.Headline);
        Assert.Equal("Save 20% today", ad.Description);
        Assert.Equal(AdStatus.Active, ad.Status);
    }

    [Fact]
    public void GoogleAdsMapper_MapDiscoveredAccount_AllowsClosedTestAccount_ButRejectsClosedProductionAccount()
    {
        var closedTest = new CustomerClient
        {
            Id = 9750530064,
            DescriptiveName = "Elzero Test client acc",
            Manager = false,
            Level = 1,
            Hidden = false,
            Status = CustomerStatusEnum.Types.CustomerStatus.Closed,
            TestAccount = true,
            CurrencyCode = "EGP"
        };
        var mappedTest = GoogleAdsMapper.MapDiscoveredAccount(closedTest, "3674643588");
        Assert.NotNull(mappedTest);
        Assert.Equal("9750530064", mappedTest!.ExternalAccountId);
        Assert.Equal("3674643588", mappedTest.ManagerAccountId);

        var closedProd = new CustomerClient
        {
            Id = 5556667778,
            DescriptiveName = "Closed Prod",
            Manager = false,
            Level = 1,
            Hidden = false,
            Status = CustomerStatusEnum.Types.CustomerStatus.Closed,
            TestAccount = false,
            CurrencyCode = "EGP"
        };
        Assert.Null(GoogleAdsMapper.MapDiscoveredAccount(closedProd, "3674643588"));
    }

    [Fact]
    public async Task PlatformSyncService_ReturnsUnsupportedPlatform_WhenNoAdapterRegistered()
    {
        var platform = new Platform
        {
            Id = 55,
            ClientId = 10,
            PlatformType = PlatformType.MetaAds,
            Status = PlatformStatus.Connected,
            ExternalAccountId = "act_12345"
        };

        var platformRepo = new Mock<IPlatformRepo>();
        platformRepo.Setup(r => r.GetByIdWithDetailsAsync(55)).ReturnsAsync(platform);

        var uow = new Mock<IUnitOfWork>();
        uow.SetupGet(x => x.Platform).Returns(platformRepo.Object);

        var syncService = PlatformSyncService.CreateWithServices(
            Array.Empty<IPlatformAdsService>(),
            Mock.Of<IPlatformConnectionService>(),
            uow.Object,
            new PlatformSyncPersister(uow.Object),
            _timeProvider,
            Mock.Of<ILogger<PlatformSyncService>>());

        var result = await syncService.SynchronizePlatformAsync(10, 55);

        Assert.False(result.Success);
        Assert.Equal(OAuthErrorCodes.UnsupportedPlatform, result.ErrorCode);
    }
}
