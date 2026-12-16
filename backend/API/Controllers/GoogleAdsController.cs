using Dashboard.Application.DTOs;
using Dashboard.Application.Interfaces.Services;
using Dashboard.Application.Services;
using Dashboard.Domain.Enums;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using System.Security.Claims;

namespace Dashboard.API.Controllers;

[Route("api/google-ads")]
[ApiController]
[Authorize]
public class GoogleAdsController : ControllerBase
{
    private readonly IPlatformConnectionService _connectionService;
    private readonly IGoogleAdsService? _googleAdsService;

    public GoogleAdsController(
        IPlatformConnectionService connectionService,
        IGoogleAdsService? googleAdsService = null)
    {
        _connectionService = connectionService;
        _googleAdsService = googleAdsService;
    }

    /// <summary>
    /// Step A: Initiate Google OAuth authorization for the authenticated Media Buyer.
    /// Resolves the user identity strictly from the authenticated principal.
    /// Returns the Google authorization URL and sets an HTTP-only state cookie.
    /// </summary>
    [HttpPost("connect")]
    public async Task<IActionResult> Connect()
    {
        var userId = User.FindFirstValue(ClaimTypes.NameIdentifier);
        if (string.IsNullOrEmpty(userId))
        {
            return Unauthorized(new { message = "User identity not found in token." });
        }

        var result = await _connectionService.StartAuthorizationAsync(PlatformType.GoogleAds, userId);
        if (result.AlreadyConnected)
        {
            return Conflict(new
            {
                message = GoogleOAuthErrorCodes.GetUserMessage(GoogleOAuthErrorCodes.AlreadyConnected),
                errorCode = GoogleOAuthErrorCodes.AlreadyConnected,
                alreadyConnected = true
            });
        }

        Response.Cookies.Append("g_oauth_state", result.State!, new CookieOptions
        {
            HttpOnly = true,
            Secure = Request.IsHttps,
            SameSite = Request.IsHttps ? SameSiteMode.None : SameSiteMode.Lax,
            Expires = DateTimeOffset.UtcNow.Add(OAuthStateStore.Lifetime)
        });

        return Ok(new { authorizationUrl = result.AuthorizationUrl });
    }

    /// <summary>
    /// Step C: OAuth callback endpoint matching the registered redirect URI.
    /// Handles successful authorization and Google error responses, validates state,
    /// exchanges the authorization code on the backend, and securely persists tokens.
    /// </summary>
    [AllowAnonymous]
    [HttpGet("callback")]
    public async Task<IActionResult> Callback(
        [FromQuery] string? code,
        [FromQuery] string? state,
        [FromQuery] string? error,
        CancellationToken cancellationToken)
    {
        var browserState = Request.Cookies["g_oauth_state"];

        var request = new OAuthCallbackRequest(code, state, error, browserState);
        var result = await _connectionService.HandleCallbackAsync(PlatformType.GoogleAds, request, cancellationToken);

        // Delete the single-use state cookie
        Response.Cookies.Delete("g_oauth_state", new CookieOptions
        {
            HttpOnly = true,
            Secure = Request.IsHttps,
            SameSite = Request.IsHttps ? SameSiteMode.None : SameSiteMode.Lax
        });

        const string clientsRedirectUrl = "http://localhost:3000/clients";

        if (result.Success)
        {
            var successMsg = Uri.EscapeDataString("Google Ads authorized and connected successfully!");
            return Redirect($"{clientsRedirectUrl}?googleAuth=success&message={successMsg}");
        }

        var errorMsg = Uri.EscapeDataString(GetErrorMessage(result.ErrorCode));
        var safeCode = Uri.EscapeDataString(result.ErrorCode ?? GoogleOAuthErrorCodes.AuthorizationFailed);
        return Redirect($"{clientsRedirectUrl}?googleAuth=error&errorCode={safeCode}&message={errorMsg}");
    }


    //------------------------------------------------------------------ 
    /// <summary>
    /// Returns the authenticated user's Google Ads OAuth connection status and linked client accounts.
    /// </summary>
    [HttpGet("status")]
    public async Task<IActionResult> GetStatus(CancellationToken cancellationToken = default)
    {
        var userId = User.FindFirstValue(ClaimTypes.NameIdentifier);
        if (string.IsNullOrEmpty(userId))
        {
            return Unauthorized(new { message = "User identity not found in token." });
        }

        if (_googleAdsService is null)
        {
            return StatusCode(StatusCodes.Status503ServiceUnavailable, new { message = "Google Ads service is not available." });
        }

        var status = await _googleAdsService.GetConnectionStatusAsync(userId, cancellationToken);
        return Ok(status);
    }

