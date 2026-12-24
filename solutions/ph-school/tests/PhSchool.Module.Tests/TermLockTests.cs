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
public class TermLockTests(SchoolHost host)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Nothing_behind_a_grade_changes_in_a_locked_term()
    {
        var (school, record, learner) = await StartedAsync();
        await record.FillAsync(learner);
        var item = record.Items[0];
        var score = (await ListIdsAsync(school.Teacher, SchoolTypes.Score))[0];
        var other = await school.EnrolAsync(await school.AddLearnerAsync("Kunwari"));

        var state = JsonDocument.Parse(await ShouldBeAsync(await record.LockAsync(school.Teacher), HttpStatusCode.OK)).RootElement;

        state.GetProperty("term").GetProperty("locked").GetBoolean().Should().BeTrue();
        state.GetProperty("term").GetProperty("by").GetGuid().Should().Be(UserIdOf(school.Teacher));
        state.GetProperty("withoutGrade").GetInt32().Should().Be(1, "the second learner has no score");
        var tries = new Dictionary<string, HttpResponseMessage>
        {
            ["scores together"] = await record.SaveAsync(school.Teacher, Row(item, learner, 1m, 18m)),
            ["a new score"] = await CreateAsync(school.Teacher, SchoolTypes.Score, new { Item = item, Class = record.Id, Enrolment = other, Points = 1 }),
            ["a score"] = await school.UpdateAsync(school.Teacher, score, ("Points", 1)),
            ["an assessment"] = await school.UpdateAsync(school.Teacher, item, ("HighestPossibleScore", 40)),
            ["a new assessment"] = await CreateAsync(school.Teacher, SchoolTypes.ClassRecordItem, school.ItemData(record.Id)),
            ["an excuse"] = await CreateAsync(school.Principal, SchoolTypes.ScoreExcuse, new { Item = item, Class = record.Id, Enrolment = other, Reason = "Sample" }),
            ["an outside grade"] = await CreateAsync(school.Registrar, SchoolTypes.OutsideGrade, new
            {
                Class = record.Id, record.Term, Enrolment = other, School = "Sample", Grade = 90, Evidence = "Sample",
            }),
            ["the weights of the class"] = await school.UpdateAsync(school.Principal, record.Id, ("WeightGroup", "mapeh")),
            ["what the school adopted"] = await CreateAsync(school.Principal, SchoolTypes.GradingPolicy, new { SchoolYear = school.Year, Adoption = "not-adopted" }),
        };

        foreach (var (what, response) in tries)
        {
            (await ShouldBeAsync(response, HttpStatusCode.BadRequest, what)).Should().ContainAny(GradeHook.TermIsLocked, LockedGrades.Fixed);
        }

        await school.AddAsync(school.Principal, SchoolTypes.GradingPolicy, new { SchoolYear = school.Year, Adoption = "as-written" });
        (await record.GradeOfAsync(learner)).GetProperty("grade").GetInt32().Should().Be(Grade);
    }

    [Fact]
    public async Task A_term_is_reopened_with_a_reason_by_the_principal_and_all_steps_stay_on_record()
    {
        var (school, record, learner) = await StartedAsync();
        await record.FillAsync(learner);
        await ShouldBeAsync(await record.LockAsync(school.Teacher), HttpStatusCode.OK);

        await ShouldBeAsync(await record.LockAsync(school.Teacher), HttpStatusCode.Conflict);
        await ShouldBeAsync(await record.ReopenAsync(school.Principal, ""), HttpStatusCode.BadRequest);
        foreach (var by in new[] { school.Teacher, school.Registrar, school.Auditor, school.Cashier })
        {
            await ShouldBeAsync(await record.ReopenAsync(by), HttpStatusCode.Forbidden);
        }

        await ShouldBeAsync(await record.ReopenAsync(school.Principal, "Sample wrong score"), HttpStatusCode.OK);
        await ShouldBeAsync(await record.ReopenAsync(school.Principal), HttpStatusCode.Conflict);
        await ShouldBeAsync(await record.SaveAsync(school.Teacher, Row(record.Items[2], learner, 50m, 45m)), HttpStatusCode.OK);
        await ShouldBeAsync(await record.LockAsync(school.Registrar), HttpStatusCode.OK);

        // By hand: a performance task of 50 of 50 is 50.0, so 16.0 + 50.0 + 24.3 = 90.3.
        (await record.GradeOfAsync(learner)).GetProperty("grade").GetInt32().Should().Be(90);
        var locks = await StepsAsync(school, SchoolTypes.TermLock);
        locks.Select(l => l["Step"].ToString()).Should().BeEquivalentTo("1", "3");
        locks.Select(l => l["By"].ToString()).Should().BeEquivalentTo(UserIdOf(school.Teacher).ToString(), UserIdOf(school.Registrar).ToString());
        var opened = (await StepsAsync(school, SchoolTypes.TermReopening)).Should().ContainSingle().Subject;
        opened["Reason"].Should().Be("Sample wrong score");
        opened["By"].ToString().Should().Be(UserIdOf(school.Principal).ToString());
    }

    [Fact]
    public async Task A_teacher_locks_only_their_own_class_and_an_auditor_none()
    {
        var (school, record, _) = await StartedAsync();
        var stranger = await school.SignInAsync(SchoolRoles.Teacher);

        await ShouldBeAsync(await record.LockAsync(stranger), HttpStatusCode.NotFound);
        await ShouldBeAsync(await record.LockAsync(school.Auditor), HttpStatusCode.Forbidden);
        (await ShouldBeAsync(await CreateAsync(stranger, SchoolTypes.TermLock, new { Class = record.Id, record.Term }), HttpStatusCode.BadRequest))
            .Should().Contain("Only the teacher of this class");
        (await StepsAsync(school, SchoolTypes.TermLock)).Should().BeEmpty();
    }

    [Fact]
    public async Task A_step_says_who_and_when_by_itself_and_never_changes()
    {
        var (school, record, _) = await StartedAsync();
        var id = await school.AddAsync(school.Teacher, SchoolTypes.TermLock, new
        {
            Class = record.Id, record.Term, Step = 40, By = UserIdOf(school.Principal), At = "1999-01-01",
        });

        var stored = (await school.StoredAsync(id))!.Data;
        stored["Step"].ToString().Should().Be("1");
        stored["By"].ToString().Should().Be(UserIdOf(school.Teacher).ToString());
        stored["At"].ToString().Should().NotStartWith("1999");

        (await ShouldBeAsync(await school.UpdateAsync(school.Admin, id, ("Step", 2)), HttpStatusCode.BadRequest)).Should().Contain(TermStepHook.Stays);
        await using var session = host.OpenSession(school.Slug);
        var direct = (await session.LoadAsync<Content>(id, Ct))!;
        direct.Data["By"] = Guid.NewGuid().ToString();
        session.Store(direct);
        await RefusedAsync(session, TermStepHook.Stays);
    }

    [Fact]
    public async Task What_is_behind_a_locked_grade_cannot_be_deleted()
    {
        var (school, record, learner) = await StartedAsync();
        await record.FillAsync(learner);
        await ShouldBeAsync(await record.LockAsync(school.Teacher), HttpStatusCode.OK);
        var lockId = (await ListIdsAsync(school.Teacher, SchoolTypes.TermLock)).Single();
        var score = (await ListIdsAsync(school.Teacher, SchoolTypes.Score))[0];

        foreach (var (id, why) in new[] { (lockId, TermStepHook.Stays), (score, GradeHook.TermIsLocked), (record.Items[0], GradeHook.TermIsLocked), (record.Id, GradeHook.TermIsLocked) })
        {
            await using var session = host.OpenSession(school.Slug);
            session.Delete((await session.LoadAsync<Content>(id, Ct))!);
            await RefusedAsync(session, why);
            (await school.StoredAsync(id)).Should().NotBeNull();
        }

        await ShouldBeAsync(await record.ReopenAsync(school.Principal), HttpStatusCode.OK);
        await using var open = host.OpenSession(school.Slug);
        open.Delete((await open.LoadAsync<Content>(score, Ct))!);
        await open.SaveChangesAsync(Ct);
        (await school.StoredAsync(score)).Should().BeNull();
    }

    [Fact]
    public async Task A_score_that_waited_for_a_lock_to_finish_is_refused()
    {
        var (school, record, learner) = await StartedAsync();
        await using var holder = host.OpenSession(school.Slug);
        await TermStates.HoldClassAsync(holder, record.Id, Ct);
        var together = record.SaveAsync(school.Teacher, Row(record.Items[0], learner, 5m));
        var alone = CreateAsync(school.Teacher, SchoolTypes.Score, new { Item = record.Items[1], Class = record.Id, Enrolment = learner, Points = 5 });
        await WaitForAsync(holder, 2, Ct);
        holder.Store(new Content
        {
            Id = Guid.NewGuid(), ContentType = SchoolTypes.TermLock,
            Data = new Dictionary<string, object> { ["Class"] = record.Id.ToString(), ["Term"] = record.Term.ToString(), ["Step"] = 1 },
        });

        await holder.SaveChangesAsync(Ct);

        (await ShouldBeAsync(await together, HttpStatusCode.BadRequest)).Should().Contain(GradeHook.TermIsLocked);
        (await ShouldBeAsync(await alone, HttpStatusCode.BadRequest)).Should().Contain(GradeHook.TermIsLocked);
        (await record.StoredScoresAsync()).Should().BeEmpty();
    }

    /// <summary>Waits until so many requests wait for a lock that this session holds.</summary>
    internal static async Task WaitForAsync(IQuerySession holder, int waiting, CancellationToken ct)
    {
        for (var tries = 0; tries < 200; tries++)
        {
            var now = await holder.QueryAsync<int>(
                "select count(*)::int from pg_locks w join pg_locks h on h.locktype = 'advisory' and h.classid = w.classid and h.objid = w.objid and h.granted "
                + "where w.locktype = 'advisory' and not w.granted and h.pid = pg_backend_pid()", ct);
            if (now.Single() >= waiting)
            {
                return;
            }

            await Task.Delay(50, ct);
        }

        Assert.Fail("Nothing waited, so this test would prove nothing.");
    }

    private static async Task RefusedAsync(IDocumentSession session, string why)
    {
        var save = () => session.SaveChangesAsync(Ct);
        (await save.Should().ThrowAsync<Exception>()).Which.ToString().Should().Contain(why);
    }

    private async Task<IReadOnlyList<Dictionary<string, object>>> StepsAsync(TestSchool school, string type)
    {
        await using var session = host.OpenSession(school.Slug);
        return [.. (await session.Query<Content>().Where(c => c.ContentType == type).ToListAsync(Ct)).Select(c => c.Data)];
    }

    private async Task<(TestSchool School, ClassRecord Record, Guid Learner)> StartedAsync()
    {
        var school = await OpenAsync(host);
        return (school, await StartAsync(school), await school.EnrolAsync(await school.AddLearnerAsync()));
    }
}
