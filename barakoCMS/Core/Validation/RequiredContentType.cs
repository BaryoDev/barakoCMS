using barakoCMS.Modules;
using Microsoft.Extensions.Configuration;

namespace barakoCMS.Core.Validation;

/// <summary>
/// The opt-in rule that a new entry needs a defined content type. Off by default, so a type with no
/// definition keeps accepting entries as it always has.
/// </summary>
/// <remarks>
/// Read on use rather than at start, like <c>Content:Concurrency:Require</c>. Creating only: an
/// entry that already exists is never refused for the type it was stored under.
/// </remarks>
public static class RequiredContentType
{
    public const string Key = "Content:RequireContentType";

    public static bool IsOn(IConfiguration? configuration) => configuration?.GetValue(Key, false) ?? false;

    /// <summary>The longest name a message repeats back. A longer one is cut.</summary>
    public const int MaxShown = 64;

    public static string Refusal(string contentType) =>
        $"Content type '{Shown(contentType)}' has no definition, and this deployment only accepts entries of a defined type. "
      + "Define the type first.";

    public static string Ambiguous(string contentType) =>
        $"Content type '{Shown(contentType)}' matches more than one stored type that differ only by case. "
      + "Name it exactly as stored.";

    // The name is the caller's text and lands in a response or a workflow run's error. Control
    // characters, line and paragraph separators, and format characters such as bidi overrides and
    // zero-width marks (judged by code point) can make the message read other than it is, so they
    // are dropped, and so is any ill formed unit. The length is capped.
    private static string Shown(string? name)
    {
        var clean = PlainText.Strip(name ?? string.Empty);
        return clean.Length <= MaxShown ? clean : PlainText.Cut(clean, MaxShown) + "...";
    }
}
