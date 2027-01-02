using Sphene.API.Data;
using Sphene.API.Data.Enum;
using Sphene.API.Dto.Group;
using Sphene.API.Dto.User;
using SpheneServer.Services;
using SpheneServer.Utils;
using SpheneShared.Models;
using Microsoft.AspNetCore.Authorization;
using Microsoft.EntityFrameworkCore;

namespace SpheneServer.Hubs;

/// <summary>
/// Public-profile surface: opt-in sharing, bounded search, slim detail view, follow/unfollow, Following feed.
/// One gate (<see cref="LoadPublicTargetAsync"/>) backs every read so private/blocked/disabled/flagged targets all
/// degrade to "not available".
/// </summary>
public partial class SpheneHub
{
    private const int PublicProfileSearchTakeMax = 50;

    /// <summary>
    /// The single public-visibility authority: profile exists, opted in, not disabled/flagged, no block either direction.
    /// Null on every failure.
    /// </summary>
    private async Task<UserProfileData?> LoadPublicTargetAsync(string uid)
    {
        var profile = await DbContext.UserProfileData.AsNoTracking()
            .Include(p => p.User)
            .SingleOrDefaultAsync(p => p.UserUID == uid).ConfigureAwait(false);
        if (profile == null || !profile.PublicProfileOptIn
            || profile.ProfileDisabled || profile.FlaggedForReport)
        {
            return null;
        }
        if (await IsBlockedEitherDirectionAsync(uid).ConfigureAwait(false))
        {
            return null;
        }
        return profile;
    }

    private Task<bool> IsBlockedEitherDirectionAsync(string otherUid)
        => string.Equals(otherUid, UserUID, StringComparison.Ordinal)
            ? Task.FromResult(false)
            : DbContext.UserBlocks.AsNoTracking().AnyAsync(b =>
                (b.UserUID == UserUID && b.BlockedUserUID == otherUid)
                || (b.UserUID == otherUid && b.BlockedUserUID == UserUID));

    /// <summary>Uids the caller blocks or is blocked by - bulk list filter.</summary>
    private async Task<HashSet<string>> CallerBlockSetAsync()
        => (await DbContext.UserBlocks.AsNoTracking()
            .Where(b => b.UserUID == UserUID || b.BlockedUserUID == UserUID)
            .Select(b => b.UserUID == UserUID ? b.BlockedUserUID : b.UserUID)
            .ToListAsync().ConfigureAwait(false)).ToHashSet(StringComparer.Ordinal);

    /// <summary>Slim projection shared by search and suggestions.</summary>
    private sealed record PublicRow(string Uid, string? Alias, string? DisplayName,
        bool IsNsfw, string? MediaHash, int Visibility, int Audience);

    /// <summary>
    /// Rows to wire DTOs: resolves the caller's follow flags for the emitted uids and
    /// masks the avatar unless its section tier is Everyone - hidden and friends-only
    /// pictures both fall back to the placeholder.
    /// </summary>
    private async Task<List<PublicProfileSummaryDto>> ToPublicSummariesAsync(
        List<PublicRow> rows)
    {
        var uids = rows.Select(r => r.Uid).ToList();
        var following = (await DbContext.UserFollows.AsNoTracking()
            .Where(f => f.FollowerUID == UserUID && uids.Contains(f.TargetUID))
            .Select(f => f.TargetUID).ToListAsync().ConfigureAwait(false))
            .ToHashSet(StringComparer.Ordinal);

        return rows.Select(r => new PublicProfileSummaryDto(
            new UserData(r.Uid, r.Alias, false, r.DisplayName),
            ProfileAudience.GetTier(r.Visibility, r.Audience,
                    ProfileVisibility.HideProfilePicture) == ProfileAudienceTier.Everyone
                ? r.MediaHash : null,
            r.IsNsfw, following.Contains(r.Uid))).ToList();
    }

