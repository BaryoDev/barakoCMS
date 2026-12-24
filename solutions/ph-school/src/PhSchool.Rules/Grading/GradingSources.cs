namespace PhSchool.Rules.Grading;

/// <summary>
/// Where the grading rules were read. Nobody has read the signed orders, so nothing from them is official
/// text here. The two Republic Acts were read in full. docs/grading.md lists the pages.
/// </summary>
public static class GradingSources
{
    private const string Slides = "https://www.slideshare.net/slideshow/";
    private const string Order15 = "DepEd Order 015, s. 2026";
    private const string Order9 = "DepEd Order 009, s. 2026";

    private const string KeyStages2To4 =
        Slides + "comprehensive-overview-of-the-revised-grading-system-for-key-stages-2-to-4-in-basic-education/288625215";
    private const string TablesDeck = Slides + "deped_do015_s2026_classroom_assessment-pptx/288107173";
    private const string AwardsDeck =
        Slides + "comprehensive-guidelines-on-classroom-assessment-grading-and-awards-for-k-to-12-education/288082322";
    private const string NewSystemsDeck =
        Slides + "comprehensive-orientation-on-deped-order-no-15-s-2026-new-assessment-and-grading-systems/288123908";
    private const string ParentsDeck =
        Slides + "comprehensive-overview-of-the-revised-grading-system-for-ks1-to-ks4-in-philippine-basic-education/288043419";
    private const string DefinitionsDeck =
        Slides + "revised-guidelines-on-classroom-assessment-grading-and-recognition-for-k-12-education/288058926";
    private const string ParagraphsDeck =
        Slides + "comprehensive-guide-to-d-o-15-s-2026-updates-on-classroom-assessment-and-new-grading-system/289002796";
    private const string ScopeDeck =
        Slides + "comprehensive-overview-of-revised-k-to-12-assessment-grading-and-recognition-guidelines-for-sy-2026-2027/288369935";
    private const string DraftDeck =
        Slides + "comprehensive-overview-of-revised-k-to-12-assessment-grading-and-recognition-guidelines/288066357";
    private const string Explainer = "https://depedclub.com/deped-grading-system-guidelines-do-015-s-2026/";

    public static readonly RuleSource Scope = Order("Scope", ScopeDeck);
    public static readonly RuleSource SystemByGrade = Order("Sec. VI, transition", ParentsDeck);
    public static readonly RuleSource ZeroBased = Order("Sec. VI, zero-based grading", KeyStages2To4);
    public static readonly RuleSource Table7 = Order("Table 7", TablesDeck);
    public static readonly RuleSource Table8 = Order("Table 8", TablesDeck);
    public static readonly RuleSource Table9 = Order("Table 9", TablesDeck);
    public static readonly RuleSource Table10 = Order("Table 10", TablesDeck);
    public static readonly RuleSource Table10Draft = Order("Table 10, rows seen in the April 2026 draft", DraftDeck);
    public static readonly RuleSource Table11 = Order("Table 11", KeyStages2To4);
    public static readonly RuleSource Table13 = Order("Table 13", TablesDeck);
    public static readonly RuleSource KeyStageOneWeights = Order("Sec. VI, transition", ParentsDeck);
    public static readonly RuleSource ExamSplit = Order("par. 45", ParagraphsDeck);
    public static readonly RuleSource TermExamOnly = Order("Table 10, note", Explainer);
    public static readonly RuleSource Definitions = Order("Definitions", DefinitionsDeck);
    public static readonly RuleSource AnnexC = Order("Annex C", Explainer);
    public static readonly RuleSource AnnexD = Order("Annex D", TablesDeck);
    public static readonly RuleSource MinimumGrade = Order(null, Explainer);
    public static readonly RuleSource CompositeAreas = Order("Sec. VIII", AwardsDeck);
    public static readonly RuleSource GeneralAverage = Order("Sec. VI", ParentsDeck);
    public static readonly RuleSource Promotion = Order("Sec. VIII", AwardsDeck);
    public static readonly RuleSource KeyStageOneRetention = Order("Sec. VIII", KeyStages2To4);
    public static readonly RuleSource AbsenceLimit = Order("Annex D", TablesDeck);
    public static readonly RuleSource AbsenceWarning = Order("Sec. VIII", KeyStages2To4);
    public static readonly RuleSource AcademicExcellence = Order("Sec. IX, par. 75", NewSystemsDeck);
    public static readonly RuleSource KeyStageOneAwards = Order("Sec. IX", NewSystemsDeck);
    public static readonly RuleSource ScoreCounts = Order("Table 3", TablesDeck);
    public static readonly RuleSource ReportCard = Order("Sec. VIII", KeyStages2To4);

    public static readonly RuleSource OldTransmutation =
        Order("Annex D, adjusted table for SY 2026-27", "https://github.com/Soulper/StudentPortal");

    public static readonly RuleSource ThreeTerms = new(
        Order9,
        null,
        null,
        RuleStatus.SecondarySource,
        Slides + "comprehensive-orientation-on-do-no-009-s-2026-implementing-the-three-term-school-calendar-for-sy-2026-2027/287968278");

    public static readonly RuleSource SchoolYearStart = new(
        "RA 11480", "Sec. 3 as amended", null, RuleStatus.OfficialText, "https://lawphil.net/statutes/repacts/ra2020/ra_11480_2020.html");

    public static readonly RuleSource MostClassDays = new(
        "RA 7797", "Sec. 1", null, RuleStatus.OfficialText, "https://lawphil.net/statutes/repacts/ra1994/ra_7797_1994.html");

    public static readonly RuleSource NotFound = new("No source gives this rule", null, null, RuleStatus.Assumption);

    public static readonly RuleSource SchoolChoice = new("School setting", null, null, RuleStatus.SchoolPolicy);

    private static RuleSource Order(string? paragraph, string url) =>
        new(Order15, paragraph, null, RuleStatus.SecondarySource, url);
}
