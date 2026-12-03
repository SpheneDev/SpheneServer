#nullable enable
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace SpheneServer.Utils;

/// <summary>
/// Markdown → plain text for server-generated excerpts (feed snippets,
/// notification snippets). The client renders bodies through Markdig; server
/// snippets only ever appear as single-line previews, so a conservative
/// strip is enough - emphasis markers, heading/list prefixes, Sphene inline
/// tags, links and images are removed while their text content survives.
/// </summary>
public static partial class MarkdownText
{
    [GeneratedRegex(@"!\[[^\]]*\]\([^)]*\)")]
    private static partial Regex ImageLink();

    [GeneratedRegex(@"\[([^\]]*)\]\([^)]*\)")]
    private static partial Regex Link();

    [GeneratedRegex(@"</?(?:color(?:=[\w#]+)?|size(?:=\d{1,2})?|u)>")]
    private static partial Regex SpheneTag();

    [GeneratedRegex(@"\|\|([^|]*)\|\|")]
    private static partial Regex Spoiler();

    [GeneratedRegex(@"`{1,3}([^`]*)`{1,3}")]
    private static partial Regex CodeSpan();

    [GeneratedRegex(@"^#{1,6}\s+", RegexOptions.Multiline)]
    private static partial Regex HeadingPrefix();

    [GeneratedRegex(@"^\s*(?:[-*+]|\d+[.)])\s+", RegexOptions.Multiline)]
    private static partial Regex ListPrefix();

    [GeneratedRegex(@"\*\*([^*]+)\*\*|__([^_]+)__")]
    private static partial Regex Strong();

    [GeneratedRegex(@"\*([^*\n]+)\*|_([^_\n]+)_")]
    private static partial Regex Emphasis();

    [GeneratedRegex(@"~~([^~]+)~~")]
    private static partial Regex Strikethrough();

    [GeneratedRegex(@"^\s*(?:>{1,3}|-{3,}|\*{3,}|_{3,})\s*$", RegexOptions.Multiline)]
    private static partial Regex BlockDivider();

    /// <summary>Flattens markdown to a single-line plain-text excerpt.</summary>
    public static string Strip(string? markdown)
    {
        return Whitespace().Replace(StripInline(markdown), " ").Trim();
    }

    /// <summary>
    /// Truncates plain text to a UTF-16 length without splitting a Unicode
    /// text element. Server excerpts persist into durable notifications, so
    /// cutting through a surrogate pair or emoji sequence here would make the
    /// corruption permanent for every client rendering the row.
    /// </summary>
    public static string TruncateGraphemeSafe(string? text, int maxUtf16Length)
    {
        if (string.IsNullOrEmpty(text) || maxUtf16Length <= 0)
        {
            return string.Empty;
        }
        if (text.Length <= maxUtf16Length)
        {
            return text;
        }

        var end = 0;
        var span = text.AsSpan();
        while (end < text.Length && end < maxUtf16Length)
        {
            var elementLength = StringInfo.GetNextTextElementLength(span[end..]);
            if (elementLength <= 0 || end + elementLength > maxUtf16Length)
            {
                break;
            }
            end += elementLength;
        }
        return end > 0 ? text[..end] : string.Empty;
    }

    /// <summary>Markdown → plain text preserving line breaks. Comments are
    /// stored through this so the persisted body carries no markup at all -
    /// modified clients cannot smuggle formatting past the write path.</summary>
    public static string StripPreservingLines(string? markdown)
    {
        var text = StripInline(markdown);
        return text.Replace("\r\n", "\n", StringComparison.Ordinal)
            .Replace('\r', '\n').Trim();
    }

    private static string StripInline(string? markdown)
    {
        if (string.IsNullOrWhiteSpace(markdown))
            return string.Empty;
        var text = markdown;
        text = ImageLink().Replace(text, string.Empty);
        text = Link().Replace(text, "$1");
        text = SpheneTag().Replace(text, string.Empty);
        text = Spoiler().Replace(text, "$1");
        text = CodeSpan().Replace(text, "$1");
        text = Strong().Replace(text, "$1$2");
        text = Emphasis().Replace(text, "$1$2");
        text = Strikethrough().Replace(text, "$1");
        text = HeadingPrefix().Replace(text, string.Empty);
        text = ListPrefix().Replace(text, string.Empty);
        text = BlockDivider().Replace(text, string.Empty);
        return text;
    }

    [GeneratedRegex(@"\s+")]
    private static partial Regex Whitespace();
}
