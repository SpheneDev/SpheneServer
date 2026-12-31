using Sphene.API.Data;
using Sphene.API.Data.Enum;
using Sphene.API.Dto;
using Sphene.API.Dto.User;
using Sphene.API.SignalR;
using SpheneServer.Services;
using SpheneServer.Utils;
using SpheneShared;
using SpheneShared.Data;
using SpheneShared.Metrics;
using SpheneShared.Models;
using SpheneShared.Services;
using SpheneShared.Utils.Configuration;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using StackExchange.Redis.Extensions.Core.Abstractions;
using System.Collections.Concurrent;

namespace SpheneServer.Hubs;

[Authorize(Policy = "Authenticated")]
public partial class SpheneHub : Hub<ISpheneHub>, ISpheneHub
{
    private static readonly ConcurrentDictionary<string, string> _userConnections = new(StringComparer.Ordinal);
    private static readonly ConcurrentDictionary<string, string> _userClientVersions = new(StringComparer.Ordinal);
    private sealed record LegacyAckSender(string SenderUid, DateTime CreatedAtUtc);
    private static readonly ConcurrentDictionary<string, LegacyAckSender> _acknowledgmentSenders = new(StringComparer.Ordinal);
    private static readonly TimeSpan _legacyAckSenderTtl = TimeSpan.FromMinutes(15);
    private static readonly Timer _legacyAckCleanupTimer = new(_ => PruneLegacyAckSenders(), null, TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(1));
    // New batch acknowledgment tracker for proper session-based acknowledgments
    private static readonly BatchAcknowledgmentTracker _batchAcknowledgmentTracker = new();
    private static readonly ConcurrentDictionary<string, DateTime> _recentSessionAcknowledgments = new(StringComparer.Ordinal);
    // Track mutual visibility reports per ordered pair key (uidA|uidB)
    private static readonly MutualVisibilityTracker _mutualVisibilityTracker = new();
    private readonly SpheneMetrics _SpheneMetrics;
    private readonly SystemInfoService _systemInfoService;
    private readonly IHttpContextAccessor _contextAccessor;
    private readonly SpheneHubLogger _logger;
    private readonly string _shardName;
    private readonly int _maxExistingGroupsByUser;
    private readonly int _maxJoinedGroupsByUser;
    private readonly int _maxGroupUserCount;
    private readonly IRedisDatabase _redis;
    private readonly OnlineSyncedPairCacheService _onlineSyncedPairCacheService;
    private readonly SpheneCensus _spheneCensus;
    private readonly GPoseLobbyDistributionService _gPoseLobbyDistributionService;
    private readonly Uri _fileServerAddress;
    private readonly Uri? _fileServerFallbackAddress;
    private readonly Version _expectedClientVersion;
    private readonly Version _minimumClientVersion;
    private readonly AnnouncementWriter _announcementWriter;
    private readonly NotificationWriter _notificationWriter;
    private readonly PublishingService _publishing;
    private readonly EntityReferenceService _entityRefs;
    private readonly CommunityMediaService _communityMedia;

    private readonly Lazy<SpheneDbContext> _dbContextLazy;
    private SpheneDbContext DbContext => _dbContextLazy.Value;
    private readonly int _maxCharaDataByUser;
    private readonly int _maxCharaDataByUserVanity;
    private readonly bool _supporterFeaturesEnabled;
    private readonly string _supporterIconDirectory;
    private readonly bool _requireE2EEChat;
    private readonly int _chatE2EEMaxDevices;
    private readonly string _gifApiKey;
    private readonly bool _gifServiceEnabled;
    private readonly bool _gifPublicEnabled;
    private readonly int _gifTestKeyLimit;
    private readonly bool _supportReportsEnabled;
    private readonly int _supportReportMaxCompressedBytes;
    private readonly int _supportReportMaxUncompressedBytes;
    private readonly int _supportReportMaxPerUserPerDay;

