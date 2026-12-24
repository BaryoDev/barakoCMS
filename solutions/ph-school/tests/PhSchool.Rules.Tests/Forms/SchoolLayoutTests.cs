using FluentAssertions;
using PhSchool.Rules.Forms;
using PhSchool.Rules.Forms.Attendance;
using PhSchool.Rules.Forms.Blanks;
using PhSchool.Rules.Forms.Workbooks;
using PhSchool.Rules.Model;
using Xunit;

namespace PhSchool.Rules.Tests.Forms;

/// <summary>
/// The school's own layouts for forms whose official blank for Kindergarten to Grade 10 nobody has seen. What stands
/// in which cell is pinned as for the official blanks, and the lists are written again in the same way.
/// </summary>
public sealed class SchoolLayoutTests
{
    private const string OwnLayout = "The school's own layout, not the official DepEd form. DepEd has not checked it.";

    private static readonly Dictionary<string, FormObject> Samples = new()
    {
        ["sf1"] = SampleSchoolData.Sf1(),
        ["sf2"] = SampleSchoolData.Sf2(),
        ["sf3"] = SampleSchoolData.Sf3(),
        ["sf4"] = SampleSchoolData.Sf4(),
        ["sf7"] = SampleSchoolData.Sf7(),
    };

    public static TheoryData<string> Names => [.. Samples.Keys];

    [Fact]
    public void Every_layout_in_the_folder_is_tested() =>
        Directory.GetFiles(BlankMapFiles.LayoutFolder, "*.json").Select(Path.GetFileNameWithoutExtension).Should().BeEquivalentTo(Samples.Keys);

    [Theory]
    [MemberData(nameof(Names))]
    public void Each_page_says_that_it_is_not_the_official_form_and_the_layout_says_what_is_open(string name)
    {
        FormLayout layout = Layout(name);

        layout.ComparedWithOfficialBlank.Should().BeFalse();
        layout.Source.Status.Should().Be(RuleStatus.Assumption);
        layout.Open.Should().NotBeEmpty();
        layout.Title.Should().Contain("not the official");
        layout.Sheets.Should().NotBeEmpty();
        layout.Sheets.Should().OnlyContain(sheet => sheet.Cells.Any(cell => cell.Text == OwnLayout && cell.On == PagePart.Every));
    }

    [Theory]
    [MemberData(nameof(Names))]
    public void A_full_page_of_values_has_a_place_for_each_and_every_value_fits(string name) =>
        FormDrawer.DrawAndReportTheRest(Layout(name), Samples[name]).Problems.Should().BeEmpty();

    [Theory]
    [MemberData(nameof(Names))]
    public void Every_value_comes_out_in_the_cell_that_was_checked_against_its_heading(string name)
    {
        IReadOnlyList<(string Place, string Binding)> lines = Pins.Of(Layout(name), Samples[name]);
        WorkbookContents drawn = WorkbookContents.Read(XlsxWriter.Write(FormDrawer.Draw(Layout(name), Samples[name]).Workbook));
        HashSet<(string, CellAddress)> values = [.. FormDrawer.Draw(Layout(name), Samples[name]).BoundCells.Select(cell => (cell.Sheet, cell.DrawnAt))];
        string[] found = [.. lines.Select(line => $"{line.Place}\t{line.Binding}\t{Pins.Label(drawn, line.Place, (sheet, at) => values.Contains((sheet, at)))}")];
        string file = Path.Combine(BlankMapFiles.PinFolder, name + "-school.tsv");
        if (Environment.GetEnvironmentVariable("PHSCHOOL_WRITE_PINS") == "1")
        {
            File.WriteAllLines(file, found);
        }

        found.Should().NotBeEmpty();
        found.Should().Equal(File.ReadAllLines(file));
    }

    [Theory]
    [MemberData(nameof(Names))]
    public void A_full_page_fits_on_its_paper(string name)
    {
        foreach (SheetModel sheet in FormDrawer.Draw(Layout(name), Samples[name]).Workbook.Sheets)
        {
            // A character is 7 dots wide at 96 dots to the inch. The sheet is made smaller until it fits the width.
            (double across, double down) = sheet.Page.Orientation == PageOrientation.Landscape ? (13, 8.5) : (8.5, 13.0);
            double wide = sheet.Columns.Sum(column => (column.To - column.From + 1) * column.Width) * 7 / 96;
            double scale = Math.Min(1, (across - sheet.Page.Margins.Left - sheet.Page.Margins.Right) / wide);

            sheet.Page.Paper.Should().Be(PaperSize.Folio);
            sheet.PageBreaksAfterRows.Should().BeEmpty();
            (sheet.Rows.Sum(row => row.Height ?? sheet.DefaultRowHeight!.Value) / 72 * scale).Should().BeLessThan(down - sheet.Page.Margins.Top - sheet.Page.Margins.Bottom);
            scale.Should().BeGreaterThan(0.7);
        }
    }

