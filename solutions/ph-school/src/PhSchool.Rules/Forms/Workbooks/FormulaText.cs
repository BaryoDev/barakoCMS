using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace PhSchool.Rules.Forms.Workbooks;

internal static partial class FormulaText
{
    private static readonly string[] Holders = ["f", "formula", "formula1", "formula2", "definedName"];

    /// <summary>
    /// True when any formula starts a program (<c>cmd|'/c calc'!A0</c>), points to another workbook
    /// (<c>[1]Sheet!A1</c>) or fetches something. None of the official blanks does.
    /// </summary>
    public static bool ReachesOut(XDocument document) => document.Descendants()
        .Where(element => Holders.Contains(element.Name.LocalName))
        .Any(element => Reaching().IsMatch(Literal().Replace(element.Value, "")));

    [GeneratedRegex("\"[^\"]*\"", RegexOptions.CultureInvariant)]
    private static partial Regex Literal();

    [GeneratedRegex(@"[|\[]|\b(WEBSERVICE|FILTERXML|HYPERLINK|IMAGE|RTD|DDE|DDEAUTO|CALL|REGISTER|EXEC|SERVICE|IMPORT[A-Z]+)(\.[A-Z]+)*\s*\(", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)]
    private static partial Regex Reaching();
}
