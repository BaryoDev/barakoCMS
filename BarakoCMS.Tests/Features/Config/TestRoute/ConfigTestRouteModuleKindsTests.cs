using System.Net;
using System.Text.Json;
using barakoCMS.Features.Config.Test;
using barakoCMS.Features.Config.TestCases;
using barakoCMS.Infrastructure.Multitenancy;
using barakoCMS.Models;
using FluentAssertions;
using Marten;
using Microsoft.Extensions.DependencyInjection;
using static BarakoCMS.Tests.Features.Config.TestRoute.ConfigTestHost;
using static BarakoCMS.Tests.Features.Config.TestRoute.ConfigKindsModule;

namespace BarakoCMS.Tests.Features.Config.TestRoute;

/// <summary>
/// A module adds a kind of expected outcome and a kind of <c>when</c> event, and a case that uses them runs through
/// <c>POST /api/config/test</c> in the scratch tenant: it passes, it fails with the module's own difference, a kind that
/// throws or stalls fails the case with a sentence core wrote, and a key nobody added is refused as any unknown field is.
/// </summary>
/// <remarks>
/// The host is derived from the fixture's, with counting doubles behind every sender, and takes the kinds of
/// <see cref="ConfigKindsModule"/> through the same registry a module goes through at startup. The class makes scratch
/// tenants and holds the deployment's one run, so it is on the serial list.
/// </remarks>
[Collection("IntegrationSerial")]
public class ConfigTestRouteModuleKindsTests
{
    private readonly IntegrationTestFixture _fixture;

    public ConfigTestRouteModuleKindsTests(IntegrationTestFixture fixture) => _fixture = fixture;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private ConfigTestHost NewHost(KindProbe probe, params (string Key, string Value)[] settings) =>
        new(_fixture, settings.ToDictionary(s => s.Key, s => (string?)s.Value), new ConfigKindsModule(probe).AddTo);

    private static object Ping(string label = "x", bool open = false, string? note = null)
    {
        var fields = new Dictionary<string, object> { ["event"] = ConfigKindsModule.Ping, ["label"] = label };
        if (open)
        {
            fields["open"] = true;
        }

        if (note is not null)
        {
            fields["note"] = note;
        }

        return fields;
    }

    private static Dictionary<string, object> Case(object when, object expect) => new() { ["when"] = when, ["expect"] = expect };

    private static Dictionary<string, object> Expect(params (string Key, object Value)[] kinds) => kinds.ToDictionary(k => k.Key, k => k.Value);

    private static Dictionary<string, object> OnOpen() => new()
    {
        ["on-open"] = Workflow(Mail("ops@example.test", "Opened")),
    };

    private static JsonElement Failure(JsonElement result, string path) =>
        result.GetProperty("failures").EnumerateArray().Single(f => f.GetProperty("expect").GetString() == path);

    private static IEnumerable<string?> Texts(JsonElement list) => list.EnumerateArray().Select(e => e.GetString());

    [Fact]
    public async Task A_case_that_uses_both_kinds_passes_and_all_it_did_happened_in_the_scratch_tenant()
    {
        var probe = new KindProbe();
        await using var host = NewHost(probe);
        var (tenant, client) = await host.TenantAsync();
        var document = Document(OnOpen(), ("opens", Case(Ping("x", open: true), new Dictionary<string, object>
        {
            [Pinged] = new { label = "x", times = 1 },
            [Ran] = new { workflow = "on-open" },
            ["emails"] = new[] { new { to = "ops@example.test", subject = "Opened" } },
        })));

        var (response, body) = await PostAsync(client, document);

        response.StatusCode.Should().Be(HttpStatusCode.OK, body.ToString());
        var result = CaseOf(body, "opens");
        result.GetProperty("passed").GetBoolean().Should().BeTrue(body.ToString());
        body.GetProperty("notRun").GetInt32().Should().Be(0);
        (probe.Raised, probe.Judged).Should().Be((1, 1));
        probe.Recorded.Should().Be((false, true), "an item of a kind core owns is not recorded, one of the module's own is");
        var emails = result.GetProperty("captured").GetProperty("emails");
        emails.GetArrayLength().Should().Be(1, "the email the module tried to forge is not among them, only the one the workflow sent");
        emails[0].GetProperty("subject").GetString().Should().Be("Opened");
        result.GetProperty("captured").GetProperty("requests").EnumerateArray()
            .Should().Contain(r => r.GetProperty("kind").GetString() == ConfigKindsModule.Ping, "an item a module recorded is in the answer where core puts the rest");
        host.Real.Total.Should().Be(0, "nothing the kind or the workflow sent left the capture");
        (await host.Callers.InTenantAsync(tenant, s => s.Query<Content>().CountAsync(Ct))).Should().Be(0, "the entry the event saved is not in the real tenant");
        await host.AssertRemovedAsync(host.Slugs.Should().ContainSingle().Subject);
    }