    // Invented, and as long as names in a real class are: two surnames, three given names, an extension.
    public static TheoryData<string> LongNames =>
    [
        "DELOS SANTOS, JOHN CARLO, MANGUBAT",
        "DELA HALIMBAWA-KATHANG, MARIA CRISTINA ANGELICA, SUBOKAN",
        "KATHANG-SUBOK, JUAN MIGUEL ANTONIO, III, DE LOS HALIMBAWA",
        "PAGSUSUBOKAN, MA. IMMACULADA CONCEPCION, DELA CRUZ-SUBOK",
    ];

    [Theory]
    [MemberData(nameof(LongNames))]
    public void A_long_name_is_printed_whole_on_every_form_that_lists_people(string name)
    {
        List<string> cut = [];
        int places = 0;
        foreach ((string form, SheetLayout sheet, BlockLayout block) in Samples.Keys.SelectMany(form => Layout(form).Sheets.SelectMany(sheet => sheet.Blocks.Select(block => (form, sheet, block)))))
        {
            foreach (CellLayout cell in block.Cells.Where(cell => cell.Bind is "name" or "father" or "mother" or "guardian.name"))
            {
                places++;
                CellAddress at = CellAddress.Parse(cell.At);
                double wide = sheet.Columns.Single(column => At(column.Columns.Split(':')[0]) <= at.Column && at.Column <= At(column.Columns.Split(':')[^1])).Width;
                CellRange whole = block.Merges.Select(CellRange.Parse).FirstOrDefault(merge => merge.Contains(at), new CellRange(at, at));
                double high = (whole.To.Row - at.Row + 1) * sheet.Rows.Single(row => row.Row == block.FirstRow).Height!.Value;
                double size = cell.Style!.EndsWith("fine") ? 7 : 8;

                // Excel keeps five of the dots of a column free, and a dot is three quarters of a point.
                int lines = Lines(name, ((wide * 7) - 5) * 0.75 / size);
                if (lines * size * 1.15 > high || cell.Fits < name.Length)
                {
                    cut.Add($"{form} {cell.At} needs {lines} lines in {high} points");
                }
            }
        }

        places.Should().BeGreaterThan(6);
        cut.Should().BeEmpty();
    }

    private static int At(string column) => CellAddress.Parse(column + "1").Column;

    /// <summary>How many lines Arial takes for capitals, broken between words. The room is in widths of the font size.</summary>
    private static int Lines(string text, double room)
    {
        static double Width(string word) => word.Sum(letter => letter switch
        {
            'I' or ' ' or ',' or '.' => 0.278, '-' => 0.333, 'J' => 0.5, 'L' => 0.556, 'F' or 'T' or 'Z' => 0.611, 'M' => 0.833, 'W' => 0.944,
            'A' or 'B' or 'E' or 'K' or 'P' or 'S' or 'V' or 'X' or 'Y' => 0.667, _ => 0.778,
        });
        int lines = 1;
        double used = 0;
        foreach (string word in text.Split(' '))
        {
            if (used > 0 && used + Width(word) > room)
            {
                lines++;
                used = 0;
            }

            used += Width(word + " ");
        }

        return lines;
    }

    [Fact]
    public void Every_mark_on_the_attendance_report_is_in_its_key()
    {
        DateOnly monday = new(2027, 9, 6);
        RegisteredLearner learner = new("subok", Sex.Male, monday.AddDays(1), monday.AddDays(3), [new(monday.AddDays(2), AttendanceMark.Absent), new(monday.AddDays(3), AttendanceMark.Tardy)]);

        Enumerable.Range(0, 5).Select(day => AttendanceCodes.For(learner, monday.AddDays(day))).Should().Equal("N", null, "x", null, "N");
        Layout("sf2").Sheets.Single().Cells.Should().ContainSingle(cell => cell.Text != null && cell.Text.StartsWith("Codes: ")).Which.Text.Should()
            .Contain("blank is present").And.Contain($"{AttendanceCodes.Absent} is absent").And.Contain($"{AttendanceCodes.NotEnrolled} is not enrolled on that day");
    }

    [Theory]
    [InlineData("sf2", "registered learners as of the end of the month / enrolment as of the first Friday of the school year x 100")]
    [InlineData("sf2", "Average daily attendance = total daily attendance / number of school days")]
    [InlineData("sf2", "average daily attendance / registered learners as of the end of the month x 100")]
    [InlineData("sf2", "I certify that this report is true and correct:")]
    [InlineData("sf2", "f.a death, f.b transferred to a school abroad, f.c transferred to an international school, f.d transferred to ALS")]
    [InlineData("sf7", "the name of the school or office")]
    [InlineData("sf7", "the ethnicity")]
    [InlineData("sf7", "the teaching minutes in a week")]
    public void The_layout_asks_for_what_the_official_senior_high_school_form_prints(string name, string words) =>
        Layout(name).Sheets.SelectMany(sheet => sheet.Cells).Should().Contain(cell => cell.Text != null && cell.Text.Contains(words));

