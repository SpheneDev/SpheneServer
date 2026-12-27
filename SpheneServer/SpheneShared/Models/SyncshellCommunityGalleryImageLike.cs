using System.ComponentModel.DataAnnotations;

namespace SpheneShared.Models;

/// <summary>One member's like on a gallery image, keyed (ImageId, UserUID) so a member likes once; GroupGID rides for per-shell cleanup.</summary>
public class SyncshellCommunityGalleryImageLike
{
    public long ImageId { get; set; }
    public SyncshellCommunityGalleryImage Image { get; set; } = null!;

    [MaxLength(64)]
    public string UserUID { get; set; } = string.Empty;

    [MaxLength(40)]
    public string GroupGID { get; set; } = string.Empty;
    public Group Group { get; set; } = null!;

    public DateTime CreatedAt { get; set; }
}
