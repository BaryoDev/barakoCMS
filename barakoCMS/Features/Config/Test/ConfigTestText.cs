using barakoCMS.Core;

namespace barakoCMS.Features.Config.Test;

/// <summary>
/// The one place text a case produced or asked for is made fit to return: credentials and tokens masked, long text
/// cut. Email addresses and long ids (the opaque runs <see cref="CredentialRedaction.Redact"/> also masks) are left,
/// since the scratch tenant holds no entry of the real tenant, so they came from the caller's own document, and a
/// <c>bodyContains</c> or a created entry's field is matched against this text.
/// </summary>
internal static class ConfigTestText
{
    /// <summary>The most characters of one returned text.</summary>
    public const int MaxLength = 2000;

    /// <summary>What is dropped from the end of masked text that was cut before it was read. A credential a rule needs the whole of (a token of several parts, a user and password before an <c>@</c>) can be half there at the cut.</summary>
    internal const int Edge = 4096;

    /// <summary>
    /// How much of a text is read for credentials: all of it up to 16 times what is returned, and no less than twice
    /// <see cref="Edge"/>. Longer text is cut to this first, so a kind that returns megabytes costs one cut and not a pass over all of it.
    /// </summary>
    internal static int HeadLimit(int max) => Math.Max(max * 16, Edge * 2);

    /// <summary>
    /// The first <paramref name="limit"/> characters of <paramref name="text"/>, or less: when the cut falls inside an unbroken run
    /// of characters, the run is left out, since a token or a URL that goes on past the cut is not one a rule can see the end of.
    /// </summary>
    private static string WholeWords(string text, int limit)
    {
        if (char.IsWhiteSpace(text[limit - 1]) || char.IsWhiteSpace(text[limit]))
        {
            return text[..limit];
        }

        var start = limit - 1;
        while (start >= 0 && !char.IsWhiteSpace(text[start]))
        {
            start--;
        }

        return start < 0 ? string.Empty : text[..start];
    }

    public static string? Clean(string? text, int max = MaxLength)
    {
        if (text is null)
        {
            return null;
        }

        var limit = HeadLimit(max);
        if (text.Length <= limit)
        {
            var whole = CredentialRedaction.RedactCredentials(text) ?? string.Empty;
            return whole.Length <= max ? whole : whole[..max] + "...";
        }

        // The text is masked as far as it is read, and what is near where it was cut is dropped: what a rule needed more of to
        // see is there unmasked. A quote that is not closed by then is masked to the end by the rule itself.
        var masked = CredentialRedaction.RedactCredentials(WholeWords(text, limit)) ?? string.Empty;
        masked = masked.Length > Edge ? masked[..^Edge] : string.Empty;
        return (masked.Length <= max ? masked : masked[..max]) + "...";
    }
}
