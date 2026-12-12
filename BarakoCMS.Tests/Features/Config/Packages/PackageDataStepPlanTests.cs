using System.Net;
using System.Text.Json;
using barakoCMS.Models;
using FluentAssertions;
using Marten;
using static BarakoCMS.Tests.Features.Config.ConfigCallers;
using static BarakoCMS.Tests.Features.Config.Packages.PackageCalls;
using static BarakoCMS.Tests.Features.Config.Packages.PackageDataStepCalls;
using static BarakoCMS.Tests.Features.Config.Packages.PackageUpgradeCalls;
using static BarakoCMS.Tests.Features.Config.Packages.PackageUpgradeInstallCalls;

namespace BarakoCMS.Tests.Features.Config.Packages;

/// <summary>
/// The plan of an upgrade lists the data steps the new file holds and the installed one does not, with how
/// many of the tenant's entries each would change. It reads counts and writes nothing (#1204).
/// </summary>
[Collection("Integration1")]
public class PackageDataStepPlanTests
{
    private readonly ConfigCallers _callers;

    public PackageDataStepPlanTests(IntegrationTestFixture fixture) => _callers = new ConfigCallers(fixture);

    private async Task<(string Tenant, HttpClient Client)> NewTenantAsync()
    {
        var tenant = await _callers.TenantAsync();
        return (tenant, await _callers.SuperAdminAsync(tenant));
    }

    private static async Task InstallAsync(HttpClient client, object document)
    {
        var (response, body) = await PlanThenInstallAsync(client, document);
        response.StatusCode.Should().Be(HttpStatusCode.OK, body.ToString());
    }

    /// <summary>A tenant that runs 1.0.0 (a type with Title and Level) and the type's name.</summary>
    private async Task<(string Tenant, HttpClient Client, string Type)> RunningAsync(Func<string, object[]>? firstSteps = null)
    {
        var (tenant, client) = await NewTenantAsync();
        var type = TestNames.Compact("post");
        await InstallAsync(client, Pack("1.0.0", type, ["Title", "Level"], firstSteps?.Invoke(type) ?? []));
        return (tenant, client, type);
    }

    private static Dictionary<string, object> Data(string key, object? value) => new() { ["Title"] = "t", [key] = value! };

    [Fact]
    public async Task The_upgrade_plan_lists_the_steps_the_new_file_has_and_the_installed_one_did_not_in_file_order()
    {
        var (tenant, client, type) = await RunningAsync();
        await SeedAsync(_callers, tenant, type, Entries(2, () => new() { ["Title"] = "t" }));
        var next = Pack("1.1.0", type, ["Title", "Level", "Extra"],
            Default("zz-default", type, "Title", "untitled"), Rename("aa-rename", type, "OldName", "Extra"), Default("mm-default", type, "Extra", "low"));

        var body = await PlanUpgradeAsync(client, next);

        var steps = StepsOf(body);
        steps.Should().NotBeEmpty();
        steps.Select(s => s.GetProperty("id").GetString()).Should().Equal("zz-default", "aa-rename", "mm-default");
        steps.Select(s => s.GetProperty("kind").GetString()).Should().Equal("setDefault", "renameField", "setDefault");
        steps.Should().OnlyContain(s => s.GetProperty("type").GetString() == type);
        Names(steps[0]).Should().Equal("entries", "field", "id", "kind", "skipped", "summary", "total", "type");
        Names(steps[1]).Should().Equal("entries", "from", "id", "kind", "skipped", "summary", "to", "total", "type");
        steps[1].GetProperty("from").GetString().Should().Be("OldName");
        steps[1].GetProperty("to").GetString().Should().Be("Extra");
        steps[2].GetProperty("field").GetString().Should().Be("Extra");
        steps.Select(s => s.GetProperty("total").GetInt32()).Should().OnlyContain(n => n == 2);
        PackageOf(body).GetProperty("dataSteps").GetInt32().Should().Be(3);
        TokenOf(body).Should().MatchRegex("^[0-9a-f]{64}$");
    }

    [Fact]
    public async Task A_step_both_files_hold_is_not_listed()
    {
        var (_, client, type) = await RunningAsync(type => [Default("shared-default", type, "Level", "low")]);
        var next = Pack("1.1.0", type, ["Title", "Level", "Extra"],
            Default("shared-default", type, "Level", "low"), Default("new-default", type, "Extra", "x"));

        var body = await PlanUpgradeAsync(client, next);

        var steps = StepsOf(body);
        steps.Should().ContainSingle("the new file's other step is listed").Which.GetProperty("id").GetString().Should().Be("new-default");
        PackageOf(body).GetProperty("dataSteps").GetInt32().Should().Be(2, "the file declares both, and the plan lists one");
    }

