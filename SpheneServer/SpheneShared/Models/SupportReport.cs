#nullable enable

using Sphene.API.Dto.Support;
using System.ComponentModel.DataAnnotations;

namespace SpheneShared.Models;

/// <summary>
/// One opaque, client-side privacy-redacted diagnostic package. ReporterUID is
/// retained only for abuse control/rate limiting and moderator accountability;
/// it is never exposed in the report DTOs returned to staff clients.
/// </summary>
public class SupportReport
{
    [Key]
    public long Id { get; set; }

    [MaxLength(24)]
    public string ReferenceCode { get; set; } = string.Empty;

    [MaxLength(10)]
    public string ReporterUID { get; set; } = string.Empty;
    public User Reporter { get; set; } = null!;

    public DateTime CreatedAtUtc { get; set; } = DateTime.UtcNow;
    public DateTime ClientGeneratedAtUtc { get; set; }

    [MaxLength(32)]
    public string ClientVersion { get; set; } = string.Empty;

    public int FormatVersion { get; set; }

    [MaxLength(16)]
    public string Compression { get; set; } = "gzip";

    public byte[] CompressedPayload { get; set; } = [];
    public int CompressedSizeBytes { get; set; }
    public int UncompressedSizeBytes { get; set; }

    [MaxLength(64)]
    public string PayloadHashSha256 { get; set; } = string.Empty;

    [MaxLength(1000)]
    public string? UserNote { get; set; }

    public SupportReportStatus Status { get; set; } = SupportReportStatus.New;

    [MaxLength(10)]
    public string? ReviewedByUID { get; set; }
    public DateTime? ReviewedAtUtc { get; set; }
}
