using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;

namespace SpheneShared.Models;

/// <summary>One (post, viewer) row per opener - the dedup record behind <see cref="UserProfileBlogPost.ViewCount"/>.</summary>
public class UserProfileBlogPostView
{
    [Required]
    [ForeignKey(nameof(Post))]
    public long PostId { get; set; }
    public UserProfileBlogPost Post { get; set; }

    [Required]
    [MaxLength(64)]
    public string ViewerUID { get; set; }

    public DateTime ViewedAt { get; set; }
}