    [Authorize(Policy = "Identified")]
    public async Task<List<PublicProfileSummaryDto>> UserSearchPublicProfiles(
        PublicProfileSearchDto dto)
    {
        _logger.LogCall(SpheneHubLogger.Args(dto.Query));
        var take = Math.Clamp(dto.Take, 1, PublicProfileSearchTakeMax);
        var skip = Math.Max(0, dto.Skip);
        var query = dto.Query?.Trim() ?? string.Empty;
        if (query.Length < 2) return [];
        var lowered = query.ToLowerInvariant();
        var blocked = await CallerBlockSetAsync().ConfigureAwait(false);

        // Display-name first, alias second - the same identity preference the client display pipeline uses. Slim projection only.
        // Self/block filtering must run on the entity column BEFORE the record projection -
        // a captured-set Contains on PublicRow.Uid is not translatable on Npgsql.
        var rows = await DbContext.Users.AsNoTracking()
            .Where(u => (u.DisplayName != null && u.DisplayName.ToLower().Contains(lowered))
                || (u.Alias != null && u.Alias.ToLower().Contains(lowered)))
            .Where(u => u.UID != UserUID && !blocked.Contains(u.UID))
            .Join(DbContext.UserProfileData.AsNoTracking()
                .Where(p => p.PublicProfileOptIn && !p.ProfileDisabled && !p.FlaggedForReport),
                u => u.UID, p => p.UserUID,
                (u, p) => new PublicRow(u.UID, u.Alias, u.DisplayName, p.IsNSFW,
                    p.ProfileImageMediaHash, p.ProfileVisibility, p.ProfileAudience))
            .OrderBy(r => r.DisplayName ?? r.Alias ?? r.Uid)
            .ThenBy(r => r.Uid)
            .Skip(skip).Take(take)
            .ToListAsync().ConfigureAwait(false);

        return await ToPublicSummariesAsync(rows).ConfigureAwait(false);
    }

    /// <summary>
    /// Uniform random pick over the same eligibility gate search applies - the unsearched
    /// People tab offers a few profiles instead of an empty prompt. Uids are sampled
    /// in memory (provider-agnostic), then only the picked rows load the projection.
    /// </summary>
    [Authorize(Policy = "Identified")]
    public async Task<List<PublicProfileSummaryDto>> UserGetPublicProfileSuggestions(int take)
    {
        _logger.LogCall(SpheneHubLogger.Args(take));
        take = Math.Clamp(take, 1, PublicProfileSearchTakeMax);
        var blocked = await CallerBlockSetAsync().ConfigureAwait(false);

        var pool = await DbContext.UserProfileData.AsNoTracking()
            .Where(p => p.PublicProfileOptIn && !p.ProfileDisabled && !p.FlaggedForReport
                && p.UserUID != UserUID)
            .Select(p => p.UserUID)
            .ToListAsync().ConfigureAwait(false);
        var picked = pool.Where(u => !blocked.Contains(u))
            .OrderBy(_ => Random.Shared.Next())
            .Take(take)
            .ToHashSet(StringComparer.Ordinal);
        if (picked.Count == 0) return [];

        var rows = await DbContext.Users.AsNoTracking()
            .Where(u => picked.Contains(u.UID))
            .Join(DbContext.UserProfileData.AsNoTracking()
                .Where(p => p.PublicProfileOptIn && !p.ProfileDisabled && !p.FlaggedForReport),
                u => u.UID, p => p.UserUID,
                (u, p) => new PublicRow(u.UID, u.Alias, u.DisplayName, p.IsNSFW,
                    p.ProfileImageMediaHash, p.ProfileVisibility, p.ProfileAudience))
            .ToListAsync().ConfigureAwait(false);
        return await ToPublicSummariesAsync(rows).ConfigureAwait(false);
    }

