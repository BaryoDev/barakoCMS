using System.Net;
using barakoCMS.Features.Config;
using barakoCMS.Features.Config.Packages;
using FluentAssertions;
using static BarakoCMS.Tests.Features.Config.Packages.PackageCalls;
using static BarakoCMS.Tests.Features.Config.Packages.PackageUpgradeCalls;

namespace BarakoCMS.Tests.Features.Config.Packages;

/// <summary>
/// The token an upgrade plan returns binds the changes the plan holds, its items and both hashes, so an
/// install that takes it back proceeds only for the plan a reviewer saw (#1204).
/// </summary>
[Collection("Integration1")]
public class PackageUpgradeTokenTests
{
    private readonly ConfigCallers _callers;

    public PackageUpgradeTokenTests(IntegrationTestFixture fixture) => _callers = new ConfigCallers(fixture);

    private async Task<(string Tenant, HttpClient Client)> NewTenantAsync()
    {
        var tenant = await _callers.TenantAsync();
        return (tenant, await _callers.SuperAdminAsync(tenant));
    }

    private static async Task<System.Text.Json.JsonElement> PlanAsync(HttpClient client, object document)
    {
        var (response, body) = await PackagePlanAsync(client, document);
        response.StatusCode.Should().Be(HttpStatusCode.OK, body.ToString());
        return body;
    }

    [Fact]
    public async Task The_token_is_64_hex_characters_and_the_same_for_two_plans_of_an_unchanged_tenant_and_file()
    {
        var (_, client) = await NewTenantAsync();
        var role = TestNames.Compact("Desk ");
        var (_, installBody) = await PlanThenInstallAsync(client, Pack("1.0.0", roles: new() { [role] = RoleDoc("first") }));
        installBody.GetProperty("plan").GetProperty("applied").GetBoolean().Should().BeTrue();
        var next = Pack("1.1.0", roles: new() { [role] = RoleDoc("second") });

        var first = await PlanAsync(client, next);
        var second = await PlanAsync(client, next);

        ItemsOf(first).Should().NotBeEmpty();
        TokenOf(first).Should().MatchRegex("^[0-9a-f]{64}$");
        TokenOf(second).Should().Be(TokenOf(first));
    }

    [Fact]
    public async Task The_token_changes_when_the_tenant_changes_what_the_plan_would_do()
    {
        var (tenant, client) = await NewTenantAsync();
        var role = TestNames.Compact("Desk ");
        await PlanThenInstallAsync(client, Pack("1.0.0", roles: new() { [role] = RoleDoc("first") }));
        var next = Pack("1.1.0", roles: new() { [role] = RoleDoc("second") });
        var before = await PlanAsync(client, next);

        await EditRoleAsync(_callers, tenant, role, r => r.Description = "edited here");
        var after = await PlanAsync(client, next);

        Outcome(ItemFor(before, "roles", role)!.Value).Should().Be("changed");
        Outcome(ItemFor(after, "roles", role)!.Value).Should().Be("needs-resolution");
        TokenOf(after).Should().NotBe(TokenOf(before));
    }

    [Fact]
    public async Task The_token_changes_with_the_hash_of_the_new_file_when_nothing_else_does()
    {
        var (_, client) = await NewTenantAsync();
        var role = TestNames.Compact("Desk ");
        await PlanThenInstallAsync(client, Pack("1.0.0", roles: new() { [role] = RoleDoc("first") }));
        var next = Pack("1.1.0", roles: new() { [role] = RoleDoc("second") });
        var retitled = Pack("1.1.0", roles: new() { [role] = RoleDoc("second") });
        ((Dictionary<string, object>)retitled["package"])["title"] = "Another title";

        var one = await PlanAsync(client, next);
        var two = await PlanAsync(client, retitled);

        HashOf(next).Should().NotBe(HashOf(retitled), "the control: the two files are two files");
        ItemsOf(one).Should().NotBeEmpty();
        UpgradeOf(one).GetProperty("items").ToString().Should().Be(UpgradeOf(two).GetProperty("items").ToString());
        one.GetProperty("plan").GetProperty("sections").ToString().Should().Be(two.GetProperty("plan").GetProperty("sections").ToString());
        TokenOf(two).Should().NotBe(TokenOf(one));
    }

    [Fact]
    public async Task The_token_changes_with_the_hash_of_the_installed_file_when_nothing_else_does()
    {
        var (_, firstClient) = await NewTenantAsync();
        var (_, secondClient) = await NewTenantAsync();
        var role = TestNames.Compact("Desk ");
        var firstFile = Pack("1.0.0", roles: new() { [role] = RoleDoc("first") });
        var secondFile = Pack("1.0.0", roles: new() { [role] = RoleDoc("first") });
        ((Dictionary<string, object>)secondFile["package"])["title"] = "Another title";
        await PlanThenInstallAsync(firstClient, firstFile);
        await PlanThenInstallAsync(secondClient, secondFile);
        var next = Pack("1.1.0", roles: new() { [role] = RoleDoc("second") });

        var one = await PlanAsync(firstClient, next);
        var two = await PlanAsync(secondClient, next);

        HashOf(firstFile).Should().NotBe(HashOf(secondFile), "the control: the two installed files are two files");
        ItemsOf(one).Should().NotBeEmpty();
        UpgradeOf(one).GetProperty("items").ToString().Should().Be(UpgradeOf(two).GetProperty("items").ToString());
        one.GetProperty("plan").GetProperty("sections").ToString().Should().Be(two.GetProperty("plan").GetProperty("sections").ToString());
        TokenOf(two).Should().NotBe(TokenOf(one));
    }

