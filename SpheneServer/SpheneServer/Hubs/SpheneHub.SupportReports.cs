#nullable enable

using Sphene.API.Dto.Support;
using SpheneServer.Utils;
using SpheneShared.Models;
using Microsoft.AspNetCore.Authorization;
using Microsoft.EntityFrameworkCore;
using System.Security.Cryptography;

namespace SpheneServer.Hubs;

public partial class SpheneHub
{
    private const int SupportReportFormatVersion = 1;
    private const int SupportReportMaxNoteLength = 1000;

    private bool SupportReportsEnabled
        => _supportReportsEnabled;

    private int SupportReportMaxCompressedBytes
        => Math.Clamp(_supportReportMaxCompressedBytes, 16 * 1024, 4 * 1024 * 1024);

    private int SupportReportMaxUncompressedBytes
        => Math.Clamp(_supportReportMaxUncompressedBytes, 64 * 1024, 12 * 1024 * 1024);

    private int SupportReportMaxPerUserPerDay
        => Math.Clamp(_supportReportMaxPerUserPerDay, 1, 20);

    /// <summary>Stores one bounded, already privacy-redacted support package.
    /// The server treats the payload as opaque and only verifies transport
    /// integrity metadata; decompression happens exclusively in staff clients.</summary>
    [Authorize(Policy = "Identified")]
    public async Task<SupportReportSubmitResultDto> UserSubmitSupportReport(SupportReportSubmitDto dto)
    {
        _logger.LogCallInfo(SpheneHubLogger.Args(dto?.ClientVersion, dto?.CompressedPayload?.Length ?? 0));
        if (!SupportReportsEnabled) return new(false, "support-reports-disabled", null, null);
        if (dto == null) return new(false, "empty-report", null, null);
        if (dto.FormatVersion != SupportReportFormatVersion) return new(false, "unsupported-format", null, null);
        if (!string.Equals(dto.Compression, "gzip", StringComparison.Ordinal)) return new(false, "unsupported-compression", null, null);
        if (dto.CompressedPayload == null || dto.CompressedPayload.Length == 0) return new(false, "empty-payload", null, null);
        if (dto.CompressedPayload.Length > SupportReportMaxCompressedBytes) return new(false, "compressed-payload-too-large", null, null);
        if (dto.UncompressedSizeBytes <= 0 || dto.UncompressedSizeBytes > SupportReportMaxUncompressedBytes) return new(false, "invalid-uncompressed-size", null, null);
        if (string.IsNullOrWhiteSpace(dto.ClientVersion) || dto.ClientVersion.Length > 32) return new(false, "invalid-client-version", null, null);
        if (Math.Abs((DateTime.UtcNow - dto.ClientGeneratedAtUtc).TotalHours) > 26) return new(false, "invalid-client-timestamp", null, null);
        var hash = Convert.ToHexString(SHA256.HashData(dto.CompressedPayload));
        if (!string.Equals(hash, dto.PayloadHashSha256, StringComparison.OrdinalIgnoreCase)) return new(false, "payload-hash-mismatch", null, null);

        var note = string.IsNullOrWhiteSpace(dto.UserNote) ? null : dto.UserNote.Trim();
        if (note?.Length > SupportReportMaxNoteLength) note = note[..SupportReportMaxNoteLength];

        var since = DateTime.UtcNow.AddDays(-1);
        var recentCount = await DbContext.SupportReports.AsNoTracking()
            .CountAsync(r => r.ReporterUID == UserUID && r.CreatedAtUtc >= since).ConfigureAwait(false);
        if (recentCount >= SupportReportMaxPerUserPerDay) return new(false, "rate-limit", null, null);

        var report = new SupportReport
        {
            ReferenceCode = NewSupportReportReferenceCode(),
            ReporterUID = UserUID,
            CreatedAtUtc = DateTime.UtcNow,
            ClientGeneratedAtUtc = dto.ClientGeneratedAtUtc,
            ClientVersion = dto.ClientVersion.Trim(),
            FormatVersion = dto.FormatVersion,
            Compression = "gzip",
            CompressedPayload = dto.CompressedPayload,
            CompressedSizeBytes = dto.CompressedPayload.Length,
            UncompressedSizeBytes = dto.UncompressedSizeBytes,
            PayloadHashSha256 = hash,
            UserNote = note,
        };
        DbContext.SupportReports.Add(report);
        await DbContext.SaveChangesAsync().ConfigureAwait(false);
        var summary = ToSummary(report);
        await NotifyAdminsSupportReportCreated(summary).ConfigureAwait(false);
        return new(true, null, report.Id, report.ReferenceCode);
    }

