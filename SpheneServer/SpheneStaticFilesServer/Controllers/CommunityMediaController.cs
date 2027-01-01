#nullable enable
using System.Security.Cryptography;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using SpheneShared.Data;
using SpheneShared.Models;
using SpheneShared.Services;
using SpheneShared.Utils;
using SpheneShared.Utils.Configuration;
using SpheneStaticFilesServer.Services;
using SpheneStaticFilesServer.Utils;

namespace SpheneStaticFilesServer.Controllers;

/// <summary>
/// Community media download - hash-addressed images for gallery/events/banners. The 40-char hash is the capability:
/// unguessable, content-addressed, immutable; anonymous access is safe.
/// </summary>
[Route("community/media")]
[AllowAnonymous]
public class CommunityMediaController : ControllerBase
{
    private const long MaxMediaBytes = 4 * 1024 * 1024;
    /// <summary>
    /// Upper bound for awaiting the durable R2 copy on upload -
    /// keeps a degraded R2 from stalling while the common case stays synchronous.
    /// </summary>
    private static readonly TimeSpan R2UploadTimeout = TimeSpan.FromSeconds(15);

    private readonly CachedFileProvider _cachedFileProvider;
    private readonly IDbContextFactory<SpheneDbContext> _dbContextFactory;
    private readonly ILogger<CommunityMediaController> _logger;
    private readonly R2StorageService _r2Storage;
    private readonly string _basePath;

    public CommunityMediaController(CachedFileProvider cachedFileProvider,
        IDbContextFactory<SpheneDbContext> dbContextFactory,
        ILogger<CommunityMediaController> logger,
        IConfigurationService<StaticFilesServerConfiguration> configuration,
        R2StorageService r2Storage) : base(logger)
    {
        _cachedFileProvider = cachedFileProvider;
        _dbContextFactory = dbContextFactory;
        _logger = logger;
        _r2Storage = r2Storage;
        _basePath = configuration.GetValueOrDefault(nameof(StaticFilesServerConfiguration.UseColdStorage), false)
            ? configuration.GetValue<string>(nameof(StaticFilesServerConfiguration.ColdStorageDirectory))
            : configuration.GetValue<string>(nameof(StaticFilesServerConfiguration.CacheDirectory));
    }

    /// <summary>Streams the payload for a media hash - 404 when unknown.</summary>
    [HttpGet("{hash}")]
    [ResponseCache(Duration = 31536000, Location = ResponseCacheLocation.Any, NoStore = false)]
    public async Task<IActionResult> Get(string hash, CancellationToken requestAborted)
    {
        hash = hash.ToUpperInvariant();
        if (hash.Length != 40 || !hash.All(Uri.IsHexDigit))
        {
            return BadRequest();
        }

        await using var dbContext = await _dbContextFactory
            .CreateDbContextAsync(requestAborted).ConfigureAwait(false);
        var media = await dbContext.CommunityMedia.AsNoTracking()
            .Where(m => m.Hash == hash)
            .Select(m => new { m.ContentType })
            .SingleOrDefaultAsync(requestAborted).ConfigureAwait(false);
        if (media == null)
        {
            return NotFound();
        }

        var file = await _cachedFileProvider.DownloadAndGetLocalFileInfo(hash)
            .ConfigureAwait(false);
        if (file == null || !file.Exists)
        {
            _logger.LogDebug("community/media miss · {hash}", hash);
            return NotFound();
        }

        return PhysicalFile(file.FullName,
            string.IsNullOrWhiteSpace(media.ContentType) ? "application/octet-stream" : media.ContentType!,
            enableRangeProcessing: false);
    }

