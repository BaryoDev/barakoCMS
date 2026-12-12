using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using barakoCMS.Events;
using barakoCMS.Features.Config.Packages;
using barakoCMS.Infrastructure.Multitenancy;
using barakoCMS.Infrastructure.Services;
using barakoCMS.Models;
using FluentAssertions;
using Marten;
using Microsoft.Extensions.DependencyInjection;
using static BarakoCMS.Tests.Features.Config.ConfigCallers;
using static BarakoCMS.Tests.Features.Config.Packages.PackageCalls;
using static BarakoCMS.Tests.Features.Config.Packages.PackageDataStepCalls;
using static BarakoCMS.Tests.Features.Config.Packages.PackageUpgradeCalls;
using static BarakoCMS.Tests.Features.Config.Packages.PackageUpgradeInstallCalls;

namespace BarakoCMS.Tests.Features.Config.Packages;

/// <summary>
/// The data steps of an upgrade run in the upgrade's own transaction: the configuration, the entries, the
/// record, the kept file and the audit entry commit together or not at all, a step changes an entry once, and
/// only the installing tenant's entries change (#1204).
/// </summary>
[Collection("Integration1")]
public class PackageDataStepRunTests
{
    private readonly IntegrationTestFixture _fixture;
    private readonly ConfigCallers _callers;

    public PackageDataStepRunTests(IntegrationTestFixture fixture)
    {
        _fixture = fixture;
        _callers = new ConfigCallers(fixture);
    }

    private static async Task InstallAsync(HttpClient client, object document)
    {
        var (response, body) = await PlanThenInstallAsync(client, document);
        response.StatusCode.Should().Be(HttpStatusCode.OK, body.ToString());
    }

    /// <summary>A tenant that runs 1.0.0, a type with Title, OldName and Level, and the type's name.</summary>
    private async Task<(string Tenant, HttpClient Client, string Type)> RunningAsync()
    {
        var tenant = await _callers.TenantAsync();
        var client = await _callers.SuperAdminAsync(tenant);
        var type = TestNames.Compact("post");
        await InstallAsync(client, Pack("1.0.0", type, ["Title", "OldName", "Level"]));
        return (tenant, client, type);
    }

    private static Dictionary<string, object> Entry(string title, params (string Key, object? Value)[] more)
    {
        var data = new Dictionary<string, object> { ["Title"] = title };
        foreach (var (key, value) in more)
        {
            data[key] = value!;
        }

        return data;
    }

    private static string? Held(Content entry, string key) => entry.Data.TryGetValue(key, out var value) ? value?.ToString() : null;

    private static DataStep DefaultStep(string type, string field, string id = "set-level") =>
        new(id, DataStepKinds.SetDefault, type, null, null, field, JsonSerializer.SerializeToElement("low"));

    private async Task<IReadOnlyList<Type>> EventTypesAsync(string tenant, Guid id) =>
        (await _callers.InTenantAsync(tenant, s => s.Events.FetchStreamAsync(id)))!.Select(e => e.EventType).ToList();

    [Fact]
    public async Task A_rename_onto_a_field_that_already_holds_a_value_keeps_the_value()
    {
        var (tenant, client, type) = await RunningAsync();
        await SeedAsync(_callers, tenant, type, Entry("one", ("OldName", "a"), ("Level", "keep")), Entry("two", ("OldName", "b")), Entry("three"));
        var next = Pack("1.1.0", type, ["Title", "Level", "Moved"], Rename("move", type, "OldName", "Level"));

        var (response, body) = await PlanThenUpgradeAsync(client, next, allowDestructive: true);

        response.StatusCode.Should().Be(HttpStatusCode.OK, body.ToString());
        var entries = (await EntryListAsync(_callers, tenant, type)).ToDictionary(e => Held(e, "Title")!);
        entries.Should().HaveCount(3);
        Held(entries["one"], "Level").Should().Be("keep");
        Held(entries["two"], "Level").Should().Be("b");
        entries.Values.Should().OnlyContain(e => !e.Data.ContainsKey("OldName"));
        entries["three"].Data.Keys.Should().BeEquivalentTo("Title");
        (await EventTypesAsync(tenant, entries["one"].Id)).Should().Equal(typeof(ContentFieldChanged));
        (await EventTypesAsync(tenant, entries["three"].Id)).Should().BeEmpty("an entry no step changes is not written");
    }

