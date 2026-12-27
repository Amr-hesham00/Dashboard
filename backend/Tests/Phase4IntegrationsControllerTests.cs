using System.Security.Claims;
using Dashboard.API.Controllers;
using Dashboard.Application.DTOs;
using Dashboard.Application.Interfaces.Services;
using Dashboard.Domain.Entities;
using Dashboard.Domain.Enums;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Moq;

namespace Dashboard.Tests;

public class Phase4IntegrationsControllerTests
{
    private static IntegrationsController CreateController(
        Mock<IPlatformConnectionService> connectionMock,
        Mock<IPlatformSyncService>? syncMock = null,
        string? userId = "user-123",
        bool isHttps = true,
        string? cookieHeader = null)
    {
        var controller = new IntegrationsController(connectionMock.Object, syncMock?.Object);
        var httpContext = new DefaultHttpContext();
        httpContext.Request.Scheme = isHttps ? "https" : "http";

        if (!string.IsNullOrEmpty(cookieHeader))
        {
            httpContext.Request.Headers.Cookie = cookieHeader;
        }

        if (!string.IsNullOrEmpty(userId))
        {
            httpContext.User = new ClaimsPrincipal(new ClaimsIdentity(
                new[] { new Claim(ClaimTypes.NameIdentifier, userId) },
                "TestAuth"));
        }

        controller.ControllerContext = new ControllerContext { HttpContext = httpContext };
        return controller;
    }

    // ─── 1 & 2. Platform Parsing & Unsupported Platform Handling ──────────────────

    [Theory]
    [InlineData("google-ads", PlatformType.GoogleAds)]
    [InlineData("GoogleAds", PlatformType.GoogleAds)]
    [InlineData("GOOGLE-ADS", PlatformType.GoogleAds)]
    [InlineData("google_ads", PlatformType.GoogleAds)]
    [InlineData("meta-ads", PlatformType.MetaAds)]
    [InlineData("MetaAds", PlatformType.MetaAds)]
    [InlineData("tiktok-ads", PlatformType.TikTokAds)]
    [InlineData("TikTokAds", PlatformType.TikTokAds)]
    [InlineData("snapchat-ads", PlatformType.SnapchatAds)]
    [InlineData("SnapchatAds", PlatformType.SnapchatAds)]
    public void TryParsePlatform_SupportsKebabSnakeAndPascalCase(string input, PlatformType expected)
    {
        var ok = IntegrationsController.TryParsePlatform(input, out var parsed);

        Assert.True(ok);
        Assert.Equal(expected, parsed);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("0")]
    [InlineData("1")]
    [InlineData("linkedin-ads")]
    [InlineData("unknown")]
    public void TryParsePlatform_RejectsUnsupportedOrNumericValues(string input)
    {
        var ok = IntegrationsController.TryParsePlatform(input, out _);

        Assert.False(ok);
    }

    [Fact]
    public async Task Connect_UnsupportedPlatformSlug_Returns400WithUnsupportedPlatformErrorCode()
    {
        var connectionMock = new Mock<IPlatformConnectionService>();
        var controller = CreateController(connectionMock);

        var result = await controller.Connect("linkedin-ads");

        var badRequest = Assert.IsType<BadRequestObjectResult>(result);
        var errorCode = badRequest.Value?.GetType().GetProperty("errorCode")?.GetValue(badRequest.Value);
        Assert.Equal(OAuthErrorCodes.UnsupportedPlatform, errorCode);
    }

    [Fact]
    public async Task Connect_UnregisteredAdapter_Returns400UnsupportedPlatform()
    {
        var connectionMock = new Mock<IPlatformConnectionService>();
        connectionMock
            .Setup(s => s.StartAuthorizationAsync(PlatformType.TikTokAds, "user-123", It.IsAny<CancellationToken>()))
            .ThrowsAsync(new NotSupportedException("No OAuth adapter registered."));

        var controller = CreateController(connectionMock);

        var result = await controller.Connect("tiktok-ads");

        var badRequest = Assert.IsType<BadRequestObjectResult>(result);
        var errorCode = badRequest.Value?.GetType().GetProperty("errorCode")?.GetValue(badRequest.Value);
        Assert.Equal(OAuthErrorCodes.UnsupportedPlatform, errorCode);
    }

