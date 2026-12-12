using System.Text.Json;
using barakoCMS.Features.Config;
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

    private static ParsedConfig Document(string[]? types, bool siteSettings)
    {
        var sections = new Dictionary<string, IReadOnlyDictionary<string, JsonElement>>();
        if (types is not null)
        {
            sections["contentTypes"] = types.ToDictionary(t => t, _ => Empty());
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
}