    public SpheneHub(SpheneMetrics SpheneMetrics,
        IDbContextFactory<SpheneDbContext> spheneDbContextFactory, ILogger<SpheneHub> logger, SystemInfoService systemInfoService,
        IConfigurationService<ServerConfiguration> configuration, IHttpContextAccessor contextAccessor,
        IRedisDatabase redisDb, OnlineSyncedPairCacheService onlineSyncedPairCacheService, SpheneCensus spheneCensus,
        GPoseLobbyDistributionService gPoseLobbyDistributionService,
        AnnouncementWriter announcementWriter,
        NotificationWriter notificationWriter,
        PublishingService publishingService,
        EntityReferenceService entityReferenceService,
        CommunityMediaService communityMediaService)
    {
        _SpheneMetrics = SpheneMetrics;
        _systemInfoService = systemInfoService;
        _shardName = configuration.GetValue<string>(nameof(ServerConfiguration.ShardName));
        _maxExistingGroupsByUser = configuration.GetValueOrDefault(nameof(ServerConfiguration.MaxExistingGroupsByUser), 3);
        _maxJoinedGroupsByUser = configuration.GetValueOrDefault(nameof(ServerConfiguration.MaxJoinedGroupsByUser), 6);
        _maxGroupUserCount = configuration.GetValueOrDefault(nameof(ServerConfiguration.MaxGroupUserCount), 100);
        _fileServerAddress = configuration.GetValue<Uri>(nameof(ServerConfiguration.CdnFullUrl));
        _fileServerFallbackAddress = configuration.GetValueOrDefault<Uri>(nameof(ServerConfiguration.FileServerFallbackAddress), null);
        _expectedClientVersion = configuration.GetValueOrDefault(nameof(ServerConfiguration.ExpectedClientVersion), new Version(0, 0, 0));
        _minimumClientVersion = configuration.GetValueOrDefault(nameof(ServerConfiguration.MinimumClientVersion), new Version(0, 0, 0));
        _maxCharaDataByUser = configuration.GetValueOrDefault(nameof(ServerConfiguration.MaxCharaDataByUser), 10);
        _maxCharaDataByUserVanity = configuration.GetValueOrDefault(nameof(ServerConfiguration.MaxCharaDataByUserVanity), 50);
        _supporterFeaturesEnabled = configuration.GetValueOrDefault(nameof(ServerConfiguration.EnableSupporterFeatures), false);
        _supporterIconDirectory = configuration.GetValueOrDefault(nameof(ServerConfiguration.SupporterIconDirectory), "supporter-icons");
        _requireE2EEChat = configuration.GetValueOrDefault(nameof(ServerConfiguration.RequireE2EEChat), false);
        _chatE2EEMaxDevices = configuration.GetValueOrDefault(nameof(ServerConfiguration.ChatE2EEMaxDevicesPerUser), 8);
        _gifApiKey = configuration.GetValueOrDefault(nameof(ServerConfiguration.GifApiKey), string.Empty) ?? string.Empty;
        _gifServiceEnabled = configuration.GetValueOrDefault(nameof(ServerConfiguration.GifServiceEnabled), false);
        _gifPublicEnabled = configuration.GetValueOrDefault(nameof(ServerConfiguration.GifPublicEnabled), false);
        _gifTestKeyLimit = configuration.GetValueOrDefault(nameof(ServerConfiguration.GifTestKeyRequestLimitPerHour), 100);
        _supportReportsEnabled = configuration.GetValueOrDefault(nameof(ServerConfiguration.SupportReportsEnabled), true);
        _supportReportMaxCompressedBytes = configuration.GetValueOrDefault(nameof(ServerConfiguration.SupportReportMaxCompressedBytes), 1024 * 1024);
        _supportReportMaxUncompressedBytes = configuration.GetValueOrDefault(nameof(ServerConfiguration.SupportReportMaxUncompressedBytes), 3 * 1024 * 1024);
        _supportReportMaxPerUserPerDay = configuration.GetValueOrDefault(nameof(ServerConfiguration.SupportReportMaxPerUserPerDay), 3);
        _contextAccessor = contextAccessor;
        _redis = redisDb;
        _onlineSyncedPairCacheService = onlineSyncedPairCacheService;
        _spheneCensus = spheneCensus;
        _gPoseLobbyDistributionService = gPoseLobbyDistributionService;
        _announcementWriter = announcementWriter;
        _notificationWriter = notificationWriter;
        _publishing = publishingService;
        _entityRefs = entityReferenceService;
        _communityMedia = communityMediaService;
        _logger = new SpheneHubLogger(this, logger);
        _dbContextLazy = new Lazy<SpheneDbContext>(() => spheneDbContextFactory.CreateDbContext());
    }