    [Authorize(Policy = "Identified")]
    public async Task<PublicProfileDto?> UserGetPublicProfile(UserDto user)
    {
        _logger.LogCall(SpheneHubLogger.Args(user));
        var uid = await ResolveUidOrAliasAsync(user.User.UID).ConfigureAwait(false);
        if (uid == null) return null;
        var profile = await LoadPublicTargetAsync(uid).ConfigureAwait(false);
        if (profile == null) return null;

        // The public view shows exactly what a stranger sees -
        // a section ships only at the Everyone tier. Hidden and friends-only sections are stripped identically (the owner reads
        // the full record through UserGetProfile).
        var vis = profile.ProfileVisibility;
        var aud = profile.ProfileAudience;
        var visible = (ProfileVisibility flag)
            => ProfileAudience.GetTier(vis, aud, flag) == ProfileAudienceTier.Everyone;

        var now = DateTime.UtcNow;
        List<UserProfileBlogPostDto> chronicles = [];
        if (visible(ProfileVisibility.HideBlog))
        {
            var posts = await DbContext.UserProfileBlogPosts.AsNoTracking()
                .Where(b => b.UserUID == uid
                    && b.VisibilityScope == (int)BlogVisibilityScope.Public
                    && (b.Status == (int)ContentPublishStatus.Published
                        || (b.Status == (int)ContentPublishStatus.Scheduled
                            && b.ScheduledForUtc <= now)))
                .OrderByDescending(b => b.Pinned).ThenByDescending(b => b.CreatedAt)
                .Select(b => new
                {
                    b.Id, b.Title, b.Body, b.Pinned, b.CreatedAt, b.UpdatedAt,
                    b.Status, b.VisibilityScope, b.ScheduledForUtc, b.CoAuthorUidsJson,
                    b.CommentCount, b.CommentsLocked, b.CoverMediaHash, b.ViewCount,
                })
                .ToListAsync().ConfigureAwait(false);
            chronicles = posts.Select(b => new UserProfileBlogPostDto(
                b.Id, b.Title, b.Body, b.Pinned, b.CreatedAt, b.UpdatedAt, b.Status,
                b.VisibilityScope, b.ScheduledForUtc,
                PublishingService.ParseCoAuthors(b.CoAuthorUidsJson),
                b.CommentCount, b.CommentsLocked, b.CoverMediaHash, b.ViewCount)).ToList();
        }

        var following = await DbContext.UserFollows.AsNoTracking()
            .AnyAsync(f => f.FollowerUID == UserUID && f.TargetUID == uid)
            .ConfigureAwait(false);

        // The public view exposes the aggregate counts too - the target is
        // opted-in by definition (LoadPublicTargetAsync), and the numbers are
        // the same public surface as the Following flag.
        var followerCount = await DbContext.UserFollows.AsNoTracking()
            .CountAsync(f => f.TargetUID == uid).ConfigureAwait(false);
        var followingCount = await DbContext.UserFollows.AsNoTracking()
            .CountAsync(f => f.FollowerUID == uid).ConfigureAwait(false);

        List<UserProfileGalleryImageDto>? gallery = null;
        List<UserProfileGalleryAlbumDto>? albums = null;
        if (visible(ProfileVisibility.HideGallery))
        {
            var images = await DbContext.UserProfileGalleryImages.AsNoTracking()
                .Where(g => g.UserUID == uid)
                .OrderBy(g => g.SortOrder).ThenByDescending(g => g.CreatedAt)
                .Select(g => new { g.Id, g.ImageBase64, g.FileName,
                    g.ContentType, g.Size, g.Caption, g.SortOrder, g.CreatedAt,
                    g.AlbumId, g.ImageMediaHash, g.ViewCount })
                .ToListAsync().ConfigureAwait(false);
            var likeData = await GetProfileGalleryLikeData(
                images.Select(g => g.Id).ToList()).ConfigureAwait(false);
            gallery = images.Select(g => new UserProfileGalleryImageDto(g.Id,
                g.ImageBase64, g.FileName, g.ContentType, g.Size, g.Caption,
                g.SortOrder, g.CreatedAt, g.AlbumId,
                likeData.Counts.GetValueOrDefault(g.Id),
                likeData.Mine.Contains(g.Id), g.ImageMediaHash, g.ViewCount)).ToList();
            albums = await DbContext.UserProfileGalleryAlbums.AsNoTracking()
                .Where(a => a.UserUID == uid)
                .OrderBy(a => a.SortOrder).ThenBy(a => a.CreatedAt)
                .Select(a => new UserProfileGalleryAlbumDto(a.Id, a.Name,
                    a.SortOrder, a.Images.Count))
                .ToListAsync().ConfigureAwait(false);
        }

        return new PublicProfileDto(
            profile.User.ToUserData(), profile.IsNSFW,
            visible(ProfileVisibility.HideProfilePicture) ? profile.Base64ProfileImage : null,
            visible(ProfileVisibility.HideBanner) ? profile.Base64BannerImage : null,
            visible(ProfileVisibility.HideDescription) ? profile.UserDescription : null,
            visible(ProfileVisibility.HideTags) ? profile.ProfileTags : null,
            following, chronicles,
            visible(ProfileVisibility.HideStatusMessage) ? profile.StatusMessage : null,
            visible(ProfileVisibility.HideLinks)
                ? DeserializeJson<List<UserProfileLinkDto>>(profile.LinksJson) : null,
            gallery, albums,
            FollowerCount: followerCount, FollowingCount: followingCount);
    }

