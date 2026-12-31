using ByteSizeLib;
using K4os.Compression.LZ4.Legacy;
using SpheneShared.Data;
using SpheneShared.Metrics;
using SpheneShared.Models;
using SpheneShared.Services;
using SpheneShared.Utils.Configuration;
using SpheneStaticFilesServer.Utils;
using Microsoft.EntityFrameworkCore;

namespace SpheneStaticFilesServer.Services;

public class MainFileCleanupService : IHostedService
{
    private readonly IConfigurationService<StaticFilesServerConfiguration> _configuration;
    private readonly IDbContextFactory<SpheneDbContext> _dbContextFactory;
    private readonly ILogger<MainFileCleanupService> _logger;
    private readonly SpheneMetrics _metrics;
    private readonly R2StorageService _r2Storage;
    private CancellationTokenSource _cleanupCts;

    public MainFileCleanupService(SpheneMetrics metrics, ILogger<MainFileCleanupService> logger,
        IConfigurationService<StaticFilesServerConfiguration> configuration,
        IDbContextFactory<SpheneDbContext> dbContextFactory,
        R2StorageService r2Storage)
    {
        _metrics = metrics;
        _logger = logger;
        _configuration = configuration;
        _dbContextFactory = dbContextFactory;
        _r2Storage = r2Storage;
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        _logger.LogInformation("Cleanup Service started");

        _cleanupCts = new();

        _ = Task.Run(() => CleanUpTask(_cleanupCts.Token)).ConfigureAwait(false);

        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        _cleanupCts.Cancel();

        return Task.CompletedTask;
    }

    private async Task<List<FileInfo>> CleanUpFilesBeyondSizeLimit(List<FileInfo> files, double sizeLimit, bool deleteFromDb,
        bool verifyAgainstR2, SpheneDbContext dbContext, CancellationToken ct, HashSet<string> mediaHashes)
    {
        if (sizeLimit <= 0)
        {
            return [];
        }

        try
        {
            _logger.LogDebug("Cleaning up files beyond the cache size limit of {cacheSizeLimit} GiB", sizeLimit);
            var allLocalFiles = files
                .OrderBy(f => f.LastAccessTimeUtc).ToList();
            var totalCacheSizeInBytes = allLocalFiles.Sum(s => s.Length);
            long cacheSizeLimitInBytes = (long)ByteSize.FromGibiBytes(sizeLimit).Bytes;
            int skippedUnverified = 0;
            while (totalCacheSizeInBytes > cacheSizeLimitInBytes && allLocalFiles.Count != 0 && !ct.IsCancellationRequested)
            {
                var oldestFile = allLocalFiles[0];
                allLocalFiles.RemoveAt(0);
                // community media is reference-managed by the media GC - never evicted by size pressure
                if (mediaHashes.Contains(oldestFile.Name.ToUpperInvariant()))
                {
                    continue;
                }
                // row is kept with R2 as the durability layer: only evict the last
                // local copy once the remote object is verified to exist
                if (verifyAgainstR2
                    && !await _r2Storage.ExistsAsync(oldestFile.Name.ToUpperInvariant(), oldestFile.Length, ct).ConfigureAwait(false))
                {
                    skippedUnverified++;
                    continue;
                }
                totalCacheSizeInBytes -= oldestFile.Length;
                _logger.LogDebug("Deleting {oldestFile} with size {size}MiB", oldestFile.FullName, ByteSize.FromBytes(oldestFile.Length).MebiBytes);
                oldestFile.Delete();
                FileCache f = new() { Hash = oldestFile.Name.ToUpperInvariant() };
                if (deleteFromDb)
                    dbContext.Entry(f).State = EntityState.Deleted;
            }

            if (skippedUnverified > 0)
            {
                _logger.LogWarning("Kept {count} file(s) over the size limit: R2 copy could not be verified", skippedUnverified);
            }

            return allLocalFiles;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Error during cache size limit cleanup");
        }

        return [];
    }