    private static void PruneLegacyAckSenders()
    {
        var cutoff = DateTime.UtcNow - _legacyAckSenderTtl;
        foreach (var kvp in _acknowledgmentSenders)
        {
            if (kvp.Value.CreatedAtUtc < cutoff)
            {
                _acknowledgmentSenders.TryRemove(kvp.Key, out _);
            }
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            if (_dbContextLazy.IsValueCreated) DbContext.Dispose();
        }

        base.Dispose(disposing);
    }

    [Authorize(Policy = "Identified")]
    public async Task<ConnectionDto> GetConnectionDto()
    {
        _logger.LogCall();
        _logger.LogCall(SpheneHubLogger.Args("FileServerAddress value: " + (_fileServerAddress?.ToString() ?? "NULL")));

        _SpheneMetrics.IncCounter(MetricsAPI.CounterInitializedConnections);

        await Clients.Caller.Client_UpdateSystemInfo(_systemInfoService.SystemInfoDto).ConfigureAwait(false);

        var dbUser = await DbContext.Users.SingleAsync(f => f.UID == UserUID).ConfigureAwait(false);
        dbUser.LastLoggedIn = DateTime.UtcNow;

        await Clients.Caller.Client_ReceiveServerMessage(MessageSeverity.Information, "Welcome to Sphene Network.").ConfigureAwait(false);

        var defaultPermissions = await DbContext.UserDefaultPreferredPermissions.SingleOrDefaultAsync(u => u.UserUID == UserUID).ConfigureAwait(false);
        if (defaultPermissions == null)
        {
            defaultPermissions = new UserDefaultPreferredPermission()
            {
                UserUID = UserUID,
            };

            DbContext.UserDefaultPreferredPermissions.Add(defaultPermissions);
        }

        await DbContext.SaveChangesAsync().ConfigureAwait(false);

        // GIF capability: service enabled AND (public release OR per-user beta flag) AND a provider key configured -
        // the key only ships when the flag is set.
        var gifAllowed = SpheneShared.Utils.GifAccessPolicy.CanUse(
            _gifServiceEnabled, _gifPublicEnabled, dbUser.GifBetaEnabled, _gifApiKey);

        return new ConnectionDto(new UserData(dbUser.UID, string.IsNullOrWhiteSpace(dbUser.Alias) ? null : dbUser.Alias, dbUser.IsSupporter, dbUser.DisplayName))
        {
            CurrentClientVersion = _expectedClientVersion,
            ServerVersion = ISpheneHub.ApiVersion,
            IsAdmin = dbUser.IsAdmin,
            IsModerator = dbUser.IsModerator,
            IsSupporter = dbUser.IsSupporter,
            SupporterTrialStartUtc = dbUser.SupporterTrialStartUtc,
            RequiresAliasSetup = string.IsNullOrWhiteSpace(dbUser.Alias),
            AliasChangeAvailableAt = dbUser.AliasChangedAt.HasValue
                ? dbUser.AliasChangedAt.Value.AddDays(Constants.AliasRenameCooldownDays)
                : null,
            ServerInfo = new ServerInfo()
            {
                MaxGroupsCreatedByUser = _maxExistingGroupsByUser,
                ShardName = _shardName,
                MaxGroupsJoinedByUser = _maxJoinedGroupsByUser,
                MaxGroupUserCount = _maxGroupUserCount,
                FileServerAddress = _fileServerAddress,
                FileServerFallbackAddress = _fileServerFallbackAddress,
                MaxCharaData = _maxCharaDataByUser,
                MaxCharaDataVanity = _maxCharaDataByUserVanity,
                SupporterFeaturesEnabled = _supporterFeaturesEnabled,
                GifEnabled = gifAllowed,
                GifApiKey = gifAllowed ? _gifApiKey : string.Empty,
                GifTestKeyLimit = _gifTestKeyLimit,
                PublicProfilesEnabled = true,
                SupportReportsEnabled = _supportReportsEnabled,
            },
            DefaultPreferredPermissions = new DefaultPermissionsDto()
            {
                DisableGroupAnimations = defaultPermissions.DisableGroupAnimations,
                DisableGroupSounds = defaultPermissions.DisableGroupSounds,
                DisableGroupVFX = defaultPermissions.DisableGroupVFX,
                DisableIndividualAnimations = defaultPermissions.DisableIndividualAnimations,
                DisableIndividualSounds = defaultPermissions.DisableIndividualSounds,
                DisableIndividualVFX = defaultPermissions.DisableIndividualVFX,
                IndividualIsSticky = defaultPermissions.IndividualIsSticky,
            },
        };
    }

