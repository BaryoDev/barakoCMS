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

/// <summary>Invented learners and schools for the tests of the card.</summary>
internal static class CardSamples
{
    public static readonly School School = new("school", "Paaralang Kathang-isip", null, null, null);

    public static readonly Learner Learner = new(
        "learner", "999900000001", "Halimbawa", "Invented", null, null, Sex.Female, new DateOnly(2014, 1, 1));

    public static readonly TermAttendance[] FullAttendance =
        [new(1, 69, 68, 1, 0), new(2, 65, 65, 0, 2), new(3, 67, 66, 1, 1)];

    public static Section Section(int grade) =>
        new("section", "Sampaguita", new GradeLevel(grade), new SchoolYear(2027), "Gurong Kathang-isip");

    public static GradeLine Line(string area, params int?[] grades) => new(area, Marks(grades));

    public static GradeLine Part(string area, params int?[] grades) => new(area, Marks(grades), IsPart: true);

    public static NumericalCardInput Input(int throughTerm, params GradeLine[] lines) =>
        new(School, Learner, Section(7), throughTerm, lines, FullAttendance, SchoolHeadName: "Punong Kathang-isip");

    public static Answer<Card> Numerical(int throughTerm, params GradeLine[] lines) => ReportCards.Numerical(Policy(), Input(throughTerm, lines));

    public static DescriptiveRecord Rated(string area, string? narrative = "Reads short words.") => new(area, ["A", "B", "B"], "B", narrative);

    public static Answer<Card> Descriptive(int grade, params DescriptiveRecord[] lines) => ReportCards.Descriptive(
        Policy(grade), new DescriptiveCardInput(School, Learner, Section(grade), 3, lines, [new(1, 69, 69, 0, 0)]));

    public static List<string> TextsOf(DrawnForm form) =>
        [.. form.Workbook.Sheets.SelectMany(sheet => sheet.Rows).SelectMany(row => row.Cells).Select(cell => cell.DisplayText).Where(text => text.Length > 0)];

    public static CellContent At(DrawnForm form, string address) =>
        form.Workbook.Sheets[0].Rows.SelectMany(row => row.Cells).Single(cell => cell.At == CellAddress.Parse(address)).Content;
}

public class ReportCardTests
{
    [Fact]
    public void A_held_grade_is_a_blank_with_a_note_and_never_a_zero()
    {
        GradeLine held = new("Science", [new(1, 80), new(2, null, "A test is blank."), new(3, 82)]);
        Card card = CardSamples.Numerical(3, CardSamples.Line("English", 90, 90, 90), held).Value;

        card.Rows[1].Terms.Should().Equal("80", "", "82");
        card.Rows[1].Final.Should().BeEmpty();
        card.Rows[1].Remark.Should().BeEmpty();
        card.Notes.Should().Contain("Science, Term 2: no grade yet. A test is blank.");
        DrawnForm drawn = ReportCardForm.Draw(card);
        CardSamples.At(drawn, "C10").Should().Be(CellContent.Empty);
        CardSamples.TextsOf(drawn).Should().ContainSingle(text => text.StartsWith("Notes: ", StringComparison.Ordinal)).Which.Should().Contain("A test is blank.");
    }

    [Fact]
    public void A_held_term_leaves_the_general_average_and_the_promotion_blank_with_the_reason()
    {
        Card card = CardSamples.Numerical(3, CardSamples.Line("English", 90, 90, 90), CardSamples.Line("Science", 80, null, 82)).Value;

        card.GeneralAverage.Should().BeEmpty();
        card.Remark.Should().BeEmpty();
        card.Notes.Should().Contain("General average and promotion: not worked out yet, because there is no final grade for Science.");
        card.AverageResult.Should().BeNull();
        card.PromotionResult.Should().BeNull();
    }

