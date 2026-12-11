using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;

namespace SpheneShared.Models;

public class UserProfileData
{
    public string Base64ProfileImage { get; set; }
    public bool FlaggedForReport { get; set; }
    public bool IsNSFW { get; set; }
    public bool ProfileDisabled { get; set; }
    public User User { get; set; }

    public string UserDescription { get; set; }

    public string StatusMessage { get; set; }

    public string ProfileTags { get; set; }

    public string Base64BannerImage { get; set; }

    public string Base64RowImage { get; set; }

    // Hash-addressed media replacements for the three base64 image slots
    // (profile avatar, banner, row image) - preferred while set.
    [MaxLength(40)]
    public string? ProfileImageMediaHash { get; set; }
    [MaxLength(40)]
    public string? BannerMediaHash { get; set; }
    [MaxLength(40)]
    public string? RowImageMediaHash { get; set; }

    public string ProfileTheme { get; set; }

    public int ProfileVisibility { get; set; }

    // Opt-in Community Hub visibility: signed-in users may find, open and
    // follow this profile. Deliberately separate from the field mask.
    public bool PublicProfileOptIn { get; set; }

    // Per-section audience mask at ProfileVisibility flag positions: bit
    // set = the section is shared with signed-in strangers (Everyone tier).
    // Sections with neither a hide nor an audience bit stay friends-only.
    // Defaults to all-ones so an opt-in keeps the historic meaning
    // "everything not hidden is public".
    public int ProfileAudience { get; set; } = 0xFF;

    public string? LinksJson { get; set; }

    [Required]
    [Key]
    [ForeignKey(nameof(User))]
    public string UserUID { get; set; }
}
