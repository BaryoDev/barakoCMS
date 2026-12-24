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
            $"{Squash(last)}|{Squash(first)}|{born.Year}-{low}-{high}", Squash(Words(learner.MiddleName)), suffix, born);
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
