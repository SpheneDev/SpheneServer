using Sphene.API.Data;
using Sphene.API.Data.Enum;
using Sphene.API.Data.Extensions;
using Sphene.API.Dto.User;
using SpheneServer.Utils;
using SpheneShared.Models;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;

namespace SpheneServer.Hubs;

public partial class SpheneHub
{
    /// <summary>Uncompressed P-256 point length - the only accepted device key form.</summary>
    private const int ChatDevicePublicKeyLength = 65;
    /// <summary>Bound on a single HPKE copy blob (text stays under ~1 KiB).</summary>
    private const int MaxChatCipherBlobBytes = 4096;
    /// <summary>Recipient + sender devices both get copies: 8 + 8 worst case.</summary>
    private const int MaxChatCipherCopies = 16;
    /// <summary>Bound on the encrypted key-backup blob - a device keyring and
    /// TOFU baseline stay orders of magnitude below this.</summary>
    private const int MaxChatKeyBackupBytes = 128 * 1024;

    [Authorize(Policy = "Identified")]
    public async Task UserBlock(UserDto dto)
    {
        var blockedUid = dto.User.UID;
        if (string.IsNullOrWhiteSpace(blockedUid)
            || string.Equals(blockedUid, UserUID, StringComparison.Ordinal))
        {
            return;
        }
        var exists = await DbContext.UserBlocks.AsNoTracking()
            .AnyAsync(b => b.UserUID == UserUID && b.BlockedUserUID == blockedUid)
            .ConfigureAwait(false);
        if (exists)
        {
            return;
        }
        var user = await DbContext.Users.SingleAsync(u => u.UID == UserUID)
            .ConfigureAwait(false);
        var blockedUser = await DbContext.Users.SingleOrDefaultAsync(
            u => u.UID == blockedUid).ConfigureAwait(false);
        if (blockedUser == null)
        {
            return;
        }
        DbContext.UserBlocks.Add(new UserBlock
        {
            User = user,
            UserUID = UserUID,
            BlockedUser = blockedUser,
            BlockedUserUID = blockedUid,
            BlockedOn = DateTime.UtcNow,
        });
        await DbContext.SaveChangesAsync().ConfigureAwait(false);
        await PushBlockInvalidationAsync(blockedUid).ConfigureAwait(false);
    }

    /// <summary>
    /// Tells both sides the counterpart's profile view changed so each drops warm caches for the other -
    /// a block/unblock alters mutual visibility either way.
    /// </summary>
    private async Task PushBlockInvalidationAsync(string otherUid)
    {
        await Clients.Caller.Client_UserUpdateProfile(new UserDto(
            new UserData(otherUid))).ConfigureAwait(false);
        await Clients.User(otherUid).Client_UserUpdateProfile(new UserDto(
            new UserData(UserUID))).ConfigureAwait(false);
    }

    [Authorize(Policy = "Identified")]
    public async Task UserUnblock(UserDto dto)
    {
        var entry = await DbContext.UserBlocks
            .SingleOrDefaultAsync(b => b.UserUID == UserUID
                && b.BlockedUserUID == dto.User.UID)
            .ConfigureAwait(false);
        if (entry == null)
        {
            return;
        }
        DbContext.UserBlocks.Remove(entry);
        await DbContext.SaveChangesAsync().ConfigureAwait(false);
        await PushBlockInvalidationAsync(dto.User.UID).ConfigureAwait(false);
    }

    [Authorize(Policy = "Identified")]
    public async Task<List<UserDto>> UserGetBlockedUsers()
    {
        return await DbContext.UserBlocks.AsNoTracking()
            .Where(b => b.UserUID == UserUID)
            .Select(b => new UserDto(b.BlockedUser.ToUserData()))
            .ToListAsync().ConfigureAwait(false);
    }

    /// <summary>Blocking in either direction kills contact · used by pair
    /// requests and chat sends.</summary>
    private async Task<bool> IsBlockedEitherWay(string otherUid)
        => await DbContext.UserBlocks.AsNoTracking()
            .AnyAsync(b => (b.UserUID == UserUID && b.BlockedUserUID == otherUid)
                || (b.UserUID == otherUid && b.BlockedUserUID == UserUID))
            .ConfigureAwait(false);

