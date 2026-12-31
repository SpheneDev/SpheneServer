using Microsoft.EntityFrameworkCore;
using SpheneShared.Data;

namespace SpheneShared.Utils;

/// <summary>
/// Reference accounting for hash-addressed community media. community_media rows are
/// keyed by content hash - identical bytes uploaded by different users collapse into a
/// single row, so "who references this hash" (not "who uploaded it") decides liveness.
/// The GC sweeps rows whose hash no referencing column contains anymore.
/// </summary>
public static class CommunityMediaGc
{
    /// <summary>
    /// Counts how many entity columns reference each media hash. Sources:
    /// profile avatar/banner/row, blog covers, profile gallery images,
    /// welcome-page welcome/avatar, community event image/preview, community gallery.
    /// </summary>
    public static async Task<Dictionary<string, int>> CollectLiveReferenceCountsAsync(
        SpheneDbContext dbContext, CancellationToken ct)
    {
        var counts = new Dictionary<string, int>(StringComparer.Ordinal);

        void Add(IEnumerable<string?> hashes)
        {
            foreach (var hash in hashes)
            {
                if (string.IsNullOrEmpty(hash)) continue;
                counts.TryGetValue(hash, out var n);
                counts[hash] = n + 1;
            }
        }

        Add(await dbContext.UserProfileData.AsNoTracking()
            .Select(p => p.ProfileImageMediaHash).ToListAsync(ct).ConfigureAwait(false));
        Add(await dbContext.UserProfileData.AsNoTracking()
            .Select(p => p.BannerMediaHash).ToListAsync(ct).ConfigureAwait(false));
        Add(await dbContext.UserProfileData.AsNoTracking()
            .Select(p => p.RowImageMediaHash).ToListAsync(ct).ConfigureAwait(false));
        Add(await dbContext.UserProfileBlogPosts.AsNoTracking()
            .Select(p => p.CoverMediaHash).ToListAsync(ct).ConfigureAwait(false));
        Add(await dbContext.UserProfileGalleryImages.AsNoTracking()
            .Select(g => g.ImageMediaHash).ToListAsync(ct).ConfigureAwait(false));
        Add(await dbContext.Set<Models.SyncshellWelcomePage>().AsNoTracking()
            .Select(w => w.WelcomeMediaHash).ToListAsync(ct).ConfigureAwait(false));
        Add(await dbContext.Set<Models.SyncshellWelcomePage>().AsNoTracking()
            .Select(w => w.AvatarMediaHash).ToListAsync(ct).ConfigureAwait(false));
        Add(await dbContext.Set<Models.SyncshellCommunityEvent>().AsNoTracking()
            .Select(e => e.ImageMediaHash).ToListAsync(ct).ConfigureAwait(false));
        Add(await dbContext.Set<Models.SyncshellCommunityEvent>().AsNoTracking()
            .Select(e => e.PreviewMediaHash).ToListAsync(ct).ConfigureAwait(false));
        Add(await dbContext.Set<Models.SyncshellCommunityGalleryImage>().AsNoTracking()
            .Select(g => g.ImageMediaHash).ToListAsync(ct).ConfigureAwait(false));

        return counts;
    }
}
