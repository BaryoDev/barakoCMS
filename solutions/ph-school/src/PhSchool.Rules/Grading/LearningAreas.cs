using System.Text;
using PhSchool.Rules.Model;

namespace PhSchool.Rules.Grading;

/// <summary>Names of learning areas, their other spellings, and the row of weights each one uses.</summary>
public static class LearningAreas
{
    private const string Mapeh = "MAPEH";
    private const string EffectiveCommunication = "Effective Communication";

    private static readonly Dictionary<string, LearningAreaGroup> GroupByName = new(StringComparer.Ordinal)
    {
        ["English"] = LearningAreaGroup.Academic,
        ["Filipino"] = LearningAreaGroup.Academic,
        ["Mathematics"] = LearningAreaGroup.Academic,
        ["Science"] = LearningAreaGroup.Academic,
        ["Araling Panlipunan"] = LearningAreaGroup.Academic,
        ["GMRC / Values Education"] = LearningAreaGroup.Academic,
        ["Makabansa"] = LearningAreaGroup.Makabansa,
        ["EPP / TLE"] = LearningAreaGroup.EppTle,
        [Mapeh] = LearningAreaGroup.Mapeh,
        ["Core subjects"] = LearningAreaGroup.ShsCore,
        ["Other Academic electives"] = LearningAreaGroup.ShsAcademicElective,
        ["Arts, Sports, Health and Wellness electives"] = LearningAreaGroup.ShsArtsSportsHealth,
        ["TechPro electives"] = LearningAreaGroup.ShsTechPro,
        ["Research electives"] = LearningAreaGroup.ShsResearchDesign,
        ["Field Exposure"] = LearningAreaGroup.ShsFieldArtsCreative,
        ["Arts Apprenticeship"] = LearningAreaGroup.ShsFieldArtsCreative,
        ["Creative Production and Innovation"] = LearningAreaGroup.ShsFieldArtsCreative,
        ["Design and Innovation"] = LearningAreaGroup.ShsResearchDesign,
        ["Work Immersion"] = LearningAreaGroup.ShsWorkImmersion,
    };

    /// <summary>Other spellings of one learning area. The key is written the way <see cref="Plain"/> writes it.</summary>
    private static readonly Dictionary<string, string> NameBySpelling = new(StringComparer.Ordinal)
    {
        ["math"] = "Mathematics",
        ["maths"] = "Mathematics",
        ["matematika"] = "Mathematics",
        ["agham"] = "Science",
        ["ingles"] = "English",
        ["ap"] = "Araling Panlipunan",
        ["gmrc"] = "GMRC / Values Education",
        ["good manners and right conduct"] = "GMRC / Values Education",
        ["values education"] = "GMRC / Values Education",
        ["epp"] = "EPP / TLE",
        ["tle"] = "EPP / TLE",
        ["edukasyong pantahanan at pangkabuhayan"] = "EPP / TLE",
        ["technology and livelihood education"] = "EPP / TLE",
        ["music arts physical education and health"] = Mapeh,
        ["mabisang komunikasyon"] = EffectiveCommunication,
        ["effective communication"] = EffectiveCommunication,
    };

    /// <summary>What each part of MAPEH covers: music, arts, physical education, health.</summary>
    private static readonly Dictionary<string, string> MapehParts = new(StringComparer.Ordinal)
    {
        ["music"] = "M",
        ["arts"] = "A",
        ["art"] = "A",
        ["pe"] = "P",
        ["physical education"] = "P",
        ["health"] = "H",
        ["music and arts"] = "MA",
        ["pe and health"] = "PH",
        ["physical education and health"] = "PH",
    };

    static LearningAreas()
    {
        foreach (string name in GroupByName.Keys)
        {
            NameBySpelling.TryAdd(Plain(name), name);
        }
    }

    public static string NameOf(LearningAreaGroup group) => group switch
    {
        LearningAreaGroup.Academic => "English, Filipino, Mathematics, Science, Araling Panlipunan, GMRC or Values Education",
        LearningAreaGroup.Makabansa => "Makabansa",
        LearningAreaGroup.EppTle => "EPP or TLE",
        LearningAreaGroup.Mapeh => Mapeh,
        LearningAreaGroup.ShsCore => "senior high core subjects",
        LearningAreaGroup.ShsAcademicElective => "other academic electives",
        LearningAreaGroup.ShsArtsSportsHealth => "arts, sports, health and wellness electives",
        LearningAreaGroup.ShsFieldArtsCreative => "Field Exposure, Arts Apprenticeship, or Creative Production and Innovation",
        LearningAreaGroup.ShsTechPro => "TechPro electives",
        LearningAreaGroup.ShsResearchDesign => "research electives, or Design and Innovation",
        LearningAreaGroup.ShsWorkImmersion => "Work Immersion",
        _ => throw new ArgumentOutOfRangeException(nameof(group)),
    };

    /// <summary>
    /// The group of a name the weight tables print, or null. In senior high that is the name of a row or of a
    /// special subject, because the name of one core subject or elective does not say which row it uses.
    /// </summary>
    public static LearningAreaGroup? GroupOf(string name, GradeLevel gradeLevel)
    {
        bool found = GroupByName.TryGetValue(OneName(name), out LearningAreaGroup group);
        if (!found && PartOfMapeh(name, gradeLevel) is not null)
        {
            return LearningAreaGroup.Mapeh;
        }

        return found && IsSeniorHigh(group) == IsSeniorHigh(gradeLevel) ? group : null;
    }

    public static bool IsSeniorHigh(LearningAreaGroup group) => group >= LearningAreaGroup.ShsCore;

    /// <summary>One name for every spelling of a learning area, so the same area is not counted twice.</summary>
    internal static string OneName(string name)
    {
        string plain = Plain(name);
        if (NameBySpelling.TryGetValue(plain, out string? known))
        {
            return known;
        }

        List<string?> names = [.. name.Split('/', '(', ')')
            .Select(Plain)
            .Where(part => part.Length > 0)
            .Select(part => NameBySpelling.GetValueOrDefault(part))
            .Distinct()];
        return names is [string only] ? only : plain;
    }

    /// <summary>What a part of MAPEH covers, one letter for each, or null. MAPEH ends with Grade 10.</summary>
    internal static string? PartOfMapeh(string name, GradeLevel gradeLevel) =>
        IsSeniorHigh(gradeLevel) ? null : MapehParts.GetValueOrDefault(Plain(name));

    internal static bool IsMapeh(string name) => OneName(name) == Mapeh;

    private static bool IsSeniorHigh(GradeLevel gradeLevel) => gradeLevel.Value >= 11;

    /// <summary>Small letters with single spaces. An ampersand is a word, and a full stop or an apostrophe is nothing.</summary>
    private static string Plain(string name)
    {
        StringBuilder plain = new();
        foreach (char c in name.Replace("&", " and ", StringComparison.Ordinal))
        {
            if (char.IsLetterOrDigit(c))
            {
                plain.Append(char.ToLowerInvariant(c));
            }
            else if (c is not ('.' or '\'') && plain.Length > 0 && plain[^1] != ' ')
            {
                plain.Append(' ');
            }
        }

        return plain.ToString().TrimEnd();
    }
}
