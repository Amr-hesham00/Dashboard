using System.Security.Claims;
using Dashboard.Application.DTOs;
using Dashboard.Application.Helpers;
using Dashboard.Application.Interfaces.Services;
using Dashboard.Domain.Enums;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Dashboard.API.Controllers;

[Route("api/integrations/{platform}")]
[ApiController]
[Authorize]
public class IntegrationsController : ControllerBase
{
    private const string ClientsRedirectUrl = "http://localhost:3000/clients";

    private readonly IPlatformConnectionService _connectionService;
    private readonly IPlatformSyncService? _syncService;

    public IntegrationsController(
        IPlatformConnectionService connectionService,
        IPlatformSyncService? syncService = null)
    {
        _connectionService = connectionService;
        _syncService = syncService;
    }

    /// <summary>
    /// Initiates OAuth authorization for the authenticated user on the requested platform.
    /// Returns the provider authorization URL and sets a platform-scoped HTTP-only state cookie.
    /// </summary>
    [HttpPost("connect")]
    public async Task<IActionResult> Connect(
        [FromRoute] string platform,
        CancellationToken cancellationToken = default)
    {
        if (!TryParsePlatform(platform, out var platformType))
        {
            return UnsupportedPlatformResult(platform);
        }

        var userId = User.FindFirstValue(ClaimTypes.NameIdentifier);
        if (string.IsNullOrEmpty(userId))
        {
            return Unauthorized(new { message = "User identity not found in token." });
        }

        PlatformOAuthStartResult result;
        try
        {
            result = await _connectionService.StartAuthorizationAsync(platformType, userId, cancellationToken);
        }
        catch (NotSupportedException)
        {
            return UnsupportedPlatformResult(platform);
        }

        if (result.AlreadyConnected)
        {
            return Conflict(new
            {
                message = OAuthErrorCodes.GetUserMessage(OAuthErrorCodes.AlreadyConnected),
                errorCode = OAuthErrorCodes.AlreadyConnected,
                alreadyConnected = true
            });
        }

        Response.Cookies.Append(GetStateCookieName(platformType), result.State!, BuildStateCookieOptions(includeExpiry: true));

        return Ok(new { authorizationUrl = result.AuthorizationUrl });
    }

    /// <summary>
    /// Handles the OAuth provider callback, validates browser-bound state,
    /// exchanges the authorization code, and redirects back to the frontend.
    /// </summary>
    [AllowAnonymous]
    [HttpGet("callback")]
    public async Task<IActionResult> Callback(
        [FromRoute] string platform,
        [FromQuery] string? code,
        [FromQuery] string? state,
        [FromQuery] string? error,
        CancellationToken cancellationToken = default)
    {
        if (!TryParsePlatform(platform, out var platformType))
        {
            return UnsupportedPlatformResult(platform);
        }

        var cookieName = GetStateCookieName(platformType);
        var browserState = Request.Cookies[cookieName];

        OAuthCallbackResult result;
        try
        {
            var request = new OAuthCallbackRequest(code, state, error, browserState);
            result = await _connectionService.HandleCallbackAsync(platformType, request, cancellationToken);
        }
        catch (NotSupportedException)
        {
            return UnsupportedPlatformResult(platform);
        }

        Response.Cookies.Delete(cookieName, BuildStateCookieOptions(includeExpiry: false));

        var platformSlug = ToPlatformSlug(platformType);
        var displayName = GetPlatformDisplayName(platformType);

        if (result.Success)
        {
            var successMsg = Uri.EscapeDataString($"{displayName} authorized and connected successfully!");
            return Redirect($"{ClientsRedirectUrl}?auth=success&platform={Uri.EscapeDataString(platformSlug)}&message={successMsg}");
        }

        var errorMsg = Uri.EscapeDataString(OAuthErrorCodes.GetUserMessage(
            result.ErrorCode,
            $"Failed to complete {displayName} authorization. Please try again."));
        var safeCode = Uri.EscapeDataString(result.ErrorCode ?? OAuthErrorCodes.AuthorizationFailed);
        return Redirect($"{ClientsRedirectUrl}?auth=error&platform={Uri.EscapeDataString(platformSlug)}&errorCode={safeCode}&message={errorMsg}");
    }

