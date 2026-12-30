using Microsoft.EntityFrameworkCore;
using SpheneShared.Data;

namespace SpheneServer.Utils;

internal static class PairedUserLookup
{
    internal static async Task<List<string>> GetSyncedUnpausedPairedUsers(SpheneDbContext dbContext, string uid)
    {
        var clientPairs = from cp in dbContext.ClientPairs.AsNoTracking().Where(u => u.UserUID == uid)
                          join cp2 in dbContext.ClientPairs.AsNoTracking().Where(u => u.OtherUserUID == uid)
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

        var groupPairs = from gp in dbContext.GroupPairs.AsNoTracking().Where(u => u.GroupUserUID == uid)
                         join gp2 in dbContext.GroupPairs.AsNoTracking().Where(u => u.GroupUserUID != uid)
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
                    join o in dbContext.Permissions.AsNoTracking().Where(u => u.UserUID == uid)
                       on new { UserUID = user.UserUID, OtherUserUID = user.OtherUserUID }
                       equals new { UserUID = o.UserUID, OtherUserUID = o.OtherUserUID }
                       into ownperms
                    from ownperm in ownperms.DefaultIfEmpty()
                    join p in dbContext.Permissions.AsNoTracking().Where(u => u.OtherUserUID == uid)
                       on new { UserUID = user.OtherUserUID, OtherUserUID = user.UserUID }
                       equals new { UserUID = p.UserUID, OtherUserUID = p.OtherUserUID }
                       into otherperms
                    from otherperm in otherperms.DefaultIfEmpty()
                    where user.UserUID == uid
                    select new { User = user, OwnPerm = ownperm, OtherPerm = otherperm };

        var pairList = await query.AsNoTracking().ToListAsync().ConfigureAwait(false);

        // Allow null permissions (meaning no override/default) to pass as Unpaused
        return pairList.Where(x => (x.OwnPerm == null || !x.OwnPerm.IsPaused) && (x.OtherPerm == null || !x.OtherPerm.IsPaused))
            .Select(x => x.User.OtherUserUID)
            .Distinct()
            .ToList();
    }
}
