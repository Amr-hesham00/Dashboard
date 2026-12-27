using Dashboard.Application.DTOs;
using Dashboard.Domain.Enums;

namespace Dashboard.Application.Interfaces.Services;

/// <summary>
/// Provider-specific OAuth 2.0 adapter handling authorization URL generation,
/// code exchange, token refresh, token revocation, and error mapping outside
/// the Application layer.
/// </summary>
public interface IPlatformOAuthAdapter
{
    PlatformType PlatformType { get; }

    /// <summary>
    /// ASP.NET Core Data Protection purpose string used to encrypt and decrypt stored tokens.
    /// Changing this value for an existing platform invalidates previously encrypted tokens.
    /// </summary>
    string TokenProtectionPurpose { get; }

    bool UsesPkce => true;
    bool RequiresRefreshTokenOnConnect => true;
    bool SupportsRefreshToken => true;
    bool SupportsRevocation => true;
    IReadOnlyList<string> RequiredScopes => Array.Empty<string>();

    string BuildAuthorizationUrl(OAuthAuthorizationUrlRequest request);

    Task<OAuthTokenExchangeResult> ExchangeCodeAsync(
        OAuthCodeExchangeRequest request,
        CancellationToken cancellationToken = default);

    Task<OAuthTokenExchangeResult> RefreshTokenAsync(
        OAuthTokenRefreshRequest request,
        CancellationToken cancellationToken = default);

    Task RevokeTokenAsync(
        OAuthTokenRevocationRequest request,
        CancellationToken cancellationToken = default);

    string MapAuthorizationError(string? providerError);
}
