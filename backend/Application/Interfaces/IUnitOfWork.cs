using Dashboard.Application.Interfaces.Repositories;

namespace Dashboard.Application.Interfaces;
public interface IUnitOfWork : IDisposable
{

    IAdRepo Ad { get; }
    IAdSetRepo AdSet { get; }
    IAssignmentRepo Assignment { get; }
    IAssociateProfileRepo AssociateProfile { get; }
    IAssociateTeamRepo AssociateTeam { get; }
    ICampaignRepo Campaign { get; }
    IClientRepo Client { get; }
    IPlatformRepo Platform { get; }
    IUserRepo User { get; }
    IRefreshTokenRepo RefreshToken { get; }
    IClientTargetRepo ClientTarget { get; }
    IAdDailyMetricsRepo AdDailyMetrics { get; }
    ISearchTermRepo SearchTerm { get; }
    IExchangeRateRepo ExchangeRate { get; }
    IOAuthConnectionRepo OAuthConnection { get; }
    IAssetGroupRepo AssetGroup { get; }
    IDailyAssetGroupMetricsRepo DailyAssetGroupMetrics { get; }

    Task Complete();
    Task ExecuteInTransactionAsync(Func<CancellationToken, Task> operation, CancellationToken cancellationToken = default);
}
