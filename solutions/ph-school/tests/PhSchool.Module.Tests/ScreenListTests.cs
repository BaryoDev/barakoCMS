using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;
using PhSchool.Module.ContentTypes;
using PhSchool.Module.Roles;
using Xunit;
using static PhSchool.Module.Tests.TestSchool;

namespace PhSchool.Module.Tests;

/// <summary>The two answers a screen fills from at once: the marks of a section, and what was entered for a class.</summary>
[Collection(nameof(SchoolCollection))]
public class ScreenListTests(SchoolHost host)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task The_marks_of_a_section_come_by_day_with_the_cleared_ones_and_no_day_or_section_beside_them()
    {
        var school = await OpenAsync(host);
        var learner = await school.EnrolAsync(await school.AddLearnerAsync("Alpa"));
        var elsewhere = await school.AddSectionAsync("Sample Molave", school.Teacher);
        var other = await school.EnrolAsync(await school.AddLearnerAsync("Beta"), elsewhere);
        Task<Guid> Mark(Guid enrolment, Guid section, string day, string mark, string? remarks = null) => school.AddAsync(
            school.Teacher, SchoolTypes.AttendanceDay, new Dictionary<string, object?> { ["Enrolment"] = enrolment, ["Section"] = section, ["Day"] = day, ["Mark"] = mark, ["Remarks"] = remarks });
        var last = await Mark(learner, school.Section, "2027-07-30", "late", "Sample remark");
        var first = await Mark(learner, school.Section, "2027-07-01", "present");
        var cleared = await Mark(learner, school.Section, "2027-07-02", "absent");
        await ShouldBeAsync(await school.Teacher.PostAsJsonAsync($"/api/schools/attendance/{cleared}/clear", new { reason = "Sample" }, Ct), HttpStatusCode.OK);
        await Mark(learner, school.Section, "2027-06-30", "present");
        await Mark(learner, school.Section, "2027-07-31", "present");
        await Mark(other, elsewhere, "2027-07-02", "present");

        foreach (var by in new[] { school.Teacher, school.Registrar, school.Principal })
        {
            var marks = (await ReadAsync(by, Marks(school.Section, "2027-07-01", "2027-07-30"))).GetProperty("marks").EnumerateArray().ToList();
            marks.Select(Row).Should().Equal(
                (first, learner, "2027-07-01", "present", null, false), (cleared, learner, "2027-07-02", "absent", null, true), (last, learner, "2027-07-30", "late", "Sample remark", false));
        }
    }

    [Fact]
    public async Task Only_who_may_read_the_marks_of_a_section_gets_them()
    {
        var school = await OpenAsync(host);
        var path = Marks(school.Section, "2027-07-01", "2027-07-30");
        await ShouldBeAsync(await school.Teacher.GetAsync(path, Ct), HttpStatusCode.OK);

        // Somebody who teaches a class of the section and does not advise it.
        var colleague = await school.SignInAsync(SchoolRoles.Teacher);
        await school.AddClassAsync(school.Section, colleague, "SAMPLE-C");
        await ShouldBeAsync(await colleague.GetAsync(path, Ct), HttpStatusCode.NotFound);
        await ShouldBeAsync(await (await OpenAsync(host)).Principal.GetAsync(path, Ct), HttpStatusCode.NotFound);
        await ShouldBeAsync(await school.Cashier.GetAsync(path, Ct), HttpStatusCode.Forbidden);

        // A role that lists sections and has no rule for attendance.
        var clerk = await StaffRoles.SignInWithAsync(host, school, SchoolTypes.Guardian, [SchoolCapabilities.ReadClassList], SchoolTypes.Section);
        await ShouldBeAsync(await clerk.GetAsync(path, Ct), HttpStatusCode.NotFound);
    }

    [Theory]
    [InlineData("from=2027-07-01&to=2027-08-31", HttpStatusCode.OK, "marks")]
    [InlineData("from=2027-07-01&to=2027-09-01", HttpStatusCode.BadRequest, "at most 62 days")]
    [InlineData("from=2027-07-02&to=2027-07-01", HttpStatusCode.BadRequest, "before the first")]
    [InlineData("from=2027-07-02", HttpStatusCode.BadRequest, "Say the last day")]
    [InlineData("to=2027-07-02", HttpStatusCode.BadRequest, "Say the first day")]
    public async Task Marks_are_asked_for_sixty_two_days_at_most(string days, HttpStatusCode expected, string says)
    {
        var school = await OpenAsync(host);
        (await ShouldBeAsync(await school.Teacher.GetAsync($"/api/schools/sections/{school.Section}/attendance?{days}", Ct), expected)).Should().Contain(says);
    }

    [Fact]
    public async Task What_was_entered_for_a_class_comes_for_one_term_with_the_ids()
    {
        var school = await OpenAsync(host);
        var second = await school.AddTermAsync(2, "2027-10-04", "2027-12-17");
        var learner = await school.EnrolAsync(await school.AddLearnerAsync());
        var record = await ClassRecord.StartAsync(school);
        await record.FillAsync(learner);
        var quiz = await school.AddAsync(school.Teacher, SchoolTypes.ClassRecordItem, new { Class = record.Id, Term = second, Component = "written-work", Title = "Sample later quiz", HighestPossibleScore = 10.5m, GivenOn = "2027-10-08" });
        var excuse = await school.AddAsync(school.Principal, SchoolTypes.ScoreExcuse, new { Item = quiz, Class = record.Id, Enrolment = learner, Reason = "Sample reason" });

        foreach (var by in new[] { school.Teacher, school.Registrar, school.Principal, school.Auditor })
        {
            var now = await ReadAsync(by, $"/api/schools/classes/{record.Id}/records?termId={school.Term}");
            Ids(now, "items").Should().BeEquivalentTo(record.Items);
            now.GetProperty("scores").EnumerateArray().Select(s => (s.GetProperty("itemId").GetGuid(), s.GetProperty("enrolmentId").GetGuid(), s.GetProperty("points").GetDecimal()))
                .Should().BeEquivalentTo(record.Items.Zip(ClassRecord.Usual, (item, points) => (item, learner, points)));
            Ids(now, "excuses").Should().BeEmpty();

            var later = await ReadAsync(by, $"/api/schools/classes/{record.Id}/records?termId={second}");
            later.GetProperty("items").EnumerateArray().Should().ContainSingle().Which.GetRawText().Should().Be(
                $$"""{"id":"{{quiz}}","termId":"{{second}}","component":"written-work","title":"Sample later quiz","highestPossibleScore":10.5,"givenOn":"2027-10-08"}""");
            Ids(later, "scores").Should().BeEmpty();
            Ids(later, "excuses").Should().Equal(excuse);
            later.GetProperty("excuses")[0].GetProperty("approvedBy").GetGuid().Should().Be(UserIdOf(school.Principal));

            var all = await ReadAsync(by, $"/api/schools/classes/{record.Id}/records");
            Ids(all, "items").Should().HaveCount(record.Items.Count + 1).And.EndWith(quiz);
            Ids(all, "scores").Should().HaveCount(record.Items.Count);
        }
    }

    [Fact]
    public async Task The_ratings_of_a_class_come_with_their_entries_and_the_ones_for_the_year()
    {
        var school = await OpenAsync(host);
        var second = await school.AddTermAsync(2, "2027-10-04", "2027-12-17");
        var section = await school.AddSectionAsync("Sample Sampaguita", school.Teacher, grade: 1);
        var taught = await school.AddClassAsync(section, school.Teacher, "SAMPLE-R");
        var learner = await school.EnrolAsync(await school.AddLearnerAsync(), section, 1);
        Task<Guid> Rate(Guid term, string code) => school.AddAsync(
            school.Teacher, SchoolTypes.LearningRating, new { Class = taught, Term = term, Enrolment = learner, Code = code, Narrative = "Sample narrative" });
        var first = await Rate(school.Term, "B");
        var later = await Rate(second, "A");
        var year = await school.AddAsync(school.Teacher, SchoolTypes.YearEndRating, new { Class = taught, Enrolment = learner, Code = "A" });
        await ShouldBeAsync(await school.Teacher.PostAsJsonAsync($"/api/schools/ratings/{later}/clear", new { reason = "Sample" }, Ct), HttpStatusCode.OK);

        var one = await ReadAsync(school.Teacher, $"/api/schools/classes/{taught}/records?termId={school.Term}");
        one.GetProperty("ratings").EnumerateArray().Should().ContainSingle().Which.GetRawText().Should().Be(
            $$"""{"id":"{{first}}","termId":"{{school.Term}}","enrolmentId":"{{learner}}","code":"B","narrative":"Sample narrative","cleared":false}""");
        one.GetProperty("yearEndRatings").EnumerateArray().Should().ContainSingle().Which.GetRawText().Should().Be(
            $$"""{"id":"{{year}}","enrolmentId":"{{learner}}","code":"A","cleared":false}""");
        var two = await ReadAsync(school.Teacher, $"/api/schools/classes/{taught}/records?termId={second}");
        two.GetProperty("ratings").EnumerateArray().Should().ContainSingle().Which.GetProperty("cleared").GetBoolean().Should().BeTrue();
    }

    [Fact]
    public async Task What_was_entered_for_a_class_is_only_for_who_may_read_it()
    {
        var school = await OpenAsync(host);
        var path = $"/api/schools/classes/{school.Class}/records?termId={school.Term}";
        await ShouldBeAsync(await school.Teacher.GetAsync(path, Ct), HttpStatusCode.OK);
        var colleague = await school.SignInAsync(SchoolRoles.Teacher);
        await ShouldBeAsync(await colleague.GetAsync(path, Ct), HttpStatusCode.NotFound);
        await ShouldBeAsync(await school.Cashier.GetAsync(path, Ct), HttpStatusCode.Forbidden);
        await ShouldBeAsync(await school.Principal.GetAsync($"/api/schools/classes/{school.Class}/records?termId={school.Section}", Ct), HttpStatusCode.NotFound);
        var earlier = await school.AddAsync(school.Registrar, SchoolTypes.SchoolYear, new { StartYear = 2026, AgeCutOff = "2026-10-31" });
        var old = await school.AddAsync(school.Registrar, SchoolTypes.Term, new { SchoolYear = earlier, Number = 1, Name = "Sample earlier term", StartsOn = "2026-06-15", EndsOn = "2026-09-11" });
        await ShouldBeAsync(await school.Principal.GetAsync($"/api/schools/classes/{school.Class}/records?termId={old}", Ct), HttpStatusCode.NotFound);

        // A role that may read the class and its items is told that the rest is kept from it, and not that there is none.
        await school.AddItemAsync();
        var clerk = await StaffRoles.SignInWithAsync(host, school, SchoolTypes.Guardian, [SchoolCapabilities.ReadGrades], SchoolTypes.Class, SchoolTypes.ClassRecordItem);
        var seen = await ReadAsync(clerk, path);
        Ids(seen, "items").Should().ContainSingle();
        foreach (var kept in new[] { "scores", "excuses", "ratings", "yearEndRatings" })
        {
            seen.GetProperty(kept).ValueKind.Should().Be(JsonValueKind.Null, kept);
        }
    }

    [Fact]
    public async Task A_field_a_role_may_not_read_stays_empty_in_both_answers()
    {
        var school = await OpenAsync(host);
        var learner = await school.EnrolAsync(await school.AddLearnerAsync());
        await school.AddAsync(school.Teacher, SchoolTypes.AttendanceDay, new { Enrolment = learner, school.Section, Day = "2027-07-01", Mark = "absent", Remarks = "Sample illness" });
        var item = await school.AddItemAsync();
        await school.AddAsync(school.Teacher, SchoolTypes.Score, new { Item = item, school.Class, Enrolment = learner, Points = 15 });
        var clerk = await StaffRoles.SignInWithAsync(
            host, school, SchoolTypes.Guardian, [SchoolCapabilities.ReadGrades, SchoolCapabilities.ReadClassList],
            SchoolTypes.Section, SchoolTypes.Class, "attendance-day/Enrolment,Day,Mark", "score/Item,Enrolment");

        var mark = (await ReadAsync(clerk, Marks(school.Section, "2027-07-01", "2027-07-01"))).GetProperty("marks").EnumerateArray().Should().ContainSingle().Which;
        mark.GetProperty("mark").GetString().Should().Be("absent");
        mark.GetProperty("remarks").ValueKind.Should().Be(JsonValueKind.Null);
        var records = await ReadAsync(clerk, $"/api/schools/classes/{school.Class}/records");
        records.GetProperty("scores").EnumerateArray().Should().ContainSingle().Which.GetProperty("points").ValueKind.Should().Be(JsonValueKind.Null);
    }

    private static string Marks(Guid section, string from, string to) => $"/api/schools/sections/{section}/attendance?from={from}&to={to}";

    private static List<Guid> Ids(JsonElement answer, string list) => [.. answer.GetProperty(list).EnumerateArray().Select(e => e.GetProperty("id").GetGuid())];

    private static (Guid, Guid, string?, string?, string?, bool) Row(JsonElement m) => (
        m.GetProperty("id").GetGuid(), m.GetProperty("enrolmentId").GetGuid(), m.GetProperty("day").GetString(), m.GetProperty("mark").GetString(),
        m.GetProperty("remarks").GetString(), m.GetProperty("cleared").GetBoolean());
}
