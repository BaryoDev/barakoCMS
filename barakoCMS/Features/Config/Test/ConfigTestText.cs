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

    public static string? Clean(string? text, int max = MaxLength)
    {
        if (text is null)
        {
            return null;
        }

        var masked = CredentialRedaction.RedactCredentials(text) ?? string.Empty;
        return masked.Length <= max ? masked : masked[..max] + "...";
    }
}
