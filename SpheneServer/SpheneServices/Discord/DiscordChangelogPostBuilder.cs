using Discord;
using SpheneShared.Utils.Configuration;
using System.Security.Cryptography;
using System.Text;

namespace SpheneServices.Discord;

/// <summary>
/// Builds the compact Discord changelog posts that link to the hosted changelog page.
/// </summary>
public static class DiscordChangelogPostBuilder
{
    /// <summary>
    /// Builds a changelog embed and its stable content fingerprint.
    /// </summary>
    public static (Embed Embed, string Fingerprint) Build(string version, bool isPrerelease, string? websiteBaseUrl)
    {
        var displayVersion = NormalizeVersionForDisplay(version);
        var changelogUrl = BuildVersionedChangelogUrl(websiteBaseUrl, displayVersion);
        var header = isPrerelease ? "Sphene Testbuild" : "Sphene Release";
        var description = $"[Read the full changelog]({changelogUrl})";

        var embedBuilder = new EmbedBuilder()
            .WithTitle($"{header} {displayVersion}")
            .WithUrl(changelogUrl)
            .WithDescription(description)
            .WithColor(isPrerelease ? Color.Orange : Color.Green)
            .WithTimestamp(DateTimeOffset.UtcNow);

        var fingerprint = ComputeFingerprint(header, displayVersion, description);
        embedBuilder.WithFooter($"{BuildFooterPrefix(displayVersion, isPrerelease)} rev {fingerprint}");
        return (embedBuilder.Build(), fingerprint);
    }

    /// <summary>
    /// Builds the versioned public changelog URL without dropping trailing zero version components.
    /// </summary>
    public static string BuildVersionedChangelogUrl(string? websiteBaseUrl, string version)
    {
        var candidate = string.IsNullOrWhiteSpace(websiteBaseUrl)
            ? ServicesConfiguration.DefaultDiscordChangelogWebsiteUrl
            : websiteBaseUrl.Trim();

        if (!Uri.TryCreate(candidate, UriKind.Absolute, out var uri)
            || (!string.Equals(uri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase)
                && !string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
            || !string.IsNullOrEmpty(uri.Fragment))
        {
            candidate = ServicesConfiguration.DefaultDiscordChangelogWebsiteUrl;
        }

        var trimmedBase = candidate.TrimEnd('/');
        var separator = trimmedBase.IndexOf('?', StringComparison.Ordinal) >= 0 ? '&' : '?';
        return $"{trimmedBase}{separator}v={Uri.EscapeDataString(version)}";
    }

    /// <summary>
    /// Normalizes a plugin version for display while preserving significant trailing zero components.
    /// </summary>
    public static string NormalizeVersionForDisplay(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return string.Empty;
        }

        var core = raw.Trim();
        var dashIndex = core.IndexOf('-', StringComparison.Ordinal);
        if (dashIndex >= 0)
        {
            core = core[..dashIndex].Trim();
        }

        if (core.StartsWith("v", StringComparison.OrdinalIgnoreCase))
        {
            core = core[1..].Trim();
        }

        if (!Version.TryParse(core, out var parsed))
        {
            return raw.Trim();
        }

        if (parsed.Revision >= 0)
        {
            return $"{parsed.Major}.{parsed.Minor}.{parsed.Build}.{parsed.Revision}";
        }

        if (parsed.Build >= 0)
        {
            return $"{parsed.Major}.{parsed.Minor}.{parsed.Build}";
        }

        return $"{parsed.Major}.{parsed.Minor}";
    }

    private static string BuildFooterPrefix(string version, bool isPrerelease)
    {
        return $"changelog {(isPrerelease ? "testbuild" : "release")} {version}";
    }

    private static string ComputeFingerprint(string header, string version, string description)
    {
        var input = $"{header}|{version}|{description}";
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(input));
        return Convert.ToHexString(hash)[..8].ToLowerInvariant();
    }
}