    private List<FileInfo> CleanUpOrphanedFiles(List<FileCache> allFiles, List<FileInfo> allPhysicalFiles, CancellationToken ct)
    {
        var allFilesHashes = new HashSet<string>(allFiles.Select(a => a.Hash.ToUpperInvariant()), StringComparer.Ordinal);
        foreach (var file in allPhysicalFiles.ToList())
        {
            if (!allFilesHashes.Contains(file.Name.ToUpperInvariant()))
            {
                _metrics.DecGauge(MetricsAPI.GaugeFilesTotalSize, file.Length);
                _metrics.DecGauge(MetricsAPI.GaugeFilesTotal);
                file.Delete();
                _logger.LogDebug("File not in DB, deleting: {fileName}", file.Name);
                allPhysicalFiles.Remove(file);
            }

            ct.ThrowIfCancellationRequested();
        }

        return allPhysicalFiles;
    }

    private async Task<List<FileInfo>> CleanUpOutdatedFiles(string dir, List<FileInfo> allFilesInDir, int unusedRetention, int forcedDeletionAfterHours,
        bool deleteFromDb, bool retainDbEntries, SpheneDbContext dbContext, CancellationToken ct, HashSet<string> mediaHashes)
    {
        try
        {
            _logger.LogDebug("Cleaning up files older than {filesOlderThanDays} days", unusedRetention);
            if (forcedDeletionAfterHours > 0)
            {
                _logger.LogDebug("Cleaning up files written to longer than {hours}h ago", forcedDeletionAfterHours);
            }

            // clean up files in DB but not on disk or last access is expired
            var prevTime = DateTime.Now.Subtract(TimeSpan.FromDays(unusedRetention));
            var prevTimeForcedDeletion = DateTime.Now.Subtract(TimeSpan.FromHours(forcedDeletionAfterHours));
            List<FileCache> allDbFiles = await dbContext.Files.ToListAsync(ct).ConfigureAwait(false);
            List<string> removedFileHashes;

            if (!deleteFromDb)
            {
                removedFileHashes = CleanupViaFiles(allFilesInDir, forcedDeletionAfterHours, prevTime, prevTimeForcedDeletion, ct, mediaHashes);
            }
            else
            {
                removedFileHashes = await CleanupViaDb(dir, forcedDeletionAfterHours, retainDbEntries, dbContext, prevTime, prevTimeForcedDeletion, allDbFiles, ct, mediaHashes).ConfigureAwait(false);
            }

            // clean up files that are on disk but not in DB anymore
            return CleanUpOrphanedFiles(allDbFiles, allFilesInDir.Where(c => !removedFileHashes.Contains(c.Name, StringComparer.OrdinalIgnoreCase)).ToList(), ct);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Error during file cleanup of old files");
        }

        return [];
    }

    private void CleanUpStuckUploads(SpheneDbContext dbContext)
    {
        var pastTime = DateTime.UtcNow.Subtract(TimeSpan.FromMinutes(20));
        var stuckUploads = dbContext.Files.Where(f => !f.Uploaded && f.UploadDate < pastTime);
        dbContext.Files.RemoveRange(stuckUploads);
    }

