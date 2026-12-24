using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using PhSchool.Module.ContentTypes;
using PhSchool.Module.Forms;
using Xunit;
using static PhSchool.Module.Tests.FormCalls;
using static PhSchool.Module.Tests.TestSchool;

namespace PhSchool.Module.Tests;

/// <summary>The sheets of our own for the forms nobody has found the official blank of, and the other files a school sends.</summary>
[Collection(nameof(SchoolCollection))]
public class SchoolLayoutTests(SchoolHost host)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_sheet_of_our_own_is_asked_for_without_a_file_and_without_saying_what_kind_of_file_it_would_be()
    {
        var school = await OpenAsync(host);
        foreach (var action in new[] { "check", "fill" })
        {
            var at = $"/api/schools/forms/{{0}}/{action}?sectionId={school.Section}&month=2027-07";
            await ShouldBeAsync(await school.Registrar.PostAsync(string.Format(null, at, "sf1-school"), null, Ct), HttpStatusCode.OK, action);
            await ShouldBeAsync(await school.Registrar.PostAsync(string.Format(null, at, "sf1-school"), new ByteArrayContent([]), Ct), HttpStatusCode.OK, action);

            // The official form still needs its blank, and a file of another kind is still refused.
            (await ShouldBeAsync(await school.Registrar.PostAsync(string.Format(null, at, "sf5"), null, Ct), HttpStatusCode.UnprocessableEntity)).Should().Contain("not the original file from DepEd");
            await ShouldBeAsync(await school.Registrar.PostAsJsonAsync(string.Format(null, at, "sf1-school"), new { sectionId = Guid.NewGuid() }, Ct), HttpStatusCode.UnsupportedMediaType);
        }
    }

    [Fact]
    public async Task SF1_lists_everybody_who_was_registered_with_what_is_on_record()
    {
        var school = await SchoolAsync();
        await ShouldBeAsync(await school.UpdateAsync(school.Registrar, school.Year, ("StartsOn", "2027-06-14"), ("EndsOn", "2028-04-01")), HttpStatusCode.OK);
        var boy = await PersonAsync(school, "Alpa", "male", ("BirthDate", "2014-11-01"), ("Address", "1 Kalye Halimbawa, Sample Town"), ("MothersMaidenName", "Ina Subok"), ("MotherTongue", "Sample tongue"));
        await school.AddAsync(school.Registrar, SchoolTypes.Guardian, new { Learner = boy, Name = "Ama Alpa", Relationship = "Father" });
        await school.AddAsync(school.Registrar, SchoolTypes.Guardian, new { Learner = boy, Name = "Lola Alpa", Relationship = "Grandmother", Phone = "0999 000 0000" });
        await school.EnrolAsync(boy);
        var left = await school.EnrolAsync(await PersonAsync(school, "Umalis", "female"));
        await school.EnrolAsync(await PersonAsync(school, "Huli", "female"), on: "2027-06-21");
        await ShouldBeAsync(await StepAsync(school.Registrar, left, "TransferredOut", "2027-07-05", "Sample reason"), HttpStatusCode.OK);

        using var later = host.Services.GetRequiredService<TestClock>().On("2028-04-05");
        var (sheets, check) = await DrawAsync(school, "sf1-school", $"sectionId={school.Section}");

        // Rows nobody is in are taken out of our own layouts. On 31 October 2027 the boy is a day short of 13.
        var at = sheets["SF1"];
        at.Should().Contain(new Dictionary<string, string>
        {
            ["A5"] = "Grade level: Grade 7", ["G5"] = "Section: Sample Narra", ["C9"] = "Alpa, Subok", ["D9"] = "M", ["E9"] = "11/01/2014", ["F9"] = "12", ["G9"] = "Sample tongue",
            ["J9"] = "1 Kalye Halimbawa, Sample Town", ["N9"] = "Ama Alpa", ["O9"] = "Ina Subok", ["P9"] = "Lola Alpa", ["Q9"] = "Grandmother", ["R9"] = "0999 000 0000",
            ["C11"] = "Huli, Subok", ["C12"] = "Umalis, Subok", ["T12"] = "T/O, last day 5 Jul 2027",
            ["D10"] = "1", ["D14"] = "3", ["O17"] = "1", ["O19"] = "2", ["P19"] = "2",
        }).And.NotContainKeys("T9", "I9", "K9");
        Reasons(check).Should().Contain(r => r.StartsWith("boys.religion: It is not kept here.")).And.Contain(r => r.StartsWith("girls.father:"));
        check.GetProperty("leftOpen").EnumerateArray().Select(o => o.GetProperty("reason").GetString()).Should().Contain(r => r!.Contains("has not been seen"));
        check.GetRawText().Should().NotContain("Alpa").And.NotContain("Kalye");
    }

    [Fact]
    public async Task SF2_of_our_own_has_five_days_a_week_and_counts_the_first_friday()
    {
        var school = await SchoolAsync();
        await ShouldBeAsync(await school.UpdateAsync(school.Registrar, school.Year, ("StartsOn", "2027-06-14")), HttpStatusCode.OK);
        var first = await school.EnrolAsync(await PersonAsync(school, "Alpa", "male"));
        await school.EnrolAsync(await PersonAsync(school, "Huli", "male"), on: "2027-06-21");
        foreach (var (day, mark) in new[] { ("2027-07-01", "present"), ("2027-07-05", "absent"), ("2027-07-10", "present") })
        {
            await school.AddAsync(school.Teacher, SchoolTypes.AttendanceDay, new { Enrolment = first, Section = school.Section, Day = day, Mark = mark });
        }

        var (sheets, check) = await DrawAsync(school, "sf2-school", $"sectionId={school.Section}&month=2027-07");
        var (june, juneCheck) = await DrawAsync(school, "sf2-school", $"sectionId={school.Section}&month=2027-05");

        // The columns start on Monday 28 June, so Thursday 1 July is the fourth and Monday 5 July the sixth. Saturday 10 July has none.
        sheets["SF2"].Should().Contain(new Dictionary<string, string>
        {
            ["A5"] = "Grade level: Grade 7", ["N6"] = "School days: 3", ["F9"] = "1", ["H9"] = "5", ["B11"] = "Alpa, Subok", ["H11"] = "x", ["AB11"] = "1", ["AD18"] = "1", ["AF18"] = "1",
            ["AD20"] = "2", ["AD21"] = "200",
        }).And.NotContainKeys("C9", "F11", "AD19");
        Notes(check).Should().Contain(n => n.StartsWith("1 school day without a column"));
        june["SF2"].Should().NotContainKeys("AD16", "AD19").And.Contain("AD18", "0");
        Reasons(juneCheck).Should().Contain(r => r.StartsWith("summary.enrolment: It counts the first Friday of the school year, 18 Jun 2027"));
        var senior = await school.AddSectionAsync("Sample Yakal", school.Teacher, grade: 11);
        (await ShouldBeAsync(await SendAsync(school.Registrar, $"sf2-school/fill?sectionId={senior}&month=2027-07"), HttpStatusCode.UnprocessableEntity)).Should().Contain("Kindergarten to Grade 10");
    }

    [Fact]
    public async Task SF4_adds_up_the_sections_of_the_school()
    {
        var school = await SchoolAsync();
        var other = await school.AddSectionAsync("Sample Yakal", school.Teacher, grade: 8);
        await school.AddSectionAsync("Sample Senior", school.Teacher, grade: 11);
        var (one, two) = (await school.EnrolAsync(await PersonAsync(school, "Alpa", "male")), await school.EnrolAsync(await PersonAsync(school, "Beta", "female")));
        var (three, gone, early) = (await school.EnrolAsync(await PersonAsync(school, "Gamma", "male"), other, 8), await school.EnrolAsync(await PersonAsync(school, "Delta", "male"), other, 8),
            await school.EnrolAsync(await PersonAsync(school, "Umalis", "male"), other, 8));
        foreach (var (who, section, day, mark) in new[]
        {
            (one, school.Section, "2027-07-01", "present"), (two, school.Section, "2027-07-01", "absent"), (one, school.Section, "2027-07-02", "present"), (two, school.Section, "2027-07-02", "present"),
            (three, other, "2027-07-01", "present"),
        })
        {
            await school.AddAsync(school.Teacher, SchoolTypes.AttendanceDay, new { Enrolment = who, Section = section, Day = day, Mark = mark });
        }

        await ShouldBeAsync(await StepAsync(school.Registrar, gone, "Dropped", "2027-07-20", "Sample reason"), HttpStatusCode.OK);
        await ShouldBeAsync(await StepAsync(school.Registrar, early, "TransferredOut", "2027-06-25", "Sample reason"), HttpStatusCode.OK);

        var (sheets, check) = await DrawAsync(school, "sf4-school", "schoolYear=2027&month=2027-07");

        // By hand: Narra has 3 days present in 2 school days, 1.5 of 2 learners. Yakal has 2 of the 2 still on its list that day, and 1 left at the end.
        sheets["SF4 by section"].Should().Contain(new Dictionary<string, string>
        {
            ["A10"] = "Grade 7", ["B10"] = "Sample Narra", ["D10"] = "1", ["F10"] = "2", ["G10"] = "1", ["I10"] = "1.5", ["L10"] = "75",
            ["A11"] = "Grade 8", ["B11"] = "Sample Yakal", ["F11"] = "1", ["I11"] = "2", ["M11"] = "0", ["P11"] = "1", ["S11"] = "1", ["V11"] = "1", ["Y11"] = "0", ["AB11"] = "1",
            ["D12"] = "2", ["F12"] = "3", ["I12"] = "3.5",
        }).And.NotContainKeys("AE10", "AN10");
        sheets["SF4 by grade level"].Should().Contain(new Dictionary<string, string> { ["A10"] = "Kindergarten", ["D10"] = "0", ["A17"] = "Grade 7", ["D17"] = "2", ["D21"] = "3" });
        Reasons(check).Should().Contain(r => r.StartsWith("sections.mortality:"));
        await ShouldBeAsync(await SendAsync(school.Registrar, "sf4-school/fill?schoolYear=2027"), HttpStatusCode.BadRequest);
        await ShouldBeAsync(await SendAsync(school.Registrar, "sf4-school/fill?schoolYear=2031&month=2027-07"), HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task SF3_and_SF7_have_the_names_and_say_what_is_written_by_hand()
    {
        var school = await SchoolAsync();
        await school.EnrolAsync(await PersonAsync(school, "Alpa", "male"));
        await ShouldBeAsync(await school.UpdateAsync(school.Registrar, school.Section, ("AdviserName", "Guro Halimbawa")), HttpStatusCode.OK);
        await ShouldBeAsync(await school.UpdateAsync(school.Registrar, school.Class, ("TeacherName", "Guro Halimbawa")), HttpStatusCode.OK);

        var (books, booksCheck) = await DrawAsync(school, "sf3-school", $"sectionId={school.Section}");
        var (staff, staffCheck) = await DrawAsync(school, "sf7-school", "schoolYear=2027");

        books["SF3"].Should().Contain("B9", "Alpa, Subok").And.NotContainKey("C9");
        Reasons(booksCheck).Should().Contain(r => r.StartsWith("boys.books: The books a learner gets are not kept here"));
        staff["SF7 personnel"].Should().Contain(new Dictionary<string, string> { ["B8"] = "Guro Halimbawa", ["K8"] = "7 Sample Narra", ["K14"] = "7 Sample Narra" }).And.ContainKey("J8").And.NotContainKeys("A8", "E8", "B17");
        Reasons(staffCheck).Should().Contain(r => r.StartsWith("personnel.position: Records of staff are not kept here"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task The_senior_high_forms_take_what_is_on_record_and_tell_where_the_copy_was_changed(bool official)
    {
        var school = await SchoolAsync();
        var section = await school.AddSectionAsync("Sample Yakal", school.Teacher, grade: 11);
        await school.EnrolAsync(await PersonAsync(school, "Alpa", "male"), section, 11);
        foreach (var (form, query) in new[] { ("sf1-shs", $"sectionId={section}"), ("sf3-shs", $"sectionId={section}"), ("sf4-shs", "schoolYear=2027&month=2027-07"), ("sf7-shs", "schoolYear=2027") })
        {
            var (sheets, check) = await DrawAsync(school, form, query, OfficialFile(form, official));

            var written = sheets.Values.SelectMany(s => s.Values).ToList();
            written.Should().Contain(v => v.Contains("Sample School of Kathang-isip"), form);
            if (form is "sf1-shs" or "sf3-shs")
            {
                written.Should().Contain("Alpa, Subok", form);
                check.GetProperty("changed").EnumerateArray().Select(c => c.GetProperty("reason").GetString()).Should().NotBeEmpty(form).And.NotContain(string.Empty);
            }
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task The_LIS_file_has_the_learners_of_a_section_or_of_the_school(bool official)
    {
        var school = await SchoolAsync();
        await school.EnrolAsync(await PersonAsync(school, "Alpa", "male", ("Lrn", "999900000012")));
        var file = OfficialFile("lis-private-2015", official);
        foreach (var query in new[] { $"sectionId={school.Section}", "schoolYear=2027" })
        {
            var (sheets, check) = await DrawAsync(school, "lis-private-2015", query, file);

            sheets["Private Schools"].Should().Contain(new Dictionary<string, string>
            {
                ["B8"] = "Sample School of Kathang-isip", ["A11"] = "999900000012", ["B11"] = "Alpa", ["C11"] = "Subok", ["F11"] = "M", ["H11"] = "Grade 7", ["I11"] = "Sample Narra",
            }).And.NotContainKeys("B12", "P11", "J11");
            Notes(check).Should().Contain(n => n.Contains("Nobody has confirmed"));
        }

        await ShouldBeAsync(await SendAsync(school.Registrar, "lis-private-2015/fill", file), HttpStatusCode.BadRequest);
        await ShouldBeAsync(await SendAsync(school.Registrar, $"lis-private-2015/fill?sectionId={Guid.NewGuid()}", file), HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task The_enrolment_form_comes_back_as_a_Word_file_with_how_to_print_it()
    {
        var file = OfficialFile("beef", official: true);
        var school = await SchoolAsync();
        var learner = await PersonAsync(school, "Alpa", "male");

        var response = await SendAsync(school.Registrar, $"beef/fill?learnerId={learner}", file);

        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync(Ct));
        response.Content.Headers.ContentType!.MediaType.Should().EndWith("wordprocessingml.document");
        response.Content.Headers.ContentDisposition!.FileName.Should().Contain("beef.docx");
        var check = JsonDocument.Parse(await ShouldBeAsync(await SendAsync(school.Registrar, $"beef/check?learnerId={learner}", file), HttpStatusCode.OK)).RootElement;
        check.GetProperty("printNote").GetString().Should().Contain("Arial Narrow");
        check.GetProperty("problems").GetArrayLength().Should().Be(0);
        Reasons(check).Should().NotBeEmpty().And.NotContain(r => r.EndsWith(BlankParts.NoReason)).And.Contain(r => r.StartsWith("learner.lrn: The learner has no LRN yet."));
        (await ShouldBeAsync(await SendAsync(school.Registrar, $"beef/fill?learnerId={learner}", MadeUpBlank.Of("sf5")), HttpStatusCode.UnprocessableEntity)).Should().Contain("not the original file");
    }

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

    private static Task<Guid> PersonAsync(TestSchool school, string lastName, string sex, params (string Field, object Value)[] more)
    {
        var data = LearnerData(lastName);
        data["Sex"] = sex;
        more.ToList().ForEach(m => data[m.Field] = m.Value);
        return school.AddAsync(school.Registrar, SchoolTypes.Learner, data);
    }

    private static byte[] OfficialFile(string form, bool official)
    {
        if (!official)
        {
            return MadeUpBlank.Of(form);
        }

        var name = OfficialForms.Find(form)!.Blank!.Name;
        var folder = Environment.GetEnvironmentVariable("PHSCHOOL_BLANKS");
        Assert.SkipWhen(string.IsNullOrEmpty(folder) || !File.Exists(Path.Combine(folder, name)), $"PHSCHOOL_BLANKS names no folder with {name}.");
        return File.ReadAllBytes(Path.Combine(folder!, name));
    }
}