    [Authorize(Policy = "Identified")]
    public async Task<bool> UserSetProfileFollow(UserProfileFollowDto dto)
    {
        _logger.LogCall(SpheneHubLogger.Args(dto.User, dto.Follow));
        var uid = await ResolveUidOrAliasAsync(dto.User.UID).ConfigureAwait(false);
        if (uid == null || string.Equals(uid, UserUID, StringComparison.Ordinal))
        {
            return false;
        }

        var existing = await DbContext.UserFollows
            .SingleOrDefaultAsync(f => f.FollowerUID == UserUID && f.TargetUID == uid)
            .ConfigureAwait(false);

        // Unfollow stays available for private/blocked/removed targets - the
        // edge is the caller's own data.
        if (!dto.Follow)
        {
            if (existing == null) return true;
            DbContext.UserFollows.Remove(existing);
            await DbContext.SaveChangesAsync().ConfigureAwait(false);
            await PushFollowCountsChangedAsync(uid).ConfigureAwait(false);
            return true;
        }

        if (existing != null) return true;

        // A new edge requires the target to be publicly visible at this exact
        // moment - a revoked profile mid-request rejects identically.
        if (await LoadPublicTargetAsync(uid).ConfigureAwait(false) == null)
        {
            return false;
        }

        try
        {
            await DbContext.UserFollows.AddAsync(new UserFollow
            {
                FollowerUID = UserUID,
                TargetUID = uid,
                FollowedAtUtc = DateTime.UtcNow,
            }).ConfigureAwait(false);
            await DbContext.SaveChangesAsync().ConfigureAwait(false);
            await PushFollowCountsChangedAsync(uid).ConfigureAwait(false);
            return true;
        }
        catch (Exception ex) when (ex is DbUpdateException
            or ArgumentException or InvalidOperationException)
        {
            // A concurrent duplicate follow may have won the unique key -
            // verify the edge exists before conceding idempotent success. Anything else rethrows.
            var won = await DbContext.UserFollows.AsNoTracking().AnyAsync(
                f => f.FollowerUID == UserUID && f.TargetUID == uid)
                .ConfigureAwait(false);
            if (won) return true; // the winning request already pushed
            throw;
        }
    }

    /// <summary>
    /// A follow edge moved both profiles' counts - invalidate the actor
    /// (following count) and the target (follower count) so warm caches revalidate.
    /// </summary>
    private async Task PushFollowCountsChangedAsync(string targetUid)
    {
        await PushProfileInvalidationAsync(UserUID).ConfigureAwait(false);
        await PushProfileInvalidationAsync(targetUid).ConfigureAwait(false);
    }

    [Authorize(Policy = "Identified")]
    public async Task<SyncshellCommunityFeedPageDto> UserGetFollowingFeed(
        FeedPageRequestDto dto)
    {
        _logger.LogCall(SpheneHubLogger.Args(dto.Take));
        var take = Math.Clamp(dto.Take, 1, FeedPageSizeMax);
        var cursor = DecodeFeedCursor(dto.Cursor);
        var now = DateTime.UtcNow;
        var perSource = take * 2 + 1;

        // Followed authors whose profile is currently publicly eligible and whose Chronicles section isn't field-hidden. Blocks
        // in either direction cut the author from this page. Photos gate on the Gallery section the same way.
        var authors = await FollowingAuthorUidsAsync().ConfigureAwait(false);
        var photoOwners = await FollowingPhotoOwnerUidsAsync().ConfigureAwait(false);
        if (authors.Count == 0 && photoOwners.Count == 0)
        {
            return new SyncshellCommunityFeedPageDto([], null);
        }

        // Per-source keyset at selection - a window full of ineligible rows must not starve the eligible rows behind it.
        var items = new List<SyncshellCommunityFeedItemDto>(perSource * 2);
        await CollectFollowingBlogsAsync(authors, cursor, perSource, now, items)
            .ConfigureAwait(false);
        await CollectFollowingPhotosAsync(photoOwners, cursor, perSource, items)
            .ConfigureAwait(false);

        var candidates = items.Where(i => CursorAdmits(cursor, i))
            .OrderByDescending(i => i.TimestampUtc)
            .ThenBy(i => (int)i.Kind)
            .ThenByDescending(i => i.ItemId ?? i.Id)
            .ThenBy(i => i.ActorUid, StringComparer.Ordinal)
            .ThenBy(i => i.FeedRowKey, StringComparer.Ordinal)
            .Take(take + 1).ToList();
        var saturated = candidates.Count > take;
        var page = candidates.Take(take).ToList();

        var names = await ResolveFeedActorNamesAsync(page).ConfigureAwait(false);
        page = page.Select(i => i.ActorUid != null
                && names.TryGetValue(i.ActorUid, out var n)
            ? i with { ActorDisplayName = n } : i).ToList();
        page = await FillFeedEngagementAsync(page).ConfigureAwait(false);
        var next = saturated && page.Count > 0
            ? EncodeFeedCursor(page[^1]) : null;
        return new SyncshellCommunityFeedPageDto(page, next);
    }

