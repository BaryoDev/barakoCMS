using barakoCMS.Core;

namespace barakoCMS.Features.Config.Test;

/// <summary>
/// The one place text a case produced or asked for is made fit to return: credentials and tokens masked, long text
/// cut. Email addresses are left, since the scratch tenant holds no entry of the real tenant, so an address in a captured
/// message came from the caller's own document.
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
        var masked = CredentialRedaction.RedactCredentials(text[..limit]) ?? string.Empty;
        masked = masked.Length > Edge ? masked[..^Edge] : string.Empty;
        return (masked.Length <= max ? masked : masked[..max]) + "...";
    }
}
