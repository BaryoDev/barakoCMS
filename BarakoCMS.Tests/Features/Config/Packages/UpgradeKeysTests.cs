using System.Text.Json;
using barakoCMS.Features.Config;
using barakoCMS.Features.Config.Packages;
using FluentAssertions;

namespace BarakoCMS.Tests.Features.Config.Packages;

/// <summary>
/// The key rules an upgrade plan reads the tenant's documents by, the reading of a plan into the keys it
/// changes, and the classifier's use of both. No database: the engine's answers are written by hand (#1204).
/// </summary>
public class UpgradeKeysTests
{
    private static JsonElement Doc(string json) => JsonDocument.Parse(json).RootElement.Clone();

    private static ConfigSectionPlanResponse Section(string name, params string[] changed) => new()
    {
        Section = name,
        Changes = [.. changed.Select(k => new ConfigChangeResponse { Key = k, Kind = "change", Summary = $"change {k}" })],
    };

    [Theory]
    [InlineData("contentTypes", "BlogPost", "blogpost")]
    [InlineData("contentTypes", "Blog Post", "blog-post")]
    [InlineData("numbering", "Customer", "customer")]
    [InlineData("permissionRules", "Editor/BlogPost", "Editor/blogpost")]
    [InlineData("permissionRules", "Front Desk/Blog Post", "Front Desk/blog-post")]
    [InlineData("roles", "Editor", "Editor")]
    [InlineData("workflows", "Digest", "Digest")]
    [InlineData("connectors", "Crm", "Crm")]
    [InlineData("siteSettings", "site", "site")]
    [InlineData("screens", "front-desk", "front-desk")]
    public void A_key_is_read_the_way_its_provider_reads_it(string section, string key, string expected)
    {
        UpgradeKeys.Canonical(section, key).Should().Be(expected);
    }

    [Theory]
    [InlineData("contentTypes", false)]
    [InlineData("roles", false)]
    [InlineData("numbering", false)]
    [InlineData("siteSettings", false)]
    [InlineData("screens", true)]
    [InlineData("workflows", true)]
    [InlineData("connectors", true)]
    [InlineData("permissionRules", true)]
    [InlineData("tests", true)]
    public void A_section_converges_unless_its_engine_rule_never_removes(string section, bool converges)
    {
        UpgradeClassifier.Converges(section).Should().Be(converges);
    }

    [Fact]
    public void The_role_half_of_a_rule_key_is_not_folded_and_the_type_half_is()
    {
        UpgradeKeys.Canonical("permissionRules", "Editor/Post").Should().NotBe(UpgradeKeys.Canonical("permissionRules", "editor/Post"));
        UpgradeKeys.Canonical("permissionRules", "Editor/Post").Should().Be(UpgradeKeys.Canonical("permissionRules", "Editor/POST"));
    }

    [Fact]
    public void A_held_document_is_keyed_as_a_file_names_it_and_one_no_file_names_keeps_its_own_key()
    {
        var held = new Dictionary<string, JsonElement> { ["blogpost"] = Doc("{\"a\":1}"), ["other"] = Doc("{\"b\":2}") };

        var aligned = UpgradeKeys.Align("contentTypes", ["BlogPost"], held);

        aligned.Keys.Should().BeEquivalentTo(["BlogPost", "other"]);
        aligned["BlogPost"].GetRawText().Should().Be("{\"a\":1}");
        aligned.Should().NotContainKey("blogpost", "the document is one document, so a plan is not handed it twice");
    }

    [Fact]
    public void A_file_spelling_that_is_another_type_finds_no_held_document()
    {
        var held = new Dictionary<string, JsonElement> { ["Editor/blogpost"] = Doc("{\"a\":1}") };

        var aligned = UpgradeKeys.Align("permissionRules", ["Editor/BlogPost", "Editor/Blog Post"], held);

        aligned.Keys.Should().BeEquivalentTo(["Editor/BlogPost"], "a file spelling that is not the same type finds nothing");
    }

    [Fact]
    public void A_held_key_stored_with_capitals_is_found_under_the_key_a_file_writes_in_the_stored_form()
    {
        // A module seeds its types with capitals (PurchaseOrder), while config stores them lower case.
        var held = new Dictionary<string, JsonElement> { ["PurchaseOrder"] = Doc("{\"a\":1}") };

        var aligned = UpgradeKeys.Align("contentTypes", ["purchaseorder"], held);

        aligned.Keys.Should().Equal(["purchaseorder"], "the held key is folded before it is looked up");
        aligned["purchaseorder"].GetRawText().Should().Be("{\"a\":1}");
    }

    [Fact]
    public void A_section_that_matches_keys_exactly_is_left_as_it_is()
    {
        var held = new Dictionary<string, JsonElement> { ["digest"] = Doc("{}"), ["Digest"] = Doc("{}") };

        var aligned = UpgradeKeys.Align("workflows", ["Digest"], held);

        aligned.Keys.Should().BeEquivalentTo(["digest", "Digest"]);
    }