    /// <summary>
    /// Returns the authenticated user's OAuth connection status and linked client accounts for the platform.
    /// </summary>
    [HttpGet("status")]
    public async Task<IActionResult> GetStatus(
        [FromRoute] string platform,
        CancellationToken cancellationToken = default)
    {
        if (!TryParsePlatform(platform, out var platformType))
        {
            return UnsupportedPlatformResult(platform);
        }

        var userId = User.FindFirstValue(ClaimTypes.NameIdentifier);
        if (string.IsNullOrEmpty(userId))
        {
            return Unauthorized(new { message = "User identity not found in token." });
        }

        var connection = await _connectionService.GetConnectionAsync(platformType, userId, cancellationToken);
        if (connection is null)
        {
            return Ok(new PlatformConnectionStatusDto
            {
                Connected = false,
                PlatformType = platformType.ToString()
            });
        }

        var linkedPlatforms = await _connectionService.GetLinkedPlatformsAsync(platformType, userId, cancellationToken);
        var displayName = GetPlatformDisplayName(platformType);

        var linkedDtos = linkedPlatforms
            .Select(p =>
            {
                var formattedAccountId = _connectionService.FormatAccountId(platformType, p.ExternalAccountId!);
                return new PlatformAccountAssociationDto
                {
                    PlatformId = p.Id,
                    ClientId = p.ClientId,
                    ClientName = p.Client?.CompanyName ?? $"Client #{p.ClientId}",
                    PlatformType = platformType.ToString(),
                    ExternalId = p.Client?.ExternalId ?? formattedAccountId,
                    ExternalAccountId = p.ExternalAccountId!,
                    FormattedAccountId = formattedAccountId,
                    AccountName = !string.IsNullOrWhiteSpace(p.AccountName)
                        ? p.AccountName!
                        : $"{displayName} Account ({formattedAccountId})",
                    ManagerAccountId = p.ManagerAccountId,
                    Currency = p.Currency.ToString(),
                    TimeZone = p.TimeZone,
                    Status = p.Status.ToString(),
                    OAuthConnectionId = p.OAuthConnectionId ?? connection.Id,
                    LastSyncedAt = p.LastSyncedAt,
                    LastBackfillAt = p.LastBackfillAt
                };
            })
            .ToList();

        return Ok(new PlatformConnectionStatusDto
        {
            Connected = true,
            PlatformType = platformType.ToString(),
            ConnectedAt = connection.CreatedAt,
            UpdatedAt = connection.UpdatedAt,
            LinkedAccounts = linkedDtos
        });
    }

    /// <summary>
    /// Discovers advertising accounts accessible to the authenticated user's stored OAuth connection.
    /// </summary>
    [HttpGet("accounts")]
    public async Task<IActionResult> GetAccessibleAccounts(
        [FromRoute] string platform,
        CancellationToken cancellationToken = default)
    {
        if (!TryParsePlatform(platform, out var platformType))
        {
            return UnsupportedPlatformResult(platform);
        }

        var userId = User.FindFirstValue(ClaimTypes.NameIdentifier);
        if (string.IsNullOrEmpty(userId))
        {
            return Unauthorized(new { message = "User identity not found in token." });
        }

        PlatformAccountDiscoveryResult discovery;
        try
        {
            discovery = await _connectionService.DiscoverAccessibleAccountsAsync(platformType, userId, cancellationToken);
        }
        catch (NotSupportedException)
        {
            return UnsupportedPlatformResult(platform);
        }

        if (!discovery.Success)
        {
            var errorPayload = new
            {
                message = discovery.Message ?? OAuthErrorCodes.GetUserMessage(
                    discovery.ErrorCode,
                    $"Couldn't retrieve your {GetPlatformDisplayName(platformType)} accounts. Please try again."),
                errorCode = discovery.ErrorCode ?? OAuthErrorCodes.DiscoveryFailed,
                connected = discovery.Connected
            };

            return discovery.ErrorCode == OAuthErrorCodes.NotConnected
                ? NotFound(errorPayload)
                : BadRequest(errorPayload);
        }

        return Ok(discovery);
    }