    [Authorize(Policy = "Authenticated")]
    public async Task<bool> CheckClientHealth()
    {
        if (await IsOnboardedAsync().ConfigureAwait(false))
        {
            await UpdateUserOnRedis().ConfigureAwait(false);
        }

        return true;
    }

    [Authorize(Policy = "Authenticated")]
    public override async Task OnConnectedAsync()
    {
        // Check client version from User-Agent header before allowing connection
        var userAgent = _contextAccessor.HttpContext?.Request.Headers.UserAgent.ToString() ?? string.Empty;
        
        var clientVersion = ExtractClientVersionFromUserAgent(userAgent);
        
        // Reject connections if client version cannot be extracted (NULL) or is below minimum
        if (clientVersion == null)
        {
            _logger.LogCallWarning(SpheneHubLogger.Args($"Connection rejected: Client version could not be extracted from User-Agent '{userAgent}'. Expected Sphene client."));
            await Clients.Caller.Client_ReceiveServerMessage(MessageSeverity.Error, "Connection rejected: Invalid client. Please update to the latest Sphene version.").ConfigureAwait(false);
            Context.Abort();
            return;
        }
        
        if (clientVersion < _minimumClientVersion)
        {
            _logger.LogCallWarning(SpheneHubLogger.Args($"Client version {clientVersion} is outdated. Minimum required version: {_minimumClientVersion}"));
            
            await Clients.Caller.Client_ReceiveServerMessage(MessageSeverity.Error, 
                $"Your client version ({clientVersion}) is outdated. Minimum required version is {_minimumClientVersion}. Please update your Sphene client.").ConfigureAwait(false);
            
            // Disconnect the client
            Context.Abort();
            return;
        }

        _userClientVersions[UserUID] = clientVersion.ToString();

        var onboarded = await IsOnboardedAsync().ConfigureAwait(false);

        if (_userConnections.TryGetValue(UserUID, out var oldId))
        {
            _logger.LogCallWarning(SpheneHubLogger.Args(_contextAccessor.GetIpAddress(), "UpdatingId", oldId, Context.ConnectionId));
            _userConnections[UserUID] = Context.ConnectionId;
        }
        else
        {
            _SpheneMetrics.IncGaugeWithLabels(MetricsAPI.GaugeConnections, labels: Continent);

            if (onboarded)
            {
                try
                {
                    _logger.LogInfo("connected from {ip} (conn={connId}, ident={ident})", _contextAccessor.GetIpAddress(), Context.ConnectionId, UserCharaIdent);
                    await _onlineSyncedPairCacheService.InitPlayer(UserUID).ConfigureAwait(false);
                    await UpdateUserOnRedis().ConfigureAwait(false);
                    _userConnections[UserUID] = Context.ConnectionId;
                    await SendOnlineToAllPairedUsers().ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    TryRemoveConnectionRegistration(UserUID, Context.ConnectionId);
                    _logger.LogWarning(ex, "connect post-setup failed (conn={connId})", Context.ConnectionId);
                }
            }
            else
            {
                _userConnections[UserUID] = Context.ConnectionId;
                _logger.LogInfo("connected from {ip} (conn={connId}) - identity setup pending, presence suppressed", _contextAccessor.GetIpAddress(), Context.ConnectionId);
            }
        }

        if (onboarded)
        {
            await CheckPendingFileTransfersAsync().ConfigureAwait(false);

            // Resend the current mutual visibility state for all pairs involving this user so a
            // reconnecting client does not get stuck assuming a stale state from before the disconnect.
            await SendCurrentMutualVisibilityToUserAsync(UserUID).ConfigureAwait(false);
        }

        await base.OnConnectedAsync().ConfigureAwait(false);
    }

