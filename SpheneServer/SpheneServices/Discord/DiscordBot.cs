using Discord;
using Discord.Interactions;
using Discord.Rest;
using Discord.WebSocket;
using SpheneShared.Data;
using SpheneShared.Models;
using SpheneShared.Services;
using SpheneShared.Utils;
using SpheneShared.Utils.Configuration;
using Microsoft.EntityFrameworkCore;
using Newtonsoft.Json.Linq;
using StackExchange.Redis;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace SpheneServices.Discord;

internal class DiscordBot : IHostedService
{
    private readonly DiscordBotServices _botServices;
    private readonly IConfigurationService<ServicesConfiguration> _configurationService;
    private readonly IConnectionMultiplexer _connectionMultiplexer;
    private readonly DiscordSocketClient _discordClient;
    private readonly ILogger<DiscordBot> _logger;
    private readonly IDbContextFactory<SpheneDbContext> _dbContextFactory;
    private readonly IServiceProvider _services;
    private InteractionService _interactionModule;
    private readonly CancellationTokenSource? _processReportQueueCts;
    private CancellationTokenSource? _clientConnectedCts;
    private readonly HttpClient _httpClient = new();
    private static readonly TimeSpan ChangelogPollInterval = TimeSpan.FromSeconds(30);
    private static readonly RedisKey LastPostedReleaseKey = new RedisKey("discord:changelog:lastPosted:release");
    private static readonly RedisKey LastPostedTestBuildKey = new RedisKey("discord:changelog:lastPosted:testbuild");
    private static readonly RedisKey LastPostedReleaseHashKey = new RedisKey("discord:changelog:lastPostedHash:release");
    private static readonly RedisKey LastPostedTestBuildHashKey = new RedisKey("discord:changelog:lastPostedHash:testbuild");
    private static readonly RedisKey LastPostedReleaseMessageIdKey = new RedisKey("discord:changelog:lastPostedMessageId:release");
    private static readonly RedisKey LastPostedTestBuildMessageIdKey = new RedisKey("discord:changelog:lastPostedMessageId:testbuild");
    private static readonly RedisKey LegacyFormatBackfillKey = new RedisKey("discord:changelog:legacyFormatBackfill");
    private const string LegacyBackfillVersion = "v3";

