using System.Text;
using PhSchool.Rules.Model;

namespace PhSchool.Rules.Vouchers;

/// <summary>Whether two learner records look like one child. It can only ever suggest, never prove.</summary>
internal static class SamePerson
{
    private static readonly string[] Suffixes = ["JR", "SR", "II", "III", "IV"];

    public static string Key(Learner learner) =>
        $"{Squash(learner.LastName)}|{Squash(learner.FirstName)}|{learner.BirthDate:yyyyMMdd}";

    /// <summary>Call only for records with the same <see cref="Key"/>. A blank middle name or suffix proves nothing.</summary>
    public static bool NothingTellsThemApart(Learner a, Learner b) =>
        a.Sex == b.Sex && Agree(Initial(a.MiddleName), Initial(b.MiddleName)) && Agree(Suffix(a), Suffix(b));

    public static bool Looks(Learner? a, Learner? b) =>
        a is not null && b is not null && Key(a) == Key(b) && NothingTellsThemApart(a, b);

    private static bool Agree(string a, string b) => a.Length == 0 || b.Length == 0 || a == b;

    private static string Initial(string? middleName)
    {
        string squashed = Squash(middleName);
        return squashed.Length == 0 ? squashed : squashed[..1];
    }

    private static string Suffix(Learner learner)
    {
        string own = string.Concat(Words(learner.NameExtension));
        return own.Length > 0 ? own : Words(learner.FirstName).LastOrDefault(Suffixes.Contains) ?? string.Empty;
    }

    private static string Squash(string? name) =>
        string.Concat(Words(name).Where(w => !Suffixes.Contains(w)).Select(w => w == "MA" ? "MARIA" : w));

    private static List<string> Words(string? name)
    {
        StringBuilder text = new();
        foreach (char c in (name ?? string.Empty).ToUpperInvariant())
        {
            if (char.IsLetter(c))
            {
                text.Append(Plain(c));
            }
            else if (char.IsWhiteSpace(c) || c is '.' or '-' or ',')
            {
                text.Append(' ');
            }
        }

        return [.. text.ToString().Split(' ', StringSplitOptions.RemoveEmptyEntries)];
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
