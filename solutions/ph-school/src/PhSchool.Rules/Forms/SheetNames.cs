namespace PhSchool.Rules.Forms;

/// <summary>The rules a spreadsheet program has for the name of a sheet.</summary>
internal static class SheetNames
{
    private const int MaxLength = 31;

    public static string? Problem(string name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return "A sheet needs a name.";
        }

        if (name.Length > MaxLength)
        {
            return $"Sheet name '{name}' is longer than {MaxLength} characters.";
        }

        if (name.AsSpan().IndexOfAny("[]:*?/\\") >= 0 || name[0] == '\'' || name[^1] == '\'' || name.Any(char.IsControl))
        {
            return $"Sheet name '{name}' has a character a spreadsheet does not allow.";
        }

        return null;
    }
}
