#nullable enable

using Microsoft.AspNetCore.Authorization;
using Microsoft.EntityFrameworkCore;
using Sphene.API.Data.Enum;
using Sphene.API.Dto.Group;
using Sphene.API.Dto.Support;
using SpheneServer.Services;
using SpheneServer.Utils;
using SpheneShared.Models;

namespace SpheneServer.Hubs;

/// <summary>
/// Report conversation threads + the reporter's own "My Reports" inbox.
/// One report_messages table serves both report families via the nullable FK pair;
/// a reporter reply on a closed report reopens it (Community -> Open, Support -> New).
/// </summary>
public partial class SpheneHub
{
    private const int ReportThreadBodyMaxLength = 2000;
    private const int MyReportsTakeMax = 100;
    private const int MyReportSnippetLength = 160;

    /// <summary>The reporter's unified inbox - content and support reports merged,
    /// newest first, with per-report thread stats for the unread marker.</summary>
    [Authorize(Policy = "Identified")]
    public async Task<MyReportPageDto> UserGetMyReports(int skip = 0, int take = 50)
    {
        _logger.LogCall(SpheneHubLogger.Args(skip, take));
        skip = Math.Clamp(skip, 0, 100000);
        take = Math.Clamp(take, 1, MyReportsTakeMax);

        var window = skip + take;
        var contentRows = await DbContext.CommunityReports.AsNoTracking()
            .Where(r => r.ReporterUid == UserUID)
            .OrderByDescending(r => r.CreatedAt)
            .Take(window)
            .ToListAsync().ConfigureAwait(false);
        var supportRows = await DbContext.SupportReports.AsNoTracking()
            .Where(r => r.ReporterUID == UserUID)
            .OrderByDescending(r => r.CreatedAtUtc)
            .Take(window)
            .ToListAsync().ConfigureAwait(false);
        var contentTotal = await DbContext.CommunityReports.AsNoTracking()
            .CountAsync(r => r.ReporterUid == UserUID).ConfigureAwait(false);
        var supportTotal = await DbContext.SupportReports.AsNoTracking()
            .CountAsync(r => r.ReporterUID == UserUID).ConfigureAwait(false);

        var items = new List<MyReportItemDto>(contentRows.Count + supportRows.Count);
        foreach (var r in contentRows)
        {
            items.Add(new MyReportItemDto(
                ReportThreadKind.Content, r.Id, null, (ReportTargetKind)r.TargetKind,
                ContentReportTitle((ReportTargetKind)r.TargetKind),
                TruncateSnippet(r.Details),
                r.State, r.CreatedAt, r.ResolvedAt,
                r.CaptureImage != null, r.EvidenceImage != null, r.ContentSnapshotJson != null,
                0, null, false));
        }
        foreach (var r in supportRows)
        {
            items.Add(new MyReportItemDto(
                ReportThreadKind.Support, r.Id, r.ReferenceCode, null,
                $"Support report · {r.ReferenceCode}",
                TruncateSnippet(r.UserNote),
                (int)r.Status, r.CreatedAtUtc, r.ReviewedAtUtc,
                false, false, false,
                0, null, false));
        }
        items.Sort(static (a, b) => b.CreatedAt.CompareTo(a.CreatedAt));
        var page = items.Skip(skip).Take(take).ToList();
        await ApplyThreadStatsAsync(page).ConfigureAwait(false);
        return new(page, contentTotal + supportTotal);
    }