    /// <summary>Followed authors' Public-scope Chronicles - keyset-paged candidates into the shared merge.</summary>
    private async Task CollectFollowingBlogsAsync(List<string> authors,
        FeedCursor? cursor, int perSource, DateTime now,
        List<SyncshellCommunityFeedItemDto> sink)
    {
        if (authors.Count == 0) return;
        var q = DbContext.UserProfileBlogPosts.AsNoTracking()
            .Where(b => authors.Contains(b.UserUID)
                && b.VisibilityScope == (int)BlogVisibilityScope.Public
                && (b.Status == (int)ContentPublishStatus.Published
                    || (b.Status == (int)ContentPublishStatus.Scheduled
                        && b.ScheduledForUtc <= now)));
        q = ApplyFeedKeyset(q, cursor, SyncshellFeedItemKind.Blog,
            b => b.CreatedAt, b => b.Id);
        var rows = await q.OrderByDescending(b => b.CreatedAt)
            .ThenByDescending(b => b.Id).Take(perSource)
            .Select(b => new
            {
                b.Id, b.Title, b.Body, b.CreatedAt, b.CoverMediaHash, b.UserUID,
                b.CommentCount, b.ViewCount,
            })
            .ToListAsync().ConfigureAwait(false);
        var nsfwAuthors = await NsfwProfileOwnersAsync(
            rows.Select(b => b.UserUID).ToList()).ConfigureAwait(false);
        foreach (var b in rows)
        {
            sink.Add(new SyncshellCommunityFeedItemDto(
                string.Empty, null, null,
                SyncshellFeedItemKind.Blog, b.Id, b.Title, Snip(b.Body), b.CreatedAt,
                Section: null, ItemId: b.Id, ActorUid: b.UserUID,
                ThumbnailMediaHash: b.CoverMediaHash, TargetOwnerUid: b.UserUID,
                OwnerIsNsfw: nsfwAuthors.Contains(b.UserUID),
                CommentCount: b.CommentCount, ViewCount: b.ViewCount));
        }
    }

    /// <summary>
    /// Gallery photos of followed users whose Gallery section sits at the Everyone tier -
    /// the same public gate the Following feed applies to chronicles. FeedRowKey "u"
    /// keeps profile rows distinct from shell-gallery photos on an identical sort tuple.
    /// </summary>
    private async Task CollectFollowingPhotosAsync(List<string> owners,
        FeedCursor? cursor, int perSource,
        List<SyncshellCommunityFeedItemDto> sink)
    {
        if (owners.Count == 0) return;
        var q = DbContext.UserProfileGalleryImages.AsNoTracking()
            .Where(g => owners.Contains(g.UserUID));
        q = ApplyFeedKeyset(q, cursor, SyncshellFeedItemKind.Photo,
            g => g.CreatedAt, g => g.Id);
        var rows = await q.OrderByDescending(g => g.CreatedAt)
            .ThenByDescending(g => g.Id).Take(perSource)
            .Select(g => new
            {
                g.Id, g.UserUID, g.Caption, g.FileName,
                g.ImageBase64, g.ImageMediaHash, g.CreatedAt,
            })
            .ToListAsync().ConfigureAwait(false);
        var nsfwOwners = await NsfwProfileOwnersAsync(
            rows.Select(g => g.UserUID).ToList()).ConfigureAwait(false);
        foreach (var g in rows)
        {
            sink.Add(new SyncshellCommunityFeedItemDto(
                string.Empty, null, null,
                SyncshellFeedItemKind.Photo, g.Id,
                string.IsNullOrWhiteSpace(g.Caption) ? "New photo" : g.Caption!,
                g.FileName, g.CreatedAt, FeedThumb(g.ImageBase64),
                Section: null, ItemId: g.Id, ActorUid: g.UserUID,
                TargetOwnerUid: g.UserUID,
                OwnerIsNsfw: nsfwOwners.Contains(g.UserUID),
                ThumbnailMediaHash: g.ImageMediaHash,
                FullMediaHash: g.ImageMediaHash,
                FeedRowKey: "u"));
        }
    }

