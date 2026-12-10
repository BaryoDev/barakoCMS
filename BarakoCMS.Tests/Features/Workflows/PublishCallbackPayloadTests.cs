using barakoCMS.Features.Workflows.Actions;
using FluentAssertions;
using Xunit;

namespace BarakoCMS.Tests.Features.Workflows;

/// <summary>
/// Issue #1268, slice 2: the placeholders a Publish payload may name when its step resumes on a callback,
/// and the refusals when it does not or names something else under <c>callback.</c>.
/// </summary>
public class PublishCallbackPayloadTests
{
    private static string Payload(string value) => System.Text.Json.JsonSerializer.Serialize(new Dictionary<string, string> { ["x"] = value });

    [Theory]
    [InlineData("{{callback.url}}")]
    [InlineData("{{callback.id}}")]
    [InlineData("{{ callback.url }}")]
    [InlineData("{{Callback.ID}}")]
    [InlineData("see {{callback.url}} and {{callback.id}}")]
    public void A_step_that_resumes_on_a_callback_may_name_the_address_and_the_id(string value)
    {
        PublishPayload.Problems(Payload(value), [], allowCallback: true).Should().BeEmpty();
        PublishPayload.Placeholders([value], allowCallback: true).Refused.Should().BeEmpty();
    }

    [Theory]
    [InlineData("{{callback.url}}")]
    [InlineData("{{callback.id}}")]
    public void A_step_that_does_not_resume_on_a_callback_may_not_name_either(string value)
    {
        var problems = PublishPayload.Problems(Payload(value), [], allowCallback: false);

        problems.Should().ContainSingle().Which.Should().Contain(value).And.Contain("ResumeOn");
    }

    [Theory]
    [InlineData("{{callback.x}}")]
    [InlineData("{{callback.urls}}")]
    [InlineData("{{callback}}")]
    [InlineData("{{callback.id.length}}")]
    [InlineData("{{callback.id|upper}}")]
    [InlineData("{{callback.url | upper}}")]
    [InlineData("{{= callback.id}}")]
    public void Any_other_callback_name_and_any_format_on_the_two_names_is_refused_and_the_message_lists_the_allowed_names(string value)
    {
        var problems = PublishPayload.Problems(Payload(value), [], allowCallback: true);

        problems.Should().ContainSingle();
        problems[0].Should().Contain("callback.url").And.Contain("callback.id").And.Contain("data.<Field>");
    }

    [Fact]
    public void The_callback_names_do_not_let_another_placeholder_through()
    {
        var problems = PublishPayload.Problems(Payload("{{createdBy.email}} {{callback.url}}"), [], allowCallback: true);

        problems.Should().ContainSingle().Which.Should().Contain("createdBy.email");
    }

    [Fact]
    public void The_refusal_without_a_callback_does_not_list_the_callback_names_as_allowed()
    {
        var problems = PublishPayload.Problems(Payload("{{createdBy.email}}"), [], allowCallback: false);

        problems.Should().ContainSingle().Which.Should().Contain("Use id, contentType, status, createdAt, updatedAt or data.<Field>")
            .And.NotContain("{{callback.url}}");
    }
}