    private async Task CleanUpTask(CancellationToken ct)
    {
        InitializeGauges();

        while (!ct.IsCancellationRequested)
        {
            var cleanupCheckMinutes = _configuration.GetValueOrDefault(nameof(StaticFilesServerConfiguration.CleanupCheckInMinutes), 15);
            bool useColdStorage = _configuration.GetValueOrDefault(nameof(StaticFilesServerConfiguration.UseColdStorage), false);
            bool retainDbEntries = _configuration.GetValueOrDefault(nameof(StaticFilesServerConfiguration.R2RetainDatabaseEntries), true)
                && _configuration.GetValueOrDefault(nameof(StaticFilesServerConfiguration.EnableR2Storage), false);
            var hotStorageDir = _configuration.GetValue<string>(nameof(StaticFilesServerConfiguration.CacheDirectory));
            var coldStorageDir = _configuration.GetValue<string>(nameof(StaticFilesServerConfiguration.ColdStorageDirectory));
            using var dbContext = await _dbContextFactory.CreateDbContextAsync().ConfigureAwait(false);

            var mediaHashes = new HashSet<string>(
                await dbContext.CommunityMedia.Select(m => m.Hash).ToListAsync(ct).ConfigureAwait(false),
                StringComparer.Ordinal);

            _logger.LogDebug("Running File Cleanup Task");

            try
            {
                using CancellationTokenSource timedCts = new();
                timedCts.CancelAfter(TimeSpan.FromMinutes(cleanupCheckMinutes - 1));
                using var linkedTokenCts = CancellationTokenSource.CreateLinkedTokenSource(timedCts.Token, ct);
                var linkedToken = linkedTokenCts.Token;

                DirectoryInfo dirHotStorage = new(hotStorageDir);
                _logger.LogDebug("File Cleanup Task gathering hot storage files");
                var allFilesInHotStorage = dirHotStorage.GetFiles("*", SearchOption.AllDirectories).ToList();

                var unusedRetention = _configuration.GetValueOrDefault(nameof(StaticFilesServerConfiguration.UnusedFileRetentionPeriodInDays), 14);
                var forcedDeletionAfterHours = _configuration.GetValueOrDefault(nameof(StaticFilesServerConfiguration.ForcedDeletionOfFilesAfterHours), -1);
                var sizeLimit = _configuration.GetValueOrDefault<double>(nameof(StaticFilesServerConfiguration.CacheSizeHardLimitInGiB), -1);

                _logger.LogDebug("File Cleanup Task cleaning up outdated hot storage files");
                var remainingHotFiles = await CleanUpOutdatedFiles(hotStorageDir, allFilesInHotStorage, unusedRetention, forcedDeletionAfterHours,
                    deleteFromDb: !useColdStorage, retainDbEntries: retainDbEntries, dbContext: dbContext,
                    ct: linkedToken, mediaHashes: mediaHashes).ConfigureAwait(false);

                _logger.LogDebug("File Cleanup Task cleaning up hot storage file beyond size limit");
                var finalRemainingHotFiles = await CleanUpFilesBeyondSizeLimit(remainingHotFiles, sizeLimit,
                    deleteFromDb: !useColdStorage && !retainDbEntries, verifyAgainstR2: retainDbEntries && !useColdStorage, dbContext: dbContext,
                    ct: linkedToken, mediaHashes: mediaHashes).ConfigureAwait(false);

                if (useColdStorage)
                {
                    DirectoryInfo dirColdStorage = new(coldStorageDir);
                    _logger.LogDebug("File Cleanup Task gathering cold storage files");
                    var allFilesInColdStorageDir = dirColdStorage.GetFiles("*", SearchOption.AllDirectories).ToList();

                    var coldStorageRetention = _configuration.GetValueOrDefault(nameof(StaticFilesServerConfiguration.ColdStorageUnusedFileRetentionPeriodInDays), 60);
                    var coldStorageSize = _configuration.GetValueOrDefault<double>(nameof(StaticFilesServerConfiguration.ColdStorageSizeHardLimitInGiB), -1);

                    // clean up cold storage
                    _logger.LogDebug("File Cleanup Task cleaning up outdated cold storage files");
                    var remainingColdFiles = await CleanUpOutdatedFiles(coldStorageDir, allFilesInColdStorageDir, coldStorageRetention, forcedDeletionAfterHours: -1,
                        deleteFromDb: true, retainDbEntries: retainDbEntries, dbContext: dbContext,
                        ct: linkedToken, mediaHashes: mediaHashes).ConfigureAwait(false);
                    _logger.LogDebug("File Cleanup Task cleaning up cold storage file beyond size limit");
                    var finalRemainingColdFiles = await CleanUpFilesBeyondSizeLimit(remainingColdFiles, coldStorageSize,
                        deleteFromDb: !retainDbEntries, verifyAgainstR2: retainDbEntries, dbContext: dbContext,
                        ct: linkedToken, mediaHashes: mediaHashes).ConfigureAwait(false);
                }
            }
            catch (Exception e)
            {
                _logger.LogError(e, "Error during cleanup task");
            }
            finally
            {
                CleanUpStuckUploads(dbContext);

                await dbContext.SaveChangesAsync(ct).ConfigureAwait(false);
            }

            if (useColdStorage)
            {
                DirectoryInfo dirColdStorageAfterCleanup = new(coldStorageDir);
                var allFilesInColdStorageAfterCleanup = dirColdStorageAfterCleanup.GetFiles("*", SearchOption.AllDirectories).ToList();

                _metrics.SetGaugeTo(MetricsAPI.GaugeFilesTotalSizeColdStorage, allFilesInColdStorageAfterCleanup.Sum(f => { try { return f.Length; } catch { return 0; } }));
                _metrics.SetGaugeTo(MetricsAPI.GaugeFilesTotalColdStorage, allFilesInColdStorageAfterCleanup.Count);
            }

            DirectoryInfo dirHotStorageAfterCleanup = new(hotStorageDir);
            var allFilesInHotStorageAfterCleanup = dirHotStorageAfterCleanup.GetFiles("*", SearchOption.AllDirectories).ToList();

            _metrics.SetGaugeTo(MetricsAPI.GaugeFilesTotalSize, allFilesInHotStorageAfterCleanup.Sum(f => { try { return f.Length; } catch { return 0; } }));
            _metrics.SetGaugeTo(MetricsAPI.GaugeFilesTotal, allFilesInHotStorageAfterCleanup.Count);

            var now = DateTime.Now;
            TimeOnly currentTime = new(now.Hour, now.Minute, now.Second);
            TimeOnly futureTime = new(now.Hour, now.Minute - now.Minute % cleanupCheckMinutes, 0);
            var span = futureTime.AddMinutes(cleanupCheckMinutes) - currentTime;

            _logger.LogDebug("File Cleanup Complete, next run at {date}", now.Add(span));
            await Task.Delay(span, ct).ConfigureAwait(false);
        }
    }
    private async Task<List<string>> CleanupViaDb(string dir, int forcedDeletionAfterHours, bool retainDbEntries,
        SpheneDbContext dbContext, DateTime lastAccessCutoffTime, DateTime forcedDeletionCutoffTime, List<FileCache> allDbFiles, CancellationToken ct,
        HashSet<string> mediaHashes)
    {
        int fileCounter = 0;
        int skippedUnverifiedR2 = 0;
        List<string> removedFileHashes = new();
        foreach (var fileCache in allDbFiles.Where(f => f.Uploaded))
        {
            // community media is reference-managed by the media GC - never age-deleted here
            if (mediaHashes.Contains(fileCache.Hash))
            {
                continue;
            }

            bool deleteCurrentFile = false;
            var file = FilePathUtil.GetFileInfoForHash(dir, fileCache.Hash);
            if (file == null)
            {
                _logger.LogDebug("File does not exist anymore: {fileName}", fileCache.Hash);
                deleteCurrentFile = true;
            }
            else if (file != null && file.LastAccessTime < lastAccessCutoffTime)
            {
                _logger.LogDebug("File outdated: {fileName}, {fileSize}MiB", file.Name, ByteSize.FromBytes(file.Length).MebiBytes);
                deleteCurrentFile = true;
            }
            else if (file != null && forcedDeletionAfterHours > 0 && file.LastWriteTime < forcedDeletionCutoffTime)
            {
                _logger.LogDebug("File forcefully deleted: {fileName}, {fileSize}MiB", file.Name, ByteSize.FromBytes(file.Length).MebiBytes);
                deleteCurrentFile = true;
            }

            // only used if file in db has no raw size for whatever reason
            if (!deleteCurrentFile && file != null && fileCache.RawSize == 0)
            {
                try
                {
                    var length = LZ4Wrapper.Unwrap(File.ReadAllBytes(file.FullName)).LongLength;
                    _logger.LogDebug("Setting Raw File Size of " + fileCache.Hash + " to " + length);
                    fileCache.RawSize = length;
                    if (fileCounter % 1000 == 0)
                        await dbContext.SaveChangesAsync().ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "Could not unpack {fileName}", file.FullName);
                }
            }

            // do actual deletion of file and remove also from db if needed
            if (deleteCurrentFile)
            {
                // when retaining db rows R2 is the durability layer: only drop the
                // last local copy if the remote object is verified to exist
                if (file != null && retainDbEntries
                    && !await _r2Storage.ExistsAsync(fileCache.Hash, fileCache.Size, ct).ConfigureAwait(false))
                {
                    skippedUnverifiedR2++;
                }
                else
                {
                    if (file != null) file.Delete();

                    removedFileHashes.Add(fileCache.Hash);
                    if (!retainDbEntries)
                    {
                        dbContext.Files.Remove(fileCache);
                    }
                }
            }

            // only used if file in db has no size for whatever reason
            if (!deleteCurrentFile && file != null && fileCache.Size == 0)
            {
                _logger.LogDebug("Setting File Size of " + fileCache.Hash + " to " + file.Length);
                fileCache.Size = file.Length;
                // commit every 1000 files to db
                if (fileCounter % 1000 == 0)
                    await dbContext.SaveChangesAsync().ConfigureAwait(false);
            }

            fileCounter++;

            ct.ThrowIfCancellationRequested();
        }

