using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.RegularExpressions;
using BarakoCMS.Tests.Features.Workflows;
using FluentAssertions;
using Marten;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using barakoCMS.Core.Interfaces;
using barakoCMS.Infrastructure.Connectors;
using barakoCMS.Infrastructure.Services;
using barakoCMS.Models;
using static BarakoCMS.Tests.Features.Connectors.QueryKit;

namespace BarakoCMS.Tests.Features.Connectors;

/// <summary>
/// A saved query can keep the entries no entry of another type points at, for example the teachers
/// with no time entry on a day, in one statement and counting only what the reader may see.
/// </summary>
/// <remarks>
/// Every test seeds three teachers. Ana has a time entry on the 8th, Ben has one on the 7th, and Cai
/// has none, so the teachers without an entry on the 8th are Ben and Cai. A count is asserted before
/// any value, so a run that came back empty cannot pass by matching nothing.
/// </remarks>
[Collection("Integration2")]
public class QueryWithoutTests(IntegrationTestFixture factory)
{
    private const string Day = "2026-12-08";
    private const string OtherDay = "2026-12-07";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private IDocumentStore Store => factory.Services.GetRequiredService<IDocumentStore>();

    private sealed record World(string Teacher, string TimeEntry, Content Ana, Content Ben, Content Cai);

    private static FieldDefinition Ref(string name, string target, bool multiple = false) =>
        new() { Name = name, DisplayName = name, Type = "reference", ReferenceType = target, Multiple = multiple };

    private static readonly DateTime Start = new(2026, 12, 1, 9, 0, 0, DateTimeKind.Utc);

    private async Task<World> SeedAsync()
    {
        var teacher = TypeName();
        var timeEntry = TypeName();
        var ana = Entry(teacher, new() { ["Name"] = "Ana" }, Start);
        var ben = Entry(teacher, new() { ["Name"] = "Ben" }, Start.AddMinutes(1));
        var cai = Entry(teacher, new() { ["Name"] = "Cai" }, Start.AddMinutes(2));

        await QueryKit.SeedAsync(Store, null, Type(teacher, Field("Name")), [ana, ben, cai], Ct);
        await using (var session = Store.LightweightSession())
        {
            session.Store(Type(
                timeEntry, Ref("Teacher", teacher), Ref("Others", teacher, multiple: true),
                Field("Date", "date"), Field("Hours", "decimal"), Field("Region")));
            await session.SaveChangesAsync(Ct);
        }

        var world = new World(teacher, timeEntry, ana, ben, cai);
        await AddAsync(world, ana, Day);
        await AddAsync(world, ben, OtherDay);
        return world;
    }

    /// <summary>A time entry for a teacher on a day, stored in the default tenant unless one is given.</summary>
    private async Task<Content> AddAsync(
        World w, Content teacher, string day, string? tenant = null, ContentStatus status = ContentStatus.Published,
        SensitivityLevel level = SensitivityLevel.Public, string region = "north", Guid[]? others = null,
        DateTime? at = null, string? stored = null, Guid? branch = null)
    {
        // `stored` is the reference as written, for an id kept in a form other than the plain one.
        var data = new Dictionary<string, object>
        {
            ["Teacher"] = stored ?? teacher.Id.ToString(), ["Date"] = day, ["Hours"] = 8m, ["Region"] = region,
        };
        if (others is not null)
        {
            data["Others"] = others.Select(o => o.ToString()).ToList();
        }

        var entry = Entry(w.TimeEntry, data, at ?? Start, status);
        entry.Sensitivity = level;
        entry.BranchId = branch;
        await using var session = tenant is null ? Store.LightweightSession() : Store.LightweightSession(tenant);
        session.Store(entry);
        await session.SaveChangesAsync(Ct);
        return entry;
    }

