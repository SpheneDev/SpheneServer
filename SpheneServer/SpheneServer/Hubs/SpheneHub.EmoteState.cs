using Sphene.API.Data;
using Sphene.API.Dto.User;
using Microsoft.AspNetCore.Authorization;

namespace SpheneServer.Hubs;

public partial class SpheneHub
{
    /// <summary>
    /// Pure relay for live emote/pose state snapshots. The state is ephemeral -
    /// nothing is persisted. Recipients are validated against paired unpaused users
    /// exactly like the legacy BypassEmote fast path.
    /// </summary>
    [Authorize(Policy = "Identified")]
    public async Task EmoteStateUpdate(EmoteStateUpdateDto updateDto)
    {
        if (updateDto.Recipients == null || updateDto.Recipients.Count == 0) return;

        var recipientUids = updateDto.Recipients.Select(r => r.UID).ToList();
        var allPairedUsers = await GetAllPairedUnpausedUsers().ConfigureAwait(false);
        var validRecipients = recipientUids.Intersect(allPairedUsers, StringComparer.Ordinal).ToList();

        if (validRecipients.Count == 0) return;

        var forwardDto = updateDto with { Sender = new UserData(UserUID), Recipients = null };
        _ = Clients.Users(validRecipients).Client_UserReceiveEmoteState(forwardDto);
    }
}
