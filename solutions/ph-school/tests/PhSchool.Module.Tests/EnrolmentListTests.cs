using System.Net;
using System.Text.Json;
using FluentAssertions;
using PhSchool.Module.ContentTypes;
using Xunit;
using static PhSchool.Module.Tests.TestSchool;

namespace PhSchool.Module.Tests;

[Collection(nameof(SchoolCollection))]
public class EnrolmentListTests(SchoolHost host)
{
    private const string Path = "/api/schools/enrolments?schoolYear=2027";

    [Fact]
    public async Task Everybody_of_a_year_is_listed_by_name_with_the_counts_of_the_whole_year()
    {
        var school = await OpenAsync(host);
        var empty = await school.AddSectionAsync("Sample Yakal", school.Teacher);
        var enrolled = new[] { await EnrolledAsync(school, "Pe\u00f1a"), await EnrolledAsync(school, "Penal"), await EnrolledAsync(school, "Alpa") };
        await ShouldBeAsync(await StepAsync(school.Registrar, enrolled[2], "Dropped", "2027-07-01", "Sample reason"), HttpStatusCode.OK);
        var applied = await school.AddAsync(school.Registrar, SchoolTypes.Enrolment, new
        {
            Learner = await school.AddLearnerAsync("Beta"), SchoolYear = school.Year, GradeLevel = 8, Origin = "new",
        });

        var all = await ReadAsync(school.Registrar, Path);

        Names(all).Should().Equal("Alpa, Subok", "Beta, Subok", "Penal, Subok", "Pe\u00f1a, Subok");
        var beta = all.GetProperty("items")[1];
        beta.GetProperty("enrolmentId").GetGuid().Should().Be(applied);
        beta.GetProperty("gradeLevel").GetInt32().Should().Be(8);
        beta.GetProperty("section").ValueKind.Should().Be(JsonValueKind.Null);
        beta.GetProperty("status").GetString().Should().Be("Applied");
        all.GetProperty("items")[2].GetProperty("section").GetString().Should().Be("Sample Narra");
        Counts(all).Should().Equal(("Applied", 1), ("Assessed", 0), ("Enrolled", 2), ("TransferredOut", 0), ("Dropped", 1), ("Completed", 0), ("Cancelled", 0));
        all.GetProperty("sections").EnumerateArray().Select(s => (s.GetProperty("sectionId").GetGuid(), s.GetProperty("enrolled").GetInt32()))
            .Should().Equal((school.Section, 2), (empty, 0));

        var page = await ReadAsync(school.Registrar, $"{Path}&status=enrolled&page=2&pageSize=1");
        Names(page).Should().Equal("Pe\u00f1a, Subok");
        page.GetProperty("totalItems").GetInt32().Should().Be(2);
        Counts(page).Should().Equal(Counts(all));
        Names(await ReadAsync(school.Registrar, $"{Path}&status=Applied")).Should().Equal("Beta, Subok");
    }

    [Fact]
    public async Task Only_who_may_find_any_learner_reads_the_list_and_of_their_own_school()
    {
        var (school, other) = (await OpenAsync(host), await OpenAsync(host));
        await EnrolledAsync(school, "Alpa");

        foreach (var by in new[] { school.Registrar, school.Cashier, school.Principal, school.Auditor })
        {
            Names(await ReadAsync(by, Path)).Should().Equal("Alpa, Subok");
        }

        await ShouldBeAsync(await school.Teacher.GetAsync(Path, TestContext.Current.CancellationToken), HttpStatusCode.Forbidden);
        var theirs = await ReadAsync(other.Registrar, Path);
        Names(theirs).Should().BeEmpty();
        Counts(theirs).Should().HaveCount(7).And.OnlyContain(c => c.Item2 == 0);
        await ShouldBeAsync(await school.Registrar.GetAsync("/api/schools/enrolments?schoolYear=2031", TestContext.Current.CancellationToken), HttpStatusCode.NotFound);
        await ShouldBeAsync(await school.Registrar.GetAsync($"{Path}&status=3", TestContext.Current.CancellationToken), HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task A_record_that_holds_only_an_id_gets_its_name_from_a_learner_or_an_enrolment()
    {
        var (school, other) = (await OpenAsync(host), await OpenAsync(host));
        var learner = await school.AddLearnerAsync("Alpa");
        var enrolment = await school.ApplyAsync(learner);
        var stranger = await other.AddLearnerAsync("Omega");
        var path = $"/api/schools/learners/names?ids={learner}&ids={enrolment}&ids={stranger}&ids={school.Section}&ids={learner}";

        (await ReadAsync(school.Cashier, path)).EnumerateArray().Select(n => (n.GetProperty("id").GetGuid(), n.GetProperty("displayName").GetString()))
            .Should().Equal((learner, "Alpa, Subok"), (enrolment, "Alpa, Subok"));
        await ShouldBeAsync(await school.Teacher.GetAsync(path, TestContext.Current.CancellationToken), HttpStatusCode.Forbidden);
        await ShouldBeAsync(await school.Cashier.GetAsync("/api/schools/learners/names", TestContext.Current.CancellationToken), HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task Whoever_may_not_read_a_learner_gets_the_counts_and_no_name()
    {
        var school = await OpenAsync(host);
        var enrolment = await EnrolledAsync(school, "Alpa");
        var clerk = await StaffRoles.SignInWithAsync(host, school, SchoolTypes.Guardian, [SchoolCapabilities.FindAnyLearner], SchoolTypes.SchoolYear, SchoolTypes.Enrolment);

        var all = await ReadAsync(clerk, Path);

        all.GetProperty("totalItems").GetInt32().Should().Be(1);
        Names(all).Should().BeEmpty();
        (await ReadAsync(clerk, $"/api/schools/learners/names?ids={enrolment}")).GetArrayLength().Should().Be(0);
    }

    private static async Task<Guid> EnrolledAsync(TestSchool school, string lastName) => await school.EnrolAsync(await school.AddLearnerAsync(lastName));

    private static IEnumerable<string?> Names(JsonElement answer) => answer.GetProperty("items").EnumerateArray().Select(i => i.GetProperty("displayName").GetString());

    private static IReadOnlyList<(string?, int)> Counts(JsonElement answer) =>
        [.. answer.GetProperty("counts").EnumerateArray().Select(c => (c.GetProperty("status").GetString(), c.GetProperty("count").GetInt32()))];
}