    private static QueryDefinition Absent(World w, params QueryFilter[] filters) => new()
    {
        ContentType = w.Teacher, Fields = ["Name"], SortField = "Name", Limit = 50,
        Without = new QueryWithout { ContentType = w.TimeEntry, Field = "Teacher", Filters = [.. filters] },
    };

    private Task<Guid> ReaderAsync(World w) => ActorAsync(Store, Ct, (w.Teacher, null), (w.TimeEntry, null));

    private async Task<QueryResult> RunAsync(QueryDefinition definition, Guid actor)
    {
        using var scope = factory.Services.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<QueryRunner>().RunAsync(definition, AsActor(actor), Ct);
    }

    private async Task<string?> ValidateAsync(QueryDefinition definition, Guid actor)
    {
        using var scope = factory.Services.CreateScope();
        return await ((IContextQueryRunner)scope.ServiceProvider.GetRequiredService<QueryRunner>())
            .ValidateAsync(definition, AsActor(actor), Ct);
    }

    private static string[] Names(QueryResult result) => [.. result.Rows.Select(r => r["Name"].ToString()!)];

    // ---- the answer ------------------------------------------------------------------------

    [Fact]
    public async Task Teachers_with_no_time_entry_on_the_day_come_back_and_those_with_one_do_not()
    {
        var w = await SeedAsync();

        var result = await RunAsync(Absent(w, Where("Date", "eq", Day)), await ReaderAsync(w));

        result.Ok.Should().BeTrue(result.Refusal);
        result.Count.Should().Be(2, "Ana has an entry on the day, Ben and Cai do not");
        Names(result).Should().Equal("Ben", "Cai");
        result.Ids.Should().Equal(w.Ben.Id, w.Cai.Id);
    }

    [Fact]
    public async Task With_no_filter_only_the_teachers_with_no_time_entry_at_all_come_back()
    {
        var w = await SeedAsync();

        var result = await RunAsync(Absent(w), await ReaderAsync(w));

        result.Ok.Should().BeTrue(result.Refusal);
        result.Count.Should().Be(1);
        Names(result).Should().Equal("Cai");
    }

    [Fact]
    public async Task The_queried_types_own_filters_and_the_limit_apply_with_the_clause()
    {
        var w = await SeedAsync();
        var definition = Absent(w, Where("Date", "eq", Day));
        definition.Filters = [Where("Name", "ne", "Ben")];

        var result = await RunAsync(definition, await ReaderAsync(w));

        result.Count.Should().Be(1);
        Names(result).Should().Equal("Cai");

        definition.Filters = [];
        definition.Limit = 1;
        var capped = await RunAsync(definition, await ReaderAsync(w));
        capped.Count.Should().Be(1, "the limit counts the rows that are kept");
        Names(capped).Should().Equal("Ben");
    }

    [Fact]
    public async Task A_filter_on_a_value_a_step_gives_is_bound_as_a_value()
    {
        var w = await SeedAsync();
        var definition = Absent(w, WhereParam("Date", "eq", "data.Day"));
        var actor = await ReaderAsync(w);

        using var scope = factory.Services.CreateScope();
        var result = await scope.ServiceProvider.GetRequiredService<QueryRunner>()
            .RunAsync(definition, AsActor(actor, null, ("data.Day", Day)), Ct);
        result.Count.Should().Be(2);

        // The value is data, never query text: it matches nothing, so nobody has an entry on it.
        var hostile = await scope.ServiceProvider.GetRequiredService<QueryRunner>()
            .RunAsync(definition, AsActor(actor, null, ("data.Day", "x') OR true --")), Ct);
        hostile.Ok.Should().BeTrue(hostile.Refusal);
        hostile.Count.Should().Be(3, "no entry has that date, so no teacher is left out");

        var missing = await scope.ServiceProvider.GetRequiredService<QueryRunner>().RunAsync(definition, AsActor(actor), Ct);
        missing.Ok.Should().BeFalse("a parameter with no value refuses and does not match everything");
    }