    /// <summary>
    /// Associates a selected advertising account with an existing Dashboard Client.
    /// </summary>
    [HttpPost("accounts/select")]
    public async Task<IActionResult> SelectAccount(
        [FromRoute] string platform,
        [FromBody] SelectPlatformAccountRequestDto request,
        CancellationToken cancellationToken = default)
    {
        if (!TryParsePlatform(platform, out var platformType))
        {
            return UnsupportedPlatformResult(platform);
        }

        var userId = User.FindFirstValue(ClaimTypes.NameIdentifier);
        if (string.IsNullOrEmpty(userId))
        {
            return Unauthorized(new { message = "User identity not found in token." });
        }

        if (!ModelState.IsValid)
        {
            return BadRequest(ModelState);
        }

        PlatformAccountSelectionResult selection;
        try
        {
            selection = await _connectionService.SelectAndAssociateAccountAsync(
                platformType,
                userId,
                request.ClientId,
                request.AccountId,
                cancellationToken);
        }
        catch (NotSupportedException)
        {
            return UnsupportedPlatformResult(platform);
        }

        if (!selection.Success || !selection.PlatformId.HasValue)
        {
            return selection.ErrorCode switch
            {
                OAuthErrorCodes.ClientNotFound or OAuthErrorCodes.NotConnected =>
                    NotFound(new { message = selection.Message, errorCode = selection.ErrorCode }),

                OAuthErrorCodes.UnauthorizedClient or OAuthErrorCodes.UnauthorizedAccount =>
                    StatusCode(StatusCodes.Status403Forbidden, new { message = selection.Message, errorCode = selection.ErrorCode }),

                OAuthErrorCodes.AccountAlreadyLinked or OAuthErrorCodes.AccountAssociationImmutable =>
                    Conflict(new { message = selection.Message, errorCode = selection.ErrorCode }),

                _ => BadRequest(new { message = selection.Message, errorCode = selection.ErrorCode })
            };
        }

        var associationDto = new PlatformAccountAssociationDto
        {
            PlatformId = selection.PlatformId.Value,
            ClientId = selection.ClientId,
            ClientName = selection.ClientName ?? $"Client #{selection.ClientId}",
            PlatformType = platformType.ToString(),
            ExternalId = selection.ExternalId,
            ExternalAccountId = selection.ExternalAccountId!,
            FormattedAccountId = selection.FormattedAccountId!,
            AccountName = selection.AccountName!,
            ManagerAccountId = selection.ManagerAccountId,
            Currency = selection.Currency ?? string.Empty,
            TimeZone = selection.TimeZone,
            Status = selection.Status ?? PlatformStatus.Connected.ToString(),
            OAuthConnectionId = selection.OAuthConnectionId ?? 0,
            LastSyncedAt = selection.LastSyncedAt,
            LastBackfillAt = selection.LastBackfillAt
        };

        var displayName = GetPlatformDisplayName(platformType);
        return Ok(SelectPlatformAccountResultDto.Ok(
            associationDto,
            $"{displayName} account associated with client successfully."));
    }

    /// <summary>
    /// Synchronizes one specified platform belonging to the specified Dashboard Client.
    /// </summary>
    [HttpPost("clients/{clientId:int}/platforms/{platformId:int}/sync")]
    [HttpPost("clients/{clientId:int}/platforms/{platformId:int}/refresh")]
    public async Task<IActionResult> SynchronizePlatform(
        [FromRoute] string platform,
        [FromRoute] int clientId,
        [FromRoute] int platformId,
        CancellationToken cancellationToken = default)
    {
        if (!TryParsePlatform(platform, out var platformType))
        {
            return UnsupportedPlatformResult(platform);
        }

        if (_syncService is null)
        {
            return StatusCode(
                StatusCodes.Status503ServiceUnavailable,
                new { message = $"{GetPlatformDisplayName(platformType)} synchronization service is not available." });
        }

        var result = await _syncService.SynchronizePlatformAsync(clientId, platformId, platformType, cancellationToken);
        return MapSyncResult(result);
    }

    /// <summary>
    /// Synchronizes only the specified Platform ID for the given platform type.
    /// </summary>
    [HttpPost("platforms/{platformId:int}/refresh")]
    public async Task<IActionResult> RefreshPlatform(
        [FromRoute] string platform,
        [FromRoute] int platformId,
        CancellationToken cancellationToken = default)
    {
        if (!TryParsePlatform(platform, out var platformType))
        {
            return UnsupportedPlatformResult(platform);
        }

        if (_syncService is null)
        {
            return StatusCode(
                StatusCodes.Status503ServiceUnavailable,
                new { message = $"{GetPlatformDisplayName(platformType)} synchronization service is not available." });
        }

        var result = await _syncService.SynchronizePlatformAsync(0, platformId, platformType, cancellationToken);
        return MapSyncResult(result);
    }

    /// <summary>
    /// Disconnects (deactivates) only the specified Dashboard Client's platform account association.
    /// </summary>
    [HttpDelete("clients/{clientId:int}/disconnect")]
    public async Task<IActionResult> DisconnectClientAccount(
        [FromRoute] string platform,
        [FromRoute] int clientId,
        CancellationToken cancellationToken = default)
    {
        if (!TryParsePlatform(platform, out var platformType))
        {
            return UnsupportedPlatformResult(platform);
        }

        var userId = User.FindFirstValue(ClaimTypes.NameIdentifier);
        if (string.IsNullOrEmpty(userId))
        {
            return Unauthorized(new { message = "User identity not found in token." });
        }

        var disconnect = await _connectionService.DisconnectClientAccountAsync(
            platformType,
            userId,
            clientId,
            cancellationToken);

        if (!disconnect.Success)
        {
            return disconnect.ErrorCode switch
            {
                OAuthErrorCodes.ClientNotFound =>
                    NotFound(new { message = disconnect.Message, errorCode = disconnect.ErrorCode }),

                OAuthErrorCodes.UnauthorizedClient =>
                    StatusCode(StatusCodes.Status403Forbidden, new { message = disconnect.Message, errorCode = disconnect.ErrorCode }),

                _ => BadRequest(new { message = disconnect.Message, errorCode = disconnect.ErrorCode })
            };
        }

        return Ok(disconnect);
    }