    /// <summary>Evidence bundle for one of the reporter's own content reports -
    /// capture, manual evidence and the content snapshot. Reporter-ACL only.</summary>
    [Authorize(Policy = "Identified")]
    public async Task<ContentReportEvidenceDto?> UserGetMyReportEvidence(long reportId)
    {
        _logger.LogCall(SpheneHubLogger.Args(reportId));
        var row = await DbContext.CommunityReports.AsNoTracking()
            .Where(r => r.Id == reportId && r.ReporterUid == UserUID)
            .Select(r => new
            {
                r.CaptureImage,
                r.CaptureContentType,
                r.EvidenceImage,
                r.EvidenceContentType,
                r.ContentSnapshotJson,
            })
            .FirstOrDefaultAsync().ConfigureAwait(false);
        if (row == null) return null;
        return new(reportId,
            row.CaptureContentType,
            row.CaptureImage == null ? null : Convert.ToBase64String(row.CaptureImage),
            row.EvidenceContentType,
            row.EvidenceImage == null ? null : Convert.ToBase64String(row.EvidenceImage),
            row.ContentSnapshotJson);
    }

    /// <summary>Thread read for the owning reporter (admins use AdminGetReportThread).</summary>
    [Authorize(Policy = "Identified")]
    public async Task<List<ReportThreadMessageDto>> UserGetReportThread(
        ReportThreadKind kind, long reportId)
    {
        _logger.LogCall(SpheneHubLogger.Args(kind, reportId));
        if (!await IsReporterOfAsync(kind, reportId).ConfigureAwait(false)) return [];
        return await LoadThreadAsync(kind, reportId, anonymizeStaff: true).ConfigureAwait(false);
    }

    /// <summary>Reporter posts on their own thread. A reply on a closed report
    /// reopens it - Community -> Open, Support -> New - and pings the admin inbox.</summary>
    [Authorize(Policy = "Identified")]
    public async Task<bool> UserPostReportMessage(ReportMessagePostDto dto)
    {
        _logger.LogCall(SpheneHubLogger.Args(dto.Kind, dto.ReportId));
        var body = NormalizeThreadBody(dto.Body);
        if (body == null) return false;
        var utcNow = DateTime.UtcNow;

        switch (dto.Kind)
        {
            case ReportThreadKind.Content:
            {
                var report = await DbContext.CommunityReports
                    .FirstOrDefaultAsync(r => r.Id == dto.ReportId && r.ReporterUid == UserUID)
                    .ConfigureAwait(false);
                if (report == null) return false;
                if (report.State != (int)ReportState.Open)
                {
                    report.State = (int)ReportState.Open;
                    report.ResolvedByUid = null;
                    report.ResolvedAt = null;
                    report.ResolutionNote = null;
                    CommunityCommentService.Audit(DbContext, UserUID,
                        (int)CommunityCommentService.ModerationScope.None, "report_reopen",
                        report.TargetKind, report.TargetId, null, report.GroupGID,
                        report.OwnerUid, "reporter_reply", utcNow, report.Id);
                }
                break;
            }
            case ReportThreadKind.Support:
            {
                var report = await DbContext.SupportReports
                    .FirstOrDefaultAsync(r => r.Id == dto.ReportId && r.ReporterUID == UserUID)
                    .ConfigureAwait(false);
                if (report == null) return false;
                if (report.Status != SupportReportStatus.New)
                {
                    report.Status = SupportReportStatus.New;
                    report.ReviewedByUID = null;
                    report.ReviewedAtUtc = null;
                }
                break;
            }
            default:
                return false;
        }

        var message = new ReportMessage
        {
            CommunityReportId = dto.Kind == ReportThreadKind.Content ? dto.ReportId : null,
            SupportReportId = dto.Kind == ReportThreadKind.Support ? dto.ReportId : null,
            AuthorUid = UserUID,
            IsStaff = false,
            Body = body,
            CreatedAtUtc = utcNow,
        };
        DbContext.ReportMessages.Add(message);
        await DbContext.SaveChangesAsync().ConfigureAwait(false);
        await NotifyAdminsReportMessageAsync(ToDto(message, dto.Kind)).ConfigureAwait(false);
        return true;
    }

    /// <summary>Admin thread read across both report families.</summary>
    [Authorize(Policy = "Identified")]
    public async Task<List<ReportThreadMessageDto>> AdminGetReportThread(
        ReportThreadKind kind, long reportId)
    {
        _logger.LogCall(SpheneHubLogger.Args(kind, reportId));
        if (!await IsAdminUser().ConfigureAwait(false)) return [];
        return await LoadThreadAsync(kind, reportId).ConfigureAwait(false);
    }