    [Fact]
    public async Task A_reference_field_that_holds_a_list_matches_each_teacher_in_it()
    {
        var w = await SeedAsync();
        await AddAsync(w, w.Cai, OtherDay, others: [w.Ana.Id, w.Ben.Id]);
        var definition = Absent(w);
        definition.Without!.Field = "Others";

        var result = await RunAsync(definition, await ReaderAsync(w));

        result.Count.Should().Be(1, "the list names Ana and Ben");
        Names(result).Should().Equal("Cai");
    }

    // ---- what counts -----------------------------------------------------------------------

    [Fact]
    public async Task A_time_entry_in_another_tenant_does_not_count()
    {
        var w = await SeedAsync();
        await AddAsync(w, w.Cai, Day, tenant: QueryKit.Tenant());

        var result = await RunAsync(Absent(w, Where("Date", "eq", Day)), await ReaderAsync(w));

        result.Count.Should().Be(2, "Cai's only entry on the day belongs to another tenant");
        Names(result).Should().Equal("Ben", "Cai");
    }

    [Fact]
    public async Task An_archived_time_entry_counts_unless_a_status_filter_leaves_it_out()
    {
        var w = await SeedAsync();
        await AddAsync(w, w.Cai, Day, status: ContentStatus.Archived);
        var actor = await ReaderAsync(w);

        var counted = await RunAsync(Absent(w, Where("Date", "eq", Day)), actor);
        counted.Count.Should().Be(1, "an archived entry is an entry, as it is everywhere else in a query");
        Names(counted).Should().Equal("Ben");

        var live = await RunAsync(Absent(w, Where("Date", "eq", Day), Where("status", "ne", "Archived")), actor);
        live.Count.Should().Be(2);
        Names(live).Should().Equal("Ben", "Cai");

        var archived = await RunAsync(Absent(w, Where("status", "eq", "Archived")), actor);
        archived.Count.Should().Be(2, "only Cai has an archived entry, so Ana and Ben are the ones without");
        Names(archived).Should().Equal("Ana", "Ben");
    }

    [Fact]
    public async Task An_erased_time_entry_does_not_count()
    {
        var w = await SeedAsync();
        var entry = await AddAsync(w, w.Cai, Day);
        var actor = await ReaderAsync(w);
        (await RunAsync(Absent(w, Where("Date", "eq", Day)), actor)).Count.Should().Be(1, "the control: Cai's entry counts while it is there");

        await using (var session = Store.LightweightSession())
        {
            session.Delete<Content>(entry.Id);
            await session.SaveChangesAsync(Ct);
        }

        var result = await RunAsync(Absent(w, Where("Date", "eq", Day)), actor);

        result.Count.Should().Be(2);
        Names(result).Should().Equal("Ben", "Cai");
    }

    [Fact]
    public async Task A_filter_on_when_the_entry_was_made_reads_it_in_UTC_down_to_the_edge_of_the_day()
    {
        var w = await SeedAsync();
        // The window is the 2nd. Ana made one 30 seconds into it, Ben one 30 seconds before it, and
        // Cai one 30 seconds after it, so a reader that shifted the bounds by a zone moves one of them.
        await AddAsync(w, w.Ana, Day, at: new DateTime(2026, 12, 2, 0, 0, 30, DateTimeKind.Utc));
        await AddAsync(w, w.Ben, Day, at: new DateTime(2026, 12, 1, 23, 59, 30, DateTimeKind.Utc));
        await AddAsync(w, w.Cai, Day, at: new DateTime(2026, 12, 3, 0, 0, 30, DateTimeKind.Utc));
        var actor = await ReaderAsync(w);

        var result = await RunAsync(
            Absent(w, Where("createdAt", "gte", "2026-12-02"), Where("createdAt", "lt", "2026-12-03")), actor);

        result.Ok.Should().BeTrue(result.Refusal);
        result.Count.Should().Be(2, "only Ana made an entry inside the 2nd");
        Names(result).Should().Equal("Ben", "Cai");
    }