    /// <summary>
    /// Sends the current <see cref="Sphene.API.Dto.Visibility.MutualVisibilityDto"/> for every
    /// pair involving <paramref name="userUid"/> to that user. Used on (re)connect to ensure the
    /// client has an up-to-date view of mutual visibility, even if the state was settled while the
    /// client was offline or transitioning between zones.
    /// </summary>
    private async Task SendCurrentMutualVisibilityToUserAsync(string userUid)
    {
        try
        {
            var dtos = _mutualVisibilityTracker.GetAllCurrentStatesForUser(userUid, DateTime.UtcNow);
            var ident = await GetUserIdent(userUid).ConfigureAwait(false);
            if (string.IsNullOrEmpty(ident)) return;
            foreach (var dto in dtos)
            {
                await Clients.User(userUid).Client_UserMutualVisibilityUpdate(dto).ConfigureAwait(false);
            }
        }
        catch (Exception ex)
        {
            _logger.LogCallWarning(SpheneHubLogger.Args("Failed to resend mutual visibility on connect", userUid, ex.Message));
        }
    }

    /// <summary>
    /// Atomically drops this user's registration only while the stored connection id is still <paramref name="connectionId"/>
    /// - an older teardown must never wipe a newer reconnect.
    /// </summary>
    private static bool TryRemoveConnectionRegistration(string uid, string connectionId)
    {
        var removed = ((ICollection<KeyValuePair<string, string>>)_userConnections)
            .Remove(new KeyValuePair<string, string>(uid, connectionId));
        if (removed)
        {
            _userClientVersions.TryRemove(uid, out _);
        }
        return removed;
    }

    [Authorize(Policy = "Authenticated")]
    public override async Task OnDisconnectedAsync(Exception exception)
    {
        // Drop our registration first and atomically: if a newer reconnect already owns the user entry,
        // the user never went offline - skip all teardown so the fresh connection keeps presence state.
        if (!TryRemoveConnectionRegistration(UserUID, Context.ConnectionId))
        {
            _logger.LogCallWarning(SpheneHubLogger.Args(_contextAccessor.GetIpAddress(), "ObsoleteId", UserUID, Context.ConnectionId));
            await base.OnDisconnectedAsync(exception).ConfigureAwait(false);
            return;
        }

        _SpheneMetrics.DecGaugeWithLabels(MetricsAPI.GaugeConnections, labels: Continent);

        try
        {
            await GposeLobbyLeave().ConfigureAwait(false);

            await _onlineSyncedPairCacheService.DisposePlayer(UserUID).ConfigureAwait(false);

            _logger.LogInfo("disconnected (conn={connId}, ident={ident})", Context.ConnectionId, UserCharaIdent);
            if (exception != null)
                _logger.LogCallWarning(SpheneHubLogger.Args(_contextAccessor.GetIpAddress(), Context.ConnectionId, exception.Message, exception.StackTrace));

            // A reconnect landing mid-teardown re-registered the user already - their
            // presence now belongs to the new connection, so skip the offline announce.
            if (!_userConnections.ContainsKey(UserUID))
            {
                var onboarded = await IsOnboardedAsync().ConfigureAwait(false);

                await RemoveUserFromRedis().ConfigureAwait(false);

                _spheneCensus.ClearStatistics(UserUID);

                if (onboarded)
                {
                    await SendOfflineToAllPairedUsers().ConfigureAwait(false);
                }

                await RemoveUserFromAreaBoundSyncshellsOnOfflineAsync(UserUID).ConfigureAwait(false);

                DbContext.RemoveRange(DbContext.Files.Where(f => !f.Uploaded && f.UploaderUID == UserUID));
                await DbContext.SaveChangesAsync().ConfigureAwait(false);

                CleanupAcknowledgmentMappingsForUser(UserUID);
                await ResetMutualVisibilityForUserAsync(UserUID).ConfigureAwait(false);
            }
        }
        catch (Exception ex)
        {
            _logger.LogCallWarning(SpheneHubLogger.Args("Disconnect cleanup failed", ex.Message));
        }

        await base.OnDisconnectedAsync(exception).ConfigureAwait(false);
    }

