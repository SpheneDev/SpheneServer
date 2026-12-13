using Sphene.API.Data;
using System.ComponentModel.DataAnnotations;

namespace SpheneShared.Models;

public class User
{
    [Key]
    [MaxLength(10)]
    public string UID { get; set; }
    [Timestamp]
    public byte[] Timestamp { get; set; }

    public bool IsModerator { get; set; } = false;

    public bool IsAdmin { get; set; } = false;

    public bool IsSupporter { get; set; } = false;

    /// <summary>Per-user opt-in for the private-chat GIF feature while it is
    /// in closed testing. Effective access additionally requires the server
    /// GIF service to be enabled (<c>ServerConfiguration.GifServiceEnabled</c>);
    /// once <c>GifPublicEnabled</c> flips for public release this flag no
    /// longer gates access. Read at connect time into
    /// <c>ServerInfo.GifEnabled</c>.</summary>
    public bool GifBetaEnabled { get; set; } = false;

    /// <summary>Server-stamped start of the one-time 24h supporter trial -
    /// non-null means the trial has been used (whether active or expired).</summary>
    public DateTime? SupporterTrialStartUtc { get; set; }

    /// <summary>End of the paid Ko-fi supporter credit - while in the future the
    /// user is an effective supporter regardless of Discord role state. Stacked by
    /// every webhook payment; expiry is enforced by the periodic supporter sync.</summary>
    public DateTime? SupporterUntilUtc { get; set; }

    /// <summary>True when the Discord supporter role was granted through a Ko-fi
    /// donation and may therefore be removed once the credit expires. Roles granted
    /// by other sources (Patreon bot, manual assignment) are left untouched.</summary>
    public bool SupporterRoleFromKofi { get; set; } = false;

    /// <summary>The <see cref="SupporterUntilUtc"/> instant for which the expiry
    /// reminder DM was already sent - prevents repeated reminders and resets
    /// implicitly once a new payment extends the window.</summary>
    public DateTime? SupporterNoticeForUtc { get; set; }

    public DateTime LastLoggedIn { get; set; }
    [MaxLength(15)]
    public string Alias { get; set; }

    [MaxLength(Constants.DisplayNameMaxLength)]
    public string? DisplayName { get; set; }

    public DateTime? AliasChangedAt { get; set; }

    /// <summary>Bitmask of <see cref="API.Data.Enum.UserNotificationKind"/> values the user
    /// muted server-side. 0 = everything delivered (default until settings UI lands).</summary>
    public long NotificationDisabledKinds { get; set; }
}
