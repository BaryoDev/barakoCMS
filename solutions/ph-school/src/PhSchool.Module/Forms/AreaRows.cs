using PhSchool.Rules.Grading.ReportCard;

namespace PhSchool.Module.Forms;

/// <summary>
/// Which printed row of an SF10 a learning area of the school belongs to. Only the name printed on the form and its
/// usual short forms count. An area under any other name is not put in a row by guess.
/// </summary>
internal static class AreaRows
{
    private static readonly (string Row, string[] Names)[] Elementary =
    [
        ("motherTongue", ["mother tongue"]),
        ("filipino", ["filipino"]),
        ("english", ["english"]),
        ("mathematics", ["mathematics", "math"]),
        ("science", ["science"]),
        ("aralingPanlipunan", ["araling panlipunan", "ap"]),
        ("eppTle", ["epp tle", "epp", "tle"]),
        ("mapeh", ["mapeh"]),
        ("music", ["music"]),
        ("arts", ["arts"]),
        ("physicalEducation", ["physical education", "pe"]),
        ("health", ["health"]),
        ("edukasyonSaPagpapakatao", ["edukasyon sa pagpapakatao", "eduk sa pagpapakatao", "esp"]),
        ("arabicLanguage", ["arabic language"]),
        ("islamicValuesEducation", ["islamic values education"]),
    ];

    private static readonly (string Row, string[] Names)[] JuniorHigh =
    [
        ("filipino", ["filipino"]),
        ("english", ["english"]),
        ("mathematics", ["mathematics", "math"]),
        ("science", ["science"]),
        ("aralingPanlipunan", ["araling panlipunan", "araling panlipunan ap", "ap"]),
        ("valuesEducation", ["values education"]),
        ("technologyAndLivelihood", ["technology and livelihood education", "technology and livelihood education tle", "tle"]),
        ("mapeh", ["mapeh"]),
        ("musicAndArts", ["music and arts"]),
        ("physicalEducationAndHealth", ["physical education and health", "pe and health"]),
    ];

    public static IReadOnlyList<string> Of(bool elementary) => [.. (elementary ? Elementary : JuniorHigh).Select(r => r.Row)];

    /// <summary>The areas of a card by the row they belong to, and those without a row.</summary>
    public static (IReadOnlyDictionary<string, CardRow> InRows, IReadOnlyList<CardRow> Others) Place(bool elementary, IReadOnlyList<CardRow> areas)
    {
        var (rows, others) = (new Dictionary<string, CardRow>(), new List<CardRow>());
        foreach (var area in areas)
        {
            var name = Simple(area.Area);
            var row = (elementary ? Elementary : JuniorHigh).FirstOrDefault(r => r.Names.Contains(name)).Row;
            if (row is null || !rows.TryAdd(row, area))
            {
                others.Add(area);
            }
        }

        return (rows, others);
    }

    private static string Simple(string name) => string.Join(' ', new string([.. name.ToLowerInvariant().Replace("&", " and ", StringComparison.Ordinal)
        .Select(c => char.IsLetterOrDigit(c) ? c : ' ')]).Split(' ', StringSplitOptions.RemoveEmptyEntries));
}
