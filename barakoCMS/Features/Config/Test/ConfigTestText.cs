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

    private const int CutSlack = 512;

    public static string? Clean(string? text, int max = MaxLength)
    {
        if (text is null)
        {
            return null;
        }

        // Text longer than what is returned is cut before it is read for credentials, so a kind that returns megabytes costs
        // one cut and not a pass over all of it. The slack keeps what is left long enough for a secret that starts inside the
        // returned part and runs past it to be seen and masked.
        var head = text.Length > max + CutSlack ? text[..(max + CutSlack)] : text;
        var masked = CredentialRedaction.RedactCredentials(head) ?? string.Empty;
        return masked.Length <= max ? masked : masked[..max] + "...";
    }
}
