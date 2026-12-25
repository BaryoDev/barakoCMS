using System.Text;
using PhSchool.Rules.Model;

namespace PhSchool.Rules.Vouchers;

/// <summary>
/// A learner record reduced to what tells two children apart, once per record. It can only ever suggest that
/// two records are one child, never prove it.
/// </summary>
/// <remarks><c>Key</c>: Name and birth date, with day and month in one order so that a swap still matches.</remarks>
internal sealed record PersonKey(string Key, string MiddleName, string Suffix, DateOnly BirthDate)
{
    private const int Decade = 10;
    private const int LongEnoughForATypingError = 4;

    private static readonly Dictionary<string, string> Spellings = new(StringComparer.Ordinal)
    {
        ["MA"] = "MARIA",
        ["STO"] = "SANTO",
        ["STA"] = "SANTA",
        ["JUNIOR"] = "JR",
        ["SENIOR"] = "SR",
        ["2ND"] = "II",
        ["SECOND"] = "II",
        ["3RD"] = "III",
        ["THIRD"] = "III",
        ["4TH"] = "IV",
        ["FOURTH"] = "IV",
        ["5TH"] = "V",
    };

    private static readonly string[] Suffixes = ["JR", "SR", "II", "III", "IV"];

    public static PersonKey Of(Learner learner)
    {
        List<string> last = Words(learner.LastName);
        List<string> first = Words(learner.FirstName);
        string own = string.Concat(Words(learner.NameExtension));
        string suffix = own.Length > 0 ? own : first.Concat(last).LastOrDefault(Suffixes.Contains) ?? string.Empty;
        DateOnly born = learner.BirthDate;
        int low = Math.Min(born.Month, born.Day);
        int high = Math.Max(born.Month, born.Day);
        return new PersonKey(
            $"{Squash(last)}|{Squash(first)}|{born.Year}-{low}-{high}", Squash(Words(learner.MiddleName)), suffix, born)
        {
            LastName = Squash(last),
            FirstNames = [.. first.Where(w => !Suffixes.Contains(w))],
        };
    }

    public string LastName { get; private init; } = string.Empty;

    public string FirstName => string.Concat(FirstNames);

    private IReadOnlyList<string> FirstNames { get; init; } = [];

    /// <summary>
    /// How two children of one sex are almost the same, or null when they are not, or when they are simply the same.
    /// Their birth dates are the same or one step apart. A weak likeness is one that twins or strangers can have too.
    /// </summary>
    public Likeness? AlmostLike(PersonKey other)
    {
        if (LooksLike(other) || !Agree(Suffix, other.Suffix))
        {
            return null;
        }

        string mine = FirstName;
        string theirs = other.FirstName;
        bool sameFirst = mine == theirs;
        if (BirthDate != other.BirthDate)
        {
            return AlmostLikeOnAnotherDay(other, mine, theirs);
        }

        if (!sameFirst && LastName == theirs && other.LastName == mine)
        {
            return Agree(Initial(MiddleName), Initial(other.MiddleName))
                ? new Likeness("The surname of one is the first name of the other, as when the two are typed in each other's box.", IsStrong: true)
                : null;
        }

        bool sameMiddle = MiddleName.Length > 0 && MiddleName == other.MiddleName;
        if (LastName == other.LastName)
        {
            return !Agree(Initial(MiddleName), Initial(other.MiddleName)) ? null
                : IsPartOf(FirstNames, other.FirstNames) || IsPartOf(other.FirstNames, FirstNames)
                    ? new Likeness("One of them has a first name more than the other, and the rest of the name is the same.", IsStrong: true)
                : FirstNames.Order(StringComparer.Ordinal).SequenceEqual(other.FirstNames.Order(StringComparer.Ordinal))
                    ? new Likeness("Their first names are the same in another order, and the rest of the name is the same.", IsStrong: true)
                : IsOneLetterApart(mine, theirs) ? new Likeness("Their first names are one letter apart, and the rest of the name is the same. Twins can have names this close.", IsStrong: false)
                : null;
        }

        if (!sameFirst)
        {
            return null;
        }

        if (Agree(Initial(MiddleName), Initial(other.MiddleName)) && IsOneLetterApart(LastName, other.LastName))
        {
            return new Likeness("Their surnames are one letter apart, and the rest of the name is the same.", IsStrong: true);
        }

        // A child who takes the surname of the father often had the one of the mother, which then becomes the middle name.
        if (sameMiddle || LastName == other.MiddleName || other.LastName == MiddleName)
        {
            return new Likeness("Their first and middle names fit and the surname is another one, as after a change of surname.", IsStrong: true);
        }

        return MiddleName.Length == 0 || other.MiddleName.Length == 0
            ? new Likeness("Their first names are the same and the surname is another one. One record has no middle name to compare.", IsStrong: false)
            : null;
    }

