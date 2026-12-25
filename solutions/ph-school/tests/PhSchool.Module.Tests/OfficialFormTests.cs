using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using PhSchool.Module.ContentTypes;
using PhSchool.Module.Forms;
using PhSchool.Rules.Forms.Workbooks;
using PhSchool.Rules.Forms;
using PhSchool.Rules.Forms.Blanks;
using Xunit;
using static PhSchool.Module.Tests.TestSchool;

namespace PhSchool.Module.Tests;

[Collection(nameof(SchoolCollection))]
public class OfficialFormTests(SchoolHost host)
{
    private const string Xlsx = "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task The_list_comes_from_the_maps_and_says_which_forms_can_be_filled()
    {
        var school = await OpenAsync(host);

        var forms = (await ReadAsync(school.Registrar, "/api/schools/forms")).GetProperty("forms").EnumerateArray().ToList();

        forms.Select(f => f.GetProperty("id").GetString()).Should().HaveCountGreaterThan(5)
            .And.BeEquivalentTo(OfficialForms.All.Select(f => f.Id)).And.Contain(["sf10-jhs", "sf5", "sf5k", "sf8"]);
        forms.Where(f => f.GetProperty("medium").GetString() == "SchoolLayout").Select(f => f.GetProperty("id").GetString()).Should()
            .Equal("sf1-school", "sf2-school", "sf3-school", "sf4-school", "sf7-school");
        forms.Should().OnlyContain(f => (f.GetProperty("medium").GetString() == "SchoolLayout") == (f.GetProperty("blankSha256").ValueKind == JsonValueKind.Null));
        forms.Where(f => f.GetProperty("medium").GetString() == "SchoolLayout").Should().OnlyContain(f => f.GetProperty("leftOpen").GetArrayLength() > 0, "each says that the official form has not been seen");
        forms.Where(f => f.GetProperty("filledFrom").ValueKind == JsonValueKind.String)
            .Select(f => $"{f.GetProperty("id").GetString()} {f.GetProperty("filledFrom").GetString()} {string.Join('+', f.GetProperty("needs").EnumerateArray())}")
            .Should().Equal(
                "beef Learner learnerId", "lis-private-2015 SectionOrSchoolYear sectionId+schoolYear",
                "sf1-school Section sectionId", "sf1-shs Section sectionId", "sf10-es Learner learnerId", "sf10-jhs Learner learnerId",
                "sf10-shs Learner learnerId", "sf10-sshs-2026 Learner learnerId",
                "sf2-school Section sectionId+month", "sf2-shs Section sectionId+month", "sf3-school Section sectionId", "sf3-shs Section sectionId",
                "sf4-school SchoolYear schoolYear+month", "sf4-shs SchoolYear schoolYear+month", "sf5 Section sectionId",
                "sf5a-shs Section sectionId", "sf5b-shs Section sectionId", "sf5k Section sectionId", "sf6 SchoolYear schoolYear", "sf6-shs SchoolYear schoolYear",
                "sf7-school SchoolYear schoolYear", "sf7-shs SchoolYear schoolYear", "sf8 Section sectionId");
        forms.Where(f => f.GetProperty("grades").ValueKind == JsonValueKind.Object)
            .Select(f => $"{f.GetProperty("id").GetString()} {f.GetProperty("grades").GetProperty("from").GetInt32()}-{f.GetProperty("grades").GetProperty("to").GetInt32()}")
            .Should().Equal(
                "sf1-school 0-10", "sf1-shs 11-12", "sf2-school 0-10", "sf2-shs 11-12", "sf3-school 0-10", "sf3-shs 11-12", "sf4-school 0-10", "sf4-shs 11-12",
                "sf5a-shs 11-12", "sf5b-shs 12-12", "sf5k 0-0", "sf6-shs 11-12", "sf7-school 0-10", "sf7-shs 11-12");
        FormSource.For(new HashSet<string> { "school", "sample" }, FormMedium.OfficialBlank).Should().BeNull("a form that asks for something else is not offered");
        foreach (var (path, why) in new[] { ($"sf5k/fill?sectionId={school.Section}", "Kindergarten"), ($"sf2-shs/fill?sectionId={school.Section}&month=2027-07", "Grade 11 to Grade 12"), ($"sf5b-shs/fill?sectionId={school.Section}", "for Grade 12") })
        {
            (await ShouldBeAsync(await SendAsync(school.Registrar, path, []), HttpStatusCode.UnprocessableEntity)).Should().Contain(why).And.Contain("Grade 7");
        }

        var sf5 = forms.Single(f => f.GetProperty("id").GetString() == "sf5");
        sf5.GetProperty("leftOpen").GetArrayLength().Should().BePositive();
        sf5.GetProperty("source").GetProperty("status").GetString().Should().Be("SecondarySource", "nobody has read the order itself");
    }

