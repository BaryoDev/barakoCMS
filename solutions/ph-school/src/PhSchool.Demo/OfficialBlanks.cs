using PhSchool.Rules.Forms;
using PhSchool.Rules.Forms.Blanks;
using PhSchool.Rules.Forms.Workbooks;
using PhSchool.Rules.Model;

namespace PhSchool.Demo;

/// <summary>Fills the official blank a visitor picks. The page never comes with a blank, and never keeps one.</summary>
internal static class OfficialBlanks
{
    private const string FourQuarters = "This blank was made for four quarters. The new school year has three terms, and we have not seen an official blank for three terms.";
    private const string NoGradeRules = "Grades are not put in this form yet.";
    private const string NoneInTheSample = "The made-up school has none of these.";

    private static readonly FormProblem TooBig = new(
        $"This file is larger than {WorkbookLimits.Default.MaxFileBytes / 1024 / 1024} MB, so it was not opened.",
        "The official blanks are much smaller. Pick the one from the address on this page.");

    private static readonly FormProblem NotAWorkbook = new(
        "This file could not be read as an Excel workbook.",
        "Download the blank again and pick the .xlsx file as it is.");

    private static readonly FormProblem WrongForm = new(
        "This is not one of the two blanks this page can fill.",
        "Pick SF5, or SF10 for junior high school, as downloaded from the address on this page.");

    private static readonly FormProblem AlreadyFilled = new(
        "This form already has something typed in it, so it was left alone.",
        "Pick a fresh blank. This page never writes over anybody's work.");

    private static readonly FormProblem UnknownVersion = new(
        "This is another version of the form, with something in it that nobody has checked yet.",
        "Pick the blank from the address on this page.");

    private static readonly OfficialForm[] Forms =
    [
        new("SF5", "School Form 5 (SF 5)", false, "sf5.json",
        [
            new("General average, action taken and learning areas not met", $"{NoGradeRules} This blank was made for the grading order of 2015, and we have not seen one for three terms."),
            new("The summary boxes on the right side", "They count the same grades."),
            new("School ID, region, division, district, curriculum and school head", NoneInTheSample),
            new("Signatures and page numbers", "They are written by hand."),
        ]),
        new("SF10", "School Form 10 for Junior High School", true, "sf10-jhs.json",
        [
            new("The four quarter columns", FourQuarters),
            new("Final ratings, remarks and general average", NoGradeRules),
            new("Elementary school, earlier years, remedial classes and certification", NoneInTheSample),
            new("School ID, region, division and district", NoneInTheSample),
            new("Tick boxes and signatures", "They are done by hand."),
        ]),
    ];

    public static BlankChoices Choices() => new(
        Forms[0].Map.Blank.SourcePage,
        WorkbookLimits.Default.MaxFileBytes,
        TooBig,
        NotAWorkbook,
        [.. Forms.Select(f => new BlankChoice(f.Code, f.NameOnTheSite, f.NeedsLearner, f.StaysEmpty))]);

    public static FilledForm Fill(DemoState state, string learnerId, byte[] file)
    {
        if (file.Length > WorkbookLimits.Default.MaxFileBytes)
        {
            return FilledForm.Refused(TooBig);
        }

        try
        {
            WorkbookContents contents = WorkbookContents.Read(file);
            return Forms.FirstOrDefault(f => HasTheWordsOf(contents, f.Map)) is OfficialForm form
                ? Fill(state, learnerId, file, contents, form)
                : FilledForm.Refused(WrongForm);
        }
        catch (WorkbookException error)
        {
            return FilledForm.Refused(error.Message switch
            {
                string message when message.StartsWith("The blank is not blank", StringComparison.Ordinal) => AlreadyFilled,
                string message when message.StartsWith("This version of the", StringComparison.Ordinal) => UnknownVersion,
                _ => NotAWorkbook,
            });
        }
    }

    private static FilledForm Fill(DemoState state, string learnerId, byte[] file, WorkbookContents blank, OfficialForm form)
    {
        List<(Learner Learner, Enrolment Enrolment)> list = [.. ClassSheets.ClassList(state)];
        Learner learner = list.Select(x => x.Learner).FirstOrDefault(l => l.Id == learnerId) ?? list[0].Learner;
        FormData data = form.NeedsLearner ? PermanentRecord(state, learner) : PromotionReport(state, [.. list.Select(x => x.Learner)]);
        FilledBlank filled = BlankFiller.Fill(form.Map, file, data);
        string about = form.NeedsLearner ? learner.LastName : state.Section.Name;
        FilledCopy[] copies =
        [
            .. filled.Copies.Select((copy, i) => new FilledCopy(
                $"{form.Code}-{about}{(filled.Copies.Count > 1 ? $"-copy-{i + 1}" : "")}.xlsx".Replace(' ', '-'),
                Convert.ToBase64String(copy),
                BlankPreview.Boxes(blank, copy),
                BlankPreview.Draw(blank, copy))),
        ];
        IEnumerable<Learner> shown = form.NeedsLearner ? [learner] : list.Select(x => x.Learner);
        string[] notes =
        [
            .. shown.Where(l => l.Lrn is null).Select(l => $"{PersonNames.Display(l)} has no LRN yet, so that box is empty."),
            .. Notes(filled, data),
        ];
        return new FilledForm(null, form.Code, form.NeedsLearner ? learner.Id : null, copies, notes);
    }

