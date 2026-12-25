using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using barakoCMS.Core.Interfaces;
using barakoCMS.Models;
using FluentAssertions;
using Marten;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using PhSchool.Module.ContentTypes;
using PhSchool.Module.Guards;
using PhSchool.Module.Install;
using PhSchool.Module.Loading;
using Xunit;
using static PhSchool.Module.Tests.TestSchool;

namespace PhSchool.Module.Tests;

/// <summary>One entry for each value, kept without reading every entry of the school.</summary>
[Collection(nameof(SchoolCollection))]
public class UniqueEntriesTests(SchoolHost host)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public void No_type_that_grows_with_the_learners_leaves_its_rule_to_core()
    {
        var types = SchoolTypeDefinitions.All();

        var leftToCore = types.Where(t => t.Uniqueness is { Count: > 0 }).ToList();
        leftToCore.Should().HaveCount(16);
        leftToCore.Should().NotContain(t => t.Fields.Exists(f => f.Name == "Enrolment" || f.Name == "Learner" || f.Name == "Class"));
        var checkedHere = SchoolTypeDefinitions.CheckedHere.SelectMany(t => t.Value.Select(r => $"{t.Key} {r.Name} {string.Join("+", r.Fields)}{(r.WhenState is null ? "" : " " + r.WhenState)}"));
        checkedHere.Should().BeEquivalentTo(
            "learner-document OneItemPerKindAndYear Learner+Kind+SchoolYear", "enrolment OneEnrolledPerYear Learner+SchoolYear Enrolled",
            "attendance-day OneMarkPerDay Enrolment+Day", "instalment OneInstalmentPerNumber Enrolment+Number",
            "ledger-entry OneVoidPerEntry Voids", "ledger-entry OneEntryPerPlace Enrolment+Sequence",
            "score OneScorePerItem Item+Enrolment", "score-excuse OneExcusePerItem Item+Enrolment",
            "learning-rating OneRatingPerTerm Class+Term+Enrolment", "year-end-rating OneRatingPerYear Class+Enrolment",
            "outside-grade OneGradePerTerm Class+Term+Enrolment", "moved-term-decision OneDecisionPerTerm Class+Term+Enrolment",
            "term-lock OneLockPerStep Class+Term+Step", "term-reopening OneReopeningPerStep Class+Term+Step",
            "head-decision OneDecisionOnEach Enrolment+About", "remedial-mark OneMarkPerArea Enrolment+Subject",
            "award-clearance OneAnswerPerEnrolment Enrolment", "report-card-issue OneIssuePerVersion Enrolment+ThroughTerm+Version");
        SchoolTypeDefinitions.CheckedHere.Values.SelectMany(r => r).Should().OnlyContain(r => r.Fields.Exists(f => EntryIndexes.All.ContainsKey($"phschool_contents_by_{f.ToLowerInvariant()}")));
    }

    [Fact]
    public async Task A_second_mark_for_a_day_is_refused_alone_in_a_batch_and_twice_in_one_batch()
    {
        var school = await OpenAsync(host);
        var enrolment = await school.EnrolAsync(await school.AddLearnerAsync());
        object Mark(string day, Guid? of = null) => new { Enrolment = of ?? enrolment, school.Section, Day = day, Mark = "present" };
        await school.AddAsync(school.Teacher, SchoolTypes.AttendanceDay, Mark("2027-07-01"));

        var alone = await ShouldBeAsync(await CreateAsync(school.Teacher, SchoolTypes.AttendanceDay, Mark("2027-07-01")), HttpStatusCode.Conflict);
        var shouted = new Dictionary<string, object> { ["enrolment"] = $"{{{enrolment.ToString().ToUpperInvariant()}}}", ["Section"] = school.Section, ["Day"] = "2027-07-01", ["Mark"] = "absent" };
        await ShouldBeAsync(await CreateAsync(school.Teacher, SchoolTypes.AttendanceDay, shouted), HttpStatusCode.Conflict);
        var second = await ShouldBeAsync(await BatchAsync(school, Mark("2027-07-02"), Mark("2027-07-01")), HttpStatusCode.Conflict);
        var twice = await ShouldBeAsync(await BatchAsync(school, Mark("2027-07-03"), Mark("2027-07-03")), HttpStatusCode.Conflict);

        foreach (var refused in new[] { alone, second, twice })
        {
            refused.Should().Contain("The rule 'OneMarkPerDay' on 'attendance-day' allows one entry per value, and another entry already holds this one.")
                .And.NotContain(enrolment.ToString()).And.NotContain("2027-07-0");
        }

        second.Should().Contain("steps[1]");
        twice.Should().Contain("steps[1]");
        (await ListIdsAsync(school.Teacher, SchoolTypes.AttendanceDay)).Should().ContainSingle("a batch is all or nothing");
    }

    [Fact]
    public async Task Of_marks_sent_at_the_same_moment_one_is_kept()
    {
        var school = await OpenAsync(host);
        var enrolment = await school.EnrolAsync(await school.AddLearnerAsync());

        var sent = await Task.WhenAll(Enumerable.Range(0, 6).Select(_ =>
            CreateAsync(school.Teacher, SchoolTypes.AttendanceDay, new { Enrolment = enrolment, school.Section, Day = "2027-07-01", Mark = "late" })));

        sent.Count(r => r.StatusCode == HttpStatusCode.OK).Should().Be(1);
        sent.Count(r => r.StatusCode == HttpStatusCode.Conflict).Should().Be(5);
    }

    [Fact]
    public async Task Two_of_one_value_in_one_save_are_refused()
    {
        var school = await OpenAsync(host);
        await using var session = host.OpenSession(school.Slug);
        var enrolment = Guid.NewGuid();

        await FluentActions.Awaiting(() => UniqueEntries.CheckAsync(session, [Mark(enrolment, "2027-07-01"), Mark(enrolment, "2027-07-02")], Ct)).Should().NotThrowAsync();
        await FluentActions.Awaiting(() => UniqueEntries.CheckAsync(session, [Mark(enrolment, "2027-07-01"), Mark(enrolment, "2027-07-01")], Ct))
            .Should().ThrowAsync<ContentUniquenessException>();
    }

    [Fact]
    public async Task A_save_waits_for_another_of_the_same_value_and_then_sees_it()
    {
        var school = await OpenAsync(host);
        var enrolment = await school.EnrolAsync(await school.AddLearnerAsync());
        var (first, second) = (Mark(enrolment, "2027-07-01"), Mark(enrolment, "2027-07-01"));
        first.Data["Section"] = school.Section.ToString();
        await using var one = host.OpenSession(school.Slug);
        await using var two = host.OpenSession(school.Slug);
        await UniqueEntries.CheckAsync(one, [first], Ct);

        var waiting = UniqueEntries.CheckAsync(two, [second], Ct);
        await Task.Delay(500, Ct);
        waiting.IsCompleted.Should().BeFalse("the first has not finished");
        one.Store(first);
        await one.SaveChangesAsync(Ct);

        (await FluentActions.Awaiting(() => waiting).Should().ThrowAsync<ContentUniquenessException>()).Which.IsInProgress.Should().BeFalse();
    }

    /// <summary>Two people save one class at the same moment, each in another order and entry by entry, as a batch does.</summary>
    [Fact]
    public async Task Two_saves_that_wait_on_each_other_end_with_one_told_to_try_again()
    {
        var school = await OpenAsync(host);
        var enrolment = Guid.NewGuid();
        await using var one = host.OpenSession(school.Slug);
        await using var two = host.OpenSession(school.Slug);
        await UniqueEntries.CheckAsync(one, [Mark(enrolment, "2027-07-01")], Ct);
        await UniqueEntries.CheckAsync(two, [Mark(enrolment, "2027-07-02")], Ct);

        async Task<Exception?> TryAsync(IDocumentSession session, string day)
        {
            try
            {
                await UniqueEntries.CheckAsync(session, [Mark(enrolment, day)], Ct);
                return null;
            }
            catch (Exception e)
            {
                return e;
            }
        }

        var ends = await Task.WhenAll(TryAsync(one, "2027-07-02"), TryAsync(two, "2027-07-01"));

        ends.Where(e => e is null).Should().ContainSingle();
        ends.Single(e => e is not null).Should().BeOfType<ContentUniquenessException>().Which.IsInProgress.Should().BeTrue();
    }

    private static Content Mark(Guid enrolment, string day) => new()
    {
        Id = Guid.NewGuid(), ContentType = SchoolTypes.AttendanceDay, Data = new() { ["Enrolment"] = enrolment.ToString(), ["Section"] = enrolment.ToString(), ["Day"] = day, ["Mark"] = "present" },
    };

    [Fact]
    public async Task One_paper_of_a_kind_is_one_in_any_spelling_and_without_a_year_as_well()
    {
        var school = await OpenAsync(host);
        var learner = await school.AddLearnerAsync();
        Task<HttpResponseMessage> AddAsync(string kind, Guid? year) => CreateAsync(
            school.Registrar, SchoolTypes.LearnerDocument, new { Learner = learner, Kind = kind, Status = "pending", SchoolYear = year });
        await ShouldBeAsync(await AddAsync(" Sample Form ", school.Year), HttpStatusCode.OK);
        await ShouldBeAsync(await AddAsync("sample form", null), HttpStatusCode.OK, "the year says another paper");

        foreach (var kind in new[] { "sample form", "SAMPLE FORM", "Sample Form " })
        {
            await ShouldBeAsync(await AddAsync(kind, school.Year), HttpStatusCode.Conflict, kind);
            await ShouldBeAsync(await AddAsync(kind, null), HttpStatusCode.Conflict, kind);
        }

        var papers = await ListIdsAsync(school.Registrar, SchoolTypes.LearnerDocument);
        papers.Should().HaveCount(2);
        (await Task.WhenAll(papers.Select(school.StoredAsync))).Select(p => p!.Data["Kind"].ToString()).Should().BeEquivalentTo("Sample Form", "sample form");
    }

    [Fact]
    public async Task An_entry_can_be_saved_again_and_two_that_were_the_same_before_stay_as_they_are()
    {
        var school = await OpenAsync(host);
        var learner = await school.AddLearnerAsync();
        var paper = new { Learner = learner, Kind = "sample-form", Status = "pending", SchoolYear = school.Year };
        var first = await school.AddAsync(school.Registrar, SchoolTypes.LearnerDocument, paper);
        await school.AddAsync(school.Registrar, SchoolTypes.LearnerDocument, new { paper.Learner, paper.Kind, paper.Status });
        var other = await school.AddAsync(school.Registrar, SchoolTypes.LearnerDocument, new { paper.Learner, Kind = "sample-other", paper.Status, paper.SchoolYear });
        await using (var db = new NpgsqlConnection(host.ConnectionString))
        {
            await db.OpenAsync(Ct);
            await using var same = new NpgsqlCommand("update mt_doc_contents set data = jsonb_set(data, '{Data,Kind}', '\"sample-form\"') where id = @id", db);
            same.Parameters.AddWithValue("id", other);
            (await same.ExecuteNonQueryAsync(Ct)).Should().Be(1);
        }

        await ShouldBeAsync(await school.UpdateAsync(school.Registrar, first, ("Status", "received")), HttpStatusCode.OK, "it held the values before");
        await ShouldBeAsync(await school.UpdateAsync(school.Registrar, other, ("Kind", "sample-third")), HttpStatusCode.OK);
        await ShouldBeAsync(await school.UpdateAsync(school.Registrar, other, ("Kind", "sample-form")), HttpStatusCode.Conflict);
    }

    [Fact]
    public async Task A_second_enrolled_enrolment_is_refused_whoever_writes_it()
    {
        var school = await OpenAsync(host);
        var learner = await school.AddLearnerAsync();
        var left = await school.EnrolAsync(learner);
        await ShouldBeAsync(await StepAsync(school.Registrar, left, "TransferredOut", "2027-07-05", "Sample reason"), HttpStatusCode.OK);
        var back = await school.ApplyAsync(learner);

        async Task SetAsync(Guid id, string state)
        {
            await using var session = host.OpenSession(school.Slug);
            var entry = (await session.LoadAsync<Content>(id, Ct))!;
            entry.LifecycleState = state;
            session.Store(entry);
            await session.SaveChangesAsync(Ct);
        }

        await SetAsync(back, "Enrolled");
        await FluentActions.Awaiting(() => SetAsync(left, "Enrolled")).Should().ThrowAsync<ContentUniquenessException>()
            .WithMessage("The rule 'OneEnrolledPerYear' on 'enrolment' allows one entry per value while Enrolled*");
        (await school.StoredAsync(left))!.LifecycleState.Should().Be("TransferredOut");
    }

    [Fact]
    public async Task Each_index_is_in_the_database_and_is_made_again_when_it_is_gone()
    {
        var store = host.Services.GetRequiredService<IDocumentStore>();
        await using var db = new NpgsqlConnection(host.ConnectionString);
        await db.OpenAsync(Ct);
        async Task<List<string>> ThereAsync()
        {
            var names = new List<string>();
            await using var command = new NpgsqlCommand("select indexname from pg_indexes where tablename = 'mt_doc_contents' and indexname like 'phschool%'", db);
            await using var reader = await command.ExecuteReaderAsync(Ct);
            while (await reader.ReadAsync(Ct))
            {
                names.Add(reader.GetString(0));
            }

            return names;
        }

        (await ThereAsync()).Should().BeEquivalentTo(EntryIndexes.All.Keys).And.HaveCount(10);
        await using (var drop = new NpgsqlCommand("drop index phschool_contents_by_lrn", db))
        {
            await drop.ExecuteNonQueryAsync(Ct);
        }

        (await EntryIndexes.CreateMissingAsync(store, NullLogger.Instance, Ct)).Should().Equal("phschool_contents_by_lrn");
        (await EntryIndexes.CreateMissingAsync(store, NullLogger.Instance, Ct)).Should().BeEmpty();
        (await ThereAsync()).Should().HaveCount(10);
        await FluentActions.Awaiting(() => store.Storage.Database.AssertDatabaseMatchesConfigurationAsync(Ct)).Should().NotThrowAsync("an index core does not know would fail its own check");
    }

    /// <summary>An index PostgreSQL does not use is only a cost, and one word said another way is enough for that.</summary>
    [Fact]
    public async Task Two_entries_may_trade_their_values_in_one_save()
    {
        var school = await OpenAsync(host);
        var enrolment = await school.EnrolAsync(await school.AddLearnerAsync());
        var made = new List<Guid>();
        foreach (var day in (string[])["2027-07-01", "2027-07-02"])
        {
            made.Add(await school.AddAsync(school.Teacher, SchoolTypes.AttendanceDay, new { Enrolment = enrolment, school.Section, Day = day, Mark = "present" }));
        }

        await using var session = host.OpenSession(school.Slug);

        await UniqueEntries.CheckAsync(session, [Mark(made[0], enrolment, "2027-07-02"), Mark(made[1], enrolment, "2027-07-01")], Ct);
        await FluentActions.Awaiting(() => UniqueEntries.CheckAsync(session, [Mark(made[0], enrolment, "2027-07-02")], Ct)).Should().ThrowAsync<ContentUniquenessException>();
    }

    private static Content Mark(Guid id, Guid enrolment, string day) =>
        new() { Id = id, ContentType = SchoolTypes.AttendanceDay, Data = new() { ["Enrolment"] = enrolment, ["Day"] = day } };

    [Fact]
    public async Task The_queries_of_a_growing_school_use_the_indexes()
    {
        var school = await OpenAsync(host);
        var enrolment = await school.EnrolAsync(await school.AddLearnerAsync());
        var mark = await school.AddAsync(school.Teacher, SchoolTypes.AttendanceDay, new { Enrolment = enrolment, school.Section, Day = "2027-07-01", Mark = "present" });
        await using var db = new NpgsqlConnection(host.ConnectionString);
        await db.OpenAsync(Ct);
        // Copies of one mark for learners who are nowhere, in a school of their own, so no other test meets them.
        var copies = await RowCopies.SqlAsync(
            db,
            """
            jsonb_build_object('id', i.id, 'tenant_id', 'plan-sample', 'data',
                t.data || jsonb_build_object('Id', i.id, 'Data', (t.data -> 'Data') || jsonb_build_object('Enrolment', md5((n % 200)::text)::uuid, 'Day', ('2027-06-14'::date + n / 200)::text)))
            """,
            "mt_doc_contents t, generate_series(1, 10000) n, lateral (select md5('copy' || n)::uuid as id) i where t.id = @mark");
        await using (var copy = new NpgsqlCommand($"{copies}; analyze mt_doc_contents", db))
        {
            copy.Parameters.AddWithValue("mark", mark);
            await copy.ExecuteNonQueryAsync(Ct);
        }

        var store = host.Services.GetRequiredService<IDocumentStore>();
        await using var session = store.LightweightSession("plan-sample");
        var sent = new List<NpgsqlCommand>();
        session.Logger = new Statements(sent);
        var entries = new SchoolEntries(session);
        var learner = Guid.Parse("c4ca4238a0b923820dcc509a6f75849b");
        (await entries.PointingAtAsync(SchoolTypes.AttendanceDay, "Enrolment", learner, 500, Ct)).Should().HaveCount(50);
        await entries.AttendanceOfMonthAsync(learner, new DateOnly(2027, 7, 1), Ct);
        await entries.MarkedDaysAsync([learner], new DateOnly(2027, 7, 1), new DateOnly(2027, 7, 31), Ct);
        await FluentActions.Awaiting(() => UniqueEntries.CheckAsync(
                session, [Mark(Guid.NewGuid(), learner, "2027-06-14")], Ct))
            .Should().ThrowAsync<ContentUniquenessException>();
        // As many as a grade that is charged saves at once.
        await UniqueEntries.CheckAsync(session, [.. Enumerable.Range(0, 100).Select(_ => Mark(Guid.NewGuid(), Guid.NewGuid(), "2027-06-14"))], Ct);

        sent.RemoveAll(c => !c.CommandText.Contains("mt_doc_contents"));
        sent.Should().HaveCount(5);
        foreach (var explain in sent)
        {
            explain.Connection = db;
            await using var reader = await explain.ExecuteReaderAsync(Ct);
            var plan = new List<string>();
            while (await reader.ReadAsync(Ct))
            {
                plan.Add(reader.GetString(0));
            }

            string.Join('\n', plan).Should().ContainAny(["phschool_contents_by_", "pkey_mt_doc_contents"], explain.CommandText);
        }
    }

    [Fact]
    public async Task A_school_whose_types_differ_only_in_the_rules_hands_them_over_when_the_program_starts()
    {
        var tenant = await OfAnEarlierVersionAsync();
        using var scope = host.Services.CreateScope();

        await scope.ServiceProvider.GetRequiredService<SchoolUpdater>().UpdateAllAsync(Ct);

        await using var after = host.OpenSession(tenant);
        (await after.Query<ContentTypeDefinition>().ToListAsync(Ct)).Should().HaveCount(TypeCount).And.ContainSingle(t => t.Name == SchoolTypes.AttendanceDay && t.Uniqueness == null);
    }

    private async Task<string> OfAnEarlierVersionAsync()
    {
        var tenant = await host.CreateTenantAsync(ct: Ct);
        await using (var session = host.OpenSession(tenant))
        {
            foreach (var type in SchoolTypeDefinitions.All())
            {
                type.Uniqueness ??= SchoolTypeDefinitions.CheckedHere.TryGetValue(type.Name, out var rules) ? [.. rules] : null;
                if (type.Name == SchoolTypes.Score)
                {
                    type.Uniqueness!.Add(new UniquenessRule { Name = "TheirOwn", Fields = ["Enrolment", "Points"] });
                }

                session.Store(type);
            }

            await session.SaveChangesAsync(Ct);
        }

        return tenant;
    }

    [Fact]
    public async Task A_school_of_an_earlier_version_hands_its_rules_over_at_setup_and_keeps_them()
    {
        var tenant = await OfAnEarlierVersionAsync();
        var admin = await host.CreateAdminClientAsync(tenant, Ct);

        var report = JsonDocument.Parse(await ShouldBeAsync(await admin.PostAsync("/api/schools/setup", null, Ct), HttpStatusCode.OK)).RootElement;
        var again = JsonDocument.Parse(await ShouldBeAsync(await admin.PostAsync("/api/schools/setup", null, Ct), HttpStatusCode.OK)).RootElement;

        report.GetProperty("rulesTakenOver").EnumerateArray().Select(r => r.GetString()).Should().HaveCount(18).And.Contain("attendance-day: one entry for each Enrolment, Day");
        report.GetProperty("leftAsIs").EnumerateArray().Select(r => r.GetString()).Should().Equal("score still allows only one entry for each Enrolment, Points, which this version does not ask for.");
        again.GetProperty("rulesTakenOver").GetArrayLength().Should().Be(0);
        await using var after = host.OpenSession(tenant);
        var stored = await after.Query<ContentTypeDefinition>().ToListAsync(Ct);
        stored.Should().HaveCount(TypeCount);
        stored.Single(t => t.Name == SchoolTypes.Score).Uniqueness.Should().ContainSingle().Which.Name.Should().Be("TheirOwn");
        stored.Single(t => t.Name == SchoolTypes.AttendanceDay).Uniqueness.Should().BeNull();
        stored.Single(t => t.Name == SchoolTypes.Section).Uniqueness.Should().ContainSingle();
    }

    private static Task<HttpResponseMessage> BatchAsync(TestSchool school, params object[] marks) => school.Teacher.PostAsJsonAsync(
        "/api/contents/batch",
        new { steps = marks.Select(m => new { op = "create", id = Guid.NewGuid(), contentType = SchoolTypes.AttendanceDay, data = Named(m) }) }, Ct);

    /// <summary>Keeps each statement a session sends, as a question for its plan.</summary>
    private sealed class Statements(List<NpgsqlCommand> sent) : IMartenSessionLogger
    {
        public void LogSuccess(NpgsqlCommand command) => sent.Add(Explained(command.CommandText, command.Parameters));

        public void LogFailure(NpgsqlCommand command, Exception ex)
        {
        }

        public void LogSuccess(NpgsqlBatch batch) => sent.AddRange(batch.BatchCommands.Cast<NpgsqlBatchCommand>().Select(c => Explained(c.CommandText, c.Parameters)));

        private static NpgsqlCommand Explained(string sql, NpgsqlParameterCollection parameters)
        {
            var explain = new NpgsqlCommand($"explain {sql}");
            foreach (NpgsqlParameter p in parameters)
            {
                explain.Parameters.Add(p.Clone());
            }

            return explain;
        }

        public void LogFailure(NpgsqlBatch batch, Exception ex)
        {
        }

        public void LogFailure(Exception ex, string message)
        {
        }

        public void RecordSavedChanges(IDocumentSession session, Marten.Services.IChangeSet commit)
        {
        }

        public void OnBeforeExecute(NpgsqlCommand command)
        {
        }

        public void OnBeforeExecute(NpgsqlBatch batch)
        {
        }
    }
}