    //------------------------------------------------------------------ 

    /// <summary>
    /// Discovers all Google Ads accounts accessible to the authenticated user's stored Google OAuth connection.
    /// </summary>
    [HttpGet("accounts")]
    public async Task<IActionResult> GetAccessibleAccounts(CancellationToken cancellationToken = default)
    {
        var userId = User.FindFirstValue(ClaimTypes.NameIdentifier);
        if (string.IsNullOrEmpty(userId))
        {
            return Unauthorized(new { message = "User identity not found in token." });
        }

        if (_googleAdsService is null)
        {
            return StatusCode(StatusCodes.Status503ServiceUnavailable, new { message = "Google Ads service is not available." });
        }

        var result = await _googleAdsService.DiscoverAccessibleAccountsAsync(userId, cancellationToken);
        if (!result.Success)
        {
            var errorPayload = new
            {
                message = result.Message ?? GoogleOAuthErrorCodes.GetUserMessage(
                    result.ErrorCode,
                    "Couldn't retrieve your Google Ads accounts. Please try again."),
                errorCode = result.ErrorCode ?? GoogleOAuthErrorCodes.DiscoveryFailed,
                connected = result.Connected
            };

            return result.ErrorCode == GoogleOAuthErrorCodes.NotConnected
                ? NotFound(errorPayload)
                : BadRequest(errorPayload);
        }

        return Ok(result);
    }

    //------------------------------------------------------------------ 

    /// <summary>
    /// Associates a selected Google Ads Advertiser account with an existing Dashboard Client.
    /// Validates both Client ownership and Google Ads account accessibility on the backend,
    /// and prevents selecting a Manager (MCC) account as an advertising client.
    /// </summary>
    [HttpPost("accounts/select")]
    public async Task<IActionResult> SelectAccount(
        [FromBody] SelectGoogleAdsAccountRequestDto request,
        CancellationToken cancellationToken = default)
    {
        var userId = User.FindFirstValue(ClaimTypes.NameIdentifier);
        if (string.IsNullOrEmpty(userId))
        {
            return Unauthorized(new { message = "User identity not found in token." });
        }

        if (!ModelState.IsValid)
        {
            return BadRequest(ModelState);
        }

        if (_googleAdsService is null)
        {
            return StatusCode(StatusCodes.Status503ServiceUnavailable, new { message = "Google Ads service is not available." });
        }

        var result = await _googleAdsService.AssociateAccountWithClientAsync(
            userId,
            request,
            cancellationToken);

        if (!result.Success)
        {
            return result.ErrorCode switch
            {
                GoogleOAuthErrorCodes.ClientNotFound or GoogleOAuthErrorCodes.NotConnected =>
                    NotFound(new { message = result.Message, errorCode = result.ErrorCode }),

                GoogleOAuthErrorCodes.UnauthorizedClient or GoogleOAuthErrorCodes.UnauthorizedCustomerAccount =>
                    StatusCode(StatusCodes.Status403Forbidden, new { message = result.Message, errorCode = result.ErrorCode }),

                GoogleOAuthErrorCodes.CustomerAlreadyLinked or GoogleOAuthErrorCodes.AccountAssociationImmutable =>
                    Conflict(new { message = result.Message, errorCode = result.ErrorCode }),

                _ => BadRequest(new { message = result.Message, errorCode = result.ErrorCode })
            };
        }

        return Ok(result);
    }

    //------------------------------------------------------------------ 

    /// <summary>
    /// Synchronizes one specified Google Ads platform belonging to the specified Dashboard client.
    /// </summary>
    [HttpPost("clients/{clientId:int}/platforms/{platformId:int}/sync")]
    [HttpPost("clients/{clientId:int}/platforms/{platformId:int}/refresh")]
    public async Task<IActionResult> SynchronizePlatform(
        [FromRoute] int clientId,
        [FromRoute] int platformId,
        CancellationToken cancellationToken = default)
    {
        if (_googleAdsService is null)
        {
            return StatusCode(StatusCodes.Status503ServiceUnavailable, new { message = "Google Ads service is not available." });
        }

        var result = await _googleAdsService.SynchronizePlatformAsync(clientId, platformId, cancellationToken);
        if (!result.Success)
        {
            return result.ErrorCode switch
            {
                GoogleOAuthErrorCodes.PlatformNotFound => NotFound(result),
                GoogleOAuthErrorCodes.UnauthorizedClient => StatusCode(StatusCodes.Status403Forbidden, result),
                GoogleOAuthErrorCodes.SyncAlreadyInProgress => Conflict(result),
                _ => BadRequest(result)
            };
        }

        return Ok(result);
    }

