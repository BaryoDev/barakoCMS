using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using barakoCMS.Features.Workflows.Actions;
using barakoCMS.Features.Workflows.Outbox;
using barakoCMS.Infrastructure.Http;
using barakoCMS.Infrastructure.Security;
using barakoCMS.Models;
using BarakoCMS.Service.Conformance;
using FluentAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace BarakoCMS.Tests;

/// <summary>
/// The conformance pack for services that receive Publish messages. A pack that always passes proves
/// nothing, so each check is run against a reference service with the one rule it guards broken, and
/// has to be the one that fails. The pack's signer is held to the core's, since the two are copies.
/// </summary>
public class ServiceConformanceTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    // The check waits well past the reference service's own 2 second write timeout. A stall of over 2 seconds inside the
    // service can still fail a run. A passing check does not wait this long: it ends when the reply or the write arrives.
    private static readonly TimeSpan Patient = TimeSpan.FromSeconds(30);

    // For the service with no write timeout, whose slow-write check ends only at the limit and so takes all of it.
    private static readonly TimeSpan Reached = TimeSpan.FromSeconds(5);

    private static ConformanceOptions OptionsFor(FakeBarako sink, ServiceDefect defect = ServiceDefect.None) => new()
    {
        Secret = ReferenceService.Secret,
        Tenant = ReferenceService.Tenant,
        MessageType = "pay.compute",
        Payload = { ["entryId"] = "e-1", ["hours"] = "10", ["rate"] = "100" },
        Sink = sink,
        AttemptTimeout = defect == ServiceDefect.NoWriteTimeout ? Reached : Patient,
    };

    private static async Task<ConformanceReport> RunAgainstAsync(ServiceDefect defect, Action<ConformanceOptions>? tweak = null)
    {
        await using var sink = await FakeBarako.StartAsync();
        await using var service = await ReferenceService.StartAsync(sink, defect);
        var options = OptionsFor(sink, defect);
        tweak?.Invoke(options);
        return await ServiceConformance.RunAsync(service.Client, options, cancellationToken: Ct);
    }

    private static List<string> Failed(ConformanceReport report) =>
        report.Results.Where(r => !r.Passed && !r.Skipped).Select(r => r.Id).ToList();

    [Fact]
    public void The_pack_names_fifteen_checks_once_each()
    {
        ServiceConformance.CheckIds.Should().HaveCount(15);
        ServiceConformance.CheckIds.Should().OnlyHaveUniqueItems();
        ServiceConformance.CheckIds.Should().OnlyContain(id => id.All(c => char.IsAsciiLetterLower(c) || c == '-'));
    }

    [Fact]
    public async Task A_service_that_keeps_every_rule_passes_every_check()
    {
        var report = await RunAgainstAsync(ServiceDefect.None);

        report.Results.Should().HaveCount(ServiceConformance.CheckIds.Count);
        report.Results.Select(r => r.Id).Should().Equal(ServiceConformance.CheckIds);
        report.Results.Should().OnlyContain(r => r.Passed && !r.Skipped, string.Join("; ", report.Results.Where(r => !r.Passed).Select(r => r.Id + ": " + r.Detail)));
        report.Passed.Should().BeTrue();
        report.AssertPassed();
    }

    private static readonly (ServiceDefect Defect, string Failing)[] DefectTable =
    [
        // The service answers 403 to everything, so every check that needs a delivery handled fails.
        (ServiceDefect.RefuseEveryDelivery, "valid-delivery-accepted,raw-body-is-verified,inside-window-accepted,duplicate-handled-once,concurrent-copy-not-lost,retry-after-failure-handled,slow-write-answers-in-time,write-carries-idempotency-key"),
        (ServiceDefect.ReserialiseBeforeVerifying, "raw-body-is-verified"),
        // One defect, three rules: a service that does not check the signature accepts a wrong one, an altered body and a missing one.
        (ServiceDefect.SkipSignatureCheck, "bad-signature-refused,tampered-body-refused,missing-header-refused"),
        (ServiceDefect.AcceptMissingSignature, "missing-header-refused"),
        (ServiceDefect.AcceptMissingTimestamp, "missing-header-refused"),
        (ServiceDefect.AcceptStaleTimestamps, "stale-timestamp-refused"),
        (ServiceDefect.AcceptFutureTimestamps, "future-timestamp-refused"),
        (ServiceDefect.NarrowWindow, "inside-window-accepted"),
        (ServiceDefect.SkipTenantCheck, "wrong-tenant-refused"),
        // Handling every copy also lets a copy through while the first is still being written.
        (ServiceDefect.HandleEveryCopy, "duplicate-handled-once,concurrent-copy-not-lost"),
        (ServiceDefect.AnswerCopyInProgress, "concurrent-copy-not-lost"),
        // Both lose the message when its write fails, which is also what the concurrent check ends on.
        (ServiceDefect.IgnoreWriteStatus, "retry-after-failure-handled,concurrent-copy-not-lost"),
        // A write that timed out is a failed write too, so the slow-write check ends on the same loss.
        (ServiceDefect.RememberBeforeWrite, "retry-after-failure-handled,concurrent-copy-not-lost,slow-write-answers-in-time"),
        (ServiceDefect.NoWriteTimeout, "slow-write-answers-in-time"),
        (ServiceDefect.DropIdempotencyKey, "write-carries-idempotency-key"),
        (ServiceDefect.DropBearer, "write-carries-idempotency-key"),
        (ServiceDefect.NoBodyCap, "oversized-body-refused"),
        (ServiceDefect.AcceptUnparseableTimestamp, "stale-timestamp-refused"),
        (ServiceDefect.RefuseDuplicates, "duplicate-handled-once"),
        // Answering 2xx with nothing written: every check that counts the write fails, and the ones that
        // wait for a write to be held or failed never see one.
        (ServiceDefect.NoWrite, "valid-delivery-accepted,duplicate-handled-once,concurrent-copy-not-lost,retry-after-failure-handled,slow-write-answers-in-time,write-carries-idempotency-key"),
        // Two results for one message, so every check that expects exactly one fails.
        (ServiceDefect.WriteTwice, "valid-delivery-accepted,duplicate-handled-once,concurrent-copy-not-lost,retry-after-failure-handled,slow-write-answers-in-time"),
        // A 409 is permanent to barakoCMS, so a copy answered that way is dead-lettered while the first can still fail.
        (ServiceDefect.RefuseCopyInProgress, "concurrent-copy-not-lost"),
        // barakoCMS resends the identical request after a 503, so a service that refuses a repeated signature loses the retry.
        (ServiceDefect.RejectRepeatedSignature, "retry-after-failure-handled"),
        // A retried write with another body under the same key is a 422 from barakoCMS.
        (ServiceDefect.VaryWriteBody, "retry-after-failure-handled"),
        // No cap, but a handler that refuses a payload key it does not know: a padded payload would pass for the wrong reason.
        (ServiceDefect.StrictNoCap, "oversized-body-refused"),
    ];

    public static TheoryData<ServiceDefect, string> Defects()
    {
        var data = new TheoryData<ServiceDefect, string>();
        foreach (var (defect, failing) in DefectTable)
        {
            data.Add(defect, failing);
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(Defects))]
    public async Task A_service_that_breaks_one_rule_fails_the_checks_that_guard_it_and_no_others(ServiceDefect defect, string failing)
    {
        var report = await RunAgainstAsync(defect);

        report.Results.Should().HaveCount(ServiceConformance.CheckIds.Count);
        Failed(report).Should().BeEquivalentTo(failing.Split(','), $"{defect} was the only thing wrong. Details: "
            + string.Join("; ", report.Results.Where(r => !r.Passed).Select(r => r.Id + ": " + r.Detail)));
        report.Passed.Should().BeFalse();
    }

    [Fact]
    public void Every_check_is_failed_by_at_least_one_defect()
    {
        var covered = DefectTable.SelectMany(row => row.Failing.Split(',')).ToHashSet();

        covered.Should().BeEquivalentTo(ServiceConformance.CheckIds, "a check that no defect fails has never been seen to fail");
    }

    [Fact]
    public async Task Only_runs_the_checks_it_is_given()
    {
        await using var sink = await FakeBarako.StartAsync();
        await using var service = await ReferenceService.StartAsync(sink, ServiceDefect.None);

        var report = await ServiceConformance.RunAsync(service.Client, OptionsFor(sink), ["bad-signature-refused", "wrong-tenant-refused"], Ct);

        report.Results.Select(r => r.Id).Should().Equal("bad-signature-refused", "wrong-tenant-refused");
        report.Results.Should().OnlyContain(r => r.Passed);
    }

    [Fact]
    public async Task A_skipped_check_is_reported_as_skipped_with_the_reason_and_is_not_run()
    {
        var report = await RunAgainstAsync(ServiceDefect.NoBodyCap, o => o.Skip["oversized-body-refused"] = "this service takes bodies up to 1 MiB");

        var skipped = report.Results.Single(r => r.Id == "oversized-body-refused");
        skipped.Skipped.Should().BeTrue();
        skipped.Passed.Should().BeFalse();
        skipped.Detail.Should().Be("this service takes bodies up to 1 MiB");
        Failed(report).Should().BeEmpty();
        report.Passed.Should().BeTrue();
    }

    [Fact]
    public async Task A_null_OversizeBytes_skips_the_oversized_check_and_says_so()
    {
        await using var sink = await FakeBarako.StartAsync();
        await using var service = await ReferenceService.StartAsync(sink, ServiceDefect.NoBodyCap);
        var options = new ConformanceOptions
        {
            Secret = ReferenceService.Secret,
            MessageType = "pay.compute",
            Payload = { ["entryId"] = "e-1" },
            Sink = sink,
            OversizeBytes = null,
        };

        var result = (await ServiceConformance.RunAsync(service.Client, options, ["oversized-body-refused"], Ct)).Results.Single();

        result.Skipped.Should().BeTrue();
        result.Detail.Should().Contain("OversizeBytes is null");
    }

    [Fact]
    public async Task A_check_id_that_does_not_exist_is_refused_so_a_typo_cannot_skip_nothing()
    {
        await using var sink = await FakeBarako.StartAsync();
        await using var service = await ReferenceService.StartAsync(sink, ServiceDefect.None);
        var options = OptionsFor(sink);
        options.Skip["oversize-body-refused"] = "typo";

        var skipTypo = () => ServiceConformance.RunAsync(service.Client, options, cancellationToken: Ct);
        var onlyTypo = () => ServiceConformance.RunAsync(service.Client, OptionsFor(sink), ["no-such-check"], Ct);

        (await skipTypo.Should().ThrowAsync<ArgumentException>()).WithMessage("*oversize-body-refused*bad-signature-refused*");
        (await onlyTypo.Should().ThrowAsync<ArgumentException>()).WithMessage("*no-such-check*");
    }

    [Fact]
    public async Task A_payload_the_handler_cannot_use_is_refused_before_anything_is_sent()
    {
        await using var sink = await FakeBarako.StartAsync();
        await using var service = await ReferenceService.StartAsync(sink, ServiceDefect.None);
        var options = new ConformanceOptions { Secret = ReferenceService.Secret, MessageType = "pay.compute", Sink = sink };

        var run = () => ServiceConformance.RunAsync(service.Client, options, cancellationToken: Ct);

        (await run.Should().ThrowAsync<ArgumentException>()).WithMessage("*Payload is empty*");
        sink.Writes().Should().BeEmpty();
    }

    [Fact]
    public async Task A_failed_run_throws_with_each_failed_check_the_request_sent_and_the_status_seen()
    {
        var report = await RunAgainstAsync(ServiceDefect.SkipTenantCheck);

        var thrown = Assert.Throws<ConformanceFailedException>(report.AssertPassed);

        thrown.Message.Should().Contain("failed 1 of 15 conformance checks");
        thrown.Message.Should().Contain("wrong-tenant-refused: POST /messages (a correctly signed delivery whose body names the tenant other-tenant-x) was answered 200");
        thrown.Message.Should().Contain("has to be refused with a 4xx");
        thrown.Message.Should().NotContain("valid-delivery-accepted");
    }

    [Fact]
    public void A_report_with_no_results_does_not_pass()
    {
        var report = new ConformanceReport(new List<CheckResult>());

        report.Passed.Should().BeFalse();
        Assert.Throws<ConformanceFailedException>(report.AssertPassed).Message.Should().Contain("No conformance check ran");
    }

    [Fact]
    public async Task A_run_where_every_check_was_skipped_is_not_a_pass_and_says_what_was_skipped()
    {
        await using var sink = await FakeBarako.StartAsync();
        await using var service = await ReferenceService.StartAsync(sink, ServiceDefect.None);
        var options = OptionsFor(sink);
        foreach (var id in ServiceConformance.CheckIds)
        {
            options.Skip[id] = "skipped in a test: " + id;
        }

        var all = await ServiceConformance.RunAsync(service.Client, options, cancellationToken: Ct);
        var one = await ServiceConformance.RunAsync(service.Client, options, ["bad-signature-refused"], Ct);

        all.Results.Should().HaveCount(15).And.OnlyContain(r => r.Skipped);
        all.Passed.Should().BeFalse();
        one.Passed.Should().BeFalse();
        var thrown = Assert.Throws<ConformanceFailedException>(all.AssertPassed);
        thrown.Message.Should().Contain("No conformance check ran");
        thrown.Message.Should().Contain("bad-signature-refused was skipped: skipped in a test: bad-signature-refused");
        thrown.Message.Should().Contain("oversized-body-refused was skipped: skipped in a test: oversized-body-refused");
        Assert.Throws<ConformanceFailedException>(one.AssertPassed).Message.Should().Contain("No conformance check ran");
    }

    // The pack signs with its own copy of the recipe. These hold it to the core's, so a change to the
    // core's signing or header names fails here rather than in every service that uses the pack.

    [Theory]
    [InlineData(1_700_000_000L, "whsec_test_not_a_real_secret", """{"messageId":"x"}""")]
    [InlineData(1_700_000_001L, "whsec_test_not_a_real_secret", "{\"name\":\"caf\u00e9 \u4e2d\u6587\"}\r\n")]
    [InlineData(0L, "a", "")]
    public void The_packs_signature_is_the_cores(long timestamp, string secret, string text)
    {
        var body = Encoding.UTF8.GetBytes(text);

        Signer.Sign(secret, timestamp, body).Should().Be(WebhookSigning.Sign(secret, timestamp, body));
        Signer.Sign(secret, timestamp.ToString(), body).Should().Be(WebhookSigning.Sign(secret, timestamp, body));
    }

    [Fact]
    public void The_pack_pins_the_value_the_service_templates_tests_pin()
    {
        Signer.Sign("whsec_test_not_a_real_secret", 1_700_000_000, Encoding.UTF8.GetBytes("""{"messageId":"x"}"""))
            .Should().Be("sha256=2c9e20bf2a050d7415aa8932b565676f1269c91620a1b47c6699ef030f23a539");
    }

    [Fact]
    public void The_packs_header_names_are_the_ones_the_core_sends()
    {
        Signer.SignatureHeader.Should().Be(WebhookSigning.SignatureHeader);
        Signer.TimestampHeader.Should().Be(WebhookSigning.TimestampHeader);
        Signer.DeliveryHeader.Should().Be(WebhookSigning.DeliveryHeader);
        Signer.TenantHeader.Should().Be(WebhookSigning.TenantHeader);
        Signer.TopicHeader.Should().Be(SignedHttpOutboxTransport.TopicHeader);
        Signer.MessageTypeHeader.Should().Be(SignedHttpOutboxTransport.MessageTypeHeader);
    }

    // The pack reads a reply the way the core's transport does. The transport is run against a stub
    // receiver for every status, and the pack's rule has to reach the same verdict.
    [Fact]
    public async Task The_packs_reading_of_a_status_is_the_transports()
    {
        var disagree = new List<string>();
        for (var status = 200; status <= 599; status++)
        {
            if (status is >= 300 and < 400)
            {
                continue;
            }

            var sent = await SendThroughTransportAsync(status);
            var transport = sent.Delivered ? Answer.Accepted : sent.Permanent ? Answer.Refused : Answer.Retryable;
            if (Reply.Classify(status) != transport)
            {
                disagree.Add($"{status}: the transport says {transport}, the pack says {Reply.Classify(status)}");
            }
        }

        disagree.Should().BeEmpty();

        // A redirect is not followed or accepted by the transport, and no check of the pack accepts one.
        var redirect = await SendThroughTransportAsync(302);
        redirect.Delivered.Should().BeFalse();
        Reply.Classify(302).Should().Be(Answer.Other);
    }

    private static async Task<OutboxSendResult> SendThroughTransportAsync(int status)
    {
        var guard = new OutboundAddressGuard(isBlocked: _ => false);
        using var client = new HttpClient(new StatusHandler(status));
        var transport = new SignedHttpOutboxTransport(
            new StubClientFactory(client), new NoSecrets(), guard, new ConfigurationBuilder().Build(),
            NullLogger<SignedHttpOutboxTransport>.Instance);
        var message = new OutboxMessage
        {
            Id = Guid.NewGuid(),
            Tenant = "default",
            ContentType = "entry",
            ContentId = Guid.NewGuid(),
            Topic = "conformance",
            MessageType = "pay.compute",
            Url = "http://127.0.0.1:9/messages",
            Body = "{}",
        };

        return await transport.SendAsync(message, Ct);
    }

    private sealed class StatusHandler(int status) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage((HttpStatusCode)status));
    }

    private sealed class StubClientFactory(HttpClient client) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => client;
    }

    private sealed class NoSecrets : ISecretProtector
    {
        public string Protect(string plaintext) => plaintext;

        public string? Unprotect(string protectedValue) => protectedValue;
    }

    [Fact]
    public void The_packs_envelope_has_the_fields_a_Publish_step_writes()
    {
        var id = Guid.NewGuid();
        var body = Envelope.Compact(id, DateTimeOffset.UtcNow, "pay.compute", "default", new Dictionary<string, string> { ["a"] = "1" });

        using var doc = JsonDocument.Parse(body);
        doc.RootElement.EnumerateObject().Select(p => p.Name).Should().Equal("messageId", "topic", "messageType", "tenant", "createdAt", "payload");
        doc.RootElement.GetProperty("messageId").GetGuid().Should().Be(id);
        doc.RootElement.GetProperty("payload").GetProperty("a").GetString().Should().Be("1");
        // The offset is written the way core writes a DateTimeOffset, not as a Z.
        doc.RootElement.GetProperty("createdAt").GetString().Should().EndWith("+00:00");
    }

    [Fact]
    public void The_pretty_body_has_CRLF_line_ends_and_an_escape_and_still_reads_as_the_message()
    {
        var id = Guid.NewGuid();
        var body = Envelope.Pretty(id, DateTimeOffset.UtcNow, "pay.compute", "default", new Dictionary<string, string> { ["a"] = "1" });
        var text = Encoding.UTF8.GetString(body);

        text.Should().Contain("\r\n  \"messageId\"");
        text.Should().Contain("\\u00e9");
        using var doc = JsonDocument.Parse(body);
        doc.RootElement.GetProperty("messageId").GetGuid().Should().Be(id);
        doc.RootElement.GetProperty("topic").GetString().Should().Be("caf\u00e9");
        doc.RootElement.GetProperty("createdAt").GetString().Should().EndWith("+00:00");
    }

    [Fact]
    public void The_oversized_body_is_exactly_the_size_asked_for_and_still_valid_JSON()
    {
        var body = Envelope.Oversized(Guid.NewGuid(), DateTimeOffset.UtcNow, "pay.compute", "default", new Dictionary<string, string> { ["a"] = "1" }, ConformanceOptions.DefaultOversizeBytes);

        body.Length.Should().Be(64 * 1024 + 1);
        using var doc = JsonDocument.Parse(body);
        doc.RootElement.GetProperty("payload").EnumerateObject().Select(p => p.Name + "=" + p.Value.GetString()).Should().Equal("a=1");
        // Padding is white space, so the message is the one an unpadded body carries.
        var bare = Envelope.Compact(doc.RootElement.GetProperty("messageId").GetGuid(), doc.RootElement.GetProperty("createdAt").GetDateTimeOffset(), "pay.compute", "default", new Dictionary<string, string> { ["a"] = "1" });
        Encoding.UTF8.GetString(body).Replace(" ", "").Should().Be(Encoding.UTF8.GetString(bare));
        Envelope.Oversized(Guid.NewGuid(), DateTimeOffset.UtcNow, "pay.compute", "default", new Dictionary<string, string> { ["a"] = "1" }, 10).Length.Should().BeGreaterThan(10);
    }

    [Fact]
    public void A_tampered_body_differs_by_one_digit_of_createdAt_and_nothing_else()
    {
        var id = Guid.NewGuid();
        var payload = new Dictionary<string, string> { ["status"] = "approved" };
        var original = Envelope.Compact(id, DateTimeOffset.UtcNow, "pay.compute", "default", payload);

        var tampered = Envelope.Tampered(original)!;

        tampered.Length.Should().Be(original.Length);
        Enumerable.Range(0, original.Length).Count(i => original[i] != tampered[i]).Should().Be(1);
        using var before = JsonDocument.Parse(original);
        using var after = JsonDocument.Parse(tampered);
        after.RootElement.GetProperty("messageId").GetGuid().Should().Be(id);
        after.RootElement.GetProperty("payload").GetProperty("status").GetString().Should().Be("approved");
        after.RootElement.GetProperty("createdAt").GetString().Should().NotBe(before.RootElement.GetProperty("createdAt").GetString());
        after.RootElement.GetProperty("createdAt").GetDateTimeOffset().Should().NotBe(default);
        Envelope.Tampered("""{"name":"x"}"""u8.ToArray()).Should().BeNull();
        Envelope.Tampered("""{"createdAt":"no-digit"}"""u8.ToArray()).Should().BeNull();
        Encoding.UTF8.GetString(Envelope.Tampered("""{"createdAt":"2026-09"}"""u8.ToArray())!).Should().Be("""{"createdAt":"2026-00"}""");
    }

    // The fake barakoCMS the pack hands out.

    private static HttpRequestMessage Write(string key = "k-1") =>
        new(HttpMethod.Post, "/api/contents")
        {
            Content = JsonContent.Create(new { contentType = "payResult" }),
            Headers = { { "Idempotency-Key", key }, { "Authorization", "Bearer bcms_x" } },
        };

    [Fact]
    public async Task The_sink_answers_a_write_201_and_records_its_key_and_bearer()
    {
        await using var sink = await FakeBarako.StartAsync();
        using var http = new HttpClient { BaseAddress = sink.Url };

        using var response = await http.SendAsync(Write(), Ct);

        response.StatusCode.Should().Be(HttpStatusCode.Created);
        var write = sink.Writes().Should().ContainSingle().Subject;
        write.IdempotencyKey.Should().Be("k-1");
        write.HasBearer.Should().BeTrue();
        sink.SuccessfulWrites().Should().Be(1);
    }

    [Fact]
    public async Task FailNext_answers_the_next_write_with_that_status_and_then_goes_back_to_201()
    {
        await using var sink = await FakeBarako.StartAsync();
        using var http = new HttpClient { BaseAddress = sink.Url };
        sink.FailNext(503);

        using var first = await http.SendAsync(Write(), Ct);
        using var second = await http.SendAsync(Write(), Ct);

        first.StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable);
        second.StatusCode.Should().Be(HttpStatusCode.Created);
        sink.Writes().Should().HaveCount(2);
        sink.SuccessfulWrites().Should().Be(1);
    }

    [Fact]
    public async Task HoldNext_keeps_a_write_waiting_until_Release_answers_it()
    {
        await using var sink = await FakeBarako.StartAsync();
        using var http = new HttpClient { BaseAddress = sink.Url };
        sink.HoldNext();

        var pending = http.SendAsync(Write(), Ct);
        (await sink.WaitForHeldAsync(pending, TimeSpan.FromSeconds(5), Ct)).Should().BeTrue();
        pending.IsCompleted.Should().BeFalse();

        sink.Release(202);
        using var response = await pending;

        response.StatusCode.Should().Be(HttpStatusCode.Accepted);
    }

    [Fact]
    public async Task A_held_write_the_caller_gives_up_on_is_recorded_as_aborted_and_Reset_clears_the_record()
    {
        await using var sink = await FakeBarako.StartAsync();
        using var http = new HttpClient { BaseAddress = sink.Url };
        sink.HoldNext();
        using var giveUp = CancellationTokenSource.CreateLinkedTokenSource(Ct);

        var pending = http.SendAsync(Write(), giveUp.Token);
        (await sink.WaitForHeldAsync(pending, TimeSpan.FromSeconds(5), Ct)).Should().BeTrue();
        await giveUp.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);

        for (var waited = 0; waited < 100 && !sink.Writes().Single().Aborted; waited++)
        {
            await Task.Delay(50, Ct);
        }

        sink.Writes().Single().Aborted.Should().BeTrue();
        sink.SuccessfulWrites().Should().Be(0);
        sink.Reset();
        sink.Writes().Should().BeEmpty();
    }
}