    [Fact]
    public void The_card_works_out_every_result_from_its_own_term_grades()
    {
        Card card = CardSamples.Numerical(
            3,
            CardSamples.Line("English", 90, 90, 90),
            CardSamples.Line("MAPEH"),
            CardSamples.Part("Music and Arts", 80, 81, 82),
            CardSamples.Part("PE and Health", 90, 91, 92)).Value;

        card.Rows[1].Should().BeEquivalentTo(new CardRow("MAPEH", ["85", "86", "87"], "86", "Benchmarking", "Passed"));
        card.Rows[2].Final.Should().Be("81");
        card.Rows.Skip(2).Should().HaveCount(2).And.OnlyContain(row => row.Remark == "", "a part neither passes nor fails");
        card.GeneralAverage.Should().Be("88", "MAPEH counts once");
        card.Remark.Should().Be("Promoted");
        card.Notes.Should().BeEmpty();
    }

    [Fact]
    public void Lines_that_contradict_each_other_are_refused()
    {
        GradeLine[] parts = [CardSamples.Part("Music and Arts", 80, 81, 82), CardSamples.Part("PE and Health", 90, 91, 92)];

        CardSamples.Numerical(3, [CardSamples.Line("MAPEH", 70, 70, 70), .. parts]).Reasons.Single().Should().Contain("come from its parts");
        CardSamples.Numerical(3, parts).Reasons.Single().Should().Contain("not above it");
        CardSamples.Numerical(3, [CardSamples.Line("Science"), .. parts]).State.Should().Be(AnswerState.Refused);
        CardSamples.Numerical(3, CardSamples.Line("MAPEH"), parts[0], parts[1] with { RemedialClassMark = 80 }).State.Should().Be(AnswerState.Refused);
        CardSamples.Numerical(1, CardSamples.Line("Music", 80), CardSamples.Line("Arts", 80)).Reasons.Single().Should().Contain("part of MAPEH");
        CardSamples.Numerical(1, CardSamples.Line("Math", 80), CardSamples.Line("Mathematics", 80)).Reasons.Single().Should().Contain("same learning area");
    }

    [Fact]
    public void A_card_of_the_first_term_shows_nothing_of_the_later_terms()
    {
        Card card = CardSamples.Numerical(1, CardSamples.Line("English", 90, 85, 80)).Value;

        card.Rows.Should().ContainSingle().Which.Should().BeEquivalentTo(new CardRow("English", ["90", "", ""], "", "Advancing", ""));
        card.GeneralAverage.Should().BeEmpty();
        card.Remark.Should().BeEmpty();
        card.Attendance.Should().ContainSingle().Which.Term.Should().Be(1);
        card.Notes.Should().BeEmpty();
        CardSamples.Numerical(2, CardSamples.Line("MAPEH"), CardSamples.Part("Music and Arts", 80, 80, 80), CardSamples.Part("PE and Health", 90, 90, 90)).Value
            .Rows.Should().HaveCount(3).And.OnlyContain(row => row.Final == "" && row.Terms[2] == "");
        CardSamples.Numerical(2, CardSamples.Line("English", 90, null, 80)).Value.Rows[0].Descriptor.Should().BeEmpty("the latest term has no grade");
    }

    [Fact]
    public void The_title_says_it_is_not_the_official_form_and_the_card_is_signed()
    {
        List<string> texts = CardSamples.TextsOf(ReportCardForm.Draw(CardSamples.Numerical(3, CardSamples.Line("English", 90, 85, 74)).Value));

        texts.Should().Contain("Report card (school layout, not the official SF9)");
        texts.Should().Contain("This layout was made by the school system. DepEd has not approved it.");
        texts.Should().Contain(["Learner's Performance Report", "LRN: 999900000001", "Gurong Kathang-isip", "Punong Kathang-isip", "Class adviser", "School head"]);
        texts.Should().Contain(["83", "Benchmarking", "Passed", "201", "199", "Remark: Promoted"]);
        texts.Should().Contain(text => text.StartsWith("Parent or guardian:", StringComparison.Ordinal));
    }

