using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using barakoCMS.Core.Validation;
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

    /// <summary>A tenant that runs 1.0.0 with a type of Title, Level and Moved, two entries holding OldName, and the 1.1.0 that renames it. The type is the same in both files.</summary>
    private async Task<(string Tenant, HttpClient Client, string Type, object Next)> UnchangedTypeAsync()
    {
        var tenant = await _callers.TenantAsync();
        var client = await _callers.SuperAdminAsync(tenant);
        var type = TestNames.Compact("post");
        await InstallAsync(client, Pack("1.0.0", type, ["Title", "Level", "Moved"]));
        await SeedAsync(_callers, tenant, type, Entry("one", ("OldName", SecretValue)), Entry("two", ("OldName", SecretValue)));
        return (tenant, client, type, Pack("1.1.0", type, ["Title", "Level", "Moved"], Rename("move", type, "OldName", "Moved")));
    }

    private const string SecretValue = "live-value-31c7a5";

    private async Task EditLiveTypeAsync(string tenant, string type, Action<ContentTypeDefinition> edit)
    {
        var definition = (await _callers.InTenantAsync(tenant, s => s.Query<ContentTypeDefinition>().ToListAsync(Ct)))!
            .Single(d => string.Equals(d.Name, type, StringComparison.OrdinalIgnoreCase));
        edit(definition);
        await _callers.StoreInTenantAsync(tenant, definition);
    }

    [Fact]
    public async Task A_rename_from_a_field_the_tenants_own_type_still_declares_is_refused_and_the_plan_says_so()
    {
        var (_, controlClient, _, controlNext) = await UnchangedTypeAsync();
        var (tenant, client, type, next) = await UnchangedTypeAsync();
        await EditLiveTypeAsync(tenant, type, d => d.Fields.Add(new FieldDefinition { Name = "OldName", DisplayName = "OldName", Type = "string", Sensitivity = SensitivityLevel.Hidden }));
        var before = await SnapshotAsync(_callers, tenant, type, audit: false);

        var (controlResponse, controlBody) = await PlanThenUpgradeAsync(controlClient, controlNext);
        var plan = await PlanUpgradeAsync(client, next);
        var (response, body) = await UpgradeAsync(client, next, TokenOf(plan));

        controlResponse.StatusCode.Should().Be(HttpStatusCode.OK, "the control: the same file on a tenant that left the type alone installs " + controlBody);
        NotesOf(plan).Should().Contain(n => n.Contains("'move'") && n.Contains("'OldName' is still a field") && n.Contains("An install of this plan is refused"));
        response.StatusCode.Should().Be(HttpStatusCode.Conflict, body.ToString());
        ErrorsOf(body).Should().Contain(e => e.Contains("'move'") && e.Contains("Nothing was applied"));
        body.ToString().Should().NotContain(SecretValue);
        (await SnapshotAsync(_callers, tenant, type, audit: false)).Should().Be(before);
        (await StreamVersionsAsync(_callers, tenant, type)).Should().Equal(0, 0);
        (await AuditTextAsync(_callers, tenant)).Should().NotContain(SecretValue);
    }

    [Fact]
    public async Task A_rename_onto_a_field_the_tenants_own_type_holds_as_a_token_is_refused()
    {
        var (tenant, client, type, next) = await UnchangedTypeAsync();
        NotesOf(await PlanUpgradeAsync(client, next)).Should().NotContain(n => n.Contains("An install of this plan is refused"), "the control: before the edit nothing is in the way");
        await EditLiveTypeAsync(tenant, type, d => d.Fields.Single(f => f.Name == "Moved").Type = TokenFields.TypeName);
        var before = await SnapshotAsync(_callers, tenant, type, audit: false);

        var plan = await PlanUpgradeAsync(client, next);
        var (response, body) = await UpgradeAsync(client, next, TokenOf(plan));

        NotesOf(plan).Should().Contain(n => n.Contains("'move'") && n.Contains("'Moved' holds a token") && n.Contains("An install of this plan is refused"));
        response.StatusCode.Should().Be(HttpStatusCode.Conflict, body.ToString());
        ErrorsOf(body).Should().Contain(e => e.Contains("'move'") && e.Contains("holds a token"));
        body.ToString().Should().NotContain(SecretValue);
        (await SnapshotAsync(_callers, tenant, type, audit: false)).Should().Be(before);
        (await EntryListAsync(_callers, tenant, type)).Should().HaveCount(2).And.OnlyContain(e => Held(e, "OldName") == SecretValue);
        (await StreamVersionsAsync(_callers, tenant, type)).Should().Equal(0, 0);
    }

    [Fact]
    public async Task A_step_run_again_over_what_it_wrote_writes_no_entry_twice()
    {
        var (tenant, _, type) = await RunningAsync();
        await SeedAsync(_callers, tenant, type, Entries(3, () => Entry("t")));

        var (outcomes, versions) = await RunsAsync(tenant, [DefaultStep(type, "Level")], planned => planned, [type], TimeSpan.FromSeconds(30), runs: 2);

        outcomes.Select(o => o.Errors.Count).Should().Equal(0, 0);
        outcomes.Select(o => o.Entries).Should().Equal(3, 0); // the second run finds no entry that still needs the step
        versions.Should().Equal(1L, 1L, 1L); // each entry was written once
    }

    [Fact]
    public async Task A_rename_then_a_default_on_the_field_it_renamed_to_run_in_one_upgrade()
    {
        var (tenant, client, type) = await RunningAsync();
        await SeedAsync(_callers, tenant, type,
            Entry("one", ("OldName", "a")), Entry("two", ("Level", "keep")), Entry("three"), Entry("four", ("OldName", "b"), ("Level", "x")));
        var next = Pack("1.1.0", type, ["Title", "Level"], Rename("move", type, "OldName", "Level"), Default("set-level", type, "Level", "low"));

        var plan = await PlanUpgradeAsync(client, next);
        var (response, body) = await PlanThenUpgradeAsync(client, next, allowDestructive: true);

        StepsOf(plan).Select(s => s.GetProperty("entries").GetInt32()).Should().Equal(2, 2); // each step is counted before the one ahead of it runs
        response.StatusCode.Should().Be(HttpStatusCode.OK, body.ToString());
        var entries = (await EntryListAsync(_callers, tenant, type)).ToDictionary(e => Held(e, "Title")!);
        (Held(entries["one"], "Level"), Held(entries["two"], "Level"), Held(entries["three"], "Level"), Held(entries["four"], "Level"))
            .Should().Be(("a", "keep", "low", "x"));
        entries.Values.Should().OnlyContain(e => !e.Data.ContainsKey("OldName"));
        (await AuditAsync(_callers, tenant, "package.upgraded")).Should().ContainSingle()
            .Which.Metadata!["entriesChanged"].ToString().Should().Be("3", "the default found one entry the rename had left without a value");
    }

    [Fact]
    public async Task A_step_that_names_no_field_an_earlier_step_wrote_must_rewrite_exactly_what_was_counted()
    {
        var (tenant, _, type) = await RunningAsync();
        await SeedAsync(_callers, tenant, type, Entries(2, () => Entry("t")));
        var steps = new[] { DefaultStep(type, "Level", "first"), DefaultStep(type, "OldName", "second") };

        var (outcome, _) = await DirectAsync(tenant, steps, planned => { planned[1].Entries++; return planned; }, [type], TimeSpan.FromSeconds(30));

        outcome.Errors.Should().ContainSingle().Which.Should().Contain("'second'").And.Contain("Plan again");
        DataStepRun.DependsOnEarlier(steps, 1).Should().BeFalse();
        DataStepRun.DependsOnEarlier([steps[0], DefaultStep(type, "Level", "again")], 1).Should().BeTrue();
    }

    [Fact]
    public async Task A_step_on_a_type_the_file_leaves_as_it_is_waits_for_a_concurrent_PUT_and_does_not_overwrite_it()
    {
        var (tenant, client, type) = await RunningAsync();
        var created = await client.PostAsJsonAsync("/api/contents", new { contentType = type, data = Entry("first") }, Ct);
        created.StatusCode.Should().Be(HttpStatusCode.OK, await created.Content.ReadAsStringAsync(Ct));
        var id = (await created.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("id").GetGuid();
        var next = Pack("1.1.0", type, ["Title", "OldName", "Level"], Default("set-level", type, "Level", "low"));
        var token = TokenOf(await PlanTokenBodyAsync(client, next));
        Task<HttpResponseMessage>? put = null;
        var doneWhileLocked = true;

        // The step has its type's lock and has read nothing yet. A PUT sent now has to wait for the commit.
        DataStepRun.BeforeStepForTests = async (_, _) =>
        {
            put = client.PutAsJsonAsync($"/api/contents/{id}", new { data = Entry("edited", ("Level", "mine")) }, Ct);
            await Task.Delay(TimeSpan.FromSeconds(2), Ct);
            doneWhileLocked = put.IsCompleted;
        };
        HttpResponseMessage upgraded;
        JsonElement body;
        try
        {
            (upgraded, body) = await UpgradeAsync(client, next, token);
        }
        finally
        {
            DataStepRun.BeforeStepForTests = null;
        }

        upgraded.StatusCode.Should().Be(HttpStatusCode.OK, body.ToString());
        doneWhileLocked.Should().BeFalse("the upgrade holds the type's exclusive lock until it commits");
        var saved = await put!;
        saved.StatusCode.Should().Be(HttpStatusCode.OK, await saved.Content.ReadAsStringAsync(Ct));
        var entry = (await EntryListAsync(_callers, tenant, type)).Single();
        (Held(entry, "Title"), Held(entry, "Level")).Should().Be(("edited", "mine"), "the PUT came after the step and kept its own data");
        var events = (await EventTypesAsync(tenant, id)).ToList();
        events.Should().Contain([typeof(ContentFieldChanged), typeof(ContentUpdated)]);
        events.IndexOf(typeof(ContentFieldChanged)).Should().BeLessThan(events.IndexOf(typeof(ContentUpdated)), "the step's write is the older one");
    }

    [Fact]
    public async Task An_upgrade_gives_the_migrated_entries_the_data_a_fresh_install_of_the_new_file_holds()
    {
        var (tenant, client, type) = await RunningAsync();
        await SeedAsync(_callers, tenant, type, Entry("one", ("OldName", "a")), Entry("two", ("OldName", "b"), ("Level", "x")), Entry("three"));
        var next = Pack("1.1.0", type, ["Title", "Level", "Moved"], Rename("move", type, "OldName", "Moved"), Default("set-level", type, "Level", "low"));
        var (upgraded, body) = await PlanThenUpgradeAsync(client, next, allowDestructive: true);
        upgraded.StatusCode.Should().Be(HttpStatusCode.OK, body.ToString());
        var fresh = await _callers.TenantAsync();
        var freshClient = await _callers.SuperAdminAsync(fresh);
        await InstallAsync(freshClient, next);
        await SeedAsync(_callers, fresh, type,
            Entry("one", ("Moved", "a"), ("Level", "low")), Entry("two", ("Moved", "b"), ("Level", "x")), Entry("three", ("Level", "low")));

        static string Shape(IEnumerable<Content> entries) =>
            JsonSerializer.Serialize(entries.OrderBy(e => Held(e, "Title")).Select(e => new { e.ContentType, e.Status, Data = e.Data.OrderBy(d => d.Key, StringComparer.Ordinal).ToDictionary(d => d.Key, d => d.Value?.ToString()) }));

        Shape(await EntryListAsync(_callers, tenant, type)).Should().Be(Shape(await EntryListAsync(_callers, fresh, type)));
        (await TypesAsync(_callers, tenant)).Should().Be(await TypesAsync(_callers, fresh));
        var (migratedRow, freshRow) = (await RowAsync(_callers, tenant), await RowAsync(_callers, fresh));
        (migratedRow!.Version, migratedRow.Hash).Should().Be((freshRow!.Version, freshRow.Hash));
    }

    [Fact]
    public async Task An_entry_a_uniqueness_rule_of_the_type_refuses_answers_409_with_the_step_id_and_no_value()
    {
        const string shared = "duplicate-9f2c41";
        var (tenant, client, type) = await RunningAsync();
        var (rule, ruleBody) = await PlanThenUpgradeAsync(client, PackUnique("1.0.1", type, "OldName", ["Title", "OldName", "Level"]));
        rule.StatusCode.Should().Be(HttpStatusCode.OK, ruleBody.ToString());
        await SeedAsync(_callers, tenant, type, Entry("one", ("OldName", shared)), Entry("two", ("OldName", shared)));
        var next = PackUnique("1.1.0", type, "OldName", ["Title", "OldName", "Level"], Default("set-level", type, "Level", "low"));
        var token = TokenOf(await PlanTokenBodyAsync(client, next));
        var before = await SnapshotAsync(_callers, tenant, type, audit: false);

        var (response, body) = await UpgradeAsync(client, next, token);

        response.StatusCode.Should().Be(HttpStatusCode.Conflict, body.ToString());
        ErrorsOf(body).Should().ContainSingle().Which.Should().Contain("'set-level'").And.Contain("uniqueness rule");
        body.ToString().Should().NotContain(shared);
        (await SnapshotAsync(_callers, tenant, type, audit: false)).Should().Be(before);
        (await StreamVersionsAsync(_callers, tenant, type)).Should().Equal(0, 0);
        (await AuditTextAsync(_callers, tenant)).Should().NotContain(shared);
    }

    [Fact]
    public async Task The_time_budget_is_checked_before_each_entry_and_not_only_between_batches()
    {
        var (tenant, _, type) = await RunningAsync();
        await SeedAsync(_callers, tenant, type, Entries(3, () => Entry("t")));
        var slow = true;
        DataStepRun.BeforeEntryForTests = async (_, _) =>
        {
            if (slow)
            {
                slow = false;
                await Task.Delay(TimeSpan.FromSeconds(2.5), Ct);
            }
        };

        try
        {
            var (outcome, _) = await DirectAsync(tenant, [DefaultStep(type, "Level")], planned => planned, [type], TimeSpan.FromSeconds(2));

            outcome.Errors.Should().ContainSingle().Which.Should().Contain("ran past 30 seconds").And.Contain("after 0 entries", "the first entry of a batch of three is where the time ran out");
        }
        finally
        {
            DataStepRun.BeforeEntryForTests = null;
        }
    }

    [Fact]
    public async Task A_rename_writes_the_name_the_type_declares_when_the_file_spells_it_in_another_case()
    {
        var (tenant, client, type) = await RunningAsync();
        await SeedAsync(_callers, tenant, type, Entry("one", ("OldName", "a")));
        var next = Pack("1.1.0", type, ["Title", "Level", "Moved"], Rename("move", type, "OldName", "moved"));

        var (response, body) = await PlanThenUpgradeAsync(client, next, allowDestructive: true);

        response.StatusCode.Should().Be(HttpStatusCode.OK, body.ToString());
        (await EntryListAsync(_callers, tenant, type)).Single().Data.Keys.Should().BeEquivalentTo("Title", "Moved");
    }

    /// <summary>
    /// Runs <see cref="DataStepRun"/> over the tenant in a transaction that is rolled back, so what it did is what
    /// it answers. <paramref name="planned"/> turns the counts read in that transaction into the ones the run is
    /// told the plan carried. <paramref name="applied"/> is the part of <paramref name="locked"/> the config
    /// provider checked for a field change running, all of it when not given.
    /// </summary>
    private async Task<(DataStepOutcome Outcome, int Changed)> DirectAsync(
        string tenant, DataStep[] steps, Func<List<UpgradeDataStep>, List<UpgradeDataStep>> planned, string[] locked, TimeSpan budget,
        string[]? applied = null)
    {
        var (outcomes, _) = await RunsAsync(tenant, steps, planned, locked, budget, 1, applied);
        return (outcomes[0], outcomes[0].Entries);
    }

    /// <summary>The same, run <paramref name="runs"/> times in one transaction, with the event count of each entry of the first step's type at the end.</summary>
    private async Task<(List<DataStepOutcome> Outcomes, List<long> Versions)> RunsAsync(
        string tenant, DataStep[] steps, Func<List<UpgradeDataStep>, List<UpgradeDataStep>> planned, string[] locked, TimeSpan budget,
        int runs, string[]? applied = null)
    {
        using var scope = _fixture.Services.CreateScope();
        scope.ServiceProvider.GetRequiredService<TenantContext>().Slug = tenant;
        var names = locked.Select(barakoCMS.Core.ContentTypeName.Normalize).ToHashSet(StringComparer.Ordinal);
        var checkedByProvider = (applied ?? locked).Select(barakoCMS.Core.ContentTypeName.Normalize).ToHashSet(StringComparer.Ordinal);
        return await scope.ServiceProvider.GetRequiredService<IContentBatchRunner>().RunAsync(async (sp, token) =>
        {
            var session = sp.GetRequiredService<IDocumentSession>();
            var outcomes = new List<DataStepOutcome>();
            for (var i = 0; i < runs; i++)
            {
                var carried = planned(await DataStepCounts.CountAsync(session, steps, token));
                outcomes.Add(await DataStepRun.RunAsync(sp, session, steps, carried, names, checkedByProvider, Guid.Empty, budget, token));
                await session.SaveChangesAsync(token);
            }

            var versions = new List<long>();
            foreach (var entry in await session.Query<Content>().Where(c => c.ContentType == steps[0].Type).OrderBy(c => c.Id).ToListAsync(token))
            {
                versions.Add((await session.Events.FetchStreamStateAsync(entry.Id, token))?.Version ?? 0);
            }

            return new ContentBatchOutcome<(List<DataStepOutcome>, List<long>)>((outcomes, versions), Commit: false);
        }, Ct);
    }
}