    /// <summary>The profile-row half of the public-visibility authority
    /// (<see cref="LoadPublicTargetAsync"/>): opted-in public profile, not
    /// disabled/flagged. Callers pair it with their own block check.</summary>
    private Task<bool> IsPubliclySharedAsync(string uid)
        => DbContext.UserProfileData.AsNoTracking().AnyAsync(p =>
            p.UserUID == uid && p.PublicProfileOptIn
            && !p.ProfileDisabled && !p.FlaggedForReport);

    /// <summary>True when the caller may message <paramref name="otherUid"/>:
    /// exists, not self, unblocked either way - and either paired, or both
    /// sides share a public profile. Stranger DMs require the caller to be
    /// publicly reachable too: a private caller could otherwise write into a
    /// conversation the recipient can neither inspect nor answer.</summary>
    private async Task<bool> CanMessageAsync(string otherUid, bool warnIfUnpaired)
    {
        if (string.IsNullOrWhiteSpace(otherUid)
            || string.Equals(otherUid, UserUID, StringComparison.Ordinal))
        {
            return false;
        }
        var exists = await DbContext.Users.AsNoTracking()
            .AnyAsync(u => u.UID == otherUid).ConfigureAwait(false);
        if (!exists || await IsBlockedEitherWay(otherUid).ConfigureAwait(false))
        {
            return false;
        }
        var paired = await DbContext.ClientPairs.AsNoTracking()
            .AnyAsync(p => p.UserUID == UserUID && p.OtherUserUID == otherUid)
            .ConfigureAwait(false);
        if (paired)
        {
            return true;
        }
        var targetPublic = await IsPubliclySharedAsync(otherUid).ConfigureAwait(false);
        var callerPublic = targetPublic
            && await IsPubliclySharedAsync(UserUID).ConfigureAwait(false);
        if (warnIfUnpaired && !(targetPublic && callerPublic))
        {
            await Clients.Caller.Client_ReceiveServerMessage(
                MessageSeverity.Warning,
                targetPublic
                    ? "Share your profile publicly in the Community Hub to message people you haven't paired with."
                    : $"You can only message paired users or users who share a public profile ({otherUid})")
                .ConfigureAwait(false);
        }
        return targetPublic && callerPublic;
    }

    [Authorize(Policy = "Identified")]
    public async Task UserSendChatMessage(UserDto recipient, string message)
    {
        var toUid = recipient.User.UID;
        var text = message.Trim();
        if (text.Length == 0 || text.Length > 500)
        {
            return;
        }
        if (!await CanMessageAsync(toUid, warnIfUnpaired: true).ConfigureAwait(false))
        {
            return;
        }
        // Downgrade guard: a recipient with active E2EE devices must never be sent plaintext -
        // a stale client cannot silently weaken messages. The global flag hard-locks plaintext once the fleet is on sealed chat.
        var recipientSealed = _requireE2EEChat
            || await DbContext.ChatDeviceKeys.AsNoTracking()
                .AnyAsync(k => k.UserUID == toUid && k.RevokedAtUtc == null)
                .ConfigureAwait(false);
        if (recipientSealed)
        {
            await Clients.Caller.Client_ReceiveServerMessage(
                MessageSeverity.Warning,
                _requireE2EEChat
                    ? "Plaintext chat is disabled on this server. Please update your Sphene client."
                    : $"{toUid} uses end-to-end encrypted chat. Please update your Sphene client to message them.")
                .ConfigureAwait(false);
            return;
        }
        var sender = await DbContext.Users.SingleAsync(u => u.UID == UserUID)
            .ConfigureAwait(false);
        var otherUser = await DbContext.Users.SingleAsync(u => u.UID == toUid)
            .ConfigureAwait(false);
        var entry = new ChatMessage
        {
            Id = Guid.NewGuid(),
            Sender = sender,
            SenderUID = UserUID,
            Recipient = otherUser,
            RecipientUID = toUid,
            Message = text,
            Kind = (byte)ChatMessageKind.Plaintext,
            SentAt = DateTime.UtcNow,
        };
        DbContext.ChatMessages.Add(entry);
        await DbContext.SaveChangesAsync().ConfigureAwait(false);
        var dto = new ChatMessageDto(entry.Id, sender.ToUserData(),
            otherUser.ToUserData(), text, entry.SentAt, false);
        await Clients.User(toUid).Client_UserReceiveChatMessage(dto)
            .ConfigureAwait(false);
        await Clients.Caller.Client_UserReceiveChatMessage(dto)
            .ConfigureAwait(false);
    }