    [Theory]
    [InlineData("N")]
    [InlineData("B")]
    [InlineData("P")]
    [InlineData("U")]
    public async Task A_reference_stored_in_any_form_a_guid_is_written_in_still_matches(string form)
    {
        var w = await SeedAsync();
        var actor = await ReaderAsync(w);
        var plain = await RunAsync(Absent(w, Where("Date", "eq", Day)), actor);
        plain.Count.Should().Be(2, "the control: Ben and Cai have no entry on the day");

        // "U" stands for the usual hyphenated form in capitals, which Guid.ToString has no letter for.
        var written = form == "U" ? w.Cai.Id.ToString("D").ToUpperInvariant() : w.Cai.Id.ToString(form);
        await AddAsync(w, w.Cai, Day, stored: written);

        var result = await RunAsync(Absent(w, Where("Date", "eq", Day)), actor);

        result.Count.Should().Be(1, $"Cai's entry names Cai as {written}");
        Names(result).Should().Equal("Ben");
    }

    // ---- who may see what ------------------------------------------------------------------

    [Fact]
    public async Task A_time_entry_the_reader_may_not_see_at_all_does_not_count_so_it_cannot_be_inferred()
    {
        var w = await SeedAsync();
        var hidden = await AddAsync(w, w.Cai, Day, level: SensitivityLevel.Hidden);
        var actor = await ReaderAsync(w);

        var result = await RunAsync(Absent(w, Where("Date", "eq", Day)), actor);

        result.Count.Should().Be(2, "Cai's only entry on the day is Hidden from this reader, so it is the same as none");
        Names(result).Should().Equal("Ben", "Cai");

        await using (var session = Store.LightweightSession())
        {
            session.Delete<Content>(hidden.Id);
            await session.SaveChangesAsync(Ct);
        }

        await AddAsync(w, w.Cai, Day);
        (await RunAsync(Absent(w, Where("Date", "eq", Day)), actor)).Count.Should().Be(1, "the control: a visible entry does count");
    }

    [Fact]
    public async Task A_time_entry_the_readers_read_rule_hides_does_not_count()
    {
        var w = await SeedAsync();
        await AddAsync(w, w.Cai, Day, region: "south");
        var north = await NorthOnlyAsync(w);
        var everything = await ReaderAsync(w);

        var narrowed = await RunAsync(Absent(w, Where("Date", "eq", Day)), north);
        narrowed.Ok.Should().BeTrue(narrowed.Refusal);
        narrowed.Count.Should().Be(2, "the entry is in the south, which this reader's rule does not show");
        Names(narrowed).Should().Equal("Ben", "Cai");

        var wide = await RunAsync(Absent(w, Where("Date", "eq", Day)), everything);
        wide.Count.Should().Be(1, "the control: a reader with no condition sees it, so Cai has an entry");
        Names(wide).Should().Equal("Ben");
    }

    private async Task<Guid> NorthOnlyAsync(World w)
    {
        var role = new Role
        {
            Id = Guid.NewGuid(),
            Name = "qn" + Guid.NewGuid().ToString("n")[..10],
            Permissions =
            [
                new ContentTypePermission { ContentTypeSlug = w.Teacher, Read = new PermissionRule { Enabled = true } },
                new ContentTypePermission
                {
                    ContentTypeSlug = w.TimeEntry,
                    Read = new PermissionRule
                    {
                        Enabled = true,
                        Conditions = new Dictionary<string, object> { ["Region"] = new Dictionary<string, object> { ["_eq"] = "north" } },
                    },
                },
            ],
        };
        var user = new User { Id = Guid.NewGuid(), Username = role.Name, Email = role.Name + "@example.com", RoleIds = [role.Id] };

        await using var session = Store.LightweightSession();
        session.Store(role);
        session.Store(user);
        await session.SaveChangesAsync(Ct);
        return user.Id;
    }

