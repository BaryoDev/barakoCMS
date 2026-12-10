namespace barakoCMS.Features.Config.Packages;

/// <summary>
/// A version as semver 2.0 writes it, without build metadata, and the order semver gives two of them.
/// </summary>
/// <remarks>
/// Small on purpose: a solution package states its own version and what it needs, and that is the
/// whole use. A number holds at most nine digits, so no comparison can overflow.
/// </remarks>
internal readonly record struct SemVer(int Major, int Minor, int Patch, IReadOnlyList<string> Pre) : IComparable<SemVer>
{
    public const int MaxLength = 64;

    private const int MaxDigits = 9;

    /// <summary>Reads <paramref name="text"/> as a version, or says why it is not one.</summary>
    public static bool TryParse(string? text, out SemVer version, out string error)
    {
        version = default;
        error = string.Empty;
        if (string.IsNullOrEmpty(text) || text.Length > MaxLength)
        {
            error = $"a version is 1 to {MaxLength} characters";
            return false;
        }

        if (text.Contains('+', StringComparison.Ordinal))
        {
            error = "build metadata (+) is not accepted";
            return false;
        }

        var dash = text.IndexOf('-', StringComparison.Ordinal);
        var core = dash < 0 ? text : text[..dash];
        var numbers = core.Split('.');
        if (numbers.Length != 3 || numbers.Any(n => !IsNumber(n)))
        {
            error = "a version is major.minor.patch, whole numbers with no leading zero";
            return false;
        }

        var pre = dash < 0 ? [] : text[(dash + 1)..].Split('.');
        if (dash >= 0 && !pre.All(IsIdentifier))
        {
            error = "a prerelease is dot separated identifiers of letters, digits and dashes, and a number has no leading zero";
            return false;
        }

        version = new SemVer(int.Parse(numbers[0]), int.Parse(numbers[1]), int.Parse(numbers[2]), pre);
        return true;
    }

    public int CompareTo(SemVer other)
    {
        foreach (var (mine, theirs) in new[] { (Major, other.Major), (Minor, other.Minor), (Patch, other.Patch) })
        {
            if (mine != theirs)
            {
                return mine.CompareTo(theirs);
            }
        }

        // A prerelease sorts before the release it leads to.
        if (Pre.Count == 0 || other.Pre.Count == 0)
        {
            return other.Pre.Count.CompareTo(Pre.Count);
        }

        for (var i = 0; i < Math.Min(Pre.Count, other.Pre.Count); i++)
        {
            var order = ComparePre(Pre[i], other.Pre[i]);
            if (order != 0)
            {
                return order;
            }
        }

        return Pre.Count.CompareTo(other.Pre.Count);
    }

    public override string ToString() => $"{Major}.{Minor}.{Patch}{(Pre.Count == 0 ? string.Empty : "-" + string.Join('.', Pre))}";

    private static int ComparePre(string a, string b)
    {
        var aNumber = IsDigits(a);
        var bNumber = IsDigits(b);
        if (aNumber && bNumber)
        {
            return long.Parse(a).CompareTo(long.Parse(b));
        }

        // A number sorts before a word.
        return aNumber != bNumber ? (aNumber ? -1 : 1) : string.CompareOrdinal(a, b);
    }

    private static bool IsDigits(string s) => s.Length > 0 && s.All(c => c is >= '0' and <= '9');

    private static bool IsNumber(string s) => IsDigits(s) && s.Length <= MaxDigits && (s == "0" || s[0] != '0');

    private static bool IsIdentifier(string s) =>
        s.Length > 0
        && s.All(c => c is (>= '0' and <= '9') or (>= 'a' and <= 'z') or (>= 'A' and <= 'Z') or '-')
        && (!IsDigits(s) || IsNumber(s));
}

/// <summary>
/// Comparators joined by spaces, all of which must hold: <c>&gt;=2.0.0 &lt;3.0.0</c>. A bare version
/// means equal. Precedence is semver's, so <c>6.0.0-rc.1</c> does not satisfy <c>&gt;=6.0.0</c>.
/// </summary>
internal sealed class SemVerRange
{
    public const int MaxLength = 64;

    public const int MaxComparators = 8;

    private static readonly string[] Operators = [">=", "<=", ">", "<", "="];

    private readonly List<(string Operator, SemVer Version)> _comparators;

    private SemVerRange(List<(string Operator, SemVer Version)> comparators) => _comparators = comparators;

    public static bool TryParse(string? text, out SemVerRange range, out string error)
    {
        range = new SemVerRange([]);
        error = string.Empty;
        if (string.IsNullOrWhiteSpace(text) || text.Length > MaxLength)
        {
            error = $"a range is 1 to {MaxLength} characters";
            return false;
        }

        var parts = text.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length > MaxComparators)
        {
            error = $"a range holds at most {MaxComparators} comparators";
            return false;
        }

        var comparators = new List<(string, SemVer)>();
        foreach (var part in parts)
        {
            var written = Operators.FirstOrDefault(o => part.StartsWith(o, StringComparison.Ordinal));
            if (!SemVer.TryParse(written is null ? part : part[written.Length..], out var version, out var why))
            {
                error = $"'{part}': {why}";
                return false;
            }

            comparators.Add((written ?? "=", version));
        }

        range = new SemVerRange(comparators);
        return true;
    }

    public bool Satisfies(SemVer version) => _comparators.All(c =>
    {
        var order = version.CompareTo(c.Version);
        return c.Operator switch
        {
            ">=" => order >= 0,
            ">" => order > 0,
            "<=" => order <= 0,
            "<" => order < 0,
            _ => order == 0,
        };
    });
}