    /// <summary>Staff reply - lands as a thread entry, a reporter push and a
    /// durable notification (deduped per report while unread).</summary>
    [Authorize(Policy = "Identified")]
    public async Task<bool> AdminPostReportMessage(ReportMessagePostDto dto)
    {
        _logger.LogCall(SpheneHubLogger.Args(dto.Kind, dto.ReportId));
        if (!await IsAdminUser().ConfigureAwait(false)) return false;
        var body = NormalizeThreadBody(dto.Body);
        if (body == null) return false;

        string? reporterUid = null;
        switch (dto.Kind)
        {
            case ReportThreadKind.Content:
                reporterUid = await DbContext.CommunityReports.AsNoTracking()
                    .Where(r => r.Id == dto.ReportId).Select(r => r.ReporterUid)
                    .FirstOrDefaultAsync().ConfigureAwait(false);
                break;
            case ReportThreadKind.Support:
                reporterUid = await DbContext.SupportReports.AsNoTracking()
                    .Where(r => r.Id == dto.ReportId).Select(r => r.ReporterUID)
                    .FirstOrDefaultAsync().ConfigureAwait(false);
                break;
            default:
                return false;
        }
        if (reporterUid == null) return false;

        var message = new ReportMessage
        {
            CommunityReportId = dto.Kind == ReportThreadKind.Content ? dto.ReportId : null,
            SupportReportId = dto.Kind == ReportThreadKind.Support ? dto.ReportId : null,
            AuthorUid = UserUID,
            IsStaff = true,
            Body = body,
            CreatedAtUtc = DateTime.UtcNow,
        };
        DbContext.ReportMessages.Add(message);
        await DbContext.SaveChangesAsync().ConfigureAwait(false);

        var mapped = ToDto(message, dto.Kind, anonymizeStaff: true);
        await Clients.User(reporterUid).Client_ReportMessageAdded(mapped).ConfigureAwait(false);
        await _notificationWriter.PushAsync(DbContext, reporterUid,
            UserNotificationKind.ReportThreadReply,
            "New reply on your report", body,
            contentKind: dto.Kind == ReportThreadKind.Content ? "report" : "support-report",
            contentId: dto.ReportId.ToString(),
            dedupeKey: $"reportmsg:{dto.Kind}:{dto.ReportId}").ConfigureAwait(false);
        return true;
    }

    private async Task<bool> IsReporterOfAsync(ReportThreadKind kind, long reportId)
    {
        return kind switch
        {
            ReportThreadKind.Content => await DbContext.CommunityReports.AsNoTracking()
                .AnyAsync(r => r.Id == reportId && r.ReporterUid == UserUID).ConfigureAwait(false),
            ReportThreadKind.Support => await DbContext.SupportReports.AsNoTracking()
                .AnyAsync(r => r.Id == reportId && r.ReporterUID == UserUID).ConfigureAwait(false),
            _ => false,
        };
    }

    private async Task<List<ReportThreadMessageDto>> LoadThreadAsync(
        ReportThreadKind kind, long reportId, bool anonymizeStaff = false)
    {
        var rows = await DbContext.ReportMessages.AsNoTracking()
            .Where(m => kind == ReportThreadKind.Content
                ? m.CommunityReportId == reportId
                : m.SupportReportId == reportId)
            .OrderBy(m => m.CreatedAtUtc)
            .Take(500)
            .ToListAsync().ConfigureAwait(false);
        return rows.Select(m => ToDto(m, kind, anonymizeStaff)).ToList();
    }

