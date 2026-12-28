using System;
using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;

namespace SpheneShared.Models;

/// <summary>One entry in a report's two-way conversation between reporter and
/// staff. Bound to exactly one parent - either a community_reports row or a
/// support_reports row - via the nullable FK pair.</summary>
public class ReportMessage
{
    [Key]
    public long Id { get; set; }

    public long? CommunityReportId { get; set; }
    public CommunityReport? CommunityReport { get; set; }

    public long? SupportReportId { get; set; }
    public SupportReport? SupportReport { get; set; }

    [Required]
    [MaxLength(64)]
    public string AuthorUid { get; set; } = string.Empty;
    public User Author { get; set; } = null!;

    /// <summary>True when the author acted as staff - drives the thread's
    /// side-by-side rendering and the unread-for-reporter flag.</summary>
    public bool IsStaff { get; set; }

    [Required]
    [MaxLength(2000)]
    public string Body { get; set; } = string.Empty;

    public DateTime CreatedAtUtc { get; set; }
}
