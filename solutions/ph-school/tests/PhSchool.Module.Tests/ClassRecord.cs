using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using PhSchool.Module.ContentTypes;
using Xunit;
using static PhSchool.Module.Tests.TestSchool;

namespace PhSchool.Module.Tests;

/// <summary>One class with a full set of assessments for the first term, and the scores that go with them.</summary>
/// <remarks>
/// Worked by hand with the weights 20, 50 and 30 and the examinations 30, 30 and 40.
/// Written 18 of 20 and 22 of 30 are 40 of 50, 80 percent, 16.0. Performance 45 of 50 is 90 percent, 45.0.
/// Tests 24 of 30, 21 of 30 and 45 of 50 are 80, 70 and 90 percent, together 24 + 21 + 36 = 81, which is 24.3.
/// The sum is 85.3, and the grade 85.
/// </remarks>
internal sealed class ClassRecord
{
    public const int Grade = 85;

    public static readonly decimal[] Usual = [18m, 22m, 45m, 24m, 21m, 45m];

    private static readonly (string Component, decimal Highest)[] Assessments =
    [
        ("written-work", 20m), ("written-work", 30m), ("performance-task", 50m), ("summative-test-1", 30m), ("summative-test-2", 30m), ("term-examination", 50m),
    ];

    private readonly TestSchool _school;

    private ClassRecord(TestSchool school, HttpClient teacher, Guid id, Guid term, IReadOnlyList<Guid> items)
    {
        _school = school;
        Teacher = teacher;
        Id = id;
        Term = term;
        Items = items;
    }

    public HttpClient Teacher { get; }

    public Guid Id { get; }

    public Guid Term { get; }

    public IReadOnlyList<Guid> Items { get; }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public static async Task<ClassRecord> StartAsync(
        TestSchool school, HttpClient? teacher = null, string code = "SAMPLE-A", Guid? section = null, Guid? term = null, Guid? taught = null, bool withItems = true)
    {
        var by = teacher ?? school.Teacher;
        var id = taught ?? await school.AddClassAsync(section ?? school.Section, by, code, null, ("WeightGroup", "academic"));
        var items = new List<Guid>();
        foreach (var (component, highest) in withItems ? Assessments : [])
        {
            items.Add(await school.AddAsync(by, SchoolTypes.ClassRecordItem, new
            {
                Class = id, Term = term ?? school.Term, Component = component, Title = $"Sample {component}", HighestPossibleScore = highest, GivenOn = "2027-07-01",
            }));
        }

        return new ClassRecord(school, by, id, term ?? school.Term, items);
    }

    public static object Row(Guid item, Guid enrolment, decimal? points, decimal? was = null) => new { itemId = item, enrolmentId = enrolment, points, was };

    public Task<HttpResponseMessage> SaveAsync(HttpClient by, params object[] rows) => by.PutAsJsonAsync($"/api/schools/classes/{Id}/scores", new { scores = rows }, Ct);

    public async Task FillAsync(Guid enrolment, IReadOnlyList<decimal>? points = null) =>
        await ShouldBeAsync(await SaveAsync(Teacher, [.. Items.Zip(points ?? Usual, (item, p) => Row(item, enrolment, p))]), HttpStatusCode.OK);

    public Task<HttpResponseMessage> LockAsync(HttpClient by) => by.PostAsync($"/api/schools/classes/{Id}/terms/{Term}/lock", null, Ct);

    public Task<HttpResponseMessage> ReopenAsync(HttpClient by, string? reason = "Sample correction") =>
        by.PostAsJsonAsync($"/api/schools/classes/{Id}/terms/{Term}/reopening", new { reason }, Ct);

    /// <summary>The grade of one learner in this term, as the server answers it.</summary>
    public async Task<JsonElement> GradeOfAsync(Guid enrolment, HttpClient? by = null) =>
        (await ReadAsync(by ?? Teacher, $"/api/schools/classes/{Id}/grades?termId={Term}")).GetProperty("learners").EnumerateArray()
            .Single(l => l.GetProperty("enrolmentId").GetGuid() == enrolment).GetProperty("grades").EnumerateArray().Single();

    public async Task<IReadOnlyList<(Guid Item, Guid Enrolment, decimal Points)>> StoredScoresAsync()
    {
        var scores = new List<(Guid, Guid, decimal)>();
        foreach (var id in await ListIdsAsync(_school.Principal, SchoolTypes.Score, $"&filter[Class][eq]={Id}"))
        {
            var data = (await _school.StoredAsync(id))!.Data;
            scores.Add((Guid.Parse(data["Item"].ToString()!), Guid.Parse(data["Enrolment"].ToString()!), Convert.ToDecimal(data["Points"], System.Globalization.CultureInfo.InvariantCulture)));
        }

        return scores;
    }
}
