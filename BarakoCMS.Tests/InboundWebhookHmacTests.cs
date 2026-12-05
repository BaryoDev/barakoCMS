using System.Security.Cryptography;
using System.Text;
using barakoCMS.Core.Interfaces;
using barakoCMS.Infrastructure.Services;
using FluentAssertions;
using Microsoft.Extensions.Logging;
using Xunit;

namespace BarakoCMS.Tests;

public class InboundWebhookHmacTests
{
    private const string Secret = "plain-shared-secret";
    private const string Body = "{\"event\":\"paid\"}";
    private static readonly DateTimeOffset Now = new(2026, 11, 3, 12, 0, 0, TimeSpan.Zero);

    private static string Sign(string signed)
    {
        using var hmac = new HMACSHA256(Encoding.UTF8.GetBytes(Secret));
        return "sha256=" + Convert.ToHexString(hmac.ComputeHash(Encoding.UTF8.GetBytes(signed))).ToLowerInvariant();
    }

    private static InboundWebhookRequest BodyOnly(bool allow = false, string provider = "test") =>
        new(provider, InboundWebhookScheme.Hmac, Secret, Body,
            new Dictionary<string, string> { ["X-Signature"] = Sign(Body) })
        {
            AllowBodyOnlySignature = allow,
        };

    private static InboundWebhookRequest Timestamped(DateTimeOffset signedAt)
    {
        var ts = signedAt.ToUnixTimeSeconds().ToString();
        return new("test", InboundWebhookScheme.Hmac, Secret, Body,
            new Dictionary<string, string> { ["X-Signature"] = Sign($"{ts}.{Body}"), ["X-Timestamp"] = ts })
        {
            TimestampHeader = "X-Timestamp",
        };
    }

    [Fact]
    public void A_correct_body_only_signature_is_refused_without_the_opt_in()
    {
        InboundWebhookVerifier.Check(BodyOnly(), Now).Should().Be(InboundWebhookOutcome.BadSignature);
    }

    [Fact]
    public void A_wrong_body_only_signature_is_refused()
    {
        var forged = BodyOnly() with { Body = "{\"event\":\"refunded\"}" };

        InboundWebhookVerifier.Check(forged, Now).Should().Be(InboundWebhookOutcome.BadSignature);
    }

    [Fact]
    public void A_refused_body_only_receiver_is_logged_once_per_provider()
    {
        var log = new WarningLog();
        var verifier = new InboundWebhookVerifier(null!, log);
        string first = "warn-" + Guid.NewGuid().ToString("N"), second = "warn-" + Guid.NewGuid().ToString("N");

        verifier.Verify(BodyOnly(provider: first), Now).Should().Be(InboundWebhookOutcome.BadSignature);
        verifier.Verify(BodyOnly(provider: first), Now);
        verifier.Verify(BodyOnly(provider: second), Now);
        verifier.Verify(BodyOnly(allow: true, provider: "warn-" + Guid.NewGuid().ToString("N")), Now);

        log.Messages.Should().HaveCount(2);
        log.Messages[0].Should().Contain(first).And.Contain("was refused");
        log.Messages[1].Should().Contain(second);
    }

    [Fact]
    public void The_refusal_log_line_holds_no_signature_secret_or_body()
    {
        var log = new WarningLog();
        var verifier = new InboundWebhookVerifier(null!, log);
        var provider = "leak-" + Guid.NewGuid().ToString("N");
        var request = BodyOnly(provider: provider);

        verifier.Verify(request, Now).Should().Be(InboundWebhookOutcome.BadSignature);

        var line = log.Messages.Should().ContainSingle().Subject;
        line.Should().Contain(provider).And.Contain("was refused");
        line.Should().NotContain(Sign(Body)).And.NotContain(Sign(Body)["sha256=".Length..])
            .And.NotContain(Secret).And.NotContain(Body).And.NotContain("paid");
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public void A_blank_secret_is_refused_without_blaming_the_missing_timestamp(string secret)
    {
        var log = new WarningLog();
        var verifier = new InboundWebhookVerifier(null!, log);
        var request = BodyOnly(provider: "blank-" + Guid.NewGuid().ToString("N")) with { Secret = secret };

        verifier.Verify(request, Now).Should().Be(InboundWebhookOutcome.BadSignature);

        log.Messages.Should().BeEmpty();
    }

    [Fact]
    public async Task A_body_only_request_without_the_opt_in_is_refused_before_the_handler_runs()
    {
        var verifier = new InboundWebhookVerifier(null!, new WarningLog());
        var ran = false;

        var outcome = await verifier.ReceiveAsync(
            BodyOnly(provider: "recv-" + Guid.NewGuid().ToString("N")),
            _ => { ran = true; return Task.CompletedTask; },
            CancellationToken.None);

        outcome.Should().Be(InboundWebhookOutcome.BadSignature);
        ran.Should().BeFalse();
    }

    private sealed class WarningLog : ILogger<InboundWebhookVerifier>
    {
        public List<string> Messages { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (logLevel == LogLevel.Warning) Messages.Add(formatter(state, exception));
        }
    }

    [Fact]
    public void A_timestamped_signature_inside_the_window_is_accepted()
    {
        InboundWebhookVerifier.Check(Timestamped(Now.AddMinutes(-4)), Now).Should().Be(InboundWebhookOutcome.Processed);
    }

    [Fact]
    public void A_timestamped_signature_outside_the_window_is_refused()
    {
        InboundWebhookVerifier.Check(Timestamped(Now.AddMinutes(-6)), Now).Should().Be(InboundWebhookOutcome.OutsideWindow);
        InboundWebhookVerifier.Check(Timestamped(Now.AddMinutes(6)), Now).Should().Be(InboundWebhookOutcome.OutsideWindow);
    }

    [Fact]
    public void A_body_only_signature_is_accepted_when_the_receiver_allows_it()
    {
        InboundWebhookVerifier.Check(BodyOnly(allow: true), Now).Should().Be(InboundWebhookOutcome.Processed);
    }

    [Fact]
    public void Allowing_a_body_only_signature_does_not_loosen_a_receiver_that_names_a_timestamp_header()
    {
        var stale = Timestamped(Now.AddHours(-1)) with { AllowBodyOnlySignature = true };

        InboundWebhookVerifier.Check(stale, Now).Should().Be(InboundWebhookOutcome.OutsideWindow);
    }
}