    [Authorize(Policy = "Identified")]
    public async Task UserSendSealedChatMessage(UserDto recipient, Guid messageId,
        List<ChatCipherCopyDto> copies, DateTime sentAtUtc)
    {
        var toUid = recipient.User.UID;
        // The timestamp is bound into the AEAD metadata -
        // the stored row must carry the sender's sealed value verbatim. Skew beyond 5 minutes is rejected as bogus.
        if (messageId == Guid.Empty
            || Math.Abs((sentAtUtc - DateTime.UtcNow).TotalMinutes) > 5
            || !await CanMessageAsync(toUid, warnIfUnpaired: true).ConfigureAwait(false))
        {
            return;
        }
        var devices = await LoadActiveDeviceKeysAsync([UserUID, toUid]).ConfigureAwait(false);
        if (!ValidateCopies(copies, toUid, devices,
                requireAllDevicesCovered: true))
        {
            await Clients.Caller.Client_ReceiveServerMessage(
                MessageSeverity.Warning,
                "Encrypted message could not be delivered - the recipient's "
                + "encryption keys changed. Try sending again.")
                .ConfigureAwait(false);
            return;
        }
        // Idempotent resend: the client chose the id.A duplicate means the first delivery already happened (or raced) -
        // never duplicate rows.
        var exists = await DbContext.ChatMessages.AsNoTracking()
            .AnyAsync(m => m.Id == messageId).ConfigureAwait(false);
        if (exists)
        {
            return;
        }
        var sender = await DbContext.Users.SingleAsync(u => u.UID == UserUID)
            .ConfigureAwait(false);
        var otherUser = await DbContext.Users.SingleAsync(u => u.UID == toUid)
            .ConfigureAwait(false);
        var entry = new ChatMessage
        {
            Id = messageId,
            Sender = sender,
            SenderUID = UserUID,
            Recipient = otherUser,
            RecipientUID = toUid,
            Message = null,
            Kind = (byte)ChatMessageKind.SealedNative,
            SentAt = DateTime.SpecifyKind(sentAtUtc, DateTimeKind.Utc),
            Ciphers = copies.Select(ToCipherEntity).ToList(),
        };
        DbContext.ChatMessages.Add(entry);
        try
        {
            await DbContext.SaveChangesAsync().ConfigureAwait(false);
        }
        catch (DbUpdateException)
        {
            // Lost an id race - treat like a duplicate send.
            return;
        }
        await DeliverSealedCopiesAsync(entry, copies).ConfigureAwait(false);
    }

    /// <summary>Pushes the accepted row to the recipient and the sender's own
    /// session - each side only gets the copies addressed to its devices.</summary>
    private async Task DeliverSealedCopiesAsync(ChatMessage entry,
        List<ChatCipherCopyDto> copies)
    {
        var senderData = entry.Sender.ToUserData();
        var recipientData = entry.Recipient.ToUserData();
        await Clients.User(entry.RecipientUID).Client_UserReceiveChatMessage(
            new ChatMessageDto(entry.Id, senderData, recipientData, string.Empty,
                entry.SentAt, false)
            {
                Kind = ChatMessageKind.SealedNative,
                Copies = CopiesFor(copies, entry.RecipientUID),
            }).ConfigureAwait(false);
        await Clients.User(UserUID).Client_UserReceiveChatMessage(
            new ChatMessageDto(entry.Id, senderData, recipientData, string.Empty,
                entry.SentAt, false)
            {
                Kind = ChatMessageKind.SealedNative,
                Copies = CopiesFor(copies, UserUID),
            }).ConfigureAwait(false);
    }

