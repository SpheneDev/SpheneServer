using System.ComponentModel.DataAnnotations;

namespace SpheneShared.Models;

/// <summary>One (image, viewer) row per opener - the dedup record behind
/// <see cref="SyncshellCommunityGalleryImage.ViewCount"/>; GroupGID rides for per-shell cleanup like the like rows.</summary>
public class SyncshellCommunityGalleryImageView
{
    public long ImageId { get; set; }
    public SyncshellCommunityGalleryImage Image { get; set; } = null!;

    [MaxLength(64)]
    public string UserUID { get; set; } = string.Empty;

    [MaxLength(40)]
    public string GroupGID { get; set; } = string.Empty;
    public Group Group { get; set; } = null!;

    public DateTime ViewedAt { get; set; }
}