    [Fact]
    public async Task A_plan_whose_steps_the_installed_file_all_holds_lists_none_and_says_it_considered_them()
    {
        var (_, client, type) = await RunningAsync(type => [Default("shared-default", type, "Level", "low")]);
        var next = Pack("1.1.0", type, ["Title", "Level", "Extra"], Default("shared-default", type, "Level", "low"));

        var body = await PlanUpgradeAsync(client, next);

        UpgradeOf(body).TryGetProperty("dataSteps", out var steps).Should().BeTrue();
        steps.GetArrayLength().Should().Be(0);
    }

    [Fact]
    public async Task A_rename_counts_the_entries_that_hold_the_old_value_and_those_whose_new_name_already_holds_one()
    {
        var (tenant, client) = await NewTenantAsync();
        var type = TestNames.Compact("post");
        await InstallAsync(client, Pack("1.0.0", type, ["Title", "OldName"]));
        var next = Pack("1.1.0", type, ["Title", "NewName"], Rename("rename-name", type, "OldName", "NewName"));
        await SeedAsync(_callers, tenant, type,
            Data("OldName", "a"),
            Data("oldname", "b"),
            Data("OldName", "c"),
            new() { ["Title"] = "d", ["OldName"] = "d", ["NewName"] = "kept" },
            Data("NewName", "e"),
            new() { ["Title"] = "f" },
            Data("OldName", null),
            Data("NewName", "g"));

        var body = await PlanUpgradeAsync(client, next);

        var step = StepsOf(body).Should().ContainSingle().Subject;
        step.GetProperty("entries").GetInt32().Should().Be(4, "four entries hold a value under the old name, whatever its case, and a null is none");
        step.GetProperty("skipped").GetInt32().Should().Be(1, "one of them already holds a value under the new name");
        step.GetProperty("total").GetInt32().Should().Be(8);
        step.GetProperty("summary").GetString().Should().Contain("4 of 8 entries").And.Contain("1 already hold a value in 'NewName'");
        ChangesIn(body).Should().Contain($"contentTypes/{type} destructive", "the step does not lift the consent the removed field needs");
    }

    [Fact]
    public async Task A_default_counts_the_entries_with_no_value_or_a_null_and_not_those_with_an_empty_string()
    {
        var (tenant, client, type) = await RunningAsync();
        await SeedAsync(_callers, tenant, type,
            new() { ["Title"] = "none-a" },
            new() { ["Title"] = "none-b" },
            Data("Level", null),
            Data("Level", string.Empty),
            Data("Level", "high"),
            Data("level", "high"),
            Data("Level", "low"));
        var next = Pack("1.1.0", type, ["Title", "Level"], Default("set-level", type, "Level", "low"));

        var body = await PlanUpgradeAsync(client, next);

        var step = StepsOf(body).Should().ContainSingle().Subject;
        step.GetProperty("entries").GetInt32().Should().Be(3, "two with no key and one null, and not the empty string");
        step.GetProperty("skipped").GetInt32().Should().Be(0);
        step.GetProperty("total").GetInt32().Should().Be(7);
        step.GetProperty("summary").GetString().Should().Contain("3 of 7 entries");
    }

    [Fact]
    public async Task A_step_on_a_type_with_no_entries_is_listed_with_zero()
    {
        var (_, client, type) = await RunningAsync();
        var next = Pack("1.1.0", type, ["Title", "Level", "Extra"], Default("set-level", type, "Level", "low"), Rename("rename-old", type, "Old", "Extra"));

        var body = await PlanUpgradeAsync(client, next);

        var steps = StepsOf(body);
        steps.Should().HaveCount(2);
        steps.Should().OnlyContain(s => s.GetProperty("entries").GetInt32() == 0 && s.GetProperty("total").GetInt32() == 0 && s.GetProperty("skipped").GetInt32() == 0);
        steps.Should().OnlyContain(s => s.GetProperty("summary").GetString()!.Contains("has no entries"));
    }