    [Fact]
    public void An_installed_key_the_new_file_spells_another_way_takes_the_new_spelling_where_the_provider_stores_both_as_one()
    {
        var installed = new Dictionary<string, JsonElement> { ["Editor/BlogPost"] = Doc("{\"a\":1}"), ["Editor/Other"] = Doc("{\"b\":2}") };

        var respelled = UpgradeKeys.Respell("permissionRules", installed, ["Editor/blogpost", "Editor/Other"]);

        respelled.Keys.Should().BeEquivalentTo(["Editor/blogpost", "Editor/Other"]);
        respelled["Editor/blogpost"].GetRawText().Should().Be("{\"a\":1}");
        UpgradeKeys.Respell("contentTypes", new Dictionary<string, JsonElement> { ["BlogPost"] = Doc("{}") }, ["blogpost"]).Keys.Should().Equal("blogpost");
        UpgradeKeys.Respell("numbering", new Dictionary<string, JsonElement> { ["BlogPost"] = Doc("{}") }, ["BLOGPOST"]).Keys.Should().Equal("BLOGPOST");
    }

    [Fact]
    public void An_installed_key_that_differs_only_by_case_stays_its_own_key_where_the_provider_matches_keys_exactly()
    {
        var installed = new Dictionary<string, JsonElement> { ["Digest"] = Doc("{}") };

        foreach (var section in new[] { "workflows", "roles", "connectors", "tests" })
        {
            UpgradeKeys.Respell(section, installed, ["digest"]).Keys.Should().Equal(["Digest"], $"'{section}' stores Digest and digest as two documents");
        }

        UpgradeKeys.Respell("permissionRules", new Dictionary<string, JsonElement> { ["Editor/post"] = Doc("{}") }, ["editor/post"]).Keys
            .Should().Equal(["Editor/post"], "the role half of a rule key is exact");
    }

    [Fact]
    public void A_plan_that_lacks_a_section_that_was_asked_about_makes_that_section_untrusted_and_says_so()
    {
        // The engine stops staging when a write takes a name, and answers 200 with the sections it reached.
        var plan = new ConfigPlanResponse { Sections = [Section("roles", "a")] };

        var read = UpgradeDrift.Read(["roles", "workflows"], 200, plan, "installed file");

        read.View.IsChanged("roles", "a").Should().BeTrue("the control: a key the plan changes is changed");
        read.View.IsChanged("roles", "b").Should().BeFalse("a section the plan returned and left the key out of is read as it says");
        read.View.IsChanged("workflows", "anything").Should().BeTrue("a section the plan did not return says nothing, so every key needs a decision");
        read.View.Knows("workflows").Should().BeFalse();
        read.View.Knows("roles").Should().BeTrue();
        read.Notes.Should().ContainSingle().Which.Should().Contain("'workflows' could not be compared with the installed file").And.Contain("did not return it");
    }

    [Fact]
    public void A_plan_that_did_not_answer_200_makes_every_section_untrusted()
    {
        var read = UpgradeDrift.Read(["roles", "workflows"], 409, new ConfigPlanResponse(), "installed file");

        read.View.IsChanged("roles", "x").Should().BeTrue();
        read.View.IsChanged("workflows", "x").Should().BeTrue();
        read.Notes.Should().ContainSingle().Which.Should().Contain("could not be planned");
    }

    [Fact]
    public void A_section_with_an_error_a_conflict_or_a_refusal_is_untrusted_and_a_clean_one_is_not()
    {
        var plan = new ConfigPlanResponse
        {
            Sections =
            [
                Section("roles", "a"),
                new ConfigSectionPlanResponse { Section = "workflows", Errors = ["no"] },
                new ConfigSectionPlanResponse { Section = "connectors", Conflicts = ["busy"] },
                new ConfigSectionPlanResponse { Section = "numbering", Refusals = ["not allowed"] },
            ],
        };

        var read = UpgradeDrift.Read(["roles", "workflows", "connectors", "numbering"], 200, plan, "installed file");

        read.View.Knows("roles").Should().BeTrue();
        new[] { "workflows", "connectors", "numbering" }.Should().OnlyContain(s => read.View.IsChanged(s, "k") && !read.View.Knows(s));
        read.Notes.Should().HaveCount(3);
    }