    [Fact]
    public async Task A_default_is_set_on_entries_with_no_value_or_a_null_and_not_on_an_empty_string_or_a_value()
    {
        var (tenant, client, type) = await RunningAsync();
        await SeedAsync(_callers, tenant, type,
            Entry("none"), Entry("null", ("Level", null)), Entry("empty", ("Level", "")), Entry("high", ("Level", "high")));
        var next = Pack("1.1.0", type, ["Title", "OldName", "Level"], Default("set-level", type, "Level", "low"));

        var (response, body) = await PlanThenUpgradeAsync(client, next);

        response.StatusCode.Should().Be(HttpStatusCode.OK, body.ToString());
        var entries = (await EntryListAsync(_callers, tenant, type)).ToDictionary(e => Held(e, "Title")!);
        entries.Should().HaveCount(4);
        (Held(entries["none"], "Level"), Held(entries["null"], "Level"), Held(entries["empty"], "Level"), Held(entries["high"], "Level"))
            .Should().Be(("low", "low", "", "high"));
        (await StreamVersionsAsync(_callers, tenant, type)).Order().Should().Equal(0, 0, 1, 1);
    }

    [Fact]
    public async Task A_failure_in_the_second_of_three_steps_rolls_back_the_configuration_the_entries_the_record_and_the_audit_entry()
    {
        const string sentinel = "SENTINEL-4d1f7a02-default";
        var tenant = await _callers.TenantAsync();
        var client = await _callers.SuperAdminAsync(tenant);
        var (first, second) = (TestNames.Compact("alpha"), TestNames.Compact("beta"));
        await InstallAsync(client, PackTwo("1.0.0", first, ["Title"], second, ["Title"]));
        await SeedAsync(_callers, tenant, first, Entries(2, () => Entry("a")));
        await SeedAsync(_callers, tenant, second, Entries(2, () => Entry("b")));
        var suffix = Guid.NewGuid().ToString("n")[..8];
        var middle = $"second-{suffix}";
        var next = PackTwo("1.1.0", first, ["Title", "Level", "Mood"], second, ["Title", "Level"],
            Default($"first-{suffix}", first, "Level", sentinel), Default(middle, second, "Level", sentinel), Default($"third-{suffix}", first, "Mood", sentinel));
        var token = TokenOf(await PlanTokenBodyAsync(client, next));
        var before = (await SnapshotAsync(_callers, tenant, first, audit: false), await EntriesAsync(_callers, tenant, second));

        // An entry lands in the second type just before its step reads, so the step finds more than the plan counted.
        DataStepRun.BeforeStepForTests = (step, _) => step.Id == middle
            ? _callers.StoreInTenantAsync(tenant, new Content { Id = Guid.NewGuid(), ContentType = second, Status = ContentStatus.Published, Data = Entry("late") })
            : Task.CompletedTask;
        HttpResponseMessage response;
        JsonElement body;
        try
        {
            (response, body) = await UpgradeAsync(client, next, token);
        }
        finally
        {
            DataStepRun.BeforeStepForTests = null;
        }

        response.StatusCode.Should().Be(HttpStatusCode.Conflict, body.ToString());
        ErrorsOf(body).Should().ContainSingle().Which.Should().Contain($"'{middle}'").And.Contain("Plan again");
        (await SnapshotAsync(_callers, tenant, first, audit: false)).Should().Be(before.Item1, "the first type, the types, the record and the kept file are as they were");
        (await EntryListAsync(_callers, tenant, second)).Should().HaveCount(3).And.OnlyContain(e => !e.Data.ContainsKey("Level"));
        (await StreamVersionsAsync(_callers, tenant, first)).Should().HaveCount(2).And.OnlyContain(v => v == 0, "the first step wrote its entries and they were rolled back");
        (await TypesAsync(_callers, tenant)).Should().NotContain("Level").And.NotContain("Mood");
        (await RowAsync(_callers, tenant))!.Version.Should().Be("1.0.0");
        (await AuditAsync(_callers, tenant, "package.upgraded")).Should().BeEmpty();
        (await AuditAsync(_callers, tenant, "config.applied")).Should().HaveCount(1, "only the install");
        (await AuditAsync(_callers, tenant, "config.refused")).Should().ContainSingle().Which.Metadata!["status"].ToString().Should().Be("409");
        body.ToString().Should().NotContain(sentinel);
        (await AuditTextAsync(_callers, tenant)).Should().NotContain(sentinel);
    }