    [Fact]
    public async Task The_counts_read_only_this_tenants_entries()
    {
        var type = TestNames.Compact("post");
        var (tenantOne, one) = await NewTenantAsync();
        var (tenantTwo, two) = await NewTenantAsync();
        await InstallAsync(one, Pack("1.0.0", type, ["Title", "OldName"]));
        await InstallAsync(two, Pack("1.0.0", type, ["Title", "OldName"]));
        await SeedAsync(_callers, tenantOne, type, Entries(2, () => new() { ["Title"] = "one", ["OldName"] = "x" }));
        await SeedAsync(_callers, tenantTwo, type, Entries(5, () => new() { ["Title"] = "two", ["OldName"] = "x" }));
        await SeedAsync(_callers, null, type, Entries(9, () => new() { ["Title"] = "default", ["OldName"] = "x" }));
        var next = Pack("1.1.0", type, ["Title", "NewName", "Level"], Rename("rename-name", type, "OldName", "NewName"), Default("set-level", type, "Level", "low"));

        var first = StepsOf(await PlanUpgradeAsync(one, next));
        var second = StepsOf(await PlanUpgradeAsync(two, next));

        first.Should().HaveCount(2);
        second.Should().HaveCount(2);
        first.Select(s => (s.GetProperty("entries").GetInt32(), s.GetProperty("skipped").GetInt32(), s.GetProperty("total").GetInt32()))
            .Should().Equal((2, 0, 2), (2, 0, 2));
        second.Select(s => (s.GetProperty("entries").GetInt32(), s.GetProperty("skipped").GetInt32(), s.GetProperty("total").GetInt32()))
            .Should().Equal((5, 0, 5), (5, 0, 5));
    }

    [Fact]
    public async Task The_token_changes_when_the_number_of_entries_a_step_would_change_changes()
    {
        var (tenant, client, type) = await RunningAsync();
        await SeedAsync(_callers, tenant, type, Entries(2, () => new() { ["Title"] = "t" }));
        var next = Pack("1.1.0", type, ["Title", "Level"], Default("set-level", type, "Level", "low"));

        var before = TokenOf(await PlanUpgradeAsync(client, next));
        var again = TokenOf(await PlanUpgradeAsync(client, next));
        await SeedAsync(_callers, tenant, type, new Dictionary<string, object> { ["Title"] = "later" });
        var after = await PlanUpgradeAsync(client, next);

        again.Should().Be(before, "the control: nothing changed, so the token did not");
        StepsOf(after).Single().GetProperty("entries").GetInt32().Should().Be(3);
        TokenOf(after).Should().NotBe(before);
    }

    [Fact]
    public async Task The_token_changes_when_an_entry_is_changed_so_that_the_step_would_change_one_less_and_the_total_stays()
    {
        var (tenant, client, type) = await RunningAsync();
        await SeedAsync(_callers, tenant, type, Entries(3, () => new() { ["Title"] = "t" }));
        var next = Pack("1.1.0", type, ["Title", "Level"], Default("set-level", type, "Level", "low"));
        var before = await PlanUpgradeAsync(client, next);
        var held = (await _callers.InTenantAsync(tenant, s => s.Query<Content>().Where(c => c.ContentType == type).ToListAsync(Ct)))!.First();
        held.Data["Level"] = "high";
        await _callers.StoreInTenantAsync(tenant, held);

        var after = await PlanUpgradeAsync(client, next);

        (StepsOf(before).Single().GetProperty("entries").GetInt32(), StepsOf(before).Single().GetProperty("total").GetInt32()).Should().Be((3, 3));
        (StepsOf(after).Single().GetProperty("entries").GetInt32(), StepsOf(after).Single().GetProperty("total").GetInt32()).Should().Be((2, 3));
        TokenOf(after).Should().NotBe(TokenOf(before), "the plan a reviewer saw said 3 entries, and the tenant now has 2");
    }

    [Fact]
    public async Task A_first_install_of_a_file_with_a_step_the_checks_refuse_is_a_400_for_a_caller_who_may_not_read_content_types()
    {
        var (tenant, _) = await NewTenantAsync();
        var type = TestNames.Compact("post");
        var configOnly = await _callers.ClientAsync(tenant, [await _callers.RoleAsync(SystemCapabilities.ManageConfig)]);
        var bad = Pack("1.0.0", type, ["Title", "Level"], Default("set-missing", type, "Missing", "x"));

        var (planned, plan) = await PackagePlanAsync(configOnly, bad);
        var (installed, body) = await PackageInstallAsync(configOnly, bad, HashOf(bad));

        planned.StatusCode.Should().Be(HttpStatusCode.BadRequest, plan.ToString());
        installed.StatusCode.Should().Be(HttpStatusCode.BadRequest, body.ToString());
        ErrorsOf(body).Should().ContainSingle().Which.Should().Contain("'set-missing'");
        (await RowAsync(_callers, tenant)).Should().BeNull();
    }