    [Fact]
    public async Task A_time_entry_in_a_branch_the_reader_does_not_hold_does_not_count()
    {
        var w = await SeedAsync();
        var actor = await ReaderAsync(w);
        var before = await RunAsync(Absent(w, Where("Date", "eq", Day)), actor);
        before.Count.Should().Be(2, "the control: Ana's entry counts while the type has no branches");

        // Time entries become branch scoped. The reader holds no branch, so none of them can be reached.
        await using (var session = Store.LightweightSession())
        {
            var type = await session.Query<ContentTypeDefinition>().FirstAsync(d => d.Name == w.TimeEntry, Ct);
            type.BranchScoped = true;
            session.Store(type);
            await session.SaveChangesAsync(Ct);
        }

        await AddAsync(w, w.Cai, Day, branch: Guid.NewGuid());

        var result = await RunAsync(Absent(w, Where("Date", "eq", Day)), actor);

        result.Count.Should().Be(3, "every time entry is in a branch the reader does not hold, so all three teachers are without");
        Names(result).Should().Equal("Ana", "Ben", "Cai");
    }

    [Fact]
    public async Task A_page_of_unreadable_teachers_is_skipped_and_the_clause_still_applies_to_the_next_page()
    {
        var w = await SeedAsync();
        // Ana, Ben and Cai carry no region, so a reader whose rule shows only the north cannot read them.
        var dee = Entry(w.Teacher, new() { ["Name"] = "Dee", ["Region"] = "north" }, Start.AddMinutes(3));
        var eli = Entry(w.Teacher, new() { ["Name"] = "Eli", ["Region"] = "north" }, Start.AddMinutes(4));
        var fay = Entry(w.Teacher, new() { ["Name"] = "Fay", ["Region"] = "north" }, Start.AddMinutes(5));
        await using (var session = Store.LightweightSession())
        {
            session.Store(dee, eli, fay);
            await session.SaveChangesAsync(Ct);
        }

        await AddAsync(w, eli, Day);
        var north = await NorthTeachersAsync(w);
        var definition = Absent(w, Where("Date", "eq", Day));
        definition.Limit = 2;

        var result = await RunAsync(definition, north);

        result.Ok.Should().BeTrue(result.Refusal);
        result.Count.Should().Be(2, "Ben and Cai fill the first page and the reader may read neither");
        Names(result).Should().Equal("Dee", "Fay");
    }

    private async Task<Guid> NorthTeachersAsync(World w)
    {
        var role = new Role
        {
            Id = Guid.NewGuid(),
            Name = "qt" + Guid.NewGuid().ToString("n")[..10],
            Permissions =
            [
                new ContentTypePermission
                {
                    ContentTypeSlug = w.Teacher,
                    Read = new PermissionRule
                    {
                        Enabled = true,
                        Conditions = new Dictionary<string, object> { ["Region"] = new Dictionary<string, object> { ["_eq"] = "north" } },
                    },
                },
                new ContentTypePermission { ContentTypeSlug = w.TimeEntry, Read = new PermissionRule { Enabled = true } },
            ],
        };
        var user = new User { Id = Guid.NewGuid(), Username = role.Name, Email = role.Name + "@example.com", RoleIds = [role.Id] };

        await using var session = Store.LightweightSession();
        session.Store(role);
        session.Store(user);
        await session.SaveChangesAsync(Ct);
        return user.Id;
    }

    [Fact]
    public async Task A_run_with_no_user_reads_both_types_as_anonymous()
    {
        var w = await SeedAsync();
        await AddAsync(w, w.Cai, Day, level: SensitivityLevel.Hidden);

        // Nobody behind the run, as a scheduled step has: Public fields and documents only.
        var result = await RunAsync(Absent(w, Where("Date", "eq", Day)), Guid.Empty);

        result.Ok.Should().BeTrue(result.Refusal);
        result.Count.Should().Be(2, "Cai's only entry on the day is Hidden, which an anonymous run does not see");
        Names(result).Should().Equal("Ben", "Cai");
    }