    /// <summary>
    /// Synchronizes only the specified Google Ads Platform ID.
    /// </summary>
    [HttpPost("platforms/{platformId:int}/refresh")]
    public async Task<IActionResult> RefreshPlatform(
        [FromRoute] int platformId,
        CancellationToken cancellationToken = default)
    {
        if (_googleAdsService is null)
        {
            return StatusCode(StatusCodes.Status503ServiceUnavailable, new { message = "Google Ads service is not available." });
        }

        var result = await _googleAdsService.SynchronizePlatformAsync(platformId, cancellationToken);
        if (!result.Success)
        {
            return result.ErrorCode switch
            {
                GoogleOAuthErrorCodes.PlatformNotFound => NotFound(result),
                GoogleOAuthErrorCodes.UnauthorizedClient => StatusCode(StatusCodes.Status403Forbidden, result),
                GoogleOAuthErrorCodes.SyncAlreadyInProgress => Conflict(result),
                _ => BadRequest(result)
            };
        }

        return Ok(result);
    }

    //------------------------------------------------------------------ 

    /// <summary>
    /// Disconnects (deactivates) only the specified Dashboard Client's Google Ads account association.
    /// Does NOT revoke the user's Google OAuth tokens, does NOT delete the user's OAuthConnection,
    /// and does NOT affect any other Dashboard Client's Google Ads association.
    /// </summary>
    [HttpDelete("clients/{clientId:int}/disconnect")]
    public async Task<IActionResult> DisconnectClientAccount(
        [FromRoute] int clientId,
        CancellationToken cancellationToken = default)
    {
        var userId = User.FindFirstValue(ClaimTypes.NameIdentifier);
        if (string.IsNullOrEmpty(userId))
        {
            return Unauthorized(new { message = "User identity not found in token." });
        }

        if (_googleAdsService is null)
        {
            return StatusCode(StatusCodes.Status503ServiceUnavailable, new { message = "Google Ads service is not available." });
        }

        var result = await _googleAdsService.DisconnectClientAccountAsync(
            userId,
            clientId,
            cancellationToken);

        if (!result.Success)
        {
            return result.ErrorCode switch
            {
                GoogleOAuthErrorCodes.ClientNotFound =>
                    NotFound(new { message = result.Message, errorCode = result.ErrorCode }),

                GoogleOAuthErrorCodes.UnauthorizedClient =>
                    StatusCode(StatusCodes.Status403Forbidden, new { message = result.Message, errorCode = result.ErrorCode }),

                _ => BadRequest(new { message = result.Message, errorCode = result.ErrorCode })
            };
        }

        return Ok(result);
    }

    //------------------------------------------------------------------ 

    /// <summary>
    /// Disconnects the authenticated Dashboard user's Google Ads OAuth connection,
    /// revoking tokens with Google (best-effort) and removing stored credentials.
    /// </summary>
    [HttpDelete("disconnect")]
    public async Task<IActionResult> Disconnect(CancellationToken cancellationToken = default)
    {
        var userId = User.FindFirstValue(ClaimTypes.NameIdentifier);
        if (string.IsNullOrEmpty(userId))
        {
            return Unauthorized(new { message = "User identity not found in token." });
        }

        var disconnected = await _connectionService.DisconnectAsync(PlatformType.GoogleAds, userId, cancellationToken);
        if (!disconnected)
        {
            return NotFound(new
            {
                message = "No active Google Ads connection found for this user.",
                connected = false
            });
        }

        return Ok(new
        {
            message = "Google Ads connection disconnected successfully.",
            connected = false
        });
    }



    private static string GetErrorMessage(string? errorCode) =>
        GoogleOAuthErrorCodes.GetUserMessage(
            errorCode,
            "Failed to complete Google Ads authorization. Please try again.");
}