    [Authorize(Policy = "Identified")]
    public async Task<List<SupportReportSummaryDto>> AdminGetSupportReports(int skip = 0, int take = 25, bool includeReviewed = true)
    {
        _logger.LogCallInfo(SpheneHubLogger.Args(skip, take));
        if (!await IsAdminUser().ConfigureAwait(false)) return [];
        skip = Math.Clamp(skip, 0, 100000);
        take = Math.Clamp(take, 1, 100);
        var query = DbContext.SupportReports.AsNoTracking().AsQueryable();
        if (!includeReviewed) query = query.Where(r => r.Status == SupportReportStatus.New);
        var rows = await query.OrderBy(r => r.Status).ThenByDescending(r => r.CreatedAtUtc)
            .Skip(skip).Take(take)
            .Select(r => new
            {
                r.Id,
                r.ReferenceCode,
                r.CreatedAtUtc,
                r.ClientVersion,
                r.Status,
                r.CompressedSizeBytes,
                r.UncompressedSizeBytes,
                r.FormatVersion,
                r.UserNote,
            })
            .ToListAsync().ConfigureAwait(false);
        return rows.Select(r => new SupportReportSummaryDto(
            r.Id, r.ReferenceCode, r.CreatedAtUtc, r.ClientVersion, r.Status,
            r.CompressedSizeBytes, r.UncompressedSizeBytes, r.FormatVersion,
            !string.IsNullOrWhiteSpace(r.UserNote),
            string.IsNullOrWhiteSpace(r.UserNote) ? null : r.UserNote.Length <= 160 ? r.UserNote : r.UserNote[..160]))
            .ToList();
    }

    [Authorize(Policy = "Identified")]
    public async Task<SupportReportDetailDto?> AdminGetSupportReport(long id)
    {
        _logger.LogCallInfo(SpheneHubLogger.Args(id));
        if (!await IsAdminUser().ConfigureAwait(false)) return null;
        var r = await DbContext.SupportReports.AsNoTracking().SingleOrDefaultAsync(x => x.Id == id).ConfigureAwait(false);
        if (r == null) return null;
        return new(r.Id, r.ReferenceCode, r.CreatedAtUtc, r.ClientVersion, r.Status,
            r.CompressedSizeBytes, r.UncompressedSizeBytes, r.FormatVersion, r.UserNote,
            r.Compression, r.PayloadHashSha256, r.CompressedPayload);
    }

    [Authorize(Policy = "Identified")]
    public async Task<bool> AdminSetSupportReportStatus(long id, SupportReportStatus status)
    {
        _logger.LogCallInfo(SpheneHubLogger.Args(id, status));
        if (!await IsAdminUser().ConfigureAwait(false)) return false;
        if (!Enum.IsDefined(status)) return false;
        var report = await DbContext.SupportReports.SingleOrDefaultAsync(x => x.Id == id).ConfigureAwait(false);
        if (report == null) return false;
        report.Status = status;
        report.ReviewedByUID = status == SupportReportStatus.New ? null : UserUID;
        report.ReviewedAtUtc = status == SupportReportStatus.New ? null : DateTime.UtcNow;
        await DbContext.SaveChangesAsync().ConfigureAwait(false);
        return true;
    }

    /// <summary>Hard-deletes one report package. This is intentionally admin-only
    /// because the compressed payload can contain operationally sensitive client
    /// diagnostics even after client-side pseudonymization.</summary>
    [Authorize(Policy = "Identified")]
    public async Task<bool> AdminDeleteSupportReport(long id)
    {
        _logger.LogCallInfo(SpheneHubLogger.Args(id));
        if (!await IsAdminUser().ConfigureAwait(false)) return false;
        var report = await DbContext.SupportReports.SingleOrDefaultAsync(x => x.Id == id).ConfigureAwait(false);
        if (report == null) return false;
        var deleted = new SupportReportDeletedDto(report.Id, report.ReferenceCode);
        DbContext.SupportReports.Remove(report);
        await DbContext.SaveChangesAsync().ConfigureAwait(false);
        await NotifyAdminsSupportReportDeleted(deleted).ConfigureAwait(false);
        return true;
    }

    private async Task<bool> IsAdminUser()
    {
        return await DbContext.Users.AsNoTracking()
            .AnyAsync(u => u.UID == UserUID && u.IsAdmin).ConfigureAwait(false);
    }

    private async Task NotifyAdminsSupportReportCreated(SupportReportSummaryDto summary)
    {
        var adminUids = await DbContext.Users.AsNoTracking().Where(u => u.IsAdmin)
            .Select(u => u.UID).ToListAsync().ConfigureAwait(false);
        if (adminUids.Count != 0)
        {
            await Clients.Users(adminUids).Client_AdminSupportReportCreated(summary).ConfigureAwait(false);
        }
    }

    private async Task NotifyAdminsSupportReportDeleted(SupportReportDeletedDto deleted)
    {
        var adminUids = await DbContext.Users.AsNoTracking().Where(u => u.IsAdmin)
            .Select(u => u.UID).ToListAsync().ConfigureAwait(false);
        if (adminUids.Count != 0)
        {
            await Clients.Users(adminUids).Client_AdminSupportReportDeleted(deleted).ConfigureAwait(false);
        }
    }

    private static SupportReportSummaryDto ToSummary(SupportReport r) => new(
        r.Id, r.ReferenceCode, r.CreatedAtUtc, r.ClientVersion, r.Status,
        r.CompressedSizeBytes, r.UncompressedSizeBytes, r.FormatVersion,
        !string.IsNullOrWhiteSpace(r.UserNote),
        string.IsNullOrWhiteSpace(r.UserNote) ? null : r.UserNote.Length <= 160 ? r.UserNote : r.UserNote[..160]);

    private static string NewSupportReportReferenceCode()
        => "SR-" + DateTime.UtcNow.ToString("yyyyMMdd", System.Globalization.CultureInfo.InvariantCulture) + "-" + Convert.ToHexString(RandomNumberGenerator.GetBytes(3));
}
