using FluentAssertions;
using PhSchool.Rules.Forms;
using PhSchool.Rules.Forms.Workbooks;
using PhSchool.Rules.Grading;
using PhSchool.Rules.Grading.ReportCard;
using PhSchool.Rules.Model;
using Xunit;
using static PhSchool.Rules.Tests.Grading.GradingSamples;
using Card = PhSchool.Rules.Grading.ReportCard.ReportCard;

namespace PhSchool.Rules.Tests.Grading;

public class ReportCardTests
{
    private static readonly School School = new("school", "Paaralang Kathang-isip", null, null, null);

    private static readonly Learner Learner = new(
        "learner", "999900000001", "Halimbawa", "Invented", null, null, Sex.Female, new DateOnly(2014, 1, 1));

    private static Section Section(int grade) =>
        new("section", "Sampaguita", new GradeLevel(grade), new SchoolYear(2027), "Gurong Kathang-isip");

    private static GradeLine Line(string area, params int?[] grades)
    {
        Answer<FinalGradeResult> final = FinalGrading.Compute(Policy(), Marks(grades));
        return new GradeLine(area, Marks(grades), final.IsGiven ? final.Value : null);
    }

    private static Answer<Card> Numerical(int throughTerm, params GradeLine[] lines) => ReportCards.Numerical(
        Policy(),
        new NumericalCardInput(
            School,
            Learner,
            Section(7),
            throughTerm,
            lines,
            [new(1, 69, 68, 1, 0), new(2, 65, 65, 0, 2), new(3, 67, 66, 1, 1)],
            SchoolHeadName: "Punong Kathang-isip"));

    private static List<string> TextsOf(DrawnForm form) =>
        [.. form.Workbook.Sheets.Single().Rows.SelectMany(row => row.Cells).Select(cell => cell.DisplayText).Where(text => text.Length > 0)];

    [Fact]
    public void A_held_grade_is_a_blank_with_a_note_and_never_a_zero()
    {
        GradeLine held = new("Science", [new(1, 80), new(2, null, "A test is blank."), new(3, 82)]);
        Card card = Numerical(3, Line("English", 90, 90, 90), held).Value;

        card.Rows[1].Terms.Should().Equal("80", "", "82");
        card.Rows[1].Final.Should().BeEmpty();
        card.Rows[1].Remark.Should().BeEmpty();
        card.Notes.Should().Contain("Science, Term 2: no grade yet. A test is blank.");
        DrawnForm drawn = ReportCardForm.Draw(card);
        CellAddress secondRow = CellAddress.Parse("C10");
        drawn.BoundCells.Single(cell => cell.DrawnAt == secondRow).Content.Should().Be(CellContent.Empty);
        TextsOf(drawn).Should().ContainSingle(text => text.StartsWith("Notes: ", StringComparison.Ordinal)).Which.Should().Contain("A test is blank.");
    }

    [Fact]
    public void A_card_of_the_first_term_shows_nothing_of_the_later_terms()
    {
        Card card = Numerical(1, Line("English", 90, 85, 80)).Value;

        card.Rows.Should().ContainSingle().Which.Should().BeEquivalentTo(new CardRow("English", ["90", "", ""], "", "Advancing", ""));
        card.Attendance.Should().ContainSingle().Which.Term.Should().Be(1);
        card.Notes.Should().BeEmpty();
    }

    [Fact]
    public void The_title_says_it_is_not_the_official_form_and_the_card_is_signed()
    {
        List<string> texts = TextsOf(ReportCardForm.Draw(Numerical(3, Line("English", 90, 85, 74)).Value));

        texts.Should().Contain("Report card (school layout, not the official SF9)");
        texts.Should().Contain(["Learner's Performance Report", "LRN: 999900000001", "Gurong Kathang-isip", "Punong Kathang-isip", "Class adviser", "School head"]);
        texts.Should().Contain(["83", "Benchmarking", "Passed", "201", "199"]);
        texts.Should().Contain(text => text.StartsWith("Parent or guardian:", StringComparison.Ordinal));
    }