    [Fact]
    public async Task The_same_install_sent_again_changes_nothing_twice()
    {
        var (tenant, client, type) = await RunningAsync();
        await SeedAsync(_callers, tenant, type, Entries(3, () => Entry("t", ("OldName", "x"))));
        var next = Pack("1.1.0", type, ["Title", "Level", "Moved"], Rename("move", type, "OldName", "Moved"));
        var token = TokenOf(await PlanTokenBodyAsync(client, next));
        var (first, firstBody) = await UpgradeAsync(client, next, token, allowDestructive: true);
        first.StatusCode.Should().Be(HttpStatusCode.OK, firstBody.ToString());
        var entries = await EntriesAsync(_callers, tenant, type);
        var versions = await StreamVersionsAsync(_callers, tenant, type);

        var (again, body) = await UpgradeAsync(client, next, token, allowDestructive: true);

        versions.Should().Equal(1, 1, 1);
        again.StatusCode.Should().Be(HttpStatusCode.OK, body.ToString());
        (await EntriesAsync(_callers, tenant, type)).Should().Be(entries);
        (await StreamVersionsAsync(_callers, tenant, type)).Should().Equal(versions);
        (await AuditAsync(_callers, tenant, "package.upgraded")).Should().ContainSingle();
    }

    [Fact]
    public async Task An_entry_added_between_the_plan_and_the_install_answers_409_plan_again_and_writes_nothing()
    {
        var (tenant, client, type) = await RunningAsync();
        await SeedAsync(_callers, tenant, type, Entries(2, () => Entry("t")));
        var next = Pack("1.1.0", type, ["Title", "OldName", "Level"], Default("set-level", type, "Level", "low"));
        var token = TokenOf(await PlanTokenBodyAsync(client, next));
        await SeedAsync(_callers, tenant, type, Entry("later"));
        var before = await SnapshotAsync(_callers, tenant, type, audit: false);

        var (response, body) = await UpgradeAsync(client, next, token);

        response.StatusCode.Should().Be(HttpStatusCode.Conflict, body.ToString());
        ErrorsOf(body).Should().ContainSingle().Which.Should().Contain("Plan again");
        (await SnapshotAsync(_callers, tenant, type, audit: false)).Should().Be(before);
        (await StreamVersionsAsync(_callers, tenant, type)).Should().Equal(0, 0, 0);
        (await AuditAsync(_callers, tenant, "package.upgraded")).Should().BeEmpty();
    }

    [Fact]
    public async Task A_count_the_plan_did_not_carry_is_refused_inside_the_transaction_and_writes_nothing()
    {
        var (tenant, _, type) = await RunningAsync();
        await SeedAsync(_callers, tenant, type, Entries(3, () => Entry("t")));
        var step = DefaultStep(type, "Level");

        var (moved, _) = await DirectAsync(tenant, [step], planned => planned.Select(p => { p.Entries++; return p; }).ToList(), [type], TimeSpan.FromSeconds(30));
        var (control, changed) = await DirectAsync(tenant, [step], planned => planned, [type], TimeSpan.FromSeconds(30));

        control.Errors.Should().BeEmpty("the control: the counts the plan carried are the tenant's");
        control.Entries.Should().Be(3);
        changed.Should().Be(3);
        moved.Errors.Should().ContainSingle().Which.Should().Contain("'set-level'").And.Contain("Plan again");
        moved.Entries.Should().Be(0);
        (await StreamVersionsAsync(_callers, tenant, type)).Should().Equal(0, 0, 0);
    }

