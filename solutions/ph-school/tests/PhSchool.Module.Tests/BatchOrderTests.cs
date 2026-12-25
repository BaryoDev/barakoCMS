using System.Net;
using System.Net.Http.Json;
using FluentAssertions;
using PhSchool.Module.ContentTypes;
using Xunit;
using static PhSchool.Module.Tests.TestSchool;

namespace PhSchool.Module.Tests;

/// <summary>Batches sent at the same moment that touch the same sections, learners or classes in another order.</summary>
[Collection(nameof(SchoolCollection))]
public class BatchOrderTests(SchoolHost host)
{
    private const int Batches = 3;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData("applications for the same sections")]
    [InlineData("learners seated in the same sections")]
    [InlineData("payments of the same learners")]
    [InlineData("attendance of the same sections")]
    [InlineData("scores of the same classes")]
    public async Task Batches_that_touch_the_same_records_in_another_order_are_all_saved(string what)
    {
        var school = await OpenAsync(host);
        var (by, type, steps) = await PrepareAsync(school, what);
        steps.Should().HaveCount(Batches).And.OnlyContain(s => s.Count >= 6);
        // The first forwards, the second backwards, and the third from the middle.
        steps[1].Reverse();
        steps[2] = [.. steps[2].Skip(steps[2].Count / 2), .. steps[2].Take(steps[2].Count / 2)];

        var answers = await Task.WhenAll(steps.Select(s => by.PostAsJsonAsync("/api/contents/batch", new { steps = s }, Ct)));

        foreach (var answer in answers)
        {
            await ShouldBeAsync(answer, HttpStatusCode.OK, what);
        }

        if (type is not null)
        {
            (await ListIdsAsync(by, type)).Should().HaveCount(steps.Sum(s => s.Count));
        }
    }

    private static object Create(string type, object data) => new { op = "create", id = Guid.NewGuid(), contentType = type, data = Named(data) };

    /// <summary>Who sends the batches, the type they make entries of, and the steps of each in one order.</summary>
    private static async Task<(HttpClient By, string? Type, List<object>[] Steps)> PrepareAsync(TestSchool school, string what)
    {
        switch (what)
        {
            case "applications for the same sections":
                return (school.Registrar, SchoolTypes.Enrolment, [.. (await ApplicationsAsync(school, 24)).Select(b => b.Select(a => Create(SchoolTypes.Enrolment, a.Data)).ToList())]);
            case "learners seated in the same sections":
                await new VoucherSchool(school).EnterFeesAsync();
                var applied = await ApplicationsAsync(school, 12);
                foreach (var batch in applied)
                {
                    await SendAsync(school.Registrar, batch.Select(a => (object)new { op = "create", id = a.Id, contentType = SchoolTypes.Enrolment, data = Named(a.Data) }));
                }

                await ShouldBeAsync(await school.Cashier.PostAsJsonAsync("/api/schools/assessments", new { schoolYear = 2027, gradeLevel = 7, on = "2027-06-10" }, Ct), HttpStatusCode.OK);
                return (school.Registrar, null, [.. applied.Select(b => b.Select(a => (object)new { op = "transition", id = a.Id, transition = "Enrol", data = Named(new { EnrolledOn = "2027-06-14" }) }).ToList())]);
            case "payments of the same learners":
                var payers = (await ApplicationsAsync(school, 12))[0];
                await SendAsync(school.Registrar, payers.Select(a => (object)new { op = "create", id = a.Id, contentType = SchoolTypes.Enrolment, data = Named(a.Data) }));
                return (school.Cashier, SchoolTypes.LedgerEntry, Each(_ => payers.Select(p => Create(SchoolTypes.LedgerEntry, Entry(p.Id, "payment", 100m)))));
            case "attendance of the same sections":
                var seated = new List<(Guid Section, Guid Enrolment)>();
                for (var i = 0; i < 6; i++)
                {
                    var section = await school.AddSectionAsync($"Sample {i}", school.Teacher);
                    seated.Add((section, await school.EnrolAsync(await school.AddLearnerAsync(), section)));
                }

                return (school.Teacher, SchoolTypes.AttendanceDay, Each(b => seated.Select(s => Create(SchoolTypes.AttendanceDay, new { s.Enrolment, s.Section, Day = $"2027-06-{15 + b}", Mark = "present" }))));
            default:
                var learner = await school.EnrolAsync(await school.AddLearnerAsync());
                var items = new List<(Guid Class, Guid[] Items)>();
                for (var i = 0; i < 6; i++)
                {
                    var taught = await school.AddClassAsync(school.Section, school.Teacher, $"ORDER-{i}");
                    items.Add((taught, [await school.AddItemAsync(inClass: taught), await school.AddItemAsync(inClass: taught), await school.AddItemAsync(inClass: taught)]));
                }

                return (school.Teacher, SchoolTypes.Score, Each(b => items.Select(i => Create(SchoolTypes.Score, new { Item = i.Items[b], i.Class, Enrolment = learner, Points = 5 }))));
        }
    }

    private static List<object>[] Each(Func<int, IEnumerable<object>> steps) => [.. Enumerable.Range(0, Batches).Select(b => steps(b).ToList())];

    /// <summary>Applications of new learners, spread over the same six sections in the same order in each batch.</summary>
    private static async Task<List<(Guid Id, Dictionary<string, object> Data)>[]> ApplicationsAsync(TestSchool school, int inABatch)
    {
        var sections = new List<Guid>();
        for (var i = 0; i < 6; i++)
        {
            sections.Add(await school.AddSectionAsync($"Sample {i}", school.Teacher));
        }

        var made = new List<List<(Guid, Dictionary<string, object>)>>();
        for (var b = 0; b < Batches; b++)
        {
            var learners = Enumerable.Range(0, inABatch).Select(_ => Guid.NewGuid()).ToList();
            await SendAsync(school.Registrar, learners.Select(l => (object)new { op = "create", id = l, contentType = SchoolTypes.Learner, data = Named(LearnerData()) }));
            made.Add([.. learners.Select((l, i) => (Guid.NewGuid(), school.ApplicationData(l, sections[i * sections.Count / inABatch])))]);
        }

        return [.. made];
    }

    private static async Task SendAsync(HttpClient by, IEnumerable<object> steps) =>
        await ShouldBeAsync(await by.PostAsJsonAsync("/api/contents/batch", new { steps }, Ct), HttpStatusCode.OK);
}
