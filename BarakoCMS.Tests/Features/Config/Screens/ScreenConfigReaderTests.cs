using System.Text.Json;
using barakoCMS.Features.Config;
using barakoCMS.Features.Screens;
using FluentAssertions;

namespace BarakoCMS.Tests.Features.Config.Screens;

/// <summary>How one screen is read from its document: strictly, and with a slug only when it is the key (#1202).</summary>
public class ScreenConfigReaderTests
{
    private static JsonElement Doc(string json) => JsonDocument.Parse(json).RootElement.Clone();

    private const string Valid = """
        { "title": "Front desk", "kind": "list", "contentType": "visit",
          "fields": [ { "name": "Name" }, { "name": "Reason", "label": "Why" } ],
          "actions": [ { "name": "start", "label": "Start", "kind": "transition", "target": "Start" } ],
          "roles": ["Receptionist"], "order": 2 }
        """;

    [Fact]
    public void A_screen_the_save_route_takes_is_read_whole()
    {
        var errors = new List<string>();

        var body = ScreenConfigReader.Read("front-desk", Doc(Valid), errors);

        errors.Should().BeEmpty();
        body.Should().NotBeNull();
        body!.Title.Should().Be("Front desk");
        body.Fields.Select(f => f.Name).Should().Equal("Name", "Reason");
        body.Fields[1].Label.Should().Be("Why");
        body.Actions.Single().Target.Should().Be("Start");
        body.Roles.Should().Equal("Receptionist");
        body.Order.Should().Be(2);
    }

    [Fact]
    public void The_reader_refuses_a_property_a_screen_does_not_have_and_names_it()
    {
        var onScreen = new List<string>();
        var onField = new List<string>();

        var top = ScreenConfigReader.Read("front-desk", Doc(Valid.Replace("\"order\": 2", "\"order\": 2, \"colour\": \"red\"")), onScreen);
        var nested = ScreenConfigReader.Read("front-desk", Doc(Valid.Replace("{ \"name\": \"Name\" }", "{ \"name\": \"Name\", \"width\": 3 }")), onField);

        top.Should().BeNull();
        onScreen.Should().Equal(["'front-desk': colour: a screen has no such property."]);
        nested.Should().BeNull();
        onField.Should().ContainSingle().Which.Should().Contain("width").And.Contain("no such property");
    }

    [Fact]
    public void A_value_of_the_wrong_kind_and_a_document_that_is_not_an_object_are_refused_by_key()
    {
        var wrong = new List<string>();
        var notObject = new List<string>();

        ScreenConfigReader.Read("front-desk", Doc(Valid.Replace("\"order\": 2", "\"order\": \"two\"")), wrong).Should().BeNull();
        ScreenConfigReader.Read("front-desk", Doc("[1]"), notObject).Should().BeNull();

        wrong.Should().ContainSingle().Which.Should().StartWith("'front-desk': order:").And.Contain("not the kind");
        notObject.Should().Equal(["'front-desk': a screen is a JSON object."]);
    }

    [Fact]
    public void A_slug_property_must_equal_the_key()
    {
        var same = new List<string>();
        var other = new List<string>();
        var withSlug = (string slug) => Doc(Valid.Replace("\"title\"", $"\"slug\": \"{slug}\", \"title\""));

        var accepted = ScreenConfigReader.Read("front-desk", withSlug("front-desk"), same);
        var refused = ScreenConfigReader.Read("front-desk", withSlug("back-desk"), other);

        accepted.Should().NotBeNull();
        same.Should().BeEmpty();
        refused.Should().BeNull();
        other.Should().Equal(["'front-desk': slug: a screen's slug is its key, so a slug property must be 'front-desk', not 'back-desk'."]);
    }

    [Fact]
    public void A_section_written_as_an_array_takes_its_keys_from_slug_and_each_screen_reads_as_that_key()
    {
        var array = Doc($$"""{ "version": 1, "screens": [ {{Valid.Replace("\"title\"", "\"slug\": \"front-desk\", \"title\"")}} ] }""");

        var parsed = ConfigDocument.Parse(array, ["screens"]);

        parsed.Errors.Should().BeEmpty();
        var documents = parsed.Sections["screens"];
        documents.Keys.Should().Equal("front-desk");
        var errors = new List<string>();
        ScreenConfigReader.Read("front-desk", documents["front-desk"], errors).Should().NotBeNull();
        errors.Should().BeEmpty();
    }
}