    private static ConfigSectionPlanResponse Section(
        string section = "roles", string key = "a", string kind = "change", string summary = "change role 'a'",
        string detail = "description changes", string error = "")
    {
        var plan = new ConfigSectionPlanResponse
        {
            Section = section,
            Changes = [new ConfigChangeResponse { Key = key, Kind = kind, Summary = summary, Details = [detail] }],
        };
        if (error.Length > 0)
        {
            plan.Errors.Add(error);
        }

        return plan;
    }

    private static UpgradeItem Item(
        string section = "roles", string key = "a", string change = "changed", bool edited = false, string outcome = "changed",
        string summary = "The package changes 'a'.", string detail = "description changes") => new()
    {
        Section = section, Key = key, Change = change, ChangedSinceInstall = edited, Outcome = outcome,
        NeedsResolution = outcome == "needs-resolution", Summary = summary, Details = [detail],
    };

    private static string Token(
        ConfigSectionPlanResponse? section = null, UpgradeItem? item = null, string from = "f", string to = "t") =>
        PackageUpgradeToken.Compute([section ?? Section()], [item ?? Item()], from, to);

    [Fact]
    public void The_fields_a_listed_step_names_are_in_the_token_and_a_step_without_any_is_as_it_was()
    {
        string Of(params string[]? fields) => PackageUpgradeToken.Compute(
            [Section()], [Item()], "f", "t",
            [new UpgradeDataStep { Id = "tidy", Kind = "Shop.tidy", Type = "person", Fields = fields?.ToList(), Entries = 2, Total = 3 }]);

        Of("Phone").Should().NotBe(Of("Cell"), "the consent a token binds names the fields the step writes");
        Of("Phone").Should().NotBe(Of());
        Of("Phone").Should().Be(Of("Phone"));
    }

    [Fact]
    public void Each_input_of_the_token_changes_it_and_the_same_inputs_give_the_same_token()
    {
        var token = Token();

        token.Should().Be(Token(), "the control: the same inputs, the same token");
        token.Should().MatchRegex("^[0-9a-f]{64}$");

        new Dictionary<string, string>
        {
            ["section name"] = Token(section: Section(section: "workflows")),
            ["change key"] = Token(section: Section(key: "b")),
            ["change kind"] = Token(section: Section(kind: "create")),
            ["change summary"] = Token(section: Section(summary: "change role 'b'")),
            ["change details"] = Token(section: Section(detail: "capabilities change")),
            ["section errors"] = Token(section: Section(error: "something is wrong")),
            ["item section"] = Token(item: Item(section: "workflows")),
            ["item key"] = Token(item: Item(key: "b")),
            ["item change"] = Token(item: Item(change: "added")),
            ["item changedSinceInstall"] = Token(item: Item(edited: true)),
            ["item outcome"] = Token(item: Item(outcome: "created")),
            ["item summary"] = Token(item: Item(summary: "Something else.")),
            ["item details"] = Token(item: Item(detail: "capabilities change")),
            ["installed hash"] = Token(from: "g"),
            ["new hash"] = Token(to: "u"),
        }.Should().OnlyContain(pair => pair.Value != token, "every input is part of the token");
    }

    [Fact]
    public void A_needs_resolution_item_is_not_the_same_as_the_item_with_the_same_words_and_no_decision()
    {
        Token(item: Item(outcome: "needs-resolution")).Should().NotBe(Token(item: Item(outcome: "changed")));
    }

    [Fact]
    public void The_needs_resolution_flag_alone_changes_the_token()
    {
        var flagged = Item(outcome: "needs-resolution");
        var cleared = Item(outcome: "needs-resolution");
        cleared.NeedsResolution = false;

        flagged.NeedsResolution.Should().BeTrue("the control: the two items differ in the flag and nothing else");
        Token(item: cleared).Should().NotBe(Token(item: flagged));
    }

    [Fact]
    public void A_section_with_no_changes_and_a_missing_one_are_not_the_same_plan()
    {
        var empty = new ConfigSectionPlanResponse { Section = "roles" };

        PackageUpgradeToken.Compute([empty], [Item()], "f", "t").Should().NotBe(PackageUpgradeToken.Compute([], [Item()], "f", "t"));
        PackageUpgradeToken.Compute([Section()], [], "f", "t").Should().NotBe(PackageUpgradeToken.Compute([Section()], [Item()], "f", "t"));
    }

    [Fact]
    public void The_order_the_changes_and_items_are_listed_in_does_not_change_the_token()
    {
        var one = new ConfigChangeResponse { Key = "a", Kind = "change", Summary = "a", Details = ["x"] };
        var two = new ConfigChangeResponse { Key = "b", Kind = "create", Summary = "b", Details = ["y"] };
        var forward = new ConfigSectionPlanResponse { Section = "roles", Changes = [one, two] };
        var backward = new ConfigSectionPlanResponse { Section = "roles", Changes = [two, one] };
        var items = new[] { Item(key: "a"), Item(key: "b") };

        PackageUpgradeToken.Compute([forward], items, "f", "t")
            .Should().Be(PackageUpgradeToken.Compute([backward], items.Reverse(), "f", "t"), "a staged plan recomputes the token from the engine's own order");
    }
}
