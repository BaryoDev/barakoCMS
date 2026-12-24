using System.Globalization;
using System.Text;
using PhSchool.Rules;
using PhSchool.Rules.Model;

namespace PhSchool.Demo;

/// <summary>Turns typed text into values, and values into the words the page shows.</summary>
internal static class Say
{
    public static string FullName(Learner learner) =>
        $"{learner.LastName}, {learner.FirstName}{MiddleInitial(learner.MiddleName)}";

    private static string MiddleInitial(string? middleName)
    {
        Rune first = (middleName ?? "").EnumerateRunes().FirstOrDefault(Rune.IsLetter);
        return first == default ? "" : $" {Rune.ToUpperInvariant(first)}.";
    }

    public static string Day(DateOnly date) => date.ToString("d MMMM yyyy", CultureInfo.InvariantCulture);

    public static string Month(DateOnly date) => date.ToString("MMMM yyyy", CultureInfo.InvariantCulture);

    public static string? Blank(string? text) => string.IsNullOrWhiteSpace(text) ? null : text.Trim();

    public static bool TryDate(string? text, out DateOnly date) =>
        DateOnly.TryParseExact(text, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out date);

    public static string Source(RuleSource source) => source.Status switch
    {
        RuleStatus.OfficialText => $"{source.Instrument}. Read in the order itself.",
        RuleStatus.SecondarySource => $"{source.Instrument}. Not yet checked against the order.",
        RuleStatus.SchoolPolicy => $"{source.Instrument}. The school decides this.",
        _ => $"{source.Instrument}. Nobody has confirmed it.",
    };

    /// <summary>Returns what is wrong with a typed amount, or null when it is good.</summary>
    public static string? Pesos(string? text, out Centavos amount)
    {
        amount = Centavos.Zero;
        string value = text?.Trim().TrimStart('₱').Trim() ?? "";
        if (!decimal.TryParse(value, NumberStyles.AllowDecimalPoint | NumberStyles.AllowThousands, CultureInfo.InvariantCulture, out decimal pesos))
        {
            return "Type an amount in pesos, like 1,500.00.";
        }

        if (pesos > 10_000_000m)
        {
            return "That is more than ten million pesos. Check the amount.";
        }

        try
        {
            amount = Centavos.FromPesos(pesos);
            return null;
        }
        catch (ArgumentException)
        {
            return "Use at most two decimals. The system never rounds money for you.";
        }
    }
}
