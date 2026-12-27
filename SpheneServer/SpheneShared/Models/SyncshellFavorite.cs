using System.ComponentModel.DataAnnotations;

namespace SpheneShared.Models;

/// <summary>A user's bookmarked shell - keeps a listed/area-bound shell reachable from "Followed" without membership; viewer-side only.</summary>
public class SyncshellFavorite
{
    [Key]
    public long Id { get; set; }

    [MaxLength(40)]
    public string GroupGID { get; set; } = string.Empty;
    public Group Group { get; set; } = null!;

    [MaxLength(40)]
    public string UserUID { get; set; } = string.Empty;

    public DateTime CreatedAtUtc { get; set; }
}
