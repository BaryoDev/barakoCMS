using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using FluentAssertions;
using Npgsql;
using PhSchool.Module.ContentTypes;
using Xunit;
using static PhSchool.Module.Tests.TestSchool;

namespace PhSchool.Module.Tests;

/// <summary>
/// How long the screens wait with 500,000 attendance marks of five schools in the database, and 550,000
/// other entries beside them. It fills the database for some minutes, so it runs only when asked for:
/// <c>dotnet run --project tests/PhSchool.Module.Tests -- -explicit only -class PhSchool.Module.Tests.SpeedTests</c>.
/// </summary>
[Collection(nameof(SchoolCollection))]
public sealed class SpeedTests(SchoolHost host)
{
    private static readonly int Schools = int.Parse(Environment.GetEnvironmentVariable("PHSCHOOL_SPEED_SCHOOLS") ?? "5", CultureInfo.InvariantCulture);
    private const int LearnersOfYear = 500;
    private const int Learners = 2500;
    private const int InSection = 40;

    private readonly List<(string What, double Seconds)> _times = [];

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact(Explicit = true)]
    public async Task Forty_marks_are_saved_in_under_two_seconds_with_half_a_million_in_the_database()
    {
        var school = await OpenAsync(host);
        var section = await school.AddSectionAsync("Sample Yakal", school.Teacher, grade: 11);
        await FillAsync(school, section);
        var taught = Id(school.Slug, "class", 0);
        var fresh = await school.AddItemAsync(inClass: taught);
        Guid[] enrolments = [.. Enumerable.Range(1, InSection).Select(n => Id(school.Slug, "enrolment", n))];
        var learner = Id(school.Slug, "learner", 1);

        object Mark(Guid enrolment, string day) => new { Enrolment = enrolment, Section = section, Day = day, Mark = "present" };
        await TimeAsync("save 1 mark", () => CreateAsync(school.Teacher, SchoolTypes.AttendanceDay, Mark(enrolments[0], "2028-02-01")));
        await TimeAsync("save 40 marks in one request", () => BatchAsync(school.Teacher, SchoolTypes.AttendanceDay, enrolments.Select(e => Mark(e, "2028-02-02"))));
        await TimeAsync("save 40 scores in one request", () => school.Teacher.PutAsJsonAsync(
            $"/api/schools/classes/{taught}/scores", new { scores = enrolments.Select(e => ClassRecord.Row(fresh, e, 15)) }, Ct));
        await TimeAsync("take a payment", () => school.Cashier.PostAsJsonAsync($"/api/schools/enrolments/{enrolments[0]}/payments", new { amount = 100, paidOn = "2027-08-01" }, Ct));
        await TimeAsync("post a charge", () => CreateAsync(school.Cashier, SchoolTypes.LedgerEntry, Entry(enrolments[1], "charge", 10)));
        var newcomer = await school.AddLearnerAsync("Halimbawang");
        await TimeAsync("apply for enrolment", () => CreateAsync(school.Registrar, SchoolTypes.Enrolment, school.ApplicationData(newcomer)));
        var assessed = await school.AssessedAsync(await school.AddLearnerAsync("Halimbawan"));
        await TimeAsync("enrol", () => StepAsync(school.Registrar, assessed, "Enrolled", "2027-06-14"));

        await TimeAsync("attendance screen, one day", () => school.Teacher.GetAsync(
            $"/api/contents?contentType=attendance-day&filter[Section][eq]={section}&filter[Day][eq]=2027-07-01&pageSize=100&sortOrder=asc", Ct));
        await TimeAsync("scores screen, one page", () => school.Teacher.GetAsync($"/api/contents?contentType=score&filter[Class][eq]={taught}&pageSize=100&sortOrder=asc", Ct));
        await TimeAsync("attendance screen, July page by page", () => EveryPageAsync(school.Teacher, $"contentType=attendance-day&filter[Section][eq]={section}&filter[Day][gte]=2027-07-01&filter[Day][lte]=2027-07-31"));
        await TimeAsync("attendance screen, July in one answer", () => school.Teacher.GetAsync($"/api/schools/sections/{section}/attendance?from=2027-07-01&to=2027-07-31", Ct));
        await TimeAsync("class screen, page by page", () => ClassScreenAsync(school, taught));
        await TimeAsync("class screen in one answer", () => school.Teacher.GetAsync($"/api/schools/classes/{taught}/records?termId={school.Term}", Ct));
        await TimeAsync("grades of a class", () => school.Teacher.GetAsync($"/api/schools/classes/{taught}/grades", Ct));
        await TimeAsync("attendance of a section for a month", () => MonthAsync(school, section));
        await TimeAsync("statement of a learner", () => school.Cashier.GetAsync($"/api/schools/learners/{learner}/statement?schoolYear=2027&asOf=2027-10-01", Ct));
        await TimeAsync("what every family owes", () => school.Cashier.GetAsync("/api/schools/balances?schoolYear=2027&asOf=2028-01-10", Ct));
        await TimeAsync("find a learner by name", () => school.Registrar.PostAsJsonAsync("/api/schools/learners/search", new { text = "Halimbawa77", schoolYear = 2027 }, Ct));
        await TimeAsync("find a learner by LRN", () => school.Registrar.PostAsJsonAsync("/api/schools/learners/search", new { text = "999900000077", schoolYear = 2027 }, Ct));
        await TimeAsync("voucher check of a year", () => school.Registrar.GetAsync("/api/schools/vouchers/check?schoolYear=2027&asOf=2028-01-10", Ct));

        TestContext.Current.SendDiagnosticMessage(string.Join('\n', _times.Select(t => $"{t.Seconds.ToString("0.00", CultureInfo.InvariantCulture),7} s  {t.What}")));
        await ExplainAsync(school.Slug, enrolments[0]);
        _times.Single(t => t.What == "save 40 marks in one request").Seconds.Should().BeLessThan(2);
    }

    /// <summary>What the class screen did before one answer had it all: the items of the term, every score of the class, its excuses and its ratings.</summary>
    private static async Task<HttpResponseMessage> ClassScreenAsync(TestSchool school, Guid taught)
    {
        await Task.WhenAll(new[] { $"score&filter[Class][eq]={taught}", $"score-excuse&filter[Class][eq]={taught}", $"learning-rating&filter[Class][eq]={taught}&filter[Term][eq]={school.Term}", $"year-end-rating&filter[Class][eq]={taught}" }
            .Select(q => EveryPageAsync(school.Teacher, $"contentType={q}")));
        return await EveryPageAsync(school.Teacher, $"contentType=class-record-item&filter[Class][eq]={taught}&filter[Term][eq]={school.Term}");
    }

    /// <summary>The first page, and then six at a time, as the browser asks.</summary>
    private static async Task<HttpResponseMessage> EveryPageAsync(HttpClient by, string query)
    {
        Task<HttpResponseMessage> Page(int page) => by.GetAsync($"/api/contents?{query}&pageSize=100&sortOrder=asc&page={page}", Ct);
        var first = await Page(1);
        var pages = (System.Text.Json.JsonDocument.Parse(await ShouldBeAsync(first, HttpStatusCode.OK)).RootElement.GetProperty("totalItems").GetInt32() + 99) / 100;
        foreach (var six in Enumerable.Range(2, Math.Max(0, pages - 1)).Chunk(6))
        {
            foreach (var answer in await Task.WhenAll(six.Select(Page)))
            {
                await ShouldBeAsync(answer, HttpStatusCode.OK);
            }
        }

        return first;
    }

    private static Task<HttpResponseMessage> BatchAsync(HttpClient caller, string type, IEnumerable<object> entries) =>
        caller.PostAsJsonAsync("/api/contents/batch", new { steps = entries.Select(e => new { op = "create", id = Guid.NewGuid(), contentType = type, data = Named(e) }) }, Ct);

    private static Task<HttpResponseMessage> MonthAsync(TestSchool school, Guid section)
    {
        var body = new ByteArrayContent(MadeUpBlank.Of("sf2-shs"));
        body.Headers.ContentType = new("application/octet-stream");
        return school.Registrar.PostAsync($"/api/schools/forms/sf2-shs/check?sectionId={section}&month=2027-07", body, Ct);
    }

    /// <summary>The middle of three, after one that is not counted. A second save of the same thing is refused, so what writes is timed once.</summary>
    private async Task TimeAsync(string what, Func<Task<HttpResponseMessage>> send)
    {
        var reads = what.StartsWith("find", StringComparison.Ordinal) || what.Contains(" of ", StringComparison.Ordinal) || what.Contains("screen", StringComparison.Ordinal);
        var took = new List<double>();
        for (var i = 0; i < (reads ? 4 : 1); i++)
        {
            var watch = Stopwatch.StartNew();
            var response = await send();
            took.Add(watch.Elapsed.TotalSeconds);
            await ShouldBeAsync(response, HttpStatusCode.OK, what);
        }

        _times.Add((what, reads ? took.Skip(1).Order().ElementAt(1) : took[0]));
    }

    private static Guid Id(string tenant, string kind, int number) =>
        Guid.Parse(Convert.ToHexString(System.Security.Cryptography.MD5.HashData(System.Text.Encoding.UTF8.GetBytes($"{tenant}/{kind}/{number}"))));

    /// <summary>Copies one real entry of each type many times, straight in the database. The first forty learners sit in the section that is timed.</summary>
    private async Task FillAsync(TestSchool school, Guid section)
    {
        var learner = await school.AddLearnerAsync("Halimbawa", "999912345678");
        var enrolment = await school.EnrolAsync(learner);
        var other = await school.AddSectionAsync("Sample Molave", school.Teacher, capacity: 500);
        var mark = await school.AddAsync(school.Teacher, SchoolTypes.AttendanceDay, new { Enrolment = enrolment, school.Section, Day = "2027-06-15", Mark = "present" });
        var item = await school.AddItemAsync();
        var score = await school.AddAsync(school.Teacher, SchoolTypes.Score, new { Item = item, school.Class, Enrolment = enrolment, Points = 12 });
        var charge = await school.AddAsync(school.Cashier, SchoolTypes.LedgerEntry, Entry(enrolment, "charge", 250.25m));
        var subjects = new List<Guid>();
        for (var c = 0; c < 8; c++)
        {
            subjects.Add(await school.AddAsync(school.Registrar, SchoolTypes.Subject, new { Code = $"SPEED-{c}", Name = $"Sample subject {c}" }));
        }

        var earlier = await school.AddAsync(school.Registrar, SchoolTypes.SchoolYear, new { StartYear = 2026, AgeCutOff = "2026-10-31" });

        await using var db = new NpgsqlConnection(host.ConnectionString);
        await db.OpenAsync(Ct);
        var columns = await ContentColumns.WritableAsync(db);
        await RunAsync(db, "create function pg_temp.nth(tenant text, kind text, n int) returns text language sql immutable as $$ select md5(tenant || '/' || kind || '/' || n)::uuid::text $$");
        foreach (var tenant in Enumerable.Range(1, Schools - 1).Select(n => $"speed-{n}").Prepend(school.Slug))
        {
            async Task Copy(Guid from, string kind, string rows, string change) => await RunAsync(db, $"""
                insert into mt_doc_contents ({columns})
                select {columns} from (select (jsonb_populate_record(t, jsonb_build_object('id', i.id, 'tenant_id', '{tenant}', 'data',
                    t.data || jsonb_build_object('Id', i.id) || jsonb_build_object('Data', (t.data -> 'Data') || {change})))).*
                from mt_doc_contents t, {rows}, lateral (select pg_temp.nth('{tenant}', '{kind}', n::int) as id) i
                where t.id = '{from}') copies
                """);

            string Of(string kind, string n) => $"pg_temp.nth('{tenant}', '{kind}', ({n})::int)";
            var enrolled = $"generate_series(1, {LearnersOfYear}) e";
            await Copy(learner, "learner", $"generate_series(1, {Learners}) n", "jsonb_build_object('LastName', 'Halimbawa' || n, 'Lrn', (999900000000 + n)::text)");
            await Copy(enrolment, "enrolment", $"generate_series(1, {Learners}) n", $"""
                jsonb_build_object('Learner', {Of("learner", "n")}, 'SchoolYear', case when n <= {LearnersOfYear} then '{school.Year}' else '{earlier}' end,
                    'GradeLevel', case when n <= {InSection} then 11 else 7 end, 'Section', case when n <= {InSection} then '{section}' else '{other}' end)
                """);
            await Copy(mark, "mark", $"{enrolled}, generate_series(1, 200) d, lateral (select e * 1000 + d) as x(n)", $"""
                jsonb_build_object('Enrolment', {Of("enrolment", "e")}, 'Section', case when e <= {InSection} then '{section}' else '{other}' end, 'Day', ('2027-06-14'::date + d)::text)
                """);
            // Thirteen sections with eight classes each, and twenty assessments in every class.
            var classes = $"generate_series(0, {LearnersOfYear / InSection}) g, generate_series(0, 7) c";
            await Copy(school.Class, "class", $"{classes}, lateral (select g * 100 + c) as x(n)", $"""
                jsonb_build_object('Section', case when g = 0 then '{section}' else '{other}' end, 'WeightGroup', 'academic',
                    'Subject', (array['{string.Join("','", subjects)}'])[c + 1])
                """);
            await Copy(item, "item", $"{classes}, generate_series(1, 20) s, lateral (select g * 1000 + c * 20 + s) as x(n)", $"jsonb_build_object('Class', {Of("class", "g * 100 + c")})");
            await Copy(score, "score", $"{enrolled}, generate_series(0, 7) c, generate_series(1, 20) s, lateral (select e * 1000 + c * 20 + s) as x(n)", $"""
                jsonb_build_object('Enrolment', {Of("enrolment", "e")}, 'Class', {Of("class", $"(e - 1) / {InSection} * 100 + c")},
                    'Item', {Of("item", $"(e - 1) / {InSection} * 1000 + c * 20 + s")})
                """);
            await Copy(charge, "charge", $"generate_series(1, {Learners}) e, generate_series(1, 12) c, lateral (select e * 100 + c) as x(n)", $"""
                jsonb_build_object('Enrolment', {Of("enrolment", "e")}, 'Sequence', c, 'ReferenceNumber', 'SPEED-' || n)
                """);
        }

        await RunAsync(db, "analyze mt_doc_contents");
    }

    private static async Task RunAsync(NpgsqlConnection db, string sql)
    {
        await using var command = new NpgsqlCommand(sql, db) { CommandTimeout = 1200 };
        await command.ExecuteNonQueryAsync(Ct);
    }

    /// <summary>The plan for the question "is there a mark for this learner on this day", the way core asks it and the way this module does.</summary>
    private async Task ExplainAsync(string tenant, Guid enrolment)
    {
        const string ofType = "d.tenant_id = @tenant and lower(d.data ->> 'ContentType') = 'attendance-day'";
        await using var db = new NpgsqlConnection(host.ConnectionString);
        await db.OpenAsync(Ct);
        foreach (var (who, condition) in new[]
        {
            ("core", $"""
                {ofType} and (select jsonb_agg(coalesce((select e.value from jsonb_each(d.data -> 'Data') e where lower(e.key) = lower(f.name) order by e.key collate "C" limit 1), 'null'::jsonb) order by f.ord)
                    from unnest(array['Enrolment', 'Day']) with ordinality as f(name, ord)) = jsonb_build_array(@enrolment, '2028-02-03')
                """),
            ("module", "d.tenant_id = @tenant and d.data ->> 'ContentType' = 'attendance-day' and d.data -> 'Data' ->> 'Enrolment' is not null and d.data -> 'Data' ->> 'Enrolment' = @enrolment and d.data -> 'Data' ->> 'Day' = '2028-02-03'"),
        })
        {
            await using var command = new NpgsqlCommand($"explain (analyze, buffers) select d.id from mt_doc_contents d where {condition} limit 1", db) { CommandTimeout = 1200 };
            command.Parameters.AddWithValue("tenant", tenant);
            command.Parameters.AddWithValue("enrolment", enrolment.ToString());
            await using var reader = await command.ExecuteReaderAsync(Ct);
            var plan = new List<string>();
            while (await reader.ReadAsync(Ct))
            {
                plan.Add(reader.GetString(0));
            }

            TestContext.Current.SendDiagnosticMessage($"Plan, {who}:\n{string.Join('\n', plan)}");
        }
    }
}