    [Authorize(Policy = "Identified")]
    public async Task<List<ChatMessageDto>> UserGetChatHistory(
        UserDto other, int skip = 0, int take = 50)
    {
        var otherUid = other.User.UID;
        var rows = await DbContext.ChatMessages.AsNoTracking()
            .Include(m => m.Sender)
            .Include(m => m.Recipient)
            .Where(m => (m.SenderUID == UserUID && m.RecipientUID == otherUid)
                || (m.SenderUID == otherUid && m.RecipientUID == UserUID))
            .OrderByDescending(m => m.SentAt)
            .Skip(skip).Take(Math.Clamp(take, 1, 100))
            .ToListAsync().ConfigureAwait(false);
        var sealedIds = rows.Where(r => r.Kind != (byte)ChatMessageKind.Plaintext)
            .Select(r => r.Id).ToList();
        var ciphers = sealedIds.Count == 0 ? [] : await DbContext.ChatMessageCiphers
            .AsNoTracking()
            .Where(c => sealedIds.Contains(c.MessageId) && c.ForUID == UserUID)
            .ToListAsync().ConfigureAwait(false);
        var byMessage = ciphers.GroupBy(c => c.MessageId)
            .ToDictionary(g => g.Key, g => (IReadOnlyList<ChatMessageCipher>)g.ToList());
        return rows.Select(m =>
        {
            var kind = (ChatMessageKind)m.Kind;
            var dto = new ChatMessageDto(m.Id, m.Sender.ToUserData(),
                m.Recipient.ToUserData(),
                kind == ChatMessageKind.Plaintext ? m.Message ?? string.Empty : string.Empty,
                m.SentAt, m.ReadAt != null)
            {
                Kind = kind,
                MigratedByUid = m.MigratedByUID,
                Delivered = m.DeliveredAt != null || m.ReadAt != null,
            };
            if (kind != ChatMessageKind.Plaintext
                && byMessage.TryGetValue(m.Id, out var list))
            {
                dto.Copies = list.Select(ToCipherDto).ToList();
            }
            return dto;
        }).ToList();
    }

    /// <summary>Unread incoming messages grouped by sender, restricted to conversations the caller can still open (paired, publicly shared, unblocked).</summary>
    [Authorize(Policy = "Identified")]
    public async Task<List<ChatUnreadDto>> UserGetChatUnread()
    {
        var grouped = await DbContext.ChatMessages.AsNoTracking()
            .Where(m => m.RecipientUID == UserUID && m.ReadAt == null)
            .GroupBy(m => m.SenderUID)
            .Select(g => new { SenderUid = g.Key, Count = g.Count() })
            .ToListAsync().ConfigureAwait(false);
        if (grouped.Count == 0)
        {
            return [];
        }
        var uids = grouped.Select(g => g.SenderUid).ToList();
        var reachable = new HashSet<string>(
            await DbContext.ClientPairs.AsNoTracking()
                .Where(p => p.UserUID == UserUID && uids.Contains(p.OtherUserUID))
                .Select(p => p.OtherUserUID)
                .ToListAsync().ConfigureAwait(false), StringComparer.Ordinal);
        // Stranger conversations stay openable while the sender's profile remains publicly shared.
        reachable.UnionWith(await DbContext.UserProfileData.AsNoTracking()
            .Where(p => uids.Contains(p.UserUID) && p.PublicProfileOptIn
                && !p.ProfileDisabled && !p.FlaggedForReport)
            .Select(p => p.UserUID).ToListAsync().ConfigureAwait(false));
        var blocked = await DbContext.UserBlocks.AsNoTracking()
            .Where(b => (b.UserUID == UserUID && uids.Contains(b.BlockedUserUID))
                || (b.BlockedUserUID == UserUID && uids.Contains(b.UserUID)))
            .Select(b => b.UserUID == UserUID ? b.BlockedUserUID : b.UserUID)
            .ToListAsync().ConfigureAwait(false);
        reachable.ExceptWith(blocked);
        var users = await DbContext.Users.AsNoTracking()
            .Where(u => uids.Contains(u.UID))
            .ToListAsync().ConfigureAwait(false);
        var byUid = users.ToDictionary(u => u.UID, u => u, StringComparer.Ordinal);
        return grouped
            .Where(g => reachable.Contains(g.SenderUid)
                && byUid.ContainsKey(g.SenderUid))
            .Select(g => new ChatUnreadDto(
                byUid[g.SenderUid].ToUserData(), g.Count))
            .ToList();
    }

