using System.Text;

namespace SpheneShared.Utils.Configuration;

public class ServicesConfiguration : SpheneConfigurationBase
{
    public const string DefaultDiscordChangelogUrl = "https://raw.githubusercontent.com/SpheneDev/repo/refs/heads/main/changelogs/sphene.json";
    public const string DefaultDiscordPluginMasterUrl = "https://raw.githubusercontent.com/SpheneDev/repo/refs/heads/main/plogonmaster.json";

    public string DiscordBotToken { get; set; } = string.Empty;
    public ulong? DiscordChannelForMessages { get; set; } = null;
    public ulong? DiscordChannelForCommands { get; set; } = null;
    public ulong? DiscordRoleAprilFools2024 { get; set; } = null;
    public ulong? DiscordChannelForBotLog { get; set; } = null!;
    public ulong? DiscordChannelForReleaseChangelogs { get; set; } = null;
    public ulong? DiscordChannelForTestBuildChangelogs { get; set; } = null;
    public ulong? DiscordRoleRegistered { get; set; } = null!;
    public ulong? DiscordRoleSupporter { get; set; } = null!;
    public bool KickNonRegisteredUsers { get; set; } = false;
    public string KofiWebhookToken { get; set; } = string.Empty;

    /// <summary>Supporter days granted per currency unit donated (treated 1:1 as
    /// EUR-equivalent). 15 => 2 € grants 30 days, 4 € grants 60.</summary>
    public double KofiDaysPerEuro { get; set; } = 15d;

    /// <summary>Minimum donation amount that grants supporter credit - smaller
    /// payments are logged and thanked but do not extend <c>SupporterUntilUtc</c>.</summary>
    public double KofiMinAmount { get; set; } = 1d;

    /// <summary>Extra days added on top of subscription payments so jittering
    /// billing cycles do not drop the supporter flag between renewals.</summary>
    public int KofiSubscriptionGraceDays { get; set; } = 3;

    /// <summary>Days before credit expiry at which the supporter-expiry reminder
    /// DM is sent (once per credit window).</summary>
    public int KofiSupporterReminderDays { get; set; } = 5;

    /// <summary>Upper bound for accumulated credit - very large donations cannot
    /// push <c>SupporterUntilUtc</c> past now + this many days.</summary>
    public int KofiMaxCreditDays { get; set; } = 400;

    /// <summary>Public Ko-fi page URL included in supporter reminder/thank-you
    /// DMs so users know where to top up.</summary>
    public string KofiPageUrl { get; set; } = string.Empty;
    public string DiscordChangelogUrl { get; set; } = DefaultDiscordChangelogUrl;
    public string DiscordPluginMasterUrl { get; set; } = DefaultDiscordPluginMasterUrl;
    public new Uri MainServerAddress { get; set; } = null;
    public Dictionary<ulong, string> VanityRoles { get; set; } = new Dictionary<ulong, string>();

    public override string ToString()
    {
        StringBuilder sb = new();
        sb.AppendLine(base.ToString());
        sb.AppendLine($"{nameof(DiscordBotToken)} => {(string.IsNullOrWhiteSpace(DiscordBotToken) ? "<empty>" : "<redacted>")}");
        sb.AppendLine($"{nameof(MainServerAddress)} => {MainServerAddress}");
        sb.AppendLine($"{nameof(DiscordChannelForMessages)} => {DiscordChannelForMessages}");
        sb.AppendLine($"{nameof(DiscordChannelForCommands)} => {DiscordChannelForCommands}");
        sb.AppendLine($"{nameof(DiscordRoleAprilFools2024)} => {DiscordRoleAprilFools2024}");
        sb.AppendLine($"{nameof(DiscordChannelForReleaseChangelogs)} => {DiscordChannelForReleaseChangelogs}");
        sb.AppendLine($"{nameof(DiscordChannelForTestBuildChangelogs)} => {DiscordChannelForTestBuildChangelogs}");
        sb.AppendLine($"{nameof(DiscordRoleRegistered)} => {DiscordRoleRegistered}");
        sb.AppendLine($"{nameof(DiscordRoleSupporter)} => {DiscordRoleSupporter}");
        sb.AppendLine($"{nameof(KofiWebhookToken)} => {(string.IsNullOrWhiteSpace(KofiWebhookToken) ? "<empty>" : "<redacted>")}");
        sb.AppendLine($"{nameof(KofiDaysPerEuro)} => {KofiDaysPerEuro}");
        sb.AppendLine($"{nameof(KofiMinAmount)} => {KofiMinAmount}");
        sb.AppendLine($"{nameof(KofiSubscriptionGraceDays)} => {KofiSubscriptionGraceDays}");
        sb.AppendLine($"{nameof(KofiSupporterReminderDays)} => {KofiSupporterReminderDays}");
        sb.AppendLine($"{nameof(KofiMaxCreditDays)} => {KofiMaxCreditDays}");
        sb.AppendLine($"{nameof(KofiPageUrl)} => {KofiPageUrl}");
        sb.AppendLine($"{nameof(KickNonRegisteredUsers)} => {KickNonRegisteredUsers}");
        sb.AppendLine($"{nameof(DiscordChangelogUrl)} => {DiscordChangelogUrl}");
        sb.AppendLine($"{nameof(DiscordPluginMasterUrl)} => {DiscordPluginMasterUrl}");
        foreach (var role in VanityRoles)
        {
            sb.AppendLine($"{nameof(VanityRoles)} => {role.Key} = {role.Value}");
        }
        return sb.ToString();
    }
}
