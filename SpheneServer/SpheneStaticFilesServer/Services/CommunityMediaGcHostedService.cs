#nullable enable
using Microsoft.EntityFrameworkCore;
using SpheneShared.Data;
using SpheneShared.Services;
using SpheneShared.Utils;
using SpheneShared.Utils.Configuration;
using SpheneStaticFilesServer.Utils;

namespace SpheneStaticFilesServer.Services;

/// <summary>
/// Reference-counted garbage collection for community media. community_media rows are
/// hash-keyed and shared - identical bytes collapse into one object regardless of how
/// many entities reference them, so age/uploader must never drive deletion. A sweep
/// collects the live hash set from every referencing column; rows outside it are
/// deleted together with the local file, the R2 object and the FileCache bookkeeping row.
/// </summary>
public sealed class CommunityMediaGcHostedService : IHostedService
{
    private readonly ILogger<CommunityMediaGcHostedService> _logger;
    private readonly IConfigurationService<StaticFilesServerConfiguration> _configuration;
    private readonly IDbContextFactory<SpheneDbContext> _dbContextFactory;
    private readonly R2StorageService _r2Storage;
    private CancellationTokenSource? _cts;
    private Task? _task;

    public CommunityMediaGcHostedService(ILogger<CommunityMediaGcHostedService> logger,
        IConfigurationService<StaticFilesServerConfiguration> configuration,
        IDbContextFactory<SpheneDbContext> dbContextFactory, R2StorageService r2Storage)
    {
        _logger = logger;
        _configuration = configuration;
        _dbContextFactory = dbContextFactory;
        _r2Storage = r2Storage;
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        _cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        _task = Task.Run(() => RunAsync(_cts.Token), _cts.Token);
        return Task.CompletedTask;
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        if (_cts == null)
        {
            return;
        }

        try
        {
            _cts.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }

        if (_task != null)
        {
            await _task.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task RunAsync(CancellationToken ct)
    {
        if (!_configuration.GetValueOrDefault(nameof(StaticFilesServerConfiguration.CommunityMediaGcEnabled), false))
        {
            _logger.LogDebug("Community media GC skipped: CommunityMediaGcEnabled=false");
            return;
        }

        var intervalHours = Math.Max(1,
            _configuration.GetValueOrDefault(nameof(StaticFilesServerConfiguration.CommunityMediaGcIntervalHours), 24));
        var hotStorageDir = _configuration.GetValue<string>(nameof(StaticFilesServerConfiguration.CacheDirectory));
        var coldStorageDir = _configuration.GetValueOrDefault(nameof(StaticFilesServerConfiguration.UseColdStorage), false)
            ? _configuration.GetValue<string>(nameof(StaticFilesServerConfiguration.ColdStorageDirectory))
            : null;

        _logger.LogInformation("Community media GC started. intervalHours={intervalHours}", intervalHours);

        while (!ct.IsCancellationRequested)
        {
            try
            {
                await RunSweepAsync(hotStorageDir, coldStorageDir, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error during community media GC sweep");
            }

            await Task.Delay(TimeSpan.FromHours(intervalHours), ct).ConfigureAwait(false);
        }
    }

    private async Task RunSweepAsync(string hotStorageDir, string? coldStorageDir, CancellationToken ct)
    {
        await using var dbContext = await _dbContextFactory.CreateDbContextAsync(ct).ConfigureAwait(false);

        var liveCounts = await CommunityMediaGc.CollectLiveReferenceCountsAsync(dbContext, ct).ConfigureAwait(false);
        var rows = await dbContext.CommunityMedia.ToListAsync(ct).ConfigureAwait(false);

        var orphans = 0;
        var refCountFixed = 0;
        foreach (var row in rows)
        {
            ct.ThrowIfCancellationRequested();

            if (liveCounts.TryGetValue(row.Hash, out var refCount))
            {
                if (row.RefCount != refCount)
                {
                    await dbContext.CommunityMedia
                        .Where(m => m.Hash == row.Hash)
                        .ExecuteUpdateAsync(s => s.SetProperty(m => m.RefCount, refCount), ct)
                        .ConfigureAwait(false);
                    refCountFixed++;
                }
                continue;
            }

            orphans++;
            DeleteLocalCopy(FilePathUtil.GetFilePath(hotStorageDir, row.Hash));
            if (coldStorageDir != null)
            {
                DeleteLocalCopy(FilePathUtil.GetFilePath(coldStorageDir, row.Hash));
            }

            if (!await _r2Storage.DeleteObjectByHashAsync(row.Hash, ct).ConfigureAwait(false)
                && _r2Storage.IsEnabled())
            {
                _logger.LogWarning("R2 delete for orphaned media {hash} failed; object may linger in the bucket", row.Hash);
            }

            // ExecuteDelete is idempotent - a hash whose upload never landed has no
            // file_caches row, and a parallel writer may have removed either row
            // since the sweep loaded it. 0 rows affected is the expected outcome
            // there, not an error - tracked deletes would abort the whole sweep.
            await dbContext.CommunityMedia
                .Where(m => m.Hash == row.Hash)
                .ExecuteDeleteAsync(ct).ConfigureAwait(false);
            await dbContext.Files
                .Where(f => f.Hash == row.Hash)
                .ExecuteDeleteAsync(ct).ConfigureAwait(false);
        }

        _logger.LogInformation("Community media GC sweep done. rows={rows}, live={live}, orphansDeleted={orphans}, refCountFixed={refCountFixed}",
            rows.Count, liveCounts.Count, orphans, refCountFixed);
    }

    private void DeleteLocalCopy(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not delete local media copy {path}", path);
        }
    }
}