    [Authorize(Policy = "Identified")]
    public async Task UserMarkChatRead(UserDto other)
    {
        var unread = await DbContext.ChatMessages
            .Where(m => m.SenderUID == other.User.UID
                && m.RecipientUID == UserUID && m.ReadAt == null)
            .ToListAsync().ConfigureAwait(false);
        if (unread.Count == 0)
        {
            return;
        }
        var now = DateTime.UtcNow;
        foreach (var m in unread)
        {
            m.ReadAt = now;
            m.DeliveredAt ??= now;
        }
        await DbContext.SaveChangesAsync().ConfigureAwait(false);
        // Read receipt: tell the sender their messages were opened.
        await Clients.User(other.User.UID)
            .Client_UserChatRead(new UserDto(new UserData(UserUID)))
            .ConfigureAwait(false);
    }

    /// <summary>Delivery receipt: the account received the rows (push or
    /// history fetch) but has not necessarily opened the chat.</summary>
    [Authorize(Policy = "Identified")]
    public async Task UserMarkChatDelivered(UserDto other)
    {
        var undelivered = await DbContext.ChatMessages
            .Where(m => m.SenderUID == other.User.UID
                && m.RecipientUID == UserUID && m.DeliveredAt == null)
            .ToListAsync().ConfigureAwait(false);
        if (undelivered.Count == 0)
        {
            return;
        }
        var now = DateTime.UtcNow;
        foreach (var m in undelivered)
        {
            m.DeliveredAt = now;
        }
        await DbContext.SaveChangesAsync().ConfigureAwait(false);
        await Clients.User(other.User.UID)
            .Client_UserChatDelivered(new UserDto(new UserData(UserUID)))
            .ConfigureAwait(false);
    }

    [Authorize(Policy = "Identified")]
    public async Task UserPublishChatDeviceKey(string deviceId, byte[] publicKey)
    {
        deviceId = deviceId?.Trim() ?? string.Empty;
        if (deviceId.Length == 0 || deviceId.Length > 64 || publicKey == null
            || publicKey.Length != ChatDevicePublicKeyLength || publicKey[0] != 0x04)
        {
            return;
        }
        var user = await DbContext.Users.SingleAsync(u => u.UID == UserUID)
            .ConfigureAwait(false);
        var existing = await DbContext.ChatDeviceKeys
            .SingleOrDefaultAsync(k => k.UserUID == UserUID && k.DeviceId == deviceId)
            .ConfigureAwait(false);
        var now = DateTime.UtcNow;
        if (existing == null)
        {
            var active = await DbContext.ChatDeviceKeys
                .CountAsync(k => k.UserUID == UserUID && k.RevokedAtUtc == null)
                .ConfigureAwait(false);
            if (active >= _chatE2EEMaxDevices)
            {
                await Clients.Caller.Client_ReceiveServerMessage(MessageSeverity.Warning,
                    "Too many chat encryption devices registered - revoke an old device first.")
                    .ConfigureAwait(false);
                return;
            }
            DbContext.ChatDeviceKeys.Add(new ChatDeviceKey
            {
                User = user,
                UserUID = UserUID,
                DeviceId = deviceId,
                PublicKey = publicKey,
                PublishedAtUtc = now,
            });
        }
        else
        {
            // Re-publish (reconnect or key material reset under a stable id): resurrect the device and pin the latest key -
            // clients detect the change through their key-cache comparison.
            existing.RevokedAtUtc = null;
            existing.PublicKey = publicKey;
            existing.PublishedAtUtc = now;
        }
        await DbContext.SaveChangesAsync().ConfigureAwait(false);
    }

    [Authorize(Policy = "Identified")]
    public async Task UserRevokeChatDeviceKey(string deviceId)
    {
        var key = await DbContext.ChatDeviceKeys
            .SingleOrDefaultAsync(k => k.UserUID == UserUID && k.DeviceId == deviceId
                && k.RevokedAtUtc == null)
            .ConfigureAwait(false);
        if (key == null)
        {
            return;
        }
        key.RevokedAtUtc = DateTime.UtcNow;
        await DbContext.SaveChangesAsync().ConfigureAwait(false);
    }

