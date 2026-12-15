using System.Diagnostics;
using System.Net;
using System.Text.Json;
using barakoCMS.Events;
using barakoCMS.Features.Config.Packages;
using barakoCMS.Infrastructure.Multitenancy;
using barakoCMS.Infrastructure.Services;
using barakoCMS.Models;
using BarakoCMS.Tests.Features.Config.TestRoute;
using FluentAssertions;
using Marten;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Serilog.Core;
using static BarakoCMS.Tests.Features.Config.ConfigCallers;
using static BarakoCMS.Tests.Features.Config.Packages.PackageCalls;
using static BarakoCMS.Tests.Features.Config.Packages.PackageDataStepCalls;
using static BarakoCMS.Tests.Features.Config.Packages.PackageUpgradeCalls;
using static BarakoCMS.Tests.Features.Config.Packages.PackageUpgradeInstallCalls;

namespace BarakoCMS.Tests.Features.Config.Packages;

/// <summary>
/// The data steps beyond a rename and a default, through real upgrades (#1204): a split, a convert, and a step of a kind a
/// module adds, which runs in the upgrade's transaction under the same counts as the others and fails the upgrade with a
/// sentence core wrote when its code throws. The host takes the kinds of <see cref="DataStepKindsModule"/> through the
/// registry a module goes through at startup.
/// </summary>
[Collection("Integration1")]
public class PackageDataStepKindsRunTests
{
    private static readonly Lock HostGate = new();
    private static readonly DataStepKindsProbe Probe = new();
    private static readonly CapturedLogs Logs = new();
    private static WebApplicationFactory<Program>? _withModule;

    private readonly IntegrationTestFixture _fixture;
    private readonly ConfigCallers _callers;

    public PackageDataStepKindsRunTests(IntegrationTestFixture fixture)
    {
        _fixture = fixture;
        _callers = new ConfigCallers(fixture);
    }

