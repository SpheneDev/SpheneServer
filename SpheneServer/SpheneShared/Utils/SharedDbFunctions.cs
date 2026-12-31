using SpheneShared.Data;
using SpheneShared.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace SpheneShared.Utils;

public static class SharedDbFunctions
{
    public static async Task<(bool, string)> MigrateOrDeleteGroup(SpheneDbContext context, Group group, List<GroupPair> groupPairs, int maxGroupsByUser)
    {
        bool groupHasMigrated = false;
        string newOwner = string.Empty;
        foreach (var potentialNewOwner in groupPairs.OrderByDescending(p => p.IsModerator).ThenByDescending(p => p.IsPinned).ToList())
        {
            groupHasMigrated = await TryMigrateGroup(context, group, potentialNewOwner.GroupUserUID, maxGroupsByUser).ConfigureAwait(false);

            if (groupHasMigrated)
            {
                newOwner = potentialNewOwner.GroupUserUID;
                potentialNewOwner.IsPinned = true;
                potentialNewOwner.IsModerator = false;
                break;
            }
        }

        if (!groupHasMigrated)
        {
            context.GroupPairs.RemoveRange(groupPairs);
            context.Groups.Remove(group);
        }

        return (groupHasMigrated, newOwner);
    }

    public static async Task PurgeUser(ILogger _logger, User user, SpheneDbContext dbContext, int maxGroupsByUser)
    {
        _logger.LogInformation("Purging user: {uid}", user.UID);

        var secondaryUsers = await dbContext.Auth.Include(u => u.User)
            .Where(u => u.PrimaryUserUID == user.UID).Select(c => c.User).ToListAsync().ConfigureAwait(false);

        foreach (var secondaryUser in secondaryUsers)
        {
            await PurgeUser(_logger, secondaryUser, dbContext, maxGroupsByUser).ConfigureAwait(false);
        }

        var lodestone = dbContext.LodeStoneAuth.SingleOrDefault(a => a.User.UID == user.UID);

        var userProfileData = await dbContext.UserProfileData.SingleOrDefaultAsync(u => u.UserUID == user.UID).ConfigureAwait(false);

        if (lodestone != null)
        {
            dbContext.Remove(lodestone);
        }

        if (userProfileData != null)
        {
            dbContext.Remove(userProfileData);
        }

        var auth = dbContext.Auth.Single(a => a.UserUID == user.UID);

        // file_caches + community_media are hash-keyed shared tables: identical bytes
        // from different users collapse into ONE row keyed by content hash, with
        // UploaderUID recording the first uploader only. Deleting them here would
        // break every other user still referencing the same hash. Their lifecycle is
        // owned by the retention sweepers and the media reference GC instead.

        // Personal content without a Users foreign key - blogs, galleries and the media
        // bindings must go with the account; views/likes are removed explicitly so the
        // purge does not depend on database-level cascade emulation.
        var userBlogPosts = await dbContext.UserProfileBlogPosts.Where(b => b.UserUID == user.UID).ToListAsync().ConfigureAwait(false);
        var userPostIds = userBlogPosts.Select(b => b.Id).ToList();
        var userBlogViews = await dbContext.UserProfileBlogPostViews.Where(v => v.ViewerUID == user.UID || userPostIds.Contains(v.PostId)).ToListAsync().ConfigureAwait(false);
        dbContext.UserProfileBlogPostViews.RemoveRange(userBlogViews);
        dbContext.UserProfileBlogPosts.RemoveRange(userBlogPosts);
        var userGalleryImages = await dbContext.UserProfileGalleryImages.Where(g => g.UserUID == user.UID).ToListAsync().ConfigureAwait(false);
        var userImageIds = userGalleryImages.Select(g => g.Id).ToList();
        var userGalleryLikes = await dbContext.UserProfileGalleryImageLikes.Where(l => l.LikerUID == user.UID || userImageIds.Contains(l.ImageId)).ToListAsync().ConfigureAwait(false);
        dbContext.UserProfileGalleryImageLikes.RemoveRange(userGalleryLikes);
        dbContext.UserProfileGalleryImages.RemoveRange(userGalleryImages);
        var userGalleryAlbums = await dbContext.UserProfileGalleryAlbums.Where(a => a.UserUID == user.UID).ToListAsync().ConfigureAwait(false);
        dbContext.UserProfileGalleryAlbums.RemoveRange(userGalleryAlbums);

        // Personal relation/state rows - blocks, favorites, permission queries and pending
        // transfers are meaningless once either side is gone.
        var userBlocks = await dbContext.UserBlocks.Where(b => b.UserUID == user.UID || b.BlockedUserUID == user.UID).ToListAsync().ConfigureAwait(false);
        dbContext.UserBlocks.RemoveRange(userBlocks);
        var userFavorites = await dbContext.SyncshellFavorites.Where(f => f.UserUID == user.UID).ToListAsync().ConfigureAwait(false);
        dbContext.SyncshellFavorites.RemoveRange(userFavorites);
        var userTransfers = await dbContext.PendingFileTransfers.Where(t => t.SenderUID == user.UID || t.RecipientUID == user.UID).ToListAsync().ConfigureAwait(false);
        dbContext.PendingFileTransfers.RemoveRange(userTransfers);
        var userStaffRoles = await dbContext.SyncshellCommunityStaffAssignments.Where(a => a.UserUID == user.UID).ToListAsync().ConfigureAwait(false);
        dbContext.SyncshellCommunityStaffAssignments.RemoveRange(userStaffRoles);
        var actorNotifications = await dbContext.UserNotifications.Where(n => n.ActorUID == user.UID).ToListAsync().ConfigureAwait(false);
        dbContext.UserNotifications.RemoveRange(actorNotifications);

        // Chat messages + their ciphers (cascade via message) and share/download history.
        var userMessages = await dbContext.ChatMessages.Where(m => m.SenderUID == user.UID || m.RecipientUID == user.UID).ToListAsync().ConfigureAwait(false);
        dbContext.ChatMessages.RemoveRange(userMessages);
        var userModDownloads = await dbContext.ModDownloadHistory.Where(h => h.UserUID == user.UID).ToListAsync().ConfigureAwait(false);
        dbContext.ModDownloadHistory.RemoveRange(userModDownloads);
        var userModShares = await dbContext.ModShareHistory.Where(h => h.SenderUID == user.UID || h.RecipientUID == user.UID).ToListAsync().ConfigureAwait(false);
        dbContext.ModShareHistory.RemoveRange(userModShares);

        var ownPairData = dbContext.ClientPairs.Where(u => u.User.UID == user.UID).ToList();
        dbContext.ClientPairs.RemoveRange(ownPairData);
        var otherPairData = dbContext.ClientPairs.Include(u => u.User)
            .Where(u => u.OtherUser.UID == user.UID).ToList();
        dbContext.ClientPairs.RemoveRange(otherPairData);

        var userJoinedGroups = await dbContext.GroupPairs.Include(g => g.Group).Where(u => u.GroupUserUID == user.UID).ToListAsync().ConfigureAwait(false);

        foreach (var userGroupPair in userJoinedGroups)
        {
            bool ownerHasLeft = string.Equals(userGroupPair.Group.OwnerUID, user.UID, StringComparison.Ordinal);

            if (ownerHasLeft)
            {
                var groupPairs = await dbContext.GroupPairs.Where(g => g.GroupGID == userGroupPair.GroupGID && g.GroupUserUID != user.UID).ToListAsync().ConfigureAwait(false);

                if (!groupPairs.Any())
                {
                    _logger.LogInformation("Group {gid} has no new owner, deleting", userGroupPair.GroupGID);
                    dbContext.Groups.Remove(userGroupPair.Group);
                }
                else
                {
                    _ = await MigrateOrDeleteGroup(dbContext, userGroupPair.Group, groupPairs, maxGroupsByUser).ConfigureAwait(false);
                }
            }

            dbContext.GroupPairs.Remove(userGroupPair);
        }

        var defaultPermissions = await dbContext.UserDefaultPreferredPermissions.Where(u => u.UserUID == user.UID).ToListAsync().ConfigureAwait(false);
        var groupPermissions = await dbContext.GroupPairPreferredPermissions.Where(u => u.UserUID == user.UID).ToListAsync().ConfigureAwait(false);
        var individualPermissions = await dbContext.Permissions.Where(u => u.UserUID == user.UID || u.OtherUserUID == user.UID).ToListAsync().ConfigureAwait(false);
        var bannedinGroups = await dbContext.GroupBans.Where(u => u.BannedUserUID == user.UID).ToListAsync().ConfigureAwait(false);
        var hasBannedInGroups = await dbContext.GroupBans.Where(u => u.BannedByUID == user.UID).ToListAsync().ConfigureAwait(false);

        dbContext.GroupPairPreferredPermissions.RemoveRange(groupPermissions);
        dbContext.UserDefaultPreferredPermissions.RemoveRange(defaultPermissions);
        dbContext.Permissions.RemoveRange(individualPermissions);
        dbContext.GroupBans.RemoveRange(bannedinGroups);
        dbContext.GroupBans.RemoveRange(hasBannedInGroups);

        _logger.LogInformation("User purged: {uid}", user.UID);

        dbContext.Auth.Remove(auth);
        dbContext.Users.Remove(user);

        await dbContext.SaveChangesAsync().ConfigureAwait(false);
    }