    [Authorize(Policy = "Identified")]
    public async Task<List<ChatDeviceKeyDto>> UserGetChatDeviceKeys(List<string> uids)
    {
        var allowed = new HashSet<string>(StringComparer.Ordinal) { UserUID };
        var others = (uids ?? [])
            .Where(u => !string.IsNullOrWhiteSpace(u)
                && !string.Equals(u, UserUID, StringComparison.Ordinal))
            .Distinct(StringComparer.Ordinal).Take(50).ToList();
        if (others.Count > 0)
        {
            var reachable = await DbContext.ClientPairs.AsNoTracking()
                .Where(p => p.UserUID == UserUID && others.Contains(p.OtherUserUID))
                .Select(p => p.OtherUserUID).ToListAsync().ConfigureAwait(false);
            // Stranger E2EE: a publicly shared profile is a legitimate key target - sealing
            // a first message needs the recipient's devices before any pair exists.
            reachable.AddRange(await DbContext.UserProfileData.AsNoTracking()
                .Where(p => others.Contains(p.UserUID) && p.PublicProfileOptIn
                    && !p.ProfileDisabled && !p.FlaggedForReport)
                .Select(p => p.UserUID).ToListAsync().ConfigureAwait(false));
            var blocked = await DbContext.UserBlocks.AsNoTracking()
                .Where(b => (b.UserUID == UserUID && others.Contains(b.BlockedUserUID))
                    || (others.Contains(b.UserUID) && b.BlockedUserUID == UserUID))
                .Select(b => b.UserUID == UserUID ? b.BlockedUserUID : b.UserUID)
                .ToListAsync().ConfigureAwait(false);
            var blockedSet = new HashSet<string>(blocked, StringComparer.Ordinal);
            foreach (var uid in reachable)
            {
                if (!blockedSet.Contains(uid)) allowed.Add(uid);
            }
        }
        return await DbContext.ChatDeviceKeys.AsNoTracking()
            .Where(k => allowed.Contains(k.UserUID) && k.RevokedAtUtc == null)
            .Select(k => new ChatDeviceKeyDto(k.UserUID, k.DeviceId, k.PublicKey,
                k.PublishedAtUtc))
            .ToListAsync().ConfigureAwait(false);
    }

    [Authorize(Policy = "Identified")]
    public async Task<bool> UserMigrateChatMessage(Guid messageId,
        List<ChatCipherCopyDto> copies)
    {
        var row = await DbContext.ChatMessages
            .SingleOrDefaultAsync(m => m.Id == messageId).ConfigureAwait(false);
        if (row == null
            || (!string.Equals(row.SenderUID, UserUID, StringComparison.Ordinal)
                && !string.Equals(row.RecipientUID, UserUID, StringComparison.Ordinal)))
        {
            return false;
        }
        // The context can hold a stale tracked copy - refresh before judging migration state,
        // or a concurrent migration is invisible.
        await DbContext.Entry(row).ReloadAsync().ConfigureAwait(false);
        // Idempotent: already sealed natively or migrated by either party.
        if (row.Kind != (byte)ChatMessageKind.Plaintext)
        {
            return true;
        }
        var otherUid = string.Equals(row.SenderUID, UserUID, StringComparison.Ordinal)
            ? row.RecipientUID : row.SenderUID;
        var devices = await LoadActiveDeviceKeysAsync([UserUID, otherUid])
            .ConfigureAwait(false);
        // Migration only runs when BOTH participants can be given copies -
        // sealing solely for the migrator would lock the other user out.
        if (!ValidateCopies(copies, otherUid, devices,
                requireAllDevicesCovered: true))
        {
            return false;
        }
        row.Kind = (byte)ChatMessageKind.SealedMigrated;
        row.Message = null;
        row.MigratedAtUtc = DateTime.UtcNow;
        row.MigratedByUID = UserUID;
        foreach (var copy in copies)
        {
            var entity = ToCipherEntity(copy);
            entity.MessageId = row.Id;
            DbContext.ChatMessageCiphers.Add(entity);
        }
        try
        {
            await DbContext.SaveChangesAsync().ConfigureAwait(false);
        }
        catch (DbUpdateException)
        {
            // A concurrent migration claimed the row first (cipher key
            // collision). The message is sealed either way - idempotent win.
            return await DbContext.ChatMessages.AsNoTracking()
                .AnyAsync(m => m.Id == messageId
                    && m.Kind != (byte)ChatMessageKind.Plaintext)
                .ConfigureAwait(false);
        }
        return true;
    }

