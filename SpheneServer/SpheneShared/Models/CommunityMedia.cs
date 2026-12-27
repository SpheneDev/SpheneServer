using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;

namespace SpheneShared.Models;

/// <summary>
/// Ownership/audit record for hash-addressed community media - tracks which upload produced which hash for dedup and GC;
/// the binary lives in the file pipeline.
/// </summary>
public class CommunityMedia
{
    /// <summary>40-char content hash - same scheme/width as FileCache.Hash.</summary>
    [Key]
    [MaxLength(40)]
    public string Hash { get; set; } = string.Empty;

    [Required]
    [MaxLength(64)]
    [ForeignKey(nameof(Uploader))]
    public string UploaderUID { get; set; } = string.Empty;
    public User Uploader { get; set; } = null!;

    [MaxLength(50)]
    public string? ContentType { get; set; }
    public long Size { get; set; }

    /// <summary>Live references counted at last sweep - GC anchor for Phase 6.</summary>
    public int RefCount { get; set; } = 1;

    public DateTime CreatedAt { get; set; }
}
