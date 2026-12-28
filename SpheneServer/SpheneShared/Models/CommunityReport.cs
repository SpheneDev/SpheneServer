using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;

namespace SpheneShared.Models;

/// <summary>One content report; community reports resolve via the shell queue, blog reports via the platform queue (User.IsModerator).</summary>
public class CommunityReport
{
    [Key]
    [DatabaseGenerated(DatabaseGeneratedOption.Identity)]
    public long Id { get; set; }

    /// <summary><see cref="Sphene.API.Data.Enum.ReportTargetKind"/> as int.</summary>
    public int TargetKind { get; set; }
    public long TargetId { get; set; }

    /// <summary>Uid-keyed target - Profile reports carry the reported user's uid,
    /// ChatMessage reports the message sender's uid.</summary>
    [MaxLength(64)]
    public string? TargetUid { get; set; }

    /// <summary>chat_messages row id for ChatMessage reports.</summary>
    public Guid? TargetMessageId { get; set; }

    /// <summary>Reporter-attached evidence capture (bounded, server-validated);
    /// the only review material for ChatMessage reports - fetched on demand,
    /// never embedded in queue rows.</summary>
    public byte[]? EvidenceImage { get; set; }

    /// <summary>MIME type of <see cref="EvidenceImage"/> (image/webp, image/png, image/jpeg).</summary>
    [MaxLength(32)]
    public string? EvidenceContentType { get; set; }

    /// <summary>Automatic screenshot of the reported region captured at click
    /// time - the visual source of truth. Fetched on demand, never in queue rows.</summary>
    public byte[]? CaptureImage { get; set; }

    /// <summary>MIME type of <see cref="CaptureImage"/>.</summary>
    [MaxLength(32)]
    public string? CaptureContentType { get; set; }

    /// <summary>Structured snapshot of the reported content as the reporter saw
    /// it (client-built JSON: comment body, post title/body, profile bio or the
    /// decrypted chat message) - the in-content source of truth.</summary>
    [MaxLength(16384)]
    public string? ContentSnapshotJson { get; set; }

    [MaxLength(40)]
    public string? GroupGID { get; set; }
    public Group? Group { get; set; }

    [MaxLength(64)]
    public string? OwnerUid { get; set; }
    public User? Owner { get; set; }

    [Required]
    [MaxLength(64)]
    public string ReporterUid { get; set; } = string.Empty;
    public User Reporter { get; set; } = null!;

    /// <summary><see cref="Sphene.API.Data.Enum.ReportReason"/> as int.</summary>
    public int Reason { get; set; }

    [MaxLength(1000)]
    public string? Details { get; set; }

    /// <summary><see cref="Sphene.API.Data.Enum.ReportState"/> as int.</summary>
    public int State { get; set; }

    [MaxLength(64)]
    public string? ResolvedByUid { get; set; }
    public DateTime? ResolvedAt { get; set; }

    [MaxLength(500)]
    public string? ResolutionNote { get; set; }

    public DateTime CreatedAt { get; set; }
}