    [Fact]
    public async Task A_plan_writes_nothing()
    {
        var (tenant, client, type) = await RunningAsync();
        await SeedAsync(_callers, tenant, type, Entries(3, () => new() { ["Title"] = "t", ["OldName"] = "x" }));
        var next = Pack("1.1.0", type, ["Title", "Level", "NewName"], Rename("rename-name", type, "OldName", "NewName"), Default("set-level", type, "Level", "low"));
        var before = await SnapshotAsync(_callers, tenant, type);

        var body = await PlanUpgradeAsync(client, next);

        StepsOf(body).Should().HaveCount(2, "the control: the steps were counted");
        (await SnapshotAsync(_callers, tenant, type)).Should().Be(before);
    }

    [Fact]
    public async Task A_plan_without_steps_answers_the_same_json_it_did_before()
    {
        var (_, client, type) = await RunningAsync();
        var next = Pack("1.1.0", type, ["Title", "Level", "Extra"]);

        var body = await PlanUpgradeAsync(client, next);

        Names(PackageOf(body)).Should().Equal("hash", "name", "state", "version");
        Names(UpgradeOf(body)).Should().Equal("baseline", "direction", "fromHash", "fromVersion", "items", "kept", "notes", "toVersion", "token");
        ItemsOf(body).Should().NotBeEmpty("the control: the type change is listed as it was");
    }

    [Fact]
    public async Task A_first_install_applies_the_configuration_and_runs_no_step_and_the_plan_names_how_many_the_file_holds()
    {
        var (tenant, client) = await NewTenantAsync();
        var type = TestNames.Compact("post");
        await _callers.StoreInTenantAsync(tenant, Type(type, ("Title", "string"), ("NewName", "string")));
        await SeedAsync(_callers, tenant, type, Entries(2, () => new() { ["Title"] = "t", ["OldName"] = "x" }));
        var entries = await EntriesAsync(_callers, tenant, type);
        var file = Pack("1.0.0", type, ["Title", "NewName", "Level"], Rename("rename-name", type, "OldName", "NewName"), Default("set-level", type, "Level", "low"));

        var (planned, plan) = await PackagePlanAsync(client, file);
        var (response, body) = await PackageInstallAsync(client, file, HashOf(file));

        planned.StatusCode.Should().Be(HttpStatusCode.OK, plan.ToString());
        PackageOf(plan).GetProperty("dataSteps").GetInt32().Should().Be(2);
        plan.TryGetProperty("upgrade", out _).Should().BeFalse("a plan of a first install has no upgrade block");
        response.StatusCode.Should().Be(HttpStatusCode.OK, body.ToString());
        PackageOf(body).GetProperty("dataSteps").GetInt32().Should().Be(2);
        (await RowAsync(_callers, tenant))!.Version.Should().Be("1.0.0");
        (await EntriesAsync(_callers, tenant, type)).Should().Be(entries, "no step runs on a first install");
        (await TypesAsync(_callers, tenant)).Should().Contain("Level", "the configuration was applied");
    }

    [Fact]
    public async Task The_answer_and_the_audit_entries_never_hold_a_default_value_or_a_stored_value()
    {
        const string sentinel = "SENTINEL-9b3e5d21-value";
        var (tenant, client, type) = await RunningAsync();
        await SeedAsync(_callers, tenant, type, [.. Entries(2, () => new() { ["Title"] = sentinel, ["Level"] = sentinel }), new() { ["Title"] = "t" }]);
        var next = Pack("1.1.0", type, ["Title", "Level"], Default("set-level", type, "Level", sentinel));
        var wrongType = Pack("1.1.0", type, ["Title", "Level"], Default("set-level", type, "Missing", sentinel));

        var planned = await PlanUpgradeAsync(client, next);
        var (upgraded, refused) = await UpgradeAsync(client, next, TokenOf(planned), allowDestructive: true);
        var (badStatus, bad) = await PackagePlanAsync(client, wrongType);

        StepsOf(planned).Single().GetProperty("entries").GetInt32().Should().Be(1, "the control: the step was counted");
        upgraded.StatusCode.Should().Be(HttpStatusCode.Conflict, refused.ToString());
        badStatus.StatusCode.Should().Be(HttpStatusCode.BadRequest, bad.ToString());
        bad.GetProperty("plan").GetProperty("errors").GetArrayLength().Should().BeGreaterThan(0);
        planned.ToString().Should().NotContain(sentinel);
        refused.ToString().Should().NotContain(sentinel);
        bad.ToString().Should().NotContain(sentinel);
        var audit = await AuditTextAsync(_callers, tenant);
        audit.Should().Contain("config.refused", "the control: the refusal was recorded");
        audit.Should().NotContain(sentinel);
    }

