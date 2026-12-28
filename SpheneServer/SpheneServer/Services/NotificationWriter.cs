using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using Sphene.API.Data.Enum;
using Sphene.API.Dto.User;
using Sphene.API.SignalR;
using SpheneServer.Hubs;
using SpheneServer.Utils;
using SpheneShared.Data;
using SpheneShared.Models;

#nullable enable

namespace SpheneServer.Services;

/// <summary>
/// Single write path for durable notifications -
/// producers call <see cref="PushAsync"/>/<see cref="PushManyAsync"/> so validation, mute checks,
/// dedupe and delivery stay in one place.
/// </summary>
public class NotificationWriter
{
    private const int TitleMaxLength = 200;
    private const int SnippetMaxLength = 500;

    private readonly IDbContextFactory<SpheneDbContext> _dbContextFactory;
    private readonly IHubContext<SpheneHub, ISpheneHub> _hubContext;
    private readonly ILogger<NotificationWriter> _logger;

    public NotificationWriter(IDbContextFactory<SpheneDbContext> dbContextFactory,
        IHubContext<SpheneHub, ISpheneHub> hubContext, ILogger<NotificationWriter> logger)
    {
        _dbContextFactory = dbContextFactory;
        _hubContext = hubContext;
        _logger = logger;
    }

    /// <summary>
    /// Persists a notification for one recipient and pushes it; skipped (null) when the recipient is unknown,
    /// muted <paramref name="kind"/>, or an unread notification already carries the <paramref name="dedupeKey"/>.
    /// A read row with the same dedupeKey is revived in place (refreshed fields, unread, re-pushed) -
    /// the unique index on (RecipientUID, DedupeKey) forbids a second row.
    /// </summary>
    public async Task<UserNotification?> PushAsync(SpheneDbContext dbContext, string recipientUid,
        UserNotificationKind kind, string title, string? snippet = null, string? actorUid = null,
        string? groupGid = null, string? contentKind = null, string? contentId = null,
        string? dedupeKey = null, string? subContentId = null, string? targetUid = null)
    {
        var recipient = await dbContext.Users
            .SingleOrDefaultAsync(u => u.UID == recipientUid).ConfigureAwait(false);
        if (recipient == null)
        {
            _logger.LogDebug("Notification skipped · unknown recipient {uid}", recipientUid);
            return null;
        }
        if ((recipient.NotificationDisabledKinds & (1L << (int)kind)) != 0) return null;

        var actor = actorUid == null ? null : await dbContext.Users
            .SingleOrDefaultAsync(u => u.UID == actorUid).ConfigureAwait(false);
        var safeTitle = MarkdownText.TruncateGraphemeSafe(title, TitleMaxLength);
        var safeSnippet = snippet == null ? null : MarkdownText.TruncateGraphemeSafe(snippet, SnippetMaxLength);

        if (dedupeKey != null)
        {
            var existing = await dbContext.UserNotifications
                .SingleOrDefaultAsync(n => n.RecipientUID == recipientUid
                    && n.DedupeKey == dedupeKey).ConfigureAwait(false);
            if (existing is { IsRead: false })
            {
                // Unread duplicate - the per-key throttle.
                return null;
            }
            if (existing != null)
            {
                // Read row with the same key - revive it (the unique index forbids a second row).
                existing.Kind = kind;
                existing.ActorUID = actorUid;
                existing.GroupGID = groupGid;
                existing.ContentKind = contentKind;
                existing.ContentId = contentId;
                existing.SubContentId = subContentId;
                existing.TargetUid = targetUid;
                existing.Title = safeTitle;
                existing.Snippet = safeSnippet;
                existing.IsRead = false;
                existing.CreatedAt = DateTime.UtcNow;
                await dbContext.SaveChangesAsync().ConfigureAwait(false);
                await PushNotificationAsync(recipientUid, existing, actor).ConfigureAwait(false);
                return existing;
            }
        }

        var notification = new UserNotification
        {
            RecipientUID = recipientUid,
            Kind = kind,
            ActorUID = actorUid,
            GroupGID = groupGid,
            ContentKind = contentKind,
            ContentId = contentId,
            SubContentId = subContentId,
            TargetUid = targetUid,
            Title = safeTitle,
            Snippet = safeSnippet,
            DedupeKey = dedupeKey,
            CreatedAt = DateTime.UtcNow
        };
        dbContext.UserNotifications.Add(notification);
        await dbContext.SaveChangesAsync().ConfigureAwait(false);
        await PushNotificationAsync(recipientUid, notification, actor).ConfigureAwait(false);
        return notification;
    }

    private async Task PushNotificationAsync(string recipientUid,
        UserNotification notification, User? actor)
    {
        try
        {
            await _hubContext.Clients.User(recipientUid)
                .Client_UserNotification(ToDto(notification, actor)).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Notification push failed for {uid} · row {id} is persisted",
                recipientUid, notification.Id);
        }
    }

    /// <summary>
    /// Fan-out variant for staff/member notifications. One context, one save -
    /// each recipient still gets their own mute/dedupe check and push.
    /// </summary>
    public async Task PushManyAsync(IEnumerable<string> recipientUids, UserNotificationKind kind,
        string title, string? snippet = null, string? actorUid = null, string? groupGid = null,
        string? contentKind = null, string? contentId = null,
        Func<string, string?>? dedupeKeyFor = null, string? subContentId = null,
        string? targetUid = null)
    {
        await using var dbContext = await _dbContextFactory.CreateDbContextAsync().ConfigureAwait(false);
        foreach (var uid in recipientUids.Distinct(StringComparer.Ordinal))
        {
            await PushAsync(dbContext, uid, kind, title, snippet, actorUid, groupGid,
                contentKind, contentId, dedupeKeyFor?.Invoke(uid), subContentId,
                targetUid).ConfigureAwait(false);
        }
    }

    public static UserNotificationDto ToDto(UserNotification n, User? actor) => new(
        n.Id, n.Kind, actor?.ToUserData(), n.GroupGID, n.ContentKind, n.ContentId,
        n.Title, n.Snippet, n.IsRead, n.CreatedAt, n.SubContentId, n.TargetUid);
}
