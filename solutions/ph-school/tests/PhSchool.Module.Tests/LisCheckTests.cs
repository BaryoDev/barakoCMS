using System.Net;
using System.Text.Json;
using FluentAssertions;
using PhSchool.Module.ContentTypes;
using Xunit;
using static PhSchool.Module.Tests.TestSchool;

namespace PhSchool.Module.Tests;

[Collection(nameof(SchoolCollection))]
public class LisCheckTests(SchoolHost host)
{
    private const string Mother = "Ina Halimbawa";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task The_check_names_the_learner_what_is_wrong_and_what_to_do()
    {
        var school = await OpenAsync(host);
        var whole = await CompleteAsync(school, "Alpa", "999900000001");
        var bare = await school.AddLearnerAsync("Beta");
        await school.EnrolAsync(bare);
        var alike = await CompleteAsync(school, "Álpa", "999900000002");
        var left = await school.EnrolAsync(await school.AddLearnerAsync("Umalis"));
        await ShouldBeAsync(await StepAsync(school.Registrar, left, "TransferredOut", "2027-08-01", "Sample reason"), HttpStatusCode.OK);
        await school.ApplyAsync(await school.AddLearnerAsync("Aplikante"));

        var report = await ReadAsync(school.Registrar, $"/api/schools/lis/check?sectionId={school.Section}&pageSize=100");

        report.GetProperty("schoolYear").GetString().Should().Be("2027-2028");
        report.GetProperty("learners").GetInt32().Should().Be(3, "who left or only applied is not typed in the LIS");
        CodesOf(report, bare).Should().BeEquivalentTo(
            "LIS-LRN-MISSING", "LIS-MIDDLE-NAME-MISSING", "LIS-FIRST-ATTENDANCE-MISSING", "LIS-MOTHERS-MAIDEN-NAME-MISSING", "LIS-GUARDIAN-MISSING",
            "LIS-GUARDIAN-RELATIONSHIP-MISSING");
        CodesOf(report, whole).Should().Equal("LIS-MAYBE-SAME-PERSON");
        CodesOf(report, alike).Should().Equal("LIS-MAYBE-SAME-PERSON");
        var twice = Findings(report).Single(f => LearnerOf(f) == whole);
        twice.GetProperty("others")[0].GetProperty("learnerId").GetGuid().Should().Be(alike);
        twice.GetProperty("learner").GetProperty("section").GetString().Should().Be("Sample Narra");
        twice.GetProperty("severity").GetString().Should().Be("Warning");
        twice.GetProperty("source").GetProperty("title").GetString().Should().NotBeEmpty();
        (report.GetProperty("errors").GetInt32() + report.GetProperty("warnings").GetInt32()).Should().Be(8).And.Be(report.GetProperty("totalItems").GetInt32());
        report.GetRawText().Should().NotContain("99990000000").And.NotContain(Mother).And.NotContain("Ama Halimbawa");
        (await ReadAsync(school.Registrar, $"/api/schools/lis/check?sectionId={school.Section}&pageSize=2&page=2")).GetProperty("items").GetArrayLength().Should().Be(2);
    }

    [Fact]
    public async Task A_whole_year_is_checked_across_its_sections_and_a_day_of_another_year_is_seen()
    {
        var school = await OpenAsync(host);
        var other = await school.AddSectionAsync("Sample Molave", school.Teacher);
        var one = await CompleteAsync(school, "Alpa", "999900000001");
        var two = await CompleteAsync(school, "Alpa", "999900000002", other, "2026-06-15");

        var section = await ReadAsync(school.Registrar, $"/api/schools/lis/check?sectionId={school.Section}");
        var year = await ReadAsync(school.Registrar, "/api/schools/lis/check?schoolYear=2027");

        section.GetProperty("totalItems").GetInt32().Should().Be(0);
        year.GetProperty("learners").GetInt32().Should().Be(2);
        CodesOf(year, one).Should().Equal("LIS-SAME-PERSON");
        CodesOf(year, two).Should().BeEquivalentTo("LIS-SAME-PERSON", "LIS-FIRST-ATTENDANCE-UNLIKELY");
        foreach (var asked in new[] { "", $"?sectionId={school.Section}&schoolYear=2027" })
        {
            await ShouldBeAsync(await school.Registrar.GetAsync($"/api/schools/lis/check{asked}", Ct), HttpStatusCode.BadRequest);
        }

        await ShouldBeAsync(await school.Registrar.GetAsync("/api/schools/lis/check?schoolYear=2031", Ct), HttpStatusCode.NotFound);
        foreach (var caller in new[] { school.Teacher, school.Cashier, school.Principal, school.Auditor })
        {
            await ShouldBeAsync(await caller.GetAsync("/api/schools/lis/check?schoolYear=2027", Ct), HttpStatusCode.Forbidden);
        }
    }

    [Fact]
    public async Task Only_the_registrar_and_the_principal_see_the_mothers_name_and_the_mother_tongue()
    {
        var school = await OpenAsync(host);
        var learner = await CompleteAsync(school, "Alpa", "999900000001");

        foreach (var (caller, sees) in new[] { (school.Registrar, true), (school.Principal, true), (school.Cashier, false), (school.Auditor, false) })
        {
            var data = (await ReadAsync(caller, $"/api/contents/{learner}")).GetProperty("data");
            data.TryGetProperty("LastName", out _).Should().BeTrue();
            data.TryGetProperty("MothersMaidenName", out _).Should().Be(sees);
            data.TryGetProperty("MotherTongue", out _).Should().Be(sees);
        }
    }

    private static async Task<Guid> CompleteAsync(TestSchool school, string lastName, string lrn, Guid? section = null, string firstDay = "2027-06-15")
    {
        var data = LearnerData(lastName, lrn);
        data["MiddleName"] = "Katha";
        data["MothersMaidenName"] = Mother;
        data["MotherTongue"] = "Sample tongue";
        var learner = await school.AddAsync(school.Registrar, SchoolTypes.Learner, data);
        await school.AddAsync(school.Registrar, SchoolTypes.Guardian, new { Learner = learner, Name = "Ama Halimbawa", Relationship = "parent" });
        var enrolment = await school.EnrolAsync(learner, section);
        await ShouldBeAsync(await school.UpdateAsync(school.Registrar, enrolment, ("FirstAttendance", firstDay)), HttpStatusCode.OK);
        return learner;
    }

    private static List<JsonElement> Findings(JsonElement report) => [.. report.GetProperty("items").EnumerateArray()];

    private static Guid LearnerOf(JsonElement finding) => finding.GetProperty("learner").GetProperty("learnerId").GetGuid();

    private static List<string?> CodesOf(JsonElement report, Guid learner) => [.. Findings(report).Where(f => LearnerOf(f) == learner).Select(f => f.GetProperty("code").GetString())];
}
