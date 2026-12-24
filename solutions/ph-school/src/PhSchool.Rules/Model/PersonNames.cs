using System.Globalization;
using System.Text;

namespace PhSchool.Rules.Model;

/// <summary>Something wrong with a typed name. The message never holds the name.</summary>
public sealed record NameProblem(string Code, bool Blocks, string Message);

/// <summary>The name to store, or null when it is blank or something blocks it. Whether a blank is allowed is the caller's rule.</summary>
public sealed record CleanName(string? Value, IReadOnlyList<NameProblem> Problems);

/// <summary>The one place that says how a person's name is cleaned, shown and shortened.</summary>
public static class PersonNames
{
    public const string HiddenCharacter = "name.hidden-character";
    public const string AngleBracket = "name.angle-bracket";
    public const string Digit = "name.digit";

    private const string Marks = "\u0300\u0301\u0302\u0303\u0308\u0327";

    // One row for each letter, one column for each mark above. A dot means there is no such letter.
    private const string Letters = "AEIOUNCaeiounc";

    private static readonly string[] Composed =
    [
        "ÀÁÂÃÄ.", "ÈÉÊẼËȨ", "ÌÍÎĨÏ.", "ÒÓÔÕÖ.", "ÙÚÛŨÜ.", "ǸŃ.Ñ.Ņ", ".ĆĈ..Ç",
        "àáâãä.", "èéêẽëȩ", "ìíîĩï.", "òóôõö.", "ùúûũü.", "ǹń.ñ.ņ", ".ćĉ..ç",
    ];

    /// <summary>Trims the name, joins letters with their marks and refuses what cannot be part of a name.</summary>
    public static CleanName Clean(string? typed)
    {
        string name = typed?.Trim() ?? string.Empty;
        var problems = new List<NameProblem>();
        if (name.EnumerateRunes().Any(IsHidden))
        {
            problems.Add(new NameProblem(HiddenCharacter, true, "The name has a character that cannot be seen. Type it again instead of pasting it."));
        }

        if (name.AsSpan().IndexOfAny('<', '>') >= 0)
        {
            problems.Add(new NameProblem(AngleBracket, true, "A name cannot have < or >."));
        }

        if (name.Any(char.IsDigit))
        {
            problems.Add(new NameProblem(Digit, false, "The name has a digit in it. Check that it is right."));
        }

        bool usable = name.Length > 0 && !problems.Exists(problem => problem.Blocks);
        return new CleanName(usable ? Normalise(name) : null, problems);
    }

    /// <summary>Last name, first name, extension and middle initial, such as "Bakya, Andoy Jr. T."</summary>
    public static string Display(Learner learner)
    {
        string?[] given = [learner.FirstName, learner.NameExtension, MiddleInitial(learner.MiddleName) is string initial ? $"{initial}." : null];
        return $"{Normalise(learner.LastName)}, {string.Join(' ', given.Where(part => !string.IsNullOrWhiteSpace(part)).Select(part => Normalise(part!)))}";
    }

    /// <summary>The first letter of the middle name as a capital, without a full stop. Null when it has no letter.</summary>
    public static string? MiddleInitial(string? middleName)
    {
        foreach (Rune rune in Normalise(middleName ?? string.Empty).EnumerateRunes())
        {
            if (Rune.IsLetter(rune))
            {
                return Rune.ToUpperInvariant(rune).ToString();
            }
        }

        return null;
    }

    private static string Normalise(string name)
    {
        string spaced = string.Join(' ', name.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));

        // Half of a surrogate pair cannot be normalised. Clean refuses it, but a stored name may have one.
        return Compose(spaced.EnumerateRunes().Contains(Rune.ReplacementChar) ? spaced : spaced.Normalize(NormalizationForm.FormC));
    }

    /// <summary>
    /// The trial page runs without culture data, and there Normalize returns its input unchanged. This joins
    /// the marks that Filipino and Spanish names use, so a name is stored the same way everywhere.
    /// </summary>
    private static string Compose(string name)
    {
        var text = new StringBuilder(name.Length);
        foreach (char c in name)
        {
            int mark = Marks.IndexOf(c, StringComparison.Ordinal);
            int letter = mark >= 0 && text.Length > 0 ? Letters.IndexOf(text[^1], StringComparison.Ordinal) : -1;
            if (letter >= 0 && Composed[letter][mark] != '.')
            {
                text[^1] = Composed[letter][mark];
            }
            else
            {
                text.Append(c);
            }
        }

        return text.ToString();
    }

    private static bool IsHidden(Rune rune) => rune == Rune.ReplacementChar || Rune.GetUnicodeCategory(rune) is
        UnicodeCategory.Control or UnicodeCategory.Format or UnicodeCategory.LineSeparator
        or UnicodeCategory.ParagraphSeparator or UnicodeCategory.PrivateUse;
}