    [Fact]
    public async Task The_plan_needs_the_read_and_write_capability_of_content_types_as_it_did()
    {
        var (tenant, _, type) = await RunningAsync();
        await SeedAsync(_callers, tenant, type, Entries(2, () => new() { ["Title"] = "t" }));
        var next = Pack("1.1.0", type, ["Title", "Level"], Default("set-level", type, "Level", "low"));
        var configOnly = await _callers.ClientAsync(tenant, [await _callers.RoleAsync(SystemCapabilities.ManageConfig)]);
        var allowed = await _callers.ClientAsync(tenant, [await _callers.RoleAsync(SystemCapabilities.ManageConfig, SystemCapabilities.ManageContentTypes)]);

        var (response, body) = await PackagePlanAsync(configOnly, next);
        var (control, controlBody) = await PackagePlanAsync(allowed, next);

        control.StatusCode.Should().Be(HttpStatusCode.OK, controlBody.ToString());
        StepsOf(controlBody).Should().ContainSingle("the control: a caller who reads the section gets the counts");
        response.StatusCode.Should().Be(HttpStatusCode.Forbidden, body.ToString());
        body.GetProperty("plan").GetProperty("refusals").EnumerateArray().Select(r => r.GetString()).Should().ContainSingle()
            .Which.Should().Contain("'contentTypes' section").And.Contain(SystemCapabilities.ManageContentTypes);
        body.TryGetProperty("upgrade", out _).Should().BeFalse();
    }

    [Fact]
    public async Task A_step_the_installed_file_holds_is_not_checked_again_when_a_later_step_moved_its_field()
    {
        var (_, client) = await NewTenantAsync();
        var type = TestNames.Compact("post");
        await InstallAsync(client, Pack("1.0.0", type, ["Title", "Beta"], Rename("rename-alpha", type, "Alpha", "Beta")));
        var next = Pack("1.1.0", type, ["Title", "Gamma"], Rename("rename-alpha", type, "Alpha", "Beta"), Rename("rename-beta", type, "Beta", "Gamma"));

        var body = await PlanUpgradeAsync(client, next);

        StepsOf(body).Should().ContainSingle("only the step the installed file does not hold is listed").Which.GetProperty("id").GetString().Should().Be("rename-beta");
        PackageOf(body).GetProperty("dataSteps").GetInt32().Should().Be(2);
    }

    [Fact]
    public async Task A_step_the_installed_file_holds_is_not_checked_against_types_the_tenant_added_since()
    {
        var (tenant, client, type) = await RunningAsync(type => [Default("shared-default", type, "Level", "low")]);
        await StoreRollupOverAsync(_callers, tenant, type, "Level");
        var next = Pack("1.1.0", type, ["Title", "Level", "Extra"], Default("shared-default", type, "Level", "low"), Default("new-extra", type, "Extra", "x"));

        var body = await PlanUpgradeAsync(client, next);

        StepsOf(body).Should().ContainSingle("the rollup is not the held step's concern, it ran before the rollup existed").Which.GetProperty("id").GetString().Should().Be("new-extra");
    }

    [Fact]
    public async Task The_same_file_again_is_the_same_after_the_tenant_added_a_rollup_over_a_field_a_step_names()
    {
        var (tenant, client, type) = await RunningAsync(type => [Default("shared-default", type, "Level", "low")]);
        await StoreRollupOverAsync(_callers, tenant, type, "Level");
        var again = Pack("1.0.0", type, ["Title", "Level"], Default("shared-default", type, "Level", "low"));

        var (planned, plan) = await PackagePlanAsync(client, again);
        var (installed, body) = await PackageInstallAsync(client, again, HashOf(again));

        planned.StatusCode.Should().Be(HttpStatusCode.OK, plan.ToString());
        installed.StatusCode.Should().Be(HttpStatusCode.OK, body.ToString());
        PackageOf(plan).GetProperty("state").GetString().Should().Be("same");
        PackageOf(body).GetProperty("state").GetString().Should().Be("same");
    }