    [Fact]
    public void The_floor_is_told_on_the_card()
    {
        TermMark floored = TermMark.From(1, FromInitial(41));
        Card card = CardSamples.Numerical(1, new GradeLine("English", [floored])).Value;

        card.Rows[0].Terms[0].Should().Be("60");
        card.Notes.Should().ContainSingle().Which.Should().Contain("60 is the lowest").And.Contain("English, Term 1");
    }

    [Theory]
    [InlineData(FloorPlace.PrintedCard)]
    [InlineData(FloorPlace.FinalGrade)]
    public void A_final_grade_raised_to_the_lowest_one_is_told_too(FloorPlace place)
    {
        GradingPolicy policy = Policy(choices: new(FloorPlace: place));
        Card card = ReportCards.Numerical(policy, CardSamples.Input(3, CardSamples.Line("English", 50, 50, 50))).Value;

        card.Rows[0].Terms[0].Should().Be(place == FloorPlace.PrintedCard ? "60" : "50");
        card.Rows[0].Final.Should().Be("60");
        card.Notes[0].Should().Contain("English, final grade");
    }

    [Fact]
    public void Staff_see_a_pass_that_rests_on_the_lowest_grade_before_the_card_goes_out()
    {
        Card card = CardSamples.Numerical(
            3,
            CardSamples.Line("English", 90, 90, 90),
            CardSamples.Line("MAPEH"),
            new GradeLine("Music and Arts", [.. new[] { 1, 2, 3 }.Select(term => TermMark.From(term, 50, Policy().Numerical!))], IsPart: true),
            CardSamples.Part("PE and Health", 90, 90, 90)).Value;

        card.Rows[1].Final.Should().Be("75");
        card.Notes.Should().ContainSingle().Which.Should().EndWith("It was used for Music and Arts, Term 1, 2, 3.");
        card.StaffNotes.Should().Contain(note => note.StartsWith("MAPEH: the final grade 75 would be 70 and fail", StringComparison.Ordinal));
        card.StaffNotes.Should().Contain(note => note.StartsWith("The promotion would be SummerRemedialClass", StringComparison.Ordinal));
        CardSamples.TextsOf(ReportCardForm.Draw(card)).Should().NotContain(text => text.Contains("SummerRemedialClass", StringComparison.Ordinal));
    }

    [Fact]
    public void Every_blank_has_its_own_note()
    {
        GradeLine halfYear = CardSamples.Line("Science", 80, 80) with { TermsTaught = [1, 2] };
        CardSamples.Numerical(3, halfYear).Value.Notes.Should().Equal("Science, Term 3: not taught this term.");
        CardSamples.Numerical(1, new GradeLine("Science", [])).Value.Notes.Should().Equal("Science, Term 1: not graded this term.");
        CardSamples.Numerical(1, new GradeLine("Science", [new(1, null)])).Value.Notes.Should().Equal("Science, Term 1: no grade yet.");
        CardSamples.Numerical(1, CardSamples.Line("MAPEH"), CardSamples.Part("Music and Arts", 80), CardSamples.Part("PE and Health", new int?[] { null })).Value
            .Notes.Should().Contain("MAPEH: Term 1 has no grade yet for PE and Health.");

        NumericalCardInput noAttendance = CardSamples.Input(3, CardSamples.Line("English", 90, 90, 90)) with { Attendance = [new(1, 69, null, null, null)] };
        ReportCards.Numerical(Policy(), noAttendance).Value.Notes.Should().Equal("Attendance is not complete, so the limit of absences was not checked.");

        NumericalCardInput noUnits = CardSamples.Input(3, CardSamples.Line("Entrepreneurship", 90, 90, 90)) with { Section = CardSamples.Section(11) };
        Card senior = ReportCards.Numerical(Policy(11), noUnits).Value;
        senior.GeneralAverage.Should().BeEmpty();
        senior.Notes.Should().ContainSingle().Which.Should().StartWith("General average: not worked out.").And.Contain("units");
    }

