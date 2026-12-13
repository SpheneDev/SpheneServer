using Sphene.API.Dto;
using Sphene.API.SignalR;
using SpheneServer.Hubs;
using SpheneShared.Data;
using SpheneShared.Metrics;
using SpheneShared.Services;
using SpheneShared.Utils;
using SpheneShared.Utils.Configuration;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using StackExchange.Redis.Extensions.Core.Abstractions;

namespace SpheneServer.Services;

public sealed class SystemInfoService : BackgroundService
{
    private readonly SpheneMetrics _SpheneMetrics;
    private readonly IConfigurationService<ServerConfiguration> _config;
    private readonly IDbContextFactory<SpheneDbContext> _dbContextFactory;
    private readonly ILogger<SystemInfoService> _logger;
    private readonly IHubContext<SpheneHub, ISpheneHub> _hubContext;
    private readonly IRedisDatabase _redis;
    public SystemInfoDto SystemInfoDto { get; private set; } = new();

    public SystemInfoService(SpheneMetrics SpheneMetrics, IConfigurationService<ServerConfiguration> configurationService, IDbContextFactory<SpheneDbContext> dbContextFactory,
        ILogger<SystemInfoService> logger, IHubContext<SpheneHub, ISpheneHub> hubContext, IRedisDatabase redisDb)
    {
        _SpheneMetrics = SpheneMetrics;
        _config = configurationService;
        _dbContextFactory = dbContextFactory;
        _logger = logger;
        _hubContext = hubContext;
        _redis = redisDb;
    }

    public override async Task StartAsync(CancellationToken cancellationToken)
    {
        await base.StartAsync(cancellationToken).ConfigureAwait(false);
        _logger.LogInformation("System Info Service started");
    }

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        var timeOut = _config.IsMain ? 15 : 30;

        while (!ct.IsCancellationRequested)
        {
            try
            {
                ThreadPool.GetAvailableThreads(out int workerThreads, out int ioThreads);

                _SpheneMetrics.SetGaugeTo(MetricsAPI.GaugeAvailableWorkerThreads, workerThreads);
                _SpheneMetrics.SetGaugeTo(MetricsAPI.GaugeAvailableIOWorkerThreads, ioThreads);

                // Prune expired presence entries, then O(1)-ish count instead of a
                // full "UID:*" keyspace scan every tick.
                var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
                var db = _redis.Database;
                await db.SortedSetRemoveRangeByScoreAsync(OnlinePresence.OnlineUidsKey,
                    double.NegativeInfinity, now).ConfigureAwait(false);
                var onlineUsers = (int)await db.SortedSetLengthAsync(OnlinePresence.OnlineUidsKey).ConfigureAwait(false);
                SystemInfoDto = new SystemInfoDto()
                {
                    OnlineUsers = onlineUsers,
                };

                if (_config.IsMain)
                {
                    await _hubContext.Clients.All.Client_UpdateSystemInfo(SystemInfoDto).ConfigureAwait(false);

                    using var context = await _dbContextFactory.CreateDbContextAsync(ct).ConfigureAwait(false);

                    _SpheneMetrics.SetGaugeTo(MetricsAPI.GaugeAuthorizedConnections, onlineUsers);
                    _SpheneMetrics.SetGaugeTo(MetricsAPI.GaugePairs, await context.ClientPairs.AsNoTracking().CountAsync(ct).ConfigureAwait(false));
                    _SpheneMetrics.SetGaugeTo(MetricsAPI.GaugePairsPaused, await context.Permissions.AsNoTracking().CountAsync(p => p.IsPaused, ct).ConfigureAwait(false));
                    _SpheneMetrics.SetGaugeTo(MetricsAPI.GaugeGroups, await context.Groups.AsNoTracking().CountAsync(ct).ConfigureAwait(false));
                    _SpheneMetrics.SetGaugeTo(MetricsAPI.GaugeGroupPairs, await context.GroupPairs.AsNoTracking().CountAsync(ct).ConfigureAwait(false));
                    _SpheneMetrics.SetGaugeTo(MetricsAPI.GaugeUsersRegistered, await context.Users.AsNoTracking().CountAsync(ct).ConfigureAwait(false));
                }

                await Task.Delay(TimeSpan.FromSeconds(timeOut), ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to push system info");
            }
        }
    }
}
