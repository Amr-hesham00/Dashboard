namespace Dashboard.Domain.Enums;
public enum PlatformStatus
{
    Connected,
    NotConnected,
    Pending
}
public enum PlatformType
{
    GoogleAds,
    MetaAds,
    TikTokAds,
    SnapchatAds,
}
public enum SyncStatus
{
    InProgress,
    Succeeded,
    PartiallySucceeded,
    Failed
}