    // ---- save refuses ----------------------------------------------------------------------

    [Fact]
    public async Task Save_refuses_a_type_that_does_not_exist_and_names_it()
    {
        var w = await SeedAsync();
        var definition = Absent(w);
        definition.Without!.ContentType = "NoSuchType";

        (await ValidateAsync(definition, await ReaderAsync(w))).Should().Contain("NoSuchType");
    }

    [Fact]
    public async Task Save_refuses_a_field_that_is_not_a_reference_or_not_to_this_type()
    {
        var w = await SeedAsync();
        var actor = await ReaderAsync(w);

        var number = Absent(w);
        number.Without!.Field = "Hours";
        (await ValidateAsync(number, actor)).Should().Contain("Hours").And.Contain("not a reference");

        var elsewhere = TypeName();
        await using (var session = Store.LightweightSession())
        {
            session.Store(Type(elsewhere, Field("Name")));
            session.Store(Type(w.TimeEntry + "x", Ref("Other", elsewhere)));
            await session.SaveChangesAsync(Ct);
        }

        var wrongTarget = Absent(w);
        wrongTarget.Without!.ContentType = w.TimeEntry + "x";
        wrongTarget.Without.Field = "Other";
        var reader = await ActorAsync(Store, Ct, (w.Teacher, null), (w.TimeEntry + "x", null));
        (await ValidateAsync(wrongTarget, reader)).Should().Contain("Other").And.Contain("not a reference to");

        var missing = Absent(w);
        missing.Without!.Field = "NoSuchField";
        (await ValidateAsync(missing, actor)).Should().Contain("NoSuchField");

        (await ValidateAsync(Absent(w), actor)).Should().BeNull("the control: the same clause on the reference field is accepted");
    }

    [Fact]
    public async Task Save_refuses_a_type_or_a_field_the_caller_may_not_read()
    {
        var w = await SeedAsync();

        var noType = await ActorAsync(Store, Ct, (w.Teacher, null));
        (await ValidateAsync(Absent(w), noType)).Should().Contain(w.TimeEntry);

        var noField = await ActorAsync(Store, Ct, (w.Teacher, null), (w.TimeEntry, ["Date"]));
        (await ValidateAsync(Absent(w), noField)).Should().Contain("Teacher");

        var noFilterField = await ActorAsync(Store, Ct, (w.Teacher, null), (w.TimeEntry, ["Teacher"]));
        (await ValidateAsync(Absent(w, Where("Date", "eq", Day)), noFilterField)).Should().Contain("Date");
        (await ValidateAsync(Absent(w), noFilterField)).Should().BeNull("the control: it may read the reference field");
    }

    [Fact]
    public async Task Save_refuses_a_filter_that_is_not_one_the_query_has()
    {
        var w = await SeedAsync();
        var actor = await ReaderAsync(w);

        (await ValidateAsync(Absent(w, Where("Date", "like", Day)), actor)).Should().Contain("like");
        (await ValidateAsync(Absent(w, Where("NoSuchField", "eq", "x")), actor)).Should().Contain("NoSuchField");
        (await ValidateAsync(Absent(w, Where("Date", "eq", Day)), actor)).Should().BeNull();

        var tooMany = Absent(w);
        tooMany.Without!.Filters = [.. Enumerable.Range(0, 11).Select(_ => Where("Date", "eq", Day))];
        (await ValidateAsync(tooMany, actor)).Should().Contain("at most 10");
    }