    [Fact]
    public void The_floor_is_told_on_the_card()
    {
        TermMark floored = TermMark.From(1, FromInitial(41));
        Card card = Numerical(1, new GradeLine("English", [floored])).Value;

        card.Rows[0].Terms[0].Should().Be("60");
        card.Notes.Should().ContainSingle().Which.Should().Contain("60 is the lowest grade").And.Contain("English, Term 1");
        GradingPolicy printedOnly = Policy(choices: new(FloorPlace: FloorPlace.PrintedCard));
        ReportCards.Numerical(printedOnly, new(School, Learner, Section(7), 1, [new("English", Marks(41))], [])).Value
            .Rows[0].Terms[0].Should().Be("60");
    }

    [Fact]
    public void Both_layouts_draw_on_one_a4_page_without_problems()
    {
        GradeLine[] lines = [.. Enumerable.Range(1, ReportCards.MostGradeRows).Select(i => Line($"Learning area {i}", 80, 81, 82))];
        DrawnForm[] forms = [ReportCardForm.Draw(Numerical(3, lines).Value), ReportCardForm.Draw(Descriptive(1, ReportCards.MostRatingRows).Value)];

        foreach (DrawnForm form in forms)
        {
            SheetModel sheet = form.Workbook.Sheets.Single();
            form.Problems.Should().BeEmpty();
            sheet.Page.Paper.Should().Be(PaperSize.A4);
            sheet.PageBreaksAfterRows.Should().BeEmpty();
            sheet.Rows.Sum(row => row.Height ?? sheet.DefaultRowHeight!.Value).Should().BeLessThan(841 - 58, "that is the height between the margins in points");
            XlsxWriter.Write(form.Workbook).Should().NotBeEmpty();
        }

        Numerical(3, [.. lines, Line("One more", 80, 80, 80)]).State.Should().Be(AnswerState.Refused);
    }

    [Fact]
    public void The_early_grades_get_ratings_and_words_and_no_numbers()
    {
        Card card = Descriptive(1, 2).Value;
        DrawnForm drawn = ReportCardForm.Draw(card);

        card.ReportName.Should().Be("Learner's Progress Report");
        card.GeneralAverage.Should().BeEmpty();
        card.Rows.Should().HaveCount(2).And.OnlyContain(row => row.Terms.SequenceEqual(new[] { "A", "B", "B" }) && row.Final == "B");
        TextsOf(drawn).Should().NotContain("General average").And.NotContain("Remark").And.Contain("Reads short words.");
        TextsOf(ReportCardForm.Draw(Descriptive(0, 1, "CO", "DV", "BG").Value)).Should().Contain(["Developmental domain", "CO", "DV", "BG"]);
        ReportCards.Descriptive(Policy(7), new(School, Learner, Section(7), 1, [], [])).State.Should().Be(AnswerState.Refused);
    }

    [Fact]
    public void The_remark_waits_for_the_school_head_when_the_decision_is_not_final()
    {
        PromotionResult retained = new(PromotionOutcome.Retained, "Three failed.") { IsFinal = false };
        NumericalCardInput input = new(School, Learner, Section(7), 3, [Line("English", 70, 70, 70)], [], Promotion: retained);

        ReportCards.Numerical(Policy(), input).Value.Remark.Should().Be("For the school head to decide");
        ReportCards.Numerical(Policy(), input with { Promotion = retained with { IsFinal = true } }).Value.Remark.Should().Be("Retained");
        ReportCards.Numerical(Policy(), input with { ThroughTerm = 2 }).Value.Remark.Should().BeEmpty();
    }

    [Fact]
    public void A_section_of_another_grade_or_year_is_refused() =>
        ReportCards.Numerical(Policy(8), new(School, Learner, Section(7), 1, [Line("English", 80)], [])).State.Should().Be(AnswerState.Refused);

    private static Answer<Card> Descriptive(int grade, int rows, string first = "A", string second = "B", string third = "B") =>
        ReportCards.Descriptive(Policy(grade), new DescriptiveCardInput(
            School,
            Learner,
            Section(grade),
            3,
            [.. Enumerable.Range(1, rows).Select(i => new DescriptiveRecord($"Area {i}", [first, second, third], second, "Reads short words."))],
            [new(1, 69, 69, 0, 0)]));
}