    [Fact]
    public async Task A_step_on_a_type_the_apply_did_not_lock_is_refused_with_its_id_and_writes_nothing()
    {
        var (tenant, _, type) = await RunningAsync();
        await SeedAsync(_callers, tenant, type, Entries(2, () => Entry("t")));
        var step = DefaultStep(type, "Level");

        var (refused, _) = await DirectAsync(tenant, [step], planned => planned, [], TimeSpan.FromSeconds(30));
        var (control, _) = await DirectAsync(tenant, [step], planned => planned, [type], TimeSpan.FromSeconds(30));

        control.Errors.Should().BeEmpty("the control: the same step runs when its type is locked");
        control.Entries.Should().Be(2);
        refused.Errors.Should().ContainSingle().Which.Should().Contain("'set-level'").And.Contain("not a content type this upgrade locked");
        refused.Entries.Should().Be(0);
        (await StreamVersionsAsync(_callers, tenant, type)).Should().Equal(0, 0);
    }

    [Fact]
    public async Task Steps_that_pass_the_time_budget_stop_with_an_error_and_write_nothing_that_stays()
    {
        var (tenant, _, type) = await RunningAsync();
        await SeedAsync(_callers, tenant, type, Entries(2, () => Entry("t")));

        var (out_of_time, _) = await DirectAsync(tenant, [DefaultStep(type, "Level")], planned => planned, [type], TimeSpan.Zero);
        var (control, _) = await DirectAsync(tenant, [DefaultStep(type, "Level")], planned => planned, [type], TimeSpan.FromSeconds(30));

        control.Errors.Should().BeEmpty("the control: within the budget the step runs");
        out_of_time.Errors.Should().ContainSingle().Which.Should().Contain("'set-level'").And.Contain("ran past 30 seconds");
        (await StreamVersionsAsync(_callers, tenant, type)).Should().Equal(0, 0);
    }

    [Fact]
    public async Task An_upgrade_that_would_rewrite_more_entries_than_the_cap_is_refused_with_the_count_and_nothing_is_written()
    {
        var (tenant, client, type) = await RunningAsync();
        var count = DataStep.MaxEntriesPerUpgrade + 1;
        await SeedAsync(_callers, tenant, type, Entries(count, () => Entry("t")));
        var next = Pack("1.1.0", type, ["Title", "OldName", "Level"], Default("set-level", type, "Level", "low"));

        var plan = await PlanUpgradeAsync(client, next);
        var (response, body) = await UpgradeAsync(client, next, TokenOf(plan));

        NotesOf(plan).Should().Contain(n => n.Contains($"{count} entries") && n.Contains("An install of this plan is refused"));
        StepsOf(plan).Single().GetProperty("entries").GetInt32().Should().Be(count);
        response.StatusCode.Should().Be(HttpStatusCode.Conflict, body.ToString());
        ErrorsOf(body).Should().ContainSingle().Which.Should().Contain($"{count} entries").And.Contain($"at most {DataStep.MaxEntriesPerUpgrade}");
        (await RowAsync(_callers, tenant))!.Version.Should().Be("1.0.0");
        (await _callers.InTenantAsync(tenant, s => s.Query<Content>().Where(c => c.ContentType == type).CountAsync(Ct))).Should().Be(count);
        (await _callers.InTenantAsync(tenant, s => s.Events.QueryAllRawEvents().CountAsync(Ct))).Should().Be(0);
        (await AuditAsync(_callers, tenant, "config.refused")).Should().ContainSingle().Which.Metadata!["status"].ToString().Should().Be("409");
    }

