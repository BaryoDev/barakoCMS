using System.Net;
using System.Text.Json;
using FluentAssertions;
using PhSchool.Module.ContentTypes;
using Xunit;
using static PhSchool.Module.Tests.TestSchool;
using static PhSchool.Module.Tests.YearSchool;

namespace PhSchool.Module.Tests;

[Collection(nameof(SchoolCollection))]
public class AwardTests(SchoolHost host)
{
    private const string Reading = "Sample Reading";
    private const string Numbers = "Sample Numbers";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task The_awards_name_who_qualifies_who_does_not_and_who_cannot_be_decided()
    {
        var year = await StartAsync(host, 7, Reading, Numbers);
        async Task<Guid> With(string name, int reading, int numbers, bool? derogatory)
        {
            var learner = await year.EnrolAsync(name);
            await year.GradeAsync(learner, Reading, reading, reading, reading);
            await year.GradeAsync(learner, Numbers, numbers, numbers, numbers);
            if (derogatory is { } record)
            {
                await year.School.AddAsync(year.School.Principal, SchoolTypes.AwardClearance, new { Enrolment = learner, HasDerogatoryRecord = record });
            }

            return learner;
        }

        // By hand: averages of 94, 94, 94, 94, 85 and 89.5, which is 90, and one final grade of 79.
        await With("Zapanta", 95, 93, false);
        await With("Abad", 93, 95, false);
        await With("Tala", 93, 95, true);
        await With("Wala", 93, 95, null);
        await With("Baba", 90, 80, false);
        await With("Kulang", 100, 79, false);
        (await ReadAsync(year.School.Principal, "/api/schools/awards?schoolYear=2027&gradeLevel=7")).GetProperty("awardees").GetArrayLength().Should().Be(0, "no term is locked");
        await year.LockAsync();

        var awards = await ReadAsync(year.School.Principal, "/api/schools/awards?schoolYear=2027&gradeLevel=7");

        awards.GetProperty("learners").GetInt32().Should().Be(6);
        Names(awards.GetProperty("awardees")).Should().Equal("Abad, Subok", "Zapanta, Subok");
        var waits = awards.GetProperty("notDecided").EnumerateArray().Should().ContainSingle().Subject;
        waits.GetProperty("learner").GetProperty("displayName").GetString().Should().Be("Wala, Subok");
        Texts(waits, "reasons")[0].Should().Contain("derogatory");
        var not = awards.GetProperty("notQualified").EnumerateArray().ToDictionary(r => r.GetProperty("learner").GetProperty("displayName").GetString()!, r => string.Join(' ', Texts(r, "reasons")));
        not.Should().HaveCount(3);
        not["Baba, Subok"].Should().Contain("below 90");
        not["Kulang, Subok"].Should().Contain("below 80").And.NotContain("below 90");
        not["Tala, Subok"].Should().Contain("derogatory");

        var areas = awards.GetProperty("learningAreas").EnumerateArray().ToDictionary(a => a.GetProperty("learningArea").GetString()!);
        areas.Should().HaveCount(2);
        areas[Reading].GetProperty("grade").GetInt32().Should().Be(100);
        Names(areas[Reading].GetProperty("awardees")).Should().Equal("Kulang, Subok");
        Names(areas[Numbers].GetProperty("awardees")).Should().Equal("Abad, Subok", "Tala, Subok", "Wala, Subok");

        foreach (var by in new[] { year.School.Teacher, year.School.Cashier, year.School.Auditor, year.School.HealthOfficer })
        {
            await ShouldBeAsync(await by.GetAsync("/api/schools/awards?schoolYear=2027&gradeLevel=7", Ct), HttpStatusCode.Forbidden);
        }
    }

    [Fact]
    public async Task A_learner_without_every_grade_waits_and_so_does_the_highest_grade_of_the_batch()
    {
        var year = await StartAsync(host, 7, Reading);
        var learner = await year.EnrolAsync("Tapos");
        await year.GradeAsync(learner, Reading, 95, 95, 95);
        await year.School.AddAsync(year.School.Principal, SchoolTypes.AwardClearance, new { Enrolment = learner, HasDerogatoryRecord = false });
        await year.GradeAsync(await year.EnrolAsync("Kulang"), Reading, 96, 96);
        await year.LockAsync();

        var awards = await ReadAsync(year.School.Registrar, "/api/schools/awards?schoolYear=2027&gradeLevel=7");

        Names(awards.GetProperty("awardees")).Should().Equal("Tapos, Subok");
        awards.GetProperty("notDecided").GetArrayLength().Should().Be(1);
        var area = awards.GetProperty("learningAreas").EnumerateArray().Should().ContainSingle().Subject;
        area.GetProperty("awardees").GetArrayLength().Should().Be(0);
        Texts(area, "reasons").Should().ContainSingle().Which.Should().Contain("Kulang, Subok");
    }

