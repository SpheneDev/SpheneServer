#nullable enable

using Microsoft.AspNetCore.Authorization;
using Microsoft.EntityFrameworkCore;
using Sphene.API.Data.Enum;
using Sphene.API.Dto.Group;
using SpheneServer.Services;
using SpheneServer.Utils;
using SpheneShared.Models;

namespace SpheneServer.Hubs;

/// <summary>
/// Admin content-report queue - the global inbox across community (GroupGID set) and
/// platform (owner-scoped) reports backing the DevBridge admin console. IsAdmin only;
/// the scoped queues (shell staff, platform moderators) keep their own resolvers.
/// </summary>
public partial class SpheneHub
{
    private const int AdminContentReportsTakeMax = 100;

    /// <summary>Global report inbox - scope/state/kind filters plus paging. State null = open only.</summary>
    [Authorize(Policy = "Identified")]
    public async Task<AdminContentReportPageDto> AdminGetContentReports(AdminContentReportsRequestDto dto)
    {
        _logger.LogCall(SpheneHubLogger.Args(dto.Scope, dto.State, dto.TargetKind, dto.Skip, dto.Take));
        if (!await IsAdminUser().ConfigureAwait(false)) return new([], 0, 0);

        var query = DbContext.CommunityReports.AsNoTracking().AsQueryable();
        query = dto.Scope switch
        {
            AdminReportScope.Community => query.Where(r => r.GroupGID != null),
            AdminReportScope.Platform => query.Where(r => r.GroupGID == null),
            _ => query,
        };
        var state = dto.State ?? ReportState.Open;
        query = query.Where(r => r.State == (int)state);
        if (dto.TargetKind != null)
        {
            query = query.Where(r => r.TargetKind == (int)dto.TargetKind.Value);
        }

        var skip = Math.Clamp(dto.Skip, 0, 100000);
        var take = Math.Clamp(dto.Take, 1, AdminContentReportsTakeMax);
        var rows = await query.OrderByDescending(r => r.Id)
            .Skip(skip).Take(take).ToListAsync().ConfigureAwait(false);

        var openCommunity = await DbContext.CommunityReports.AsNoTracking()
            .CountAsync(r => r.GroupGID != null && r.State == (int)ReportState.Open)
            .ConfigureAwait(false);
        var openPlatform = await DbContext.CommunityReports.AsNoTracking()
            .CountAsync(r => r.GroupGID == null && r.State == (int)ReportState.Open)
            .ConfigureAwait(false);

        return new(await MapReportsAsync(rows).ConfigureAwait(false), openCommunity, openPlatform);
    }

