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
using System.Net.Http.Headers;
using System.Net.Http.Json;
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
    private readonly ServerTokenGenerator _serverTokenGenerator;
    private InteractionService _interactionModule;
    private CancellationTokenSource? _clientConnectedCts;
    private readonly HttpClient _httpClient = new();
    private static readonly TimeSpan ChangelogPollInterval = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan SupporterRolePollInterval = TimeSpan.FromMinutes(10);
    private static readonly RedisKey LastPostedReleaseKey = new RedisKey("discord:changelog:lastPosted:release");
    private static readonly RedisKey LastPostedTestBuildKey = new RedisKey("discord:changelog:lastPosted:testbuild");
    private static readonly RedisKey LastPostedReleaseHashKey = new RedisKey("discord:changelog:lastPostedHash:release");
    private static readonly RedisKey LastPostedTestBuildHashKey = new RedisKey("discord:changelog:lastPostedHash:testbuild");
    private static readonly RedisKey LastPostedReleaseMessageIdKey = new RedisKey("discord:changelog:lastPostedMessageId:release");
    private static readonly RedisKey LastPostedTestBuildMessageIdKey = new RedisKey("discord:changelog:lastPostedMessageId:testbuild");

    private enum SupporterRoleUpdate
    {
        None,
        Added,
        Removed
    }

    public DiscordBot(DiscordBotServices botServices, IServiceProvider services, IConfigurationService<ServicesConfiguration> configuration,
        IDbContextFactory<SpheneDbContext> dbContextFactory,
        ILogger<DiscordBot> logger, IConnectionMultiplexer connectionMultiplexer,
        ServerTokenGenerator serverTokenGenerator)
    {
        _botServices = botServices;
        _services = services;
        _configurationService = configuration;
        _dbContextFactory = dbContextFactory;
        _logger = logger;
        _connectionMultiplexer = connectionMultiplexer;
        _serverTokenGenerator = serverTokenGenerator;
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
            _discordClient.InteractionCreated += OnInteractionCreated;
            _discordClient.UserJoined += OnUserJoined;
            _discordClient.UserLeft += OnUserLeft;
            _discordClient.GuildMemberUpdated += OnGuildMemberUpdated;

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

            var supporterRoleId = GetSupporterRoleId();
            if (supporterRoleId != null)
            {
                await SyncSupporterRoleForDiscordId(arg.Id, HasSupporterRole(arg, supporterRoleId.Value), CancellationToken.None).ConfigureAwait(false);
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to set user role on join");
        }
    }

    private async Task OnInteractionCreated(SocketInteraction interaction)
    {
        var ctx = new SocketInteractionContext(_discordClient, interaction);
        await _interactionModule.ExecuteCommandAsync(ctx, _services).ConfigureAwait(false);
    }

    private async Task OnGuildMemberUpdated(Cacheable<SocketGuildUser, ulong> cachedBefore, SocketGuildUser after)
    {
        try
        {
            var supporterRoleId = GetSupporterRoleId();
            if (supporterRoleId == null) return;

            var hasRole = HasSupporterRole(after, supporterRoleId.Value);
            if (cachedBefore.HasValue && HasSupporterRole(cachedBefore.Value, supporterRoleId.Value) == hasRole) return;

            await SyncSupporterRoleForDiscordId(after.Id, hasRole, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to process supporter role update for Discord user {discordId}", after.Id);
        }
    }

    private async Task OnUserLeft(SocketGuild guild, SocketUser user)
    {
        try
        {
            if (GetSupporterRoleId() == null) return;
            await SyncSupporterRoleForDiscordId(user.Id, false, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to remove supporter status for Discord user {discordId}", user.Id);
        }
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        if (!string.IsNullOrEmpty(_configurationService.GetValueOrDefault(nameof(ServicesConfiguration.DiscordBotToken), string.Empty)))
        {
            await _botServices.Stop().ConfigureAwait(false);
            _clientConnectedCts?.Cancel();

            _discordClient.Ready -= DiscordClient_Ready;
            _discordClient.InteractionCreated -= OnInteractionCreated;
            _discordClient.UserJoined -= OnUserJoined;
            _discordClient.UserLeft -= OnUserLeft;
            _discordClient.GuildMemberUpdated -= OnGuildMemberUpdated;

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

            await Task.Delay(SupporterRolePollInterval, token).ConfigureAwait(false);
        }
    }

    private ulong? GetSupporterRoleId()
        => _configurationService.GetValueOrDefault<ulong?>(nameof(ServicesConfiguration.DiscordRoleSupporter), null);

    private static bool HasSupporterRole(SocketGuildUser user, ulong supporterRoleId)
        => user.Roles.Any(role => role.Id == supporterRoleId);

    private static SupporterRoleUpdate ApplySupporterRoleUpdate(User? dbUser, bool hasRole)
    {
        if (dbUser == null || dbUser.IsSupporter == hasRole) return SupporterRoleUpdate.None;

        dbUser.IsSupporter = hasRole;
        return hasRole ? SupporterRoleUpdate.Added : SupporterRoleUpdate.Removed;
    }

    private async Task<bool> SyncSupporterRoleForDiscordId(ulong discordId, bool hasRole, CancellationToken token)
    {
        using var dbContext = await _dbContextFactory.CreateDbContextAsync(token).ConfigureAwait(false);
        var lodestoneAuth = await dbContext.LodeStoneAuth
            .Include(la => la.User)
            .SingleOrDefaultAsync(la => la.DiscordId == discordId, token)
            .ConfigureAwait(false);

        var update = ApplySupporterRoleUpdate(lodestoneAuth?.User, hasRole);
        if (update == SupporterRoleUpdate.None) return false;

        await dbContext.SaveChangesAsync(token).ConfigureAwait(false);
        if (update == SupporterRoleUpdate.Added)
        {
            _logger.LogInformation("User {uid} marked as supporter (Discord role updated)", lodestoneAuth!.User.UID);
        }
        else
        {
            _logger.LogInformation("User {uid} supporter status removed (Discord role updated)", lodestoneAuth!.User.UID);
        }

        await NotifySupporterStatusChanged(lodestoneAuth!.User.UID, token).ConfigureAwait(false);
        return true;
    }

    private async Task NotifySupporterStatusChanged(string uid, CancellationToken token)
    {
        var mainServerAddress = _configurationService.GetValueOrDefault<Uri>(nameof(ServicesConfiguration.MainServerAddress), null);
        if (mainServerAddress == null) return;

        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(mainServerAddress, "/msgc/supporterStatus"))
            {
                Content = JsonContent.Create(new ClientSupporterStatusUpdate(uid))
            };
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _serverTokenGenerator.Token);

            using var response = await _httpClient.SendAsync(request, token).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                _logger.LogWarning("Supporter status push for user {uid} failed with HTTP {statusCode}", uid, response.StatusCode);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to push supporter status update for user {uid}", uid);
        }
    }

    private async Task ProcessSupporterRoles(CancellationToken token)
    {
        var supporterRoleId = GetSupporterRoleId();
        if (supporterRoleId == null)
        {
            _logger.LogDebug("Supporter role ID not configured, skipping sync");
            return;
        }

        var guild = (await _discordClient.Rest.GetGuildsAsync().ConfigureAwait(false)).First();
        var supporterDiscordIds = await GetSupporterDiscordIds(guild, supporterRoleId.Value, token).ConfigureAwait(false);

        using var dbContext = await _dbContextFactory.CreateDbContextAsync(token).ConfigureAwait(false);

        var allLodestoneAuths = await dbContext.LodeStoneAuth
            .Include(la => la.User)
            .ToListAsync(token).ConfigureAwait(false);

        int addedSupporters = 0;
        int removedSupporters = 0;
        var changedSupporters = new List<ClientSupporterStatusUpdate>();

        foreach (var lodestoneAuth in allLodestoneAuths)
        {
            token.ThrowIfCancellationRequested();
            if (lodestoneAuth.User == null) continue;

            var hasRole = supporterDiscordIds.Contains(lodestoneAuth.DiscordId);
            var update = ApplySupporterRoleUpdate(lodestoneAuth.User, hasRole);
            if (update == SupporterRoleUpdate.None) continue;

            changedSupporters.Add(new ClientSupporterStatusUpdate(lodestoneAuth.User.UID));
            if (update == SupporterRoleUpdate.Added)
            {
                addedSupporters++;
                _logger.LogInformation("User {uid} marked as supporter (Discord role detected)", lodestoneAuth.User.UID);
            }
            else
            {
                removedSupporters++;
                _logger.LogInformation("User {uid} supporter status removed (Discord role no longer present)", lodestoneAuth.User.UID);
            }
        }

        if (addedSupporters > 0 || removedSupporters > 0)
        {
            await dbContext.SaveChangesAsync(token).ConfigureAwait(false);
            foreach (var changedSupporter in changedSupporters)
            {
                await NotifySupporterStatusChanged(changedSupporter.UID, token).ConfigureAwait(false);
            }
            await _botServices.LogToChannel($"Supporter role sync complete. Added: {addedSupporters}, Removed: {removedSupporters}").ConfigureAwait(false);
        }
        else
        {
            _logger.LogDebug("Supporter role sync complete. No changes needed.");
        }
    }

    private static async Task<HashSet<ulong>> GetSupporterDiscordIds(RestGuild guild, ulong supporterRoleId, CancellationToken token)
    {
        var supporterDiscordIds = new HashSet<ulong>();
        await foreach (var userList in guild.GetUsersAsync(new RequestOptions { CancelToken = token }).ConfigureAwait(false))
        {
            foreach (var guildUser in userList)
            {
                if (guildUser.RoleIds.Contains(supporterRoleId))
                    supporterDiscordIds.Add(guildUser.Id);
            }
            token.ThrowIfCancellationRequested();
        }
        return supporterDiscordIds;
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

        if (releaseChannelId != null && release.Version != null && release.DownloadUrl != null)
        {
            await TryPostSingleChangelogAsync(
                channelId: releaseChannelId.Value,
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
        string expectedVersion,
        bool expectedIsPrerelease,
        string expectedDownloadUrl,
        RedisKey lastPostedRedisKey,
        RedisKey lastPostedHashRedisKey,
        RedisKey lastPostedMessageIdRedisKey,
        CancellationToken token)
    {
        var canonicalVersion = NormalizeChangelogVersion(expectedVersion);
        var displayVersion = DiscordChangelogPostBuilder.NormalizeVersionForDisplay(expectedVersion);
        if (string.IsNullOrWhiteSpace(displayVersion))
        {
            return;
        }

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

        var expectedEmbedTitle = $"{(expectedIsPrerelease ? "Sphene Testbuild" : "Sphene Release")} {displayVersion}";
        var expectedFooterPrefix = BuildChangelogFooterPrefix(displayVersion, expectedIsPrerelease);
        var websiteBaseUrl = _configurationService.GetValueOrDefault(
            nameof(ServicesConfiguration.DiscordChangelogWebsiteUrl),
            ServicesConfiguration.DefaultDiscordChangelogWebsiteUrl);
        var (embed, fingerprint) = DiscordChangelogPostBuilder.Build(displayVersion, expectedIsPrerelease, websiteBaseUrl);

        await UpsertChangelogMessageAsync(
            channel,
            embed,
            fingerprint,
            canonicalVersion,
            displayVersion,
            expectedIsPrerelease,
            expectedEmbedTitle,
            expectedFooterPrefix,
            lastPostedRedisKey,
            lastPostedHashRedisKey,
            lastPostedMessageIdRedisKey,
            token).ConfigureAwait(false);
    }

    private async Task UpsertChangelogMessageAsync(
        IMessageChannel channel,
        Embed embed,
        string fingerprint,
        string canonicalVersion,
        string displayVersion,
        bool expectedIsPrerelease,
        string expectedEmbedTitle,
        string expectedFooterPrefix,
        RedisKey lastPostedRedisKey,
        RedisKey lastPostedHashRedisKey,
        RedisKey lastPostedMessageIdRedisKey,
        CancellationToken token)
    {
        var db = _connectionMultiplexer.GetDatabase();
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

            await db.StringSetAsync(lastPostedRedisKey, displayVersion).ConfigureAwait(false);
            await db.StringSetAsync(lastPostedHashRedisKey, fingerprint).ConfigureAwait(false);
            await db.StringSetAsync(lastPostedMessageIdRedisKey, existingMessage.Id.ToString()).ConfigureAwait(false);
            return;
        }

        var posted = await channel.SendMessageAsync(embed: embed).ConfigureAwait(false);
        await db.StringSetAsync(lastPostedRedisKey, displayVersion).ConfigureAwait(false);
        await db.StringSetAsync(lastPostedHashRedisKey, fingerprint).ConfigureAwait(false);
        await db.StringSetAsync(lastPostedMessageIdRedisKey, posted.Id.ToString()).ConfigureAwait(false);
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
