using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;
using PhSchool.Module.ContentTypes;
using PhSchool.Module.Hooks;
using PhSchool.Module.Loading;
using PhSchool.Module.Roles;
using Xunit;
using static PhSchool.Module.Tests.ClassRecord;
using static PhSchool.Module.Tests.TestSchool;

namespace PhSchool.Module.Tests;

[Collection(nameof(SchoolCollection))]
public class ClearingTests(SchoolHost host)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_cleared_score_is_missing_and_never_zero_and_its_value_stays_readable_with_who_and_why()
    {
        var (school, record, learner) = await StartedAsync();
        await record.FillAsync(learner);
        var score = await ScoreOfAsync(school, record.Items[2]);

        var cleared = JsonDocument.Parse(await ShouldBeAsync(await ClearAsync(school.Teacher, "scores", score), HttpStatusCode.OK)).RootElement;

        cleared.GetProperty("by").GetGuid().Should().Be(UserIdOf(school.Teacher));
        var grade = await record.GradeOfAsync(learner);
        grade.GetProperty("grade").ValueKind.Should().Be(JsonValueKind.Null);
        grade.GetProperty("state").GetString().Should().Be("Held");
        var stored = (await school.StoredAsync(score))!.Data;
        Convert.ToDecimal(stored["Points"], System.Globalization.CultureInfo.InvariantCulture).Should().Be(45m);
        stored["ClearReason"].Should().Be("Sample wrong learner");
        (await ShouldBeAsync(await school.Principal.GetAsync($"/api/contents/{score}/history", Ct), HttpStatusCode.OK))
            .Should().Contain("Sample wrong learner").And.Contain("45").And.Contain(UserIdOf(school.Teacher).ToString());
        await ShouldBeAsync(await ClearAsync(school.Teacher, "scores", score), HttpStatusCode.Conflict);

        // The cell is empty again, so the right score goes in as a first one, and the reason goes away with the clearing.
        await ShouldBeAsync(await record.SaveAsync(school.Teacher, Row(record.Items[2], learner, 45m)), HttpStatusCode.OK);
        (await record.GradeOfAsync(learner)).GetProperty("grade").GetInt32().Should().Be(Grade);
        (await school.StoredAsync(score))!.Data.Keys.Should().BeEquivalentTo(["Item", "Class", "Enrolment", "Points"]);
    }

    [Fact]
    public async Task Only_the_teacher_of_the_class_clears_a_score_and_says_why_and_not_in_a_locked_term()
    {
        var (school, record, learner) = await StartedAsync();
        await record.FillAsync(learner);
        var score = await ScoreOfAsync(school, record.Items[0]);
        var other = await OpenAsync(host);

        await ShouldBeAsync(await ClearAsync(await school.SignInAsync(SchoolRoles.Teacher), "scores", score), HttpStatusCode.NotFound);
        await ShouldBeAsync(await ClearAsync(other.Teacher, "scores", score), HttpStatusCode.NotFound);
        foreach (var by in new[] { school.Registrar, school.Principal, school.Auditor, school.Cashier })
        {
            await ShouldBeAsync(await ClearAsync(by, "scores", score), HttpStatusCode.Forbidden);
        }

        await ShouldBeAsync(await ClearAsync(school.Teacher, "scores", score, " "), HttpStatusCode.BadRequest);
        await ShouldBeAsync(await record.LockAsync(school.Teacher), HttpStatusCode.OK);
        (await ShouldBeAsync(await ClearAsync(school.Teacher, "scores", score), HttpStatusCode.BadRequest)).Should().Contain(GradeHook.TermIsLocked);
        (await record.GradeOfAsync(learner)).GetProperty("grade").GetInt32().Should().Be(Grade);
    }

    [Fact]
    public async Task A_caller_of_the_entries_route_cannot_say_who_cleared_or_change_the_value_with_it()
    {
        var (school, record, learner) = await StartedAsync();
        await record.FillAsync(learner);
        var score = await ScoreOfAsync(school, record.Items[0]);

        await ShouldBeAsync(await school.UpdateAsync(school.Teacher, score, ("Cleared", true), ("ClearReason", "Sample"), ("Points", 1)), HttpStatusCode.BadRequest);
        await ShouldBeAsync(await school.UpdateAsync(school.Teacher, score, ("Cleared", true)), HttpStatusCode.BadRequest);
        await ShouldBeAsync(
            await school.UpdateAsync(school.Teacher, score, ("Cleared", true), ("ClearReason", "Sample"), ("ClearedBy", UserIdOf(school.Principal)), ("ClearedAt", "1999")), HttpStatusCode.OK);

        var stored = (await school.StoredAsync(score))!.Data;
        stored["ClearedBy"].ToString().Should().Be(UserIdOf(school.Teacher).ToString());
        stored["ClearedAt"].ToString().Should().NotBe("1999");
    }

    [Fact]
    public async Task An_excuse_or_a_grade_from_another_school_can_follow_a_cleared_score()
    {
        var (school, record, learner) = await StartedAsync();
        await ShouldBeAsync(await record.SaveAsync(school.Teacher, Row(record.Items[0], learner, 5m)), HttpStatusCode.OK);
        object Outside() => new { Class = record.Id, record.Term, Enrolment = learner, School = "Sample Other School", Grade = 91, Evidence = "Sample" };
        await ShouldBeAsync(await CreateAsync(school.Registrar, SchoolTypes.OutsideGrade, Outside()), HttpStatusCode.BadRequest);

        await ShouldBeAsync(await ClearAsync(school.Teacher, "scores", await ScoreOfAsync(school, record.Items[0])), HttpStatusCode.OK);

        await ShouldBeAsync(await CreateAsync(school.Registrar, SchoolTypes.OutsideGrade, Outside()), HttpStatusCode.OK);
        (await record.GradeOfAsync(learner)).GetProperty("grade").GetInt32().Should().Be(91);
    }

    [Fact]
    public async Task A_cleared_attendance_mark_counts_for_nothing_and_only_the_adviser_clears_it()
    {
        var (school, _, learner) = await StartedAsync();
        object Mark(string day) => new { Enrolment = learner, school.Section, Day = day, Mark = "absent" };
        var mark = await school.AddAsync(school.Teacher, SchoolTypes.AttendanceDay, Mark("2027-07-05"));
        await school.AddAsync(school.Teacher, SchoolTypes.AttendanceDay, Mark("2027-07-06"));
        var other = await OpenAsync(host);
        (await MonthAsync(school, learner)).Should().Be((2, 2, 0));

        await ShouldBeAsync(await ClearAsync(await school.SignInAsync(SchoolRoles.Teacher), "attendance", mark), HttpStatusCode.NotFound);
        await ShouldBeAsync(await ClearAsync(other.Teacher, "attendance", mark), HttpStatusCode.NotFound);
        foreach (var by in new[] { school.Registrar, school.Principal, school.Auditor })
        {
            await ShouldBeAsync(await ClearAsync(by, "attendance", mark), HttpStatusCode.Forbidden);
        }

        await ShouldBeAsync(await ClearAsync(school.Teacher, "attendance", mark), HttpStatusCode.OK);

        (await MonthAsync(school, learner)).Should().Be((1, 1, 0));
        (await school.StoredAsync(mark))!.Data["Mark"].Should().Be("absent");
        await ShouldBeAsync(await school.UpdateAsync(school.Teacher, mark, ("Mark", "present"), ("Cleared", false)), HttpStatusCode.OK);
        (await MonthAsync(school, learner)).Should().Be((2, 2, 1));
    }

    [Fact]
    public async Task Attendance_closes_with_the_last_class_that_locks_the_term_and_not_with_the_first()
    {
        var (school, record, learner) = await StartedAsync();
        var mark = await school.AddAsync(school.Teacher, SchoolTypes.AttendanceDay, new { Enrolment = learner, school.Section, Day = "2027-07-05", Mark = "late" });
        await ShouldBeAsync(await record.LockAsync(school.Teacher), HttpStatusCode.OK);
        await school.AddAsync(school.Teacher, SchoolTypes.AttendanceDay, new { Enrolment = learner, school.Section, Day = "2027-07-06", Mark = "late" });

        await ShouldBeAsync(await school.Teacher.PostAsync($"/api/schools/classes/{school.Class}/terms/{school.Term}/lock", null, Ct), HttpStatusCode.OK);

        (await ShouldBeAsync(await ClearAsync(school.Teacher, "attendance", mark), HttpStatusCode.BadRequest)).Should().Contain(AttendanceHook.TermIsClosed);
        await ShouldBeAsync(await CreateAsync(school.Teacher, SchoolTypes.AttendanceDay, new { Enrolment = learner, school.Section, Day = "2027-07-07", Mark = "late" }), HttpStatusCode.BadRequest);
        await ShouldBeAsync(
            await CreateAsync(school.Teacher, SchoolTypes.AttendanceDay, new { Enrolment = learner, school.Section, Day = "2027-09-20", Mark = "late" }), HttpStatusCode.OK, "that day is in no locked term");
    }

    private static Task<HttpResponseMessage> ClearAsync(HttpClient by, string what, Guid id, string reason = "Sample wrong learner") =>
        by.PostAsJsonAsync($"/api/schools/{what}/{id}/clear", new { reason }, Ct);

    private static async Task<Guid> ScoreOfAsync(TestSchool school, Guid item) =>
        (await ListIdsAsync(school.Principal, SchoolTypes.Score, $"&filter[Item][eq]={item}")).Single();

    /// <summary>The marks of July as the forms load them, and the days and days present as they count them.</summary>
    private async Task<(int Marks, int Days, int Present)> MonthAsync(TestSchool school, Guid enrolment)
    {
        await using var session = host.OpenSession(school.Slug);
        var entries = new SchoolEntries(session);
        var marks = await entries.AttendanceOfMonthAsync(school.Section, new DateOnly(2027, 7, 1), Ct);
        var learner = await entries.EnrolmentsAsync([(await school.StoredAsync(enrolment))!], Ct);
        var month = (await entries.MonthlyAttendanceAsync(learner, Ct)).SingleOrDefault();
        return (marks.Count, month?.SchoolDays ?? 0, month?.DaysPresent ?? 0);
    }

    private async Task<(TestSchool School, ClassRecord Record, Guid Learner)> StartedAsync()
    {
        var school = await OpenAsync(host);
        return (school, await StartAsync(school), await school.EnrolAsync(await school.AddLearnerAsync()));
    }
}