    [Fact]
    public async Task A_request_or_connector_that_reads_as_nobody_refuses_the_clause()
    {
        var w = await SeedAsync();
        using var scope = factory.Services.CreateScope();
        var runner = scope.ServiceProvider.GetRequiredService<QueryRunner>();

        var plain = await runner.RunAsync(Absent(w), Ct);

        plain.Ok.Should().BeFalse();
        plain.Refusal.Should().Contain("without");
        (await ((IContextQueryRunner)runner).RunAsync(Absent(w), new QueryRunContext(null), Ct)).Ok.Should().BeFalse();
    }

    // ---- one statement ---------------------------------------------------------------------

    [Fact]
    public async Task The_run_is_one_statement_over_the_entries_and_the_database_plans_an_anti_join()
    {
        var w = await SeedAsync();
        var actor = await ReaderAsync(w);
        var capture = new CapturingMartenLogger();

        using var scope = factory.Services.CreateScope();
        await using var session = Store.QuerySession();
        session.Logger = capture;
        var runner = new QueryRunner(
            session, scope.ServiceProvider.GetRequiredService<IPermissionResolver>(),
            scope.ServiceProvider.GetRequiredService<ISensitivityService>(),
            scope.ServiceProvider.GetRequiredService<IBranchScopeGuard>());

        var result = await runner.RunAsync(Absent(w, Where("Date", "eq", Day)), AsActor(actor), Ct);

        result.Ok.Should().BeTrue(result.Refusal);
        result.Count.Should().Be(2);
        var reads = capture.RawCommands.Where(c => Regex.IsMatch(c.Sql, @"\bmt_doc_contents\b", RegexOptions.IgnoreCase)).ToList();
        reads.Should().HaveCount(1, "the time entries are not read into memory, so nothing but the teachers is selected");

        var (sql, parameters) = reads[0];
        sql.Should().Contain("NOT EXISTS");
        Regex.Matches(sql, @"\bmt_doc_contents\b", RegexOptions.IgnoreCase).Count.Should().Be(2, "the teachers and the time entries, in one statement");

        await using var connection = new NpgsqlConnection(factory.ConnectionString);
        await connection.OpenAsync(Ct);
        await using var command = new NpgsqlCommand("EXPLAIN " + sql.TrimEnd().TrimEnd(';'), connection);
        foreach (var p in parameters)
        {
            command.Parameters.Add(p);
        }

        var plan = new List<string>();
        await using (var reader = await command.ExecuteReaderAsync(Ct))
        {
            while (await reader.ReadAsync(Ct))
            {
                plan.Add(reader.GetString(0));
            }
        }

        plan.Should().NotBeEmpty();
        string.Join("\n", plan).Should().Contain("Anti Join");
    }

    // ---- the same answer everywhere --------------------------------------------------------