    [Fact]
    public async Task A_difference_the_module_reports_is_the_failure_the_case_gets_with_the_modules_words()
    {
        await using var host = NewHost(new KindProbe());
        var (_, client) = await host.TenantAsync();
        var document = Document(null, ("twice", Case(Ping("x"), Expect((Pinged, new { label = "x", times = 2 })))));

        var (response, body) = await PostAsync(client, document);

        response.StatusCode.Should().Be(HttpStatusCode.OK, body.ToString());
        body.GetProperty("failed").GetInt32().Should().Be(1);
        var result = CaseOf(body, "twice");
        result.GetProperty("passed").GetBoolean().Should().BeFalse();
        var failure = Failure(result, $"{Pinged}.times");
        failure.GetProperty("expected").GetString().Should().Be("'x' pinged 2 time(s)");
        failure.GetProperty("actual").GetString().Should().Be("pinged 1 time(s)");
    }

    [Fact]
    public async Task A_kind_that_throws_fails_its_case_with_a_fixed_sentence_and_its_text_is_in_no_answer_audit_entry_or_log()
    {
        var probe = new KindProbe();
        await using var host = NewHost(probe);
        var (tenant, client) = await host.TenantAsync();
        var document = Document(null,
            ("boom-event", Case(new { @event = Boom }, Expect(("none", new[] { "emails" })))),
            ("explodes", Case(Ping("x"), Expect((Explodes, new { })))),
            ("fine", Case(Ping("x"), Expect((Pinged, new { label = "x" })))));

        var (response, body) = await PostAsync(client, document);

        response.StatusCode.Should().Be(HttpStatusCode.OK, body.ToString());
        Failure(CaseOf(body, "boom-event"), "when").GetProperty("actual").GetString().Should().Be(ConfigTestModuleKinds.Threw);
        Failure(CaseOf(body, "explodes"), Explodes).GetProperty("actual").GetString().Should().Be(ConfigTestModuleKinds.Threw);
        CaseOf(body, "fine").GetProperty("passed").GetBoolean().Should().BeTrue("a kind that failed does not stop the cases after it");
        body.GetProperty("failed").GetInt32().Should().Be(2);
        body.ToString().Should().NotContain(Secret);
        await using var session = _fixture.Services.GetRequiredService<IDocumentStore>().QuerySession();
        var audit = await session.Query<AuditEvent>().Where(a => a.TenantSlug == tenant && a.Action == "config.tested").ToListAsync(Ct);
        audit.Should().ContainSingle();
        JsonSerializer.Serialize(audit).Should().NotContain(Secret);
        host.Logs.Lines.Should().Contain(l => l.Message.Contains("threw InvalidOperationException", StringComparison.Ordinal), "the type is logged and the text is not");
        host.Logs.Lines.Should().NotContain(l => l.Message.Contains(Secret, StringComparison.Ordinal));
        await host.AssertRemovedAsync(host.Slugs.Should().ContainSingle().Subject);
    }

