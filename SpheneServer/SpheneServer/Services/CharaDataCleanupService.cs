using SpheneShared.Data;
using Microsoft.EntityFrameworkCore;

namespace SpheneServer.Services;

public class CharaDataCleanupService : BackgroundService
{
    private readonly ILogger<CharaDataCleanupService> _logger;
    private readonly IDbContextFactory<SpheneDbContext> _dbContextFactory;

    public CharaDataCleanupService(ILogger<CharaDataCleanupService> logger, IDbContextFactory<SpheneDbContext> dbContextFactory)
    {
        _logger = logger;
        _dbContextFactory = dbContextFactory;
    }

    public override async Task StartAsync(CancellationToken cancellationToken)
    {
        await base.StartAsync(cancellationToken).ConfigureAwait(false);
        _logger.LogInformation("Chara Data Cleanup Service started");
    }

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                using (var db = await _dbContextFactory.CreateDbContextAsync(ct).ConfigureAwait(false))
                {
                    var removed = await db.CharaData
                        .Where(c => c.ExpiryDate <= DateTime.UtcNow)
                        .ExecuteDeleteAsync(cancellationToken: ct).ConfigureAwait(false);

                    if (removed > 0)
                    {
                        _logger.LogInformation("Removed {count} expired Chara Data entries", removed);
                    }
                }

                await Task.Delay(TimeSpan.FromHours(12), ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "CharaData cleanup pass failed, retrying in 1 hour");
                try
                {
                    await Task.Delay(TimeSpan.FromHours(1), ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
            }
        }
    }
}
