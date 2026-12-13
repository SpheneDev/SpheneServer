using SpheneShared.Data;
using SpheneShared.Metrics;
using SpheneShared.Models;
using SpheneShared.Services;
using SpheneShared.Utils;
using SpheneShared.Utils.Configuration;
using Microsoft.EntityFrameworkCore;

namespace SpheneServer.Services;

public class UserCleanupService : IHostedService
{
    private readonly SpheneMetrics metrics;
    private readonly ILogger<UserCleanupService> _logger;
    private readonly IDbContextFactory<SpheneDbContext> _SpheneDbContextFactory;
    private readonly IConfigurationService<ServerConfiguration> _configuration;
    private CancellationTokenSource _cleanupCts;

    public UserCleanupService(SpheneMetrics metrics, ILogger<UserCleanupService> logger, IDbContextFactory<SpheneDbContext> spheneDbContextFactory, IConfigurationService<ServerConfiguration> configuration)
    {
        this.metrics = metrics;
        _logger = logger;
        _SpheneDbContextFactory = spheneDbContextFactory;
        _configuration = configuration;
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        _logger.LogInformation("Cleanup Service started");
        _cleanupCts = new();

        _ = CleanUp(_cleanupCts.Token);

        return Task.CompletedTask;
    }

    private async Task CleanUp(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                using (var dbContext = await _SpheneDbContextFactory.CreateDbContextAsync(ct).ConfigureAwait(false))
                {

                    CleanUpOutdatedLodestoneAuths(dbContext);

                    await PurgeUnusedAccounts(dbContext).ConfigureAwait(false);

                    await PurgeTempInvites(dbContext).ConfigureAwait(false);

                    await PurgeExpiredSupportReports(dbContext, ct).ConfigureAwait(false);

                    await dbContext.SaveChangesAsync(ct).ConfigureAwait(false);
                }

                var now = DateTime.Now;
                TimeOnly currentTime = new(now.Hour, now.Minute, now.Second);
                TimeOnly futureTime = new(now.Hour, now.Minute - now.Minute % 10, 0);
                var span = futureTime.AddMinutes(10) - currentTime;

                await Task.Delay(span, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "User cleanup pass failed, retrying in 10 minutes");
                try
                {
                    await Task.Delay(TimeSpan.FromMinutes(10), ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
            }
        }
    }

    private async Task PurgeExpiredSupportReports(SpheneDbContext dbContext, CancellationToken ct)
    {
        try
        {
            var retentionDays = _configuration.GetValueOrDefault(nameof(ServerConfiguration.SupportReportRetentionDays), 30);
            if (retentionDays <= 0) return;
            var cutoff = DateTime.UtcNow.AddDays(-retentionDays);
            var removed = await dbContext.SupportReports
                .Where(r => r.CreatedAtUtc < cutoff)
                .ExecuteDeleteAsync(ct).ConfigureAwait(false);
            if (removed > 0) _logger.LogInformation("Purged {count} expired support reports", removed);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Error during support report purge");
        }
    }

    private async Task PurgeTempInvites(SpheneDbContext dbContext)
    {
        try
        {
            var removed = await dbContext.GroupTempInvites
                .Where(i => i.ExpirationDate < DateTime.UtcNow)
                .ExecuteDeleteAsync().ConfigureAwait(false);
            if (removed > 0) _logger.LogInformation("Purged {count} expired temp invites", removed);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Error during Temp Invite purge");
        }
    }

    private async Task PurgeUnusedAccounts(SpheneDbContext dbContext)
    {
        try
        {
            if (_configuration.GetValueOrDefault(nameof(ServerConfiguration.PurgeUnusedAccounts), false))
            {
                var usersOlderThanDays = _configuration.GetValueOrDefault(nameof(ServerConfiguration.PurgeUnusedAccountsPeriodInDays), 14);
                var maxGroupsByUser = _configuration.GetValueOrDefault(nameof(ServerConfiguration.MaxGroupUserCount), 3);
                var cutoff = DateTime.UtcNow - TimeSpan.FromDays(usersOlderThanDays);

                var usersToRemove = await dbContext.Users
                    .Where(u => string.IsNullOrEmpty(u.Alias) && u.LastLoggedIn < cutoff)
                    .ToListAsync().ConfigureAwait(false);

                foreach (var user in usersToRemove)
                {
                    _logger.LogDebug("User outdated: {userUID}", user.UID);
                    await SharedDbFunctions.PurgeUser(_logger, user, dbContext, maxGroupsByUser).ConfigureAwait(false);
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Error during user purge");
        }
    }

    private void CleanUpOutdatedLodestoneAuths(SpheneDbContext dbContext)
    {
        try
        {
            var cutoff = DateTime.UtcNow - TimeSpan.FromMinutes(15);
            var expiredAuths = dbContext.LodeStoneAuth.Include(u => u.User)
                .Where(a => a.StartedAt != null && a.StartedAt < cutoff).ToList();
            if (expiredAuths.Count == 0) return;

            dbContext.Users.RemoveRange(expiredAuths.Where(u => u.User != null).Select(a => a.User));
            dbContext.RemoveRange(expiredAuths);
            _logger.LogInformation("Purged {count} expired lodestone authentications", expiredAuths.Count);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Error during expired auths cleanup");
        }
    }

    public async Task PurgeUser(User user, SpheneDbContext dbContext)
    {
        _logger.LogInformation("Purging user: {uid}", user.UID);

        var lodestone = dbContext.LodeStoneAuth.SingleOrDefault(a => a.User.UID == user.UID);

        if (lodestone != null)
        {
            dbContext.Remove(lodestone);
        }

        var auth = dbContext.Auth.Single(a => a.UserUID == user.UID);

        var userFiles = dbContext.Files.Where(f => f.Uploaded && f.Uploader.UID == user.UID).ToList();
        dbContext.Files.RemoveRange(userFiles);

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
                    _ = await SharedDbFunctions.MigrateOrDeleteGroup(dbContext, userGroupPair.Group, groupPairs, _configuration.GetValueOrDefault(nameof(ServerConfiguration.MaxExistingGroupsByUser), 3)).ConfigureAwait(false);
                }
            }

            dbContext.GroupPairs.Remove(userGroupPair);
        }

        _logger.LogInformation("User purged: {uid}", user.UID);

        dbContext.Auth.Remove(auth);
        dbContext.Users.Remove(user);

        await dbContext.SaveChangesAsync().ConfigureAwait(false);
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        _cleanupCts?.Cancel();

        return Task.CompletedTask;
    }
}