    [Fact]
    public void A_grade_from_another_school_has_a_star_and_is_printed_as_it_was_given()
    {
        TermMark outside = TermMark.From(new OutsideGrade("Invented School", 1, 55, "Card of term 1"));
        Card card = CardSamples.Numerical(3, new GradeLine("English", [outside, new(2, 80), new(3, 81)])).Value;

        card.Rows[0].Terms.Should().Equal("55*", "80", "81");
        card.Rows[0].Final.Should().Be("72");
        card.Notes.Should().Equal("* Grade given by another school, printed as it was given: English, Term 1 (Invented School).");
    }

    [Fact]
    public void Attendance_that_is_not_recorded_is_blank_and_one_that_cannot_be_is_refused()
    {
        NumericalCardInput input = CardSamples.Input(3, CardSamples.Line("English", 90, 90, 90)) with { Attendance = [new(1, 69, null, 1, null)] };
        DrawnForm drawn = ReportCardForm.Draw(ReportCards.Numerical(Policy(), input).Value);

        BoundCell[] attendance = [.. drawn.BoundCells.Where(cell => cell.At.Row is >= 28 and <= 31)];
        attendance.Should().HaveCount(16);
        attendance.Where(cell => cell.Content is NumberContent).Select(cell => cell.At.ToString()).Should().Equal("B28", "B30");

        foreach (TermAttendance wrong in new TermAttendance[] { new(1, 69, 69, 1, 0), new(1, 69, -1, 0, 0), new(4, 69, 69, 0, 0) })
        {
            ReportCards.Numerical(Policy(), input with { Attendance = [wrong] }).State.Should().Be(AnswerState.Refused);
        }

        ReportCards.Numerical(Policy(), input with { Attendance = [new(1, 69, 69, 0, 0), new(1, 69, 69, 0, 0)] }).State.Should().Be(AnswerState.Refused);
    }

    [Fact]
    public void The_early_grades_get_ratings_and_words_and_no_numbers()
    {
        Card card = CardSamples.Descriptive(1, CardSamples.Rated("Area 1"), CardSamples.Rated("Area 2")).Value;
        DrawnForm drawn = ReportCardForm.Draw(card);

        card.ReportName.Should().Be("Learner's Progress Report");
        card.GeneralAverage.Should().BeEmpty();
        card.Rows.Should().HaveCount(2).And.OnlyContain(row => row.Terms.SequenceEqual(new[] { "A", "B", "B" }) && row.Final == "B");
        CardSamples.TextsOf(drawn).Should().NotContain("General average").And.NotContain("Remark").And.Contain("Reads short words.");
        CardSamples.TextsOf(ReportCardForm.Draw(CardSamples.Descriptive(0, new DescriptiveRecord("Domain", ["CO", "DV", "BG"], "DV")).Value))
            .Should().Contain(["Developmental domain", "CO", "DV", "BG"]);
        ReportCards.Descriptive(Policy(7), new(CardSamples.School, CardSamples.Learner, CardSamples.Section(7), 1, [], [])).State.Should().Be(AnswerState.Refused);
        CardSamples.Descriptive(1, CardSamples.Rated("English"), CardSamples.Rated("english")).State.Should().Be(AnswerState.Refused);
    }

    [Fact]
    public void A_rating_that_is_missing_is_blank_and_told()
    {
        Card card = CardSamples.Descriptive(1, new DescriptiveRecord("Makabansa", ["A", null, "B"])).Value;

        card.Rows[0].Terms.Should().Equal("A", "", "B");
        card.Rows[0].Final.Should().BeEmpty();
        card.Notes.Should().Equal("Makabansa, Term 2: no rating yet.", "Makabansa: no year-end rating yet.");
    }

    [Fact]
    public void A_section_of_another_grade_or_year_is_refused() =>
        ReportCards.Numerical(Policy(8), CardSamples.Input(1, CardSamples.Line("English", 80))).State.Should().Be(AnswerState.Refused);
}

public class ReportCardRemarkTests
{
    private static readonly DateOnly Day = new(2028, 3, 20);

