using System.IO.Compression;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using barakoCMS.Models;
using FluentAssertions;
using Marten;
using PhSchool.Module.ContentTypes;
using PhSchool.Module.Grading;
using PhSchool.Module.Roles;
using Xunit;
using static PhSchool.Module.Tests.ClassRecord;
using static PhSchool.Module.Tests.TestSchool;

namespace PhSchool.Module.Tests;

/// <summary>A learner scored in a first section, moved to a second one, and the head's decision that both count. Only the second section is locked.</summary>
[Collection(nameof(SchoolCollection))]
public class KeptGradeTests(SchoolHost host)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>Every way somebody without a say in the locked class can change what is behind its grade.</summary>
    public static TheoryData<string> Ways => ["highest score", "day it was given", "another assessment", "a score", "weights of the old class", "day of the move", "old section locks", "grading policy", "weights in the store"];

    [Theory]
    [MemberData(nameof(Ways))]
    public async Task A_locked_grade_stays_whatever_becomes_of_the_records_behind_it(string way)
    {
        // Only a grade from the old class alone is worked out with its weights.
        var two = await LockedAsync(way == "weights of the old class" ? "earlier-section" : "both-sections");
        var before = await two.New.GradeOfAsync(two.Learner);
        before.GetProperty("grade").GetInt32().Should().Be(Grade);
        before.GetProperty("changedAfterLock").ValueKind.Should().Be(JsonValueKind.Null);

        await ChangeAsync(two, way);

        var after = await two.New.GradeOfAsync(two.Learner);
        after.GetProperty("grade").GetInt32().Should().Be(Grade);
        after.GetProperty("steps").GetRawText().Should().Be(before.GetProperty("steps").GetRawText());
        // The other ways are refused, or change nothing for a score the learner has.
        after.GetProperty("changedAfterLock").ValueKind.Should().Be(way is "a score" or "day it was given" or "day of the move" or "old section locks" ? JsonValueKind.Null : JsonValueKind.String);
        if (way == "grading policy")
        {
            return;
        }

        var card = await ReadAsync(two.School.Registrar, $"/api/schools/enrolments/{two.Learner}/report-card?throughTerm=1");
        YearSchool.Texts(YearSchool.RowOf(card.GetProperty("card"), two.Area), "terms")[0].Should().Be("85");
    }

    [Fact]
    public async Task Staff_see_that_the_records_changed_and_reopening_uses_them()
    {
        var two = await LockedAsync("both-sections");
        // By hand: 45 of 100 is 45 percent, which gives 22.5 in the place of 45.0. 16.0 + 22.5 + 24.3 = 62.8.
        await ChangeAsync(two, "highest score");

        const string note = "The records behind this grade changed after the lock: today they give 63. To use them, reopen the term for Sample subject SAMPLE-A in Sample Molave.";
        (await two.New.GradeOfAsync(two.Learner)).GetProperty("changedAfterLock").GetString().Should().Be(note);
        var section = await ReadAsync(two.School.Principal, $"/api/schools/sections/{two.NewSection}/grades?termId={two.New.Term}");
        section.GetProperty("learners")[0].GetProperty("grades").EnumerateArray().Should().Contain(g => g.GetProperty("changedAfterLock").GetString() == note);
        var draft = await ReadAsync(two.School.Registrar, $"/api/schools/enrolments/{two.Learner}/report-card?throughTerm=1");
        YearSchool.Texts(draft, "forStaff").Should().Contain(n => n.EndsWith(note));

        await ShouldBeAsync(await two.New.ReopenAsync(two.School.Principal), HttpStatusCode.OK);
        (await two.New.GradeOfAsync(two.Learner)).GetProperty("grade").GetInt32().Should().Be(63);
        await ShouldBeAsync(await two.New.LockAsync(two.New.Teacher), HttpStatusCode.OK);
        var again = await two.New.GradeOfAsync(two.Learner);
        again.GetProperty("grade").GetInt32().Should().Be(63);
        again.GetProperty("changedAfterLock").ValueKind.Should().Be(JsonValueKind.Null);

        await using var session = host.OpenSession(two.School.Slug);
        var kept = (await session.Query<LockedTerm>().Where(l => l.Class == two.New.Id).ToListAsync(Ct)).OrderBy(l => l.Step).ToList();
        kept.Select(l => l.Step).Should().Equal(1, 3);
        kept.Select(l => KeptGrades.Parse(l.Grades).Of(two.Learner)!.Outcome.Mark.Grade).Should().Equal(Grade, 63);
    }

    [Theory]
    [InlineData("both-sections")]
    [InlineData("earlier-section")]
    [InlineData("brought")]
    public async Task What_a_locked_grade_of_another_section_was_made_with_cannot_be_erased(string way)
    {
        var two = await StartAsync();
        var stayed = await two.School.EnrolAsync(await two.School.AddLearnerAsync("Iba"));
        await two.Old.FillAsync(stayed);
        if (way == "brought")
        {
            await ShouldBeAsync(await two.Old.LockAsync(two.Old.Teacher), HttpStatusCode.OK);
        }

        await MoveAsync(two);
        if (way != "brought")
        {
            await ShouldBeAsync(await DecideAsync(two, way, two.New.Id), HttpStatusCode.OK);
        }

        await ShouldBeAsync(await two.New.LockAsync(two.New.Teacher), HttpStatusCode.OK);
        (await two.New.GradeOfAsync(two.Learner)).GetProperty("grade").GetInt32().Should().Be(Grade);
        if (way == "brought")
        {
            await ShouldBeAsync(await two.Old.ReopenAsync(two.School.Principal), HttpStatusCode.OK);
        }

        var super = await two.School.SuperAdminAsync();
        async Task<Guid> ScoreOfAsync(Guid learner) => (await ListIdsAsync(two.School.Principal, SchoolTypes.Score, $"&filter[Class][eq]={two.Old.Id}&filter[Enrolment][eq]={learner}"))[0];
        Task<HttpResponseMessage> EraseAsync(Guid id) => super.DeleteAsync($"/api/contents/{id}/erase", Ct);
        var score = await ScoreOfAsync(two.Learner);

        (await ShouldBeAsync(await EraseAsync(score), HttpStatusCode.BadRequest)).Should().Contain("Sample subject SAMPLE-A in Sample Molave").And.Contain("Reopen");
        (await ShouldBeAsync(await EraseAsync(two.Old.Items[0]), HttpStatusCode.BadRequest)).Should().Contain("Sample Molave");
        await ShouldBeAsync(await EraseAsync(await ScoreOfAsync(stayed)), HttpStatusCode.NoContent, "it is in no locked grade");

        await ShouldBeAsync(await two.New.ReopenAsync(two.School.Principal), HttpStatusCode.OK);
        await ShouldBeAsync(await EraseAsync(score), HttpStatusCode.NoContent);
    }

    [Fact]
    public async Task A_grade_that_waited_when_the_term_was_locked_stays_blank_until_it_is_reopened()
    {
        var two = await LockedAsync(null);
        (await two.New.GradeOfAsync(two.Learner)).GetProperty("grade").ValueKind.Should().Be(JsonValueKind.Null);

        await ShouldBeAsync(await two.Old.LockAsync(two.Old.Teacher), HttpStatusCode.OK);

        var still = await two.New.GradeOfAsync(two.Learner);
        still.GetProperty("grade").ValueKind.Should().Be(JsonValueKind.Null);
        still.GetProperty("changedAfterLock").GetString().Should().Contain("today they give 85");
        await ShouldBeAsync(await two.New.ReopenAsync(two.School.Principal), HttpStatusCode.OK);
        (await two.New.GradeOfAsync(two.Learner)).GetProperty("grade").GetInt32().Should().Be(Grade);
    }

    [Fact]
    public async Task A_grade_that_came_from_a_locked_section_stays_when_that_section_reopens_and_changes_it()
    {
        var two = await StartAsync();
        await ShouldBeAsync(await two.Old.LockAsync(two.Old.Teacher), HttpStatusCode.OK);
        await MoveAsync(two);
        await ShouldBeAsync(await two.New.LockAsync(two.New.Teacher), HttpStatusCode.OK);

        await ShouldBeAsync(await two.Old.ReopenAsync(two.School.Principal), HttpStatusCode.OK);

        var grade = await two.New.GradeOfAsync(two.Learner);
        grade.GetProperty("grade").GetInt32().Should().Be(Grade);
        grade.GetProperty("broughtFrom").GetProperty("section").GetString().Should().Be("Sample Narra");
        grade.GetProperty("changedAfterLock").GetString().Should().Contain("today they give no grade");
    }

    [Fact]
    public async Task A_decision_about_an_area_the_section_does_not_teach_changes_nothing_once_the_section_is_locked()
    {
        var two = await StartAsync();
        var only = await ClassRecord.StartAsync(two.School, two.Old.Teacher, "SAMPLE-ONLY-THERE");
        await only.FillAsync(two.Learner);
        await ShouldBeAsync(await only.LockAsync(only.Teacher), HttpStatusCode.OK);
        await ShouldBeAsync(await two.Old.LockAsync(two.Old.Teacher), HttpStatusCode.OK);
        await MoveAsync(two);
        var decision = Id(await ShouldBeAsync(await DecideAsync(two, "not-counted", only.Id), HttpStatusCode.OK));
        await ShouldBeAsync(await two.New.LockAsync(two.New.Teacher), HttpStatusCode.OK);
        async Task<JsonElement> OnlyThereAsync() => (await ReadAsync(two.School.Principal, $"/api/schools/sections/{two.NewSection}/grades")).GetProperty("learners")[0]
            .GetProperty("grades").EnumerateArray().Single(g => g.GetProperty("classId").GetGuid() == only.Id);
        (await OnlyThereAsync()).GetProperty("grade").ValueKind.Should().Be(JsonValueKind.Null);

        await ShouldBeAsync(await two.School.UpdateAsync(two.School.Principal, decision, ("Choice", "earlier-section"), ("FromClass", only.Id)), HttpStatusCode.OK);

        (await OnlyThereAsync()).GetProperty("grade").ValueKind.Should().Be(JsonValueKind.Null);
        (await OnlyThereAsync()).GetProperty("changedAfterLock").GetString().Should().Contain("today they give 85");
        await ShouldBeAsync(await two.New.ReopenAsync(two.School.Principal), HttpStatusCode.OK);
        (await OnlyThereAsync()).GetProperty("grade").GetInt32().Should().Be(Grade);
        await ShouldBeAsync(await two.New.LockAsync(two.New.Teacher), HttpStatusCode.OK);
        (await OnlyThereAsync()).GetProperty("grade").GetInt32().Should().Be(Grade);
    }

    [Fact]
    public async Task A_learner_who_was_away_at_the_lock_and_came_back_has_the_grade_the_other_section_locked()
    {
        var two = await StartAsync();
        await MoveAsync(two);
        await ShouldBeAsync(await DecideAsync(two, "both-sections", two.New.Id), HttpStatusCode.OK);
        await ShouldBeAsync(await two.New.LockAsync(two.New.Teacher), HttpStatusCode.OK);
        // The first class has the same 85, so a highest score it corrects tells its own grade from the locked one.
        await ChangeAsync(two, "highest score");
        await ShouldBeAsync(await two.Old.LockAsync(two.Old.Teacher), HttpStatusCode.OK);

        await ShouldBeAsync(await two.School.UpdateAsync(two.School.Registrar, two.Learner, ("Section", two.School.Section), ("MovedOn", "2027-09-06")), HttpStatusCode.OK);

        var grade = await two.Old.GradeOfAsync(two.Learner);
        grade.GetProperty("grade").GetInt32().Should().Be(Grade);
        grade.GetProperty("broughtFrom").GetProperty("section").GetString().Should().Be("Sample Molave");

        // On to a third section. Both locked a grade by now, and the one that was decided on is the one that counts.
        var teacher = await two.School.SignInAsync(SchoolRoles.Teacher);
        var third = await two.School.AddSectionAsync("Sample Yakal", teacher);
        var last = await ClassRecord.StartAsync(two.School, teacher, taught: await two.School.AddAsync(two.School.Registrar, SchoolTypes.Class, new
        {
            Subject = (await two.School.StoredAsync(two.Old.Id))!.Data["Subject"], Section = third, Teacher = UserIdOf(teacher), WeightGroup = "academic",
        }), withItems: false);
        await ShouldBeAsync(await two.School.UpdateAsync(two.School.Registrar, two.Learner, ("Section", third), ("MovedOn", "2027-10-04")), HttpStatusCode.OK);
        (await last.GradeOfAsync(two.Learner)).GetProperty("grade").GetInt32().Should().Be(Grade);
    }

    [Fact]
    public async Task An_export_of_the_school_takes_the_kept_grades_along()
    {
        var two = await LockedAsync("both-sections");
        var platform = await host.CreateClientAsync(["SuperAdmin"], Ct);
        var path = $"/api/tenants/{two.School.Slug}/exports";
        var job = JsonDocument.Parse(await ShouldBeAsync(await platform.PostAsJsonAsync(path, new { }, Ct), HttpStatusCode.Accepted)).RootElement.GetProperty("id").GetGuid();
        var state = string.Empty;
        // On a busy machine the job may wait for core's next look at its queue, which is once a minute.
        for (var tries = 0; tries < 600 && state is not ("Completed" or "Failed"); tries++)
        {
            await Task.Delay(250, Ct);
            state = (await ReadAsync(platform, $"{path}/{job}")).GetProperty("state").GetString();
        }

        state.Should().Be("Completed");
        using var archive = new ZipArchive(await platform.GetStreamAsync($"{path}/{job}/download", Ct));
        var kept = new List<string>();
        foreach (var part in archive.Entries.Where(e => e.FullName.Contains("LockedTerm")))
        {
            using var reader = new StreamReader(await part.OpenAsync(Ct));
            kept.Add(await reader.ReadToEndAsync(Ct));
        }

        kept.Should().NotBeEmpty();
        string.Concat(kept).Should().Contain(two.Learner.ToString()).And.Contain(two.New.Id.ToString());
    }

    [Theory]
    [InlineData("2026-12-31")]
    [InlineData("2028-08-01")]
    public async Task A_day_outside_the_school_year_is_no_day_of_a_move(string day)
    {
        var two = await StartAsync();

        (await ShouldBeAsync(await MovedAsync(two, day), HttpStatusCode.BadRequest)).Should().Contain("MovedOn");

        await ShouldBeAsync(await two.School.UpdateAsync(two.School.Registrar, two.School.Year, ("EnrolmentOpensOn", "2027-05-01"), ("EndsOn", "2028-04-07")), HttpStatusCode.OK);
        (await ShouldBeAsync(await MovedAsync(two, "2028-04-08"), HttpStatusCode.BadRequest)).Should().Contain("outside the school year").And.Contain("7 Apr 2028");
        await ShouldBeAsync(await MovedAsync(two, "2028-04-07"), HttpStatusCode.OK);
    }

    private sealed record Two(TestSchool School, Guid Learner, ClassRecord Old, ClassRecord New, Guid NewSection, string Area);

    /// <summary>The first section has every usual score, which is 85, and the second one has the same learning area.</summary>
    private async Task<Two> StartAsync()
    {
        var school = await TestSchool.OpenAsync(host);
        await school.AddAsync(school.Principal, SchoolTypes.Profile, new { Name = "Sample School of Kathang-isip" });
        var teacher = await school.SignInAsync(SchoolRoles.Teacher);
        var section = await school.AddSectionAsync("Sample Molave", teacher);
        var old = await school.AddClassAsync(school.Section, school.Teacher, "SAMPLE-A", null, ("WeightGroup", "academic"));
        var now = await school.AddAsync(school.Registrar, SchoolTypes.Class, new
        {
            Subject = (await school.StoredAsync(old))!.Data["Subject"], Section = section, Teacher = UserIdOf(teacher), WeightGroup = "academic",
        });
        var learner = await school.EnrolAsync(await school.AddLearnerAsync());
        var first = await ClassRecord.StartAsync(school, school.Teacher, taught: old);
        await first.FillAsync(learner);
        return new Two(school, learner, first, await ClassRecord.StartAsync(school, teacher, taught: now, withItems: false), section, "Sample subject SAMPLE-A");
    }

    private async Task<Two> LockedAsync(string? decision)
    {
        var two = await StartAsync();
        await MoveAsync(two);
        if (decision is not null)
        {
            await ShouldBeAsync(await DecideAsync(two, decision, two.New.Id), HttpStatusCode.OK);
        }

        await ShouldBeAsync(await two.New.LockAsync(two.New.Teacher), HttpStatusCode.OK);
        return two;
    }

    private async Task ChangeAsync(Two two, string way)
    {
        var (school, old) = (two.School, two.Old);
        switch (way)
        {
            case "highest score":
                await ShouldBeAsync(await school.UpdateAsync(old.Teacher, old.Items[2], ("HighestPossibleScore", 100)), HttpStatusCode.OK);
                break;
            case "day it was given":
                await ShouldBeAsync(await school.UpdateAsync(old.Teacher, old.Items[2], ("GivenOn", "2027-08-20")), HttpStatusCode.OK);
                break;
            case "another assessment":
                await school.AddAsync(old.Teacher, SchoolTypes.ClassRecordItem, new
                {
                    Class = old.Id, old.Term, Component = "performance-task", Title = "Sample late task", HighestPossibleScore = 50, GivenOn = "2027-07-05",
                });
                break;
            case "a score":
                (await old.SaveAsync(old.Teacher, Row(old.Items[2], two.Learner, 1m, 45m))).StatusCode.Should().Be(HttpStatusCode.BadRequest);
                break;
            case "weights of the old class":
                await ShouldBeAsync(await school.UpdateAsync(school.Registrar, old.Id, ("WeightGroup", "mapeh")), HttpStatusCode.OK);
                break;
            case "day of the move":
                await ShouldBeAsync(await school.UpdateAsync(school.Registrar, two.Learner, ("MovedOn", "2027-06-20")), HttpStatusCode.OK);
                break;
            case "old section locks":
                await ShouldBeAsync(await old.LockAsync(old.Teacher), HttpStatusCode.OK);
                break;
            case "grading policy":
                // Refused while a term is locked. The one in the store stands for a later version of the rules.
                await ShouldBeAsync(await CreateAsync(school.Principal, SchoolTypes.GradingPolicy, new { SchoolYear = school.Year, Adoption = "not-adopted" }), HttpStatusCode.BadRequest);
                await StoreAsync(school, new Content
                {
                    Id = Guid.NewGuid(), ContentType = SchoolTypes.GradingPolicy, Data = new() { ["SchoolYear"] = school.Year.ToString(), ["Adoption"] = "not-adopted" },
                });
                break;
            default:
                await using (var session = host.OpenSession(school.Slug))
                {
                    var taught = (await session.LoadAsync<Content>(two.New.Id, Ct))!;
                    taught.Data["WeightGroup"] = "mapeh";
                    session.Store(taught);
                    await session.SaveChangesAsync(Ct);
                }

                break;
        }
    }

    /// <summary>Past every check, as a repair by hand would be.</summary>
    private async Task StoreAsync(TestSchool school, Content entry)
    {
        await using var session = host.OpenSession(school.Slug);
        session.Store(entry);
        await session.SaveChangesAsync(Ct);
    }

    private static Task<HttpResponseMessage> MovedAsync(Two two, string on) =>
        two.School.UpdateAsync(two.School.Registrar, two.Learner, ("Section", two.NewSection), ("MovedOn", on));

    private static async Task MoveAsync(Two two) => await ShouldBeAsync(await MovedAsync(two, "2027-08-02"), HttpStatusCode.OK);

    private static Task<HttpResponseMessage> DecideAsync(Two two, string choice, Guid taught) => CreateAsync(two.School.Principal, SchoolTypes.MovedTermDecision, new
    {
        Class = taught, two.New.Term, Enrolment = two.Learner, Choice = choice, Reason = "Sample reason",
    });

    private static Guid Id(string body) => JsonDocument.Parse(body).RootElement.GetProperty("id").GetGuid();
}
