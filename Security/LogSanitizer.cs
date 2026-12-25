using System.Globalization;
using System.Text;

namespace Jellyfin.Plugin.YtdlMaterial.Security;

/// <summary>
/// Renders untrusted values safe to write into a log line.
/// </summary>
/// <remarks>
/// Values that reach the log from a request or from ytdl-material pass through here, so a
/// value cannot start a forged second entry or reorder the one carrying it (CWE-117).
/// </remarks>
public static class LogSanitizer
{
    private const int MaxLoggedLength = 256;

    /// <summary>
    /// Returns a value that cannot alter the structure of the log line carrying it.
    /// </summary>
    /// <param name="value">The untrusted value.</param>
    /// <returns>The value with control and format characters replaced and its length bounded.</returns>
    public static string ForLog(string? value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return "(empty)";
        }

        var bounded = value.Length <= MaxLoggedLength ? value : value[..MaxLoggedLength] + "...";

        // Judged a code point at a time, not a UTF-16 unit at a time: a format character outside the
        // BMP, such as the tag characters that can hide text inside a line, is a surrogate pair, and
        // a pattern over units lets it through. A lone surrogate comes out as U+FFFD.
        var sanitized = new StringBuilder(bounded.Length);
        Span<char> units = stackalloc char[2];
        foreach (var rune in bounded.EnumerateRunes())
        {
            if (IsUnsafeForLog(rune))
            {
                sanitized.Append('?');
            }
            else
            {
                sanitized.Append(units[..rune.EncodeToUtf16(units)]);
            }
        }

        return sanitized.ToString();
    }

    // Control covers line breaks, Format bidi overrides and tag characters, and the last two the
    // separators many viewers break on.
    private static bool IsUnsafeForLog(Rune rune)
        => Rune.GetUnicodeCategory(rune) is UnicodeCategory.Control
            or UnicodeCategory.Format
            or UnicodeCategory.LineSeparator
            or UnicodeCategory.ParagraphSeparator;
}
