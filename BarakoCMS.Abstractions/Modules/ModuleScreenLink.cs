namespace barakoCMS.Modules;

/// <summary>
/// A control on each row of a <c>list</c> or <c>table</c> screen that opens another screen of the
/// same module and passes values from the row.
/// </summary>
/// <param name="Name">Lowercase letters, digits and hyphens, 1 to 40 characters. Unique in the screen.</param>
/// <param name="Label">The text of the control, 1 to 60 characters after trimming, plain text.</param>
/// <param name="Screen">
/// The slug of another screen of the same module. It must be a kept screen of the module and not this
/// screen, whatever the declaration order. A link that breaks this is dropped with a warning and the
/// screen stays, since the cause may be a target that was dropped for its own reason.
/// </param>
/// <remarks>
/// When the target is a <c>form</c>, each value's <see cref="ModuleScreenLinkValue.Target"/> is one of
/// that form's fields and the form opens with the field filled from the row. No values means a blank
/// form, a "new" link. When the target is any other kind, each target is one of its
/// <see cref="ModuleScreen.Parameters"/> and the value is sent as that parameter.
///
/// Prefill is memory, not URL. A console must not put prefill values in a URL it logs or shares: a
/// row can hold an email address. Core cannot enforce this and <c>MODULES.md</c> says so.
///
/// A link whose target screen the caller can not see is left out of the answer to that caller, so the
/// target's slug appears nowhere in what they read. No link value goes into a <c>{placeholder}</c> of
/// a route.
/// </remarks>
public sealed record ModuleScreenLink(string Name, string Label, string Screen)
{
    /// <summary>The values passed from the row to the target, at most 50, a target used once each.</summary>
    public IReadOnlyList<ModuleScreenLinkValue> Values { get; init; } = [];
}

/// <summary>One value a link carries from a row to the screen it opens.</summary>
/// <param name="Target">
/// Where it goes on the other screen: a field name of a <c>form</c>, or a parameter name of any other
/// kind. A letter, then letters, digits and underscores, at most 60 characters.
/// </param>
/// <param name="Field">The exact name of one of the declaring screen's fields, read from the row.</param>
public sealed record ModuleScreenLinkValue(string Target, string Field);
