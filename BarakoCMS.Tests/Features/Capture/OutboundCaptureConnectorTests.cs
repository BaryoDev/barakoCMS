using barakoCMS.Core.Interfaces;
using barakoCMS.Infrastructure.Capture;
using barakoCMS.Infrastructure.Connectors;
using barakoCMS.Infrastructure.Multitenancy;
using barakoCMS.Models;
using FluentAssertions;
using Xunit;

namespace BarakoCMS.Tests.Features.Capture;

/// <summary>
/// The connector capture stands before the credentials: what it records holds none, whatever the composed request
/// carried, and it answers as the scope was told to, writing no delivery row.
/// </summary>
public class OutboundCaptureConnectorTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly string[] Secrets =
    [
        "user:hunter9", "SECRETKEY1", "TOKEN-ABC123", "KEY-XYZ789", "granted-value-77", "COOKIEVAL", "hunter2-pass", "sekret-value-99", "cb-9f8e7d6c",
    ];

    private static (OutboundCapture Capture, CapturingConnectorSender Sender) NewSender()
    {
        var capture = new OutboundCapture(new TenantContext { Slug = ScratchTenants.NewSlug() });
        return (capture, new CapturingConnectorSender(capture));
    }

    private static Connector Erp => new() { Slug = "erp", BaseUrl = "https://erp.example.com" };

    private static ComposedRequest WithCredentials() => new(
        "POST",
        "https://user:hunter9@erp.example.com/hook/cb-9f8e7d6c/pay?api_key=SECRETKEY1&page=2#frag",
        new Dictionary<string, string>
        {
            ["Authorization"] = "Bearer TOKEN-ABC123",
            ["X-Api-Key"] = "KEY-XYZ789",
            ["X-Granted"] = "granted-value-77",
            ["Cookie"] = "sid=COOKIEVAL",
            ["X-Plain"] = "visible",
        },
        "{\"password\":\"hunter2-pass\",\"note\":\"keep this\",\"echo\":\"TOKEN-ABC123\",\"nested\":{\"client_secret\":\"sekret-value-99\"},\"cb\":\"cb-9f8e7d6c\"}",
        "application/json")
    {
        RedactedHeaders = ["X-Granted"],
    };

    private static ConnectorDeliveryContext Delivery(string requestSlug = "notify-erp") =>
        new(requestSlug, Guid.NewGuid(), null, "save", 1) { Secrets = ["cb-9f8e7d6c"] };

    [Fact]
    public async Task A_request_that_carries_credentials_everywhere_is_recorded_without_any_of_them()
    {
        var (capture, sender) = NewSender();

        await sender.SendAsync(Erp, WithCredentials(), SuccessRule.TwoHundredRange, null, Delivery(), Ct);

        var item = capture.Items.Should().ContainSingle().Subject;
        var text = string.Join("\n", item.Fields.Values);
        foreach (var secret in Secrets)
        {
            text.Should().NotContain(secret);
        }

        item.Fields["url"].Should().StartWith("https://erp.example.com/hook/").And.Contain("page=2").And.Contain("api_key=[redacted]").And.NotContain("#");
        item.Fields["headers"].Should().Contain("X-Plain: visible").And.Contain("Authorization: [redacted]").And.Contain("X-Granted: [redacted]");
        item.Fields["body"].Should().Contain("keep this").And.Contain("[redacted]");
        item.Fields["request"].Should().Be("notify-erp");
        item.Fields["connector"].Should().Be("erp");
    }

    [Fact]
    public async Task A_fetch_that_carries_credentials_is_recorded_without_any_of_them()
    {
        var (capture, sender) = NewSender();

        await sender.FetchAsync(Erp, WithCredentials(), 1024, Ct);

        var text = string.Join("\n", capture.Items.Should().ContainSingle().Subject.Fields.Values);
        foreach (var secret in Secrets.Where(s => s != "cb-9f8e7d6c"))
        {
            text.Should().NotContain(secret);
        }
    }

    [Fact]
    public async Task A_probe_does_not_record_the_user_info_of_the_base_url()
    {
        var (capture, sender) = NewSender();
        var connector = new Connector { Slug = "erp", BaseUrl = "https://user:hunter9@erp.example.com/?token=TOKEN-ABC123" };

        await sender.ProbeAsync(connector, Ct);

        var url = capture.Items.Should().ContainSingle().Subject.Fields["url"];
        url.Should().Be("https://erp.example.com/?token=[redacted]");
    }

    [Fact]
    public async Task The_delivery_path_answers_200_and_an_empty_body_by_default_and_needs_no_delivery_log()
    {
        var (_, sender) = NewSender();

        var result = await sender.SendAsync(Erp, WithCredentials(), SuccessRule.TwoHundredRange, null, Delivery(), Ct);

        result.Succeeded.Should().BeTrue();
        result.StatusCode.Should().Be(200);
        result.Error.Should().BeNull();
        ((object)sender).Should().BeAssignableTo<IConnectorDeliverySender>("a Request step sends through it and so writes no delivery row");
    }

    [Fact]
    public async Task A_canned_answer_for_the_request_is_what_the_step_sees_and_a_failing_one_fails_it()
    {
        var (capture, sender) = NewSender();
        capture.SetResponse("notify-erp", new CannedResponse(503, "down"));

        var failed = await sender.SendAsync(Erp, WithCredentials(), SuccessRule.TwoHundredRange, null, Delivery(), Ct);
        var other = await sender.SendAsync(Erp, WithCredentials(), SuccessRule.TwoHundredRange, null, Delivery("another"), Ct);
        var anyAnswer = await sender.SendAsync(Erp, WithCredentials(), SuccessRule.AnyResponse, null, Delivery(), Ct);

        failed.Succeeded.Should().BeFalse();
        failed.StatusCode.Should().Be(503);
        other.StatusCode.Should().Be(200, "the answer is set for one request and not for the others");
        anyAnswer.Succeeded.Should().BeTrue("the rule of the request judges the canned answer as it judges a real one");
    }

    [Fact]
    public async Task The_outputs_a_step_keeps_are_read_from_the_canned_body_and_a_body_that_is_not_json_fails_the_step()
    {
        var (capture, sender) = NewSender();
        var outputs = new ResponseCapture(new Dictionary<string, string> { ["orderId"] = "$.id" }, MissingOutputRule.Fail, 100);
        capture.SetResponse("notify-erp", new CannedResponse(200, "{\"id\":\"x-1\"}"));

        var kept = await sender.SendAsync(Erp, WithCredentials(), SuccessRule.TwoHundredRange, null, Delivery() with { Capture = outputs }, Ct);

        kept.Succeeded.Should().BeTrue();
        kept.Outputs.Should().NotBeNull();
        kept.Outputs!["orderId"].Should().Be("x-1");

        capture.SetResponse("notify-erp", new CannedResponse(200, "not json"));

        var failed = await sender.SendAsync(Erp, WithCredentials(), SuccessRule.TwoHundredRange, null, Delivery() with { Capture = outputs }, Ct);

        failed.Succeeded.Should().BeFalse();
        failed.OutputsFailed.Should().BeTrue();
    }

    [Fact]
    public async Task A_connector_that_was_deleted_and_a_request_that_was_refused_are_not_recorded_as_sent()
    {
        var (capture, sender) = NewSender();
        var deleted = new Connector { Slug = "erp", BaseUrl = "https://erp.example.com", DeletedAt = DateTime.UtcNow };

        var gone = await sender.SendAsync(deleted, WithCredentials(), SuccessRule.TwoHundredRange, null, Ct);
        var refused = await sender.SendAsync(Erp, ComposedRequest.Refused("The template names a field that is Sensitive."), SuccessRule.TwoHundredRange, null, Ct);
        var relative = await sender.SendAsync(Erp, new ComposedRequest("GET", "/relative", new(), null, null), SuccessRule.TwoHundredRange, null, Ct);

        gone.Succeeded.Should().BeFalse();
        refused.Error.Should().Be("The template names a field that is Sensitive.");
        relative.Error.Should().Be("The composed URL is not an absolute http or https URL.");
        capture.Items.Should().BeEmpty("nothing would have been sent, so nothing is captured");
    }

    [Fact]
    public async Task A_fetch_answer_longer_than_the_cap_fails_as_the_real_fetch_does_and_a_canned_body_is_the_result()
    {
        var (capture, sender) = NewSender();
        capture.SetResponse("erp", new CannedResponse(200, "0123456789"));

        var small = await sender.FetchAsync(Erp, WithCredentials(), 10, Ct);
        var large = await sender.FetchAsync(Erp, WithCredentials(), 9, Ct);

        small.Body.Should().Be("0123456789");
        large.Succeeded.Should().BeFalse();
        large.Body.Should().BeNull();
    }
}