    // ─── 3 & 4. Connect, Callback & Platform-Scoped Cookies ───────────────────────

    [Fact]
    public async Task Connect_Success_SetsPlatformScopedCookieAndReturnsAuthorizationUrl()
    {
        var connectionMock = new Mock<IPlatformConnectionService>();
        connectionMock
            .Setup(s => s.StartAuthorizationAsync(PlatformType.MetaAds, "user-123", It.IsAny<CancellationToken>()))
            .ReturnsAsync(PlatformOAuthStartResult.Ok("https://facebook.com/dialog/oauth?state=abc", "state-meta-1"));

        var controller = CreateController(connectionMock, isHttps: true);

        var result = await controller.Connect("meta-ads");

        var ok = Assert.IsType<OkObjectResult>(result);
        var url = ok.Value?.GetType().GetProperty("authorizationUrl")?.GetValue(ok.Value) as string;
        Assert.Equal("https://facebook.com/dialog/oauth?state=abc", url);

        var setCookie = controller.Response.Headers.SetCookie.ToString();
        Assert.Contains("oauth_state_meta_ads=state-meta-1", setCookie);
        Assert.Contains("httponly", setCookie, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("secure", setCookie, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Connect_AlreadyConnected_Returns409Conflict()
    {
        var connectionMock = new Mock<IPlatformConnectionService>();
        connectionMock
            .Setup(s => s.StartAuthorizationAsync(PlatformType.GoogleAds, "user-123", It.IsAny<CancellationToken>()))
            .ReturnsAsync(PlatformOAuthStartResult.AlreadyConnectedResult());

        var controller = CreateController(connectionMock);

        var result = await controller.Connect("google-ads");

        var conflict = Assert.IsType<ConflictObjectResult>(result);
        var errorCode = conflict.Value?.GetType().GetProperty("errorCode")?.GetValue(conflict.Value);
        Assert.Equal(OAuthErrorCodes.AlreadyConnected, errorCode);
    }

    [Fact]
    public async Task Connect_MissingUserClaim_Returns401Unauthorized()
    {
        var connectionMock = new Mock<IPlatformConnectionService>();
        var controller = CreateController(connectionMock, userId: null);

        var result = await controller.Connect("google-ads");

        Assert.IsType<UnauthorizedObjectResult>(result);
    }

    [Fact]
    public async Task Callback_ReadsPlatformScopedCookie_DeletesIt_AndRedirectsOnSuccess()
    {
        var connectionMock = new Mock<IPlatformConnectionService>();
        OAuthCallbackRequest? capturedRequest = null;

        connectionMock
            .Setup(s => s.HandleCallbackAsync(PlatformType.MetaAds, It.IsAny<OAuthCallbackRequest>(), It.IsAny<CancellationToken>()))
            .Callback<PlatformType, OAuthCallbackRequest, CancellationToken>((_, req, _) => capturedRequest = req)
            .ReturnsAsync(OAuthCallbackResult.Ok());

        var controller = CreateController(
            connectionMock,
            userId: null,
            cookieHeader: "oauth_state_meta_ads=state-xyz; oauth_state_google_ads=other-state");

        var result = await controller.Callback("meta-ads", "auth-code", "state-xyz", null);

        Assert.NotNull(capturedRequest);
        Assert.Equal("state-xyz", capturedRequest!.BrowserState);
        Assert.Equal("auth-code", capturedRequest.Code);

        var redirect = Assert.IsType<RedirectResult>(result);
        Assert.StartsWith("http://localhost:3000/clients?auth=success&platform=meta-ads&message=", redirect.Url);

        var setCookie = controller.Response.Headers.SetCookie.ToString();
        Assert.Contains("oauth_state_meta_ads=;", setCookie);
    }

    [Fact]
    public async Task Callback_ErrorResult_RedirectsWithErrorCodeAndPlatform()
    {
        var connectionMock = new Mock<IPlatformConnectionService>();
        connectionMock
            .Setup(s => s.HandleCallbackAsync(PlatformType.GoogleAds, It.IsAny<OAuthCallbackRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(OAuthCallbackResult.Fail(OAuthErrorCodes.InvalidState));

        var controller = CreateController(connectionMock, userId: null);

        var result = await controller.Callback("google-ads", null, "bad-state", null);

        var redirect = Assert.IsType<RedirectResult>(result);
        Assert.Contains("auth=error", redirect.Url);
        Assert.Contains("platform=google-ads", redirect.Url);
        Assert.Contains("errorCode=invalid_state", redirect.Url);
    }

    // ─── 5. Connection Status ─────────────────────────────────────────────────────

    [Fact]
    public async Task GetStatus_WhenConnected_ReturnsGenericPlatformConnectionStatusDto()
    {
        var connectionMock = new Mock<IPlatformConnectionService>();
        var now = DateTimeOffset.UtcNow;

        connectionMock
            .Setup(s => s.GetConnectionAsync(PlatformType.GoogleAds, "user-123", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new OAuthConnection { Id = 10, UserId = "user-123", PlatformType = PlatformType.GoogleAds, CreatedAt = now, UpdatedAt = now });

        connectionMock
            .Setup(s => s.GetLinkedPlatformsAsync(PlatformType.GoogleAds, "user-123", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<Platform>
            {
                new()
                {
                    Id = 42,
                    ClientId = 7,
                    Client = new Client { Id = 7, CompanyName = "Acme Corp", ExternalId = "123-456-7890" },
                    PlatformType = PlatformType.GoogleAds,
                    ExternalAccountId = "1234567890",
                    AccountName = "Acme Google Ads",
                    ManagerAccountId = "9998887777",
                    Currency = Currency.USD,
                    Status = PlatformStatus.Connected,
                    OAuthConnectionId = 10
                }
            });

        connectionMock
            .Setup(s => s.FormatAccountId(PlatformType.GoogleAds, "1234567890"))
            .Returns("123-456-7890");

        var controller = CreateController(connectionMock);

        var result = await controller.GetStatus("google-ads");

        var ok = Assert.IsType<OkObjectResult>(result);
        var dto = Assert.IsType<PlatformConnectionStatusDto>(ok.Value);
        Assert.True(dto.Connected);
        Assert.Equal("GoogleAds", dto.PlatformType);
        var linked = Assert.Single(dto.LinkedAccounts);
        Assert.Equal(42, linked.PlatformId);
        Assert.Equal("1234567890", linked.ExternalAccountId);
        Assert.Equal("123-456-7890", linked.FormattedAccountId);
        Assert.Equal("9998887777", linked.ManagerAccountId);
        Assert.Equal(10, linked.OAuthConnectionId);
    }

    // ─── 6. Account Discovery ─────────────────────────────────────────────────────

    [Fact]
    public async Task GetAccessibleAccounts_Success_ReturnsCanonicalDiscoveredAccounts()
    {
        var connectionMock = new Mock<IPlatformConnectionService>();
        connectionMock
            .Setup(s => s.DiscoverAccessibleAccountsAsync(PlatformType.GoogleAds, "user-123", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PlatformAccountDiscoveryResult
            {
                Success = true,
                Connected = true,
                Accounts = new[]
                {
                    new CanonicalDiscoveredAccount
                    {
                        ExternalAccountId = "1234567890",
                        FormattedAccountId = "123-456-7890",
                        AccountName = "Acme Advertiser",
                        IsManager = false,
                        CurrencyCode = "USD"
                    }
                }
            });

        var controller = CreateController(connectionMock);

        var result = await controller.GetAccessibleAccounts("google-ads");

        var ok = Assert.IsType<OkObjectResult>(result);
        var discovery = Assert.IsType<PlatformAccountDiscoveryResult>(ok.Value);
        Assert.True(discovery.Success);
        var account = Assert.Single(discovery.Accounts);
        Assert.Equal("1234567890", account.ExternalAccountId);
        Assert.True(account.CanSelect);
    }

    [Fact]
    public async Task GetAccessibleAccounts_NotConnected_Returns404()
    {
        var connectionMock = new Mock<IPlatformConnectionService>();
        connectionMock
            .Setup(s => s.DiscoverAccessibleAccountsAsync(PlatformType.GoogleAds, "user-123", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PlatformAccountDiscoveryResult
            {
                Success = false,
                Connected = false,
                ErrorCode = OAuthErrorCodes.NotConnected,
                Message = "Not connected."
            });

        var controller = CreateController(connectionMock);

        var result = await controller.GetAccessibleAccounts("google-ads");

        Assert.IsType<NotFoundObjectResult>(result);
    }

    // ─── 7. Account Selection ─────────────────────────────────────────────────────

    [Fact]
    public async Task SelectAccount_Success_ReturnsGenericSelectPlatformAccountResultDto()
    {
        var connectionMock = new Mock<IPlatformConnectionService>();
        connectionMock
            .Setup(s => s.SelectAndAssociateAccountAsync(PlatformType.GoogleAds, "user-123", 7, "1234567890", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PlatformAccountSelectionResult
            {
                Success = true,
                PlatformId = 42,
                ClientId = 7,
                ClientName = "Acme Corp",
                ExternalAccountId = "1234567890",
                FormattedAccountId = "123-456-7890",
                AccountName = "Acme Advertiser",
                Currency = "USD",
                Status = PlatformStatus.Connected.ToString(),
                OAuthConnectionId = 10
            });

        var controller = CreateController(connectionMock);

        var result = await controller.SelectAccount("google-ads", new SelectPlatformAccountRequestDto
        {
            ClientId = 7,
            AccountId = "1234567890"
        });

        var ok = Assert.IsType<OkObjectResult>(result);
        var dto = Assert.IsType<SelectPlatformAccountResultDto>(ok.Value);
        Assert.True(dto.Success);
        Assert.NotNull(dto.Association);
        Assert.Equal(42, dto.Association!.PlatformId);
        Assert.Equal("1234567890", dto.Association.ExternalAccountId);
        Assert.Equal("GoogleAds", dto.Association.PlatformType);
    }

    [Theory]
    [InlineData(OAuthErrorCodes.ClientNotFound, StatusCodes.Status404NotFound)]
    [InlineData(OAuthErrorCodes.NotConnected, StatusCodes.Status404NotFound)]
    [InlineData(OAuthErrorCodes.UnauthorizedClient, StatusCodes.Status403Forbidden)]
    [InlineData(OAuthErrorCodes.UnauthorizedAccount, StatusCodes.Status403Forbidden)]
    [InlineData(OAuthErrorCodes.AccountAlreadyLinked, StatusCodes.Status409Conflict)]
    [InlineData(OAuthErrorCodes.AccountAssociationImmutable, StatusCodes.Status409Conflict)]
    [InlineData(OAuthErrorCodes.InvalidAccountId, StatusCodes.Status400BadRequest)]
    public async Task SelectAccount_ErrorCodes_MapToExpectedHttpStatus(string errorCode, int expectedStatus)
    {
        var connectionMock = new Mock<IPlatformConnectionService>();
        connectionMock
            .Setup(s => s.SelectAndAssociateAccountAsync(PlatformType.GoogleAds, "user-123", 7, "123", It.IsAny<CancellationToken>()))
            .ReturnsAsync(PlatformAccountSelectionResult.Fail(7, errorCode, "Failed"));

        var controller = CreateController(connectionMock);

        var result = await controller.SelectAccount("google-ads", new SelectPlatformAccountRequestDto
        {
            ClientId = 7,
            AccountId = "123"
        });

        var objectResult = Assert.IsAssignableFrom<ObjectResult>(result);
        Assert.Equal(expectedStatus, objectResult.StatusCode);
    }

    // ─── 8. Synchronization & Refresh ─────────────────────────────────────────────

    [Fact]
    public async Task SynchronizePlatform_WhenSyncServiceMissing_Returns503()
    {
        var connectionMock = new Mock<IPlatformConnectionService>();
        var controller = CreateController(connectionMock, syncMock: null);

        var result = await controller.SynchronizePlatform("google-ads", 7, 42);

        var objectResult = Assert.IsType<ObjectResult>(result);
        Assert.Equal(StatusCodes.Status503ServiceUnavailable, objectResult.StatusCode);
    }

    [Theory]
    [InlineData(OAuthErrorCodes.PlatformNotFound, StatusCodes.Status404NotFound)]
    [InlineData(OAuthErrorCodes.UnauthorizedClient, StatusCodes.Status403Forbidden)]
    [InlineData(OAuthErrorCodes.SyncAlreadyInProgress, StatusCodes.Status409Conflict)]
    [InlineData(OAuthErrorCodes.SyncFailed, StatusCodes.Status400BadRequest)]
    public async Task SynchronizePlatform_ErrorCodes_MapToExpectedHttpStatus(string errorCode, int expectedStatus)
    {
        var connectionMock = new Mock<IPlatformConnectionService>();
        var syncMock = new Mock<IPlatformSyncService>();
        syncMock
            .Setup(s => s.SynchronizePlatformAsync(7, 42, PlatformType.GoogleAds, It.IsAny<CancellationToken>()))
            .ReturnsAsync(PlatformSyncResultDto.Fail(42, 7, PlatformType.GoogleAds, errorCode, "Error"));

        var controller = CreateController(connectionMock, syncMock);

        var result = await controller.SynchronizePlatform("google-ads", 7, 42);

        var objectResult = Assert.IsAssignableFrom<ObjectResult>(result);
        Assert.Equal(expectedStatus, objectResult.StatusCode);
    }

    [Fact]
    public async Task RefreshPlatform_WithoutClientId_DelegatesWithZeroClientId()
    {
        var connectionMock = new Mock<IPlatformConnectionService>();
        var syncMock = new Mock<IPlatformSyncService>();
        syncMock
            .Setup(s => s.SynchronizePlatformAsync(0, 42, PlatformType.MetaAds, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PlatformSyncResultDto
            {
                Success = true,
                PlatformId = 42,
                ClientId = 7,
                PlatformType = PlatformType.MetaAds.ToString(),
                Message = "Synced."
            });

        var controller = CreateController(connectionMock, syncMock);

        var result = await controller.RefreshPlatform("meta-ads", 42);

        var ok = Assert.IsType<OkObjectResult>(result);
        var dto = Assert.IsType<PlatformSyncResultDto>(ok.Value);
        Assert.True(dto.Success);
        Assert.Equal("MetaAds", dto.PlatformType);
    }

    // ─── 9 & 10. Client Disconnection & Full Platform Disconnection ───────────────

    [Fact]
    public async Task DisconnectClientAccount_Success_ReturnsPlatformClientDisconnectResult()
    {
        var connectionMock = new Mock<IPlatformConnectionService>();
        connectionMock
            .Setup(s => s.DisconnectClientAccountAsync(PlatformType.GoogleAds, "user-123", 7, It.IsAny<CancellationToken>()))
            .ReturnsAsync(PlatformClientDisconnectResult.Ok(7, "Disconnected."));

        var controller = CreateController(connectionMock);

        var result = await controller.DisconnectClientAccount("google-ads", 7);

        var ok = Assert.IsType<OkObjectResult>(result);
        var dto = Assert.IsType<PlatformClientDisconnectResult>(ok.Value);
        Assert.True(dto.Success);
        Assert.Equal(7, dto.ClientId);
    }

    [Fact]
    public async Task Disconnect_WhenActiveConnectionExists_Returns200()
    {
        var connectionMock = new Mock<IPlatformConnectionService>();
        connectionMock
            .Setup(s => s.DisconnectAsync(PlatformType.GoogleAds, "user-123", It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);

        var controller = CreateController(connectionMock);

        var result = await controller.Disconnect("google-ads");

        Assert.IsType<OkObjectResult>(result);
    }

    [Fact]
    public async Task Disconnect_WhenNoActiveConnection_Returns404()
    {
        var connectionMock = new Mock<IPlatformConnectionService>();
        connectionMock
            .Setup(s => s.DisconnectAsync(PlatformType.GoogleAds, "user-123", It.IsAny<CancellationToken>()))
            .ReturnsAsync(false);

        var controller = CreateController(connectionMock);

        var result = await controller.Disconnect("google-ads");

        Assert.IsType<NotFoundObjectResult>(result);
    }
}
