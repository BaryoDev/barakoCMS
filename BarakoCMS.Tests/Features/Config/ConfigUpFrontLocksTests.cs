using System.Text.Json;
using barakoCMS.Features.Config;
using barakoCMS.Features.ContentType;
using barakoCMS.Infrastructure.Jobs;
using FluentAssertions;
using Xunit;

namespace BarakoCMS.Tests.Features.Config;

/// <summary>
/// The type locks an apply asks for before any section plans: the <c>site</c> type's shared lock
/// when the document carries <c>siteSettings</c>, merged into the plan of the types it names so every
/// lock is asked for lowest name first.
/// </summary>
public class ConfigUpFrontLocksTests
{
    private static JsonElement Empty() => JsonDocument.Parse("{}").RootElement.Clone();

    private static JsonElement Json(string text) => JsonDocument.Parse(text).RootElement.Clone();

    private static JsonElement Grants(string[] grants) =>
        Json("{\"allowedFields\":[" + string.Join(",", grants.Select(g => "\"" + g + "\"")) + "]}");

    private static ParsedConfig Document(
        string[]? types, bool siteSettings, string[]? grants = null, Dictionary<string, JsonElement>? typeDocuments = null)
    {
        var sections = new Dictionary<string, IReadOnlyDictionary<string, JsonElement>>();
        if (typeDocuments is not null)
        {
            sections["contentTypes"] = typeDocuments;
        }
        else if (types is not null)
        {
            sections["contentTypes"] = types.ToDictionary(t => t, _ => Empty());
        }

        if (grants is not null)
        {
            sections["connectors"] = new Dictionary<string, JsonElement>
            {
                ["crm"] = Grants(grants),
            };
        }

        if (siteSettings)
        {
            sections["siteSettings"] = new Dictionary<string, JsonElement> { ["site"] = Empty() };
        }

        return new ParsedConfig(sections, []);
    }

    [Fact]
    public void A_document_with_site_settings_asks_for_the_site_lock_shared()
    {
        ConfigEngine.UpFrontLocks(Document(null, siteSettings: true))
            .Should().Equal(new TypeLock("site", false));
    }

    [Fact]
    public void The_site_lock_sits_among_the_named_types_in_name_order()
    {
        ConfigEngine.UpFrontLocks(Document(["zebra", "apple"], siteSettings: true))
            .Should().Equal(new TypeLock("apple", true), new TypeLock("site", false), new TypeLock("zebra", true));
    }

    [Fact]
    public void A_document_that_names_the_site_type_keeps_its_exclusive_lock()
    {
        ConfigEngine.UpFrontLocks(Document(["site", "zebra"], siteSettings: true))
            .Should().Equal(new TypeLock("site", true), new TypeLock("zebra", true));
    }

    [Fact]
    public void A_document_with_no_site_settings_asks_for_nothing_up_front()
    {
        ConfigEngine.UpFrontLocks(Document(["zebra"], siteSettings: false)).Should().BeEmpty();
    }

    [Fact]
    public void A_grant_on_the_site_type_makes_its_lock_exclusive_so_it_is_never_asked_for_again_later()
    {
        ConfigEngine.UpFrontLocks(Document(null, siteSettings: true, grants: ["site.Name"]))
            .Should().Equal(new TypeLock("site", true));
    }

    [Fact]
    public void The_other_types_a_connector_grants_on_are_left_to_the_connectors_section()
    {
        ConfigEngine.UpFrontLocks(Document(["apple"], siteSettings: true, grants: ["zebra.Title", "zebra.Note", "bad grant"]))
            .Should().Equal(new TypeLock("apple", true), new TypeLock("site", false))
            .And.NotContain(l => l.Name == "zebra");
    }

    [Fact]
    public void A_grant_on_site_in_one_of_two_connectors_with_150_grants_each_makes_the_site_lock_exclusive()
    {
        var first = Enumerable.Range(0, 150).Select(i => $"other{i}.Field").ToArray();
        var second = Enumerable.Range(0, 149).Select(i => $"more{i}.Field").Append("Site.Name").ToArray();
        var parsed = Document(null, siteSettings: true);
        var sections = new Dictionary<string, IReadOnlyDictionary<string, JsonElement>>(parsed.Sections)
        {
            ["connectors"] = new Dictionary<string, JsonElement> { ["one"] = Grants(first), ["two"] = Grants(second) },
        };

        ConfigEngine.UpFrontLocks(new ParsedConfig(sections, [])).Should().Equal(new TypeLock("site", true));
    }

    [Fact]
    public void A_contentTypes_section_over_the_cap_takes_no_lock_up_front()
    {
        var types = Enumerable.Range(0, ContentTypeConfigProvider.MaxPerApply + 1).Select(i => $"t{i:D4}").ToArray();

        ConfigEngine.UpFrontLocks(Document(types, siteSettings: true)).Should().BeEmpty();
        ConfigEngine.UpFrontLocks(Document(types.Take(ContentTypeConfigProvider.MaxPerApply).ToArray(), siteSettings: true))
            .Should().HaveCount(ContentTypeConfigProvider.MaxPerApply + 1, "a document at the cap is locked as before, with site");
    }

    [Fact]
    public void A_plan_over_its_bound_takes_no_lock_up_front()
    {
        var sources = Enumerable.Range(0, ConfigEngine.MaxUpFrontLocks + 1).Select(i => $"{{\"rollup\":{{\"from\":\"s{i:D4}\"}}}}");
        var rolled = Json("{\"fields\":[" + string.Join(",", sources) + "]}");

        ConfigEngine.UpFrontLocks(Document(null, siteSettings: true, typeDocuments: new() { ["header"] = rolled }))
            .Should().BeEmpty();
    }
}