    // Reset mutual visibility state for all pairs involving the disconnected user
    private async Task ResetMutualVisibilityForUserAsync(string userUid)
    {
        try
        {
            var now = DateTime.UtcNow;
            var results = _mutualVisibilityTracker.ProcessDisconnect(userUid, now);

            foreach (var result in results)
            {
                if (result.Dto is null)
                    continue;

                foreach (var recipientUid in result.RecipientUids)
                {
                    var ident = await GetUserIdent(recipientUid).ConfigureAwait(false);
                    if (!string.IsNullOrEmpty(ident))
                    {
                        await Clients.User(recipientUid).Client_UserMutualVisibilityUpdate(result.Dto).ConfigureAwait(false);
                    }
                }

                _logger.LogCall(SpheneHubLogger.Args("Visibility reset due to disconnect", userUid));
            }
        }
        catch (Exception ex)
        {
            _logger.LogCallWarning(SpheneHubLogger.Args("Failed to reset mutual visibility on disconnect", userUid, ex.Message));
        }
    }

    /// <summary>
    /// Extract client version from User-Agent header
    /// </summary>
    /// <param name="userAgent">The User-Agent header value</param>
    /// <returns>The extracted version or null if not found</returns>
    private static Version? ExtractClientVersionFromUserAgent(string userAgent)
    {
        if (string.IsNullOrEmpty(userAgent))
            return null;

        // User-Agent format: "Sphene/1.2.3" or "Sphene/1.2.3.456"
        var match = System.Text.RegularExpressions.Regex.Match(userAgent, @"Sphene/(\d+\.\d+\.\d+(?:\.\d+)?)");
        if (match.Success && Version.TryParse(match.Groups[1].Value, out var version))
        {
            return version;
        }

        return null;
    }

    private static string? GetKnownClientVersion(string uid)
    {
        return _userClientVersions.TryGetValue(uid, out var version) ? version : null;
    }

    // Cleanup acknowledgment mappings for a specific user
    private static void CleanupAcknowledgmentMappingsForUser(string userUid)
    {
        PruneLegacyAckSenders();
        // Clean up legacy acknowledgment mappings for this user
        var keysToRemove = new List<string>();
        
        foreach (var kvp in _acknowledgmentSenders)
        {
            if (kvp.Value.SenderUid == userUid)
            {
                keysToRemove.Add(kvp.Key);
            }
        }
        
        foreach (var key in keysToRemove)
        {
            _acknowledgmentSenders.TryRemove(key, out _);
        }
        
        // Clean up batch acknowledgment sessions for this user
        _batchAcknowledgmentTracker.CleanupSessionsForUser(userUid);

        var recentSessionKeys = _recentSessionAcknowledgments.Keys
            .Where(k => k.StartsWith(userUid + "|", StringComparison.Ordinal))
            .ToList();

        foreach (var key in recentSessionKeys)
        {
            _recentSessionAcknowledgments.TryRemove(key, out _);
        }
    }

    public async Task Client_UserAckYouUpdate(UserPermissionsDto dto)
    {
        await Clients.Caller.Client_UserAckYouUpdate(dto).ConfigureAwait(false);
    }

    public async Task Client_UserReceiveChatMessage(ChatMessageDto dto)
    {
        await Clients.Caller.Client_UserReceiveChatMessage(dto).ConfigureAwait(false);
    }

    // Receipt pushes are server-to-client only - a caller must not forge "the peer read/delivered my messages",
    // so the hub-callable side intentionally does nothing.
    public Task Client_UserChatDelivered(UserDto reader) => Task.CompletedTask;

    public Task Client_UserChatRead(UserDto reader) => Task.CompletedTask;

    // Client_UserAckOtherUpdate method removed - AckOther is controlled by other player's AckYou
}
