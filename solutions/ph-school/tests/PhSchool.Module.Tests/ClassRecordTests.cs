using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using barakoCMS.Models;
using FluentAssertions;
using Marten;
using PhSchool.Module.ContentTypes;
using PhSchool.Module.Grading;
using PhSchool.Module.Hooks;
using PhSchool.Module.Roles;
using Xunit;
using static PhSchool.Module.Tests.ClassRecord;
using static PhSchool.Module.Tests.TestSchool;

namespace PhSchool.Module.Tests;

[Collection(nameof(SchoolCollection))]
public class ClassRecordTests(SchoolHost host)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_school_role_that_may_create_every_score_still_writes_in_no_class_of_another_teacher()
    {
        var school = await OpenAsync(host);
        var record = await StartAsync(school);
        var learner = await school.EnrolAsync(await school.AddLearnerAsync());
        var (scorer, assessor) = (
            await StaffRoles.SignInWithAsync(host, school, SchoolTypes.Score, []), await StaffRoles.SignInWithAsync(host, school, SchoolTypes.ClassRecordItem, []));

        var score = await CreateAsync(scorer, SchoolTypes.Score, new { Item = record.Items[0], Class = record.Id, Enrolment = learner, Points = 1 });
        var item = await CreateAsync(assessor, SchoolTypes.ClassRecordItem, new { Class = record.Id, record.Term, Component = "written-work", Title = "Sample", HighestPossibleScore = 10, GivenOn = "2027-07-01" });

        (await ShouldBeAsync(score, HttpStatusCode.BadRequest)).Should().Contain(GradeHook.NotYourClass);
        (await ShouldBeAsync(item, HttpStatusCode.BadRequest)).Should().Contain(GradeHook.NotYourClass);
    }

    [Fact]
    public async Task Scores_of_a_class_are_saved_together_and_give_the_grade_worked_out_by_hand()
    {
        var (school, record, learner) = await StartedAsync();

        await record.FillAsync(learner);

        var grade = await record.GradeOfAsync(learner);
        grade.GetProperty("grade").GetInt32().Should().Be(Grade);
        grade.GetProperty("steps").GetProperty("initialGrade").GetDecimal().Should().Be(85.3m);
        grade.GetProperty("steps").GetProperty("components").EnumerateArray().Select(c => c.GetProperty("weightedScore").GetDecimal()).Should().Equal(16.0m, 45.0m, 24.3m);
        grade.GetProperty("reasons").GetArrayLength().Should().Be(0);
        (await record.StoredScoresAsync()).Should().HaveCount(6);

        // Sent again as they are, nothing is written, whatever the caller thinks was there.
        var again = JsonDocument.Parse(await ShouldBeAsync(
            await record.SaveAsync(school.Teacher, Row(record.Items[0], learner, 18m), Row(record.Items[1], learner, 22m, 22m)), HttpStatusCode.OK)).RootElement;
        again.GetProperty("saved").GetInt32().Should().Be(0);
        again.GetProperty("unchanged").GetInt32().Should().Be(2);
    }

    [Fact]
    public async Task A_missing_score_holds_the_grade_and_says_so()
    {
        var (_, record, learner) = await StartedAsync();
        await ShouldBeAsync(await record.SaveAsync(record.Teacher, Row(record.Items[0], learner, 18m)), HttpStatusCode.OK);

        var grade = await record.GradeOfAsync(learner);

        grade.GetProperty("grade").ValueKind.Should().Be(JsonValueKind.Null);
        grade.GetProperty("state").GetString().Should().Be("Held");
        grade.GetProperty("reasons").GetArrayLength().Should().BePositive();
    }

    [Fact]
    public async Task One_refused_score_saves_none_of_them()
    {
        var (_, record, learner) = await StartedAsync();

        var refused = await record.SaveAsync(record.Teacher, Row(record.Items[0], learner, 18m), Row(record.Items[1], learner, 30.5m));

        (await ShouldBeAsync(refused, HttpStatusCode.BadRequest)).Should().Contain("scores[1]").And.Contain("higher than the highest possible score");
        (await record.StoredScoresAsync()).Should().BeEmpty();
    }

    [Fact]
    public async Task A_score_changed_since_it_was_read_is_told_and_kept()
    {
        var (_, record, learner) = await StartedAsync();
        await ShouldBeAsync(await record.SaveAsync(record.Teacher, Row(record.Items[0], learner, 18m)), HttpStatusCode.OK);

        var late = await record.SaveAsync(record.Teacher, Row(record.Items[0], learner, 15m), Row(record.Items[1], learner, 10m));

        var answer = JsonDocument.Parse(await ShouldBeAsync(late, HttpStatusCode.Conflict)).RootElement;
        var conflict = answer.GetProperty("conflicts").EnumerateArray().Should().ContainSingle().Subject;
        conflict.GetProperty("now").GetDecimal().Should().Be(18m);
        (await record.StoredScoresAsync()).Should().ContainSingle().Which.Points.Should().Be(18m);

        await ShouldBeAsync(await record.SaveAsync(record.Teacher, Row(record.Items[0], learner, 15m, 18m)), HttpStatusCode.OK);
        (await record.StoredScoresAsync()).Should().ContainSingle().Which.Points.Should().Be(15m);
    }

    [Fact]
    public async Task Saves_at_the_same_moment_lose_no_score()
    {
        var (school, record, first) = await StartedAsync();
        var learners = new List<Guid> { first };
        for (var i = 0; i < 7; i++)
        {
            learners.Add(await school.EnrolAsync(await school.AddLearnerAsync($"Kunwari{i}")));
        }

        var colleague = await school.SignInAsync(SchoolRoles.Teacher);
        var other = await StartAsync(school, colleague, "SAMPLE-B");

        var saved = await Task.WhenAll(new[] { record, other }.SelectMany(r =>
            learners.Select((l, i) => r.SaveAsync(r.Teacher, Row(r.Items[0], l, i + 1), Row(r.Items[1], l, i + 2)))));

        saved.Should().HaveCount(16).And.OnlyContain(r => r.StatusCode == HttpStatusCode.OK);
        foreach (var one in new[] { record, other })
        {
            (await one.StoredScoresAsync()).Should().BeEquivalentTo(
                learners.SelectMany((l, i) => new[] { (one.Items[0], l, (decimal)(i + 1)), (one.Items[1], l, (decimal)(i + 2)) }));
        }
    }

    [Fact]
    public async Task Two_saves_of_one_cell_at_the_same_moment_keep_one_and_tell_the_other()
    {
        var (_, record, learner) = await StartedAsync();

        var saved = await WaitingAsync(record, () => record.SaveAsync(record.Teacher, Row(record.Items[0], learner, 5m)), () => record.SaveAsync(record.Teacher, Row(record.Items[0], learner, 6m)));

        saved.Select(r => r.StatusCode).Should().BeEquivalentTo([HttpStatusCode.OK, HttpStatusCode.Conflict]);
        var kept = saved[0].StatusCode == HttpStatusCode.OK ? 5m : 6m;
        (await record.StoredScoresAsync()).Should().ContainSingle().Which.Points.Should().Be(kept);
    }

    [Fact]
    public async Task Two_updates_of_one_score_on_the_entries_route_at_the_same_moment_keep_one_and_refuse_the_other()
    {
        var (school, record, learner) = await StartedAsync();
        var score = await school.AddAsync(school.Teacher, SchoolTypes.Score, new { Item = record.Items[0], Class = record.Id, Enrolment = learner, Points = 4 });

        var saved = await WaitingAsync(record, () => school.UpdateAsync(school.Teacher, score, ("Points", 5)), () => school.UpdateAsync(school.Teacher, score, ("Points", 6)));

        saved.Count(r => r.IsSuccessStatusCode).Should().Be(1);
        var kept = saved[0].IsSuccessStatusCode ? 5m : 6m;
        (await record.StoredScoresAsync()).Should().ContainSingle().Which.Points.Should().Be(kept);
    }

    [Fact]
    public async Task An_excused_assessment_counts_for_nothing_and_names_who_approved_it()
    {
        var (school, record, learner) = await StartedAsync();
        await ShouldBeAsync(
            await record.SaveAsync(record.Teacher, [.. record.Items.Zip(Usual, (item, p) => Row(item, learner, p)).Where((_, i) => i != 1)]), HttpStatusCode.OK);

        var excuse = await school.AddAsync(school.Principal, SchoolTypes.ScoreExcuse, new
        {
            Item = record.Items[1], Class = record.Id, Enrolment = learner, Reason = "Sample contest", ApprovedBy = UserIdOf(school.Teacher),
        });

        // By hand: 18 of 20 is 90 percent, 18.0, so 18.0 + 45.0 + 24.3 = 87.3.
        (await record.GradeOfAsync(learner)).GetProperty("grade").GetInt32().Should().Be(87);
        (await school.StoredAsync(excuse))!.Data["ApprovedBy"].ToString().Should().Be(UserIdOf(school.Principal).ToString(), "a caller does not say who approved it");
        (await ShouldBeAsync(await record.SaveAsync(record.Teacher, Row(record.Items[1], learner, 9m)), HttpStatusCode.BadRequest)).Should().Contain("excused");
        await ShouldBeAsync(
            await CreateAsync(school.Teacher, SchoolTypes.ScoreExcuse, new { Item = record.Items[0], Class = record.Id, Enrolment = learner, Reason = "Sample" }), HttpStatusCode.Forbidden);

        await ShouldBeAsync(await school.UpdateAsync(school.Principal, excuse, ("CancelReason", "Sample reason too early")), HttpStatusCode.OK);
        (await school.StoredAsync(excuse))!.Data.Should().NotContainKey("CancelReason", "it still stands");
        await ShouldBeAsync(await school.UpdateAsync(school.Principal, excuse, ("Cancelled", true), ("CancelReason", "Sample wrong learner")), HttpStatusCode.OK);
        (await record.GradeOfAsync(learner)).GetProperty("grade").ValueKind.Should().Be(JsonValueKind.Null);
        (await ReadAsync(school.Teacher, $"/api/contents/{excuse}")).GetProperty("data").GetProperty("CancelReason").GetString().Should().Be("Sample wrong learner");
    }

    [Fact]
    public async Task A_grade_from_another_school_is_kept_as_it_was_given_and_stands_for_the_term()
    {
        var (school, record, learner) = await StartedAsync();
        await school.AddAsync(school.Registrar, SchoolTypes.OutsideGrade, new
        {
            Class = record.Id, record.Term, Enrolment = learner, School = "Sample Other School", Grade = 91, Evidence = "Sample report card",
        });

        var grade = await record.GradeOfAsync(learner);

        grade.GetProperty("grade").GetInt32().Should().Be(91);
        grade.GetProperty("fromSchool").GetString().Should().Be("Sample Other School");
        grade.GetProperty("steps").ValueKind.Should().Be(JsonValueKind.Null);
        (await ShouldBeAsync(await record.SaveAsync(record.Teacher, Row(record.Items[0], learner, 9m)), HttpStatusCode.BadRequest)).Should().Contain("another school");
    }

    [Fact]
    public async Task Only_the_teacher_of_a_class_writes_in_it_and_an_adviser_reads_every_area_of_the_section()
    {
        var (school, _, learner) = await StartedAsync();
        var (colleague, stranger) = (await school.SignInAsync(SchoolRoles.Teacher), await school.SignInAsync(SchoolRoles.Teacher));
        var record = await StartAsync(school, colleague, "SAMPLE-C");
        await record.FillAsync(learner);
        var path = $"/api/schools/classes/{record.Id}/grades";

        // The adviser of the section teaches another class of it.
        foreach (var by in new[] { school.Teacher, stranger, school.Registrar, school.Principal, school.Auditor, school.Cashier })
        {
            var saved = await record.SaveAsync(by, Row(record.Items[0], learner, 1m, 18m));
            saved.StatusCode.Should().BeOneOf(HttpStatusCode.NotFound, HttpStatusCode.Forbidden);
        }

        foreach (var by in new[] { colleague, school.Teacher, school.Registrar, school.Principal, school.Auditor })
        {
            (await record.GradeOfAsync(learner, by)).GetProperty("grade").GetInt32().Should().Be(Grade);
        }

        await ShouldBeAsync(await stranger.GetAsync(path, Ct), HttpStatusCode.NotFound);
        await ShouldBeAsync(await school.Cashier.GetAsync(path, Ct), HttpStatusCode.Forbidden);
        await ShouldBeAsync(await school.HealthOfficer.GetAsync(path, Ct), HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task A_term_has_one_of_each_examination_and_only_the_known_kinds_of_assessment()
    {
        var (school, record, _) = await StartedAsync();
        object Item(string component) => new { Class = record.Id, record.Term, Component = component, Title = "Sample", HighestPossibleScore = 10, GivenOn = "2027-07-01" };

        (await ShouldBeAsync(await CreateAsync(school.Teacher, SchoolTypes.ClassRecordItem, Item("term-examination")), HttpStatusCode.BadRequest)).Should().Contain("A term has one");
        (await ShouldBeAsync(await CreateAsync(school.Teacher, SchoolTypes.ClassRecordItem, Item("homework")), HttpStatusCode.BadRequest)).Should().Contain("is one of written-work");
        await ShouldBeAsync(await CreateAsync(school.Teacher, SchoolTypes.ClassRecordItem, Item("performance-task")), HttpStatusCode.OK);
    }

    [Fact]
    public async Task An_assessment_of_another_kind_entered_before_the_kinds_were_fixed_is_named_and_not_left_out()
    {
        var (school, record, learner) = await StartedAsync();
        await record.FillAsync(learner);
        await using (var session = host.OpenSession(school.Slug))
        {
            var old = (await session.LoadAsync<Content>(record.Items[0], Ct))!;
            old.Data["Component"] = "homework";
            session.Store(old);
            await session.SaveChangesAsync(Ct);
        }

        var grade = await record.GradeOfAsync(learner);

        grade.GetProperty("grade").ValueKind.Should().Be(JsonValueKind.Null);
        grade.GetProperty("state").GetString().Should().Be("Refused");
        grade.GetProperty("reasons")[0].GetString().Should().Contain("'Sample written-work' counts for 'homework'").And.Contain("written-work, performance-task");
    }

    [Fact]
    public async Task A_grade_sent_by_a_caller_is_not_taken()
    {
        var (school, record, learner) = await StartedAsync();
        await ShouldBeAsync(
            await school.Teacher.PutAsJsonAsync($"/api/schools/classes/{record.Id}/scores", new
            {
                scores = new[] { new { itemId = record.Items[0], enrolmentId = learner, points = 18m, grade = 99 } }, grade = 99,
            }, Ct),
            HttpStatusCode.OK);

        (await record.GradeOfAsync(learner)).GetProperty("grade").ValueKind.Should().Be(JsonValueKind.Null);
        await using var session = host.OpenSession(school.Slug);
        var stored = await session.Query<Content>().Where(c => c.ContentType == SchoolTypes.Score).ToListAsync(Ct);
        stored.Should().ContainSingle().Which.Data.Keys.Should().BeEquivalentTo(["Item", "Class", "Enrolment", "Points"]);
    }

    private async Task<(TestSchool School, ClassRecord Record, Guid Learner)> StartedAsync()
    {
        var school = await OpenAsync(host);
        return (school, await StartAsync(school), await school.EnrolAsync(await school.AddLearnerAsync()));
    }

    /// <summary>Sends both while the class is held by somebody else, so both have read before either writes.</summary>
    private async Task<HttpResponseMessage[]> WaitingAsync(ClassRecord record, params Func<Task<HttpResponseMessage>>[] sends)
    {
        await using var holder = host.OpenSession(SlugOf(record));
        await TermStates.HoldClassAsync(holder, record.Id, Ct);
        var sent = sends.Select(s => s()).ToArray();
        await TermLockTests.WaitForAsync(holder, sends.Length, Ct);
        await holder.SaveChangesAsync(Ct);
        await holder.DisposeAsync();
        return await Task.WhenAll(sent);
    }

    private static string SlugOf(ClassRecord record) => record.Teacher.DefaultRequestHeaders.GetValues("X-Tenant").Single();
}