    /// <summary>
    /// Disconnects the authenticated user's OAuth connection for the specified platform.
    /// </summary>
    [HttpDelete("disconnect")]
    public async Task<IActionResult> Disconnect(
        [FromRoute] string platform,
        CancellationToken cancellationToken = default)
    {
        if (!TryParsePlatform(platform, out var platformType))
        {
            return UnsupportedPlatformResult(platform);
        }

        var userId = User.FindFirstValue(ClaimTypes.NameIdentifier);
        if (string.IsNullOrEmpty(userId))
        {
            return Unauthorized(new { message = "User identity not found in token." });
        }

        bool disconnected;
        try
        {
            disconnected = await _connectionService.DisconnectAsync(platformType, userId, cancellationToken);
        }
        catch (NotSupportedException)
        {
            return UnsupportedPlatformResult(platform);
        }

        var displayName = GetPlatformDisplayName(platformType);
        if (!disconnected)
        {
            return NotFound(new
            {
                message = $"No active {displayName} connection found for this user.",
                connected = false
            });
        }

        return Ok(new
        {
            message = $"{displayName} connection disconnected successfully.",
            connected = false
        });
    }

    public static bool TryParsePlatform(string? rawPlatform, out PlatformType platformType)
    {
        platformType = default;
        if (string.IsNullOrWhiteSpace(rawPlatform))
        {
            return false;
        }

        var normalized = rawPlatform.Trim().Replace("-", string.Empty, StringComparison.Ordinal).Replace("_", string.Empty, StringComparison.Ordinal);
        if (normalized.Length == 0 || char.IsDigit(normalized[0]) || normalized[0] == '+' || normalized[0] == '-')
        {
            return false;
        }

        return Enum.TryParse(normalized, ignoreCase: true, out platformType) &&
               Enum.IsDefined(platformType);
    }

    internal static string GetStateCookieName(PlatformType platformType) => platformType switch
    {
        PlatformType.GoogleAds => "oauth_state_google_ads",
        PlatformType.MetaAds => "oauth_state_meta_ads",
        PlatformType.TikTokAds => "oauth_state_tiktok_ads",
        PlatformType.SnapchatAds => "oauth_state_snapchat_ads",
        _ => $"oauth_state_{platformType.ToString().ToLowerInvariant()}"
    };

    internal static string ToPlatformSlug(PlatformType platformType) => platformType switch
    {
        PlatformType.GoogleAds => "google-ads",
        PlatformType.MetaAds => "meta-ads",
        PlatformType.TikTokAds => "tiktok-ads",
        PlatformType.SnapchatAds => "snapchat-ads",
        _ => platformType.ToString().ToLowerInvariant()
    };

    private static string GetPlatformDisplayName(PlatformType platformType) => platformType switch
    {
        PlatformType.GoogleAds => "Google Ads",
        PlatformType.MetaAds => "Meta Ads",
        PlatformType.TikTokAds => "TikTok Ads",
        PlatformType.SnapchatAds => "Snapchat Ads",
        _ => platformType.ToString()
    };

    private IActionResult UnsupportedPlatformResult(string? platform) =>
        BadRequest(new
        {
            message = OAuthErrorCodes.GetUserMessage(
                OAuthErrorCodes.UnsupportedPlatform,
                $"Platform '{platform}' is not supported."),
            errorCode = OAuthErrorCodes.UnsupportedPlatform
        });

    private IActionResult MapSyncResult(PlatformSyncResultDto result)
    {
        if (result.Success)
        {
            return Ok(result);
        }

        return result.ErrorCode switch
        {
            OAuthErrorCodes.PlatformNotFound => NotFound(result),
            OAuthErrorCodes.UnauthorizedClient => StatusCode(StatusCodes.Status403Forbidden, result),
            OAuthErrorCodes.SyncAlreadyInProgress => Conflict(result),
            _ => BadRequest(result)
        };
    }

    private CookieOptions BuildStateCookieOptions(bool includeExpiry)
    {
        var options = new CookieOptions
        {
            HttpOnly = true,
            Secure = Request.IsHttps,
            SameSite = Request.IsHttps ? SameSiteMode.None : SameSiteMode.Lax
        };

        if (includeExpiry)
        {
            options.Expires = DateTimeOffset.UtcNow.Add(OAuthStateStore.Lifetime);
        }

        return options;
    }
}
