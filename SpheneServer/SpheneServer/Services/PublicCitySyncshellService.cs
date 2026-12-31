using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Sphene.API.Data;
using Sphene.API.Dto.Group;
using Sphene.API.SignalR;
using Sphene.SpheneServer.Data;
using SpheneServer.Hubs;
using SpheneShared.Data;
using SpheneShared.Models;
using SpheneShared.Utils;
using StackExchange.Redis.Extensions.Core.Abstractions;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Sphene.SpheneServer.Services;

public class PublicCitySyncshellService : IHostedService
{
    private readonly ILogger<PublicCitySyncshellService> _logger;
    private readonly IServiceProvider _serviceProvider;

    // Define the main cities with their territory and map IDs
    private readonly List<CityInfo> _mainCities = new()
    {
        new CityInfo("Limsa Lominsa", 129, 12),
        new CityInfo("New Gridania", 132, 2),
        new CityInfo("Ul'dah", 130, 13)
    };

    // FFXIV World IDs - comprehensive list of all servers
    private readonly List<WorldInfo> _ffxivWorlds = new()
    {
        // North American - Aether Data Center
        new WorldInfo(73, "Adamantoise"),
        new WorldInfo(79, "Cactuar"),
        new WorldInfo(54, "Faerie"),
        new WorldInfo(63, "Gilgamesh"),
        new WorldInfo(40, "Jenova"),
        new WorldInfo(65, "Midgardsormr"),
        new WorldInfo(99, "Sargatanas"),
        new WorldInfo(57, "Siren"),
        
        // North American - Crystal Data Center
        new WorldInfo(91, "Balmung"),
        new WorldInfo(34, "Brynhildr"),
        new WorldInfo(74, "Coeurl"),
        new WorldInfo(62, "Diabolos"),
        new WorldInfo(81, "Goblin"),
        new WorldInfo(75, "Malboro"),
        new WorldInfo(37, "Mateus"),
        new WorldInfo(41, "Zalera"),
        
        // North American - Primal Data Center
        new WorldInfo(78, "Behemoth"),
        new WorldInfo(32, "Dynamis"),
        new WorldInfo(93, "Excalibur"),
        new WorldInfo(53, "Exodus"),
        new WorldInfo(35, "Famfrit"),
        new WorldInfo(95, "Hyperion"),
        new WorldInfo(55, "Lamia"),
        new WorldInfo(64, "Leviathan"),
        new WorldInfo(77, "Ultros"),
        
        // European - Chaos Data Center
        new WorldInfo(80, "Cerberus"),
        new WorldInfo(83, "Louisoix"),
        new WorldInfo(71, "Moogle"),
        new WorldInfo(39, "Omega"),
        new WorldInfo(401, "Phantom"),
        new WorldInfo(97, "Ragnarok"),
        new WorldInfo(400, "Sagittarius"),
        new WorldInfo(85, "Spriggan"),
        
        // European - Light Data Center
        new WorldInfo(402, "Alpha"),
        new WorldInfo(33, "Lich"),
        new WorldInfo(56, "Odin"),
        new WorldInfo(403, "Raiden"),
        new WorldInfo(67, "Shiva"),
        new WorldInfo(59, "Twintania"),
        new WorldInfo(42, "Zodiark"),
        
        // Japanese - Elemental Data Center
        new WorldInfo(90, "Aegis"),
        new WorldInfo(68, "Atomos"),
        new WorldInfo(45, "Carbuncle"),
        new WorldInfo(58, "Garuda"),
        new WorldInfo(94, "Gungnir"),
        new WorldInfo(49, "Kujata"),
        new WorldInfo(96, "Ramuh"),
        new WorldInfo(76, "Tonberry"),
        new WorldInfo(61, "Typhon"),
        new WorldInfo(50, "Unicorn"),
        
        // Japanese - Gaia Data Center
        new WorldInfo(43, "Alexander"),
        new WorldInfo(46, "Bahamut"),
        new WorldInfo(69, "Durandal"),
        new WorldInfo(92, "Fenrir"),
        new WorldInfo(98, "Ifrit"),
        new WorldInfo(72, "Ridill"),
        new WorldInfo(51, "Tiamat"),
        new WorldInfo(47, "Ultima"),
        new WorldInfo(48, "Valefor"),
        new WorldInfo(44, "Yojimbo"),
        
        // Japanese - Mana Data Center
        new WorldInfo(23, "Anima"),
        new WorldInfo(70, "Asura"),
        new WorldInfo(52, "Chocobo"),
        new WorldInfo(60, "Hades"),
        new WorldInfo(38, "Ixion"),
        new WorldInfo(86, "Masamune"),
        new WorldInfo(87, "Pandaemonium"),
        new WorldInfo(88, "Shinryu"),
        new WorldInfo(28, "Titan"),
        
        // Japanese - Meteor Data Center
        new WorldInfo(24, "Belias"),
        new WorldInfo(29, "Mandragora"),
        new WorldInfo(30, "Zeromus"),
        
        // Oceanian - Materia Data Center
        new WorldInfo(21, "Bismarck"),
        new WorldInfo(22, "Ravana"),
        new WorldInfo(84, "Sephirot"),
        new WorldInfo(89, "Sophia"),
        new WorldInfo(31, "Zurvan")
    };

