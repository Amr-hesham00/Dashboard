using Dashboard.Application.DTOs;
using Dashboard.Domain.Entities;
using Dashboard.Domain.Enums;

namespace Dashboard.Application.Interfaces.Services;

/// <summary>
/// Centralizes platform-independent OAuth connection, credential retrieval,
/// client-account association, and disconnection workflows across ad platforms.
/// </summary>
public interface IPlatformConnectionService
{
    Task<PlatformOAuthStartResult> StartAuthorizationAsync(
        PlatformType platformType,
        string userId,
        CancellationToken cancellationToken = default);

    Task<OAuthCallbackResult> HandleCallbackAsync(
        PlatformType platformType,
        OAuthCallbackRequest request,
        CancellationToken cancellationToken = default);

    Task<PlatformOAuthCredentialsResult> GetValidCredentialsAsync(
        PlatformType platformType,
        string userId,
        CancellationToken cancellationToken = default);

    Task<bool> DisconnectAsync(
        PlatformType platformType,
        string userId,
        CancellationToken cancellationToken = default);

    Task<OAuthConnection?> GetConnectionAsync(
        PlatformType platformType,
        string userId,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<Platform>> GetLinkedPlatformsAsync(
        PlatformType platformType,
        string userId,
        CancellationToken cancellationToken = default);

    Task<PlatformAccountAssociationResult> AssociateAccountWithClientAsync(
        PlatformAccountAssociationRequest request,
        CancellationToken cancellationToken = default);

    Task<PlatformClientDisconnectResult> DisconnectClientAccountAsync(
        PlatformType platformType,
        string userId,
        int clientId,
        CancellationToken cancellationToken = default);

    Task<PlatformAccountDiscoveryResult> DiscoverAccessibleAccountsAsync(
        PlatformType platformType,
        string userId,
        CancellationToken cancellationToken = default);

    Task<PlatformAccountSelectionResult> SelectAndAssociateAccountAsync(
        PlatformType platformType,
        string userId,
        int clientId,
        string rawAccountId,
        CancellationToken cancellationToken = default);

    string FormatAccountId(PlatformType platformType, string accountId);
}