    private static NumericalCardInput Failing(int failed) => CardSamples.Input(
        3, [CardSamples.Line("Filipino", 80, 80, 80), .. new[] { "English", "Mathematics", "Science" }.Take(failed).Select(area => CardSamples.Line(area, 70, 70, 70))]);

    private static Answer<Card> Of(NumericalCardInput input) => ReportCards.Numerical(Policy(), input);

    [Fact]
    public void The_remark_names_the_areas_that_are_still_to_be_passed()
    {
        Of(Failing(0)).Value.Remark.Should().Be("Promoted");
        Of(Failing(2)).Value.Remark.Should().Be("For the Summer Remedial Class: English, Mathematics");

        NumericalCardInput input = Failing(2);
        Card after = Of(input with
        {
            Lines = [input.Lines[0], input.Lines[1] with { RemedialClassMark = 90 }, input.Lines[2] with { RemedialClassMark = 75 }],
        }).Value;
        after.Remark.Should().Be("Conditionally promoted. Back subjects: Mathematics");
        after.Notes.Should().Contain("English: final grade 70, Summer Remedial Class 90, new final grade 80. Passed.");
        after.Notes.Should().Contain("Mathematics: final grade 70, Summer Remedial Class 75, new final grade 73. Did not pass.");
    }

    [Fact]
    public void A_retention_waits_for_the_school_head()
    {
        SchoolHeadDecision retained = new(PromotionOutcome.Retained, "Invented reason", Day);
        NumericalCardInput failed = Failing(3) with { Section = CardSamples.Section(3) };
        Answer<Card> GradeThree(NumericalCardInput input) => ReportCards.Numerical(Policy(3), input);

        Of(Failing(3)).Value.Remark.Should().Be("Retained", "Grade 7 needs no other decision");
        GradeThree(failed).Value.Remark.Should().Be("For the school head to decide");
        GradeThree(failed with { Decision = retained }).Value.Remark.Should().Be("Retained, by decision of the school head on 2028-03-20");
        GradeThree(failed with { Decision = retained with { Reason = " " } }).State.Should().Be(AnswerState.Refused);
        GradeThree(failed with { Decision = retained, Lines = failed.Lines.Take(1).ToList() }).State.Should().Be(AnswerState.Refused, "the grades say promoted");
        GradeThree(failed with { Decision = retained, Lines = [.. failed.Lines, CardSamples.Line("Makabansa", 80, null, 80)] }).State.Should().Be(AnswerState.Refused);
    }

    [Fact]
    public void Absences_over_the_limit_reach_the_card()
    {
        NumericalCardInput absent = Failing(0) with { Attendance = [new(1, 70, 40, 30, 0), new(2, 65, 45, 20, 0), new(3, 65, 65, 0, 0)] };
        AbsenceDecision noCredit = new(false, "Invented reason", null, Day);
        SchoolHeadDecision promoted = new(PromotionOutcome.Promoted, "Invented reason", Day);

        Of(absent).Value.Remark.Should().Be("For the school head to decide");
        Of(absent).Value.StaffNotes.Should().Contain(note => note.Contains("absent for more than 20%", StringComparison.Ordinal));
        Of(absent with { AbsenceDecision = noCredit }).Value.PromotionResult!.Outcome.Should().Be(PromotionOutcome.Retained);
        Of(absent with { AbsenceDecision = new(true, "Invented reason", "Letter", Day) }).Value.Remark.Should().Be("Promoted");
        Of(absent with { Decision = promoted }).State.Should().Be(AnswerState.Refused, "the absences come first");
        Of(absent with { AbsenceDecision = noCredit, Attendance = [] }).State.Should().Be(AnswerState.Refused);
    }
}

/// <summary>Nothing that was written may be missing on paper.</summary>
public class ReportCardFittingTests
{
    private const double SpaceBetweenMargins = 841.9 - (0.8 * 72);

    private static string Words(int length) =>
        string.Join(" ", Enumerable.Range(1, length).Select(i => $"salita{i}"))[..length].TrimEnd();