    [Fact]
    public void A_change_is_found_under_the_key_the_engine_wrote_and_the_key_a_file_uses()
    {
        var plan = new ConfigPlanResponse { Sections = [Section("permissionRules", "Editor/blogpost")] };

        var read = UpgradeDrift.Read(["permissionRules"], 200, plan, "installed file");

        read.View.IsChanged("permissionRules", "Editor/BlogPost").Should().BeTrue();
        read.Changes.Find("permissionRules", "Editor/BlogPost")!.Summary.Should().Be("change Editor/blogpost");
        read.Changes.Find("permissionRules", "Editor/Other").Should().BeNull();

        var written = UpgradeDrift.Read(["permissionRules"], 200, new ConfigPlanResponse { Sections = [Section("permissionRules", "Editor/BlogPost")] }, "installed file");
        written.Changes.Find("permissionRules", "Editor/blogpost").Should().NotBeNull("the key a plan writes and the key a file writes are one key");
        written.View.IsChanged("permissionRules", "Editor/blogpost").Should().BeTrue();
    }

    private static ClassifiedSection Classify(
        string section, IReadOnlyDictionary<string, JsonElement> installed, IReadOnlyDictionary<string, JsonElement> incoming,
        IReadOnlyDictionary<string, JsonElement> held, UpgradeDrift drift, UpgradeDrift target) =>
        UpgradeClassifier.Classify(section, installed, incoming, held, drift, target);

    private static UpgradeDrift ReadOf(string section, params string[] changed) =>
        UpgradeDrift.Read([section], 200, new ConfigPlanResponse { Sections = [Section(section, changed)] }, "file").View;

    [Fact]
    public void A_key_the_tenant_holds_in_another_form_than_the_file_is_not_a_decision_when_the_plan_of_the_file_changes_nothing()
    {
        // The file leaves out a flag the tenant's export writes, so the two are not the same text and are the same document.
        var incoming = new Dictionary<string, JsonElement> { ["a"] = Doc("{\"description\":\"new\"}") };
        var held = new Dictionary<string, JsonElement> { ["a"] = Doc("{\"description\":\"new\",\"invitable\":false}") };

        var withPlan = Classify("roles", new Dictionary<string, JsonElement>(), incoming, held, ReadOf("roles"), ReadOf("roles"));
        var withoutPlan = Classify("roles", new Dictionary<string, JsonElement>(), incoming, held, ReadOf("roles"), UpgradeDrift.None);

        withPlan.Items.Should().BeEmpty("the plan of the file changes nothing for the key");
        withoutPlan.Items.Should().ContainSingle().Which.Outcome.Should().Be("needs-resolution", "with no plan to say so, the texts differ, so the tenant is asked");
    }

    [Fact]
    public void A_key_the_plan_of_the_file_would_change_is_a_decision_when_the_tenant_holds_it_differently()
    {
        var incoming = new Dictionary<string, JsonElement> { ["a"] = Doc("{\"description\":\"new\"}") };
        var held = new Dictionary<string, JsonElement> { ["a"] = Doc("{\"description\":\"mine\"}") };

        var section = Classify("roles", new Dictionary<string, JsonElement>(), incoming, held, ReadOf("roles"), ReadOf("roles", "a"));

        section.Items.Should().ContainSingle().Which.Outcome.Should().Be("needs-resolution");
    }

    [Fact]
    public void A_changed_key_is_found_in_the_tenants_documents_under_the_key_the_file_writes()
    {
        var installed = new Dictionary<string, JsonElement> { ["BlogPost"] = Doc("{\"displayName\":\"Blog post\"}") };
        var incoming = new Dictionary<string, JsonElement> { ["BlogPost"] = Doc("{\"displayName\":\"Blog posts\"}") };
        var held = UpgradeKeys.Align("contentTypes", ["BlogPost"], new Dictionary<string, JsonElement> { ["blogpost"] = Doc("{\"displayName\":\"Blog post\"}") });

        var section = Classify("contentTypes", installed, incoming, held, ReadOf("contentTypes"), ReadOf("contentTypes", "BlogPost"));

        var item = section.Items.Should().ContainSingle().Subject;
        item.Outcome.Should().Be("changed");
        item.ChangedSinceInstall.Should().BeFalse("the tenant's blogpost is the installed BlogPost, so it is not an edit");
    }

    [Fact]
    public void A_change_the_plan_holds_for_a_key_no_item_stands_behind_is_said_and_one_with_an_item_is_not()
    {
        var plan = new ConfigPlanResponse { Sections = [Section("workflows", "stray", "named"), Section("permissionRules", "Editor/blogpost")] };
        var items = new[]
        {
            new UpgradeItem { Section = "workflows", Key = "named", Outcome = "changed" },
            new UpgradeItem { Section = "permissionRules", Key = "Editor/BlogPost", Outcome = "removed" },
            new UpgradeItem { Section = "workflows", Key = "stray", Outcome = "needs-resolution" },
        };

        var notes = PackageUpgrade.AnomalyNotes(plan, items);

        notes.Should().ContainSingle().Which.Should().Contain("'workflows/stray'").And.Contain("neither file names");
    }
}