    [Fact]
    public async Task SF5_lists_the_section_by_sex_and_leaves_what_is_not_known_empty()
    {
        var school = await OpenAsync(host);
        await ProfileAsync(school);
        await ShouldBeAsync(await school.UpdateAsync(school.Registrar, school.Section, ("AdviserName", "Guro Halimbawa")), HttpStatusCode.OK);
        await MemberAsync(school, "Zeta", "999900000001", "male", "Katha");
        await MemberAsync(school, "Alpa", "999900000002", "male");
        await MemberAsync(school, "Beta", "999900000003", "female");
        var left = await MemberAsync(school, "Umalis", "999900000004", "female");
        await ShouldBeAsync(await StepAsync(school.Registrar, left.Enrolment, "TransferredOut", "2027-08-01", "Sample reason"), HttpStatusCode.OK);
        await school.ApplyAsync(await school.AddLearnerAsync("Aplikante"));
        var response = await SendAsync(school.Registrar, $"sf5/fill?sectionId={school.Section}", MadeUpBlank.Of("sf5"));

        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync(Ct));
        response.Content.Headers.ContentType!.MediaType.Should().Be(Xlsx);
        response.Headers.CacheControl!.NoStore.Should().BeTrue();
        var sheet = WorkbookContents.Read(await response.Content.ReadAsByteArrayAsync(Ct)).Sheets.Should().ContainSingle().Subject;
        string? At(string at) => sheet[at]?.ToString();
        foreach (var (at, value) in new[]
        {
            ("C3", "Sample Region"), ("C5", "SAMPLE-1"), ("G5", "2027-2028"), ("C7", "Sample School of Kathang-isip"), ("J7", "Grade 7"), ("M7", "Sample Narra"),
            ("A13", "999900000002"), ("B13", "Alpa, Subok"), ("A14", "999900000001"), ("B14", "Zeta, Subok, Katha"), ("A15", null),
            ("A34", "999900000003"), ("B34", "Beta, Subok"), ("A35", null), ("A33", "2"), ("A60", "1"), ("A61", "3"),
            ("L36", "Guro Halimbawa"), ("L41", "Punong Halimbawa"), ("J5", null), ("F13", null), ("G13", null), ("M15", null), ("L46", null),
        })
        {
            At(at).Should().Be(value, at);
        }

