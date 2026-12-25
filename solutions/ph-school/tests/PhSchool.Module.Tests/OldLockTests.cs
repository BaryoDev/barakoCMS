using System.Net;
using System.Text.Json;
using FluentAssertions;
using Marten;
using Microsoft.Extensions.DependencyInjection;
using PhSchool.Module.ContentTypes;
using PhSchool.Module.Grading;
using PhSchool.Module.Install;
using Xunit;
using static PhSchool.Module.Tests.TestSchool;

namespace PhSchool.Module.Tests;

/// <summary>Terms that a version without kept grades locked, and a class that comes after the last lock.</summary>
[Collection(nameof(SchoolCollection))]
public class OldLockTests(SchoolHost host)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_lock_without_kept_grades_keeps_those_of_the_update_once()
    {
        var school = await OpenAsync(host);
        var record = await ClassRecord.StartAsync(school);
        var open = await ClassRecord.StartAsync(school, code: "SAMPLE-B");
        var learner = await school.EnrolAsync(await school.AddLearnerAsync());
        await record.FillAsync(learner);
        await open.FillAsync(learner);
        await ShouldBeAsync(await record.LockAsync(school.Teacher), HttpStatusCode.OK);
        await ShouldBeAsync(await record.ReopenAsync(school.Principal), HttpStatusCode.OK);
        await ShouldBeAsync(await record.LockAsync(school.Teacher), HttpStatusCode.OK);
        await ShouldBeAsync(await open.LockAsync(school.Teacher), HttpStatusCode.OK);
        await ShouldBeAsync(await open.ReopenAsync(school.Principal), HttpStatusCode.OK);
        await ForgetAsync(school);
        (await KeptAsync(school)).Should().BeEmpty();

        await UpdateAsync();

        var kept = (await KeptAsync(school)).Should().ContainSingle("a reopened term is open").Subject;
        (kept.Class, kept.Step).Should().Be((record.Id, 3));
        kept.KeptAtUpdate.Should().NotBeNullOrEmpty();
        KeptGrades.Parse(kept.Grades).Of(learner)!.Outcome.Mark.Grade.Should().Be(ClassRecord.Grade);

        // A policy that came in past every check stands for a version with other rules.
        await using (var session = host.OpenSession(school.Slug))
        {
            session.Store(new barakoCMS.Models.Content
            {
                Id = Guid.NewGuid(), ContentType = SchoolTypes.GradingPolicy, Data = new() { ["SchoolYear"] = school.Year.ToString(), ["Adoption"] = "not-adopted" },
            });
            await session.SaveChangesAsync(Ct);
        }

        await UpdateAsync();
        (await record.GradeOfAsync(learner)).GetProperty("grade").GetInt32().Should().Be(ClassRecord.Grade);
        (await KeptAsync(school)).Should().ContainSingle().Which.Should().BeEquivalentTo(kept);
    }

    [Fact]
    public async Task Setting_the_school_up_again_says_which_terms_it_kept()
    {
        var school = await OpenAsync(host);
        var record = await ClassRecord.StartAsync(school);
        await record.FillAsync(await school.EnrolAsync(await school.AddLearnerAsync()));
        await ShouldBeAsync(await record.LockAsync(school.Teacher), HttpStatusCode.OK);
        await ForgetAsync(school);
        var admin = await school.SuperAdminAsync();
        async Task<IReadOnlyList<string?>> SetUpAsync() =>
            [.. JsonDocument.Parse(await ShouldBeAsync(await admin.PostAsync("/api/schools/setup", null, Ct), HttpStatusCode.OK)).RootElement.GetProperty("gradesKept").EnumerateArray().Select(t => t.GetString())];

        (await SetUpAsync()).Should().ContainSingle().Which.Should().StartWith("Sample subject SAMPLE-A in Sample Narra, ").And.EndWith("term 1").And.Contain("2027");

        (await KeptAsync(school)).Should().ContainSingle();
        (await SetUpAsync()).Should().BeEmpty();
    }

    [Fact]
    public async Task A_class_that_comes_after_every_lock_is_refused_unless_whoever_adds_it_accepts_what_it_does()
    {
        const string reading = "Sample Reading";
        var year = await YearSchool.StartAsync(host, 7, reading);
        var school = year.School;
        var learner = await year.EnrolAsync();
        await year.GradeAsync(learner, reading, 85, 85, 85);
        await year.AttendAsync(learner);
        await year.LockAsync(2);
        var subject = (await school.StoredAsync(await school.AddClassAsync(school.Section, school.Teacher, "SAMPLE-LATE")))!.Data["Subject"];
        Task<HttpResponseMessage> AddAsync(string terms, bool? accept) => CreateAsync(school.Registrar, SchoolTypes.Class, new Dictionary<string, object?>
        {
            ["Subject"] = subject, ["Section"] = year.Section, ["Teacher"] = UserIdOf(school.Teacher), ["WeightGroup"] = "academic", ["TermsTaught"] = terms, ["AcceptOpenAverages"] = accept,
        });
        await ShouldBeAsync(await AddAsync("1,2", null), HttpStatusCode.OK, "the third term is open");
        var late = (await ListIdsAsync(school.Principal, SchoolTypes.Class, $"&filter[Section][eq]={year.Section}")).Single(c => c != year.Classes[reading]);
        foreach (var (area, grades) in new[] { (late, year.Terms.Take(2)) })
        {
            foreach (var term in grades)
            {
                await school.AddAsync(school.Registrar, SchoolTypes.OutsideGrade, new { Class = area, Term = term, Enrolment = learner, School = "Sample Other School", Grade = 85, Evidence = "Sample report card" });
                await ShouldBeAsync(await year.LockAsync(area, term), HttpStatusCode.OK);
            }
        }

        await ShouldBeAsync(await year.LockAsync(year.Classes[reading], year.Terms[2]), HttpStatusCode.OK);
        async Task<string?> RemarkAsync() => (await year.DraftAsync(learner, 3)).GetProperty("card").GetProperty("remark").GetString();
        (await RemarkAsync()).Should().Be("Promoted");
        subject = (await school.StoredAsync(await school.AddClassAsync(school.Section, school.Teacher, "SAMPLE-LATER")))!.Data["Subject"];

        foreach (var accept in new bool?[] { null, false })
        {
            (await ShouldBeAsync(await AddAsync("3", accept), HttpStatusCode.BadRequest)).Should().Contain("general average").And.Contain("AcceptOpenAverages");
        }

        (await RemarkAsync()).Should().Be("Promoted");
        await ShouldBeAsync(await AddAsync("3", true), HttpStatusCode.OK);
        (await RemarkAsync()).Should().BeEmpty("that is what was accepted");
    }

    /// <summary>As the version before kept grades left it.</summary>
    private async Task ForgetAsync(TestSchool school)
    {
        await using var session = host.OpenSession(school.Slug);
        session.DeleteWhere<LockedTerm>(l => l.Step > 0);
        await session.SaveChangesAsync(Ct);
    }

    private async Task<IReadOnlyList<LockedTerm>> KeptAsync(TestSchool school)
    {
        await using var session = host.OpenSession(school.Slug);
        return await session.Query<LockedTerm>().ToListAsync(Ct);
    }

    private async Task UpdateAsync()
    {
        using var scope = host.Services.CreateScope();
        await scope.ServiceProvider.GetRequiredService<SchoolUpdater>().UpdateAllAsync(Ct);
    }
}