    /// <summary>Batch-fills the thread stats (count, last activity, staff marker)
    /// on one page of inbox items - two grouped queries instead of per-row lookups.</summary>
    private async Task ApplyThreadStatsAsync(List<MyReportItemDto> page)
    {
        var contentIds = page.Where(i => i.Kind == ReportThreadKind.Content)
            .Select(i => i.Id).ToList();
        var supportIds = page.Where(i => i.Kind == ReportThreadKind.Support)
            .Select(i => i.Id).ToList();

        var contentStats = contentIds.Count == 0 ? []
            : await DbContext.ReportMessages.AsNoTracking()
                .Where(m => m.CommunityReportId != null && contentIds.Contains(m.CommunityReportId.Value))
                .GroupBy(m => m.CommunityReportId!.Value)
                .Select(g => new
                {
                    ReportId = g.Key,
                    Count = g.Count(),
                    LastAt = g.Max(m => m.CreatedAtUtc),
                    LastIsStaff = g.OrderByDescending(m => m.CreatedAtUtc).First().IsStaff,
                })
                .ToDictionaryAsync(x => x.ReportId).ConfigureAwait(false);
        var supportStats = supportIds.Count == 0 ? []
            : await DbContext.ReportMessages.AsNoTracking()
                .Where(m => m.SupportReportId != null && supportIds.Contains(m.SupportReportId.Value))
                .GroupBy(m => m.SupportReportId!.Value)
                .Select(g => new
                {
                    ReportId = g.Key,
                    Count = g.Count(),
                    LastAt = g.Max(m => m.CreatedAtUtc),
                    LastIsStaff = g.OrderByDescending(m => m.CreatedAtUtc).First().IsStaff,
                })
                .ToDictionaryAsync(x => x.ReportId).ConfigureAwait(false);

        for (var i = 0; i < page.Count; i++)
        {
            var item = page[i];
            var hit = item.Kind == ReportThreadKind.Content
                ? contentStats.GetValueOrDefault(item.Id)
                : supportStats.GetValueOrDefault(item.Id);
            if (hit == null) continue;
            page[i] = item with
            {
                MessageCount = hit.Count,
                LastMessageAt = hit.LastAt,
                LastMessageIsStaff = hit.LastIsStaff,
            };
        }
    }

    private async Task NotifyAdminsReportMessageAsync(ReportThreadMessageDto message)
    {
        var adminUids = await DbContext.Users.AsNoTracking().Where(u => u.IsAdmin)
            .Select(u => u.UID).ToListAsync().ConfigureAwait(false);
        if (adminUids.Count == 0) return;
        await Clients.Users(adminUids).Client_AdminReportMessageAdded(message)
            .ConfigureAwait(false);
    }

    /// <summary>Staff identities never reach the reporter - "staff" is a display-only
    /// sentinel; admin surfaces call this with anonymizeStaff: false and keep the uid.</summary>
    private static ReportThreadMessageDto ToDto(ReportMessage m, ReportThreadKind kind,
        bool anonymizeStaff = false) => new(
        m.Id, kind,
        kind == ReportThreadKind.Content ? m.CommunityReportId ?? 0 : m.SupportReportId ?? 0,
        anonymizeStaff && m.IsStaff ? "staff" : m.AuthorUid, m.IsStaff, m.Body, m.CreatedAtUtc);

    private static string? NormalizeThreadBody(string? body)
    {
        if (string.IsNullOrWhiteSpace(body)) return null;
        var trimmed = body.Trim();
        return trimmed.Length <= ReportThreadBodyMaxLength ? trimmed : null;
    }

    private static string ContentReportTitle(ReportTargetKind kind) => kind switch
    {
        ReportTargetKind.Comment => "Comment report",
        ReportTargetKind.News => "News post report",
        ReportTargetKind.Event => "Event report",
        ReportTargetKind.Blog => "Chronicle report",
        ReportTargetKind.Profile => "Profile report",
        ReportTargetKind.ChatMessage => "Chat message report",
        _ => "Content report",
    };

    private static string? TruncateSnippet(string? text)
        => string.IsNullOrWhiteSpace(text) ? null
            : text.Length <= MyReportSnippetLength ? text : text[..MyReportSnippetLength];
}
