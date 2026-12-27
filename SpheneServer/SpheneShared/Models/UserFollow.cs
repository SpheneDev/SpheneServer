using Microsoft.EntityFrameworkCore;
using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;

namespace SpheneShared.Models;

/// <summary>
/// A unilateral public-profile follow edge - feeds "Following" and marks followed state only;
/// grants no pair/chat/sync rights. Visibility re-checked on every read.
/// </summary>
[Table("user_follows")]
[Index(nameof(TargetUID))]
public class UserFollow
{
    [Required]
    [MaxLength(20)]
    public string FollowerUID { get; set; } = string.Empty;
    [ForeignKey(nameof(FollowerUID))]
    public User Follower { get; set; } = null!;

    [Required]
    [MaxLength(20)]
    public string TargetUID { get; set; } = string.Empty;
    [ForeignKey(nameof(TargetUID))]
    public User Target { get; set; } = null!;

    public DateTime FollowedAtUtc { get; set; }
}
