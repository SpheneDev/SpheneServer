using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using Sphene.API.Data;
using Sphene.API.Dto.User;
using Sphene.API.SignalR;
using SpheneServer.Hubs;
using SpheneServer.Utils;
using SpheneShared.Data;

namespace SpheneServer.Services;

public sealed class SupporterStatusPushService
{
    private readonly IDbContextFactory<SpheneDbContext> _dbContextFactory;
    private readonly IHubContext<SpheneHub, ISpheneHub> _hubContext;

    public SupporterStatusPushService(IDbContextFactory<SpheneDbContext> dbContextFactory,
        IHubContext<SpheneHub, ISpheneHub> hubContext)
    {
        _dbContextFactory = dbContextFactory;
        _hubContext = hubContext;
    }

    /// <summary>Pushes the persisted supporter flag to the account and the identity state to unpaused paired users.</summary>
    public async Task<bool> PushAsync(string uid, CancellationToken token = default)
    {
        using var dbContext = await _dbContextFactory.CreateDbContextAsync(token).ConfigureAwait(false);
        var user = await dbContext.Users.SingleOrDefaultAsync(u => u.UID == uid, token).ConfigureAwait(false);
        if (user == null) return false;

        var pairedUsers = await PairedUserLookup.GetSyncedUnpausedPairedUsers(dbContext, uid).ConfigureAwait(false);
        if (pairedUsers.Count > 0)
        {
            var dto = new UserDto(new UserData(user.UID, user.Alias, Utils.Extensions.IsSupporterEffective(user), user.DisplayName));
            await _hubContext.Clients.Users(pairedUsers).Client_UserIdentityUpdated(dto).ConfigureAwait(false);
        }

        await _hubContext.Clients.User(uid).Client_UserUpdateSupporterStatus(user.IsSupporter).ConfigureAwait(false);
        return true;
    }
}
