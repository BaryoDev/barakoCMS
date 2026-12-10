using System.Globalization;
using System.Text;

namespace barakoCMS.Modules;

/// <summary>
/// The one rule for text a console draws as its own words: a screen title, a label, a unit, an
/// option value, a card title. Module screens and stored screens both ask it, so the two cannot
/// drift apart.
/// </summary>
/// <remarks>
/// Text is judged by code point, not by UTF-16 unit. A format character outside the basic plane
/// (a tag character, for one) is two surrogate units, and a check on single units sees neither as
/// a format character. Text that is not well formed UTF-16 (a lone surrogate, a reversed pair) is
/// not plain text. Lengths stay counted in UTF-16 units by the callers.
///
/// Internal: it is how the core and this assembly agree on a rule, not part of the module contract.
/// </remarks>
internal static class PlainText
{
    /// <summary>True when the text has a control, format, line separator or paragraph separator code point, or is not well formed UTF-16.</summary>
    public static bool HasUnsafe(string text)
    {
        for (var i = 0; i < text.Length;)
        {
            if (!Rune.TryGetRuneAt(text, i, out var rune) || IsUnsafe(rune))
            {
                return true;
            }

            i += rune.Utf16SequenceLength;
        }

        return false;
    }

    /// <summary>The text with each unsafe code point and each ill formed unit turned to one question mark.</summary>
    public static string Clean(string text)
    {
        if (!HasUnsafe(text))
        {
            return text;
        }

        var clean = new StringBuilder(text.Length);
        for (var i = 0; i < text.Length;)
        {
            if (!Rune.TryGetRuneAt(text, i, out var rune))
            {
                clean.Append('?');
                i++;
            }
            else if (IsUnsafe(rune))
            {
                clean.Append('?');
                i += rune.Utf16SequenceLength;
            }
            else
            {
                clean.Append(text, i, rune.Utf16SequenceLength);
                i += rune.Utf16SequenceLength;
            }
        }

        return clean.ToString();
    }

    /// <summary>The first <paramref name="max"/> UTF-16 units, or one fewer when that would cut a surrogate pair in half.</summary>
    public static string Cut(string text, int max)
    {
        if (text.Length <= max)
        {
            return text;
        }

        var end = max > 0 && char.IsHighSurrogate(text[max - 1]) && char.IsLowSurrogate(text[max]) ? max - 1 : max;
        return text[..end];
    }

    private static bool IsUnsafe(Rune rune) => Rune.GetUnicodeCategory(rune) switch
    {
        UnicodeCategory.Control => true,
        UnicodeCategory.Format => true,
        UnicodeCategory.LineSeparator => true,
        UnicodeCategory.ParagraphSeparator => true,
        _ => false,
    };
}
