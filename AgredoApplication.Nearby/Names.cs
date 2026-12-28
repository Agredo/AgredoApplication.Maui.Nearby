using System.Text;

namespace AgredoApplication.Nearby;

internal static class Names
{
    // One entry of a TXT record holds 255 bytes, and a list on a phone much less.
    private const int MaximumBytes = 60;

    /// <summary>Makes a name from another device safe to show: one line, no control characters, not too long.</summary>
    public static string Clean(string? name)
    {
        var result = new StringBuilder();
        var bytes = 0;
        foreach (var rune in (name ?? string.Empty).EnumerateRunes())
        {
            var category = Rune.GetUnicodeCategory(rune);
            if (category is System.Globalization.UnicodeCategory.Control
                or System.Globalization.UnicodeCategory.Format
                or System.Globalization.UnicodeCategory.LineSeparator
                or System.Globalization.UnicodeCategory.ParagraphSeparator)
            {
                continue;
            }

            bytes += rune.Utf8SequenceLength;
            if (bytes > MaximumBytes)
            {
                break;
            }

            result.Append(rune);
        }

        var clean = result.ToString().Trim();
        return clean.Length == 0 ? "?" : clean;
    }
}