    [Fact]
    public async Task A_preview_and_a_workflow_step_return_the_same_entries_and_the_text_form_keeps_the_clause()
    {
        var flow = new QueryFlow(factory);
        var visit = TypeName();
        var ana = flow.Student("S-1", "ana@example.com", "Ana", Start);
        var ben = flow.Student("S-2", "ben@example.com", "Ben", Start.AddMinutes(1));
        var cai = flow.Student("S-3", "cai@example.com", "Cai", Start.AddMinutes(2));
        await flow.SeedTypesAsync(null, ana, ben, cai);
        await QueryKit.SeedAsync(
            Store, null, Type(visit, Ref("Student", flow.Students), Field("Date", "date")),
            [Entry(visit, new() { ["Student"] = ana.Id.ToString(), ["Date"] = Day }, Start)], Ct);

        var admin = await new WorkflowStopHarness(factory).AdminAsync();
        var text = $"from {flow.Students} without {visit}.Student where Date = {Day} select Name limit 5";
        var saved = await admin.PostAsJsonAsync("/api/queries", new { name = "Absent", slug = flow.QuerySlug, text }, Ct);
        var body = await saved.Content.ReadAsStringAsync(Ct);
        saved.StatusCode.Should().Be(HttpStatusCode.OK, body);
        Guid savedId;
        using (var doc = JsonDocument.Parse(body))
        {
            savedId = doc.RootElement.GetProperty("id").GetGuid();
            doc.RootElement.GetProperty("without").GetProperty("contentType").GetString().Should().Be(visit);
            doc.RootElement.GetProperty("without").GetProperty("field").GetString().Should().Be("Student");
            doc.RootElement.GetProperty("without").GetProperty("filters").GetArrayLength().Should().Be(1);
            doc.RootElement.GetProperty("text").GetString().Should().Be(text, "the text form prints the clause back");
        }

        await using (var audit = Store.QuerySession())
        {
            var recorded = await audit.Query<AuditEvent>()
                .Where(e => e.Action == "query.created" && e.TargetId == savedId.ToString()).ToListAsync(Ct);
            recorded.Should().ContainSingle();
            recorded[0].Metadata!["without"].ToString().Should().Be($"{visit}.Student", "the audit names the other type and field");
            recorded[0].Metadata!.Values.Select(v => v.ToString()).Should().NotContain(v => v!.Contains(Day), "and never a filter value");
        }

        var preview = await (await admin.PostAsync($"/api/queries/{flow.QuerySlug}/preview", null, Ct)).Content.ReadFromJsonAsync<JsonElement>(Ct);
        preview.GetProperty("ok").GetBoolean().Should().BeTrue(preview.ToString());
        preview.GetProperty("count").GetInt32().Should().Be(2);
        var previewed = preview.GetProperty("rows").EnumerateArray().Select(r => r.GetProperty("Name").GetString()).ToArray();
        previewed.Should().Equal("Cai", "Ben");

        var actor = await ActorAsync(Store, Ct, (flow.Students, null), (visit, null));
        var enrollment = await flow.EnrollAsync("S-1", actor);
        var run = await flow.RunAsync(enrollment, flow.QueryStep("Name"), QueryFlow.Then("{{actions.0.Name}}"));

        run.Actions[0].Status.Should().Be(AttemptStatus.Succeeded, run.Actions[0].Error);
        run.Actions[0].Error.Should().Contain("returned 2 entries", "the step counted the same rows the preview showed");
        QueryFlow.SentTo(run, 1).Should().Be(previewed[0], "the step keeps the first row, which is the preview's first");
    }

    [Fact]
    public async Task Save_answers_400_for_an_unknown_type_and_for_a_clause_on_an_aggregate()
    {
        var w = await SeedAsync();
        var admin = await new WorkflowStopHarness(factory).AdminAsync();

        var unknown = await admin.PostAsJsonAsync("/api/queries", new
        {
            name = "Absent", slug = "qw-" + Guid.NewGuid().ToString("n")[..10], contentType = w.Teacher, fields = new[] { "Name" },
            without = new { contentType = "NoSuchType", field = "Teacher", filters = Array.Empty<object>() },
        }, Ct);
        unknown.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await unknown.Content.ReadAsStringAsync(Ct)).Should().Contain("NoSuchType");

        var aggregate = await admin.PostAsJsonAsync("/api/queries", new
        {
            name = "Absent", slug = "qw-" + Guid.NewGuid().ToString("n")[..10], contentType = w.Teacher,
            measures = new[] { new { fn = "count", @as = "n" } },
            without = new { contentType = w.TimeEntry, field = "Teacher", filters = Array.Empty<object>() },
        }, Ct);
        aggregate.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await aggregate.Content.ReadAsStringAsync(Ct)).Should().Contain("without");

        var fine = await admin.PostAsJsonAsync("/api/queries", new
        {
            name = "Absent", slug = "qw-" + Guid.NewGuid().ToString("n")[..10], contentType = w.Teacher, fields = new[] { "Name" },
            without = new { contentType = w.TimeEntry, field = "Teacher", filters = Array.Empty<object>() },
        }, Ct);
        fine.StatusCode.Should().Be(HttpStatusCode.OK, await fine.Content.ReadAsStringAsync(Ct));
    }
}