    private static string Plain(string text) => text.Replace("\n", "", StringComparison.Ordinal).Replace(" ", "", StringComparison.Ordinal);

    private static string AllText(DrawnForm form) => Plain(string.Concat(CardSamples.TextsOf(form)));

    private static void AssertFits(DrawnForm form)
    {
        form.Problems.Should().BeEmpty();
        SheetModel sheet = form.Workbook.Sheets[0];
        sheet.Page.Paper.Should().Be(PaperSize.A4);
        sheet.Rows.Should().NotBeEmpty();
        sheet.Rows.Sum(row => row.Height!.Value).Should().BeLessThanOrEqualTo(SpaceBetweenMargins * 1.03, "the wider descriptive card prints a little smaller");
        form.Workbook.Sheets.SelectMany(s => s.Rows).SelectMany(row => row.Cells)
            .Where(cell => cell.Content is TextContent).Should().NotBeEmpty().And.OnlyContain(cell => (cell.Style.FontSize ?? 10) >= 8);
        XlsxWriter.Write(form.Workbook).Should().NotBeEmpty();
    }

    [Fact]
    public void Full_cards_take_one_page()
    {
        GradeLine[] lines = [.. Enumerable.Range(1, ReportCards.MostGradeRows).Select(i => CardSamples.Line($"Learning area {i}", 80, 81, 82))];
        DescriptiveRecord[] rated = [.. Enumerable.Range(1, ReportCards.MostRatingRows).Select(i => CardSamples.Rated($"Area {i}"))];
        DrawnForm[] forms = [ReportCardForm.Draw(CardSamples.Numerical(3, lines).Value), ReportCardForm.Draw(CardSamples.Descriptive(1, rated).Value)];

        foreach (DrawnForm form in forms)
        {
            form.Workbook.Sheets.Should().ContainSingle();
            AssertFits(form);
        }

        CardSamples.Numerical(3, [.. lines, CardSamples.Line("One more", 80, 80, 80)]).State.Should().Be(AnswerState.Refused);
    }

    [Fact]
    public void One_long_narrative_makes_its_row_taller()
    {
        string narrative = Words(1000);
        DrawnForm form = ReportCardForm.Draw(CardSamples.Descriptive(1, CardSamples.Rated("Makabansa", narrative), CardSamples.Rated("English")).Value);

        form.Workbook.Sheets.Should().ContainSingle();
        AssertFits(form);
        AllText(form).Should().Contain(Plain(narrative));
        form.Workbook.Sheets[0].Rows.Single(row => row.Number == 9).Height.Should().BeGreaterThan(150).And.BeGreaterThan(form.Workbook.Sheets[0].Rows.Single(row => row.Number == 10).Height!.Value * 3);
    }

    [Fact]
    public void Narratives_that_do_not_fit_go_on_to_a_second_sheet()
    {
        string[] narratives = [.. Enumerable.Range(1, 9).Select(i => $"Simula{i} {Words(900 + (i * 20))} wakas{i}")];
        DrawnForm form = ReportCardForm.Draw(CardSamples.Descriptive(1, [.. narratives.Select((text, i) => CardSamples.Rated($"Area {i + 1}", text))]).Value);

        AssertFits(form);
        SheetModel second = form.Workbook.Sheets.Should().HaveCount(2).And.Subject.Last();
        string all = AllText(form);
        all.Should().ContainAll(narratives.Select(Plain));
        CardSamples.TextsOf(form).Should().Contain("See the next page.");
        CardSamples.At(form, "F17").Should().Be(CellContent.Text("See the next page."), "the longest one moves first");
        List<string> onSecond = [.. second.Rows.SelectMany(row => row.Cells).Select(cell => cell.DisplayText)];
        onSecond.Should().Contain("Area 9").And.Contain(text => text.Contains("LRN 999900000001", StringComparison.Ordinal));
        onSecond.IndexOf("Area 8").Should().BePositive().And.BeLessThan(onSecond.IndexOf("Area 9"), "they keep the order of the card");
        second.Rows.Should().OnlyContain(row => row.Height < 40, "a page may then end after any line");
    }