    [Fact]
    public async Task A_new_step_on_a_field_a_rollup_the_tenant_holds_reads_is_refused_for_a_caller_who_reads_content_types_and_not_named_to_one_who_does_not()
    {
        var (tenant, admin, type) = await RunningAsync();
        await StoreRollupOverAsync(_callers, tenant, type, "Level");
        var configOnly = await _callers.ClientAsync(tenant, [await _callers.RoleAsync(SystemCapabilities.ManageConfig)]);
        var next = Pack("1.1.0", type, ["Title", "Level"], Default("set-level", type, "Level", "low"));

        var (refused, refusedBody) = await PackagePlanAsync(admin, next);
        var (upgradePlan, upgradeBody) = await PackagePlanAsync(configOnly, next);

        refused.StatusCode.Should().Be(HttpStatusCode.BadRequest, refusedBody.ToString());
        refusedBody.GetProperty("plan").GetProperty("errors").EnumerateArray().Should().ContainSingle()
            .Which.GetString().Should().Contain("'set-level'").And.Contain("a rollup of a content type this tenant holds");
        upgradePlan.StatusCode.Should().Be(HttpStatusCode.Forbidden, upgradeBody.ToString());
        upgradeBody.ToString().Should().NotContain("this tenant holds");
    }

    [Fact]
    public async Task A_first_install_with_a_step_on_a_field_a_rollup_the_tenant_holds_reads_is_refused_only_for_a_caller_who_reads_content_types()
    {
        var (tenant, admin) = await NewTenantAsync();
        var type = TestNames.Compact("post");
        await StoreRollupOverAsync(_callers, tenant, type, "Level");
        var configOnly = await _callers.ClientAsync(tenant, [await _callers.RoleAsync(SystemCapabilities.ManageConfig)]);
        var first = Pack("1.0.0", type, ["Title", "Level"], Default("set-level", type, "Level", "low"));

        var (refused, refusedBody) = await PackagePlanAsync(admin, first);
        var (installRefused, installBody) = await PackageInstallAsync(admin, first, HashOf(first));
        var (plan, planBody) = await PackagePlanAsync(configOnly, first);

        refused.StatusCode.Should().Be(HttpStatusCode.BadRequest, refusedBody.ToString());
        installRefused.StatusCode.Should().Be(HttpStatusCode.BadRequest, installBody.ToString());
        installBody.GetProperty("plan").GetProperty("errors").EnumerateArray().Should().ContainSingle().Which.GetString().Should().Contain("a rollup of a content type this tenant holds");
        (await RowAsync(_callers, tenant)).Should().BeNull();
        plan.StatusCode.Should().NotBe(HttpStatusCode.BadRequest, planBody.ToString());
        planBody.ToString().Should().NotContain("this tenant holds");
    }

    [Fact]
    public async Task A_downgrade_plan_lists_no_step()
    {
        var (_, client, type) = await RunningAsync();
        var (upgraded, newer) = await PlanThenUpgradeAsync(client, Pack("1.2.0", type, ["Title", "Level"]));
        upgraded.StatusCode.Should().Be(HttpStatusCode.OK, newer.ToString());
        var older = Pack("1.1.0", type, ["Title", "Level", "Extra"], Default("set-extra", type, "Extra", "x"));

        var body = await PlanUpgradeAsync(client, older);

        UpgradeOf(body).GetProperty("direction").GetString().Should().Be("downgrade");
        UpgradeOf(body).GetProperty("dataSteps").GetArrayLength().Should().Be(0);
    }