    private WebApplicationFactory<Program> WithModule()
    {
        lock (HostGate)
        {
            return _withModule ??= _fixture.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
            {
                services.AddSingleton<ILogEventSink>(Logs);
                new DataStepKindsModule(Probe).AddTo(services);
            }));
        }
    }

    private static object Split(string id, string type, string field, string[] into, string separator) =>
        new { id, kind = "splitField", type, field, into, separator };

    private static object Convert(string id, string type, string field, Dictionary<string, string> map) =>
        new { id, kind = "convert", type, field, map };

    private static object Digits(string id, string type, string[] fields, object? with = null) =>
        with is null ? new { id, kind = DataStepKindsModule.Digits, type, fields } : new { id, kind = DataStepKindsModule.Digits, type, fields, with };

    /// <summary>A package of one type, each field a string unless it is named in <paramref name="typed"/>.</summary>
    private static Dictionary<string, object> Typed(string version, string type, string[] fields, (string Field, string Type)[] typed, params object[] steps)
    {
        var document = Pack(version, type, fields, steps);
        document["contentTypes"] = new Dictionary<string, object>
        {
            [type] = new
            {
                displayName = "Post",
                fields = fields.Select(f => new { name = f, displayName = f, type = typed.FirstOrDefault(t => t.Field == f).Type ?? "string" }).ToArray(),
            },
        };
        return document;
    }

    private static async Task InstallAsync(HttpClient client, object document)
    {
        var (response, body) = await PlanThenInstallAsync(client, document);
        response.StatusCode.Should().Be(HttpStatusCode.OK, body.ToString());
    }

    /// <summary>A tenant that runs 1.0.0 of a package with these fields, its client on <paramref name="host"/> or the fixture's host, and the type's name.</summary>
    private async Task<(string Tenant, HttpClient Client, string Type)> RunningAsync(
        string[] fields, (string Field, string Type)[]? typed = null, WebApplicationFactory<Program>? host = null)
    {
        var tenant = await _callers.TenantAsync();
        var client = await _callers.SuperAdminAsync(tenant, host);
        var type = TestNames.Compact("post");
        await InstallAsync(client, Typed("1.0.0", type, fields, typed ?? []));
        return (tenant, client, type);
    }

    private static Dictionary<string, object> Entry(string title, params (string Key, object Value)[] more)
    {
        var data = new Dictionary<string, object> { ["Title"] = title };
        foreach (var (key, value) in more)
        {
            data[key] = value;
        }

        return data;
    }

    private static string? Held(Content entry, string key) => entry.Data.TryGetValue(key, out var value) ? value?.ToString() : null;

    private static JsonValueKind KindOf(Content entry, string key) => JsonSerializer.SerializeToElement(entry.Data[key]).ValueKind;

    private async Task<IReadOnlyList<Type>> EventTypesAsync(string tenant, Guid id) =>
        (await _callers.InTenantAsync(tenant, s => s.Events.FetchStreamAsync(id)))!.Select(e => e.EventType).ToList();

    [Fact]
    public async Task A_split_cuts_each_text_once_keeps_a_target_that_holds_a_value_and_changes_only_the_entries_that_hold_a_text()
    {
        var (tenant, client, type) = await RunningAsync(["Title", "FullName"]);
        await SeedAsync(_callers, tenant, type,
            Entry("one", ("FullName", "Ada Lovelace")), Entry("two", ("FullName", "Madonna")), Entry("three", ("FullName", "A B C")),
            Entry("four", ("FullName", "X Y"), ("First", "Kept")), Entry("five"), Entry("six", ("FullName", "")), Entry("seven", ("FullName", 12L)));
        var next = Typed("1.1.0", type, ["Title", "First", "Last"], [], Split("split-name", type, "FullName", ["First", "Last"], " "));

        var plan = await PlanTokenBodyAsync(client, next);
        var (response, body) = await UpgradeAsync(client, next, TokenOf(plan), allowDestructive: true);

        var planned = StepsOf(plan).Should().ContainSingle().Subject;
        Names(planned).Should().Equal("entries", "field", "fields", "id", "kind", "skipped", "summary", "total", "type");
        (planned.GetProperty("entries").GetInt32(), planned.GetProperty("skipped").GetInt32(), planned.GetProperty("total").GetInt32()).Should().Be((4, 1, 7));
        planned.GetProperty("fields").EnumerateArray().Select(f => f.GetString()).Should().Equal("First", "Last");
        response.StatusCode.Should().Be(HttpStatusCode.OK, body.ToString());
        var entries = (await EntryListAsync(_callers, tenant, type)).ToDictionary(e => Held(e, "Title")!);
        (Held(entries["one"], "First"), Held(entries["one"], "Last")).Should().Be(("Ada", "Lovelace"));
        (Held(entries["two"], "First"), Held(entries["two"], "Last")).Should().Be(("Madonna", null));
        (Held(entries["three"], "First"), Held(entries["three"], "Last")).Should().Be(("A", "B C"));
        (Held(entries["four"], "First"), Held(entries["four"], "Last")).Should().Be(("Kept", "Y"));
        new[] { "one", "two", "three", "four" }.Select(k => entries[k]).Should().OnlyContain(e => !e.Data.ContainsKey("FullName"));
        (await EventTypesAsync(tenant, entries["one"].Id)).Should().Equal(typeof(ContentFieldChanged));
        foreach (var untouched in new[] { "five", "six", "seven" })
        {
            (await EventTypesAsync(tenant, entries[untouched].Id)).Should().BeEmpty("an entry with no text to split, an empty text or a number is not written");
        }

        Held(entries["six"], "FullName").Should().Be(string.Empty);
        Held(entries["seven"], "FullName").Should().Be("12");
    }

    [Fact]
    public async Task A_convert_reads_each_value_through_the_map_writes_a_value_of_the_new_type_and_leaves_one_that_already_is()
    {
        var (tenant, client, type) = await RunningAsync(["Title", "Age"]);
        await SeedAsync(_callers, tenant, type,
            Entry("a", ("Age", "42")), Entry("b", ("Age", "ten")), Entry("c", ("Age", "7")), Entry("d", ("Age", 9L)), Entry("e"));
        var next = Typed("1.1.0", type, ["Title", "Age"], [("Age", "int")], Convert("age-number", type, "Age", new() { ["ten"] = "10" }));

        var plan = await PlanTokenBodyAsync(client, next);
        var (response, body) = await UpgradeAsync(client, next, TokenOf(plan), allowDestructive: true);

        var planned = StepsOf(plan).Should().ContainSingle().Subject;
        (planned.GetProperty("entries").GetInt32(), planned.GetProperty("skipped").GetInt32(), planned.GetProperty("total").GetInt32()).Should().Be((3, 0, 5));
        response.StatusCode.Should().Be(HttpStatusCode.OK, body.ToString());
        var entries = (await EntryListAsync(_callers, tenant, type)).ToDictionary(e => Held(e, "Title")!);
        (Held(entries["a"], "Age"), Held(entries["b"], "Age"), Held(entries["c"], "Age"), Held(entries["d"], "Age")).Should().Be(("42", "10", "7", "9"));
        new[] { "a", "b", "c", "d" }.Select(k => KindOf(entries[k], "Age")).Should().OnlyContain(k => k == JsonValueKind.Number);
        (await EventTypesAsync(tenant, entries["b"].Id)).Should().Equal(typeof(ContentFieldChanged));
        (await EventTypesAsync(tenant, entries["d"].Id)).Should().BeEmpty("a number is already what the convert writes");
        (await EventTypesAsync(tenant, entries["e"].Id)).Should().BeEmpty();
    }

    [Fact]
    public async Task A_convert_that_meets_a_value_which_does_not_convert_is_counted_in_the_plan_refused_at_the_install_and_changes_nothing()
    {
        var (tenant, client, type) = await RunningAsync(["Title", "Age"]);
        await SeedAsync(_callers, tenant, type, Entry("a", ("Age", "42")), Entry("b", ("Age", "not-a-number-sentinel")));
        var next = Typed("1.1.0", type, ["Title", "Age"], [("Age", "int")], Convert("age-number", type, "Age", []));
        var before = await SnapshotAsync(_callers, tenant, type, audit: false);

        var plan = await PlanTokenBodyAsync(client, next);
        var (response, body) = await UpgradeAsync(client, next, TokenOf(plan), allowDestructive: true);

        var planned = StepsOf(plan).Should().ContainSingle().Subject;
        planned.GetProperty("skipped").GetInt32().Should().Be(1);
        NotesOf(plan).Should().Contain(n => n.Contains("'age-number'") && n.Contains("An install of this plan is refused."));
        response.StatusCode.Should().Be(HttpStatusCode.Conflict, body.ToString());
        ErrorsOf(body).Should().ContainSingle().Which.Should().Contain("'age-number'").And.Contain("Nothing was applied");
        (await SnapshotAsync(_callers, tenant, type, audit: false)).Should().Be(before);
        (await StreamVersionsAsync(_callers, tenant, type)).Should().Equal(0, 0);
        plan.ToString().Should().NotContain("sentinel");
        body.ToString().Should().NotContain("sentinel");
        (await AuditTextAsync(_callers, tenant)).Should().NotContain("sentinel");
    }

    /// <summary>The package of <see cref="Typed"/> with Age as a number the file gives <paramref name="sensitivity"/>.</summary>
    private static Dictionary<string, object> AgeOf(string version, string type, string ageType, string sensitivity, params object[] steps)
    {
        var document = Pack(version, type, ["Title", "Age"], steps);
        document["contentTypes"] = new Dictionary<string, object>
        {
            [type] = new
            {
                displayName = "Post",
                fields = new object[]
                {
                    new { name = "Title", displayName = "Title", type = "string" },
                    new { name = "Age", displayName = "Age", type = ageType, sensitivity },
                },
            },
        };
        return document;
    }

    [Fact]
    public async Task A_convert_on_a_hidden_field_is_refused_at_the_plan_and_at_the_install_and_no_count_or_value_is_in_the_answer()
    {
        var tenant = await _callers.TenantAsync();
        var client = await _callers.SuperAdminAsync(tenant);
        var type = TestNames.Compact("post");
        await InstallAsync(client, AgeOf("1.0.0", type, "string", "Hidden"));
        await SeedAsync(_callers, tenant, type, Entry("a", ("Age", "guess-sentinel")), Entry("b", ("Age", "42")));
        var inFile = AgeOf("1.1.0", type, "int", "Hidden", Convert("age-number", type, "Age", new() { ["guess-sentinel"] = "7" }));
        var fromInstalled = AgeOf("1.2.0", type, "int", "Public", Convert("age-number", type, "Age", new() { ["guess-sentinel"] = "7" }));
        var before = await SnapshotAsync(_callers, tenant, type, audit: false);

        var (plannedFile, planFile) = await PlanResolvedAsync(client, inFile, null);
        var (installedFile, bodyFile) = await UpgradeAsync(client, inFile, null, allowDestructive: true);
        var (plannedOld, planOld) = await PlanResolvedAsync(client, fromInstalled, null);
        var (installedOld, bodyOld) = await UpgradeAsync(client, fromInstalled, null, allowDestructive: true);

        plannedFile.StatusCode.Should().Be(HttpStatusCode.BadRequest, planFile.ToString());
        installedFile.StatusCode.Should().Be(HttpStatusCode.BadRequest, bodyFile.ToString());
        plannedOld.StatusCode.Should().Be(HttpStatusCode.BadRequest, planOld.ToString());
        installedOld.StatusCode.Should().Be(HttpStatusCode.BadRequest, bodyOld.ToString());
        ErrorsOf(planFile).Should().ContainSingle().Which.Should().Contain("'age-number'").And.Contain("'Age' is Hidden in this file");
        ErrorsOf(planOld).Should().ContainSingle().Which.Should().Contain("'Age' is Hidden in the installed file");
        foreach (var answer in new[] { planFile, bodyFile, planOld, bodyOld })
        {
            answer.ToString().Should().NotContain("sentinel").And.NotContain("\"dataSteps\":[");
        }

        (await SnapshotAsync(_callers, tenant, type, audit: false)).Should().Be(before);
        (await AuditTextAsync(_callers, tenant)).Should().NotContain("sentinel");
    }

    [Fact]
    public async Task A_convert_or_a_module_step_on_a_field_the_tenant_holds_as_hidden_now_counts_nothing_and_is_refused_at_the_install()
    {
        var host = WithModule();
        var tenant = await _callers.TenantAsync();
        var client = await _callers.SuperAdminAsync(tenant, host);
        var type = TestNames.Compact("post");
        await InstallAsync(client, AgeOf("1.0.0", type, "string", "Public"));
        await SeedAsync(_callers, tenant, type, Entry("a", ("Age", "guess-sentinel")), Entry("b", ("Age", "42")), Entry("c", ("Age", "43")));
        var live = (await _callers.InTenantAsync(tenant, s => s.Query<ContentTypeDefinition>().ToListAsync(TestContext.Current.CancellationToken)))!.Single(t => t.Name == type);
        live.Fields.Single(f => f.Name == "Age").Sensitivity = SensitivityLevel.Hidden;
        await _callers.StoreInTenantAsync(tenant, live);
        var convert = AgeOf("1.1.0", type, "int", "Public", Convert("age-number", type, "Age", new() { ["guess-sentinel"] = "7" }));
        var module = AgeOf("1.2.0", type, "string", "Public", Digits("digits-age", type, ["Age"]));

        foreach (var (file, id) in new[] { (convert, "age-number"), (module, "digits-age") })
        {
            var plan = await PlanTokenBodyAsync(client, file);
            var (response, body) = await UpgradeAsync(client, file, TokenOf(plan), allowDestructive: true);

            var planned = StepsOf(plan).Should().ContainSingle().Subject;
            (planned.GetProperty("entries").GetInt32(), planned.GetProperty("skipped").GetInt32()).Should().Be((0, 0), "the counts never reflect a value of a hidden field");
            planned.GetProperty("summary").GetString().Should().Contain("Hidden");
            NotesOf(plan).Should().Contain(n => n.Contains($"'{id}'") && n.Contains("An install of this plan is refused."));
            response.StatusCode.Should().BeOneOf(HttpStatusCode.Conflict, HttpStatusCode.BadRequest);
            plan.ToString().Should().NotContain("sentinel");
            body.ToString().Should().NotContain("sentinel");
        }

        (await RowAsync(_callers, tenant))!.Version.Should().Be("1.0.0");
        (await StreamVersionsAsync(_callers, tenant, type)).Should().OnlyContain(v => v == 0);
    }

    [Fact]
    public async Task A_split_of_a_field_the_tenant_holds_as_hidden_now_counts_nothing_and_is_not_installed()
    {
        var (tenant, client, type) = await RunningAsync(["Title", "FullName"]);
        await SeedAsync(_callers, tenant, type, Entry("a", ("FullName", "Ada Lovelace")), Entry("b", ("FullName", "Madonna")), Entry("c"));
        var live = (await _callers.InTenantAsync(tenant, s => s.Query<ContentTypeDefinition>().ToListAsync(TestContext.Current.CancellationToken)))!.Single(t => t.Name == type);
        live.Fields.Single(f => f.Name == "FullName").Sensitivity = SensitivityLevel.Hidden;
        await _callers.StoreInTenantAsync(tenant, live);
        var next = Typed("1.1.0", type, ["Title", "First", "Last"], [], Split("split-name", type, "FullName", ["First", "Last"], " "));

        var plan = await PlanTokenBodyAsync(client, next);
        var (response, body) = await UpgradeAsync(client, next, TokenOf(plan), allowDestructive: true);

        var planned = StepsOf(plan).Should().ContainSingle().Subject;
        (planned.GetProperty("entries").GetInt32(), planned.GetProperty("skipped").GetInt32()).Should().Be((0, 0), "a count of the entries that hold a text is a count of values the caller may not read");
        planned.GetProperty("summary").GetString().Should().Contain("'FullName' is Hidden in the type as this tenant holds it now");
        NotesOf(plan).Should().Contain(n => n.Contains("'split-name'") && n.Contains("An install of this plan is refused."));
        response.StatusCode.Should().NotBe(HttpStatusCode.OK, body.ToString());
        (await RowAsync(_callers, tenant))!.Version.Should().Be("1.0.0");
        (await StreamVersionsAsync(_callers, tenant, type)).Should().OnlyContain(v => v == 0);
    }

    [Fact]
    public async Task The_count_of_a_step_runs_on_the_clock_and_the_budget_it_is_given_and_not_on_its_own()
    {
        var host = WithModule();
        var (tenant, _, type) = await RunningAsync(["Title", "Phone"], host: host);
        await SeedAsync(_callers, tenant, type, Entry("a", ("Phone", "(555) 123-4567")));
        var step = new DataStep("digits-phone", DataStepKindsModule.Digits, type, null, null, null, default) { Fields = ["Phone"] };
        var started = Stopwatch.StartNew();
        await Task.Delay(120, TestContext.Current.CancellationToken);

        var late = await CountedAsync(host, tenant, step, started, TimeSpan.FromMilliseconds(40));
        var fresh = await CountedAsync(host, tenant, step, Stopwatch.StartNew(), TimeSpan.FromSeconds(30));

        late.Refusal.Should().Contain("'digits-phone'").And.Contain("ran past 30 seconds while they were counted", "the clock the run started before the count is the one that ran out");
        fresh.Refusal.Should().BeNull();
        fresh.Entries.Should().Be(1);
    }

    private async Task<UpgradeDataStep> CountedAsync(WebApplicationFactory<Program> host, string tenant, DataStep step, Stopwatch clock, TimeSpan budget)
    {
        using var scope = host.Services.CreateScope();
        scope.ServiceProvider.GetRequiredService<TenantContext>().Slug = tenant;
        return await scope.ServiceProvider.GetRequiredService<IContentBatchRunner>().RunAsync(async (sp, token) =>
        {
            var counted = await DataStepCounts.CountAsync(
                sp.GetRequiredService<IDocumentSession>(), [step], token, sp.GetRequiredService<ModuleDataStepKinds>(), clock: clock, budget: budget);
            return new ContentBatchOutcome<UpgradeDataStep>(counted.Single(), Commit: false);
        }, TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task Two_module_steps_on_two_types_read_at_most_5000_entries_between_them_and_the_second_is_the_one_refused()
    {
        var host = WithModule();
        var tenant = await _callers.TenantAsync();
        var client = await _callers.SuperAdminAsync(tenant, host);
        var (first, second) = (TestNames.Compact("alpha"), TestNames.Compact("beta"));
        await InstallAsync(client, PackTwo("1.0.0", first, ["Title", "Phone"], second, ["Title", "Phone"]));
        await SeedAsync(_callers, tenant, first, Entries(3000, () => Entry("t", ("Phone", "(555) 111-2222"))));
        await SeedAsync(_callers, tenant, second, Entries(3000, () => Entry("t", ("Phone", "(555) 111-2222"))));
        var next = PackTwo("1.1.0", first, ["Title", "Phone"], second, ["Title", "Phone"], Digits("digits-first", first, ["Phone"]), Digits("digits-second", second, ["Phone"]));

        var plan = await PlanTokenBodyAsync(client, next);

        var steps = StepsOf(plan).ToList();
        steps[0].GetProperty("entries").GetInt32().Should().Be(3000);
        steps[0].GetProperty("summary").GetString().Should().NotContain("refused");
        steps[1].GetProperty("summary").GetString().Should().Contain("would read 3000 entries").And.Contain($"at most {DataStep.MaxEntriesPerUpgrade} between them");
        NotesOf(plan).Should().Contain(n => n.Contains("'digits-second'") && n.Contains("An install of this plan is refused."));
    }

    [Fact]
    public async Task A_module_step_is_counted_in_the_plan_and_changes_entries_through_the_upgrade_one_event_each()
    {
        var host = WithModule();
        var (tenant, client, type) = await RunningAsync(["Title", "Phone"], host: host);
        await SeedAsync(_callers, tenant, type,
            Entry("a", ("Phone", "(555) 123-4567")), Entry("b", ("Phone", "555.987.6543")), Entry("c", ("Phone", "5551112222")), Entry("d"));
        var next = Typed("1.1.0", type, ["Title", "Phone"], [], Digits("digits-phone", type, ["Phone"]));

        var plan = await PlanTokenBodyAsync(client, next);
        var (response, body) = await UpgradeAsync(client, next, TokenOf(plan));

        var planned = StepsOf(plan).Should().ContainSingle().Subject;
        Names(planned).Should().Equal("entries", "fields", "id", "kind", "skipped", "summary", "total", "type");
        planned.GetProperty("kind").GetString().Should().Be(DataStepKindsModule.Digits);
        (planned.GetProperty("entries").GetInt32(), planned.GetProperty("skipped").GetInt32(), planned.GetProperty("total").GetInt32()).Should().Be((2, 0, 4));
        response.StatusCode.Should().Be(HttpStatusCode.OK, body.ToString());
        var entries = (await EntryListAsync(_callers, tenant, type)).ToDictionary(e => Held(e, "Title")!);
        (Held(entries["a"], "Phone"), Held(entries["b"], "Phone"), Held(entries["c"], "Phone")).Should().Be(("5551234567", "5559876543", "5551112222"));
        (await EventTypesAsync(tenant, entries["a"].Id)).Should().Equal(typeof(ContentFieldChanged));
        (await EventTypesAsync(tenant, entries["c"].Id)).Should().BeEmpty("a value the kind leaves as it is is not written");
        (await EventTypesAsync(tenant, entries["d"].Id)).Should().BeEmpty();
        (await AuditAsync(_callers, tenant, "package.upgraded")).Should().ContainSingle();
    }

    [Fact]
    public async Task A_module_step_takes_its_with_object_and_the_module_may_refuse_the_file_with_a_sentence_that_is_cleaned()
    {
        var host = WithModule();
        var (tenant, client, type) = await RunningAsync(["Title", "Phone"], host: host);
        await SeedAsync(_callers, tenant, type, Entry("a", ("Phone", "(555) 123-4567")));
        var limited = Typed("1.1.0", type, ["Title", "Phone"], [], Digits("digits-phone", type, ["Phone"], new { max = 4 }));
        var refused = Typed("1.2.0", type, ["Title", "Phone"], [], Digits("digits-phone-b", type, ["Phone"], new { max = 50 }));

        var (upgraded, upgradeBody) = await PlanThenUpgradeAsync(client, limited);
        var (planned, body) = await PlanResolvedAsync(client, refused, null);

        upgraded.StatusCode.Should().Be(HttpStatusCode.OK, upgradeBody.ToString());
        (await EntryListAsync(_callers, tenant, type)).Single().Data["Phone"].ToString().Should().Be("5551");
        planned.StatusCode.Should().Be(HttpStatusCode.BadRequest, body.ToString());
        ErrorsOf(body).Should().ContainSingle().Which.Should().Be("Data step 'digits-phone-b': max is a number from 1 to 20.");
    }

    [Fact]
    public async Task A_file_that_names_a_module_kind_a_host_does_not_have_is_a_400_that_names_the_step_and_the_kind()
    {
        var (tenant, client, type) = await RunningAsync(["Title", "Phone"]);
        await SeedAsync(_callers, tenant, type, Entry("a", ("Phone", "(555) 123-4567")));
        var next = Typed("1.1.0", type, ["Title", "Phone"], [], Digits("digits-phone", type, ["Phone"]));

        var (planned, plan) = await PlanResolvedAsync(client, next, null);
        var (installed, body) = await UpgradeAsync(client, next, null);

        planned.StatusCode.Should().Be(HttpStatusCode.BadRequest, plan.ToString());
        installed.StatusCode.Should().Be(HttpStatusCode.BadRequest, body.ToString());
        ErrorsOf(plan).Should().ContainSingle().Which.Should().Contain("'digits-phone'").And.Contain("no module on this server adds the data step kind 'Kits.digits'");
        (await EntryListAsync(_callers, tenant, type)).Single().Data["Phone"].ToString().Should().Be("(555) 123-4567");
    }

    [Fact]
    public async Task An_entry_added_between_the_plan_and_the_install_is_a_409_plan_again_for_a_module_step_as_for_any_other()
    {
        var host = WithModule();
        var (tenant, client, type) = await RunningAsync(["Title", "Phone"], host: host);
        await SeedAsync(_callers, tenant, type, Entry("a", ("Phone", "(555) 123-4567")));
        var next = Typed("1.1.0", type, ["Title", "Phone"], [], Digits("digits-phone", type, ["Phone"]));
        var token = TokenOf(await PlanTokenBodyAsync(client, next));
        await SeedAsync(_callers, tenant, type, Entry("later", ("Phone", "555-0000")));
        var before = await SnapshotAsync(_callers, tenant, type, audit: false);

        var (response, body) = await UpgradeAsync(client, next, token);

        response.StatusCode.Should().Be(HttpStatusCode.Conflict, body.ToString());
        ErrorsOf(body).Should().ContainSingle().Which.Should().Contain("Plan again");
        (await SnapshotAsync(_callers, tenant, type, audit: false)).Should().Be(before);
        (await StreamVersionsAsync(_callers, tenant, type)).Should().Equal(0, 0);
    }

    [Fact]
    public async Task A_module_step_that_would_read_more_than_5000_entries_is_listed_with_the_reason_and_refused_at_the_install()
    {
        var host = WithModule();
        var (tenant, client, type) = await RunningAsync(["Title", "Phone"], host: host);
        var count = DataStep.MaxEntriesPerUpgrade + 1;
        await SeedAsync(_callers, tenant, type, Entries(count, () => Entry("t", ("Phone", "5551112222"))));
        var next = Typed("1.1.0", type, ["Title", "Phone"], [], Digits("digits-phone", type, ["Phone"]));

        var plan = await PlanTokenBodyAsync(client, next);
        var (response, body) = await UpgradeAsync(client, next, TokenOf(plan));

        var planned = StepsOf(plan).Should().ContainSingle().Subject;
        planned.GetProperty("entries").GetInt32().Should().Be(count);
        planned.GetProperty("summary").GetString().Should().Contain($"{count} entries").And.Contain($"at most {DataStep.MaxEntriesPerUpgrade}");
        NotesOf(plan).Should().Contain(n => n.Contains("An install of this plan is refused."));
        response.StatusCode.Should().Be(HttpStatusCode.Conflict, body.ToString());
        ErrorsOf(body).Should().OnlyContain(e => e.Contains("Nothing was applied")).And.Contain(e => e.Contains($"{count} entries"));
        (await RowAsync(_callers, tenant))!.Version.Should().Be("1.0.0");
        (await AuditAsync(_callers, tenant, "package.upgraded")).Should().BeEmpty();
    }

    [Fact]
    public async Task A_module_kind_that_throws_inside_the_transaction_fails_the_upgrade_with_a_fixed_sentence_and_rolls_everything_back()
    {
        var host = WithModule();
        var tenant = await _callers.TenantAsync();
        var client = await _callers.SuperAdminAsync(tenant, host);
        var (first, second) = (TestNames.Compact("alpha"), TestNames.Compact("beta"));
        await InstallAsync(client, PackTwo("1.0.0", first, ["Title"], second, ["Title", "Phone"]));
        await SeedAsync(_callers, tenant, first, Entries(2, () => Entry("a")));
        await SeedAsync(_callers, tenant, second, Entry("p", ("Phone", "(555) 111-2222")), Entry("q", ("Phone", "(555) 333-4444")), Entry("r", ("Phone", "(555) 555-6666")));
        var next = PackTwo("1.1.0", first, ["Title", "Level"], second, ["Title", "Phone"],
            Default("first-default", first, "Level", "low"), Digits("digits-phone", second, ["Phone"]));
        var token = TokenOf(await PlanTokenBodyAsync(client, next));
        var before = (await SnapshotAsync(_callers, tenant, first, audit: false), await EntriesAsync(_callers, tenant, second));
        var logged = Logs.Lines.Count;

        // The kind answers for the first entry it is asked about and throws for the next, inside the writing loop.
        DataStepRun.BeforeEntryForTests = (step, _) =>
        {
            Probe.Throw |= step.Kind == DataStepKindsModule.Digits;
            return Task.CompletedTask;
        };
        HttpResponseMessage response;
        JsonElement body;
        try
        {
            (response, body) = await UpgradeAsync(client, next, token);
        }
        finally
        {
            DataStepRun.BeforeEntryForTests = null;
            Probe.Throw = false;
        }

        response.StatusCode.Should().Be(HttpStatusCode.Conflict, body.ToString());
        ErrorsOf(body).Should().ContainSingle().Which.Should().Be(
            "Data step 'digits-phone': the module's code ended with an error, and its text is not shown. Nothing was applied.");
        (await SnapshotAsync(_callers, tenant, first, audit: false)).Should().Be(before.Item1, "the first type, its entries and the record are as they were");
        (await EntriesAsync(_callers, tenant, second)).Should().Be(before.Item2, "the entry the kind did rewrite was rolled back");
        (await StreamVersionsAsync(_callers, tenant, first)).Should().HaveCount(2).And.OnlyContain(v => v == 0, "the first step wrote its entries and they were rolled back");
        (await StreamVersionsAsync(_callers, tenant, second)).Should().Equal(0, 0, 0);
        (await TypesAsync(_callers, tenant)).Should().NotContain("Level");
        (await RowAsync(_callers, tenant))!.Version.Should().Be("1.0.0");
        (await AuditAsync(_callers, tenant, "package.upgraded")).Should().BeEmpty();
        (await AuditAsync(_callers, tenant, "config.refused")).Should().ContainSingle();
        body.ToString().Should().NotContain(DataStepKindsProbe.Secret);
        (await AuditTextAsync(_callers, tenant)).Should().NotContain(DataStepKindsProbe.Secret);
        var lines = Logs.Lines.Skip(logged).Select(l => l.Message).ToList();
        lines.Should().NotContain(l => l.Contains(DataStepKindsProbe.Secret, StringComparison.Ordinal), "the log holds the type of the exception and not its text");
        lines.Should().Contain(l => l.Contains("InvalidOperationException") && l.Contains(DataStepKindsModule.Digits));
    }
}
