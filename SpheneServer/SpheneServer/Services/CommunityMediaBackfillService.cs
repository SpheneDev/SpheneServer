using System.Net.Http.Headers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Hosting;
using SpheneShared.Data;
using SpheneShared.Services;
using SpheneShared.Utils;
using SpheneShared.Utils.Configuration;

namespace SpheneServer.Services;

/// <summary>
/// Lazy resumable base64 -> file-server media migration: hash, upload, stamp the media hash, keep base64 for dual-write
/// safety. Batch-bounded, idempotent; gated by <see cref="ServerConfiguration.CommunityMediaBackfillEnabled"/>.
/// </summary>
public sealed class CommunityMediaBackfillService : BackgroundService
{
    /// <summary>Rows processed per entity type per sweep - keeps DB + CDN load bounded.</summary>
    private const int BatchSize = 25;
    private static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan ErrorBackoff = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan ProbeTimeout = TimeSpan.FromSeconds(10);

    private readonly IDbContextFactory<SpheneDbContext> _dbFactory;
    private readonly IConfigurationService<ServerConfiguration> _config;
    private readonly ServerTokenGenerator _tokenGenerator;
    private readonly ILogger<CommunityMediaBackfillService> _logger;
    private readonly HttpClient _httpClient;
    private int _probeOutageCount;
    private bool _drainedLogged;

    public CommunityMediaBackfillService(IDbContextFactory<SpheneDbContext> dbFactory,
        IConfigurationService<ServerConfiguration> config,
        ServerTokenGenerator tokenGenerator,
        ILogger<CommunityMediaBackfillService> logger,
        HttpMessageHandler? httpHandler = null)
    {
        _dbFactory = dbFactory;
        _config = config;
        _tokenGenerator = tokenGenerator;
        _logger = logger;
        _httpClient = httpHandler == null ? new HttpClient() : new HttpClient(httpHandler);
    }

    public override void Dispose()
    {
        _httpClient.Dispose();
        base.Dispose();
    }