    /// <summary>Evidence bytes for one report - on-demand fetch, admin-only.</summary>
    [Authorize(Policy = "Identified")]
    public async Task<ContentReportEvidenceDto?> AdminGetContentReportEvidence(long reportId)
    {
        _logger.LogCall(SpheneHubLogger.Args(reportId));
        if (!await IsAdminUser().ConfigureAwait(false)) return null;
        var row = await DbContext.CommunityReports.AsNoTracking()
            .Where(r => r.Id == reportId)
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

    /// <summary>Cross-scope resolve/dismiss - admins close any open report.</summary>
    [Authorize(Policy = "Identified")]
    public async Task<bool> AdminResolveContentReport(ReportDecisionDto dto)
    {
        _logger.LogCall(SpheneHubLogger.Args(dto));
        if (!await IsAdminUser().ConfigureAwait(false)) return false;
        var report = await DbContext.CommunityReports
            .FirstOrDefaultAsync(r => r.Id == dto.ReportId).ConfigureAwait(false);
        if (report == null || report.State != (int)ReportState.Open) return false;
        return await ApplyReportDecisionAsync(report, dto,
            CommunityCommentService.ModerationScope.Admin).ConfigureAwait(false);
    }

    /// <summary>Direct content action on a report's target - comment moderation,
    /// post archive, profile flag. Chat reports carry no actionable path.</summary>
    [Authorize(Policy = "Identified")]
    public async Task<bool> AdminModerateReportTarget(AdminReportActionDto dto)
    {
        _logger.LogCall(SpheneHubLogger.Args(dto));
        if (!await IsAdminUser().ConfigureAwait(false)) return false;
        var report = await DbContext.CommunityReports
            .FirstOrDefaultAsync(r => r.Id == dto.ReportId).ConfigureAwait(false);
        if (report == null) return false;
        var utcNow = DateTime.UtcNow;

        switch (dto.Action)
        {
            case AdminReportAction.HideComment:
            case AdminReportAction.RestoreComment:
            case AdminReportAction.RemoveComment:
            {
                if (report.TargetKind != (int)ReportTargetKind.Comment) return false;
                var comment = await DbContext.CommunityComments.AsNoTracking()
                    .FirstOrDefaultAsync(c => c.Id == report.TargetId).ConfigureAwait(false);
                if (comment == null) return false;
                var modAction = dto.Action switch
                {
                    AdminReportAction.HideComment => CommunityCommentService.ModAction.Hide,
                    AdminReportAction.RestoreComment => CommunityCommentService.ModAction.Restore,
                    _ => CommunityCommentService.ModAction.Remove,
                };
                var outcome = await CommunityCommentService.ModerateAsync(DbContext,
                    (CommentTargetKind)comment.TargetKind, comment.TargetId, comment.Id,
                    modAction, UserUID, CommunityCommentService.ModerationScope.Admin,
                    dto.Note, utcNow).ConfigureAwait(false);
                if (!outcome.Success) return false;
                if (outcome.Changed && outcome.Comment != null
                    && outcome.Comment.AuthorUid != UserUID)
                {
                    var moderationText = modAction switch
                    {
                        CommunityCommentService.ModAction.Hide => "hidden",
                        CommunityCommentService.ModAction.Restore => "restored",
                        _ => "removed",
                    };
                    await _notificationWriter.PushAsync(DbContext, outcome.Comment.AuthorUid,
                        UserNotificationKind.CommentModerated,
                        $"Your comment was {moderationText}",
                        dto.Note, UserUID, comment.GroupGID,
                        ((CommentTargetKind)comment.TargetKind).ToString().ToLowerInvariant(),
                        comment.TargetId.ToString(),
                        $"mod:{modAction}:{comment.Id}",
                        subContentId: comment.Id.ToString(),
                        targetUid: comment.OwnerUid).ConfigureAwait(false);
                }
                if (outcome.Changed)
                {
                    if (comment.GroupGID != null)
                    {
                        await PushCommunityChangedAsync(comment.GroupGID,
                            comment.TargetKind == (int)CommentTargetKind.Event
                                ? SyncshellCommunitySection.Events
                                : SyncshellCommunitySection.News,
                            comment.TargetId).ConfigureAwait(false);
                    }
                    else if (comment.OwnerUid != null)
                    {
                        await PushUserProfileChangedAsync(comment.OwnerUid).ConfigureAwait(false);
                    }
                }
                return true;
            }

            case AdminReportAction.ArchiveContent:
            {
                switch (report.TargetKind)
                {
                    case (int)ReportTargetKind.News:
                    {
                        var post = await DbContext.SyncshellCommunityNews
                            .FirstOrDefaultAsync(n => n.Id == report.TargetId).ConfigureAwait(false);
                        if (post == null) return false;
                        if (post.Status == (int)ContentPublishStatus.Archived) return true;
                        post.Status = (int)ContentPublishStatus.Archived;
                        post.UpdatedAt = utcNow;
                        AuditReportAction(report, dto, "archive");
                        await DbContext.SaveChangesAsync().ConfigureAwait(false);
                        if (post.AuthorUid != null)
                        {
                            await _notificationWriter.PushAsync(DbContext, post.AuthorUid,
                                UserNotificationKind.ContentTakenDown,
                                $"Your news post was taken down · {post.Title}",
                                dto.Note, UserUID, post.GroupGID, "news", post.Id.ToString(),
                                $"takedown:news:{post.Id}").ConfigureAwait(false);
                        }
                        await PushCommunityChangedAsync(post.GroupGID,
                            SyncshellCommunitySection.News, post.Id).ConfigureAwait(false);
                        return true;
                    }
                    case (int)ReportTargetKind.Event:
                    {
                        var ev = await DbContext.SyncshellCommunityEvents
                            .FirstOrDefaultAsync(e => e.Id == report.TargetId).ConfigureAwait(false);
                        if (ev == null) return false;
                        if (ev.PublishStatus == (int)ContentPublishStatus.Archived) return true;
                        ev.PublishStatus = (int)ContentPublishStatus.Archived;
                        ev.UpdatedAt = utcNow;
                        AuditReportAction(report, dto, "archive");
                        await DbContext.SaveChangesAsync().ConfigureAwait(false);
                        if (ev.AuthorUid != null)
                        {
                            await _notificationWriter.PushAsync(DbContext, ev.AuthorUid,
                                UserNotificationKind.ContentTakenDown,
                                $"Your event was taken down · {ev.Title}",
                                dto.Note, UserUID, ev.GroupGID, "event", ev.Id.ToString(),
                                $"takedown:event:{ev.Id}").ConfigureAwait(false);
                        }
                        await PushCommunityChangedAsync(ev.GroupGID,
                            SyncshellCommunitySection.Events, ev.Id).ConfigureAwait(false);
                        return true;
                    }
                    case (int)ReportTargetKind.Blog:
                    {
                        var post = await DbContext.UserProfileBlogPosts
                            .FirstOrDefaultAsync(b => b.Id == report.TargetId).ConfigureAwait(false);
                        if (post == null) return false;
                        if (post.Status == (int)ContentPublishStatus.Archived) return true;
                        post.Status = (int)ContentPublishStatus.Archived;
                        post.UpdatedAt = utcNow;
                        AuditReportAction(report, dto, "archive");
                        await DbContext.SaveChangesAsync().ConfigureAwait(false);
                        await _notificationWriter.PushAsync(DbContext, post.UserUID,
                            UserNotificationKind.ContentTakenDown,
                            $"Your chronicle was taken down · {post.Title}",
                            dto.Note, UserUID, null, "blog", post.Id.ToString(),
                            $"takedown:blog:{post.Id}").ConfigureAwait(false);
                        await PushUserProfileChangedAsync(post.UserUID).ConfigureAwait(false);
                        return true;
                    }
                    default:
                        return false;
                }
            }

            case AdminReportAction.FlagProfile:
            case AdminReportAction.UnflagProfile:
            {
                var uid = report.TargetUid ?? report.OwnerUid;
                if (string.IsNullOrEmpty(uid)) return false;
                var profile = await DbContext.UserProfileData
                    .FirstOrDefaultAsync(p => p.UserUID == uid).ConfigureAwait(false);
                if (profile == null) return false;
                var flag = dto.Action == AdminReportAction.FlagProfile;
                if (profile.FlaggedForReport == flag) return true;
                profile.FlaggedForReport = flag;
                AuditReportAction(report, dto, flag ? "profile_flag" : "profile_unflag");
                await DbContext.SaveChangesAsync().ConfigureAwait(false);
                await PushUserProfileChangedAsync(uid).ConfigureAwait(false);
                return true;
            }

            default:
                return false;
        }
    }

    private void AuditReportAction(CommunityReport report, AdminReportActionDto dto, string action)
    {
        CommunityCommentService.Audit(DbContext, UserUID,
            (int)CommunityCommentService.ModerationScope.Admin, action,
            report.TargetKind, report.TargetId, null, report.GroupGID,
            report.OwnerUid ?? report.TargetUid, dto.Note, DateTime.UtcNow, report.Id);
    }
}