    /// <summary>
    /// "For You" ranked top-N digest over member+followed community content and followed authors' blogs. Not paged -
    /// scoring needs the whole window. Score = (1 + engagement) x exp(-ageHours/48); followed authors get 1.5x.
    /// Activity rows never enter.
    /// </summary>
    [Authorize(Policy = "Identified")]
    public async Task<SyncshellCommunityFeedPageDto> UserGetForYouFeed(
        FeedPageRequestDto dto)
    {
        _logger.LogCall(SpheneHubLogger.Args(dto.Take));
        var take = Math.Clamp(dto.Take, 1, FeedPageSizeMax);
        var now = DateTime.UtcNow;

        var items = await CollectForYouCommunityAsync().ConfigureAwait(false);
        var authors = await FollowingAuthorUidsAsync().ConfigureAwait(false);
        var photoOwners = await FollowingPhotoOwnerUidsAsync().ConfigureAwait(false);
        var authorSet = authors.ToHashSet(StringComparer.Ordinal);
        await CollectFollowingBlogsAsync(authors, null, 20, now, items)
            .ConfigureAwait(false);
        await CollectFollowingPhotosAsync(photoOwners, null, 20, items)
            .ConfigureAwait(false);

        // A followed author's post can surface through both the related blog
        // collector and the followed-author slice - dedupe on content key. FeedRowKey
        // separates profile photos from shell-gallery photos on the same tuple.
        items = items.GroupBy(i => (i.Kind, i.ItemId ?? i.Id, i.FeedRowKey))
            .Select(g => g.First()).ToList();

        var names = await ResolveFeedActorNamesAsync(items).ConfigureAwait(false);
        items = items.Select(i => i.ActorUid != null
                && names.TryGetValue(i.ActorUid, out var n)
            ? i with { ActorDisplayName = n } : i).ToList();
        items = await FillFeedEngagementAsync(items).ConfigureAwait(false);

        var page = items.OrderByDescending(i => ForYouScore(i, now, authorSet))
            .ThenByDescending(i => i.TimestampUtc)
            .ThenBy(i => (int)i.Kind)
            .ThenByDescending(i => i.ItemId ?? i.Id)
            .Take(take).ToList();
        return new SyncshellCommunityFeedPageDto(page, null);
    }

    /// <summary>
    /// Community content candidates for For You - member+followed shells' news/events/photos and related authors' blogs,
    /// newest-bounded per source.
    /// </summary>
    private async Task<List<SyncshellCommunityFeedItemDto>> CollectForYouCommunityAsync()
    {
        const int perSource = 20;
        var gids = await DbContext.GroupPairs.AsNoTracking()
            .Where(gp => gp.GroupUserUID == UserUID)
            .Select(gp => gp.GroupGID).ToListAsync().ConfigureAwait(false);
        var followed = await FollowedNonMemberGidsAsync(gids).ConfigureAwait(false);
        var allGids = gids.Union(followed, StringComparer.Ordinal).ToList();

        var items = new List<SyncshellCommunityFeedItemDto>(perSource * 4);
        if (allGids.Count > 0)
        {
            var accents = await DbContext.SyncshellWelcomePages.AsNoTracking()
                .Where(w => allGids.Contains(w.GroupGID))
                .Select(w => new { w.GroupGID, w.AccentColor })
                .ToDictionaryAsync(w => w.GroupGID, w => w.AccentColor)
                .ConfigureAwait(false);
            var aliases = await DbContext.Groups.AsNoTracking()
                .Where(g => allGids.Contains(g.GID))
                .Select(g => new { g.GID, g.Alias })
                .ToDictionaryAsync(g => g.GID, g => g.Alias)
                .ConfigureAwait(false);

            var baseItems = (await CollectCommunityFeedItems(gids, accents,
                    aliases, null, perSource).ConfigureAwait(false))
                .Concat(await CollectFollowedFeedEventsAsync(followed, accents,
                    aliases, null, perSource).ConfigureAwait(false));
            foreach (var it in baseItems)
            {
                var section = it.Kind switch
                {
                    SyncshellFeedItemKind.News => SyncshellCommunitySection.News,
                    SyncshellFeedItemKind.Event => SyncshellCommunitySection.Events,
                    SyncshellFeedItemKind.Photo => SyncshellCommunitySection.Gallery,
                    _ => (SyncshellCommunitySection?)null,
                };
                items.Add(it with { Section = section, ItemId = it.Id });
            }
        }
        await CollectFeedBlogsAsync(gids, null, perSource, items).ConfigureAwait(false);
        return items;
    }

