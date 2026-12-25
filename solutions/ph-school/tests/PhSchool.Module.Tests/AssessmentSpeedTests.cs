using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Text.RegularExpressions;
using barakoCMS.Models;
using FluentAssertions;
using Marten;
using Npgsql;
using PhSchool.Module.ContentTypes;
using Xunit;
using static PhSchool.Module.Tests.TestSchool;

namespace PhSchool.Module.Tests;

/// <summary>What charging the fees of a whole grade level asks of the database.</summary>
[Collection(nameof(SchoolCollection))]
public partial class AssessmentSpeedTests(SchoolHost host)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Charging_a_grade_asks_little_for_each_learner_and_writes_what_core_writes_one_by_one()
    {
        const int learners = 12;
        var (quick, slow) = (await GradeAsync(learners), await GradeAsync(learners));
        // A field of the school's own is enough to send every entry through core.
        await ChangeTypesAsync(slow.School, t => t.Fields.Add(new FieldDefinition { Name = "SampleNote", DisplayName = "Sample note", Type = "string" }));

        var asked = await StatementsAsync(async () => await ShouldBeAsync(await quick.AssessAsync(), HttpStatusCode.OK));
        var askedOneByOne = await StatementsAsync(async () => await ShouldBeAsync(await slow.AssessAsync(), HttpStatusCode.OK));

        askedOneByOne.Should().HaveCountGreaterThan(learners * 250, "or nothing went through core and the two say the same for no reason");
        asked.Should().HaveCountLessThan(learners * 90);
        var (rows, oneByOne) = (await RowsAsync(quick.School.Slug), await RowsAsync(slow.School.Slug));
        rows.Should().HaveCount(learners * (1 + 6 + 4) + (learners / 3));
        Comparable(rows).Should().Equal(Comparable(oneByOne));
    }

    [Fact]
    public async Task A_rule_the_school_gave_its_ledger_still_refuses_the_entry_it_is_about()
    {
        var voucher = await GradeAsync(3);
        await ChangeTypesAsync(voucher.School, t => t.Uniqueness = [new UniquenessRule { Name = "SampleRule", Fields = [t.Name == SchoolTypes.LedgerEntry ? "Description" : "DueOn"] }]);

        var answer = await voucher.AssessAsync();

        answer.StatusCode.Should().Be(HttpStatusCode.Conflict, "the first learner's entries pass and those of the second have the same words");
        (await answer.Content.ReadAsStringAsync(Ct)).Should().Contain("SampleRule");
        (await ListIdsAsync(voucher.School.Cashier, SchoolTypes.LedgerEntry)).Should().BeEmpty();
    }

    [Fact]
    public async Task Payments_taken_while_a_grade_is_charged_are_all_kept_and_the_grade_is_charged_once()
    {
        const int learners = 12;
        var voucher = await GradeAsync(learners);
        var enrolments = await ListIdsAsync(voucher.School.Cashier, SchoolTypes.Enrolment);
        enrolments.Should().HaveCount(learners);
        var charging = voucher.AssessAsync();
        var paying = Enumerable.Range(0, 4).Select(async lane =>
        {
            var answers = new List<HttpResponseMessage>();
            foreach (var enrolment in enrolments.Where((_, i) => i % 4 == lane))
            {
                answers.Add(await voucher.School.Cashier.PostAsJsonAsync($"/api/schools/enrolments/{enrolment}/payments", new { amount = 100, paidOn = "2027-06-10" }, Ct));
            }

            return answers;
        }).ToList();

        await ShouldBeAsync(await charging, HttpStatusCode.OK);
        foreach (var answer in (await Task.WhenAll(paying)).SelectMany(a => a))
        {
            await ShouldBeAsync(answer, HttpStatusCode.OK);
        }

        var ledger = (await RowsAsync(voucher.School.Slug)).Where(r => r.Contains(" ledger-entry ", StringComparison.Ordinal)).ToList();
        ledger.Should().HaveCount((learners * 7) + (learners / 3), "six fees and a payment for each, and a grant for every third");
    }

    [Fact(Explicit = true)]
    public async Task A_grade_of_a_hundred_is_timed()
    {
        var voucher = await GradeAsync(100);
        var watch = Stopwatch.StartNew();
        var statements = await StatementsAsync(async () => await ShouldBeAsync(await voucher.AssessAsync(), HttpStatusCode.OK));
        var took = watch.Elapsed;
        watch.Restart();
        var again = await StatementsAsync(async () => await ShouldBeAsync(await voucher.AssessAsync(), HttpStatusCode.OK));
        var report = new List<string> { $"first {took.TotalSeconds:0.00} s, {statements.Count} statements; again {watch.Elapsed.TotalSeconds:0.00} s, {again.Count} statements" };
        report.AddRange(statements.GroupBy(s => s).OrderByDescending(g => g.Count()).Take(60).Select(g => $"{g.Count(),6}  {g.Key}"));
        var to = Environment.GetEnvironmentVariable("PHSCHOOL_SPEED_REPORT")!;
        await File.WriteAllLinesAsync(to + ".txt", report, Ct);
        await File.WriteAllLinesAsync(to + ".rows", await RowsAsync(voucher.School.Slug), Ct);
    }

    private async Task ChangeTypesAsync(TestSchool school, Action<ContentTypeDefinition> change)
    {
        await using var session = host.OpenSession(school.Slug);
        var types = await session.Query<ContentTypeDefinition>().Where(t => t.Name == SchoolTypes.LedgerEntry || t.Name == SchoolTypes.Instalment).ToListAsync(Ct);
        types.Should().HaveCount(2);
        foreach (var type in types)
        {
            change(type);
            session.Store(type);
        }

        await session.SaveChangesAsync(Ct);
    }

    /// <summary>The rows without the place of an entry, since fees are charged in the order of their ids, and the places by themselves.</summary>
    private static IReadOnlyList<string> Comparable(IReadOnlyList<string> rows) =>
    [
        .. rows.Select(r => Place().Replace(r, "$1")).Order(StringComparer.Ordinal),
        .. rows.Select(r => Place().Match(r)).Where(m => m.Success).Select(m => m.Value).Order(StringComparer.Ordinal),
    ];

    [GeneratedRegex("^(\\S+ ledger-entry )\\d+ (?=.*\"Sequence\": )|\"Sequence\": \\d+, ")]
    private static partial Regex Place();

    /// <summary>A grade level with six fees and a plan of four dates, where every third learner has a grant.</summary>
    private async Task<VoucherSchool> GradeAsync(int learners)
    {
        var school = await OpenAsync(host);
        var voucher = new VoucherSchool(school);
        await voucher.EnterFeesAsync();
        foreach (var (code, amount) in new[] { ("LAB", 750.25m), ("BOOKS", 2300m), ("ID", 150.5m), ("SPORTS", 410.35m) })
        {
            await voucher.AddFeeAsync(code, amount, "other");
        }

        var section = await school.AddSectionAsync("Sample Yakal", school.Teacher, capacity: 500);
        foreach (var some in Enumerable.Range(1, learners).Chunk(25))
        {
            var made = some.Select(n => (Name: $"Halimbawa{n:000}", Learner: Guid.NewGuid(), Enrolment: Guid.NewGuid(), HasGrant: n % 3 == 0)).ToList();
            await BatchAsync(school.Registrar, made.Select(m => (m.Learner, SchoolTypes.Learner, (object)LearnerData(m.Name))));
            await BatchAsync(school.Registrar, made.Select(m => (m.Enrolment, SchoolTypes.Enrolment, (object)school.ApplicationData(m.Learner, section))));
            await BatchAsync(school.Registrar, made.Where(m => m.HasGrant).Select(m => (Guid.NewGuid(), SchoolTypes.SubsidyGrant, (object)new { m.Enrolment, Program = "sample-voucher", Amount = 9000, Status = "active" })));
        }

        return voucher;
    }

    private static async Task BatchAsync(HttpClient by, IEnumerable<(Guid Id, string Type, object Data)> entries) =>
        await ShouldBeAsync(
            await by.PostAsJsonAsync("/api/contents/batch", new { steps = entries.Select(e => new { op = "create", id = e.Id, contentType = e.Type, data = Named(e.Data) }) }, Ct), HttpStatusCode.OK);

    /// <summary>What was asked of the database while something ran.</summary>
    private static async Task<List<string>> StatementsAsync(Func<Task> run)
    {
        var asked = new List<string>();
        using var listener = new ActivityListener
        {
            ShouldListenTo = s => s.Name == "Npgsql",
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllData,
            ActivityStopped = a =>
            {
                lock (asked)
                {
                    asked.Add((a.GetTagItem("db.query.text") ?? a.GetTagItem("db.statement") ?? a.DisplayName).ToString()!.ReplaceLineEndings(" "));
                }
            },
        };
        ActivitySource.AddActivityListener(listener);
        await run();
        return asked;
    }

    /// <summary>Every charge, grant, due date and enrolment with its events, by the learner's name and without what is another each time.</summary>
    private async Task<IReadOnlyList<string>> RowsAsync(string tenant)
    {
        const string sql = """
            select l.data -> 'Data' ->> 'LastName' || ' ' || (d.data ->> 'ContentType') || ' ' || coalesce(d.data -> 'Data' ->> 'Sequence', d.data -> 'Data' ->> 'Number', '') || ' '
                || (d.data - 'Id' - 'CreatedAt' - 'UpdatedAt' - 'Data' - 'SearchText' - 'LastModifiedBy' - 'CreatedBy')::text
                || ((d.data -> 'Data') - 'Enrolment' - 'Grant' - 'Fee' - 'ReferenceNumber' - 'Learner' - 'Section' - 'SchoolYear')::text
                || regexp_replace(coalesce(d.data -> 'Data' ->> 'ReferenceNumber', ''), 'GRANT-.*', 'GRANT')
                || ' fee ' || coalesce((select f.data -> 'Data' ->> 'Code' from mt_doc_contents f where f.tenant_id = d.tenant_id and f.id::text = d.data -> 'Data' ->> 'Fee'), '')
                || ' events ' || coalesce((select string_agg(v.type || ' ' || (select string_agg(k, ',' order by k) from jsonb_object_keys(v.data) k) || ' ' || coalesce((select string_agg(k, ',' order by k) from jsonb_object_keys(v.headers) k), ''), '; ' order by v.version)
                    from mt_events v where v.tenant_id = d.tenant_id and v.stream_id = d.id), '')
            from mt_doc_contents d
            join mt_doc_contents e on e.tenant_id = d.tenant_id and e.id::text = coalesce(d.data -> 'Data' ->> 'Enrolment', d.id::text)
            join mt_doc_contents l on l.tenant_id = d.tenant_id and l.id::text = e.data -> 'Data' ->> 'Learner'
            where d.tenant_id = $1 and d.data ->> 'ContentType' in ('ledger-entry', 'instalment', 'enrolment')
            """;
        await using var db = new NpgsqlConnection(host.ConnectionString);
        await db.OpenAsync(Ct);
        await using var command = new NpgsqlCommand(sql, db) { Parameters = { new() { Value = tenant } } };
        await using var reader = await command.ExecuteReaderAsync(Ct);
        var rows = new List<string>();
        while (await reader.ReadAsync(Ct))
        {
            rows.Add(reader.GetString(0));
        }

        rows.Sort(StringComparer.Ordinal);
        return rows;
    }
}
