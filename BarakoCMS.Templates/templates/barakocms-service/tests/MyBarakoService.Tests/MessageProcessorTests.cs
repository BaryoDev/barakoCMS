using MyBarakoService;
using Xunit;

namespace MyBarakoService.Tests;

public class MessageProcessorTests
{
    [Fact]
    public async Task A_signed_message_is_handled_and_one_result_is_written()
    {
        var rig = new Rig();
        var id = Guid.NewGuid();

        var outcome = await rig.SendAsync(Rig.Body(id));

        Assert.Equal(Outcome.Handled, outcome);
        var write = Assert.Single(rig.Writer.Writes);
        Assert.Equal(id, write.MessageId);
        Assert.Equal("payResult", write.ContentType);
        // Eight hours at 100, two at 150.
        Assert.Equal("1100.00", write.Data["Gross"]);
        Assert.Equal("2", write.Data["OvertimeHours"]);
    }

    [Fact]
    public async Task A_repeated_message_id_is_dropped_and_writes_nothing_more()
    {
        var rig = new Rig();
        var id = Guid.NewGuid();

        var first = await rig.SendAsync(Rig.Body(id));
        var second = await rig.SendAsync(Rig.Body(id));

        Assert.Equal(Outcome.Handled, first);
        Assert.Equal(Outcome.Duplicate, second);
        Assert.Single(rig.Writer.Writes);
    }

    [Fact]
    public async Task A_new_message_id_is_not_mistaken_for_a_repeat()
    {
        var rig = new Rig();

        await rig.SendAsync(Rig.Body(Guid.NewGuid()));
        var outcome = await rig.SendAsync(Rig.Body(Guid.NewGuid()));

        Assert.Equal(Outcome.Handled, outcome);
        Assert.Equal(2, rig.Writer.Writes.Count);
    }

    [Fact]
    public async Task A_message_whose_write_failed_is_handled_when_barakoCMS_sends_it_again()
    {
        // Remembering the id before the write succeeds would drop the retry and lose the result.
        var rig = new Rig { Writer = { FailNext = 1 } };
        var id = Guid.NewGuid();

        var first = await rig.SendAsync(Rig.Body(id));
        var retry = await rig.SendAsync(Rig.Body(id));

        Assert.Equal(Outcome.Failed, first);
        Assert.Equal(Outcome.Handled, retry);
        Assert.Single(rig.Writer.Writes);
    }

    [Fact]
    public async Task A_message_that_cannot_be_computed_is_refused_and_not_retried_into_a_write()
    {
        var rig = new Rig();
        var id = Guid.NewGuid();

        var first = await rig.SendAsync(Rig.Body(id, hours: "ten"));
        var second = await rig.SendAsync(Rig.Body(id, hours: "ten"));

        Assert.Equal(Outcome.BadMessage, first);
        Assert.Equal(Outcome.Duplicate, second);
        Assert.Empty(rig.Writer.Writes);
    }

    [Fact]
    public async Task A_signature_made_with_another_secret_is_refused_and_writes_nothing()
    {
        var rig = new Rig();

        var outcome = await rig.SendAsync(Rig.Body(Guid.NewGuid()), secret: "whsec_some_other_secret");

        Assert.Equal(Outcome.Unauthorized, outcome);
        Assert.Empty(rig.Writer.Writes);
    }

    [Fact]
    public async Task A_body_changed_after_it_was_signed_is_refused()
    {
        var rig = new Rig();
        var id = Guid.NewGuid();
        var (ts, signature) = Rig.Sign(Rig.Body(id, rate: "100"));

        var outcome = await rig.Processor.ProcessAsync(ts, signature, Rig.Body(id, rate: "900"), CancellationToken.None);

        Assert.Equal(Outcome.Unauthorized, outcome);
        Assert.Empty(rig.Writer.Writes);
    }

    [Theory]
    [InlineData(-301)]
    [InlineData(301)]
    public async Task A_timestamp_outside_the_window_is_refused_even_when_correctly_signed(int offsetSeconds)
    {
        var rig = new Rig();

        var outcome = await rig.SendAsync(Rig.Body(Guid.NewGuid()), timestamp: 1_700_000_000 + offsetSeconds);

        Assert.Equal(Outcome.Unauthorized, outcome);
        Assert.Empty(rig.Writer.Writes);
    }

    [Fact]
    public async Task A_delivery_with_no_signature_headers_is_refused()
    {
        var rig = new Rig();

        var outcome = await rig.Processor.ProcessAsync(null, null, Rig.Body(Guid.NewGuid()), CancellationToken.None);

        Assert.Equal(Outcome.Unauthorized, outcome);
        Assert.Empty(rig.Writer.Writes);
    }

    [Fact]
    public async Task A_refused_delivery_does_not_use_up_its_message_id()
    {
        // An attacker who replays an id with a bad signature must not block the genuine message.
        var rig = new Rig();
        var id = Guid.NewGuid();

        await rig.SendAsync(Rig.Body(id), secret: "whsec_some_other_secret");
        var outcome = await rig.SendAsync(Rig.Body(id));

        Assert.Equal(Outcome.Handled, outcome);
        Assert.Single(rig.Writer.Writes);
    }

    [Fact]
    public async Task A_message_for_another_tenant_is_refused_after_the_signature_verifies()
    {
        var rig = new Rig(tenant: "acme");

        var outcome = await rig.SendAsync(Rig.Body(Guid.NewGuid(), tenant: "other"));

        Assert.Equal(Outcome.WrongTenant, outcome);
        Assert.Empty(rig.Writer.Writes);
    }

    [Fact]
    public async Task A_message_for_the_configured_tenant_is_handled()
    {
        var rig = new Rig(tenant: "acme");

        var outcome = await rig.SendAsync(Rig.Body(Guid.NewGuid(), tenant: "acme"));

        Assert.Equal(Outcome.Handled, outcome);
        Assert.Equal("acme", Assert.Single(rig.Writer.Writes).Tenant);
    }

    [Fact]
    public async Task A_message_type_with_no_handler_is_refused()
    {
        var rig = new Rig();

        var outcome = await rig.SendAsync(Rig.Body(Guid.NewGuid(), type: "pay.refund"));

        Assert.Equal(Outcome.BadMessage, outcome);
        Assert.Empty(rig.Writer.Writes);
    }

    [Fact]
    public async Task A_body_that_is_not_a_message_is_refused()
    {
        var rig = new Rig();

        var outcome = await rig.SendAsync("""{"hello":"world"}"""u8.ToArray());

        Assert.Equal(Outcome.BadMessage, outcome);
        Assert.Empty(rig.Writer.Writes);
    }

    [Fact]
    public async Task Without_an_API_key_the_delivery_is_a_retryable_failure_and_writes_nothing()
    {
        var rig = new Rig(apiKey: null);

        var outcome = await rig.SendAsync(Rig.Body(Guid.NewGuid()));

        Assert.Equal(Outcome.Failed, outcome);
        Assert.Empty(rig.Writer.Writes);
    }
}
