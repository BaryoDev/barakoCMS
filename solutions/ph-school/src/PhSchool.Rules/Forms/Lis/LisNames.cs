using PhSchool.Rules.Model;

namespace PhSchool.Rules.Forms.Lis;

/// <summary>Reads a name the way a tired eye does, to find one learner under two spellings.</summary>
internal static class LisNames
{
    private const string Accented = "ÀÁÂÃÄÈÉÊẼËÌÍÎĨÏÒÓÔÕÖÙÚÛŨÜÑÇ";
    private const string Bare = "AAAAAEEEEEIIIIIOOOOOUUUUUNC";

    private static readonly string[] Extensions = ["JR", "SR", "II", "III", "IV"];
    private static readonly string[] Placeholders = ["NONE", "NA", "NIL", "WALA", "UNKNOWN", "NOTAPPLICABLE"];

    /// <summary>
    /// Only the letters A to Z of the name, without extension, and with MA. read as MARIA. The rest is dropped by hand
    /// and not with Normalize, which does nothing on the trial page. Empty for a name that cannot be read.
    /// </summary>
    public static string Loose(string? name) =>
        string.Concat(Words(name).Where(word => !Extensions.Contains(word)).Select(word => word == "MA" ? "MARIA" : word));

    public static bool HasExtension(string? name) => Words(name).Any(Extensions.Contains);

    /// <summary>A word that stands for "no name", such as NONE or N/A.</summary>
    public static bool IsPlaceholder(string? name) => Placeholders.Contains(string.Concat(Words(name)));

    private static string[] Words(string? name)
    {
        char[] letters = [.. (PersonNames.Clean(name).Value ?? string.Empty).ToUpperInvariant().Select(Letter)];
        return [.. new string(letters).Split(' ', StringSplitOptions.RemoveEmptyEntries).Select(word => word.Replace("'", string.Empty, StringComparison.Ordinal))];
    }

    private static char Letter(char c)
    {
        int accented = Accented.IndexOf(c, StringComparison.Ordinal);
        char bare = accented < 0 ? c : Bare[accented];
        return char.IsLetter(bare) ? bare : bare is '\'' or '\u2019' ? '\'' : ' ';
    }
}