    private static string[] Notes(FilledBlank filled, FormData data) =>
    [
        .. filled.IsTheMappedBlank ? Array.Empty<string>() : ["This is another version of the form. Its printed words are where they should be, so it was filled. Check it with care."],
        .. filled.Problems.Select(p => p.Kind switch
        {
            DrawProblemKind.DoesNotFit => $"Box {p.At}: {(data.Find(p.Path) is FormText text ? $"\"{text.Value}\"" : "The text")} is there in full, but the box is narrow. Print may cut its end.",
            _ => $"Box {p.At} was left empty, because the page has nothing that fits it.",
        }),
    ];

    private static FormObject PromotionReport(DemoState state, IReadOnlyList<Learner> learners)
    {
        Learner[] boys = [.. learners.Where(l => l.Sex == Sex.Male)];
        Learner[] girls = [.. learners.Where(l => l.Sex == Sex.Female)];
        return FormData.Object(
            ("school", School(state)),
            ("schoolYear", FormData.Text(Year(state))),
            ("curriculum", FormData.Blank),
            ("gradeLevel", FormData.Text($"Grade {state.Section.GradeLevel.Value}")),
            ("section", FormData.Text(state.Section.Name)),
            ("boys", FormData.List(boys.Select(Line))),
            ("girls", FormData.List(girls.Select(Line))),
            ("learnerCount", FormData.Object(
                ("boys", FormData.Number(boys.Length)),
                ("girls", FormData.Number(girls.Length)),
                ("all", FormData.Number(learners.Count)))),
            ("summary", FormData.Blank),
            ("adviser", FormData.Text(state.Section.AdviserName)),
            ("schoolHead", FormData.Blank));

        // The form asks for the whole middle name, not an initial.
        static FormData Line(Learner learner) => FormData.Object(
            ("lrn", FormData.Text(learner.Lrn)),
            ("name", FormData.Text($"{learner.LastName}, {string.Join(' ', new[] { learner.FirstName, learner.NameExtension, learner.MiddleName }.Where(part => part is not null))}")),
            ("generalAverage", FormData.Blank),
            ("actionTaken", FormData.Blank),
            ("areasNotMet", FormData.Blank));
    }

    private static FormObject PermanentRecord(DemoState state, Learner learner) => FormData.Object(
        ("learner", FormData.Object(
            ("lastName", FormData.Text(learner.LastName)),
            ("firstName", FormData.Text(learner.FirstName)),
            ("nameExtension", FormData.Text(learner.NameExtension)),
            ("middleName", FormData.Text(learner.MiddleName)),
            ("lrn", FormData.Text(learner.Lrn)),
            ("birthDate", FormData.Date(learner.BirthDate)),
            ("sex", FormData.Text(learner.Sex.ToString())))),
        ("elementary", FormData.Blank),
        ("otherCredential", FormData.Blank),
        ("records", FormData.List(
        [
            FormData.Object(
                ("school", School(state)),
                ("gradeLevel", FormData.Number(state.Section.GradeLevel.Value)),
                ("section", FormData.Text(state.Section.Name)),
                ("schoolYear", FormData.Text(Year(state))),
                ("adviser", FormData.Text(state.Section.AdviserName)),
                ("areas", FormData.Blank),
                ("otherAreas", FormData.Blank),
                ("generalAverage", FormData.Blank),
                ("generalRemarks", FormData.Blank),
                ("remedial", FormData.Blank)),
        ])),
        ("certificationOnFront", FormData.Blank),
        ("certificationOnBack", FormData.Blank));

    private static FormObject School(DemoState state) => FormData.Object(
        ("name", FormData.Text(state.School.Name)),
        ("id", FormData.Blank),
        ("region", FormData.Text(state.School.Region)),
        ("division", FormData.Text(state.School.Division)),
        ("district", FormData.Text(state.School.District)));

    private static string Year(DemoState state) => $"{state.Section.SchoolYear.StartYear}-{state.Section.SchoolYear.StartYear + 1}";

    private static bool HasTheWordsOf(WorkbookContents contents, BlankMap map) =>
        map.Anchors.All(anchor => Words(contents.Sheet(anchor.Sheet)?[anchor.At]?.Text) == Words(anchor.Text));

    private static string Words(string? text) => string.Join(' ', (text ?? "").Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));

    private sealed record OfficialForm(string Code, string NameOnTheSite, bool NeedsLearner, string MapFile, IReadOnlyList<EmptyPart> StaysEmpty)
    {
        private readonly Lazy<BlankMap> _map = new(() => BlankMap.Parse(Resources.Text(MapFile)));

        public BlankMap Map => _map.Value;
    }
}
