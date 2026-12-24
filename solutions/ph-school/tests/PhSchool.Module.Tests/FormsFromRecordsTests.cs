using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using barakoCMS.Models;
using FluentAssertions;
using PhSchool.Module.ContentTypes;
using PhSchool.Module.Forms;
using PhSchool.Rules.Forms;
using PhSchool.Rules.Forms.Workbooks;
using Xunit;
using static PhSchool.Module.Tests.TestSchool;

namespace PhSchool.Module.Tests;

/// <summary>
/// Every form through the endpoints, once on a made-up blank and once on the official one. The official blanks
/// are not in the repository, so that half is skipped where PHSCHOOL_BLANKS names no folder with them.
/// </summary>
[Collection(nameof(SchoolCollection))]
public class FormsFromRecordsTests(SchoolHost host)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SF2_counts_a_month_of_attendance(bool official)
    {
        var blank = Blank("sf2-shs", official);
        var school = await SchoolAsync();
        var section = await school.AddSectionAsync("Sample Yakal", school.Teacher, grade: 11);
        var (boy, _) = await MemberAsync(school, "Alpa", "male", section, 11);
        var (girl, _) = await MemberAsync(school, "Beta", "female", section, 11);
        var (left, _) = await MemberAsync(school, "Umalis", "female", section, 11);
        foreach (var (who, day, mark) in new[]
        {
            (boy, "2027-07-01", "present"), (boy, "2027-07-02", "absent"), (boy, "2027-07-05", "present"), (boy, "2027-07-06", "present"),
            (girl, "2027-07-01", "late"), (girl, "2027-07-02", "present"), (girl, "2027-07-05", "present"),
            (left, "2027-07-01", "present"), (left, "2027-07-02", "present"), (left, "2027-07-05", "absent"), (boy, "2027-08-02", "absent"),
        })
        {
            await school.AddAsync(school.Teacher, SchoolTypes.AttendanceDay, new { Enrolment = who, Section = section, Day = day, Mark = mark });
        }

        await ShouldBeAsync(await StepAsync(school.Registrar, left, "TransferredOut", "2027-07-05", "Sample reason"), HttpStatusCode.OK);

        var (at, check) = await FillAsync(school, "sf2-shs", $"sectionId={section}&month=2027-07", blank);

        // The first column is Monday 28 June, so Thursday 1 July is the fourth. A blank day is a day present.
        at.Should().Contain(new Dictionary<string, string>
        {
            ["F3"] = "Sample School of Kathang-isip", ["AH5"] = "11", ["F7"] = "Sample Yakal", ["AV7"] = "July 2027", ["AU61"] = "4",
            ["J10"] = "1", ["K10"] = "2", ["L10"] = "3", ["M10"] = "5", ["O10"] = "6",
            ["C12"] = "Alpa, Subok", ["K12"] = "x", ["AR12"] = "1", ["AT12"] = "0", ["C30"] = "Beta, Subok", ["AT30"] = "1", ["C31"] = "Umalis, Subok", ["M31"] = "x",
            ["AV31"] = "Transferred out, last day 2027-07-05",
            ["J29"] = "1", ["K29"] = "0", ["M29"] = "1", ["O29"] = "1", ["J57"] = "2", ["K57"] = "2", ["M57"] = "1", ["O57"] = "1", ["K58"] = "2", ["O31"] = "N",
            // Three days in four, and six in four, over the four school days of the month.
            ["AW64"] = "1", ["AX64"] = "1", ["AY64"] = "2", ["AW66"] = "0.75", ["AX66"] = "1.5", ["AY66"] = "2.25", ["AW67"] = "75", ["AY67"] = "112.5",
            ["AX70"] = "0", ["AX71"] = "1", ["AW71"] = "0",
        });
        at.Should().NotContainKeys("F10", "J12", "M12", "J30", "L29", "AW62", "AW68", "F5");
        Reasons(check).Should().Contain(r => r.StartsWith("boys.days: Blank is how")).And.Contain(r => r.StartsWith("semester:")).And.Contain(r => r.StartsWith("summary.enrolment:"));
        Notes(check).Should().Contain(n => n.StartsWith("1 mark(s) are missing")).And.Contain(n => n.StartsWith("Tardy days")).And.Contain(n => n.StartsWith("For a learner who came from or went to another school"));
        foreach (var month in new[] { "", "2027-13", "July" })
        {
            await ShouldBeAsync(await SendAsync(school.Registrar, $"sf2-shs/fill?sectionId={section}&month={month}", blank), HttpStatusCode.BadRequest, month);
        }
    }

    [Fact]
    public async Task SF2_says_who_came_within_the_month_and_what_an_enrolment_does_not_hold()
    {
        var blank = Blank("sf2-shs", false);
        var school = await SchoolAsync();
        var section = await school.AddSectionAsync("Sample Yakal", school.Teacher, grade: 11);
        var (first, _) = await MemberAsync(school, "Alpa", "male", section, 11);
        foreach (var (lastName, origin, on) in new[] { ("Bago", "transferred-in", "2027-07-05"), ("Kasunod", "continuing", "2027-07-06"), ("Maaga", "transferred-in", "2027-07-01") })
        {
            var data = school.ApplicationData((await PersonAsync(school, lastName, "male")), section, 11);
            data["Origin"] = origin;
            var enrolment = await school.AddAsync(school.Registrar, SchoolTypes.Enrolment, data);
            await school.AddAsync(school.Cashier, SchoolTypes.LedgerEntry, Entry(enrolment, "charge", 1000.50m));
            await ShouldBeAsync(await StepAsync(school.Registrar, enrolment, "Assessed", "2027-06-10"), HttpStatusCode.OK);
            await ShouldBeAsync(await StepAsync(school.Registrar, enrolment, "Enrolled", on), HttpStatusCode.OK);
        }

        foreach (var day in new[] { "2027-07-01", "2027-07-06" })
        {
            await school.AddAsync(school.Teacher, SchoolTypes.AttendanceDay, new { Enrolment = first, Section = section, Day = day, Mark = "present" });
        }

        var (at, check) = await FillAsync(school, "sf2-shs", $"sectionId={section}&month=2027-07", blank);

        at.Should().Contain(new Dictionary<string, string> { ["C13"] = "Bago, Subok", ["AV13"] = "Transferred in, first day 2027-07-05", ["C14"] = "Kasunod, Subok", ["AV14"] = "First day 2027-07-06" });
        at.Should().Contain(new Dictionary<string, string> { ["J13"] = "N", ["J14"] = "N" }).And.NotContainKeys("AV12", "AV15", "J12", "J15", "M14", "O13", "O14");
        Reasons(check).Should().Contain("boys.remarks: These learners neither came nor left within the month.");
        Notes(check).Should().Contain(n => n.Contains("the name of that school") && n.Contains("An enrolment holds neither"));
    }

    [Fact]
    public async Task SF2_has_a_learner_who_moved_in_both_sections_with_the_days_in_each()
    {
        var blank = Blank("sf2-shs", false);
        var school = await SchoolAsync();
        var from = await school.AddSectionAsync("Sample Yakal", school.Teacher, grade: 11);
        var to = await school.AddSectionAsync("Sample Molave", school.Teacher, grade: 11);
        var (stays, _) = await MemberAsync(school, "Alpa", "male", from, 11);
        var (mover, _) = await MemberAsync(school, "Beta", "male", from, 11);
        var (other, _) = await MemberAsync(school, "Gamma", "male", to, 11);
        Task Mark(Guid who, Guid section, string day, string mark) =>
            school.AddAsync(school.Teacher, SchoolTypes.AttendanceDay, new { Enrolment = who, Section = section, Day = day, Mark = mark });
        foreach (var day in new[] { "2027-07-02", "2027-07-05", "2027-07-06" })
        {
            await Mark(stays, from, day, "present");
            await Mark(mover, from, day, day == "2027-07-02" ? "absent" : "present");
            await Mark(other, to, day, "present");
        }

        await ShouldBeAsync(await school.UpdateAsync(school.Registrar, mover, ("Section", to), ("MovedOn", "2027-07-06")), HttpStatusCode.OK);
        await Mark(mover, to, "2027-07-07", "absent");

        var (old, oldCheck) = await FillAsync(school, "sf2-shs", $"sectionId={from}&month=2027-07", blank);
        var (now, nowCheck) = await FillAsync(school, "sf2-shs", $"sectionId={to}&month=2027-07", blank);

        // The register counts the learner for 2 and 5 July here and for 6 and 7 July there, and at the end of the month only there.
        old.Should().Contain(new Dictionary<string, string>
        {
            ["C13"] = "Beta, Subok", ["K13"] = "x", ["O13"] = "N", ["AR13"] = "1", ["AV13"] = "Moved to another section, last day 2027-07-05",
            ["K29"] = "1", ["M29"] = "2", ["O29"] = "1", ["AW64"] = "1", ["AW70"] = "0", ["AW71"] = "0",
        }).And.NotContainKey("M13");
        now.Should().Contain(new Dictionary<string, string>
        {
            ["C12"] = "Beta, Subok", ["K12"] = "N", ["M12"] = "N", ["AR12"] = "1", ["AV12"] = "Moved from another section, first day 2027-07-06", ["C13"] = "Gamma, Subok",
            ["K29"] = "1", ["M29"] = "1", ["O29"] = "2", ["AW64"] = "2",
        }).And.NotContainKey("O12");
        Notes(oldCheck).Should().Contain(n => n.Contains("is listed in both")).And.Contain(n => n.StartsWith("1 mark(s) were made here"));
        Notes(nowCheck).Should().Contain(n => n.Contains("is listed in both")).And.NotContain(n => n.Contains("were made here"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SF8_shows_the_latest_measuring_and_sorts_nobody(bool official)
    {
        var blank = Blank("sf8", official);
        var school = await SchoolAsync();
        var (boy, _) = await MemberAsync(school, "Alpa", "male", school.Section, 7);
        var (girl, _) = await MemberAsync(school, "Beta", "female", school.Section, 7);
        await MemberAsync(school, "Gamma", "female", school.Section, 7);
        foreach (var (who, day, weight, height) in new[] { (boy, "2027-07-01", 44m, 149m), (boy, "2027-08-09", 45m, 150m), (girl, "2027-08-09", 38.5m, 142m) })
        {
            await school.AddAsync(school.HealthOfficer, SchoolTypes.HealthRecord, new { Enrolment = who, MeasuredOn = day, WeightKg = weight, HeightCm = height, Remarks = "Sample remark" });
        }

        var (at, check) = await FillAsync(school, "sf8", $"sectionId={school.Section}", blank);
        var (earlier, _) = await FillAsync(school, "sf8", $"sectionId={school.Section}&asOf=2027-07-31", blank);

        at.Should().Contain(new Dictionary<string, string>
        {
            ["E5"] = "Sample School of Kathang-isip", ["F7"] = "7", ["H7"] = "Sample Narra", ["O7"] = "2027-2028",
            ["C12"] = "Alpa, Subok", ["I12"] = "45", ["J12"] = "1.5", ["K12"] = "2.25", ["L12"] = "20", ["O12"] = "Sample remark",
            ["C65"] = "Beta, Subok", ["I65"] = "38.5", ["J65"] = "1.42", ["K65"] = "2.0164", ["L65"] = "19.09", ["C66"] = "Gamma, Subok",
        });
        at.Should().ContainKey("A119").And.NotContainKeys("H12", "M12", "N12", "I66", "C114", "E119", "I119");
        earlier.Should().Contain("I12", "44").And.NotContainKey("I65");
        Reasons(check).Should().Contain(r => r.StartsWith("girls.weightKg: These learners have no measuring")).And.Contain(r => r.StartsWith("summary: The official tables"))
            .And.Contain(r => r.StartsWith("boys.age:"));
        check.GetRawText().Should().NotContain("Alpa").And.NotContain("Sample remark");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SF5_for_kindergarten_lists_the_section(bool official)
    {
        var blank = Blank("sf5k", official);
        var school = await SchoolAsync();
        var section = await school.AddSectionAsync("Sample Sampaguita", school.Teacher, grade: 0);
        await MemberAsync(school, "Zeta", "male", section, 0);
        await MemberAsync(school, "Alpa", "male", section, 0);
        await MemberAsync(school, "Beta", "female", section, 0);

        var (at, check) = await FillAsync(school, "sf5k", $"sectionId={section}", blank);

        at.Should().Contain(new Dictionary<string, string>
        {
            ["D4"] = "Sample School of Kathang-isip", ["G6"] = "Sample Sampaguita", ["A15"] = "1", ["C15"] = "Alpa, Subok", ["C59"] = "Beta, Subok", ["A54"] = "2", ["A90"] = "1", ["A91"] = "3",
            ["N69"] = "Punong Halimbawa",
        });
        at.Values.Should().Contain("Zeta, Subok");
        at.Should().NotContainKeys("G15", "H15", "O12", "T25");
        Reasons(check).Should().Contain(r => r.StartsWith("summary: The scores of the kindergarten checklist")).And.Contain(r => r.StartsWith("adviser:"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SF6_has_the_school_and_the_year_and_counts_nobody_without_grades(bool official)
    {
        var blank = Blank("sf6", official);
        var school = await SchoolAsync();

        var (at, check) = await FillAsync(school, "sf6", "schoolYear=2027", blank);

        at.Should().Contain(new Dictionary<string, string> { ["E5"] = "SAMPLE-1", ["D7"] = "Sample School of Kathang-isip", ["V7"] = "2027-2028" });
        at.Should().NotContainKeys("C11", "W26");
        Reasons(check).Should().Contain(r => r.StartsWith("grades: It counts learners by the result")).And.Contain(r => r.StartsWith("school.totals:"));
        await ShouldBeAsync(await SendAsync(school.Registrar, "sf6/fill?schoolYear=2031", blank), HttpStatusCode.NotFound);
        await ShouldBeAsync(await SendAsync(school.Registrar, "sf6/fill", blank), HttpStatusCode.BadRequest);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SF10_for_elementary_lists_the_elementary_years(bool official)
    {
        var blank = Blank("sf10-es", official);
        var school = await SchoolAsync();
        var (enrolment, learner) = await MemberAsync(school, "Alpa", "female", school.Section, 7);
        enrolment.Should().NotBeEmpty();
        await using (var session = host.OpenSession(school.Slug))
        {
            foreach (var (year, grade) in new[] { (2020L, 0L), (2021L, 1L), (2022L, 2L), (2023L, 3L), (2024L, 4L), (2025L, 5L) })
            {
                var stored = Stored(SchoolTypes.SchoolYear, null, ("StartYear", year), ("AgeCutOff", $"{year}-10-31"));
                session.Store(stored, Stored(
                    SchoolTypes.Enrolment, "Completed", ("Learner", learner.ToString()), ("SchoolYear", stored.Id.ToString()),
                    ("GradeLevel", grade), ("Origin", "new"), ("EnrolledOn", $"{year}-06-15"), ("CompletedOn", $"{year + 1}-04-01")));
            }

            await session.SaveChangesAsync(Ct);
        }

        var (at, check) = await FillAsync(school, "sf10-es", $"learnerId={learner}", blank);

        at.Should().Contain(new Dictionary<string, string>
        {
            ["Front!E9"] = "Alpa", ["Front!AT10"] = "Female", ["Front!F15"] = "Sample School of Kathang-isip", ["Front!F25"] = "1", ["Front!S25"] = "2021-2022", ["Front!Z25"] = "2",
            ["Back!B3"] = "School: Sample School of Kathang-isip", ["Back!O5"] = "2025-2026",
        });
        at["Back!B5"].Should().StartWith("Classified as Grade: 5");
        at.Should().NotContainKeys("Front!P30", "Front!J18", "Back!H62");
        Reasons(check).Should().Contain(r => r.StartsWith("records.areas: It needs grades")).And.Contain(r => r.StartsWith("records.section: The enrolment names no section"))
            .And.Contain(r => r.StartsWith("certifications:"));
        Notes(check).Should().Contain(n => n.StartsWith("Only Grades 1 to 6") && n.Contains("2 other school year"));
    }

    /// <summary>The two forms with tests of their own on a made-up blank.</summary>
    [Theory]
    [InlineData("sf5")]
    [InlineData("sf10-jhs")]
    public async Task The_official_blank_takes_the_same_values_as_a_made_up_one(string form)
    {
        var blank = Blank(form, official: true);
        var school = await SchoolAsync();
        var (_, learner) = await MemberAsync(school, "Alpa", "female", school.Section, 7);
        var query = $"sectionId={school.Section}&learnerId={learner}";

        var (official, _) = await FillAsync(school, form, query, blank);
        var (madeUp, _) = await FillAsync(school, form, query, Blank(form, official: false));

        madeUp.Should().HaveCountGreaterThan(8);
        official.Should().Contain(madeUp);
    }

    /// <summary>Someone typed in a copy of the official file, in a cell no value goes to.</summary>
    [Theory]
    [InlineData("sf5", "sectionId", "School Form 5 (SF5)", "L61")]
    [InlineData("sf8", "sectionId", "Nutritional Status", "C60")]
    [InlineData("sf6", "schoolYear", "School Form 6 (SF6) ", "J29")]
    public async Task The_official_blank_with_text_typed_in_it_is_refused_as_another_file(string form, string field, string sheet, string at)
    {
        const string typed = "Lumang Pangalan";
        var blank = TemplateFiller.Fill(Blank(form, official: true), [CellFill.At(sheet, CellAddress.Parse(at), CellContent.Text(typed))], new FillOptions()).File;
        var school = await SchoolAsync();

        var response = await SendAsync(school.Registrar, $"{form}/fill?{field}={(field == "schoolYear" ? "2027" : school.Section)}", blank);

        (await ShouldBeAsync(response, HttpStatusCode.UnprocessableEntity)).Should().Contain("not the original file from DepEd").And.NotContain(typed);
    }

    /// <summary>What the filled copy has and the blank has not, by address. A form with two sheets says which.</summary>
    private static async Task<(Dictionary<string, string> Filled, JsonElement Check)> FillAsync(TestSchool school, string form, string query, byte[] blank)
    {
        var response = await SendAsync(school.Registrar, $"{form}/fill?{query}", blank);
        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync(Ct));
        var before = Cells(blank);
        var filled = Cells(await response.Content.ReadAsByteArrayAsync(Ct)).Where(c => before.GetValueOrDefault(c.Key) != c.Value).ToDictionary();

        var check = JsonDocument.Parse(await ShouldBeAsync(await SendAsync(school.Registrar, $"{form}/check?{query}", blank), HttpStatusCode.OK)).RootElement;
        check.GetProperty("copies").GetInt32().Should().Be(1);
        check.GetProperty("problems").EnumerateArray().Select(p => p.GetProperty("kind").GetString()).Should().NotContain(k => k != "DoesNotFit");
        var reasons = Reasons(check);
        reasons.Should().NotBeEmpty().And.NotContain(r => r.EndsWith(BlankParts.NoReason), "every blank part says why");
        response.Headers.GetValues("X-Form-Left-Blank").Should().Equal(reasons.Count.ToString());
        return (filled, check);
    }

    private static Dictionary<string, string> Cells(byte[] workbook)
    {
        var sheets = WorkbookContents.Read(workbook).Sheets.Where(s => !s.Name.StartsWith("Nakatago", StringComparison.Ordinal) && s.Name != "Sir Wedz Helper Tables").ToList();
        var named = sheets.Any(s => s.Name == "Back");
        return sheets.Where(s => named || s.Name is not ("SHSF-1" or "SHSF-3" or "SHSF-4" or "SHSF-5A" or "SHSF-5B" or "SHSF6" or "SHSF-7" or "Nutritional Status") || sheets.Count == 1)
            .SelectMany(s => s.Cells.Where(c => c.Value.ToString().Length > 0).Select(c => (At: named ? $"{s.Name}!{c.Key}" : c.Key.ToString(), Value: c.Value.ToString())))
            .ToDictionary(c => c.At, c => c.Value);
    }

    private static List<string> Reasons(JsonElement check) =>
        [.. check.GetProperty("leftBlank").EnumerateArray().Select(b => $"{b.GetProperty("part").GetString()}: {b.GetProperty("why").GetString()}")];

    private static List<string> Notes(JsonElement check) => [.. check.GetProperty("notes").EnumerateArray().Select(n => n.GetString()!)];

    private async Task<TestSchool> SchoolAsync()
    {
        var school = await OpenAsync(host);
        await school.AddAsync(school.Principal, SchoolTypes.Profile, new
        {
            Name = "Sample School of Kathang-isip", SchoolId = "SAMPLE-1", Region = "Sample Region", Division = "Sample Division", District = "Sample District", SchoolHead = "Punong Halimbawa",
        });
        return school;
    }

    private static async Task<(Guid Enrolment, Guid Learner)> MemberAsync(TestSchool school, string lastName, string sex, Guid section, int grade)
    {
        var learner = await PersonAsync(school, lastName, sex);
        return (await school.EnrolAsync(learner, section, grade), learner);
    }

    private static Task<Guid> PersonAsync(TestSchool school, string lastName, string sex)
    {
        var data = LearnerData(lastName);
        data["Sex"] = sex;
        return school.AddAsync(school.Registrar, SchoolTypes.Learner, data);
    }

    private static Content Stored(string type, string? state, params (string Field, object Value)[] data) => new()
    {
        Id = Guid.NewGuid(), ContentType = type, LifecycleState = state, Data = data.ToDictionary(d => d.Field, d => d.Value),
    };

    private static Task<HttpResponseMessage> SendAsync(HttpClient caller, string path, byte[] file)
    {
        var content = new ByteArrayContent(file);
        content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        return caller.PostAsync($"/api/schools/forms/{path}", content, Ct);
    }

    private static byte[] Blank(string form, bool official)
    {
        var map = OfficialForms.Find(form)!.Map;
        if (!official)
        {
            return MadeUpBlank.Of(form);
        }

        const string variable = "PHSCHOOL_BLANKS";
        var folder = Environment.GetEnvironmentVariable(variable);
        Assert.SkipWhen(string.IsNullOrEmpty(folder), $"{variable} does not name a folder with the official blanks.");
        var file = Path.Combine(folder!, map.Blank.Name);
        Assert.SkipUnless(File.Exists(file), $"{map.Blank.Name} is not in the folder with the official blanks.");
        return File.ReadAllBytes(file);
    }
}
