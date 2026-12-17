using Dashboard.Application.DTOs;
using Dashboard.Application.Helpers;
using Dashboard.Application.Interfaces.Services;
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
    private readonly IPlatformSyncService? _syncService;

    public GoogleAdsController(
        IPlatformConnectionService connectionService,
        IPlatformSyncService? syncService = null)
    {
        _connectionService = connectionService;
        _syncService = syncService;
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

        var connection = await _connectionService.GetConnectionAsync(PlatformType.GoogleAds, userId, cancellationToken);
        if (connection is null)
        {
            return Ok(new GoogleAdsConnectionStatusDto { Connected = false });
        }

        var linkedPlatforms = await _connectionService.GetLinkedPlatformsAsync(PlatformType.GoogleAds, userId, cancellationToken);
        var linkedDtos = linkedPlatforms
            .Select(p =>
            {
                var formattedCustomerId = _connectionService.FormatAccountId(PlatformType.GoogleAds, p.ExternalAccountId!);
                return new GoogleAdsAccountAssociationDto
                {
                    PlatformId = p.Id,
                    ClientId = p.ClientId,
                    ClientName = p.Client?.CompanyName ?? $"Client #{p.ClientId}",
                    ExternalId = p.Client?.ExternalId ?? formattedCustomerId,
                    CustomerId = p.ExternalAccountId!,
                    FormattedCustomerId = formattedCustomerId,
                    AccountName = !string.IsNullOrWhiteSpace(p.AccountName)
                        ? p.AccountName!
                        : $"Google Ads Account ({formattedCustomerId})",
                    LoginCustomerId = p.ManagerAccountId,
                    Currency = p.Currency.ToString(),
                    TimeZone = p.TimeZone,
                    Status = p.Status.ToString(),
                    GoogleAdsConnectionId = p.OAuthConnectionId ?? connection.Id,
                    LastSyncedAt = p.LastSyncedAt,
                    LastBackfillAt = p.LastBackfillAt
                };
            })
            .ToList();

        return Ok(new GoogleAdsConnectionStatusDto
        {
            Connected = true,
            ConnectedAt = connection.CreatedAt,
            UpdatedAt = connection.UpdatedAt,
            LinkedAccounts = linkedDtos
        });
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

        var discovery = await _connectionService.DiscoverAccessibleAccountsAsync(PlatformType.GoogleAds, userId, cancellationToken);
        if (!discovery.Success)
        {
            var errorPayload = new
            {
                message = discovery.Message ?? GoogleOAuthErrorCodes.GetUserMessage(
                    discovery.ErrorCode,
                    "Couldn't retrieve your Google Ads accounts. Please try again."),
                errorCode = discovery.ErrorCode ?? GoogleOAuthErrorCodes.DiscoveryFailed,
                connected = discovery.Connected
            };

            return discovery.ErrorCode == GoogleOAuthErrorCodes.NotConnected
                ? NotFound(errorPayload)
                : BadRequest(errorPayload);
        }

        var result = new GoogleAdsDiscoveryResultDto
        {
            Success = true,
            Connected = discovery.Connected,
            Accounts = discovery.Accounts.Select(a => new GoogleAdsCustomerAccountDto
            {
                CustomerId = a.ExternalAccountId,
                FormattedCustomerId = a.FormattedAccountId,
                DescriptiveName = a.AccountName,
                IsManager = a.IsManager,
                CurrencyCode = a.CurrencyCode,
                ManagerCustomerId = a.ManagerAccountId,
                Level = a.Level,
                AssociatedClientId = a.AssociatedClientId,
                AssociatedClientName = a.AssociatedClientName
            }).ToList()
        };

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

        var selection = await _connectionService.SelectAndAssociateAccountAsync(
            PlatformType.GoogleAds,
            userId,
            request.ClientId,
            request.CustomerId,
            cancellationToken);

        if (!selection.Success || !selection.PlatformId.HasValue)
        {
            return selection.ErrorCode switch
            {
                GoogleOAuthErrorCodes.ClientNotFound or GoogleOAuthErrorCodes.NotConnected =>
                    NotFound(new { message = selection.Message, errorCode = selection.ErrorCode }),

                GoogleOAuthErrorCodes.UnauthorizedClient or GoogleOAuthErrorCodes.UnauthorizedCustomerAccount =>
                    StatusCode(StatusCodes.Status403Forbidden, new { message = selection.Message, errorCode = selection.ErrorCode }),

                GoogleOAuthErrorCodes.CustomerAlreadyLinked or GoogleOAuthErrorCodes.AccountAssociationImmutable =>
                    Conflict(new { message = selection.Message, errorCode = selection.ErrorCode }),

                _ => BadRequest(new { message = selection.Message, errorCode = selection.ErrorCode })
            };
        }

        var associationDto = new GoogleAdsAccountAssociationDto
        {
            PlatformId = selection.PlatformId.Value,
            ClientId = selection.ClientId,
            ClientName = selection.ClientName ?? $"Client #{selection.ClientId}",
            ExternalId = selection.ExternalId,
            CustomerId = selection.ExternalAccountId!,
            FormattedCustomerId = selection.FormattedAccountId!,
            AccountName = selection.AccountName!,
            LoginCustomerId = selection.ManagerAccountId,
            Currency = selection.Currency ?? string.Empty,
            TimeZone = selection.TimeZone,
            Status = selection.Status ?? PlatformStatus.Connected.ToString(),
            GoogleAdsConnectionId = selection.OAuthConnectionId ?? 0,
            LastSyncedAt = selection.LastSyncedAt,
            LastBackfillAt = selection.LastBackfillAt
        };

        return Ok(SelectGoogleAdsAccountResultDto.Ok(associationDto));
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
        if (_syncService is null)
        {
            return StatusCode(StatusCodes.Status503ServiceUnavailable, new { message = "Google Ads synchronization service is not available." });
        }

        var result = await _syncService.SynchronizePlatformAsync(clientId, platformId, PlatformType.GoogleAds, cancellationToken);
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
        if (_syncService is null)
        {
            return StatusCode(StatusCodes.Status503ServiceUnavailable, new { message = "Google Ads synchronization service is not available." });
        }

        var result = await _syncService.SynchronizePlatformAsync(0, platformId, PlatformType.GoogleAds, cancellationToken);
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

        var disconnect = await _connectionService.DisconnectClientAccountAsync(
            PlatformType.GoogleAds,
            userId,
            clientId,
            cancellationToken);

        if (!disconnect.Success)
        {
            return disconnect.ErrorCode switch
            {
                GoogleOAuthErrorCodes.ClientNotFound =>
                    NotFound(new { message = disconnect.Message, errorCode = disconnect.ErrorCode }),

                GoogleOAuthErrorCodes.UnauthorizedClient =>
                    StatusCode(StatusCodes.Status403Forbidden, new { message = disconnect.Message, errorCode = disconnect.ErrorCode }),

                _ => BadRequest(new { message = disconnect.Message, errorCode = disconnect.ErrorCode })
            };
        }

        var message = (disconnect.Message ?? $"Google Ads account disconnected from client #{clientId}.")
            .Replace("GoogleAds ", "Google Ads ", StringComparison.Ordinal);

        return Ok(DisconnectGoogleAdsClientResultDto.Ok(disconnect.ClientId, message));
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