    /// <summary>
    /// Rank = (1 + engagement) x exp(-ageHours/48) x follow boost. ActivityUtc is the honest freshness anchor -
    /// a future StartUtc would fake recency.
    /// </summary>
    private static double ForYouScore(SyncshellCommunityFeedItemDto i,
        DateTime now, HashSet<string> followedAuthors)
    {
        var anchor = i.ActivityUtc ?? i.TimestampUtc;
        var ageHours = Math.Max(0d, (now - anchor).TotalHours);
        var engagement = 1d + 3d * (i.CommentCount ?? 0)
            + 2d * (i.ReactionCount ?? 0) + 0.1d * (i.ViewCount ?? 0);
        var boost = i.ActorUid != null && followedAuthors.Contains(i.ActorUid)
            ? 1.5d : 1d;
        return engagement * Math.Exp(-ageHours / 48d) * boost;
    }

    /// <summary>Engagement counts for one candidate - reactions + comments + views, honest counters only.</summary>
    private async Task<List<string>> FollowingAuthorUidsAsync()
    {
        var blocked = await CallerBlockSetAsync().ConfigureAwait(false);
        return await DbContext.UserFollows.AsNoTracking()
            .Where(f => f.FollowerUID == UserUID)
            .Join(DbContext.UserProfileData.AsNoTracking()
                .Where(p => p.PublicProfileOptIn && !p.ProfileDisabled && !p.FlaggedForReport
                    && (p.ProfileVisibility & (int)ProfileVisibility.HideBlog) == 0
                    && (p.ProfileAudience & (int)ProfileVisibility.HideBlog) != 0),
                f => f.TargetUID, p => p.UserUID, (f, p) => f.TargetUID)
            .Where(u => !blocked.Contains(u))
            .ToListAsync().ConfigureAwait(false);
    }

    /// <summary>
    /// Followed users whose Gallery section is Everyone-visible - the photo twin of
    /// <see cref="FollowingAuthorUidsAsync"/>. Following grants read of Everyone-tier content only.
    /// </summary>
    private async Task<List<string>> FollowingPhotoOwnerUidsAsync()
    {
        var blocked = await CallerBlockSetAsync().ConfigureAwait(false);
        return await DbContext.UserFollows.AsNoTracking()
            .Where(f => f.FollowerUID == UserUID)
            .Join(DbContext.UserProfileData.AsNoTracking()
                .Where(p => p.PublicProfileOptIn && !p.ProfileDisabled && !p.FlaggedForReport
                    && (p.ProfileVisibility & (int)ProfileVisibility.HideGallery) == 0
                    && (p.ProfileAudience & (int)ProfileVisibility.HideGallery) != 0),
                f => f.TargetUID, p => p.UserUID, (f, p) => f.TargetUID)
            .Where(u => !blocked.Contains(u))
            .ToListAsync().ConfigureAwait(false);
    }

    /// <summary>Which of the given uids carry an NSFW-flagged profile - one query for a page of emitted rows.</summary>
    private async Task<HashSet<string>> NsfwProfileOwnersAsync(IReadOnlyCollection<string> uids)
    {
        if (uids.Count == 0) return new HashSet<string>(StringComparer.Ordinal);
        return (await DbContext.UserProfileData.AsNoTracking()
            .Where(p => uids.Contains(p.UserUID) && p.IsNSFW)
            .Select(p => p.UserUID).ToListAsync().ConfigureAwait(false))
            .ToHashSet(StringComparer.Ordinal);
    }
}