    [Fact]
    public async Task An_upgrade_over_the_cap_is_refused_before_its_transaction_opens()
    {
        var harness = new InstallHarness(_fixture, _callers);

        async Task<(int Status, int Runs)> InstallWithAsync(int count)
        {
            var (tenant, client, type) = await RunningAsync();
            await SeedAsync(_callers, tenant, type, Entries(count, () => Entry("t")));
            var next = Pack("1.1.0", type, ["Title", "OldName", "Level"], Default("set-level", type, "Level", "low"));
            var token = TokenOf(await PlanTokenBodyAsync(client, next));
            InstallHarness.CountingRunner? counting = null;
            var result = await harness.InstallAsync(tenant, next, new UpgradeOptions { ExpectPlan = token }, inner => counting = new InstallHarness.CountingRunner(inner));
            return (result.StatusCode, counting!.Runs);
        }

        var within = await InstallWithAsync(2);
        var over = await InstallWithAsync(DataStep.MaxEntriesPerUpgrade + 1);

        within.Status.Should().Be(200, "the control: an upgrade within the cap installs");
        over.Status.Should().Be(409);
        over.Runs.Should().Be(within.Runs - 1, "the engine's apply, the one run an install adds to what a plan reads, never started");
    }

    [Fact]
    public async Task The_cap_is_checked_again_inside_the_transaction_over_the_counts_it_makes_there()
    {
        var (tenant, _, type) = await RunningAsync();
        await SeedAsync(_callers, tenant, type, Entries(DataStep.MaxEntriesPerUpgrade + 1, () => Entry("t")));

        var (outcome, _) = await DirectAsync(tenant, [DefaultStep(type, "Level")], planned => planned, [type], TimeSpan.FromSeconds(30));

        outcome.Errors.Should().ContainSingle().Which.Should().Contain($"{DataStep.MaxEntriesPerUpgrade + 1} entries").And.Contain("Nothing was applied");
        outcome.Entries.Should().Be(0);
    }

    [Fact]
    public async Task Only_the_installing_tenants_entries_change()
    {
        var (tenant, client, type) = await RunningAsync();
        var other = await _callers.TenantAsync();
        var otherClient = await _callers.SuperAdminAsync(other);
        await InstallAsync(otherClient, Pack("1.0.0", type, ["Title", "OldName", "Level"]));
        await SeedAsync(_callers, tenant, type, Entries(2, () => Entry("mine", ("OldName", "x"))));
        await SeedAsync(_callers, other, type, Entries(3, () => Entry("theirs", ("OldName", "x"))));
        var theirs = await SnapshotAsync(_callers, other, type);
        var next = Pack("1.1.0", type, ["Title", "Level", "Moved"], Rename("move", type, "OldName", "Moved"));

        var (response, body) = await PlanThenUpgradeAsync(client, next, allowDestructive: true);

        response.StatusCode.Should().Be(HttpStatusCode.OK, body.ToString());
        (await EntryListAsync(_callers, tenant, type)).Should().HaveCount(2).And.OnlyContain(e => Held(e, "Moved") == "x" && !e.Data.ContainsKey("OldName"));
        (await SnapshotAsync(_callers, other, type)).Should().Be(theirs, "the other tenant's entries, record and audit entries are as they were");
        (await StreamVersionsAsync(_callers, other, type)).Should().Equal(0, 0, 0);
        (await EntryListAsync(_callers, other, type)).Should().HaveCount(3).And.OnlyContain(e => Held(e, "OldName") == "x");
    }