    [Fact]
    public async Task An_event_that_does_not_end_within_the_time_of_a_case_fails_the_case()
    {
        await using var host = NewHost(new KindProbe(), (ConfigTestRouteOptions.CaseTimeoutSecondsKey, "1"));
        var (_, client) = await host.TenantAsync();
        var document = Document(null, ("stalls", Case(new { @event = Stall }, Expect(("none", new[] { "emails" })))));

        var (response, body) = await PostAsync(client, document);

        response.StatusCode.Should().Be(HttpStatusCode.OK, body.ToString());
        Failure(CaseOf(body, "stalls"), "when").GetProperty("actual").GetString().Should().Be(ConfigTestModuleKinds.TimedOut);
        await host.AssertRemovedAsync(host.Slugs.Should().ContainSingle().Subject);
    }

    [Fact]
    public async Task A_sentence_an_event_returns_is_cut_and_masked_before_it_is_the_failure()
    {
        await using var host = NewHost(new KindProbe());
        var (_, client) = await host.TenantAsync();
        var document = Document(null, ("refused", Case(new { @event = Refuses }, Expect(("none", new[] { "emails" })))));

        var (_, body) = await PostAsync(client, document);

        var actual = Failure(CaseOf(body, "refused"), "when").GetProperty("actual").GetString()!;
        actual.Should().StartWith("refused with ").And.NotContain("hunter2");
        actual.Length.Should().BeLessThan(400);
    }

    [Fact]
    public async Task The_differences_of_a_kind_that_returns_thirty_come_back_as_ten_cut_and_masked()
    {
        await using var host = NewHost(new KindProbe());
        var (_, client) = await host.TenantAsync();
        var document = Document(null, ("many", Case(Ping("x"), Expect((Many, new { })))));

        var (_, body) = await PostAsync(client, document);

        var failures = CaseOf(body, "many").GetProperty("failures").EnumerateArray().ToList();
        failures.Should().HaveCount(ConfigTestModuleKinds.MaxDifferences);
        failures.Should().OnlyContain(f => f.GetProperty("expected").GetString()!.Length < 400);
        failures.Should().NotContain(f => f.GetProperty("actual").GetString()!.Contains("hunter2", StringComparison.Ordinal));
    }

    [Fact]
    public async Task What_a_kind_reads_of_the_run_is_cleaned_before_it_gets_there()
    {
        var probe = new KindProbe();
        await using var host = NewHost(probe);
        var (_, client) = await host.TenantAsync();
        var document = Document(null, ("seen", Case(Ping("x", note: "password=hunter2"), Expect((Seen, new { })))));

        var (_, body) = await PostAsync(client, document);

        CaseOf(body, "seen").GetProperty("passed").GetBoolean().Should().BeTrue(body.ToString());
        probe.SeenNote.Should().Contain("[redacted]").And.NotContain("hunter2");
    }

    [Fact]
    public async Task An_event_can_save_and_queue_only_within_the_bounds_of_a_case()
    {
        var probe = new KindProbe();
        await using var host = NewHost(probe);
        var (_, client) = await host.TenantAsync();
        var document = Document(null, ("greedy", Case(new { @event = Greedy }, Expect(("none", new[] { "emails" })))));

        var (response, body) = await PostAsync(client, document);

        response.StatusCode.Should().Be(HttpStatusCode.OK, body.ToString());
        CaseOf(body, "greedy").GetProperty("passed").GetBoolean().Should().BeTrue(body.ToString());
        var greedy = probe.Greedy.Should().NotBeNull().And.Subject.As<GreedyResult>();
        greedy.Saved.Should().Be(20, "a case holds at most 20 entries, the one the event saved first among them");
        greedy.SecondSave.Should().Contain("already uses it", "a name that is in use is refused");
        greedy.BadName.Should().Contain("not a ref");
        greedy.Big.Should().Contain("64 KiB", "values past the size of a stored case are refused");
        greedy.Lookup.Should().BeTrue("an entry the event saved is found by its name afterwards");
        greedy.BlankTrigger.Should().BeTrue();
        greedy.Queued.Should().Be(ConfigTestModuleKinds.MaxQueued);
    }

