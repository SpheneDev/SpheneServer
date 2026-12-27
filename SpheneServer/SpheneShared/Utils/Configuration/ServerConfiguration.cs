using System.Text;

namespace SpheneShared.Utils.Configuration;

public class ServerConfiguration : SpheneConfigurationBase
{
    [RemoteConfiguration]
    public Uri CdnFullUrl { get; set; } = null;
    /// <summary>Opt-in switch for the lazy base64→CDN media backfill worker.</summary>
    public bool CommunityMediaBackfillEnabled { get; set; } = false;

    [RemoteConfiguration]
    public Uri FileServerFallbackAddress { get; set; } = null;

    [RemoteConfiguration]
    public Version ExpectedClientVersion { get; set; } = new Version(0, 0, 0);

    [RemoteConfiguration]
    public Version MinimumClientVersion { get; set; } = new Version(0, 0, 0);

    [RemoteConfiguration]
    public int MaxExistingGroupsByUser { get; set; } = 3;

    [RemoteConfiguration]
    public int MaxGroupUserCount { get; set; } = 100;

    [RemoteConfiguration]
    public int MaxJoinedGroupsByUser { get; set; } = 6;

    [RemoteConfiguration]
    public bool PurgeUnusedAccounts { get; set; } = false;

    [RemoteConfiguration]
    public int PurgeUnusedAccountsPeriodInDays { get; set; } = 14;

    [RemoteConfiguration]
    public int MaxCharaDataByUser { get; set; } = 10;

    [RemoteConfiguration]
    public int MaxCharaDataByUserVanity { get; set; } = 50;

    [RemoteConfiguration]
    public bool EnableSupporterFeatures { get; set; } = false;

    [RemoteConfiguration]
    public string SupporterIconDirectory { get; set; } = "supporter-icons";
    /// <summary>Full-chat lockdown: plaintext UserSendChatMessage rejects every send. Leave off during rollout.</summary>
    [RemoteConfiguration]
    public bool RequireE2EEChat { get; set; } = false;

    [RemoteConfiguration]
    public int ChatE2EEMaxDevicesPerUser { get; set; } = 8;

    /// <summary>Allows bounded pre-redacted support-diagnostics uploads; disabling rejects new uploads but keeps stored reports.</summary>
    public bool SupportReportsEnabled { get; set; } = true;

    public int SupportReportMaxCompressedBytes { get; set; } = 1024 * 1024;
    public int SupportReportMaxUncompressedBytes { get; set; } = 3 * 1024 * 1024;
    public int SupportReportMaxPerUserPerDay { get; set; } = 3;
    /// <summary>Days stored support reports remain available. 0 disables automatic deletion.</summary>
    public int SupportReportRetentionDays { get; set; } = 30;

    /// <summary>Optional KLIPY API key published to permitted clients for private-chat GIF search; empty disables it.</summary>
    [RemoteConfiguration]
    public string GifApiKey { get; set; } = string.Empty;

    /// <summary>
    /// Master switch for private-chat GIF - off means no capability regardless of beta/public flags.
    /// Enable only in the authorized test environment until a production key is approved.
    /// </summary>
    [RemoteConfiguration]
    public bool GifServiceEnabled { get; set; } = false;

    /// <summary>
    /// Public-release switch for private-chat GIF - off means only gif_beta_enabled users get capability.
    /// Flip after an approved production key exists.
    /// </summary>
    [RemoteConfiguration]
    public bool GifPublicEnabled { get; set; } = false;

    /// <summary>Assumed hourly request budget for the GIF key, shown in client diagnostics as estimate only (test keys cap at 100/h).</summary>
    [RemoteConfiguration]
    public int GifTestKeyRequestLimitPerHour { get; set; } = 100;

    public bool RunPermissionCleanupOnStartup { get; set; } = true;
    public int HubExecutionConcurrencyFilter { get; set; } = 50;

    public override string ToString()
    {
        StringBuilder sb = new();
        sb.AppendLine(base.ToString());
        sb.AppendLine($"{nameof(CdnFullUrl)} => {CdnFullUrl}");
        sb.AppendLine($"{nameof(FileServerFallbackAddress)} => {FileServerFallbackAddress}");
        sb.AppendLine($"{nameof(RedisConnectionString)} => {RedisConnectionString}");
        sb.AppendLine($"{nameof(ExpectedClientVersion)} => {ExpectedClientVersion}");
        sb.AppendLine($"{nameof(MaxExistingGroupsByUser)} => {MaxExistingGroupsByUser}");
        sb.AppendLine($"{nameof(MaxJoinedGroupsByUser)} => {MaxJoinedGroupsByUser}");
        sb.AppendLine($"{nameof(MaxGroupUserCount)} => {MaxGroupUserCount}");
        sb.AppendLine($"{nameof(PurgeUnusedAccounts)} => {PurgeUnusedAccounts}");
        sb.AppendLine($"{nameof(PurgeUnusedAccountsPeriodInDays)} => {PurgeUnusedAccountsPeriodInDays}");
        sb.AppendLine($"{nameof(EnableSupporterFeatures)} => {EnableSupporterFeatures}");
        sb.AppendLine($"{nameof(SupporterIconDirectory)} => {SupporterIconDirectory}");
        sb.AppendLine($"{nameof(RunPermissionCleanupOnStartup)} => {RunPermissionCleanupOnStartup}");
        sb.AppendLine($"{nameof(HubExecutionConcurrencyFilter)} => {HubExecutionConcurrencyFilter}");
        return sb.ToString();
    }
}