    [Fact]
    public void Long_names_areas_remarks_notes_and_comments_are_all_there()
    {
        string[] areas = [.. Enumerable.Range(1, 12).Select(i => $"Napakahabang pangalan ng asignaturang kathang-isip bilang {i} para sa pagsubok")];
        GradeLine[] lines = [.. areas.Select((area, i) => CardSamples.Line(area, 70 + (i < 2 ? 0 : 10), 70 + (i < 2 ? 0 : 10), i % 4 == 3 ? null : 75))];
        NumericalCardInput input = CardSamples.Input(3, lines) with
        {
            Learner = CardSamples.Learner with { LastName = Words(120), FirstName = "Napakahabang Pangalan Niya", MiddleName = "Gitnang Kathang-isip" },
            School = CardSamples.School with { Name = "Paaralang " + Words(130) },
            Section = CardSamples.Section(7) with { Name = "Pangkat " + Words(90), AdviserName = "Gurong " + Words(80) },
            SchoolHeadName = "Punong " + Words(80),
            Comment = "Puna " + Words(2500),
        };
        Card card = ReportCards.Numerical(Policy(), input).Value;
        DrawnForm form = ReportCardForm.Draw(card);

        AssertFits(form);
        AllText(form).Should().ContainAll(areas.Select(Plain));
        AllText(form).Should().ContainAll(card.Notes.Select(Plain));
        AllText(form).Should().ContainAll(new[]
        {
            input.Learner.LastName, input.School.Name, input.Section.Name, input.Section.AdviserName, input.SchoolHeadName, input.Comment,
        }.Select(text => Plain(text!)));

        Card remark = ReportCards.Numerical(Policy(), CardSamples.Input(3, [.. areas.Take(2).Select(area => CardSamples.Line(area, 70, 70, 70)), CardSamples.Line("English", 80, 80, 80)])).Value;
        SheetModel sheet = ReportCardForm.Draw(remark).Workbook.Sheets[0];
        RowModel row = sheet.Rows.Single(row => row.Cells.Any(cell => cell.DisplayText.StartsWith("Remark: For", StringComparison.Ordinal)));
        row.Height.Should().BeGreaterThan(24, "the remark takes two lines");
        row.Cells[0].Style.Wrap.Should().BeTrue();
    }

    [Fact]
    public void Every_note_is_printed_however_many_there_are()
    {
        Card card = CardSamples.Numerical(1, [.. Enumerable.Range(1, 16).Select(i => new GradeLine($"Asignatura {i}", [new(1, null, "A test is blank.")]))]).Value;
        DrawnForm form = ReportCardForm.Draw(card);

        card.Notes.Should().HaveCount(16);
        AssertFits(form);
        AllText(form).Should().ContainAll(card.Notes.Select(Plain));
    }

    [Fact]
    public void A_name_that_no_page_can_hold_is_reported()
    {
        NumericalCardInput input = CardSamples.Input(3, CardSamples.Line("English", 90, 90, 90)) with { School = CardSamples.School with { Name = Words(12000) } };

        ReportCardForm.Draw(ReportCards.Numerical(Policy(), input).Value).Problems.Should().ContainSingle()
            .Which.Should().Be(new DrawProblem(DrawProblemKind.DoesNotFit, "Report card", "A3", "the page"));
    }

    [Fact]
    public void Text_gets_smaller_before_anything_leaves_the_page()
    {
        GradeLine[] lines = [.. Enumerable.Range(1, 16).Select(i => CardSamples.Line($"Mahabang pangalan ng asignatura {i}", 80, 81, 82))];
        DrawnForm form = ReportCardForm.Draw(CardSamples.Numerical(3, lines).Value);

        form.Workbook.Sheets.Should().ContainSingle();
        CardSamples.TextsOf(form).Should().Contain("Mahabang pangalan ng asignatura 16");
        AssertFits(form);
    }
}
