using SpheneShared.Models;
using Microsoft.EntityFrameworkCore;
using SpheneServer.Utils;
using SpheneShared.Utils;
using Sphene.API.Data;
using Sphene.API.Data.Enum;
using Sphene.API.Dto.Group;
using Sphene.API.Dto.User;
using SpheneShared.Metrics;
using Microsoft.AspNetCore.SignalR;

namespace SpheneServer.Hubs;

public partial class SpheneHub
{
    public string UserCharaIdent => Context.User?.Claims?.SingleOrDefault(c => string.Equals(c.Type, SpheneClaimTypes.CharaIdent, StringComparison.Ordinal))?.Value ?? throw new Exception("No Chara Ident in Claims");

    public string UserUID => Context.User?.Claims?.SingleOrDefault(c => string.Equals(c.Type, SpheneClaimTypes.Uid, StringComparison.Ordinal))?.Value ?? throw new Exception("No UID in Claims");

    public string Continent => Context.User?.Claims?.SingleOrDefault(c => string.Equals(c.Type, SpheneClaimTypes.Continent, StringComparison.Ordinal))?.Value ?? "UNK";

    private async Task DeleteUser(User user)
    {
        var ownPairData = await DbContext.ClientPairs.Where(u => u.User.UID == user.UID).ToListAsync().ConfigureAwait(false);
        var auth = await DbContext.Auth.SingleAsync(u => u.UserUID == user.UID).ConfigureAwait(false);
        var lodestone = await DbContext.LodeStoneAuth.SingleOrDefaultAsync(a => a.User.UID == user.UID).ConfigureAwait(false);
        var groupPairs = await DbContext.GroupPairs.Where(g => g.GroupUserUID == user.UID).ToListAsync().ConfigureAwait(false);
        var userProfileData = await DbContext.UserProfileData.SingleOrDefaultAsync(u => u.UserUID == user.UID).ConfigureAwait(false);
        var defaultpermissions = await DbContext.UserDefaultPreferredPermissions.SingleOrDefaultAsync(u => u.UserUID == user.UID).ConfigureAwait(false);
        var groupPermissions = await DbContext.GroupPairPreferredPermissions.Where(u => u.UserUID == user.UID).ToListAsync().ConfigureAwait(false);
        var individualPermissions = await DbContext.Permissions.Where(u => u.UserUID == user.UID || u.OtherUserUID == user.UID).ToListAsync().ConfigureAwait(false);
        var bannedEntries = await DbContext.GroupBans.Where(u => u.BannedUserUID == user.UID).ToListAsync().ConfigureAwait(false);

        if (lodestone != null)
        {
            DbContext.Remove(lodestone);
        }

        if (userProfileData != null)
        {
            DbContext.Remove(userProfileData);
        }

        // Wait briefly for uploaded files to be removed by the file service; bound the
        // wait so a stuck file row cannot hang the hub call past the 30s filter timeout.
        for (var attempt = 0; attempt < 20; attempt++)
        {
            if (!await DbContext.Files.AnyAsync(f => f.Uploader == user).ConfigureAwait(false)) break;
            await Task.Delay(1000).ConfigureAwait(false);
        }

        DbContext.ClientPairs.RemoveRange(ownPairData);
        var otherPairData = await DbContext.ClientPairs.Include(u => u.User)
            .Where(u => u.OtherUser.UID == user.UID).AsNoTracking().ToListAsync().ConfigureAwait(false);
        foreach (var pair in otherPairData)
        {
            await Clients.User(pair.UserUID).Client_UserRemoveClientPair(new(user.ToUserData())).ConfigureAwait(false);
        }

        foreach (var pair in groupPairs)
        {
            await UserLeaveGroup(new GroupDto(new GroupData(pair.GroupGID)), user.UID).ConfigureAwait(false);
        }

        if (defaultpermissions != null)
        {
            DbContext.UserDefaultPreferredPermissions.Remove(defaultpermissions);
        }
        DbContext.GroupPairPreferredPermissions.RemoveRange(groupPermissions);
        DbContext.Permissions.RemoveRange(individualPermissions);
        DbContext.GroupBans.RemoveRange(bannedEntries);

        _SpheneMetrics.IncCounter(MetricsAPI.CounterUsersRegisteredDeleted, 1);

        DbContext.ClientPairs.RemoveRange(otherPairData);
        DbContext.Users.Remove(user);
        DbContext.Auth.Remove(auth);
        await DbContext.SaveChangesAsync().ConfigureAwait(false);
    }