    [Fact]
    public async Task A_field_change_running_on_the_type_answers_409_and_writes_nothing()
    {
        var (tenant, client, type) = await RunningAsync();
        await SeedAsync(_callers, tenant, type, Entries(2, () => Entry("t")));
        var next = Pack("1.1.0", type, ["Title", "OldName", "Level"], Default("set-level", type, "Level", "low"));
        var token = TokenOf(await PlanTokenBodyAsync(client, next));
        await _callers.StoreInTenantAsync(tenant, new FieldChange
        {
            Id = Guid.NewGuid(), ContentType = type, Field = "Title", Kind = FieldChangeKind.Recompute, State = FieldChangeState.Running,
        });
        var before = await SnapshotAsync(_callers, tenant, type, audit: false);

        var (response, body) = await UpgradeAsync(client, next, token);

        response.StatusCode.Should().Be(HttpStatusCode.Conflict, body.ToString());
        body.ToString().Should().Contain("field change running");
        (await SnapshotAsync(_callers, tenant, type, audit: false)).Should().Be(before);
        (await StreamVersionsAsync(_callers, tenant, type)).Should().Equal(0, 0);
        (await AuditAsync(_callers, tenant, "package.upgraded")).Should().BeEmpty();
    }

    [Fact]
    public async Task An_upgrade_with_no_step_writes_no_entry_and_records_no_step_counts()
    {
        var (tenant, client, type) = await RunningAsync();
        await SeedAsync(_callers, tenant, type, Entries(2, () => Entry("t", ("OldName", "x"))));
        var entries = await EntriesAsync(_callers, tenant, type);
        var next = Pack("1.1.0", type, ["Title", "OldName", "Level", "Extra"]);

        var (response, body) = await PlanThenUpgradeAsync(client, next);

        response.StatusCode.Should().Be(HttpStatusCode.OK, body.ToString());
        PackageOf(body).TryGetProperty("dataSteps", out _).Should().BeFalse();
        (await EntriesAsync(_callers, tenant, type)).Should().Be(entries);
        (await StreamVersionsAsync(_callers, tenant, type)).Should().Equal(0, 0);
        var upgraded = (await AuditAsync(_callers, tenant, "package.upgraded")).Should().ContainSingle().Subject;
        upgraded.Metadata!.Keys.Should().NotContain("dataSteps").And.NotContain("entriesChanged");
    }

