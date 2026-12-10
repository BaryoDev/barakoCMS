namespace barakoCMS.Modules;

/// <summary>
/// One tile of a <c>stats</c> screen: a number from the screen's route, with an optional label, unit
/// and a previous value to compare with.
/// </summary>
/// <param name="Field">
/// The name of one of the screen's fields, of a numeric type (<c>int</c>, <c>decimal</c> or
/// <c>money</c>), with no options. The route's JSON object has a number under this name.
/// </param>
/// <param name="Label">A heading, 1 to 60 characters after trimming, plain text, or null to use the field's label.</param>
/// <param name="Unit">A unit shown with the value, such as <c>PHP</c> or <c>%</c>, 1 to 60 characters after trimming, or null for none.</param>
/// <param name="PreviousField">
/// The name of another of the screen's numeric fields, with no options, that holds the value to compare
/// with, or null for no comparison. It is not <paramref name="Field"/>, and no field name is used twice across all the
/// <paramref name="Field"/> and <paramref name="PreviousField"/> entries of a screen.
/// </param>
/// <param name="GoodWhen">One of <see cref="ModuleScreenGoodWhen"/>: which direction of the change is good news. Null for neither.</param>
/// <remarks>
/// A screen takes 1 to 8 tiles. The module's route computes every number. The console shows the
/// change from <paramref name="PreviousField"/> as plain display arithmetic and never sums, groups or
/// averages. A screen that breaks a rule is dropped with a warning.
/// </remarks>
public sealed record ModuleScreenStat(
    string Field, string? Label = null, string? Unit = null, string? PreviousField = null, string? GoodWhen = null);

/// <summary>
/// Which direction of change a stat tile treats as good news. A closed set: a value outside it drops
/// the screen.
/// </summary>
public static class ModuleScreenGoodWhen
{
    public const string Up = "up";
    public const string Down = "down";

    /// <summary>Every value, in the order above.</summary>
    public static IReadOnlyList<string> All { get; } = [Up, Down];
}