    public PublicCitySyncshellService(ILogger<PublicCitySyncshellService> logger, IServiceProvider serviceProvider)
    {
        _logger = logger;
        _serviceProvider = serviceProvider;
    }

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        _logger.LogInformation("Starting PublicCitySyncshellService...");

        using var scope = _serviceProvider.CreateScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<SpheneDbContext>();

        try
        {
            await EnsurePublicCitySyncshellsExist(dbContext, cancellationToken);
            await EvictOfflineCityMembersAsync(dbContext, scope.ServiceProvider, cancellationToken);
            _logger.LogInformation("PublicCitySyncshellService started successfully");
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to initialize public city syncshells");
        }
    }

    /// <summary>
    /// Boot sweep for area-bound city syncshells: members whose presence is not live in
    /// Redis are evicted. The disconnect path already removes a user on offline, so this
    /// only reaps corpses - users who went away before that fix existed, or during a
    /// crash where OnDisconnectedAsync never ran. Mirrors that path's protected set:
    /// moderators, pinned members, group owner and assigned staff stay.
    /// </summary>
    private async Task EvictOfflineCityMembersAsync(SpheneDbContext dbContext,
        IServiceProvider services, CancellationToken cancellationToken)
    {
        var cityGids = await dbContext.AreaBoundSyncshells
            .Select(a => a.GroupGID).ToListAsync(cancellationToken).ConfigureAwait(false);
        if (cityGids.Count == 0) return;

        var onlineUids = new HashSet<string>(StringComparer.Ordinal);
        var redis = services.GetService<IRedisDatabase>();
        if (redis != null)
        {
            // Presence scores are unix seconds at write time +70s - anything still
            // above "now" belongs to a live connection (warm Redis, sibling shard).
            var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            var live = await redis.Database.SortedSetRangeByScoreAsync(
                OnlinePresence.OnlineUidsKey, now).ConfigureAwait(false);
            foreach (var entry in live)
            {
                if (entry.HasValue) onlineUids.Add(entry.ToString());
            }
        }

        var members = await dbContext.GroupPairs
            .Where(p => cityGids.Contains(p.GroupGID))
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        if (members.Count == 0) return;

        var owners = (await dbContext.Groups.Where(g => cityGids.Contains(g.GID))
            .Select(g => new { g.GID, g.OwnerUID }).ToListAsync(cancellationToken).ConfigureAwait(false))
            .ToHashSet();
        var staff = (await dbContext.SyncshellCommunityStaffAssignments
            .Where(s => cityGids.Contains(s.GroupGID))
            .Select(s => new { s.GroupGID, s.UserUID }).ToListAsync(cancellationToken).ConfigureAwait(false))
            .ToHashSet();

        var evicted = members.Where(p =>
            !onlineUids.Contains(p.GroupUserUID)
            && !p.IsModerator && !p.IsPinned
            && !owners.Contains(new { GID = p.GroupGID, OwnerUID = p.GroupUserUID })
            && !staff.Contains(new { GroupGID = p.GroupGID, UserUID = p.GroupUserUID }))
            .ToList();
        if (evicted.Count == 0) return;

        dbContext.GroupPairs.RemoveRange(evicted);

        var evictedUids = evicted.Select(e => e.GroupUserUID)
            .ToHashSet(StringComparer.Ordinal);
        var allowances = await dbContext.CharaDataAllowances
            .Where(a => a.AllowedGroupGID != null && cityGids.Contains(a.AllowedGroupGID)
                && evictedUids.Contains(a.ParentUploaderUID))
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        dbContext.CharaDataAllowances.RemoveRange(allowances);

        await dbContext.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        _logger.LogInformation("City syncshell sweep: evicted {count} offline members ({allowances} shared-data allowances removed)",
            evicted.Count, allowances.Count);

        var hubContext = services.GetService<IHubContext<SpheneHub, ISpheneHub>>();
        if (hubContext == null) return;

        // Let remaining members drop the evicted rows live - matters when Redis is warm
        // and sibling-shard clients stay connected through the restart.
        var remainingByGid = members.Except(evicted)
            .GroupBy(p => p.GroupGID)
            .ToDictionary(g => g.Key, g => g.Select(p => p.GroupUserUID).ToList());
        foreach (var pair in evicted)
        {
            var dto = new GroupPairDto(new GroupData(pair.GroupGID),
                new UserData(pair.GroupUserUID));
            if (remainingByGid.TryGetValue(pair.GroupGID, out var remaining))
            {
                await hubContext.Clients.Users(remaining)
                    .Client_GroupPairLeft(dto).ConfigureAwait(false);
            }
        }
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        _logger.LogInformation("Stopping PublicCitySyncshellService...");
        return Task.CompletedTask;
    }

    private async Task EnsurePublicCitySyncshellsExist(SpheneDbContext dbContext, CancellationToken cancellationToken)
    {
        // Get the current server's identifier (we'll use a system user for ownership)
        var systemUser = await GetOrCreateSystemUser(dbContext);

        // First, clean up old public syncshells that don't follow the new naming pattern
        await CleanupOldPublicSyncshells(dbContext, systemUser, cancellationToken);

        // Create syncshells for each city on each world
        foreach (var world in _ffxivWorlds)
        {
            foreach (var city in _mainCities)
            {
                await EnsureCitySyncshellExists(dbContext, city, world, systemUser, cancellationToken);
            }
        }

        await dbContext.SaveChangesAsync(cancellationToken);
    }

    private async Task<User> GetOrCreateSystemUser(SpheneDbContext dbContext)
    {
        var systemUserUID = PublicCitySyncshellIdentity.SystemUserUID;
        var systemUser = await dbContext.Users.FirstOrDefaultAsync(u => u.UID == systemUserUID);
        if (systemUser == null)
        {
            systemUser = new User
            {
                UID = systemUserUID,
                Alias = "System",
                LastLoggedIn = DateTime.UtcNow,
                IsAdmin = true
            };
            await dbContext.Users.AddAsync(systemUser);
            
            // Create default preferences for system user
            var defaultPrefs = new UserDefaultPreferredPermission
            {
                UserUID = systemUserUID,
                DisableGroupAnimations = false,
                DisableGroupSounds = false,
                DisableGroupVFX = false
            };
            await dbContext.UserDefaultPreferredPermissions.AddAsync(defaultPrefs);
        }

        return systemUser;
    }

    private async Task EnsureCitySyncshellExists(SpheneDbContext dbContext, CityInfo city, WorldInfo world, User systemUser, CancellationToken cancellationToken)
    {
        // Create a full name alias for this city syncshell using the complete world name
        var baseAlias = city.Name switch
        {
            "Limsa Lominsa" => "Limsa",
            "New Gridania" => "Gridania", 
            "Ul'dah" => "Uldah",
            _ => city.Name.Substring(0, Math.Min(6, city.Name.Length))
        };
        
        // Use the full world name instead of truncating it
        var alias = $"{baseAlias} {world.Name}";
        
        // Check if a public syncshell for this city and world already exists
        var existingGroup = await dbContext.Groups
            .FirstOrDefaultAsync(g => g.Alias == alias && g.OwnerUID == systemUser.UID);

        if (existingGroup != null)
        {
            _logger.LogDebug("Public syncshell for {CityName} on {WorldName} already exists with GID {GID}", city.Name, world.Name, existingGroup.GID);

            // Ensure InvitesEnabled is true - it was incorrectly set to false on creation,
            // which locks the syncshell (IsLocked = !InvitesEnabled)
            if (!existingGroup.InvitesEnabled)
            {
                existingGroup.InvitesEnabled = true;
                _logger.LogInformation("Fixed locked public syncshell for {CityName} on {WorldName} (GID: {GID}) - re-enabled InvitesEnabled", city.Name, world.Name, existingGroup.GID);
            }

            // Load the AreaBoundSyncshell and its locations separately
            var existingAreaBoundSyncshell = await dbContext.AreaBoundSyncshells
                .Include(abs => abs.Locations)
                .FirstOrDefaultAsync(abs => abs.GroupGID == existingGroup.GID);
            
            // Ensure the location binding has the correct ServerId
            if (existingAreaBoundSyncshell?.Locations?.Any() == true)
            {
                var existingLocationBinding = existingAreaBoundSyncshell.Locations.First();
                if (existingLocationBinding.ServerId != world.Id)
                {
                    existingLocationBinding.ServerId = (ushort)world.Id;
                    _logger.LogDebug("Updated ServerId for {CityName} on {WorldName} syncshell to {ServerId}", city.Name, world.Name, world.Id);
                }
            }
            
            // Update the welcome page image and text if it exists
            var existingWelcomePage = await dbContext.SyncshellWelcomePages
                .FirstOrDefaultAsync(wp => wp.GroupGID == existingGroup.GID);
                
            if (existingWelcomePage != null)
            {
                var newImageData = CityBannerImages.GetCityImageBytes(city.Name);
                if (newImageData != null)
                {
                    existingWelcomePage.WelcomeImageBase64 = Convert.ToBase64String(newImageData);
                    existingWelcomePage.ImageFileName = $"{city.Name.Replace(" ", "")}_welcome.png";
                    existingWelcomePage.ImageContentType = "image/png";
                    existingWelcomePage.ImageSize = newImageData.Length;
                    existingWelcomePage.UpdatedAt = DateTime.UtcNow;
                    
                    _logger.LogDebug("Updated welcome page image for {CityName} on {WorldName} syncshell", city.Name, world.Name);
                }
                
                // Update welcome text to latest version
                var newWelcomeText = GetDefaultWelcomeMessage(city.Name, world.Name);
                if (existingWelcomePage.WelcomeText != newWelcomeText)
                {
                    existingWelcomePage.WelcomeText = newWelcomeText;
                    existingWelcomePage.UpdatedAt = DateTime.UtcNow;
                    
                    _logger.LogDebug("Updated welcome page text for {CityName} on {WorldName} syncshell", city.Name, world.Name);
                }
            }
            
            return;
        }

        // Generate unique GID
        var gid = await GenerateUniqueGID(dbContext);
        var password = StringUtils.GenerateRandomString(16);
        var hashedPassword = StringUtils.Sha256String(password);

        var newGroup = new Group
        {
            GID = gid,
            HashedPassword = hashedPassword,
            InvitesEnabled = true, // Must be true - InvitesEnabled is overloaded as a lock flag (IsLocked = !InvitesEnabled)
            OwnerUID = systemUser.UID,
            Alias = alias,
            PreferDisableAnimations = false,
            PreferDisableSounds = false,
            PreferDisableVFX = false
        };

        await dbContext.Groups.AddAsync(newGroup);

        var areaBoundSyncshell = new AreaBoundSyncshell
        {
            GroupGID = gid,
            Group = newGroup,
            AutoBroadcastEnabled = true,
            MaxAutoJoinUsers = 100, // Allow up to 100 users to auto-join
            JoinRules = GetDefaultCityRules(city.Name, world.Name),
            RequireRulesAcceptance = true
        };

        await dbContext.AreaBoundSyncshells.AddAsync(areaBoundSyncshell);

        // Add the location binding with the specific world ID
        var newLocationBinding = new AreaBoundLocation
        {
            GroupGID = gid,
            AreaBoundSyncshell = areaBoundSyncshell,
            TerritoryId = (uint)city.TerritoryId,
            MapId = (uint)city.MapId,
            ServerId = (ushort)world.Id, // Use the specific FFXIV world ID
            DivisionId = 0,
            WardId = 0,
            HouseId = 0,
            RoomId = 0,
            MatchingMode = Sphene.API.Dto.Group.AreaMatchingMode.ExactMatch,
            CreatedAt = DateTime.UtcNow
        };

        await dbContext.AreaBoundLocations.AddAsync(newLocationBinding);

        var welcomePage = new SyncshellWelcomePage
        {
            GroupGID = gid,
            Group = newGroup,
            WelcomeText = GetDefaultWelcomeMessage(city.Name, world.Name),
            IsEnabled = true,
            ShowOnJoin = true,
            ShowOnAreaBoundJoin = true,
            WelcomeImageBase64 = Convert.ToBase64String(CityBannerImages.GetCityImageBytes(city.Name) ?? Array.Empty<byte>()),
            ImageFileName = $"{city.Name.Replace(" ", "")}_welcome.png",
            ImageContentType = "image/png",
            ImageSize = CityBannerImages.GetCityImageBytes(city.Name)?.Length ?? 0,
            CreatedAt = DateTime.UtcNow,
            UpdatedAt = DateTime.UtcNow
        };

        await dbContext.SyncshellWelcomePages.AddAsync(welcomePage);

        _logger.LogInformation("Created public syncshell for {CityName} on {WorldName} (ID: {WorldId}) with GID {GID}", city.Name, world.Name, world.Id, gid);
    }

    private async Task CleanupOldPublicSyncshells(SpheneDbContext dbContext, User systemUser, CancellationToken cancellationToken)
    {
        _logger.LogInformation("Cleaning up old public syncshells with truncated naming pattern...");

        // Find all public syncshells owned by the system user that follow the old naming pattern
        var oldPublicSyncshells = await dbContext.Groups
            .Where(g => g.OwnerUID == systemUser.UID && 
                       g.GID.StartsWith(PublicCitySyncshellIdentity.GroupGidPrefix) &&
                       (g.Alias.Contains("_") || g.Alias.Length <= 10)) // Old pattern used underscores and was limited to 10 chars
            .ToListAsync(cancellationToken);

        foreach (var oldSyncshell in oldPublicSyncshells)
        {
            _logger.LogInformation("Deleting old public syncshell with alias '{Alias}' and GID '{GID}'", oldSyncshell.Alias, oldSyncshell.GID);

            // Delete related data first (foreign key constraints)
            var areaBoundSyncshell = await dbContext.AreaBoundSyncshells
                .Include(abs => abs.Locations)
                .FirstOrDefaultAsync(abs => abs.GroupGID == oldSyncshell.GID, cancellationToken);

            if (areaBoundSyncshell != null)
            {
                // Delete area bound locations
                if (areaBoundSyncshell.Locations?.Any() == true)
                {
                    dbContext.AreaBoundLocations.RemoveRange(areaBoundSyncshell.Locations);
                }

                // Delete area bound syncshell
                dbContext.AreaBoundSyncshells.Remove(areaBoundSyncshell);
            }

            // Delete welcome page if exists
            var welcomePage = await dbContext.SyncshellWelcomePages
                .FirstOrDefaultAsync(wp => wp.GroupGID == oldSyncshell.GID, cancellationToken);
            if (welcomePage != null)
            {
                dbContext.SyncshellWelcomePages.Remove(welcomePage);
            }

            // Delete any group members
            var groupMembers = await dbContext.GroupPairs
                .Where(gu => gu.GroupGID == oldSyncshell.GID)
                .ToListAsync(cancellationToken);
            if (groupMembers.Any())
            {
                dbContext.GroupPairs.RemoveRange(groupMembers);
            }

            // Delete any area bound consents
            var consents = await dbContext.AreaBoundSyncshellConsents
                .Where(c => c.SyncshellGID == oldSyncshell.GID)
                .ToListAsync(cancellationToken);
            if (consents.Any())
            {
                dbContext.AreaBoundSyncshellConsents.RemoveRange(consents);
            }

            // Finally delete the group itself
            dbContext.Groups.Remove(oldSyncshell);
        }

        if (oldPublicSyncshells.Any())
        {
            await dbContext.SaveChangesAsync(cancellationToken);
            _logger.LogInformation("Deleted {Count} old public syncshells", oldPublicSyncshells.Count);
        }
        else
        {
            _logger.LogInformation("No old public syncshells found to delete");
        }
    }

    private async Task<string> GenerateUniqueGID(SpheneDbContext dbContext)
    {
        string gid;
        do
        {
            var randomPart = StringUtils.GenerateRandomString(6);
            gid = PublicCitySyncshellIdentity.GroupGidPrefix + randomPart; // Use PUB prefix for public syncshells (3+6=9 chars, within 10 limit)
        }
        while (await dbContext.Groups.AnyAsync(g => g.GID == gid));

        return gid;
    }

    private string GetDefaultCityRules(string cityName, string worldName)
    {
        return $@"Welcome to the public {cityName} syncshell for {worldName}!

Rules:
1. Be respectful to all members
2. No spam or excessive messaging
3. No advertising of Sphene in Public Chat
4. Follow the Final Fantasy XIV Terms of Service
5. Have fun and enjoy your time in {cityName}!

By accepting these rules, you agree to follow them while in this syncshell.";
    }

    private string GetDefaultWelcomeMessage(string cityName, string worldName)
    {
        // Markdown -
        // the community About tab renders it through Markdig (Sphene <color> tags included). The service upgrades existing rows
        // automatically when this template changes.
        return $@"# Welcome to the <color=#00A3FF>{cityName}</color> Public Syncshell for <color=#FFAE00>{worldName}</color>!

## This is the official Sphene community space for **{cityName}** on **{worldName}** - we're glad to have you here!

## Community Guidelines

- Be respectful to all community members
- Follow the rules and community standards
- Keep conversations friendly and constructive
- Report any issues to moderators if needed

## About This Space

- Open to all Sphene users visiting {cityName} on {worldName}
- Automatically managed by the Sphene system
- Designed for your comfort and enjoyment

We hope you feel welcome and comfortable here. Thank you for being part of our community!

With warm regards,

**<color=#00A3FF>The Sphene Team</color>**";
    }

    private record CityInfo(string Name, int TerritoryId, int MapId);
    private record WorldInfo(int Id, string Name);
}