    [Fact]
    public async Task A_learner_without_credit_gets_no_award_and_the_reason_is_said()
    {
        var year = await StartAsync(host, 7, Reading);
        var (without, waits, next) = (await year.EnrolAsync("Walang-kredito"), await year.EnrolAsync("Hintay"), await year.EnrolAsync("Sunod"));
        foreach (var (learner, grade, absent) in new[] { (without, 98, 2), (waits, 97, 2), (next, 95, 0) })
        {
            await year.GradeAsync(learner, Reading, grade, grade, grade);
            await year.AttendAsync(learner, absent);
            await year.School.AddAsync(year.School.Principal, SchoolTypes.AwardClearance, new { Enrolment = learner, HasDerogatoryRecord = false });
        }

        await year.LockAsync();
        await ShouldBeAsync(await year.DecideAsync(without, "absences", ("Exempted", false)), HttpStatusCode.OK);
        async Task<JsonElement> AwardsAsync() => await ReadAsync(year.School.Principal, "/api/schools/awards?schoolYear=2027&gradeLevel=7");

        var awards = await AwardsAsync();
        Names(awards.GetProperty("awardees")).Should().Equal("Sunod, Subok");
        Texts(awards.GetProperty("notQualified").EnumerateArray().Should().ContainSingle().Subject, "reasons")[0].Should().Contain("retained").And.Contain("no credit because of absences");
        Texts(awards.GetProperty("notDecided").EnumerateArray().Should().ContainSingle().Subject, "reasons")[0].Should().Contain("has not decided");
        var area = awards.GetProperty("learningAreas")[0];
        area.GetProperty("awardees").GetArrayLength().Should().Be(0);
        Texts(area, "reasons").Should().ContainSingle().Which.Should().StartWith("Hintay, Subok");

        await ShouldBeAsync(await year.DecideAsync(waits, "absences", ("Exempted", true), ("Document", "Sample medical certificate")), HttpStatusCode.OK);
        area = (await AwardsAsync()).GetProperty("learningAreas")[0];
        area.GetProperty("grade").GetInt32().Should().Be(97);
        Names(area.GetProperty("awardees")).Should().Equal("Hintay, Subok");
    }

    [Fact]
    public async Task A_level_without_numbers_has_no_academic_award()
    {
        var year = await StartAsync(host, 1, Reading);
        await year.EnrolAsync();

        var awards = await ReadAsync(year.School.Principal, "/api/schools/awards?schoolYear=2027&gradeLevel=1");

        Texts(awards, "notes").Should().Contain(n => n.Contains("no academic award"));
        awards.GetProperty("awardees").GetArrayLength().Should().Be(0);
        await ShouldBeAsync(await year.School.Principal.GetAsync("/api/schools/awards?schoolYear=2031&gradeLevel=1", Ct), HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task The_grades_of_a_section_have_every_area_the_locks_and_the_end_of_the_year()
    {
        var year = await StartAsync(host, 7, Reading, Numbers);
        var learner = await year.EnrolAsync();
        await year.GradeAsync(learner, Reading, 85, 90, 88);
        await year.GradeAsync(learner, Numbers, 80, 82);
        await year.LockAsync();

        var all = await ReadAsync(year.School.Teacher, $"/api/schools/sections/{year.Section}/grades");
        all.GetProperty("learningAreas").GetArrayLength().Should().Be(2);
        var row = all.GetProperty("learners").EnumerateArray().Should().ContainSingle().Subject;
        row.GetProperty("grades").GetArrayLength().Should().Be(6);
        var finals = row.GetProperty("yearEnd").GetProperty("finals").EnumerateArray().ToDictionary(f => f.GetProperty("learningArea").GetString()!);
        finals[Reading].GetProperty("grade").GetInt32().Should().Be(88);
        finals[Numbers].GetProperty("grade").ValueKind.Should().Be(JsonValueKind.Null);
        Texts(finals[Numbers], "reasons").Should().NotBeEmpty();
        row.GetProperty("yearEnd").GetProperty("generalAverage").ValueKind.Should().Be(JsonValueKind.Null);

        var one = await ReadAsync(year.School.Auditor, $"/api/schools/sections/{year.Section}/grades?termId={year.Terms[0]}");
        one.GetProperty("learners")[0].GetProperty("grades").EnumerateArray().Select(g => g.GetProperty("grade").GetInt32()).Should().BeEquivalentTo([85, 80]);
        one.GetProperty("learners")[0].GetProperty("yearEnd").ValueKind.Should().Be(JsonValueKind.Null);
        await ShouldBeAsync(await year.School.Cashier.GetAsync($"/api/schools/sections/{year.Section}/grades", Ct), HttpStatusCode.Forbidden);
    }

    private static IEnumerable<string> Names(JsonElement learners) => learners.EnumerateArray().Select(l => l.GetProperty("displayName").GetString()!);
}
