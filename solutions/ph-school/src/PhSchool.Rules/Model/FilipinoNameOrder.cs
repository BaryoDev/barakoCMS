using System.Globalization;

namespace PhSchool.Rules.Model;

/// <summary>
/// Alphabetical order of names the way a class list in the Philippines is sorted: ñ is its own letter after n,
/// other accents do not count, and a shorter word comes first, so "De la Cruz" is before "Dela Cruz". It uses
/// no culture data, because the trial page has none.
/// </summary>
public sealed class FilipinoNameOrder : IComparer<string>
{
    private const char Tilde = '\u0303';

    private const string Accented = "àáâãäåāçćčèéêëēẽìíîïīĩòóôõöøōùúûüūũýÿšśžź";
    private const string Plain = "aaaaaaaccceeeeeeiiiiiiooooooouuuuuuyysszz";

    public static FilipinoNameOrder Instance { get; } = new();

    private FilipinoNameOrder()
    {
    }

    public int Compare(string? x, string? y)
    {
        int byLetters = string.CompareOrdinal(Letters(x ?? ""), Letters(y ?? ""));
        return byLetters != 0 ? byLetters : string.CompareOrdinal(x, y);
    }

    /// <summary>A text whose plain order is the order of the names. A comma ends the last name, so it sorts first.</summary>
    private static string Letters(string name)
    {
        List<char> letters = [];
        foreach (char given in name)
        {
            char c = char.ToLowerInvariant(given);
            int accent = Accented.IndexOf(c, StringComparison.Ordinal);
            if (c == Tilde && letters.Count > 0 && letters[^1] == 'n')
            {
                letters.Add('~');
            }
            else if (c == 'ñ')
            {
                letters.AddRange("n~");
            }
            else if (c is ' ' or '-' or ',')
            {
                AddGap(letters, c == ',' ? '!' : '"');
            }
            else if (accent >= 0 || char.IsLetterOrDigit(c))
            {
                letters.Add(accent >= 0 ? Plain[accent] : c);
            }
        }

        return string.Concat(letters);
    }

    private static void AddGap(List<char> letters, char gap)
    {
        if (letters.Count > 0 && letters[^1] is not ('!' or '"'))
        {
            letters.Add(gap);
        }
    }
}