        // The section's name is longer than its cell. It is written whole, and the check says so.
        var report = await CheckAsync(school.Registrar, $"sf5/check?sectionId={school.Section}", MadeUpBlank.Of("sf5"));
        report.GetProperty("problems").EnumerateArray().Select(p => p.GetProperty("at").GetString()).Should().Contain("M7");
        report.GetProperty("problems").GetArrayLength().Should().Be(int.Parse(response.Headers.GetValues("X-Form-Problems").Single()));
        report.GetProperty("problems").EnumerateArray().Select(p => p.GetProperty("kind").GetString()).Should().OnlyContain(k => k == "DoesNotFit");
        var notes = report.GetProperty("notes").EnumerateArray().Select(n => n.GetString()!).ToList();
        report.GetProperty("leftBlank").EnumerateArray().Select(b => b.GetProperty("part").GetString()).Should().Contain(["summary", "summary.promoted", "summary.retained"]);
        notes.Should().Contain(n => n.StartsWith("1 learner who left is not listed")).And.Contain(n => n.StartsWith("In no count") && n.Contains("3 learners")).And.Contain(n => n.Contains("curriculum"));
        report.GetRawText().Should().NotContain("Alpa").And.NotContain("999900000002");
    }

    [Fact]
    public async Task A_section_with_more_learners_than_rows_comes_back_as_several_copies()
    {
        var school = await OpenAsync(host);
        await using (var session = host.OpenSession(school.Slug))
        {
            foreach (var i in Enumerable.Range(1, 21))
            {
                var learner = Entry(SchoolTypes.Learner, null, ("LastName", $"Halimbawa {(char)('A' + i)}"), ("FirstName", "Subok"), ("Sex", "male"), ("BirthDate", "2014-02-03"));
                session.Store(learner, Entry(
                    SchoolTypes.Enrolment, "Enrolled", ("Learner", learner.Id.ToString()), ("SchoolYear", school.Year.ToString()),
                    ("Section", school.Section.ToString()), ("GradeLevel", 7L), ("Origin", "new"), ("EnrolledOn", "2027-06-14")));
            }

            await session.SaveChangesAsync(Ct);
        }

        var response = await SendAsync(school.Registrar, $"sf5/fill?sectionId={school.Section}", MadeUpBlank.Of("sf5"));

        response.Content.Headers.ContentType!.MediaType.Should().Be("application/zip");
        using var zip = new ZipArchive(await response.Content.ReadAsStreamAsync(Ct));
        zip.Entries.Select(e => e.Name).Should().Equal("sf5-1.xlsx", "sf5-2.xlsx");
        using var second = new MemoryStream();
        await zip.Entries[1].Open().CopyToAsync(second, Ct);
        var sheet = WorkbookContents.Read(second.ToArray()).Sheets[0];
        sheet["B13"]!.Text.Should().Be("Halimbawa V, Subok");
        sheet["B14"].Should().BeNull();
        sheet["A33"]!.Number.Should().Be(21);
    }

    [Fact]
    public async Task SF10_lists_the_learners_junior_high_years_and_certifies_nothing()
    {
        var school = await OpenAsync(host);
        await ProfileAsync(school);
        var (learner, _) = await MemberAsync(school, "Alpa", "999900000001", "female", "Katha");
        await using (var session = host.OpenSession(school.Slug))
        {
            var earlier = Entry(SchoolTypes.SchoolYear, null, ("StartYear", 2026L), ("AgeCutOff", "2026-10-31"));
            session.Store(earlier, Entry(
                SchoolTypes.Enrolment, "Completed", ("Learner", learner.ToString()), ("SchoolYear", earlier.Id.ToString()),
                ("GradeLevel", 6L), ("Origin", "new"), ("EnrolledOn", "2026-06-15"), ("CompletedOn", "2027-04-01")));
            await session.SaveChangesAsync(Ct);
        }

        var response = await SendAsync(school.Registrar, $"SF10-JHS/fill?learnerId={learner}", MadeUpBlank.Of("sf10-jhs"));
        var report = await CheckAsync(school.Registrar, $"sf10-jhs/check?learnerId={learner}", MadeUpBlank.Of("sf10-jhs"));

        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync(Ct));
        var copy = await response.Content.ReadAsByteArrayAsync(Ct);
        AllText(MadeUpBlank.Of("sf10-jhs")).Should().Contain(MadeUpBlank.Leftover);
        AllText(copy).Should().NotContain(MadeUpBlank.Leftover, "what somebody left in the official file is not passed on");
        var book = WorkbookContents.Read(copy);
        string? At(string sheet, string at) => book.Sheet(sheet)![at]?.ToString();
        At("Front", "G7").Should().Be("Alpa");
        At("Front", "M8").Should().Be("999900000001");
        At("Front", "E21").Should().Be("Sample School of Kathang-isip");
        At("Front", "E49").Should().BeNull("Grade 6 is not junior high school");
        foreach (var empty in new[] { "AJ26", "AJ40", "BB79" })
        {
            At("Front", empty).Should().BeNull(empty);
        }

        report.GetProperty("problems").EnumerateArray().Should().NotContain(p => p.GetProperty("kind").GetString() != "DoesNotFit");
        report.GetProperty("notes").EnumerateArray().Select(n => n.GetString()!).Should()
            .Contain(n => n.StartsWith("Only Grades 7 to 10") && n.Contains("1 other school year")).And.Contain(n => n.StartsWith("The certification is empty"));
    }

    [Fact]
    public async Task A_file_that_is_not_the_blank_is_refused_with_where_to_get_it_and_without_repeating_what_it_holds()
    {
        const string secret = "LIHIM";
        var school = await OpenAsync(host);
        var map = OfficialForms.Find("sf5")!.Map!;
        var good = MadeUpBlank.Of("sf5");
        var files = new Dictionary<string, byte[]>
        {
            ["nothing"] = [],
            ["text"] = Encoding.UTF8.GetBytes($"{secret} is not a workbook"),
            ["the blank of another form"] = MadeUpBlank.Of("sf10-jhs"),
            ["already filled"] = MadeUpBlank.With("sf5", (map.Sheets[0].Name, "C7", secret)),
            ["saved again with nothing typed"] = MadeUpBlank.With("sf5"),
            ["cut short"] = good[..(good.Length / 2)],
            ["one byte more"] = [.. good, 0],
            ["a part named after a child"] = With(good, $"xl/embeddings/{secret}.bin", "x"),
            ["a bomb"] = Zip(("xl/workbook.xml", new byte[40 * 1024 * 1024])),
            ["as large as is read"] = new byte[FormFilling.MostBytes],
        };

        foreach (var (what, file) in files)
        {
            foreach (var action in new[] { "fill", "check" })
            {
                var body = await ShouldBeAsync(
                    await SendAsync(school.Registrar, $"sf5/{action}?sectionId={school.Section}", file), HttpStatusCode.UnprocessableEntity, what);
                body.Should().Contain("This is not the original file from DepEd").And.Contain(map.Blank.SourcePage, what);
                body.Should().NotContain(secret, what).And.NotContain("   at ", what).And.NotContain("Exception", what).And.NotContain(".cs", what);
            }
        }
    }

    [Fact]
    public void Only_a_heading_the_form_does_not_print_is_not_sent_and_anything_else_without_a_box_is_told()
    {
        var map = MadeUpBlank.Forms.Value.Find("sf5")!.Map!;
        var row = FormData.Object(("number", FormData.Number(1)), ("name", FormData.Text("Halimbawa, Subok")), ("remarks", FormData.Text("Sample")));
        var sent = FormHeading.AskedBy(FormShape.Of(map), FormData.Object(
            ("school", FormData.Object(("name", FormData.Text("Sample School")), ("district", FormData.Text("Sample District")), ("telephone", FormData.Text("0")))),
            ("gradeLevel", FormData.Text("Grade 7")), ("track", FormData.Text("Sample track")), ("boys", FormData.List([row]))));

        var left = BlankFiller.Fill(map, MadeUpBlank.Of("sf5"), sent).Problems.Where(p => p.Kind == DrawProblemKind.NoBox).Select(p => p.Path);

        left.Should().Equal("boys.*.remarks", "track");
    }

    [Fact]
    public void A_host_without_the_tests_takes_the_official_files_only()
    {
        var services = new ServiceCollection();

        new PhSchoolModule().ConfigureServices(services, new ConfigurationBuilder().Build());

        services.Where(s => s.ServiceType == typeof(FormCatalog)).Should().ContainSingle();
        using var provider = services.BuildServiceProvider();
        var forms = OfficialForms.All.Where(f => f.Map is not null).Select(f => provider.GetRequiredService<FormCatalog>().Find(f.Id)!).ToList();
        forms.Should().HaveCountGreaterThan(5).And.OnlyContain(f => !f.Map!.Blank.Is(MadeUpBlank.Of(f.Id)));
    }

    [Fact]
    public async Task A_file_over_the_limit_is_refused_before_it_is_opened()
    {
        var school = await OpenAsync(host);
        var path = $"sf5/fill?sectionId={school.Section}";
        var large = new byte[FormFilling.MostBytes + 1];

        await ShouldBeAsync(await SendAsync(school.Registrar, path, large), HttpStatusCode.RequestEntityTooLarge);

        // The same without saying how long it is.
        using var request = new HttpRequestMessage(HttpMethod.Post, $"/api/schools/forms/{path}") { Content = new UnsizedContent(large) };
        await ShouldBeAsync(await school.Registrar.SendAsync(request, Ct), HttpStatusCode.RequestEntityTooLarge);
    }

    [Fact]
    public async Task Only_a_registrar_fills_a_form()
    {
        var school = await OpenAsync(host);
        var blank = MadeUpBlank.Of("sf5");
        foreach (var caller in new[] { school.Cashier, school.Teacher, school.Principal, school.Auditor })
        {
            await ShouldBeAsync(await caller.GetAsync("/api/schools/forms", Ct), HttpStatusCode.Forbidden);
            foreach (var action in new[] { "fill", "check" })
            {
                await ShouldBeAsync(await SendAsync(caller, $"sf5/{action}?sectionId={school.Section}", blank), HttpStatusCode.Forbidden);
            }
        }

        await ShouldBeAsync(await SendAsync(host.CreateClient(), $"sf5/fill?sectionId={school.Section}", blank), HttpStatusCode.Unauthorized);
        await ShouldBeAsync(await SendAsync(school.Registrar, $"sf99/fill?sectionId={school.Section}", blank), HttpStatusCode.NotFound);
        (await ShouldBeAsync(await SendAsync(school.Registrar, $"sf5/fill?learnerId={school.Section}", blank), HttpStatusCode.BadRequest)).Should().Contain("sectionId");
    }

    private static Task<Guid> ProfileAsync(TestSchool school) => school.AddAsync(school.Principal, SchoolTypes.Profile, new
    {
        Name = "Sample School of Kathang-isip", SchoolId = "SAMPLE-1", Region = "Sample Region", Division = "Sample Division", District = "Sample District", SchoolHead = "Punong Halimbawa",
    });

    private static async Task<(Guid Learner, Guid Enrolment)> MemberAsync(TestSchool school, string lastName, string lrn, string sex, string? middleName = null)
    {
        var data = LearnerData(lastName, lrn);
        data["Sex"] = sex;
        if (middleName is not null)
        {
            data["MiddleName"] = middleName;
        }

        var learner = await school.AddAsync(school.Registrar, SchoolTypes.Learner, data);
        return (learner, await school.EnrolAsync(learner));
    }

    private static Task<HttpResponseMessage> SendAsync(HttpClient caller, string path, byte[] file)
    {
        var content = new ByteArrayContent(file);
        content.Headers.ContentType = new MediaTypeHeaderValue(Xlsx);
        return caller.PostAsync($"/api/schools/forms/{path}", content, Ct);
    }

    private static async Task<JsonElement> CheckAsync(HttpClient caller, string path, byte[] file) =>
        JsonDocument.Parse(await ShouldBeAsync(await SendAsync(caller, path, file), HttpStatusCode.OK)).RootElement;

    private static barakoCMS.Models.Content Entry(string type, string? state, params (string Field, object Value)[] data) => new()
    {
        Id = Guid.NewGuid(), ContentType = type, LifecycleState = state, Data = data.ToDictionary(d => d.Field, d => d.Value),
    };

    private static string AllText(byte[] workbook)
    {
        using var zip = new ZipArchive(new MemoryStream(workbook));
        return string.Concat(zip.Entries.Select(e => new StreamReader(e.Open()).ReadToEnd()));
    }

    private static byte[] With(byte[] workbook, string part, string text)
    {
        using var file = new MemoryStream();
        file.Write(workbook);
        using (var zip = new ZipArchive(file, ZipArchiveMode.Update, leaveOpen: true))
        {
            using var entry = zip.CreateEntry(part).Open();
            entry.Write(Encoding.UTF8.GetBytes(text));
        }

        return file.ToArray();
    }

    private static byte[] Zip(params (string Name, byte[] Content)[] parts)
    {
        using var file = new MemoryStream();
        using (var zip = new ZipArchive(file, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var (name, content) in parts)
            {
                using var entry = zip.CreateEntry(name).Open();
                entry.Write(content);
            }
        }

        return file.ToArray();
    }

    private sealed class UnsizedContent : HttpContent
    {
        private readonly byte[] _bytes;

        public UnsizedContent(byte[] bytes)
        {
            _bytes = bytes;
            Headers.ContentType = new MediaTypeHeaderValue(Xlsx);
        }

        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) => stream.WriteAsync(_bytes, 0, _bytes.Length);

        protected override bool TryComputeLength(out long length)
        {
            length = 0;
            return false;
        }
    }
}