    /// <summary>
    /// Community media upload -
    /// raw bytes under the SHA-256 media digest from <c>CommunityMediaService.ComputeMediaHash</c> (unlike /files/upload
    /// which stores LZ4-wrapped under SHA-1), so GET streams without decompression.
    /// </summary>
    [HttpPost("{hash}")]
    [Authorize]
    [RequestSizeLimit(MaxMediaBytes)]
    public async Task<IActionResult> Upload(string hash, [FromQuery] string? contentType,
        CancellationToken requestAborted)
    {
        hash = hash.ToUpperInvariant();
        if (hash.Length != 40 || !hash.All(Uri.IsHexDigit))
        {
            return BadRequest();
        }

        using var ms = new MemoryStream();
        await Request.Body.CopyToAsync(ms, requestAborted).ConfigureAwait(false);
        var bytes = ms.ToArray();
        if (bytes.Length == 0 || bytes.Length > MaxMediaBytes)
        {
            return BadRequest();
        }

        // Byte-identical to CommunityMediaService.ComputeMediaHash - the media
        // digest is derived from the RAW payload, not a compressed frame.
        if (!string.Equals(Convert.ToHexString(SHA256.HashData(bytes), 0, 20),
                hash, StringComparison.Ordinal))
        {
            return BadRequest();
        }

        await using var dbContext = await _dbContextFactory
            .CreateDbContextAsync(requestAborted).ConfigureAwait(false);

        var path = FilePathUtil.GetFilePath(_basePath, hash);
        var existing = await dbContext.Files.FindAsync([hash], requestAborted)
            .ConfigureAwait(false);
        if (existing is { Uploaded: true } && existing.Size == bytes.Length
            && System.IO.File.Exists(path)
            && new FileInfo(path).Length == bytes.Length)
        {
            return Ok();
        }

        await System.IO.File.WriteAllBytesAsync(path, bytes, requestAborted)
            .ConfigureAwait(false);

        var uploaderUid = await ResolveUploaderUidAsync(dbContext, requestAborted)
            .ConfigureAwait(false);
        if (existing == null)
        {
            existing = new FileCache { Hash = hash };
            await dbContext.Files.AddAsync(existing).ConfigureAwait(false);
        }
        existing.UploadDate = DateTime.UtcNow;
        if (uploaderUid != null)
        {
            existing.UploaderUID = uploaderUid;
        }
        existing.Size = bytes.Length;
        existing.RawSize = bytes.Length;
        existing.Uploaded = true;

        if (!string.IsNullOrWhiteSpace(contentType) && uploaderUid != null)
        {
            var media = await dbContext.CommunityMedia
                .SingleOrDefaultAsync(m => m.Hash == hash, requestAborted).ConfigureAwait(false);
            if (media == null)
            {
                dbContext.CommunityMedia.Add(new CommunityMedia
                {
                    Hash = hash,
                    UploaderUID = uploaderUid,
                    ContentType = contentType,
                    Size = bytes.Length,
                    RefCount = 0,
                    CreatedAt = DateTime.UtcNow
                });
            }
            else if (string.IsNullOrWhiteSpace(media.ContentType))
            {
                media.ContentType = contentType;
            }
        }

        await dbContext.SaveChangesAsync(requestAborted).ConfigureAwait(false);

        // Await the durable copy before acknowledging:
        // the community-changed push reaches viewers within ms, and a GET hitting a node without the file 404s while a background R2 PUT is in flight -
        // the client then negative-caches the hash.
        // Bounded so a degraded R2 can't park the request.A failed copy degrades to local-only.
        if (_r2Storage.IsEnabled())
        {
            try
            {
                using var r2Timeout = new CancellationTokenSource(R2UploadTimeout);
                if (!await _r2Storage.UploadIfMissingAsync(hash, path, r2Timeout.Token).ConfigureAwait(false))
                {
                    _logger.LogWarning("R2 copy for community media {file} did not complete before ack", hash);
                }
            }
            catch (OperationCanceledException)
            {
                _logger.LogWarning("R2 copy for community media {file} timed out; file remains on local cache", hash);
            }
        }
        _logger.LogDebug("{user}|{file}: Community media stored", uploaderUid, hash);
        return Ok();
    }

    /// <summary>
    /// The uid claim of a real user, or null when the caller is a service token.
    /// Server-to-server tokens carry the shard name in the uid claim, not a user
    /// that exists in `users` - stamping it violates the uploader FK on
    /// file_caches/community_media. Internal uploads leave the uploader unset;
    /// the main server's record step writes the community_media row with the
    /// real owner uid.
    /// </summary>
    private async Task<string?> ResolveUploaderUidAsync(
        SpheneDbContext dbContext, CancellationToken requestAborted)
    {
        var claimUid = HttpContext.User.Claims
            .FirstOrDefault(f => string.Equals(f.Type, SpheneClaimTypes.Uid, StringComparison.Ordinal))
            ?.Value;
        if (claimUid == null)
        {
            return null;
        }

        var exists = await dbContext.Users.AsNoTracking()
            .AnyAsync(u => u.UID == claimUid, requestAborted).ConfigureAwait(false);
        return exists ? claimUid : null;
    }
}