    private Likeness? AlmostLikeOnAnotherDay(PersonKey other, string mine, string theirs)
    {
        (DateOnly first, DateOnly later) = BirthDate < other.BirthDate ? (BirthDate, other.BirthDate) : (other.BirthDate, BirthDate);
        if (!OneStepLater(first).Contains(later) || !Agree(Initial(MiddleName), Initial(other.MiddleName)))
        {
            return null;
        }

        bool isTenYears = later == first.AddYears(Decade);
        string apart = isTenYears ? "ten years" : later == first.AddDays(1) ? "one day" : first.Year == later.Year ? "one month" : "one year";
        if (LastName == other.LastName && mine == theirs)
        {
            return new Likeness($"Their names are the same, and their birth dates are {apart} apart.", IsStrong: MiddleName.Length > 0 && MiddleName == other.MiddleName);
        }

        return !isTenYears && ((LastName == other.LastName && IsOneLetterApart(mine, theirs)) || (mine == theirs && IsOneLetterApart(LastName, other.LastName)))
            ? new Likeness($"Their names are one letter apart, and their birth dates are {apart} apart.", IsStrong: false)
            : null;
    }

    /// <summary>The later dates that one wrong day, month, year or tenth year makes of this one.</summary>
    public static IEnumerable<DateOnly> OneStepLater(DateOnly date) =>
        new[] { date.AddDays(1), date.AddMonths(1), date.AddYears(1), date.AddYears(Decade) }.Where((d, i) => i == 0 || d.Day == date.Day);

    public static IEnumerable<DateOnly> OneStepEarlier(DateOnly date) =>
        new[] { date.AddDays(-1), date.AddMonths(-1), date.AddYears(-1), date.AddYears(-Decade) }.Where((d, i) => i == 0 || d.Day == date.Day);

    /// <summary>True when the shorter list is the longer one with some names left out.</summary>
    private static bool IsPartOf(IReadOnlyList<string> some, IReadOnlyList<string> all)
    {
        int next = 0;
        foreach (string name in all)
        {
            if (next < some.Count && some[next] == name)
            {
                next++;
            }
        }

        return some.Count > 0 && some.Count < all.Count && next == some.Count;
    }

    /// <summary>One letter typed wrong, left out or added, or two neighbours exchanged.</summary>
    private static bool IsOneLetterApart(string a, string b)
    {
        (string shorter, string longer) = a.Length <= b.Length ? (a, b) : (b, a);
        if (a == b || longer.Length < LongEnoughForATypingError || longer.Length - shorter.Length > 1)
        {
            return false;
        }

        int start = 0;
        while (start < shorter.Length && shorter[start] == longer[start])
        {
            start++;
        }

        if (shorter.Length < longer.Length)
        {
            return shorter[start..] == longer[(start + 1)..];
        }

        return shorter[(start + 1)..] == longer[(start + 1)..]
            || (start + 1 < shorter.Length && shorter[start] == longer[start + 1] && shorter[start + 1] == longer[start] && shorter[(start + 2)..] == longer[(start + 2)..]);
    }

    /// <summary>
    /// A blank middle name or suffix proves nothing. A birth date with day and month swapped counts only when
    /// the middle names are there and equal. Sex is not compared, because it is one letter and often mistyped.
    /// </summary>
    public bool LooksLike(PersonKey other) =>
        Key == other.Key
        && Agree(Suffix, other.Suffix)
        && (BirthDate == other.BirthDate
            ? Agree(Initial(MiddleName), Initial(other.MiddleName))
            : MiddleName.Length > 0 && MiddleName == other.MiddleName);

    private static bool Agree(string a, string b) => a.Length == 0 || b.Length == 0 || a == b;

    private static string Initial(string name) => name.Length == 0 ? name : name[..1];

    private static string Squash(IEnumerable<string> words) => string.Concat(words.Where(w => !Suffixes.Contains(w)));

    private static List<string> Words(string? name)
    {
        StringBuilder text = new();
        foreach (char c in (name ?? string.Empty).ToUpperInvariant())
        {
            if (char.IsLetterOrDigit(c))
            {
                text.Append(Plain(c));
            }
            else if (char.IsWhiteSpace(c) || c is '.' or '-' or ',')
            {
                text.Append(' ');
            }
        }

        return [.. text.ToString().Split(' ', StringSplitOptions.RemoveEmptyEntries).Select(w => Spellings.GetValueOrDefault(w, w))];
    }

    // Unicode normalisation is not available in every WebAssembly build, and these are the letters Filipino names use.
    private static char Plain(char c) => c switch
    {
        'Á' or 'À' or 'Â' or 'Ä' or 'Ã' => 'A',
        'É' or 'È' or 'Ê' or 'Ë' => 'E',
        'Í' or 'Ì' or 'Î' or 'Ï' => 'I',
        'Ó' or 'Ò' or 'Ô' or 'Ö' or 'Õ' => 'O',
        'Ú' or 'Ù' or 'Û' or 'Ü' => 'U',
        'Ñ' => 'N',
        'Ç' => 'C',
        _ => c,
    };
}

/// <summary>In what two records are almost one child.</summary>
/// <remarks><c>IsStrong</c>: False when twins or strangers can be this alike.</remarks>
internal sealed record Likeness(string Words, bool IsStrong);
