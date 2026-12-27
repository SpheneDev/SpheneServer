#nullable enable
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace SpheneServer.Utils;

/// <summary>Markdown to plain text for server excerpts (feed/notification snippets) - conservative strip; markup goes, text content survives.</summary>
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
    /// Truncates to a UTF-16 length without splitting a text element - excerpts persist into durable notifications,
    /// so corruption would be permanent.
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

    /// <summary>
    /// Markdown to plain text preserving line breaks - comment bodies store no markup,
    /// so modified clients cannot smuggle formatting past the write path.
    /// </summary>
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