    [Fact]
    public async Task An_upgrade_whose_listed_step_fails_the_checks_is_refused_on_install_and_writes_nothing()
    {
        var (tenant, client, type) = await RunningAsync();
        await SeedAsync(_callers, tenant, type, Entries(2, () => Entry("t")));
        var next = Pack("1.1.0", type, ["Title", "OldName", "Level", "Extra"], Default("set-missing", type, "Missing", "x"));
        var before = await SnapshotAsync(_callers, tenant, type, audit: false);

        var (response, body) = await UpgradeAsync(client, next, new string('0', 64));

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest, body.ToString());
        ErrorsOf(body).Should().ContainSingle().Which.Should().Contain("'set-missing'").And.Contain("'Missing' is not a field");
        (await SnapshotAsync(_callers, tenant, type, audit: false)).Should().Be(before);
        (await StreamVersionsAsync(_callers, tenant, type)).Should().Equal(0, 0);
        (await AuditAsync(_callers, tenant, "config.refused")).Should().ContainSingle().Which.Metadata!["status"].ToString().Should().Be("400");
    }

    [Fact]
    public async Task A_rename_keeps_the_old_name_masked_in_history_once_the_new_field_is_raised_above_Public()
    {
        const string marker = "zephyrium-package-value";
        var (tenant, client, type) = await RunningAsync();
        var created = await client.PostAsJsonAsync("/api/contents", new { contentType = type, data = Entry("first", ("OldName", marker)) }, Ct);
        created.StatusCode.Should().Be(HttpStatusCode.OK, await created.Content.ReadAsStringAsync(Ct));
        var id = (await created.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("id").GetGuid();
        var next = Pack("1.1.0", type, ["Title", "Level", "Moved"], Rename("move", type, "OldName", "Moved"));
        var (upgraded, body) = await PlanThenUpgradeAsync(client, next, allowDestructive: true);
        upgraded.StatusCode.Should().Be(HttpStatusCode.OK, body.ToString());
        var definition = (await _callers.InTenantAsync(tenant, s => s.Query<ContentTypeDefinition>().ToListAsync(Ct)))!
            .Single(d => string.Equals(d.Name, type, StringComparison.OrdinalIgnoreCase));
        definition.Fields.Single(f => f.Name == "Moved").Sensitivity = SensitivityLevel.Hidden;
        await _callers.StoreInTenantAsync(tenant, definition);
        var role = new Role
        {
            Id = Guid.NewGuid(), Name = $"cfg-reader-{Guid.NewGuid():n}", TenantSlug = tenant,
            Permissions = [new ContentTypePermission { ContentTypeSlug = type, Read = new PermissionRule { Enabled = true } }],
        };
        await _callers.StoreInTenantAsync(null, role);
        var reader = await _callers.ClientAsync(tenant, [], [role.Id]);

        var seen = await reader.GetAsync($"/api/contents/{id}/history", Ct);
        var control = await client.GetAsync($"/api/contents/{id}/history", Ct);

        control.StatusCode.Should().Be(HttpStatusCode.OK);
        (await control.Content.ReadAsStringAsync(Ct)).Should().Contain(marker, "the control: a caller who may see the field reads the older version");
        seen.StatusCode.Should().Be(HttpStatusCode.OK, await seen.Content.ReadAsStringAsync(Ct));
        var text = await seen.Content.ReadAsStringAsync(Ct);
        text.Should().Contain("\"Title\"", "the control: the history is not empty");
        text.Should().NotContain(marker, "the older version holds the value under OldName, which the type no longer declares");
    }

    [Fact]
    public async Task A_rename_with_no_entry_holding_a_value_still_records_the_old_name_as_a_completed_rename()
    {
        var (tenant, client, type) = await RunningAsync();
        var next = Pack("1.1.0", type, ["Title", "Level", "Moved"], Rename("move", type, "OldName", "Moved"), Default("set-level", type, "Level", "low"));

        var (response, body) = await PlanThenUpgradeAsync(client, next, allowDestructive: true);

        response.StatusCode.Should().Be(HttpStatusCode.OK, body.ToString());
        var changes = (await _callers.InTenantAsync(tenant, s => s.Query<FieldChange>().ToListAsync(Ct)))!;
        var rename = changes.Should().ContainSingle("only the rename is recorded, not the default").Subject;
        (rename.Kind, rename.State, rename.Field, rename.NewName).Should().Be((FieldChangeKind.Rename, FieldChangeState.Completed, "OldName", "Moved"));
        string.Equals(rename.ContentType, type, StringComparison.OrdinalIgnoreCase).Should().BeTrue();
        (await _callers.InTenantAsync(tenant, async s => (await FieldLineage.LoadAsync(s, type, Ct)).FormerNamesOf("Moved")))
            .Should().BeEquivalentTo(["OldName"]);
    }

    /// <summary>
    /// Runs <see cref="DataStepRun"/> over the tenant in a transaction that is rolled back, so what it did is what
    /// it answers. <paramref name="planned"/> turns the counts read in that transaction into the ones the run is
    /// told the plan carried.
    /// </summary>
    private async Task<(DataStepOutcome Outcome, int Changed)> DirectAsync(
        string tenant, DataStep[] steps, Func<List<UpgradeDataStep>, List<UpgradeDataStep>> planned, string[] locked, TimeSpan budget)
    {
        using var scope = _fixture.Services.CreateScope();
        scope.ServiceProvider.GetRequiredService<TenantContext>().Slug = tenant;
        var names = locked.Select(barakoCMS.Core.ContentTypeName.Normalize).ToHashSet(StringComparer.Ordinal);
        return await scope.ServiceProvider.GetRequiredService<IContentBatchRunner>().RunAsync(async (sp, token) =>
        {
            var session = sp.GetRequiredService<IDocumentSession>();
            var carried = planned(await DataStepCounts.CountAsync(session, steps, token));
            var outcome = await DataStepRun.RunAsync(sp, session, steps, carried, names, Guid.Empty, budget, token);
            await session.SaveChangesAsync(token);
            return new ContentBatchOutcome<(DataStepOutcome, int)>((outcome, outcome.Entries), Commit: false);
        }, Ct);
    }
}
