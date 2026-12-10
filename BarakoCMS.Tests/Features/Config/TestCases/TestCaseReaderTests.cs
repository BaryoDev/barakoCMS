using System.Text.Json;
using barakoCMS.Features.Config.TestCases;
using FluentAssertions;

namespace BarakoCMS.Tests.Features.Config.TestCases;

/// <summary>
/// How a test case is read from its document (#1205): strictly, so a field a case does not have is
/// named and refused, and a case that acts as a user cannot be written yet.
/// </summary>
public class TestCaseReaderTests
{
    private static JsonElement Doc(string json) => JsonDocument.Parse(json).RootElement.Clone();

    private static (TestCaseBody? Body, List<string> Errors) Read(string json, string key = "invoice-approved")
    {
        var errors = new List<string>();
        return (TestCaseReader.Read(key, Doc(json), errors), errors);
    }

    [Fact]
    public void A_case_is_read_with_every_part_it_has()
    {
        var (body, errors) = Read("""
            {
              "description": "Approving emails once",
              "given": {
                "entries": [ { "ref": "inv1", "type": "invoice", "state": "Submitted", "data": { "total": 120, "ratio": 1.5, "paid": false } } ],
                "responses": { "notify-erp": { "status": 200, "body": "{}" } }
              },
              "when": { "event": "save", "entry": "inv1", "data": { "total": 130 } },
              "expect": {
                "emails": [ { "to": "a@example.com", "subject": "Approved", "bodyContains": "130" } ],
                "none": [ "sms" ],
                "skipped": [ "payments-capture" ]
              }
            }
            """);

        errors.Should().BeEmpty();
        body.Should().NotBeNull();
        body!.Description.Should().Be("Approving emails once");
        body.Given!.Entries.Should().ContainSingle().Which!.Ref.Should().Be("inv1");
        body.Given.Entries![0]!.Data!["total"].Should().Be(120L);
        body.Given.Responses!["notify-erp"]!.Status.Should().Be(200);
        body.When!.Event.Should().Be("save");
        body.Expect!.Emails.Should().ContainSingle().Which!.BodyContains.Should().Be("130");
        body.Expect.None.Should().Equal("sms");
        body.Expect.Skipped.Should().Equal("payments-capture");
    }

    [Theory]
    [InlineData("""{ "bogus": 1 }""", "bogus")]
    [InlineData("""{ "given": { "entries": [ { "ref": "a", "nope": 2 } ] } }""", "given.entries[0].nope")]
    [InlineData("""{ "expect": { "emails": [ { "to": "a", "colour": "red" } ] } }""", "expect.emails[0].colour")]
    [InlineData("""{ "expect": { "teleports": [] } }""", "expect.teleports")]
    public void A_field_a_case_does_not_have_is_refused_and_named(string json, string field)
    {
        var (body, errors) = Read(json);

        body.Should().BeNull();
        errors.Should().ContainSingle().Which.Should().Be($"'invoice-approved': {field}: a test case has no such field.");
    }

    [Theory]
    [InlineData("""{ "asUser": "ana" }""", "asUser")]
    [InlineData("""{ "when": { "event": "save", "user": "ana" } }""", "when.user")]
    [InlineData("""{ "given": { "user": "ana" } }""", "given.user")]
    public void A_case_has_no_field_that_names_a_user_since_it_acts_as_the_system(string json, string field)
    {
        var (body, errors) = Read(json);

        body.Should().BeNull();
        errors.Should().ContainSingle().Which.Should().StartWith($"'invoice-approved': {field}: ");
    }

    [Theory]
    [InlineData("""{ "given": { "entries": "inv1" } }""", "given.entries")]
    [InlineData("""{ "given": { "responses": { "notify-erp": { "status": "ok" } } } }""", "given.responses.notify-erp.status")]
    [InlineData("""{ "expect": { "emails": [ { "to": 5 } ] } }""", "expect.emails[0].to")]
    public void A_value_of_the_wrong_kind_is_refused_and_the_field_named(string json, string field)
    {
        var (body, errors) = Read(json);

        body.Should().BeNull();
        errors.Should().ContainSingle().Which.Should().Be($"'invoice-approved': {field}: the value is not the kind this field takes.");
    }

    [Theory]
    [InlineData("[]")]
    [InlineData("\"text\"")]
    [InlineData("3")]
    public void A_case_that_is_not_an_object_is_refused(string json)
    {
        var (body, errors) = Read(json);

        body.Should().BeNull();
        errors.Should().ContainSingle().Which.Should().Be("'invoice-approved': a test case is a JSON object.");
    }

    [Fact]
    public void A_case_over_the_size_bound_is_refused_and_one_under_it_is_read()
    {
        var under = Read($$"""{ "description": "{{new string('a', 60_000)}}" }""");
        var over = Read($$"""{ "description": "{{new string('a', 70_000)}}" }""");

        under.Errors.Should().BeEmpty();
        under.Body.Should().NotBeNull();
        over.Body.Should().BeNull();
        over.Errors.Should().ContainSingle().Which.Should().Contain("at most 64 KiB");
    }

    [Fact]
    public void A_key_with_control_characters_is_quoted_with_question_marks_in_the_message()
    {
        var (_, errors) = Read("[]", key: "bad\u202Ekey");

        errors.Should().ContainSingle().Which.Should().StartWith("'bad?key': ");
    }
}
