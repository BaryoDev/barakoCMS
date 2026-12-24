using PhSchool.Module.Mapping;

namespace PhSchool.Module.Hooks;

/// <summary>Whether a value is of the kind its field declares.</summary>
/// <remarks>
/// Core takes a number typed as text, and a workflow or a sheet can write nothing else. Stored like that it
/// reads as no number at all, and then the record of a learner cannot be shown.
/// </remarks>
internal static class FieldValues
{
    /// <summary>What the field takes, or null when the value fits. Blank text fits a text field only.</summary>
    public static string? Wants(string type, object? value) => (type, value) switch
    {
        (_, null) => null,
        ("int", long or int) => null,
        ("int", _) => "a whole number, not in quotes",
        // A double has already lost digits.
        ("decimal" or "money", decimal or long or int) => null,
        ("decimal" or "money", _) => "a number, not in quotes",
        ("bool", bool) => null,
        ("bool", _) => "true or false, not in quotes",
        ("date", string day) => day.Length == 0 || EntryReader.TryDate(day, out _) ? null : "a date written yyyy-MM-dd",
        ("date", _) => "a date written yyyy-MM-dd",
        ("uuid" or "reference", string) => null,
        ("uuid" or "reference", _) => "an id in quotes",
        ("string" or "choice", string) => null,
        ("string" or "choice", _) => "text in quotes",
        _ => null,
    };
}