    [Fact]
    public async Task A_key_nobody_added_and_a_field_a_kind_refuses_are_400_and_nothing_runs()
    {
        var probe = new KindProbe();
        await using var host = NewHost(probe);
        var (_, client) = await host.TenantAsync();
        var document = Document(null,
            ("typo", Case(Ping(), Expect(("Kinds.pinges", new { label = "x" })))),
            ("builtin-typo", Case(Ping(), Expect(("emailz", new { })))),
            ("no-label", Case(new { @event = ConfigKindsModule.Ping }, Expect((Pinged, new { label = "x" })))),
            ("core-field", Case(new { @event = ConfigKindsModule.Ping, label = "x", entry = "a" }, Expect((Pinged, new { label = "x" })))),
            ("no-event", Case(new { @event = "Kinds.nothing", entry = "a", type = "ticket" }, Expect((Pinged, new { label = "x" })))),
            ("built-in-field", Case(new { @event = "save", entry = "a", type = "ticket", label = "x" }, Expect((Pinged, new { label = "x" })))));

        var (response, body) = await PostAsync(client, document);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest, body.ToString());
        var errors = Texts(body.GetProperty("errors")).ToList();
        errors.Should().Contain(e => e!.Contains("'typo': expect.Kinds.pinges: a test case has no such field.", StringComparison.Ordinal));
        errors.Should().Contain(e => e!.Contains("'builtin-typo': expect.emailz: a test case has no such field.", StringComparison.Ordinal));
        errors.Should().Contain(e => e!.Contains("'no-label': when: label is required", StringComparison.Ordinal));
        errors.Should().Contain(e => e!.Contains("'core-field': when.entry: ", StringComparison.Ordinal));
        errors.Should().Contain(e => e!.Contains("'no-event': when.event: ", StringComparison.Ordinal) && e.Contains("Known events: save, transition, schedule, ", StringComparison.Ordinal));
        errors.Should().Contain(e => e!.Contains("'built-in-field': when.label: a test case has no such field.", StringComparison.Ordinal));
        body.GetProperty("cases").GetArrayLength().Should().Be(0, "a document that is refused runs no case");
        (probe.Raised, probe.Judged).Should().Be((0, 0));
        await host.AssertRemovedAsync(host.Slugs.Should().ContainSingle("the cases are checked by applying them in a scratch tenant, which is removed again").Subject);
    }

    [Fact]
    public async Task A_host_without_the_module_refuses_the_same_case_as_an_unknown_key()
    {
        await using var host = new ConfigTestHost(_fixture);
        var (_, client) = await host.TenantAsync();
        var document = Document(null, ("pings", Case(new { @event = "save", entry = "a", type = "ticket" }, Expect((Pinged, new { label = "x" })))));

        var (response, body) = await PostAsync(client, document);
        var (plan, planned) = await ConfigCallers.PlanAsync(client, document);
        var (apply, applied) = await ConfigCallers.ApplyAsync(client, document);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest, body.ToString());
        Texts(body.GetProperty("errors")).Should().Contain(e => e!.Contains($"'pings': expect.{Pinged}: a test case has no such field.", StringComparison.Ordinal));
        plan.StatusCode.Should().Be(HttpStatusCode.OK, "a plan answers 200 and lists what would fail");
        planned.ToString().Should().Contain($"'pings': expect.{Pinged}: a test case has no such field.", "the plan refuses the key as the route does");
        ConfigCallers.Changes(planned).Should().BeEmpty();
        apply.StatusCode.Should().Be(HttpStatusCode.BadRequest, applied.ToString());
        applied.ToString().Should().Contain($"expect.{Pinged}: a test case has no such field.");
        await host.AssertRemovedAsync(host.Slugs.Should().ContainSingle().Subject);
    }

    [Fact]
    public async Task A_case_kept_after_its_module_was_taken_away_is_refused_as_an_unknown_field_until_it_is_removed()
    {
        var probe = new KindProbe();
        string tenant;
        var document = Document(null, ("pings", Case(Ping("x"), Expect((Pinged, new { label = "x" })))));
        await using (var withModule = NewHost(probe))
        {
            HttpClient client;
            (tenant, client) = await withModule.TenantAsync();
            (await ConfigCallers.ApplyAsync(client, document)).Response.StatusCode.Should().Be(HttpStatusCode.OK);
        }

        await using var without = new ConfigTestHost(_fixture);
        var client2 = await without.Callers.SuperAdminAsync(tenant, without.Host);

        var (response, body) = await PostAsync(client2, new Dictionary<string, object> { ["version"] = 1 });
        var (removed, removedBody) = await ConfigCallers.ApplyAsync(
            client2, new Dictionary<string, object> { ["version"] = 1, ["tests"] = new Dictionary<string, object>() }, allowDestructive: true);
        var (after, afterBody) = await PostAsync(client2, new Dictionary<string, object> { ["version"] = 1 });

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest, body.ToString());
        Texts(body.GetProperty("errors")).Should().Contain(e => e!.Contains($"expect.{Pinged}: a test case has no such field.", StringComparison.Ordinal));
        removed.StatusCode.Should().Be(HttpStatusCode.OK, removedBody.ToString());
        after.StatusCode.Should().Be(HttpStatusCode.OK, afterBody.ToString());
        afterBody.GetProperty("cases").GetArrayLength().Should().Be(0, "the case is gone, so nothing in the tenant refuses the run");
    }

    [Fact]
    public async Task A_case_with_a_module_kind_is_stored_exported_and_planned_again_as_the_same_case()
    {
        await using var host = NewHost(new KindProbe());
        var (_, client) = await host.TenantAsync();
        var document = Document(null, ("pings", Case(Ping("x"), Expect((Pinged, new { label = "x", times = 1 })))));

        var (apply, applied) = await ConfigCallers.ApplyAsync(client, document);
        var (_, exported) = await ConfigCallers.ExportAsync(client, sections: "tests");
        var stored = exported.GetProperty("tests").GetProperty("pings");
        var (plan, planned) = await ConfigCallers.PlanAsync(client, exported);
        var (again, appliedAgain) = await ConfigCallers.ApplyAsync(client, exported);

        apply.StatusCode.Should().Be(HttpStatusCode.OK, applied.ToString());
        stored.GetProperty("expect").GetProperty(Pinged).GetProperty("label").GetString().Should().Be("x");
        stored.GetProperty("expect").GetProperty(Pinged).GetProperty("times").GetInt32().Should().Be(1);
        stored.GetProperty("when").GetProperty("label").GetString().Should().Be("x");
        plan.StatusCode.Should().Be(HttpStatusCode.OK, planned.ToString());
        planned.GetProperty("sections").EnumerateArray().Should().OnlyContain(
            sec => sec.GetProperty("errors").GetArrayLength() == 0, "the exported section is read back without an error");
        ConfigCallers.Changes(planned).Should().BeEmpty("a plan of what was exported is empty");
        again.StatusCode.Should().Be(HttpStatusCode.OK, appliedAgain.ToString());
        ConfigCallers.Changes(appliedAgain).Should().BeEmpty("an apply of what was exported changes nothing");
    }

    [Fact]
    public async Task An_event_of_a_module_is_refused_before_the_module_is_called_for_a_scope_that_is_not_a_scratch_tenants()
    {
        var probe = new KindProbe();
        await using var host = NewHost(probe);
        var (tenant, _) = await host.TenantAsync();
        var kinds = host.Host.Services.GetRequiredService<ConfigTestKinds>();
        var scratchSlug = ScratchTenants.NewSlug();
        using var real = host.Host.Services.CreateScopeForTenant(tenant);
        using var scratch = host.Host.Services.CreateScopeForTenant(scratchSlug);
        var options = ConfigTestOptions.From(host.Host.Services.GetRequiredService<Microsoft.Extensions.Configuration.IConfiguration>());
        var when = new TestCaseWhen { Event = ConfigKindsModule.Ping, Extra = new() { ["label"] = JsonSerializer.SerializeToElement("x") } };

        foreach (var wrong in new[] { new ScratchScope(scratchSlug, real.ServiceProvider), new ScratchScope(tenant, scratch.ServiceProvider) })
        {
            var call = () => ConfigTestModuleKinds.RaiseAsync(
                wrong, "Kinds", ConfigKindsModule.Ping, kinds.Event(ConfigKindsModule.Ping)!, when, [], options, new CaseBudget(TimeSpan.FromSeconds(30)),
                Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance, Ct);

            await call.Should().ThrowAsync<InvalidOperationException>();
        }

        probe.Raised.Should().Be(0, "the module's code never ran for a scope that is not a scratch tenant's");
    }

    [Fact]
    public async Task An_event_core_stopped_waiting_for_can_save_and_record_nothing_afterwards()
    {
        var probe = new KindProbe();
        await using var host = NewHost(probe, (ConfigTestRouteOptions.CaseTimeoutSecondsKey, "1"));
        var (_, client) = await host.TenantAsync();
        var document = Document(null,
            ("late", Case(new { @event = Late }, Expect(("none", new[] { "emails" })))),
            ("after", Case(Ping("x"), Expect((Pinged, new { label = "x" })))));

        var (response, body) = await PostAsync(client, document);
        await probe.LateDone.Task.WaitAsync(TimeSpan.FromSeconds(30), Ct);

        response.StatusCode.Should().Be(HttpStatusCode.OK, body.ToString());
        Failure(CaseOf(body, "late"), "when").GetProperty("actual").GetString().Should().Be(ConfigTestModuleKinds.TimedOut);
        CaseOf(body, "after").GetProperty("passed").GetBoolean().Should().BeTrue(body.ToString());
        probe.LateError.Should().BeOfType<ObjectDisposedException>().Which.Message.Should().Contain("has ended");
        probe.LateRecorded.Should().BeFalse("a record after the event ended is refused as a save is");
        await host.AssertRemovedAsync(host.Slugs.Should().ContainSingle().Subject);
    }

    [Fact]
    public async Task An_event_that_blocks_its_thread_is_cut_at_the_time_of_a_case_and_the_cases_after_it_run()
    {
        var probe = new KindProbe();
        await using var host = NewHost(probe, (ConfigTestRouteOptions.CaseTimeoutSecondsKey, "1"));
        var (_, client) = await host.TenantAsync();
        var document = Document(null,
            ("blocks", Case(new { @event = Blocks }, Expect(("none", new[] { "emails" })))),
            ("after", Case(Ping("x"), Expect((Pinged, new { label = "x" })))));

        try
        {
            var (response, body) = await PostAsync(client, document).WaitAsync(TimeSpan.FromSeconds(30), Ct);

            response.StatusCode.Should().Be(HttpStatusCode.OK, body.ToString());
            Failure(CaseOf(body, "blocks"), "when").GetProperty("actual").GetString().Should().Be(ConfigTestModuleKinds.TimedOut);
            CaseOf(body, "after").GetProperty("passed").GetBoolean().Should().BeTrue(body.ToString());
        }
        finally
        {
            probe.Release.Set();
        }
    }

    [Fact]
    public async Task A_case_that_fails_in_more_ways_than_a_case_lists_is_cut_once_with_the_kinds_of_modules_counted()
    {
        await using var host = NewHost(new KindProbe());
        var (_, client) = await host.TenantAsync();
        var emails = Enumerable.Range(0, 12).Select(i => new { to = $"nobody{i}@example.test", subject = "None" }).ToArray();
        var document = Document(null, ("cut", Case(Ping("x"), Expect((Many, new { }), ("emails", emails)))));

        var (_, body) = await PostAsync(client, document);

        var failures = CaseOf(body, "cut").GetProperty("failures").EnumerateArray().ToList();
        failures.Should().HaveCount(20, "twelve emails and ten differences are more than a case lists: at most 19 and one row that counts");
        failures[^1].GetProperty("expect").GetString().Should().Be("failures");
        failures[^1].GetProperty("actual").GetString().Should().MatchRegex(@"^\d+ in all$");
    }

    [Fact]
    public async Task The_kinds_a_case_judges_have_the_time_of_a_case_after_an_event_that_took_most_of_it()
    {
        await using var host = NewHost(new KindProbe(), (ConfigTestRouteOptions.CaseTimeoutSecondsKey, "1"));
        var (_, client) = await host.TenantAsync();
        var document = Document(null, ("takes", Case(new { @event = Takes }, Expect((Slow, new { })))));

        var (_, body) = await PostAsync(client, document);

        CaseOf(body, "takes").GetProperty("passed").GetBoolean().Should().BeTrue(body.ToString());
    }

    [Fact]
    public async Task A_kind_that_would_start_after_the_time_of_a_case_is_used_up_is_not_started_and_the_case_is_not_run()
    {
        await using var host = NewHost(new KindProbe(), (ConfigTestRouteOptions.CaseTimeoutSecondsKey, "1"));
        var (_, client) = await host.TenantAsync();
        var document = Document(null, ("hangs", Case(Ping("x"), Expect((HangsA, new { }), (HangsB, new { }), (HangsC, new { })))));

        var (response, body) = await PostAsync(client, document);

        response.StatusCode.Should().Be(HttpStatusCode.OK, body.ToString());
        var result = CaseOf(body, "hangs");
        result.GetProperty("notRun").GetBoolean().Should().BeTrue(body.ToString());
        result.GetProperty("reason").GetString().Should().Contain("not started");
        body.GetProperty("notRun").GetInt32().Should().Be(1);
        await host.AssertRemovedAsync(host.Slugs.Should().ContainSingle().Subject);
    }

    [Fact]
    public async Task What_an_event_records_is_held_to_a_kind_of_100_characters_20_fields_and_names_of_100()
    {
        var probe = new KindProbe();
        await using var host = NewHost(probe);
        var (_, client) = await host.TenantAsync();
        var document = Document(null, ("limits", Case(new { @event = Limits }, Expect(("none", new[] { "emails" })))));

        var (_, body) = await PostAsync(client, document);

        CaseOf(body, "limits").GetProperty("passed").GetBoolean().Should().BeTrue(body.ToString());
        probe.Limits.Should().Be((false, false, false, true));
    }

    [Fact]
    public async Task Saves_an_event_makes_at_once_go_one_at_a_time_and_all_of_them_come_to_an_entry()
    {
        var probe = new KindProbe();
        await using var host = NewHost(probe);
        var (_, client) = await host.TenantAsync();
        var document = Document(null, ("parallel", Case(new { @event = AtOnce }, Expect(("none", new[] { "emails" })))));

        var (_, body) = await PostAsync(client, document);

        CaseOf(body, "parallel").GetProperty("passed").GetBoolean().Should().BeTrue(body.ToString());
        probe.Parallel.Should().Be("5");
    }

    [Fact]
    public async Task A_module_whose_name_has_a_dot_records_under_its_own_name_and_not_under_the_shorter_modules()
    {
        var probe = new KindProbe();
        await using var host = NewHost(probe);
        var (_, client) = await host.TenantAsync();
        var document = Document(null, ("sub", Case(new { @event = SubPing }, Expect(("none", new[] { "emails" })))));

        var (_, body) = await PostAsync(client, document);

        CaseOf(body, "sub").GetProperty("passed").GetBoolean().Should().BeTrue(body.ToString());
        probe.SubRecorded.Should().Be((false, true));
    }

    [Fact]
    public async Task A_module_event_stopped_by_the_run_is_not_called_a_fault_of_the_module()
    {
        var probe = new KindProbe();
        await using var host = NewHost(probe);
        await host.TenantAsync();
        var kinds = host.Host.Services.GetRequiredService<ConfigTestKinds>();
        var scratchSlug = ScratchTenants.NewSlug();
        using var scratch = host.Host.Services.CreateScopeForTenant(scratchSlug);
        var options = ConfigTestOptions.From(host.Host.Services.GetRequiredService<Microsoft.Extensions.Configuration.IConfiguration>());
        var when = new TestCaseWhen { Event = Stall };
        using var stopped = CancellationTokenSource.CreateLinkedTokenSource(Ct);

        var waiting = ConfigTestModuleKinds.RaiseAsync(
            new ScratchScope(scratchSlug, scratch.ServiceProvider), "Kinds", Stall, kinds.Event(Stall)!, when, [], options,
            new CaseBudget(TimeSpan.FromSeconds(60)), Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance, stopped.Token);
        await stopped.CancelAsync();

        Func<Task> wait = () => waiting;
        await wait.Should().ThrowAsync<OperationCanceledException>();
    }
}