    private async Task<List<string>> GetAllPairedUnpausedUsers(string? uid = null)
    {
        uid ??= UserUID;

        return (await GetSyncedUnpausedOnlinePairs(uid).ConfigureAwait(false));
    }

    private async Task<Dictionary<string, string>> GetOnlineUsers(List<string> uids)
    {
        var result = await _redis.GetAllAsync<string>(uids.Select(u => "UID:" + u).ToHashSet(StringComparer.Ordinal)).ConfigureAwait(false);
        var online = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var uid in uids)
        {
            if (!result.TryGetValue("UID:" + uid, out var ident) || string.IsNullOrEmpty(ident))
            {
                continue;
            }
            if (!_userConnections.ContainsKey(uid))
            {
                continue;
            }
            online[uid] = ident;
        }
        return online;
    }

    // Same as GetOnlineUsers but without the local-connection filter: presence on any
    // shard counts, matching what sequential GetUserIdent lookups used to answer.
    private async Task<Dictionary<string, string>> GetOnlineIdents(List<string> uids)
    {
        var result = await _redis.GetAllAsync<string>(uids.Select(u => "UID:" + u).ToHashSet(StringComparer.Ordinal)).ConfigureAwait(false);
        var online = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var uid in uids)
        {
            if (result.TryGetValue("UID:" + uid, out var ident) && !string.IsNullOrEmpty(ident))
            {
                online[uid] = ident;
            }
        }
        return online;
    }

    private async Task<string> GetUserIdent(string uid)
    {
        if (string.IsNullOrEmpty(uid)) return string.Empty;
        return await _redis.GetAsync<string>("UID:" + uid).ConfigureAwait(false);
    }

    private string GposeStateKey => $"GposeState:{UserUID}";

    private static string GposeStateKeyFor(string uid) => $"GposeState:{uid}";

    private async Task<OnlineUserIdentDto> CreateOnlineIdentDtoAsync(UserData user, string ident)
    {
        var gposeFlag = await _redis.GetAsync<string>(GposeStateKeyFor(user.UID)).ConfigureAwait(false);
        return new(user, ident, GetKnownClientVersion(user.UID), string.Equals(gposeFlag, "1", StringComparison.Ordinal));
    }

    private async Task<HashSet<string>> GetUsersInGpose(IEnumerable<string> uids)
    {
        var uidList = uids.ToList();
        var states = await _redis.GetAllAsync<string>(uidList.Select(GposeStateKeyFor).ToHashSet(StringComparer.Ordinal)).ConfigureAwait(false);
        var gposed = new HashSet<string>(StringComparer.Ordinal);
        foreach (var uid in uidList)
        {
            if (states.TryGetValue(GposeStateKeyFor(uid), out var flag) && string.Equals(flag, "1", StringComparison.Ordinal))
                gposed.Add(uid);
        }
        return gposed;
    }

    private async Task RemoveUserFromRedis()
    {
        await _redis.RemoveAsync("UID:" + UserUID, StackExchange.Redis.CommandFlags.FireAndForget).ConfigureAwait(false);
        await _redis.RemoveAsync(GposeStateKey, StackExchange.Redis.CommandFlags.FireAndForget).ConfigureAwait(false);
        await _redis.Database.SortedSetRemoveAsync(OnlinePresence.OnlineUidsKey, UserUID, StackExchange.Redis.CommandFlags.FireAndForget).ConfigureAwait(false);
    }

    private async Task SendGroupDeletedToAll(List<GroupPair> groupUsers)
    {
        var onlineUsers = await GetOnlineIdents(groupUsers.Select(g => g.GroupUserUID).ToList()).ConfigureAwait(false);
        foreach (var pair in groupUsers)
        {
            var pairIdent = onlineUsers.GetValueOrDefault(pair.GroupUserUID);
            if (string.IsNullOrEmpty(pairIdent)) continue;

            var pairInfo = await GetAllPairInfo(pair.GroupUserUID).ConfigureAwait(false);

            foreach (var groupUserPair in groupUsers.Where(g => !string.Equals(g.GroupUserUID, pair.GroupUserUID, StringComparison.Ordinal)))
            {
                await UserGroupLeave(groupUserPair, onlineUsers, pairInfo, pair.GroupUserUID).ConfigureAwait(false);
            }
        }
    }

    private async Task<List<string>> SendOfflineToAllPairedUsers()
    {
        var usersToSendDataTo = await GetAllPairedUnpausedUsers().ConfigureAwait(false);
        var self = await DbContext.Users.AsNoTracking().SingleAsync(u => u.UID == UserUID).ConfigureAwait(false);
        await Clients.Users(usersToSendDataTo).Client_UserSendOffline(new(self.ToUserData())).ConfigureAwait(false);

        return usersToSendDataTo;
    }

    private async Task<List<string>> SendOnlineToAllPairedUsers()
    {
        var usersToSendDataTo = await GetAllPairedUnpausedUsers().ConfigureAwait(false);
        var self = await DbContext.Users.AsNoTracking().SingleAsync(u => u.UID == UserUID).ConfigureAwait(false);
        await Clients.Users(usersToSendDataTo).Client_UserSendOnline(await CreateOnlineIdentDtoAsync(self.ToUserData(), UserCharaIdent).ConfigureAwait(false)).ConfigureAwait(false);

        return usersToSendDataTo;
    }

    private async Task<(bool IsValid, Group ReferredGroup)> TryValidateGroupModeratorOrOwner(string gid)
    {
        var isOwnerResult = await TryValidateOwner(gid).ConfigureAwait(false);
        if (isOwnerResult.isValid) return (true, isOwnerResult.ReferredGroup);

        if (isOwnerResult.ReferredGroup == null) return (false, null);

        var groupPairSelf = await DbContext.GroupPairs.SingleOrDefaultAsync(g => g.GroupGID == gid && g.GroupUserUID == UserUID).ConfigureAwait(false);
        if (groupPairSelf == null || !groupPairSelf.IsModerator) return (false, null);

        return (true, isOwnerResult.ReferredGroup);
    }

    private async Task<(bool isValid, Group ReferredGroup)> TryValidateOwner(string gid)
    {
        var group = await DbContext.Groups.Include(g => g.Owner).SingleOrDefaultAsync(g => g.GID == gid).ConfigureAwait(false);
        if (group == null) return (false, null);

        return (string.Equals(group.OwnerUID, UserUID, StringComparison.Ordinal), group);
    }

    private async Task<(bool IsValid, GroupPair ReferredPair)> TryValidateUserInGroup(string gid, string? uid = null)
    {
        uid ??= UserUID;

        var groupPair = await DbContext.GroupPairs.Include(c => c.GroupUser)
            .SingleOrDefaultAsync(g => g.GroupGID == gid && (g.GroupUserUID == uid || g.GroupUser.Alias == uid)).ConfigureAwait(false);
        if (groupPair == null) return (false, null);

        return (true, groupPair);
    }

    /// <summary>
    /// Combined capability bits from the caller's staff-role assignments in
    /// <paramref name="gid"/> - a member may hold several jobs, their flags union.
    /// </summary>
    private async Task<long> GetStaffPermissionBits(string gid, string uid)
    {
        var rolePerms = await DbContext.SyncshellCommunityStaffAssignments
            .Where(a => a.GroupGID == gid && a.UserUID == uid)
            .Join(DbContext.SyncshellCommunityStaffRoles.Where(r => r.GroupGID == gid),
                a => a.RoleId, r => r.Id, (a, r) => r.Permissions)
            .ToListAsync().ConfigureAwait(false);
        var bits = 0L;
        foreach (var p in rolePerms)
        {
            bits |= p;
        }
        return bits;
    }

    /// <summary>
    /// Moderator/owner gate OR an assigned staff role granting
    /// <paramref name="required"/> - this is how an owner delegates single
    /// community duties (events, news, gallery, page) without moderation powers.
    /// </summary>
    private async Task<bool> HasCommunityRights(string gid, SyncshellStaffPermission required)
    {
        var (hasRights, _) = await TryValidateGroupModeratorOrOwner(gid).ConfigureAwait(false);
        if (hasRights) return true;
        return (await GetStaffPermissionBits(gid, UserUID).ConfigureAwait(false) & (long)required) != 0;
    }

    /// <summary>Moderator/owner or holder of any assigned staff role - the
    /// "staff" side of gallery audiences (staff always see restricted items).</summary>
    private async Task<bool> IsCommunityStaff(string gid)
    {
        var (hasRights, _) = await TryValidateGroupModeratorOrOwner(gid).ConfigureAwait(false);
        return hasRights
            || (await GetStaffPermissionBits(gid, UserUID).ConfigureAwait(false)) != 0;
    }

    /// <summary>Owner or a staff role carrying ManageRoles - the delegation gate.</summary>
    private async Task<bool> CanManageStaffRoles(string gid)
    {
        var (isOwner, _) = await TryValidateOwner(gid).ConfigureAwait(false);
        if (isOwner) return true;
        return (await GetStaffPermissionBits(gid, UserUID).ConfigureAwait(false)
            & (long)SyncshellStaffPermission.ManageRoles) != 0;
    }

    private async Task UpdateUserOnRedis()
    {
        var expiry = DateTimeOffset.UtcNow.AddSeconds(OnlinePresence.PresenceScoreLifetimeSeconds).ToUnixTimeSeconds();
        await Task.WhenAll(
            _redis.AddAsync(OnlinePresence.UidKeyPrefix + UserUID, UserCharaIdent, TimeSpan.FromSeconds(60), StackExchange.Redis.When.Always, StackExchange.Redis.CommandFlags.FireAndForget),
            _redis.Database.SortedSetAddAsync(OnlinePresence.OnlineUidsKey, UserUID, expiry, StackExchange.Redis.CommandFlags.FireAndForget)).ConfigureAwait(false);
    }

    private async Task UserGroupLeave(GroupPair groupUserPair, Dictionary<string, string> onlineUsers, Dictionary<string, UserInfo> allUserPairs, string? uid = null)
    {
        uid ??= UserUID;
        if (!allUserPairs.TryGetValue(groupUserPair.GroupUserUID, out var info) || !info.IsSynced)
        {
            if (onlineUsers.TryGetValue(groupUserPair.GroupUserUID, out var groupUserIdent) && !string.IsNullOrEmpty(groupUserIdent))
            {
                await Clients.User(uid).Client_UserSendOffline(new(new(groupUserPair.GroupUserUID))).ConfigureAwait(false);
                await Clients.User(groupUserPair.GroupUserUID).Client_UserSendOffline(new(new(uid))).ConfigureAwait(false);
            }
        }
    }

    /// <summary>
    /// Area-bound membership is presence-based: when the user's last connection drops,
    /// the membership ends with it. Regular members are removed through the standard
    /// leave pipeline so member notifications, allowance cleanup and pairing teardown
    /// stay identical to a manual leave. Owner, moderator, pinned and assigned-staff
    /// rows are role memberships rather than presence memberships and survive offline
    /// periods - mirroring the exemptions of the client-side area auto-leave.
    /// </summary>
    private async Task RemoveUserFromAreaBoundSyncshellsOnOfflineAsync(string userUid)
    {
        System.Collections.Generic.List<GroupPair> areaMemberships;
        try
        {
            areaMemberships = await DbContext.GroupPairs
                .Where(p => p.GroupUserUID == userUid)
                .Join(DbContext.AreaBoundSyncshells,
                    p => p.GroupGID,
                    a => a.GroupGID,
                    (p, a) => p)
                .ToListAsync().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            // A failure here must never take the remaining disconnect teardown
            // (file cleanup, acknowledgment pruning) down with it.
            _logger.LogCallWarning(SpheneHubLogger.Args("Area-bound offline removal query failed", userUid, ex.Message));
            return;
        }

        foreach (var membership in areaMemberships)
        {
            try
            {
                if (membership.IsModerator || membership.IsPinned) continue;

                var group = await DbContext.Groups.AsNoTracking()
                    .SingleOrDefaultAsync(g => g.GID == membership.GroupGID).ConfigureAwait(false);
                if (group == null) continue;
                if (string.Equals(group.OwnerUID, userUid, StringComparison.Ordinal)) continue;

                var isAssignedStaff = await DbContext.SyncshellCommunityStaffAssignments
                    .AnyAsync(s => s.GroupGID == membership.GroupGID && s.UserUID == userUid).ConfigureAwait(false);
                if (isAssignedStaff) continue;

                _logger.LogInfo("removing offline user {uid} from area-bound syncshell {gid}", userUid, membership.GroupGID);
                await UserLeaveGroup(new GroupDto(new GroupData(membership.GroupGID)), userUid).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _logger.LogCallWarning(SpheneHubLogger.Args("Area-bound offline removal failed", membership.GroupGID, ex.Message));
            }
        }
    }

    private async Task UserLeaveGroup(GroupDto dto, string userUid)
    {
        _logger.LogCall(SpheneHubLogger.Args(dto));

        var (exists, groupPair) = await TryValidateUserInGroup(dto.Group.GID, userUid).ConfigureAwait(false);
        if (!exists) return;

        var group = await DbContext.Groups.SingleOrDefaultAsync(g => g.GID == dto.Group.GID).ConfigureAwait(false);

        var groupPairs = await DbContext.GroupPairs.Where(p => p.GroupGID == group.GID).ToListAsync().ConfigureAwait(false);
        var groupPairsWithoutSelf = groupPairs.Where(p => !string.Equals(p.GroupUserUID, userUid, StringComparison.Ordinal)).ToList();

        DbContext.GroupPairs.Remove(groupPair);
        await DbContext.SaveChangesAsync().ConfigureAwait(false);

        await Clients.User(userUid).Client_GroupDelete(new GroupDto(group.ToGroupData())).ConfigureAwait(false);

        bool ownerHasLeft = string.Equals(group.OwnerUID, userUid, StringComparison.Ordinal);
        if (ownerHasLeft)
        {
            if (!groupPairsWithoutSelf.Any())
            {
                _logger.LogInfo("deleted group {gid} (owner left, no members remaining)", dto.Group.GID);

                DbContext.Groups.Remove(group);
            }
            else
            {
                var groupHasMigrated = await SharedDbFunctions.MigrateOrDeleteGroup(DbContext, group, groupPairsWithoutSelf, _maxExistingGroupsByUser).ConfigureAwait(false);

                if (groupHasMigrated.Item1)
                {
                    _logger.LogInfo("migrated group {gid} to new owner {newOwner}", dto.Group.GID, groupHasMigrated.Item2);

                    var user = await DbContext.Users.SingleAsync(u => u.UID == groupHasMigrated.Item2).ConfigureAwait(false);

                    await Clients.Users(groupPairsWithoutSelf.Select(p => p.GroupUserUID)).Client_GroupSendInfo(new GroupInfoDto(group.ToGroupData(),
                        user.ToUserData(), group.ToEnum())).ConfigureAwait(false);
                }
                else
                {
                    _logger.LogInfo("deleted group {gid} (owner left, no eligible successor)", dto.Group.GID);

                    await Clients.Users(groupPairsWithoutSelf.Select(p => p.GroupUserUID)).Client_GroupDelete(dto).ConfigureAwait(false);

                    await SendGroupDeletedToAll(groupPairs).ConfigureAwait(false);

                    return;
                }
            }
        }

        var sharedData = await DbContext.CharaDataAllowances.Where(u => u.AllowedGroup != null && u.AllowedGroupGID == dto.GID && u.ParentUploaderUID == userUid).ToListAsync().ConfigureAwait(false);
        DbContext.CharaDataAllowances.RemoveRange(sharedData);

        await DbContext.SaveChangesAsync().ConfigureAwait(false);

        _logger.LogCall(SpheneHubLogger.Args(dto, "Success"));

        await Clients.Users(groupPairsWithoutSelf.Select(p => p.GroupUserUID)).Client_GroupPairLeft(new GroupPairDto(dto.Group, groupPair.GroupUser.ToUserData())).ConfigureAwait(false);

        var onlineUsers = await GetOnlineIdents(groupPairsWithoutSelf.Select(p => p.GroupUserUID).ToList()).ConfigureAwait(false);

        var pairs = await GetAllPairInfo(userUid).ConfigureAwait(false);

        foreach (var groupUserPair in groupPairsWithoutSelf)
        {
            await UserGroupLeave(groupUserPair, onlineUsers, pairs, userUid).ConfigureAwait(false);
        }
    }

    private async Task<UserInfo?> GetPairInfo(string uid, string otheruid)
    {
        var clientPairs = from cp in DbContext.ClientPairs.AsNoTracking().Where(u => u.UserUID == uid && u.OtherUserUID == otheruid)
                          join cp2 in DbContext.ClientPairs.AsNoTracking().Where(u => u.OtherUserUID == uid && u.UserUID == otheruid)
                          on new
                          {
                              UserUID = cp.UserUID,
                              OtherUserUID = cp.OtherUserUID
                          }
                          equals new
                          {
                              UserUID = cp2.OtherUserUID,
                              OtherUserUID = cp2.UserUID
                          } into joined
                          from c in joined.DefaultIfEmpty()
                          where cp.UserUID == uid
                          select new
                          {
                              UserUID = cp.UserUID,
                              OtherUserUID = cp.OtherUserUID,
                              Gid = string.Empty,
                              Synced = c != null,
                              IsOutgoingIndividualPair = true
                          };


        var groupPairs = from gp in DbContext.GroupPairs.AsNoTracking().Where(u => u.GroupUserUID == uid)
                         join gp2 in DbContext.GroupPairs.AsNoTracking().Where(u => u.GroupUserUID == otheruid)
                         on new
                         {
                             GID = gp.GroupGID
                         }
                         equals new
                         {
                             GID = gp2.GroupGID
                         }
                         where gp.GroupUserUID == uid
                         select new
                         {
                             UserUID = gp.GroupUserUID,
                             OtherUserUID = gp2.GroupUserUID,
                             Gid = Convert.ToString(gp2.GroupGID),
                             Synced = true,
                             IsOutgoingIndividualPair = false
                         };

        var allPairs = clientPairs.Concat(groupPairs);

        var result = from user in allPairs
                     join u in DbContext.Users.AsNoTracking() on user.OtherUserUID equals u.UID
                     join o in DbContext.Permissions.AsNoTracking().Where(u => u.UserUID == uid)
                        on new { UserUID = user.UserUID, OtherUserUID = user.OtherUserUID }
                        equals new { UserUID = o.UserUID, OtherUserUID = o.OtherUserUID }
                        into ownperms
                     from ownperm in ownperms.DefaultIfEmpty()
                     join p in DbContext.Permissions.AsNoTracking().Where(u => u.OtherUserUID == uid)
                        on new { UserUID = user.OtherUserUID, OtherUserUID = user.UserUID }
                        equals new { UserUID = p.UserUID, OtherUserUID = p.OtherUserUID }
                        into otherperms
                     from otherperm in otherperms.DefaultIfEmpty()
                     where user.UserUID == uid
                        && u.UID == user.OtherUserUID
                        && ownperm.UserUID == user.UserUID && ownperm.OtherUserUID == user.OtherUserUID
                        && (otherperm == null || (otherperm.OtherUserUID == user.UserUID && otherperm.UserUID == user.OtherUserUID))
                     select new
                     {
                         UserUID = user.UserUID,
                         OtherUserUID = user.OtherUserUID,
                         OtherUserAlias = u.Alias,
                         OtherUserIsSupporter = u.IsSupporter,
                         OtherUserTrialStart = u.SupporterTrialStartUtc,
                         OtherUserDisplayName = u.DisplayName,
                         GID = user.Gid,
                         Synced = user.Synced,
                         OwnPermissions = ownperm,
                         OtherPermissions = otherperm,
                         IsOutgoingIndividualPair = user.IsOutgoingIndividualPair
                     };

        var resultList = await result.AsNoTracking().ToListAsync().ConfigureAwait(false);

        if (!resultList.Any()) return null;

        var groups = resultList.Select(g => g.GID).ToList();
        return new UserInfo(resultList[0].OtherUserAlias,
            resultList.SingleOrDefault(p => string.IsNullOrEmpty(p.GID))?.Synced ?? false,
            resultList.Max(p => p.Synced),
            resultList.Select(p => string.IsNullOrEmpty(p.GID) ? Constants.IndividualKeyword : p.GID).ToList(),
            resultList[0].OwnPermissions,
            resultList[0].OtherPermissions,
            resultList.Any(p => string.IsNullOrEmpty(p.GID) && p.IsOutgoingIndividualPair),
            Utils.Extensions.IsSupporterEffective(resultList[0].OtherUserIsSupporter,
                resultList[0].OtherUserTrialStart),
            resultList[0].OtherUserDisplayName);
    }

    private async Task<Dictionary<string, UserInfo>> GetAllPairInfo(string uid)
    {
        var clientPairs = from cp in DbContext.ClientPairs.AsNoTracking().Where(u => u.UserUID == uid)
                          join cp2 in DbContext.ClientPairs.AsNoTracking().Where(u => u.OtherUserUID == uid)
                          on new
                          {
                              UserUID = cp.UserUID,
                              OtherUserUID = cp.OtherUserUID
                          }
                          equals new
                          {
                              UserUID = cp2.OtherUserUID,
                              OtherUserUID = cp2.UserUID
                          } into joined
                          from c in joined.DefaultIfEmpty()
                          where cp.UserUID == uid
                          select new
                          {
                              UserUID = cp.UserUID,
                              OtherUserUID = cp.OtherUserUID,
                              Gid = string.Empty,
                              Synced = c != null,
                              IsOutgoingIndividualPair = true
                          };

        var incomingClientPairs = from cp in DbContext.ClientPairs.AsNoTracking().Where(u => u.OtherUserUID == uid)
                                  join cp2 in DbContext.ClientPairs.AsNoTracking().Where(u => u.UserUID == uid)
                                  on new
                                  {
                                      UserUID = cp.UserUID,
                                      OtherUserUID = cp.OtherUserUID
                                  }
                                  equals new
                                  {
                                      UserUID = cp2.OtherUserUID,
                                      OtherUserUID = cp2.UserUID
                                  } into joined
                                  from c in joined.DefaultIfEmpty()
                                  where cp.OtherUserUID == uid && c == null
                                  select new
                                  {
                                      UserUID = uid,
                                      OtherUserUID = cp.UserUID,
                                      Gid = string.Empty,
                                      Synced = false,
                                      IsOutgoingIndividualPair = false
                                  };


        var groupPairs = from gp in DbContext.GroupPairs.AsNoTracking().Where(u => u.GroupUserUID == uid)
                         join gp2 in DbContext.GroupPairs.AsNoTracking().Where(u => u.GroupUserUID != uid)
                         on new
                         {
                             GID = gp.GroupGID
                         }
                         equals new
                         {
                             GID = gp2.GroupGID
                         }
                         select new
                         {
                             UserUID = gp.GroupUserUID,
                             OtherUserUID = gp2.GroupUserUID,
                             Gid = Convert.ToString(gp2.GroupGID),
                             Synced = true,
                             IsOutgoingIndividualPair = false
                         };

        var allPairs = clientPairs.Concat(incomingClientPairs).Concat(groupPairs);

        var result = from user in allPairs
                     join u in DbContext.Users.AsNoTracking() on user.OtherUserUID equals u.UID
                     join o in DbContext.Permissions.AsNoTracking().Where(u => u.UserUID == uid)
                        on new { UserUID = user.UserUID, OtherUserUID = user.OtherUserUID }
                        equals new { UserUID = o.UserUID, OtherUserUID = o.OtherUserUID }
                        into ownperms
                     from ownperm in ownperms.DefaultIfEmpty()
                     join p in DbContext.Permissions.AsNoTracking().Where(u => u.OtherUserUID == uid)
                        on new { UserUID = user.OtherUserUID, OtherUserUID = user.UserUID }
                        equals new { UserUID = p.UserUID, OtherUserUID = p.OtherUserUID }
                        into otherperms
                     from otherperm in otherperms.DefaultIfEmpty()
                     where user.UserUID == uid
                        && u.UID == user.OtherUserUID
                        && ownperm.UserUID == user.UserUID && ownperm.OtherUserUID == user.OtherUserUID
                        && (otherperm == null || (otherperm.OtherUserUID == user.UserUID && otherperm.UserUID == user.OtherUserUID))
                     select new
                     {
                         UserUID = user.UserUID,
                         OtherUserUID = user.OtherUserUID,
                         OtherUserAlias = u.Alias,
                         OtherUserIsSupporter = u.IsSupporter,
                         OtherUserTrialStart = u.SupporterTrialStartUtc,
                         OtherUserDisplayName = u.DisplayName,
                         GID = user.Gid,
                         Synced = user.Synced,
                         OwnPermissions = ownperm,
                         OtherPermissions = otherperm,
                         IsOutgoingIndividualPair = user.IsOutgoingIndividualPair
                     };

        var resultList = await result.AsNoTracking().ToListAsync().ConfigureAwait(false);
        return resultList.GroupBy(g => g.OtherUserUID, StringComparer.Ordinal).ToDictionary(g => g.Key, g =>
        {
            return new UserInfo(g.First().OtherUserAlias,
                g.SingleOrDefault(p => string.IsNullOrEmpty(p.GID))?.Synced ?? false,
                g.Max(p => p.Synced),
                g.Select(p => string.IsNullOrEmpty(p.GID) ? Constants.IndividualKeyword : p.GID).ToList(),
                g.First().OwnPermissions,
                g.First().OtherPermissions,
                g.Any(p => string.IsNullOrEmpty(p.GID) && p.IsOutgoingIndividualPair),
                Utils.Extensions.IsSupporterEffective(g.First().OtherUserIsSupporter,
                    g.First().OtherUserTrialStart),
                g.First().OtherUserDisplayName);
        }, StringComparer.Ordinal);
    }

    private async Task<List<string>> GetSyncedUnpausedOnlinePairs(string uid)
    {
        var clientPairs = from cp in DbContext.ClientPairs.AsNoTracking().Where(u => u.UserUID == uid)
                          join cp2 in DbContext.ClientPairs.AsNoTracking().Where(u => u.OtherUserUID == uid)
                          on new
                          {
                              UserUID = cp.UserUID,
                              OtherUserUID = cp.OtherUserUID
                          }
                          equals new
                          {
                              UserUID = cp2.OtherUserUID,
                              OtherUserUID = cp2.UserUID
                          } into joined
                          from c in joined.DefaultIfEmpty()
                          where cp.UserUID == uid && c.UserUID != null
                          select new
                          {
                              UserUID = cp.UserUID,
                              OtherUserUID = cp.OtherUserUID,
                          };


        var groupPairs = from gp in DbContext.GroupPairs.AsNoTracking().Where(u => u.GroupUserUID == uid)
                         join gp2 in DbContext.GroupPairs.AsNoTracking().Where(u => u.GroupUserUID != uid)
                         on new
                         {
                             GID = gp.GroupGID
                         }
                         equals new
                         {
                             GID = gp2.GroupGID
                         }
                         select new
                         {
                             UserUID = gp.GroupUserUID,
                             OtherUserUID = gp2.GroupUserUID,
                         };

        var allPairs = clientPairs.Concat(groupPairs);

        var query = from user in allPairs
                     join o in DbContext.Permissions.AsNoTracking().Where(u => u.UserUID == uid)
                        on new { UserUID = user.UserUID, OtherUserUID = user.OtherUserUID }
                        equals new { UserUID = o.UserUID, OtherUserUID = o.OtherUserUID }
                        into ownperms
                     from ownperm in ownperms.DefaultIfEmpty()
                     join p in DbContext.Permissions.AsNoTracking().Where(u => u.OtherUserUID == uid)
                        on new { UserUID = user.OtherUserUID, OtherUserUID = user.UserUID }
                        equals new { UserUID = p.UserUID, OtherUserUID = p.OtherUserUID }
                        into otherperms
                     from otherperm in otherperms.DefaultIfEmpty()
                     where user.UserUID == uid
                     select new { User = user, OwnPerm = ownperm, OtherPerm = otherperm };

        try
        {
            var pairList = await query.AsNoTracking().ToListAsync().ConfigureAwait(false);

            // Allow null permissions (meaning no override/default) to pass as Unpaused
            return pairList.Where(x => (x.OwnPerm == null || !x.OwnPerm.IsPaused) && (x.OtherPerm == null || !x.OtherPerm.IsPaused))
                            .Select(x => x.User.OtherUserUID)
                            .Distinct()
                            .ToList();
        }
        catch (Exception ex)
        {
            _logger.LogCallWarning(SpheneHubLogger.Args("Failed to query synced online pairs", ex.GetType().Name, ex.Message));
            return [];
        }
    }

    public record UserInfo(string Alias, bool IndividuallyPaired, bool IsSynced, List<string> GIDs, UserPermissionSet? OwnPermissions, UserPermissionSet? OtherPermissions, bool IsOutgoingIndividualPair, bool IsSupporter, string? DisplayName);
}