    [Authorize(Policy = "Identified")]
    public async Task<ChatKeyBackupResult> UserPutChatKeyBackup(byte[] blob,
        long expectedRevision)
    {
        // Invalid writes never consume a revision - the conflict payload
        // still reports the current state so a well-meaning client resyncs.
        if (blob == null || blob.Length == 0 || blob.Length > MaxChatKeyBackupBytes
            || expectedRevision < 0)
        {
            var invalid = await LoadChatKeyBackupAsync(UserUID)
                .ConfigureAwait(false);
            return new ChatKeyBackupResult(false, invalid?.Revision ?? 0,
                invalid?.Blob);
        }
        if (expectedRevision == 0)
        {
            return await TryCreateChatKeyBackupAsync(blob)
                .ConfigureAwait(false);
        }
        var tracked = await DbContext.ChatKeyBackups
            .SingleOrDefaultAsync(k => k.UserUID == UserUID)
            .ConfigureAwait(false);
        if (tracked == null || tracked.Revision != expectedRevision)
        {
            return new ChatKeyBackupResult(false, tracked?.Revision ?? 0,
                tracked?.Blob);
        }
        // Revision is a concurrency token: the UPDATE carries the original value in its WHERE clause,
        // so a racing writer makes this save affect zero rows and throw.
        tracked.Blob = blob;
        tracked.Revision = expectedRevision + 1;
        tracked.UpdatedAtUtc = DateTime.UtcNow;
        try
        {
            await DbContext.SaveChangesAsync().ConfigureAwait(false);
            return new ChatKeyBackupResult(true, tracked.Revision, null);
        }
        catch (DbUpdateConcurrencyException)
        {
            DbContext.Entry(tracked).State = EntityState.Detached;
            var raced = await LoadChatKeyBackupAsync(UserUID)
                .ConfigureAwait(false);
            return new ChatKeyBackupResult(false, raced?.Revision ?? 0,
                raced?.Blob);
        }
    }

    /// <summary>
    /// Create-only write: lands solely while no row exists.
    /// A concurrent create or an already-stored row resolves to a conflict carrying the real current state.
    /// </summary>
    private async Task<ChatKeyBackupResult> TryCreateChatKeyBackupAsync(
        byte[] blob)
    {
        var existing = await LoadChatKeyBackupAsync(UserUID)
            .ConfigureAwait(false);
        if (existing != null)
        {
            return new ChatKeyBackupResult(false, existing.Revision,
                existing.Blob);
        }
        var user = await DbContext.Users.SingleAsync(u => u.UID == UserUID)
            .ConfigureAwait(false);
        var row = new ChatKeyBackup
        {
            User = user,
            UserUID = UserUID,
            Blob = blob,
            Revision = 1,
            UpdatedAtUtc = DateTime.UtcNow,
        };
        DbContext.ChatKeyBackups.Add(row);
        try
        {
            await DbContext.SaveChangesAsync().ConfigureAwait(false);
            return new ChatKeyBackupResult(true, 1, null);
        }
        catch (DbUpdateException)
        {
            // A concurrent create claimed the row - report it so the
            // caller merges against real state instead of guessing.
            DbContext.Entry(row).State = EntityState.Detached;
            var raced = await LoadChatKeyBackupAsync(UserUID)
                .ConfigureAwait(false);
            return new ChatKeyBackupResult(false, raced?.Revision ?? 0,
                raced?.Blob);
        }
    }

    [Authorize(Policy = "Identified")]
    public async Task<ChatKeyBackupDto> UserGetChatKeyBackup()
        => await LoadChatKeyBackupAsync(UserUID).ConfigureAwait(false);

    private async Task<ChatKeyBackupDto> LoadChatKeyBackupAsync(string uid)
    {
        return await DbContext.ChatKeyBackups.AsNoTracking()
            .Where(k => k.UserUID == uid)
            .Select(k => new ChatKeyBackupDto(k.Blob, k.Revision))
            .SingleOrDefaultAsync().ConfigureAwait(false);
    }