        if (skippedUnverifiedR2 > 0)
        {
            _logger.LogWarning("Kept {count} file(s) scheduled for deletion: R2 copy could not be verified", skippedUnverifiedR2);
        }

        return removedFileHashes;
    }

    private List<string> CleanupViaFiles(List<FileInfo> allFilesInDir, int forcedDeletionAfterHours,
        DateTime lastAccessCutoffTime, DateTime forcedDeletionCutoffTime, CancellationToken ct, HashSet<string> mediaHashes)
    {
        List<string> removedFileHashes = new List<string>();

        foreach (var file in allFilesInDir)
        {
            // community media is reference-managed by the media GC - never age-deleted here
            if (mediaHashes.Contains(file.Name.ToUpperInvariant()))
            {
                continue;
            }
            bool deleteCurrentFile = false;
            if (file != null && file.LastAccessTime < lastAccessCutoffTime)
            {
                _logger.LogDebug("File outdated: {fileName}, {fileSize}MiB", file.Name, ByteSize.FromBytes(file.Length).MebiBytes);
                deleteCurrentFile = true;
            }
            else if (file != null && forcedDeletionAfterHours > 0 && file.LastWriteTime < forcedDeletionCutoffTime)
            {
                _logger.LogDebug("File forcefully deleted: {fileName}, {fileSize}MiB", file.Name, ByteSize.FromBytes(file.Length).MebiBytes);
                deleteCurrentFile = true;
            }

            if (deleteCurrentFile)
            {
                if (file != null) file.Delete();

                removedFileHashes.Add(file.Name);
            }

            ct.ThrowIfCancellationRequested();
        }

        return removedFileHashes;
    }

    private void InitializeGauges()
    {
        bool useColdStorage = _configuration.GetValueOrDefault(nameof(StaticFilesServerConfiguration.UseColdStorage), false);

        if (useColdStorage)
        {
            var coldStorageDir = _configuration.GetValue<string>(nameof(StaticFilesServerConfiguration.ColdStorageDirectory));

            DirectoryInfo dirColdStorage = new(coldStorageDir);
            var allFilesInColdStorageDir = dirColdStorage.GetFiles("*", SearchOption.AllDirectories).ToList();

            _metrics.SetGaugeTo(MetricsAPI.GaugeFilesTotalSizeColdStorage, allFilesInColdStorageDir.Sum(f => f.Length));
            _metrics.SetGaugeTo(MetricsAPI.GaugeFilesTotalColdStorage, allFilesInColdStorageDir.Count);
        }

        var hotStorageDir = _configuration.GetValue<string>(nameof(StaticFilesServerConfiguration.CacheDirectory));
        DirectoryInfo dirHotStorage = new(hotStorageDir);
        var allFilesInHotStorage = dirHotStorage.GetFiles("*", SearchOption.AllDirectories).ToList();

        _metrics.SetGaugeTo(MetricsAPI.GaugeFilesTotalSize, allFilesInHotStorage.Sum(f => { try { return f.Length; } catch { return 0; } }));
        _metrics.SetGaugeTo(MetricsAPI.GaugeFilesTotal, allFilesInHotStorage.Count);
    }
}