    [Fact]
    public void A_larger_class_goes_on_to_a_second_page_and_the_totals_come_once()
    {
        DrawnForm form = FormDrawer.DrawAndReportTheRest(Layout("sf1"), SampleSchoolData.Sf1(14, 5));

        form.Problems.Should().BeEmpty();
        form.Workbook.Sheets.Single().PageBreaksAfterRows.Should().ContainSingle();
        form.BoundCells.Where(cell => cell.Content is TextContent { Value: "999900000013" }).Should().ContainSingle(cell => cell.Page == 2);
        form.BoundCells.Where(cell => cell.Content is TextContent { Value: "999900000501" }).Should().ContainSingle(cell => cell.Page == 1);
        form.Workbook.Sheets.Single().Rows.SelectMany(row => row.Cells).Where(cell => cell.DisplayText == "Combined").Should().ContainSingle();
        form.Workbook.Sheets.Single().Rows.SelectMany(row => row.Cells).Where(cell => cell.DisplayText == OwnLayout).Should().HaveCount(2);
    }

    [Fact]
    public void What_the_form_has_no_row_or_no_box_for_is_reported()
    {
        FormObject data = FormData.Object([.. SampleSchoolData.Sf7().Fields.Select(field => (field.Key, field.Value)), ("semester", FormData.Text("First"))]);
        FormList items = (FormList)data.Fields["teachingItems"];
        FormObject longer = FormData.Object([.. data.Fields.Select(field => (field.Key, field.Key == "teachingItems" ? FormData.List([.. items.Items, items.Items[0]]) : field.Value))]);

        FormDrawer.DrawAndReportTheRest(Layout("sf7"), longer).Problems.Select(problem => (problem.Kind, problem.Path)).Should()
            .BeEquivalentTo([(DrawProblemKind.TooManyItems, "teachingItems"), (DrawProblemKind.NoBox, "semester")]);
    }

    /// <summary>So that only a map is needed when the official blank arrives.</summary>
    [Theory]
    [InlineData("sf1", "boys.*.motherTongue boys.*.ethnicGroup boys.*.learningModality girls.*.motherTongue girls.*.ethnicGroup girls.*.learningModality registered.schoolYearBegins.male registered.schoolYearBegins.female registered.schoolYearBegins.total registered.schoolYearEnds.male registered.schoolYearEnds.female registered.schoolYearEnds.total schoolYearBegins schoolYearEnds")]
    [InlineData("sf2", "")]
    [InlineData("sf3", "")]
    [InlineData("sf7", "personnel.*.assignments.*.subject personnel.*.assignments.*.sections personnel.*.assignments.*.days personnel.*.assignments.*.from personnel.*.assignments.*.to personnel.*.assignments.*.minutesPerWeek")]
    public void A_value_has_the_name_it_has_on_the_official_senior_high_school_form(string name, string only)
    {
        string[] own = [.. Paths(Layout(name).Sheets.Select(sheet => (sheet.Cells, sheet.Blocks)))];
        string[] official = [.. Paths(BlankMapFiles.Map(name + "-shs").Sheets.Select(sheet => (sheet.Cells, sheet.Blocks))), .. Paths(BlankMapFiles.Map(name + "-shs").Repeats.Select(repeat => (repeat.Cells, (IReadOnlyList<BlockLayout>)[])), "personnel.*.")];

        own.Should().NotBeEmpty();
        own.Except(official).Should().BeEquivalentTo(only.Split(' ', StringSplitOptions.RemoveEmptyEntries));
    }

    private static FormLayout Layout(string name) => FormLayout.Parse(File.ReadAllText(Path.Combine(BlankMapFiles.LayoutFolder, name + ".json")));

    private static IEnumerable<string> Paths(IEnumerable<(IReadOnlyList<CellLayout> Cells, IReadOnlyList<BlockLayout> Blocks)> sheets, string under = "")
    {
        static IEnumerable<string> Of(CellLayout cell) => cell.Bind is not null ? [cell.Bind] : (cell.Template ?? "").Split('{').Skip(1).Select(part => part.Split('}')[0]);
        return sheets.SelectMany(sheet => sheet.Cells.SelectMany(Of).Select(path => under + path)
                .Concat(sheet.Blocks.SelectMany(block => block.Cells.SelectMany(Of).Where(path => path[0] != '#').Select(path => $"{block.List}.*.{path}"))))
            .Where(path => !path.Contains('#'))
            .Select(path => string.Join('.', path.Split('.').Select(step => step.All(char.IsAsciiDigit) ? "*" : step))).Distinct();
    }
}