    private static async Task<bool> TryMigrateGroup(SpheneDbContext context, Group group, string potentialNewOwnerUid, int maxGroupsByUser)
    {
        // Don't migrate system-owned public syncshells
        if (string.Equals(group.OwnerUID, PublicCitySyncshellIdentity.SystemUserUID, StringComparison.Ordinal))
        {
            return false;
        }

        var newOwnerOwnedGroups = await context.Groups.CountAsync(g => g.OwnerUID == potentialNewOwnerUid).ConfigureAwait(false);
        if (newOwnerOwnedGroups >= maxGroupsByUser)
        {
            return false;
        }
        group.OwnerUID = potentialNewOwnerUid;
        await context.SaveChangesAsync().ConfigureAwait(false);
        return true;
    }
}

/// <summary>Identity markers shared by the generated public city syncshells.</summary>
public static class PublicCitySyncshellIdentity
{
    public const string SystemUserUID = "SYS_PUBSN";
    public const string GroupGidPrefix = "PUB";

    /// <summary>Returns whether a group is one of the system-generated public city syncshells.</summary>
    public static bool IsPublicCityGroup(Group group)
    {
        return group is not null
            && string.Equals(group.OwnerUID, SystemUserUID, StringComparison.Ordinal)
            && group.GID.StartsWith(GroupGidPrefix, StringComparison.Ordinal);
    }
}
