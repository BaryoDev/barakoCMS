using PhSchool.Rules.Forms;
using PhSchool.Rules.Forms.Blanks;
using PhSchool.Rules.Forms.Workbooks;
using PhSchool.Rules.Model;

namespace PhSchool.Demo;

/// <summary>Fills the official blank a visitor picks. The page never comes with a blank, and never keeps one.</summary>
internal static class OfficialBlanks
{
    private const string OldOrder = "This blank was made for the grading order of 2015, and we have not seen one for three terms.";
    private const string FourQuarters = "This blank was made for four quarters. The new school year has three terms, and we have not seen an official blank for three terms.";
    private const string ByHand = "They are written by hand.";
    private const string NoneInTheSample = "The made-up school has none of these.";

    private static readonly FormProblem TooBig = new(
        $"This file is larger than {WorkbookLimits.Default.MaxFileBytes / 1024 / 1024} MB, so it was not opened.",
        "The official blanks are much smaller. Pick the one from the address on this page.");

    private static readonly FormProblem NotAWorkbook = new(
        "This file could not be read as an Excel workbook.",
        "Download the blank again and pick the .xlsx file as it is.");

    private static readonly FormProblem WrongForm = new(
        "This is not one of the four blanks this page can fill.",
        "Pick SF5, SF6, SF8, or SF10 for junior high school, as downloaded from the address on this page.");

    private static readonly FormProblem AlreadyFilled = new(
        "This form already has something typed in it, so it was left alone.",
        "Pick a fresh blank. This page never writes over anybody's work.");

    private static readonly FormProblem UnknownVersion = new(
        "This is another version of the form, with something in it that nobody has checked yet.",
        "Pick the blank from the address on this page.");

    private static readonly OfficialForm[] Forms =
    [
        new("SF5", "School Form 5 (SF 5)", false, "sf5.json", BlankValues.Promotion,
        [
            new("The learning areas not met, and the count for each descriptor", $"The form prints the descriptors and grade ranges of 2015. The new rules have others. {OldOrder}"),
            new("School ID, region, division, district, curriculum and school head", NoneInTheSample),
            new("Signatures and page numbers", ByHand),
        ]),
        new("SF6", "School Form 6 (SF 6)", false, "sf6.json", BlankValues.SchoolPromotion,
        [
            new("The count for each descriptor, and the total under it", $"The form prints the descriptors and grade ranges of 2015. The new rules have others. {OldOrder}"),
            new("The other grade levels", "The made-up school has one class only."),
            new("School ID, region, division, district and school head", NoneInTheSample),
            new("Signatures", ByHand),
        ]),
        new("SF8", "School Form 8 (SF 8)", false, "sf8.json", BlankValues.Health,
        [
            new("The number of each row", "The form numbers the rows itself when you open the file in Excel. In DepEd's file that count starts at 2 for boys and at 3 for girls. It is left as it is."),
            new("Nutritional status and height for age", "A health worker reads these from tables by age and sex. That is not set up here."),
            new("The summary table", "It counts the same."),
            new("School ID, region, division, district and track", NoneInTheSample),
            new("Remarks, names under the form and signatures", ByHand),
        ]),
        new("SF10", "School Form 10 for Junior High School", true, "sf10-jhs.json", BlankValues.PermanentRecord,
        [
            new("The four quarter columns", FourQuarters),
            new("Final ratings, remarks and general average", "They sit beside the four quarters, so they wait for the same decision."),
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
        Learner[] listed = [.. ClassSheets.ClassList(state).Select(x => x.Learner)];
        Learner learner = listed.FirstOrDefault(l => l.Id == learnerId) ?? listed[0];
        FormValues values = form.Values(state, learner);
        FilledBlank filled = BlankFiller.Fill(form.Map, file, values.Data);
        string about = form.NeedsLearner ? learner.LastName : state.Section.Name;
        FilledCopy[] copies =
        [
            .. filled.Copies.Select((copy, i) => new FilledCopy(
                $"{form.Code}-{about}{(filled.Copies.Count > 1 ? $"-copy-{i + 1}" : "")}.xlsx".Replace(' ', '-'),
                Convert.ToBase64String(copy),
                BlankPreview.Boxes(blank, copy),
                BlankPreview.Draw(blank, copy))),
        ];
        return new FilledForm(
            null,
            form.Code,
            form.NeedsLearner ? learner.Id : null,
            form.Map.Clear.Count > 0,
            copies,
            [.. values.Notes, .. Notes(filled, values.Data)]);
    }

    private static string[] Notes(FilledBlank filled, FormData data) =>
    [
        .. filled.IsTheMappedBlank ? Array.Empty<string>() : ["This is another version of the form. Its printed words are where they should be, so it was filled. Check it with care."],
        .. filled.Problems.Where(p => p.Kind == DrawProblemKind.NoBox).Select(p => $"This form has no box for the {PlainName(p.Path)}, so it is not on it."),
        .. filled.Problems.Where(p => p.Kind != DrawProblemKind.NoBox).Select(p => p.Kind switch
        {
            DrawProblemKind.DoesNotFit => $"Box {p.At}: {(data.Find(p.Path) is FormText text ? $"\"{text.Value}\"" : "The text")} is there in full, but the box is narrow. Print may cut its end.",
            _ => $"Box {p.At} was left empty, because the page has nothing that fits it.",
        }),
    ];

    /// <summary>"boys.*.nameExtension" as "name extension".</summary>
    private static string PlainName(string path) =>
        string.Concat(path[(path.LastIndexOf('.') + 1)..].Select(letter => char.IsAsciiLetterUpper(letter) ? $" {char.ToLowerInvariant(letter)}" : $"{letter}"));

    private static bool HasTheWordsOf(WorkbookContents contents, BlankMap map) =>
        map.Anchors.All(anchor => Words(contents.Sheet(anchor.Sheet)?[anchor.At]?.Text) == Words(anchor.Text));

    private static string Words(string? text) => string.Join(' ', (text ?? "").Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));

    private sealed record OfficialForm(
        string Code, string NameOnTheSite, bool NeedsLearner, string MapFile, Func<DemoState, Learner, FormValues> Values, IReadOnlyList<EmptyPart> StaysEmpty)
    {
        private readonly Lazy<BlankMap> _map = new(() => BlankMap.Parse(Resources.Text(MapFile)));

        public BlankMap Map => _map.Value;
    }
}