    public DiscordBot(DiscordBotServices botServices, IServiceProvider services, IConfigurationService<ServicesConfiguration> configuration,
        IDbContextFactory<SpheneDbContext> dbContextFactory,
        ILogger<DiscordBot> logger, IConnectionMultiplexer connectionMultiplexer)
    {
        _botServices = botServices;
        _services = services;
        _configurationService = configuration;
        _dbContextFactory = dbContextFactory;
        _logger = logger;
        _connectionMultiplexer = connectionMultiplexer;
        _discordClient = new(new DiscordSocketConfig()
        {
            DefaultRetryMode = RetryMode.AlwaysRetry,
            GatewayIntents = GatewayIntents.AllUnprivileged | GatewayIntents.GuildMembers
        });

        _discordClient.Log += Log;
    }

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        var token = _configurationService.GetValueOrDefault(nameof(ServicesConfiguration.DiscordBotToken), string.Empty);
        token = token.Trim().Trim('"');
        if (token.StartsWith("Bot ", StringComparison.OrdinalIgnoreCase))
        {
            token = token[4..].Trim();
        }
        if (!string.IsNullOrEmpty(token))
        {
            _logger.LogInformation("Starting DiscordBot");
            _logger.LogDebug("Using Configuration: " + _configurationService.ToString());

            _interactionModule?.Dispose();
            _interactionModule = new InteractionService(_discordClient);
            _interactionModule.Log += Log;
            await _interactionModule.AddModuleAsync(typeof(SpheneModule), _services).ConfigureAwait(false);
            await _interactionModule.AddModuleAsync(typeof(SpheneWizardModule), _services).ConfigureAwait(false);

            await _discordClient.LoginAsync(TokenType.Bot, token).ConfigureAwait(false);
            await _discordClient.StartAsync().ConfigureAwait(false);

            _discordClient.Ready += DiscordClient_Ready;
            _discordClient.InteractionCreated += async (x) =>
            {
                var ctx = new SocketInteractionContext(_discordClient, x);
                await _interactionModule.ExecuteCommandAsync(ctx, _services).ConfigureAwait(false);
            };
            _discordClient.UserJoined += OnUserJoined;

            await _botServices.Start().ConfigureAwait(false);
        }
    }

    private async Task OnUserJoined(SocketGuildUser arg)
    {
        try
        {
            using SpheneDbContext dbContext = await _dbContextFactory.CreateDbContextAsync().ConfigureAwait(false);
            var alreadyRegistered = await dbContext.LodeStoneAuth.AnyAsync(u => u.DiscordId == arg.Id).ConfigureAwait(false);
            if (alreadyRegistered)
            {
                await _botServices.AddRegisteredRoleAsync(arg).ConfigureAwait(false);
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to set user role on join");
        }
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        if (!string.IsNullOrEmpty(_configurationService.GetValueOrDefault(nameof(ServicesConfiguration.DiscordBotToken), string.Empty)))
        {
            await _botServices.Stop().ConfigureAwait(false);
            _processReportQueueCts?.Cancel();
            _clientConnectedCts?.Cancel();

            await _discordClient.LogoutAsync().ConfigureAwait(false);
            await _discordClient.StopAsync().ConfigureAwait(false);
            _interactionModule?.Dispose();
        }

        _httpClient.Dispose();
    }

    private async Task DiscordClient_Ready()
    {
        var guild = (await _discordClient.Rest.GetGuildsAsync().ConfigureAwait(false)).First();
        await _interactionModule.RegisterCommandsToGuildAsync(guild.Id, true).ConfigureAwait(false);
        _clientConnectedCts?.Cancel();
        _clientConnectedCts?.Dispose();
        _clientConnectedCts = new();
        _ = UpdateStatusAsync(_clientConnectedCts.Token);

        await CreateOrUpdateModal(guild).ConfigureAwait(false);
        _botServices.UpdateGuild(guild);
        await _botServices.LogToChannel("Bot startup complete.").ConfigureAwait(false);
        _ = UpdateVanityRoles(guild, _clientConnectedCts.Token);
        _ = RemoveUsersNotInVanityRole(_clientConnectedCts.Token);
        _ = RemoveUnregisteredUsers(_clientConnectedCts.Token);
        _ = SyncSupporterRoles(_clientConnectedCts.Token);
        _ = MonitorChangelogPostsAsync(_clientConnectedCts.Token);
    }

    private async Task UpdateVanityRoles(RestGuild guild, CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            try
            {
                Dictionary<ulong, string> vanityRoles = _configurationService.GetValueOrDefault(nameof(ServicesConfiguration.VanityRoles), new Dictionary<ulong, string>());
                if (vanityRoles.Keys.Count != _botServices.VanityRoles.Count)
                {
                    _logger.LogDebug("Updating Vanity Roles");
                    _botServices.VanityRoles.Clear();
                    foreach (var role in vanityRoles)
                    {
                        _logger.LogDebug("Adding Role: {id} => {desc}", role.Key, role.Value);

                        var restrole = guild.GetRole(role.Key);
                        if (restrole != null)
                            _botServices.VanityRoles[restrole] = role.Value;
                    }
                }

                await Task.Delay(TimeSpan.FromSeconds(30), token).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Error during UpdateVanityRoles");
            }
        }
    }

    private async Task CreateOrUpdateModal(RestGuild guild)
    {
        _logger.LogDebug("Creating Wizard: Getting Channel");

        var discordChannelForCommands = _configurationService.GetValue<ulong?>(nameof(ServicesConfiguration.DiscordChannelForCommands));
        if (discordChannelForCommands == null)
        {
            _logger.LogWarning("Creating Wizard: No channel configured");
            return;
        }

        IUserMessage? message = null;
        var socketchannel = await _discordClient.GetChannelAsync(discordChannelForCommands.Value).ConfigureAwait(false) as SocketTextChannel;
        var pinnedMessages = await socketchannel.GetPinnedMessagesAsync().ConfigureAwait(false);
        foreach (var msg in pinnedMessages)
        {
            _logger.LogDebug("Creating Wizard: Checking message id {id}, author is: {author}, hasEmbeds: {embeds}", msg.Id, msg.Author.Id, msg.Embeds.Any());
            if (msg.Author.Id == _discordClient.CurrentUser.Id
                && msg.Embeds.Any())
            {
                message = await socketchannel.GetMessageAsync(msg.Id).ConfigureAwait(false) as IUserMessage;
                break;
            }
        }

        _logger.LogDebug("Creating Wizard: Found message id: {id}", message?.Id ?? 0);

        await GenerateOrUpdateWizardMessage(socketchannel, message).ConfigureAwait(false);
    }

    private async Task GenerateOrUpdateWizardMessage(SocketTextChannel channel, IUserMessage? prevMessage)
    {
        EmbedBuilder eb = new EmbedBuilder();
        eb.WithTitle("Sphene Network Terminal Interface");
        eb.WithDescription("Press \"Start\" to access the terminal!" + Environment.NewLine + Environment.NewLine
            + "Welcome to the Sphene Network. Through this interface, you can manage your connection to the electrope network and synchronize with other souls across the realm. Follow the prompts to proceed.");
        eb.WithThumbnailUrl("https://raw.githubusercontent.com/SpheneDev/repo/main/Sphene/images/icon.png");
        var cb = new ComponentBuilder();
        cb.WithButton("Start", style: ButtonStyle.Primary, customId: "wizard-captcha:true", emote: Emoji.Parse("➡️"));
        if (prevMessage == null)
        {
            var msg = await channel.SendMessageAsync(embed: eb.Build(), components: cb.Build()).ConfigureAwait(false);
            try
            {
                await msg.PinAsync().ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Failed to pin wizard message");
            }
        }
        else
        {
            await prevMessage.ModifyAsync(p =>
            {
                p.Embed = eb.Build();
                p.Components = cb.Build();
            }).ConfigureAwait(false);
        }
    }

    private Task Log(LogMessage msg)
    {
        switch (msg.Severity)
        {
            case LogSeverity.Critical:
            case LogSeverity.Error:
                _logger.LogError(msg.Exception, msg.Message); break;
            case LogSeverity.Warning:
                _logger.LogWarning(msg.Exception, msg.Message); break;
            default:
                _logger.LogDebug(msg.Exception, msg.Message); break;
        }

        return Task.CompletedTask;
    }

    private async Task RemoveUnregisteredUsers(CancellationToken token)
    {
        var guild = (await _discordClient.Rest.GetGuildsAsync().ConfigureAwait(false)).First();
        while (!token.IsCancellationRequested)
        {
            try
            {
                await ProcessUserRoles(guild, token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // do nothing
            }
            catch (Exception ex)
            {
                await _botServices.LogToChannel($"Error during user procesing: {ex.Message}").ConfigureAwait(false);
            }

            await Task.Delay(TimeSpan.FromDays(1)).ConfigureAwait(false);
        }
    }

    private async Task ProcessUserRoles(RestGuild guild, CancellationToken token)
    {
        using SpheneDbContext dbContext = await _dbContextFactory.CreateDbContextAsync(token).ConfigureAwait(false);
        var roleId = _configurationService.GetValueOrDefault<ulong?>(nameof(ServicesConfiguration.DiscordRoleRegistered), 0);
        var kickUnregistered = _configurationService.GetValueOrDefault(nameof(ServicesConfiguration.KickNonRegisteredUsers), false);
        if (roleId == null) return;

        var registrationRole = guild.Roles.FirstOrDefault(f => f.Id == roleId.Value);
        var registeredUsers = new HashSet<ulong>(await dbContext.LodeStoneAuth.AsNoTracking().Select(c => c.DiscordId).ToListAsync().ConfigureAwait(false));

        var executionStartTime = DateTimeOffset.UtcNow;

        int processedUsers = 0;
        int addedRoles = 0;
        int kickedUsers = 0;
        int totalRoles = 0;
        int toRemoveUsers = 0;
        int freshUsers = 0;

        await _botServices.LogToChannel($"Starting to process registered users: Adding Role {registrationRole.Name}. Kick Stale Unregistered: {kickUnregistered}.").ConfigureAwait(false);

        await foreach (var userList in guild.GetUsersAsync(new RequestOptions { CancelToken = token }).ConfigureAwait(false))
        {
            _logger.LogDebug("Processing chunk of {count} users, total processed: {proc}, total roles: {total}, roles added: {added}, users kicked: {kicked}, users plan to kick: {planToKick}, fresh user: {fresh}",
                userList.Count, processedUsers, totalRoles + addedRoles, addedRoles, kickedUsers, toRemoveUsers, freshUsers);
            foreach (var user in userList)
            {
                if (user.IsBot) continue;

                if (registeredUsers.Contains(user.Id))
                {
                    bool roleAdded = await _botServices.AddRegisteredRoleAsync(user, registrationRole).ConfigureAwait(false);
                    if (roleAdded) addedRoles++;
                    else totalRoles++;
                }
                else
                {
                    if ((executionStartTime - user.JoinedAt.Value).TotalDays > 7)
                    {
                        if (kickUnregistered)
                        {
                            await _botServices.KickUserAsync(user).ConfigureAwait(false);
                            kickedUsers++;
                        }
                        else
                        {
                            toRemoveUsers++;
                        }
                    }
                    else
                    {
                        freshUsers++;
                    }
                }

                token.ThrowIfCancellationRequested();
                processedUsers++;
            }
        }

        await _botServices.LogToChannel($"Processing registered users finished. Processed {processedUsers} users, added {addedRoles} roles and kicked {kickedUsers} users").ConfigureAwait(false);
    }

    private async Task SyncSupporterRoles(CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            try
            {
                await ProcessSupporterRoles(token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // do nothing
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error during supporter role sync");
                await _botServices.LogToChannel($"Error during supporter role sync: {ex.Message}").ConfigureAwait(false);
            }

            await Task.Delay(TimeSpan.FromHours(1), token).ConfigureAwait(false);
        }
    }

    private async Task ProcessSupporterRoles(CancellationToken token)
    {
        var supporterRoleId = _configurationService.GetValueOrDefault<ulong?>(nameof(ServicesConfiguration.DiscordRoleSupporter), null);
        if (supporterRoleId == null)
        {
            _logger.LogDebug("Supporter role ID not configured, skipping sync");
            return;
        }

        var guild = (await _discordClient.Rest.GetGuildsAsync().ConfigureAwait(false)).First();
        using var dbContext = await _dbContextFactory.CreateDbContextAsync(token).ConfigureAwait(false);

        var allLodestoneAuths = await dbContext.LodeStoneAuth
            .Include(la => la.User)
            .AsNoTracking()
            .ToListAsync(token).ConfigureAwait(false);

        var reminderDays = _configurationService.GetValueOrDefault(nameof(ServicesConfiguration.KofiSupporterReminderDays), 5);
        var kofiPage = _configurationService.GetValueOrDefault(nameof(ServicesConfiguration.KofiPageUrl), string.Empty);
        var now = DateTime.UtcNow;

        int addedSupporters = 0;
        int removedSupporters = 0;
        int removedKofiRoles = 0;
        int remindersSent = 0;

        foreach (var lodestoneAuth in allLodestoneAuths)
        {
            token.ThrowIfCancellationRequested();
            if (lodestoneAuth.User == null) continue;

            var discordUser = await guild.GetUserAsync(lodestoneAuth.DiscordId).ConfigureAwait(false);
            if (discordUser == null) continue;

            var hasRole = discordUser.RoleIds.Contains(supporterRoleId.Value);
            var dbUser = await dbContext.Users.SingleOrDefaultAsync(u => u.UID == lodestoneAuth.User.UID, token).ConfigureAwait(false);
            if (dbUser == null) continue;

            var delta = ApplySupporterFlag(dbContext, dbUser, hasRole, now);
            if (delta > 0) addedSupporters++;
            else if (delta < 0) removedSupporters++;

            if (await RevokeExpiredKofiRoleAsync(dbContext, dbUser, lodestoneAuth.DiscordId, hasRole, now).ConfigureAwait(false))
                removedKofiRoles++;

            if (await SendExpiryReminderAsync(dbContext, dbUser, lodestoneAuth.DiscordId, now, reminderDays, kofiPage).ConfigureAwait(false))
                remindersSent++;
        }

        if (addedSupporters > 0 || removedSupporters > 0 || removedKofiRoles > 0 || remindersSent > 0)
        {
            await dbContext.SaveChangesAsync(token).ConfigureAwait(false);
            await _botServices.LogToChannel(
                $"Supporter sync complete. Added: {addedSupporters}, Removed: {removedSupporters}, " +
                $"Ko-fi roles revoked: {removedKofiRoles}, expiry reminders sent: {remindersSent}").ConfigureAwait(false);
        }
        else
        {
            _logger.LogDebug("Supporter role sync complete. No changes needed.");
        }
    }

    /// <summary>IsSupporter is the union of the Discord supporter role and live
    /// Ko-fi credit - returns +1 when the flag was enabled, -1 when disabled.</summary>
    private int ApplySupporterFlag(SpheneDbContext dbContext, User dbUser, bool hasRole, DateTime now)
    {
        var hasCredit = dbUser.SupporterUntilUtc > now;
        var shouldBeSupporter = hasRole || hasCredit;

        if (shouldBeSupporter && !dbUser.IsSupporter)
        {
            dbUser.IsSupporter = true;
            dbContext.Users.Update(dbUser);
            _logger.LogInformation("User {uid} marked as supporter (role: {hasRole}, credit: {hasCredit})", dbUser.UID, hasRole, hasCredit);
            return 1;
        }
        if (!shouldBeSupporter && dbUser.IsSupporter)
        {
            dbUser.IsSupporter = false;
            dbContext.Users.Update(dbUser);
            _logger.LogInformation("User {uid} supporter status removed (no role, no credit)", dbUser.UID);
            return -1;
        }
        return 0;
    }

    /// <summary>Roles granted by a Ko-fi payment get revoked once the credit lapses;
    /// roles from other sources (Patreon, manual) are never touched here.</summary>
    private async Task<bool> RevokeExpiredKofiRoleAsync(SpheneDbContext dbContext, User dbUser,
        ulong discordId, bool hasRole, DateTime now)
    {
        if (!dbUser.SupporterRoleFromKofi || dbUser.SupporterUntilUtc > now)
            return false;

        dbUser.SupporterRoleFromKofi = false;
        dbContext.Users.Update(dbUser);
        if (!hasRole) return false;

        await _botServices.RemoveSupporterRoleAsync(discordId).ConfigureAwait(false);
        _logger.LogInformation("User {uid} Ko-fi supporter role removed (credit expired)", dbUser.UID);
        return true;
    }

    /// <summary>Sends the expiry reminder DM once per credit window - the stored
    /// notice marker is per <c>SupporterUntilUtc</c> instant, so a new payment
    /// automatically re-arms the reminder for the extended window.</summary>
    private async Task<bool> SendExpiryReminderAsync(SpheneDbContext dbContext, User dbUser,
        ulong discordId, DateTime now, int reminderDays, string kofiPage)
    {
        if (dbUser.SupporterUntilUtc is not { } until || until <= now) return false;
        if (until - now > TimeSpan.FromDays(reminderDays)) return false;
        if (dbUser.SupporterNoticeForUtc == until) return false;

        var renewHint = string.IsNullOrWhiteSpace(kofiPage) ? string.Empty : $" You can extend it here: {kofiPage}";
        var sent = await _botServices.SendDirectMessageAsync(discordId,
            $"Heads up! Your supporter perks expire on {until:yyyy-MM-dd} UTC.{renewHint}").ConfigureAwait(false);
        if (!sent) return false;

        dbUser.SupporterNoticeForUtc = until;
        dbContext.Users.Update(dbUser);
        _logger.LogInformation("Sent supporter expiry reminder to user {uid} (expires {until})", dbUser.UID, until);
        return true;
    }

    private async Task RemoveUsersNotInVanityRole(CancellationToken token)
    {
        var guild = (await _discordClient.Rest.GetGuildsAsync().ConfigureAwait(false)).First();

        while (!token.IsCancellationRequested)
        {
            try
            {
                _logger.LogDebug($"Cleaning up Vanity UIDs");
                await _botServices.LogToChannel("Cleaning up Vanity UIDs").ConfigureAwait(false);
                _logger.LogDebug("Getting rest guild {guildName}", guild.Name);
                var restGuild = await _discordClient.Rest.GetGuildAsync(guild.Id).ConfigureAwait(false);

                Dictionary<ulong, string> allowedRoleIds = _configurationService.GetValueOrDefault(nameof(ServicesConfiguration.VanityRoles), new Dictionary<ulong, string>());
                _logger.LogDebug($"Allowed role ids: {string.Join(", ", allowedRoleIds)}");

                if (allowedRoleIds.Any())
                {
                    using var db = await _dbContextFactory.CreateDbContextAsync().ConfigureAwait(false);

                    var aliasedUsers = await db.LodeStoneAuth.Include("User")
                        .Where(c => c.User != null && !string.IsNullOrEmpty(c.User.Alias)).ToListAsync().ConfigureAwait(false);

                    foreach (var lodestoneAuth in aliasedUsers)
                    {
                        await CheckVanityForUser(restGuild, allowedRoleIds, db, lodestoneAuth, token).ConfigureAwait(false);

                        await Task.Delay(1000, token).ConfigureAwait(false);
                    }
                }
                else
                {
                    _logger.LogDebug("No roles for command defined, no cleanup performed");
                }
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Something failed during checking vanity user uids");
            }

            _logger.LogDebug("Vanity UID cleanup complete");
            await Task.Delay(TimeSpan.FromHours(12), token).ConfigureAwait(false);
        }
    }

    private async Task CheckVanityForUser(RestGuild restGuild, Dictionary<ulong, string> allowedRoleIds, SpheneDbContext db, LodeStoneAuth lodestoneAuth, CancellationToken token)
    {
        var discordUser = await restGuild.GetUserAsync(lodestoneAuth.DiscordId).ConfigureAwait(false);
        _logger.LogDebug($"Checking User: {lodestoneAuth.DiscordId}, {lodestoneAuth.User.UID} ({lodestoneAuth.User.Alias}), User in Roles: {string.Join(", ", discordUser?.RoleIds ?? new List<ulong>())}");

        if (discordUser == null || !discordUser.RoleIds.Any(u => allowedRoleIds.Keys.Contains(u)))
        {
            _logger.LogDebug($"User {lodestoneAuth.User.UID} not in allowed roles, deleting alias");
            await _botServices.LogToChannel($"VANITY UID REMOVAL: <@{lodestoneAuth.DiscordId}> - UID: {lodestoneAuth.User.UID}, Vanity: {lodestoneAuth.User.Alias}").ConfigureAwait(false);
            lodestoneAuth.User.Alias = null;
            var secondaryUsers = await db.Auth.Include(u => u.User).Where(u => u.PrimaryUserUID == lodestoneAuth.User.UID).ToListAsync().ConfigureAwait(false);
            foreach (var secondaryUser in secondaryUsers)
            {
                _logger.LogDebug($"Secondary User {secondaryUser.User.UID} not in allowed roles, deleting alias");

                secondaryUser.User.Alias = null;
                db.Update(secondaryUser.User);
            }
            db.Update(lodestoneAuth.User);
            await db.SaveChangesAsync(token).ConfigureAwait(false);
        }
    }

    private async Task UpdateStatusAsync(CancellationToken token)
    {
        var db = _connectionMultiplexer.GetDatabase();
        while (!token.IsCancellationRequested)
        {
            try
            {
                // Sorted-set presence counter - prunes expired entries, then O(1)-ish
                // count instead of scanning the whole Redis keyspace every tick.
                var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
                await db.SortedSetRemoveRangeByScoreAsync(OnlinePresence.OnlineUidsKey, double.NegativeInfinity, now).ConfigureAwait(false);
                var onlineUsers = await db.SortedSetLengthAsync(OnlinePresence.OnlineUidsKey).ConfigureAwait(false);

                _logger.LogDebug("Users online: {onlineUsers}", onlineUsers);
                await _discordClient.SetActivityAsync(new CustomStatusGame("Your Registration Hub")).ConfigureAwait(false);
                await Task.Delay(TimeSpan.FromSeconds(10), token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to update bot status");
                try
                {
                    await Task.Delay(TimeSpan.FromSeconds(30), token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
            }
        }
    }

    private async Task MonitorChangelogPostsAsync(CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            try
            {
                await CheckAndPostChangelogAsync(token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Changelog monitor failed");
            }

            await Task.Delay(ChangelogPollInterval, token).ConfigureAwait(false);
        }
    }

    private async Task CheckAndPostChangelogAsync(CancellationToken token)
    {
        var releaseChannelId = _configurationService.GetValueOrDefault<ulong?>(nameof(ServicesConfiguration.DiscordChannelForReleaseChangelogs), null);
        var testBuildChannelId = _configurationService.GetValueOrDefault<ulong?>(nameof(ServicesConfiguration.DiscordChannelForTestBuildChangelogs), null);
        if (releaseChannelId == null && testBuildChannelId == null)
        {
            return;
        }

        var pluginMaster = await TryFetchPluginMasterAsync(token).ConfigureAwait(false);
        if (pluginMaster == null)
        {
            return;
        }

        var release = pluginMaster.Value.Release;
        var testBuild = pluginMaster.Value.TestBuild;

        using var changelogDoc = await TryFetchChangelogJsonAsync(token).ConfigureAwait(false);
        if (changelogDoc == null)
        {
            return;
        }

        try
        {
            await BackfillLegacyChangelogPostsAsync(changelogDoc, releaseChannelId, testBuildChannelId, token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Legacy changelog backfill failed; continuing with regular changelog posting");
        }

        if (releaseChannelId != null && release.Version != null && release.DownloadUrl != null)
        {
            await TryPostSingleChangelogAsync(
                channelId: releaseChannelId.Value,
                changelogDoc: changelogDoc,
                expectedVersion: release.Version,
                expectedIsPrerelease: false,
                expectedDownloadUrl: release.DownloadUrl,
                lastPostedRedisKey: LastPostedReleaseKey,
                lastPostedHashRedisKey: LastPostedReleaseHashKey,
                lastPostedMessageIdRedisKey: LastPostedReleaseMessageIdKey,
                token).ConfigureAwait(false);
        }

        if (testBuildChannelId != null && testBuild.Version != null && testBuild.DownloadUrl != null)
        {
            await TryPostSingleChangelogAsync(
                channelId: testBuildChannelId.Value,
                changelogDoc: changelogDoc,
                expectedVersion: testBuild.Version,
                expectedIsPrerelease: true,
                expectedDownloadUrl: testBuild.DownloadUrl,
                lastPostedRedisKey: LastPostedTestBuildKey,
                lastPostedHashRedisKey: LastPostedTestBuildHashKey,
                lastPostedMessageIdRedisKey: LastPostedTestBuildMessageIdKey,
                token).ConfigureAwait(false);
        }
    }

    private async Task TryPostSingleChangelogAsync(
        ulong channelId,
        JsonDocument changelogDoc,
        string expectedVersion,
        bool expectedIsPrerelease,
        string expectedDownloadUrl,
        RedisKey lastPostedRedisKey,
        RedisKey lastPostedHashRedisKey,
        RedisKey lastPostedMessageIdRedisKey,
        CancellationToken token)
    {
        if (!TryFindChangelogEntry(changelogDoc, expectedVersion, expectedIsPrerelease, out var entry))
        {
            return;
        }

        var canonicalVersion = NormalizeChangelogVersion(expectedVersion);
        var buildAvailable = await IsUrlAvailableAsync(expectedDownloadUrl, token).ConfigureAwait(false);
        if (!buildAvailable)
        {
            return;
        }

        var channel = await _discordClient.GetChannelAsync(channelId).ConfigureAwait(false) as IMessageChannel;
        if (channel == null)
        {
            return;
        }

        var db = _connectionMultiplexer.GetDatabase();
        var expectedEmbedTitle = $"{(expectedIsPrerelease ? "Sphene Testbuild" : "Sphene Release")} {canonicalVersion}";
        var expectedFooterPrefix = BuildChangelogFooterPrefix(canonicalVersion, expectedIsPrerelease);
        var (embed, fingerprint) = BuildChangelogEmbedWithFingerprint(entry, canonicalVersion, expectedIsPrerelease);

        var lastPosted = await db.StringGetAsync(lastPostedRedisKey).ConfigureAwait(false);
        var lastPostedMessageIdRaw = await db.StringGetAsync(lastPostedMessageIdRedisKey).ConfigureAwait(false);

        // 1. Fast Path: Check if we have a valid known message ID in Redis
        if (!lastPosted.IsNullOrEmpty && string.Equals(NormalizeChangelogVersion(lastPosted.ToString()), canonicalVersion, StringComparison.OrdinalIgnoreCase))
        {
            if (!lastPostedMessageIdRaw.IsNullOrEmpty && ulong.TryParse(lastPostedMessageIdRaw.ToString(), out var msgId))
            {
                var message = await channel.GetMessageAsync(msgId).ConfigureAwait(false) as IUserMessage;
                if (message != null)
                {
                    var existingEmbed = FindEmbedForChangelogIdentity(message.Embeds, canonicalVersion, expectedIsPrerelease)
                                       ?? message.Embeds.FirstOrDefault(e => FooterMatches(e.Footer?.Text, expectedFooterPrefix))
                                       ?? message.Embeds.FirstOrDefault(e => string.Equals(e.Title, expectedEmbedTitle, StringComparison.OrdinalIgnoreCase));
                    var existingFingerprint = TryExtractChangelogFingerprint(existingEmbed?.Footer?.Text);

                    if (string.Equals(existingFingerprint, fingerprint, StringComparison.OrdinalIgnoreCase))
                    {
                        await db.StringSetAsync(lastPostedHashRedisKey, fingerprint).ConfigureAwait(false);
                        return;
                    }

                    await message.ModifyAsync(p => p.Embed = embed).ConfigureAwait(false);
                    await db.StringSetAsync(lastPostedHashRedisKey, fingerprint).ConfigureAwait(false);
                    return;
                }
            }
        }

        // 2. Fallback Path: Scan channel history
        // We do this if:
        // - Redis was empty (lost state)
        // - OR Redis had state but the message was deleted or not found
        // - OR we just want to be sure before posting a duplicate
        var found = await TryFindChangelogMessageAsync(channel, canonicalVersion, expectedIsPrerelease, token).ConfigureAwait(false);
        if (found != null)
        {
            var (existingMessage, existingFingerprint) = found.Value;
            if (!string.Equals(existingFingerprint, fingerprint, StringComparison.OrdinalIgnoreCase))
            {
                await existingMessage.ModifyAsync(p => p.Embed = embed).ConfigureAwait(false);
            }

            await db.StringSetAsync(lastPostedRedisKey, canonicalVersion).ConfigureAwait(false);
            await db.StringSetAsync(lastPostedHashRedisKey, fingerprint).ConfigureAwait(false);
            await db.StringSetAsync(lastPostedMessageIdRedisKey, existingMessage.Id.ToString()).ConfigureAwait(false);
            return;
        }

        var posted = await channel.SendMessageAsync(embed: embed).ConfigureAwait(false);
        await db.StringSetAsync(lastPostedRedisKey, canonicalVersion).ConfigureAwait(false);
        await db.StringSetAsync(lastPostedHashRedisKey, fingerprint).ConfigureAwait(false);
        await db.StringSetAsync(lastPostedMessageIdRedisKey, posted.Id.ToString()).ConfigureAwait(false);
    }

    private async Task BackfillLegacyChangelogPostsAsync(JsonDocument changelogDoc, ulong? releaseChannelId, ulong? testBuildChannelId, CancellationToken token)
    {
        var db = _connectionMultiplexer.GetDatabase();
        var backfillState = await db.StringGetAsync(LegacyFormatBackfillKey).ConfigureAwait(false);
        if (!backfillState.IsNullOrEmpty && string.Equals(backfillState.ToString(), LegacyBackfillVersion, StringComparison.Ordinal))
        {
            return;
        }

        int updatedCount = 0;
        if (releaseChannelId != null)
        {
            updatedCount += await BackfillLegacyChangelogPostsForChannelAsync(releaseChannelId.Value, changelogDoc, false, token).ConfigureAwait(false);
        }

        if (testBuildChannelId != null)
        {
            updatedCount += await BackfillLegacyChangelogPostsForChannelAsync(testBuildChannelId.Value, changelogDoc, true, token).ConfigureAwait(false);
        }

        await db.StringSetAsync(LegacyFormatBackfillKey, LegacyBackfillVersion).ConfigureAwait(false);
        _logger.LogDebug("Changelog backfill finished. Updated messages: {count}", updatedCount);
    }

    private async Task<int> BackfillLegacyChangelogPostsForChannelAsync(ulong channelId, JsonDocument changelogDoc, bool isPrerelease, CancellationToken token)
    {
        var channel = await _discordClient.GetChannelAsync(channelId).ConfigureAwait(false) as IMessageChannel;
        if (channel == null)
        {
            return 0;
        }

        int updatedCount = 0;
        var botUserId = _discordClient.CurrentUser?.Id;
        var messages = await channel.GetMessagesAsync(1000).FlattenAsync().ConfigureAwait(false);
        foreach (var message in messages)
        {
            token.ThrowIfCancellationRequested();
            if (botUserId != null && message.Author.Id != botUserId.Value)
            {
                continue;
            }

            if (message is not IUserMessage userMessage)
            {
                continue;
            }

            if (!TryExtractChangelogIdentity(message.Embeds, isPrerelease, out var version, out var existingFingerprint))
            {
                continue;
            }

            if (!TryFindChangelogEntry(changelogDoc, version, isPrerelease, out var entry))
            {
                continue;
            }

            var (newEmbed, newFingerprint) = BuildChangelogEmbedWithFingerprint(entry, version, isPrerelease);
            if (string.Equals(existingFingerprint, newFingerprint, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            try
            {
                await userMessage.ModifyAsync(p => p.Embed = newEmbed).ConfigureAwait(false);
                updatedCount++;
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Failed to backfill changelog message {messageId}", userMessage.Id);
            }
        }

        return updatedCount;
    }

    private async Task<(IUserMessage Message, string? Fingerprint)?> TryFindChangelogMessageAsync(IMessageChannel channel, string expectedVersion, bool expectedIsPrerelease, CancellationToken token)
    {
        var botUserId = _discordClient.CurrentUser?.Id;
        var canonicalExpectedVersion = NormalizeChangelogVersion(expectedVersion);
        try
        {
            var messages = await channel.GetMessagesAsync(100).FlattenAsync().ConfigureAwait(false);
            foreach (var message in messages)
            {
                token.ThrowIfCancellationRequested();

                if (botUserId != null && message.Author.Id != botUserId.Value)
                {
                    continue;
                }

                foreach (var embed in message.Embeds)
                {
                    if (EmbedMatchesChangelogIdentity(embed, canonicalExpectedVersion, expectedIsPrerelease))
                    {
                        if (message is IUserMessage userMessage)
                        {
                            return (userMessage, TryExtractChangelogFingerprint(embed.Footer?.Text));
                        }
                    }
                }
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Failed to check channel history for changelog post");
        }

        return null;
    }

    private static IEmbed? FindEmbedForChangelogIdentity(IEnumerable<IEmbed> embeds, string expectedVersion, bool expectedIsPrerelease)
    {
        var canonicalExpected = NormalizeChangelogVersion(expectedVersion);
        foreach (var embed in embeds)
        {
            if (EmbedMatchesChangelogIdentity(embed, canonicalExpected, expectedIsPrerelease))
            {
                return embed;
            }
        }

        return null;
    }

    private static bool EmbedMatchesChangelogIdentity(IEmbed embed, string expectedVersion, bool expectedIsPrerelease)
    {
        if (TryExtractIdentityFromFooter(embed.Footer?.Text, out var footerVersion, out var footerIsPrerelease))
        {
            return footerIsPrerelease == expectedIsPrerelease
                && string.Equals(NormalizeChangelogVersion(footerVersion), expectedVersion, StringComparison.OrdinalIgnoreCase);
        }

        if (TryExtractIdentityFromTitle(embed.Title, out var titleVersion, out var titleIsPrerelease))
        {
            return titleIsPrerelease == expectedIsPrerelease
                && string.Equals(NormalizeChangelogVersion(titleVersion), expectedVersion, StringComparison.OrdinalIgnoreCase);
        }

        return false;
    }

    private static bool TryExtractChangelogIdentity(IEnumerable<IEmbed> embeds, bool expectedIsPrerelease, out string version, out string? fingerprint)
    {
        foreach (var embed in embeds)
        {
            if (TryExtractIdentityFromFooter(embed.Footer?.Text, out var footerVersion, out var footerIsPrerelease))
            {
                if (footerIsPrerelease == expectedIsPrerelease)
                {
                    version = footerVersion;
                    fingerprint = TryExtractChangelogFingerprint(embed.Footer?.Text);
                    return true;
                }

                continue;
            }

            if (TryExtractIdentityFromTitle(embed.Title, out var titleVersion, out var titleIsPrerelease))
            {
                if (titleIsPrerelease == expectedIsPrerelease)
                {
                    version = titleVersion;
                    fingerprint = TryExtractChangelogFingerprint(embed.Footer?.Text);
                    return true;
                }
            }
        }

        version = string.Empty;
        fingerprint = null;
        return false;
    }

    private static bool TryExtractIdentityFromFooter(string? footerText, out string version, out bool isPrerelease)
    {
        version = string.Empty;
        isPrerelease = false;
        if (string.IsNullOrWhiteSpace(footerText))
        {
            return false;
        }

        var trimmed = footerText.Trim();
        var revIndex = trimmed.IndexOf(" rev ", StringComparison.OrdinalIgnoreCase);
        if (revIndex > 0)
        {
            trimmed = trimmed[..revIndex].Trim();
        }

        const string testPrefix = "changelog testbuild ";
        if (trimmed.StartsWith(testPrefix, StringComparison.OrdinalIgnoreCase))
        {
            version = NormalizeChangelogVersion(trimmed[testPrefix.Length..].Trim());
            isPrerelease = true;
            return !string.IsNullOrWhiteSpace(version);
        }

        const string releasePrefix = "changelog release ";
        if (trimmed.StartsWith(releasePrefix, StringComparison.OrdinalIgnoreCase))
        {
            version = NormalizeChangelogVersion(trimmed[releasePrefix.Length..].Trim());
            isPrerelease = false;
            return !string.IsNullOrWhiteSpace(version);
        }

        return false;
    }

    private static bool TryExtractIdentityFromTitle(string? title, out string version, out bool isPrerelease)
    {
        version = string.Empty;
        isPrerelease = false;
        if (string.IsNullOrWhiteSpace(title))
        {
            return false;
        }

        var trimmed = title.Trim();
        const string testPrefix = "Sphene Testbuild ";
        if (trimmed.StartsWith(testPrefix, StringComparison.OrdinalIgnoreCase))
        {
            version = NormalizeChangelogVersion(trimmed[testPrefix.Length..].Trim());
            isPrerelease = true;
            return !string.IsNullOrWhiteSpace(version);
        }

        const string releasePrefix = "Sphene Release ";
        if (trimmed.StartsWith(releasePrefix, StringComparison.OrdinalIgnoreCase))
        {
            version = NormalizeChangelogVersion(trimmed[releasePrefix.Length..].Trim());
            isPrerelease = false;
            return !string.IsNullOrWhiteSpace(version);
        }

        return false;
    }

    private (Embed Embed, string Fingerprint) BuildChangelogEmbedWithFingerprint(JsonElement entry, string version, bool isPrerelease)
    {
        var header = isPrerelease ? "Sphene Testbuild" : "Sphene Release";
        var eb = new EmbedBuilder()
            .WithColor(isPrerelease ? Color.Orange : Color.Green)
            .WithTimestamp(DateTimeOffset.UtcNow);

        var title = entry.TryGetProperty("title", out var tProp) && tProp.ValueKind == JsonValueKind.String ? tProp.GetString() : null;
        var description = entry.TryGetProperty("description", out var dProp) && dProp.ValueKind == JsonValueKind.String ? dProp.GetString() : null;

        var descBuilder = new System.Text.StringBuilder();
        descBuilder.AppendLine($"# {header} {version}");

        var cleanedTitle = NormalizeChangelogEntryTitleLine(title);
        var cleanedTitleTrimmed = SanitizeChangelogTextLine(cleanedTitle);
        if (!string.IsNullOrWhiteSpace(cleanedTitleTrimmed) && IsRedundantChangelogTitleLine(cleanedTitleTrimmed, header, version))
        {
            cleanedTitleTrimmed = null;
        }
        if (!string.IsNullOrWhiteSpace(cleanedTitleTrimmed))
        {
            descBuilder.AppendLine();
            descBuilder.AppendLine(cleanedTitleTrimmed);
        }
        var cleanedDescription = SanitizeChangelogTextLine(description);
        if (!string.IsNullOrWhiteSpace(cleanedDescription))
        {
            if (descBuilder.Length > 0) descBuilder.AppendLine();
            descBuilder.AppendLine(cleanedDescription);
        }

        var changesText = FormatChangelogChanges(entry, maxChars: 2500);
        if (!string.IsNullOrWhiteSpace(changesText))
        {
            if (descBuilder.Length > 0) descBuilder.AppendLine();
            descBuilder.AppendLine(changesText);
        }

        var finalDesc = descBuilder.ToString().Trim();
        if (finalDesc.Length > 4096)
        {
            finalDesc = finalDesc[..4093] + "...";
        }

        eb.WithDescription(finalDesc);
        var fingerprint = ComputeChangelogFingerprint(header, version, finalDesc);
        var footerPrefix = BuildChangelogFooterPrefix(version, isPrerelease);
        eb.WithFooter($"{footerPrefix} rev {fingerprint}");
        return (eb.Build(), fingerprint);
    }

    private static string BuildChangelogFooterPrefix(string version, bool isPrerelease)
    {
        return $"changelog {(isPrerelease ? "testbuild" : "release")} {version}";
    }

    private static bool FooterMatches(string? footerText, string expectedFooterPrefix)
    {
        if (string.IsNullOrWhiteSpace(footerText))
        {
            return false;
        }

        return footerText.TrimStart().StartsWith(expectedFooterPrefix, StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsRedundantChangelogTitleLine(string titleLine, string header, string version)
    {
        var expected = $"{header} {version}";
        if (titleLine.Equals(expected, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (titleLine.StartsWith(expected, StringComparison.OrdinalIgnoreCase))
        {
            var remainder = titleLine[expected.Length..].Trim();
            return string.IsNullOrEmpty(remainder) || remainder is ":" or "-" or "-" or "-";
        }

        return false;
    }

    private static string? TryExtractChangelogFingerprint(string? footerText)
    {
        if (string.IsNullOrWhiteSpace(footerText))
        {
            return null;
        }

        var trimmed = footerText.Trim();
        var revIndex = trimmed.IndexOf("rev ", StringComparison.OrdinalIgnoreCase);
        if (revIndex >= 0)
        {
            var value = trimmed[(revIndex + 4)..].Trim();
            var end = value.IndexOf(' ');
            if (end > 0)
            {
                value = value[..end];
            }
            return string.IsNullOrWhiteSpace(value) ? null : value;
        }

        return null;
    }

    private static string ComputeChangelogFingerprint(string header, string version, string finalDescription)
    {
        var input = $"{header}|{version}|{finalDescription}";
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(input));
        return Convert.ToHexString(hash)[..8].ToLowerInvariant();
    }

    private static string? NormalizeChangelogEntryTitleLine(string? title)
    {
        if (string.IsNullOrWhiteSpace(title))
        {
            return null;
        }

        var text = title.Trim();
        if (text[0] != '[')
        {
            return text;
        }

        var end = text.IndexOf(']');
        if (end <= 0 || end > 16)
        {
            return text;
        }

        var tag = text[1..end].Trim();
        if (!LooksLikeShortDateTag(tag))
        {
            return text;
        }

        var remainder = text[(end + 1)..].Trim();
        return string.IsNullOrWhiteSpace(remainder) ? null : remainder;
    }

    private static string? SanitizeChangelogTextLine(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        var lines = value.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');
        var cleanedLines = new List<string>(lines.Length);
        foreach (var originalLine in lines)
        {
            var text = originalLine.Trim();
            while (text.StartsWith('>'))
            {
                text = text[1..].TrimStart();
            }

            while (text.StartsWith('#'))
            {
                text = text[1..].TrimStart();
            }

            cleanedLines.Add(text);
        }

        var normalized = string.Join(Environment.NewLine, cleanedLines).Trim();

        return string.IsNullOrWhiteSpace(normalized) ? null : normalized;
    }

    private static bool LooksLikeShortDateTag(string tag)
    {
        if (tag.Length != 8)
        {
            return false;
        }

        return char.IsDigit(tag[0]) &&
               char.IsDigit(tag[1]) &&
               tag[2] == '-' &&
               char.IsDigit(tag[3]) &&
               char.IsDigit(tag[4]) &&
               tag[5] == '-' &&
               char.IsDigit(tag[6]) &&
               char.IsDigit(tag[7]);
    }

    private string FormatChangelogChanges(JsonElement entry, int maxChars)
    {
        if (!entry.TryGetProperty("changes", out var changesProp) || changesProp.ValueKind != JsonValueKind.Array)
        {
            return string.Empty;
        }

        var builder = new System.Text.StringBuilder();
        foreach (var change in changesProp.EnumerateArray())
        {
            if (builder.Length >= maxChars)
            {
                break;
            }

            if (change.ValueKind == JsonValueKind.String)
            {
                var line = SanitizeChangelogTextLine(change.GetString());
                if (!string.IsNullOrWhiteSpace(line))
                {
                    AppendLineBounded(builder, $"• {line.Trim()}", maxChars);
                }
            }
            else if (change.ValueKind == JsonValueKind.Object)
            {
                string text = string.Empty;
                if (change.TryGetProperty("description", out var cdProp) && cdProp.ValueKind == JsonValueKind.String)
                {
                    text = SanitizeChangelogTextLine(cdProp.GetString()) ?? string.Empty;
                }

                var hasSub = change.TryGetProperty("sub", out var subProp) && subProp.ValueKind == JsonValueKind.Array;
                var groupedSubItems = hasSub ? GroupChangelogSubItems(subProp) : new List<ChangelogSubSection>();
                if (hasSub && groupedSubItems.Count == 0)
                {
                    continue;
                }

                var headerText = text.Trim();
                if (!string.IsNullOrWhiteSpace(headerText) && hasSub)
                {
                    if (builder.Length > 0)
                    {
                        AppendNewLineBounded(builder, maxChars);
                    }
                    AppendLineBounded(builder, $"## {headerText}", maxChars);
                }
                else if (!string.IsNullOrWhiteSpace(headerText))
                {
                    AppendLineBounded(builder, $"• {headerText}", maxChars);
                }

                if (hasSub)
                {
                    var printedAnySection = false;
                    foreach (var section in groupedSubItems)
                    {
                        if (builder.Length >= maxChars)
                        {
                            break;
                        }

                        if (!string.IsNullOrWhiteSpace(section.Heading))
                        {
                            if (printedAnySection)
                            {
                                AppendNewLineBounded(builder, maxChars);
                            }

                            AppendLineBounded(builder, $"- **{section.Heading}**", maxChars);
                        }

                        foreach (var item in section.Items)
                        {
                            if (builder.Length >= maxChars)
                            {
                                break;
                            }

                            if (!string.IsNullOrWhiteSpace(item))
                            {
                                AppendLineBounded(builder, $"  - {item}", maxChars);
                            }
                        }

                        printedAnySection = true;
                    }
                }
            }
        }

        return builder.ToString().Trim();
    }

    private static void AppendLineBounded(System.Text.StringBuilder builder, string line, int maxChars)
    {
        if (builder.Length >= maxChars || string.IsNullOrWhiteSpace(line))
        {
            return;
        }

        var remaining = maxChars - builder.Length;
        if (remaining <= 0)
        {
            return;
        }

        if (line.Length + Environment.NewLine.Length > remaining)
        {
            var slice = Math.Max(0, remaining - Environment.NewLine.Length - 3);
            if (slice <= 0)
            {
                return;
            }

            builder.Append(line[..slice]);
            builder.Append("...");
            builder.AppendLine();
            return;
        }

        builder.AppendLine(line);
    }

    private static List<ChangelogSubSection> GroupChangelogSubItems(JsonElement subProp)
    {
        var sections = new List<ChangelogSubSection>();
        ChangelogSubSection? activeSection = null;

        foreach (var sub in subProp.EnumerateArray())
        {
            if (TryParseSubcategoryItems(sub, out var parsedSection))
            {
                sections.Add(parsedSection);
                activeSection = parsedSection;
                continue;
            }

            var rawText = SanitizeChangelogTextLine(ExtractSubText(sub));
            if (string.IsNullOrWhiteSpace(rawText))
            {
                continue;
            }

            var normalized = TrimBulletPrefix(rawText.Trim());
            if (string.IsNullOrWhiteSpace(normalized))
            {
                continue;
            }

            if (TryExtractPrefixSection(normalized, out var heading, out var content))
            {
                activeSection = new ChangelogSubSection(heading);
                sections.Add(activeSection);

                if (!string.IsNullOrWhiteSpace(content))
                {
                    activeSection.Items.Add(content);
                }

                continue;
            }

            if (activeSection == null)
            {
                activeSection = new ChangelogSubSection(string.Empty);
                sections.Add(activeSection);
            }

            activeSection.Items.Add(normalized);
        }

        return sections;
    }

    private static bool TryParseSubcategoryItems(JsonElement sub, out ChangelogSubSection section)
    {
        section = new ChangelogSubSection(string.Empty);

        if (sub.ValueKind != JsonValueKind.Object ||
            !sub.TryGetProperty("subcategory", out var subcategoryProp) ||
            subcategoryProp.ValueKind != JsonValueKind.String ||
            !sub.TryGetProperty("items", out var itemsProp) ||
            itemsProp.ValueKind != JsonValueKind.Array)
        {
            return false;
        }

        var heading = SanitizeChangelogTextLine(subcategoryProp.GetString())?.Trim() ?? string.Empty;
        section = new ChangelogSubSection(heading);

        foreach (var item in itemsProp.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.String)
            {
                continue;
            }

            var normalized = SanitizeChangelogTextLine(item.GetString());
            if (string.IsNullOrWhiteSpace(normalized))
            {
                continue;
            }

            section.Items.Add(TrimBulletPrefix(normalized.Trim()));
        }

        return section.Items.Count > 0 || !string.IsNullOrWhiteSpace(section.Heading);
    }

    private static string ExtractSubText(JsonElement sub)
    {
        if (sub.ValueKind == JsonValueKind.String)
        {
            return sub.GetString() ?? string.Empty;
        }

        if (sub.ValueKind == JsonValueKind.Object &&
            sub.TryGetProperty("description", out var sdProp) &&
            sdProp.ValueKind == JsonValueKind.String)
        {
            return sdProp.GetString() ?? string.Empty;
        }

        return string.Empty;
    }

    private static string TrimBulletPrefix(string value)
    {
        if (value.StartsWith("- ", StringComparison.Ordinal))
        {
            return value[2..];
        }

        if (value.StartsWith("* ", StringComparison.Ordinal))
        {
            return value[2..];
        }

        if (value.StartsWith("• ", StringComparison.Ordinal))
        {
            return value[2..];
        }

        return value;
    }

    private static bool TryExtractPrefixSection(string value, out string heading, out string content)
    {
        heading = string.Empty;
        content = string.Empty;

        var separatorIndex = value.IndexOf(':', StringComparison.Ordinal);
        if (separatorIndex <= 0)
        {
            return false;
        }

        var parsedHeading = value[..separatorIndex].Trim();
        if (string.IsNullOrWhiteSpace(parsedHeading))
        {
            return false;
        }

        heading = parsedHeading;
        content = value[(separatorIndex + 1)..].Trim();
        return true;
    }

    private static void AppendNewLineBounded(System.Text.StringBuilder builder, int maxChars)
    {
        if (builder.Length + Environment.NewLine.Length > maxChars)
        {
            return;
        }

        builder.AppendLine();
    }

    private sealed class ChangelogSubSection
    {
        public ChangelogSubSection(string heading)
        {
            Heading = heading;
        }

        public string Heading { get; }
        public List<string> Items { get; } = new();
    }

    private async Task<(ChangelogBuild Release, ChangelogBuild TestBuild)?> TryFetchPluginMasterAsync(CancellationToken token)
    {
        try
        {
            var pluginMasterUrl = _configurationService.GetValueOrDefault(
                nameof(ServicesConfiguration.DiscordPluginMasterUrl),
                ServicesConfiguration.DefaultDiscordPluginMasterUrl);

            if (string.IsNullOrWhiteSpace(pluginMasterUrl))
            {
                pluginMasterUrl = ServicesConfiguration.DefaultDiscordPluginMasterUrl;
            }

            using var resp = await _httpClient.GetAsync(pluginMasterUrl, token).ConfigureAwait(false);
            resp.EnsureSuccessStatusCode();
            var json = await resp.Content.ReadAsStringAsync(token).ConfigureAwait(false);
            var entries = JsonSerializer.Deserialize<List<PluginMasterEntry>>(json, new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
            if (entries == null || entries.Count == 0)
            {
                return null;
            }

            var sphene = entries.FirstOrDefault(e => string.Equals(e.InternalName, "Sphene", StringComparison.OrdinalIgnoreCase));
            if (sphene == null)
            {
                return null;
            }

            var releaseUrl = !string.IsNullOrWhiteSpace(sphene.DownloadLinkUpdate)
                ? sphene.DownloadLinkUpdate
                : sphene.DownloadLinkInstall;

            var release = new ChangelogBuild(sphene.AssemblyVersion, releaseUrl);
            var testBuild = new ChangelogBuild(sphene.TestingAssemblyVersion, sphene.DownloadLinkTesting);
            return (release, testBuild);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Failed to fetch plugin master");
            return null;
        }
    }

    private async Task<JsonDocument?> TryFetchChangelogJsonAsync(CancellationToken token)
    {
        try
        {
            var changelogUrl = _configurationService.GetValueOrDefault(
                nameof(ServicesConfiguration.DiscordChangelogUrl),
                ServicesConfiguration.DefaultDiscordChangelogUrl);

            if (string.IsNullOrWhiteSpace(changelogUrl))
            {
                changelogUrl = ServicesConfiguration.DefaultDiscordChangelogUrl;
            }

            using var resp = await _httpClient.GetAsync(changelogUrl, token).ConfigureAwait(false);
            resp.EnsureSuccessStatusCode();
            var stream = await resp.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
            return await JsonDocument.ParseAsync(stream, cancellationToken: token).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Failed to fetch changelog JSON");
            return null;
        }
    }

    private static bool TryFindChangelogEntry(JsonDocument changelogJson, string expectedVersion, bool expectedIsPrerelease, out JsonElement entry)
    {
        entry = default;
        var canonicalExpectedVersion = NormalizeChangelogVersion(expectedVersion);

        var root = changelogJson.RootElement;
        if (!root.TryGetProperty("changelogs", out var changelogs) || changelogs.ValueKind != JsonValueKind.Array)
        {
            return false;
        }

        foreach (var item in changelogs.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object)
            {
                continue;
            }

            var version = item.TryGetProperty("version", out var vProp) && vProp.ValueKind == JsonValueKind.String
                ? vProp.GetString() ?? string.Empty
                : string.Empty;

            if (!string.Equals(NormalizeChangelogVersion(version), canonicalExpectedVersion, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var isPrerelease = item.TryGetProperty("isPrerelease", out var prProp) && prProp.ValueKind == JsonValueKind.True;
            if (isPrerelease != expectedIsPrerelease)
            {
                continue;
            }

            entry = item;
            return true;
        }

        return false;
    }

    private static string NormalizeChangelogVersion(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return string.Empty;
        }

        if (!TryParseNormalizedVersion(raw, out var v))
        {
            return raw.Trim();
        }

        return FormatVersionForDiscord(v);
    }

    private static bool TryParseNormalizedVersion(string raw, out Version version)
    {
        version = new Version(0, 0, 0, 0);
        var core = raw.Trim();
        var dashIndex = core.IndexOf('-', StringComparison.Ordinal);
        if (dashIndex >= 0)
        {
            core = core[..dashIndex].Trim();
        }

        if (core.StartsWith("v", StringComparison.OrdinalIgnoreCase))
        {
            core = core[1..].Trim();
        }

        if (!Version.TryParse(core, out var parsed))
        {
            return false;
        }

        var major = parsed.Major < 0 ? 0 : parsed.Major;
        var minor = parsed.Minor < 0 ? 0 : parsed.Minor;
        var build = parsed.Build < 0 ? 0 : parsed.Build;
        var revision = parsed.Revision < 0 ? 0 : parsed.Revision;
        version = new Version(major, minor, build, revision);
        return true;
    }

    private static string FormatVersionForDiscord(Version v)
    {
        if (v.Revision != 0)
        {
            return $"{v.Major}.{v.Minor}.{v.Build}.{v.Revision}";
        }

        return $"{v.Major}.{v.Minor}.{v.Build}";
    }

    private async Task<bool> IsUrlAvailableAsync(string url, CancellationToken token)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri))
        {
            return false;
        }

        try
        {
            using var head = new HttpRequestMessage(HttpMethod.Head, uri);
            using var headResp = await _httpClient.SendAsync(head, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
            if (headResp.IsSuccessStatusCode)
            {
                return true;
            }

            if (headResp.StatusCode is HttpStatusCode.MethodNotAllowed or HttpStatusCode.NotImplemented)
            {
                using var get = new HttpRequestMessage(HttpMethod.Get, uri);
                using var getResp = await _httpClient.SendAsync(get, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
                return getResp.IsSuccessStatusCode;
            }

            return false;
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Failed to probe URL availability: {url}", url);
            return false;
        }
    }

    private readonly record struct ChangelogBuild(string? Version, string? DownloadUrl);

    private sealed class PluginMasterEntry
    {
        public string InternalName { get; set; } = string.Empty;
        public string AssemblyVersion { get; set; } = string.Empty;
        public string DownloadLinkInstall { get; set; } = string.Empty;
        public string DownloadLinkUpdate { get; set; } = string.Empty;
        public string DownloadLinkTesting { get; set; } = string.Empty;
        public string TestingAssemblyVersion { get; set; } = string.Empty;
    }
}