    /// <summary>
    /// Copies must cover exactly the active devices of caller and <paramref name="otherUid"/>,
    /// be sealed by the caller's published device key and carry a v1 blob.
    /// </summary>
    private bool ValidateCopies(List<ChatCipherCopyDto> copies,
        string otherUid, Dictionary<string, Dictionary<string, byte[]>> devices,
        bool requireAllDevicesCovered)
    {
        if (copies == null || copies.Count == 0 || copies.Count > MaxChatCipherCopies)
        {
            return false;
        }
        var myDevices = devices.GetValueOrDefault(UserUID) ?? [];
        var theirDevices = devices.GetValueOrDefault(otherUid) ?? [];
        if (requireAllDevicesCovered && (myDevices.Count == 0 || theirDevices.Count == 0))
        {
            return false;
        }
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var coveredMine = new HashSet<string>(StringComparer.Ordinal);
        var coveredTheirs = new HashSet<string>(StringComparer.Ordinal);
        foreach (var copy in copies)
        {
            var forMine = string.Equals(copy.ForUid, UserUID, StringComparison.Ordinal);
            var forTheirs = string.Equals(copy.ForUid, otherUid, StringComparison.Ordinal);
            if (!forMine && !forTheirs) return false;
            var targetDevices = forMine ? myDevices : theirDevices;
            if (copy.ForDeviceId.Length == 0 || copy.ForDeviceId.Length > 64
                || !targetDevices.ContainsKey(copy.ForDeviceId))
            {
                return false;
            }
            if (!seen.Add(copy.ForUid + "|" + copy.ForDeviceId)) return false;
            if (!string.Equals(copy.SealerUid, UserUID, StringComparison.Ordinal)
                || !myDevices.TryGetValue(copy.SealerDeviceId, out var published)
                || !published.AsSpan().SequenceEqual(copy.SealerPublicKey))
            {
                return false;
            }
            if (copy.Blob == null || copy.Blob.Length < 1 + ChatDevicePublicKeyLength
                || copy.Blob.Length > MaxChatCipherBlobBytes || copy.Blob[0] != 0x01)
            {
                return false;
            }
            (forMine ? coveredMine : coveredTheirs).Add(copy.ForDeviceId);
        }
        return !requireAllDevicesCovered
            || (coveredMine.Count == myDevices.Count
                && coveredTheirs.Count == theirDevices.Count);
    }

    /// <summary>uid → deviceId → public key for every active device key.</summary>
    private async Task<Dictionary<string, Dictionary<string, byte[]>>> LoadActiveDeviceKeysAsync(
        IEnumerable<string> uids)
    {
        var keys = await DbContext.ChatDeviceKeys.AsNoTracking()
            .Where(k => uids.Contains(k.UserUID) && k.RevokedAtUtc == null)
            .ToListAsync().ConfigureAwait(false);
        var map = new Dictionary<string, Dictionary<string, byte[]>>(StringComparer.Ordinal);
        foreach (var key in keys)
        {
            if (!map.TryGetValue(key.UserUID, out var devices))
            {
                map[key.UserUID] = devices = new(StringComparer.Ordinal);
            }
            devices[key.DeviceId] = key.PublicKey;
        }
        return map;
    }

    private static List<ChatCipherCopyDto> CopiesFor(IEnumerable<ChatCipherCopyDto> copies,
        string uid)
        => copies.Where(c => string.Equals(c.ForUid, uid, StringComparison.Ordinal)).ToList();

    private static ChatMessageCipher ToCipherEntity(ChatCipherCopyDto copy) => new()
    {
        ForUID = copy.ForUid,
        ForDeviceId = copy.ForDeviceId,
        SealerUID = copy.SealerUid,
        SealerDeviceId = copy.SealerDeviceId,
        SealerPublicKey = copy.SealerPublicKey,
        Blob = copy.Blob,
    };

    private static ChatCipherCopyDto ToCipherDto(ChatMessageCipher row) => new()
    {
        ForUid = row.ForUID,
        ForDeviceId = row.ForDeviceId,
        SealerUid = row.SealerUID,
        SealerDeviceId = row.SealerDeviceId,
        SealerPublicKey = row.SealerPublicKey,
        Blob = row.Blob,
    };
}