    [Fact]
    public async Task A_downgrade_plan_of_a_file_with_a_step_the_checks_refuse_is_a_400_naming_the_step()
    {
        var (_, client, type) = await RunningAsync();
        var (upgraded, newer) = await PlanThenUpgradeAsync(client, Pack("1.2.0", type, ["Title", "Level"]));
        upgraded.StatusCode.Should().Be(HttpStatusCode.OK, newer.ToString());
        var older = Pack("1.1.0", type, ["Title", "Level"], Default("set-missing", type, "Missing", "x"));

        var (response, body) = await PackagePlanAsync(client, older);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest, body.ToString());
        ErrorsOf(body).Should().ContainSingle().Which.Should().Contain("'set-missing'").And.Contain("'Missing' is not a field");
    }

    [Fact]
    public async Task A_plan_with_no_installed_file_to_compare_and_a_step_the_checks_refuse_is_a_400_naming_the_step()
    {
        var (tenant, client, type) = await RunningAsync();
        await _callers.StoreInTenantAsync(tenant, new barakoCMS.Features.Config.Packages.TenantPackageFile
        {
            Id = barakoCMS.Features.Config.Packages.TenantPackageFile.SingletonId, Json = "{}", Sha256 = new string('0', 64),
        });
        var next = Pack("1.1.0", type, ["Title", "Level"], Default("set-missing", type, "Missing", "x"));

        var (response, body) = await PackagePlanAsync(client, next);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest, body.ToString());
        ErrorsOf(body).Should().ContainSingle().Which.Should().Contain("'set-missing'").And.Contain("'Missing' is not a field");
    }

    [Fact]
    public async Task A_plan_with_no_installed_file_to_compare_lists_no_step_and_says_so()
    {
        var (tenant, client, type) = await RunningAsync();
        await _callers.StoreInTenantAsync(tenant, new barakoCMS.Features.Config.Packages.TenantPackageFile
        {
            Id = barakoCMS.Features.Config.Packages.TenantPackageFile.SingletonId, Json = "{}", Sha256 = new string('0', 64),
        });
        var next = Pack("1.1.0", type, ["Title", "Level"], Default("set-level", type, "Level", "low"));

        var body = await PlanUpgradeAsync(client, next);

        UpgradeOf(body).GetProperty("baseline").GetString().Should().Be("missing");
        UpgradeOf(body).TryGetProperty("dataSteps", out _).Should().BeFalse();
        NotesOf(body).Should().ContainSingle(n => n.Contains("declares data steps") && n.Contains("not worked out"));
        PackageOf(body).GetProperty("dataSteps").GetInt32().Should().Be(1);
    }

    [Fact]
    public async Task A_plan_with_50_steps_over_a_type_of_1000_entries_answers_every_count()
    {
        var (tenant, client, type) = await RunningAsync();
        await SeedAsync(_callers, tenant, type, Entries(1000, () => new() { ["Title"] = "t" }));
        var fields = new[] { "Title", "Level" };
        var steps = Enumerable.Range(0, 50).Select(i => Default($"set-level-{i:00}", type, "Level", "low")).ToArray();

        var body = await PlanUpgradeAsync(client, Pack("1.1.0", type, fields, steps));

        StepsOf(body).Should().HaveCount(50);
        StepsOf(body).Should().OnlyContain(s => s.GetProperty("entries").GetInt32() == 1000 && s.GetProperty("total").GetInt32() == 1000);
    }

    [Fact]
    public async Task A_plan_of_a_file_with_a_step_the_checks_refuse_is_a_400_naming_the_step()
    {
        var (_, client, type) = await RunningAsync();
        var next = Pack("1.1.0", type, ["Title", "Level"], Default("set-missing", type, "Missing", "x"));

        var (response, body) = await PackagePlanAsync(client, next);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest, body.ToString());
        body.GetProperty("plan").GetProperty("errors").EnumerateArray().Select(e => e.GetString()).Should().ContainSingle()
            .Which.Should().Contain("'set-missing'").And.Contain("'Missing' is not a field of");
        PackageOf(body).GetProperty("dataSteps").GetInt32().Should().Be(1);
    }

    [Fact]
    public async Task A_plan_of_a_file_whose_installed_field_is_not_Public_is_a_400_naming_the_step()
    {
        var (tenant, client) = await NewTenantAsync();
        var type = TestNames.Compact("post");
        await InstallAsync(client, PackWithHidden("1.0.0", type, "OldName", ["Title", "OldName"]));
        var next = Pack("1.1.0", type, ["Title", "NewName"], Rename("rename-name", type, "OldName", "NewName"));
        await SeedAsync(_callers, tenant, type, new Dictionary<string, object> { ["OldName"] = "x" });

        var (response, body) = await PackagePlanAsync(client, next);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest, body.ToString());
        body.GetProperty("plan").GetProperty("errors").EnumerateArray().Select(e => e.GetString()).Should().ContainSingle()
            .Which.Should().Contain("'rename-name'").And.Contain("'OldName' is Hidden in the installed file");
    }
}
