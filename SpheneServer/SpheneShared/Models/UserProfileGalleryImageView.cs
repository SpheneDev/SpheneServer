using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;

namespace SpheneShared.Models;

/// <summary>One (image, viewer) row per opener - the dedup record behind <see cref="UserProfileGalleryImage.ViewCount"/>.</summary>
public class UserProfileGalleryImageView
{
    [Required]
    [ForeignKey(nameof(Image))]
    public long ImageId { get; set; }
    public UserProfileGalleryImage Image { get; set; }

    [Required]
    [MaxLength(64)]
    public string ViewerUID { get; set; }

    public DateTime ViewedAt { get; set; }
}