    /// <inheritdoc/>
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!_config.GetValueOrDefault(nameof(ServerConfiguration.CommunityMediaBackfillEnabled), false))
        {
            _logger.LogInformation("Community media backfill disabled - set CommunityMediaBackfillEnabled to opt in");
            return;
        }

        var cdn = _config.GetValue<Uri>(nameof(ServerConfiguration.CdnFullUrl));
        if (cdn == null)
        {
            _logger.LogWarning("Community media backfill enabled but no CdnFullUrl configured - aborting");
            return;
        }

        var uploadBase = new Uri(cdn, "community/media/").ToString();
        var healthProbe = new Uri(cdn, "health");

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                // Hosted services start before the listeners do - a reverse proxy in front
                // of the file server answers 5xx until the upstream binds, so every upload
                // in that window would 503. Gate sweeps on the anonymous health endpoint.
                if (!await ProbeCdnAsync(healthProbe, stoppingToken).ConfigureAwait(false))
                {
                    await Task.Delay(PollInterval, stoppingToken).ConfigureAwait(false);
                    continue;
                }

                var (migrated, pending) = await SweepAsync(uploadBase, stoppingToken).ConfigureAwait(false);
                if (migrated > 0)
                {
                    _drainedLogged = false;
                    _logger.LogInformation("Media backfill migrated {count} row(s) this sweep", migrated);
                }
                else
                {
                    if (pending == 0 && !_drainedLogged)
                    {
                        _drainedLogged = true;
                        _logger.LogInformation("Media backfill queue drained - all base64 media migrated");
                    }
                    else if (pending > 0)
                    {
                        _drainedLogged = false;
                    }
                    await Task.Delay(PollInterval, stoppingToken).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Media backfill sweep failed - retrying after backoff");
                try
                {
                    await Task.Delay(ErrorBackoff, stoppingToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                {
                    break;
                }
            }
        }
    }

    /// <summary>
    /// One bounded sweep across every media-carrying entity type - returns rows migrated
    /// plus candidates still in the selection (skipped/failed), so the caller can tell a
    /// drained queue apart from rows pending retry.
    /// </summary>
    private async Task<(int Migrated, int Pending)> SweepAsync(string uploadBase, CancellationToken token)
    {
        await using var ctx = await _dbFactory.CreateDbContextAsync(token).ConfigureAwait(false);
        var migrated = 0;

        var gallery = await ctx.SyncshellCommunityGallery
            .Where(g => g.ImageBase64 != null && g.ImageMediaHash == null)
            .OrderBy(g => g.Id).Take(BatchSize).ToListAsync(token).ConfigureAwait(false);
        foreach (var g in gallery)
        {
            // Poison check first - clearing a payload that can never migrate must
            // not depend on an uploader being resolvable.
            if (!TryDecodeMedia(g.ImageBase64, out var galleryBytes))
            {
                g.ImageBase64 = null;
                migrated++;
                continue;
            }
            var uploader = await ResolveMediaUploaderAsync(ctx, g.UploadedByUid, g.GroupGID, token)
                .ConfigureAwait(false);
            if (uploader == null) continue;
            var hash = await MigrateOneAsync(uploadBase, galleryBytes, token).ConfigureAwait(false);
            if (hash == null) continue;
            g.ImageMediaHash = hash;
            await RecordAsync(ctx, hash, uploader, g.ContentType, g.Size, token).ConfigureAwait(false);
            migrated++;
        }

        var events = await ctx.SyncshellCommunityEvents
            .Where(e => e.ImageBase64 != null && e.ImageMediaHash == null)
            .OrderBy(e => e.Id).Take(BatchSize).ToListAsync(token).ConfigureAwait(false);
        foreach (var e in events)
        {
            if (!TryDecodeMedia(e.ImageBase64, out var eventBytes))
            {
                e.ImageBase64 = null;
                migrated++;
                continue;
            }
            var uploader = await ResolveMediaUploaderAsync(ctx, null, e.GroupGID, token)
                .ConfigureAwait(false);
            if (uploader == null) continue;
            var hash = await MigrateOneAsync(uploadBase, eventBytes, token).ConfigureAwait(false);
            if (hash == null) continue;
            e.ImageMediaHash = hash;
            await RecordAsync(ctx, hash, uploader, null, null, token).ConfigureAwait(false);
            migrated++;
        }

        var welcome = await ctx.SyncshellWelcomePages
            .Where(w => (w.WelcomeImageBase64 != null && w.WelcomeMediaHash == null)
                || (w.AvatarImageBase64 != null && w.AvatarMediaHash == null))
            .OrderBy(w => w.GroupGID).Take(BatchSize).ToListAsync(token).ConfigureAwait(false);
        foreach (var w in welcome)
        {
            var uploader = (string?)null;
            var uploaderResolved = false;
            if (w.WelcomeImageBase64 != null && w.WelcomeMediaHash == null)
            {
                if (!TryDecodeMedia(w.WelcomeImageBase64, out var welcomeBytes))
                {
                    w.WelcomeImageBase64 = null;
                    migrated++;
                }
                else
                {
                    uploader = await ResolveMediaUploaderAsync(ctx, null, w.GroupGID, token)
                        .ConfigureAwait(false);
                    uploaderResolved = true;
                    if (uploader != null)
                    {
                        var hash = await MigrateOneAsync(uploadBase, welcomeBytes, token)
                            .ConfigureAwait(false);
                        if (hash != null)
                        {
                            w.WelcomeMediaHash = hash;
                            await RecordAsync(ctx, hash, uploader, w.ImageContentType, w.ImageSize, token)
                                .ConfigureAwait(false);
                            migrated++;
                        }
                    }
                }
            }
            if (w.AvatarImageBase64 != null && w.AvatarMediaHash == null)
            {
                if (!TryDecodeMedia(w.AvatarImageBase64, out var avatarBytes))
                {
                    w.AvatarImageBase64 = null;
                    migrated++;
                }
                else
                {
                    if (!uploaderResolved)
                    {
                        uploader = await ResolveMediaUploaderAsync(ctx, null, w.GroupGID, token)
                            .ConfigureAwait(false);
                    }
                    if (uploader != null)
                    {
                        var hash = await MigrateOneAsync(uploadBase, avatarBytes, token)
                            .ConfigureAwait(false);
                        if (hash != null)
                        {
                            w.AvatarMediaHash = hash;
                            await RecordAsync(ctx, hash, uploader, w.AvatarContentType, w.AvatarSize, token)
                                .ConfigureAwait(false);
                            migrated++;
                        }
                    }
                }
            }
        }

        // User profile avatars - the hash column predates the media pipeline, so
        // pre-feature rows carry base64 without a resolvable hash. Also repairs
        // stamped-but-unuploaded rows: a hash whose bytes never reached the file
        // server 404s for every viewer until the upload is replayed.
        var profiles = await ctx.UserProfileData
            .Where(p => p.Base64ProfileImage != null)
            .Where(p => p.ProfileImageMediaHash == null
                || !ctx.Files.Any(f => f.Hash == p.ProfileImageMediaHash && f.Uploaded))
            .OrderBy(p => p.UserUID).Take(BatchSize).ToListAsync(token).ConfigureAwait(false);
        foreach (var p in profiles)
        {
            if (!TryDecodeMedia(p.Base64ProfileImage, out var profileBytes))
            {
                // Undecodable payload can never migrate - drop it plus any stale
                // advertisement so viewers stop 404ing and the row leaves the selection.
                p.Base64ProfileImage = null;
                if (p.ProfileImageMediaHash != null)
                {
                    p.ProfileImageMediaHash = null;
                }
                migrated++;
                continue;
            }
            var uploader = await ResolveMediaUploaderAsync(ctx, p.UserUID, null, token)
                .ConfigureAwait(false);
            if (uploader == null) continue;
            var hash = await MigrateOneAsync(uploadBase, profileBytes, token)
                .ConfigureAwait(false);
            if (hash == null)
            {
                // Upload failure is transient; a stale advertisement still has to go
                // so viewers stop 404ing on bytes that never arrive.
                if (p.ProfileImageMediaHash != null)
                {
                    p.ProfileImageMediaHash = null;
                    migrated++;
                }
                continue;
            }
            var hadStamp = p.ProfileImageMediaHash != null;
            p.ProfileImageMediaHash = hash;
            if (hadStamp)
            {
                // The reference was already counted when the hash was stamped -
                // only recreate the media row when it is missing entirely.
                await EnsureRecordedAsync(ctx, hash, uploader, "image/png", null, token)
                    .ConfigureAwait(false);
            }
            else
            {
                await RecordAsync(ctx, hash, uploader, "image/png", null, token)
                    .ConfigureAwait(false);
            }
            migrated++;
        }

        // Profile gallery photos - the hash column ships with the media pipeline,
        // pre-feature rows carry base64 only. Same stamped-but-unuploaded repair
        // contract as avatars; the photo owner resolves as uploader.
        var profilePhotos = await ctx.UserProfileGalleryImages
            .Where(g => g.ImageBase64 != null)
            .Where(g => g.ImageMediaHash == null
                || !ctx.Files.Any(f => f.Hash == g.ImageMediaHash && f.Uploaded))
            .OrderBy(g => g.Id).Take(BatchSize).ToListAsync(token).ConfigureAwait(false);
        foreach (var g in profilePhotos)
        {
            if (!TryDecodeMedia(g.ImageBase64, out var photoBytes))
            {
                g.ImageBase64 = null;
                if (g.ImageMediaHash != null)
                {
                    g.ImageMediaHash = null;
                }
                migrated++;
                continue;
            }
            var uploader = await ResolveMediaUploaderAsync(ctx, g.UserUID, null, token)
                .ConfigureAwait(false);
            if (uploader == null) continue;
            var hash = await MigrateOneAsync(uploadBase, photoBytes, token).ConfigureAwait(false);
            if (hash == null)
            {
                if (g.ImageMediaHash != null)
                {
                    g.ImageMediaHash = null;
                    migrated++;
                }
                continue;
            }
            var hadPhotoStamp = g.ImageMediaHash != null;
            g.ImageMediaHash = hash;
            if (hadPhotoStamp)
            {
                await EnsureRecordedAsync(ctx, hash, uploader, g.ContentType, g.Size, token)
                    .ConfigureAwait(false);
            }
            else
            {
                await RecordAsync(ctx, hash, uploader, g.ContentType, g.Size, token)
                    .ConfigureAwait(false);
            }
            migrated++;
        }

        if (migrated > 0)
        {
            await ctx.SaveChangesAsync(token).ConfigureAwait(false);
        }
        var pending = gallery.Count + events.Count + welcome.Count + profiles.Count + profilePhotos.Count;
        return (migrated, pending);
    }

    /// <summary>
    /// File-server readiness gate. Any non-5xx response counts as reachable - deployments
    /// fronting the CDN without a /health route still migrate, while a 5xx (proxy before
    /// bound upstream, or the app itself down) pauses sweeps instead of burning a batch
    /// of guaranteed-failed uploads. Transport failures and probe timeouts count as down.
    /// </summary>
    private async Task<bool> ProbeCdnAsync(Uri healthUri, CancellationToken token)
    {
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(ProbeTimeout);
            using var response = await _httpClient.GetAsync(healthUri, timeout.Token).ConfigureAwait(false);
            if ((int)response.StatusCode < 500)
            {
                if (_probeOutageCount > 0)
                {
                    _logger.LogInformation("File server reachable again after {count} failed probes - resuming media backfill", _probeOutageCount);
                }
                _probeOutageCount = 0;
                return true;
            }
            ReportProbeOutage(response.StatusCode.ToString());
            return false;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            ReportProbeOutage(ex.GetType().Name);
            return false;
        }
    }

    private void ReportProbeOutage(string detail)
    {
        _probeOutageCount++;
        _logger.LogDebug("Media backfill paused - file server not ready ({detail}, outage #{count})",
            detail, _probeOutageCount);
    }

    /// <summary>
    /// Decodes a payload for migration - false on null, empty/whitespace-only or
    /// malformed base64 and on zero-length decodes (Convert treats "" as valid).
    /// Those payloads can never migrate, so callers clear the field instead of
    /// retrying a poison row every sweep.
    /// </summary>
    private static bool TryDecodeMedia(string? base64, out byte[] bytes)
    {
        bytes = [];
        if (string.IsNullOrWhiteSpace(base64)) return false;
        try
        {
            bytes = Convert.FromBase64String(base64);
            return bytes.Length > 0;
        }
        catch (FormatException)
        {
            bytes = [];
            return false;
        }
    }

    /// <summary>Hash → upload one payload; null on upload failure (retry next sweep).</summary>
    private async Task<string?> MigrateOneAsync(string uploadBase, byte[] bytes, CancellationToken token)
    {
        var hash = CommunityMediaService.ComputeMediaHash(bytes);
        using var request = new HttpRequestMessage(HttpMethod.Post, uploadBase + hash)
        {
            Content = new ByteArrayContent(bytes)
        };
        request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _tokenGenerator.Token);
        using var response = await _httpClient.SendAsync(request, token).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            _logger.LogDebug("Media backfill upload failed · {hash} · {status}", hash, response.StatusCode);
            return null;
        }
        return hash;
    }

    /// <summary>
    /// community_media.uploader_uid is NOT NULL and FK'd to users - resolve an
    /// uploader that actually exists: the candidate uid, then the group's owner
    /// (covers group-owned media like welcome pages/events; city shells resolve
    /// to the system user), then the system user. Null = unrecordable right now;
    /// the caller skips stamping so the row is retried next sweep.
    /// </summary>
    private static async Task<string?> ResolveMediaUploaderAsync(SpheneDbContext ctx,
        string? candidateUid, string? groupGid, CancellationToken token)
    {
        if (candidateUid != null
            && await ctx.Users.AsNoTracking()
                .AnyAsync(u => u.UID == candidateUid, token).ConfigureAwait(false))
        {
            return candidateUid;
        }

        if (groupGid != null)
        {
            var owner = await ctx.Groups.AsNoTracking()
                .Where(g => g.GID == groupGid)
                .Select(g => g.OwnerUID).FirstOrDefaultAsync(token).ConfigureAwait(false);
            if (owner != null)
            {
                return owner;
            }
        }

        return await ctx.Users.AsNoTracking()
            .Where(u => u.UID == PublicCitySyncshellIdentity.SystemUserUID)
            .Select(u => u.UID).FirstOrDefaultAsync(token).ConfigureAwait(false);
    }

    private static async Task RecordAsync(SpheneDbContext ctx, string hash, string uploaderUid,
        string? contentType, long? size, CancellationToken token)
    {
        // Local first: a hash already Add()ed by an earlier section this sweep is
        // invisible to SingleOrDefaultAsync (it only hits the DB) - a second Add
        // with the same key would throw an identity conflict and kill the sweep.
        var existing = ctx.CommunityMedia.Local.FirstOrDefault(m => m.Hash == hash)
            ?? await ctx.CommunityMedia
                .SingleOrDefaultAsync(m => m.Hash == hash, token).ConfigureAwait(false);
        if (existing != null)
        {
            existing.RefCount++; // another entity now references this blob
            return;
        }
        ctx.CommunityMedia.Add(new SpheneShared.Models.CommunityMedia
        {
            Hash = hash,
            UploaderUID = uploaderUid,
            ContentType = contentType,
            Size = size ?? 0,
            RefCount = 1,
            CreatedAt = DateTime.UtcNow
        });
    }

    /// <summary>Adds the media row when missing without touching RefCount - used when
    /// the referencing entity was already counted (repair path).</summary>
    private static async Task EnsureRecordedAsync(SpheneDbContext ctx, string hash,
        string uploaderUid, string? contentType, long? size, CancellationToken token)
    {
        var exists = ctx.CommunityMedia.Local.Any(m => m.Hash == hash)
            || await ctx.CommunityMedia
                .AnyAsync(m => m.Hash == hash, token).ConfigureAwait(false);
        if (exists) return;
        ctx.CommunityMedia.Add(new SpheneShared.Models.CommunityMedia
        {
            Hash = hash,
            UploaderUID = uploaderUid,
            ContentType = contentType,
            Size = size ?? 0,
            RefCount = 1,
            CreatedAt = DateTime.UtcNow
        });
    }
}
