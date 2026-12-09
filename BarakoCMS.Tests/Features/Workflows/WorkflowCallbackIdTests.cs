using System.Net;
using barakoCMS.Features.Workflows;
using barakoCMS.Features.Workflows.Callbacks;
using barakoCMS.Infrastructure.Security;
using barakoCMS.Infrastructure.Services;
using barakoCMS.Models;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace BarakoCMS.Tests.Features.Workflows;

/// <summary>
/// Issue #1267, slice 1: the shape of a callback id, how it is hashed and compared, and the parts of the
/// route that need no host.
/// </summary>
public class WorkflowCallbackIdTests
{
    [Fact]
    public void A_new_id_is_32_random_bytes_as_43_url_safe_characters()
    {
        var ids = Enumerable.Range(0, 50).Select(_ => CallbackIds.NewId()).ToList();

        ids.Should().OnlyHaveUniqueItems();
        ids.Should().OnlyContain(id => id.Length == CallbackIds.IdLength && CallbackIds.LooksLikeId(id));
        ids.Should().OnlyContain(id => !id.Contains('/') && !id.Contains('+') && !id.Contains('='));
    }

    [Fact]
    public void The_hash_is_lowercase_sha256_hex_and_is_not_the_id()
    {
        var id = CallbackIds.NewId();
        var hash = CallbackIds.Hash(id);

        hash.Should().HaveLength(CallbackIds.HashLength).And.MatchRegex("^[0-9a-f]{64}$");
        hash.Should().NotContain(id);
        CallbackIds.Hash(id).Should().Be(hash, "the same id always finds the same wait");
        CallbackIds.Hash(CallbackIds.NewId()).Should().NotBe(hash);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("short")]
    [InlineData("a/b")]
    [InlineData("..%2F..%2Fetc%2Fpasswd")]
    [InlineData("!!!!!!!!!!!!!!!!!!!!!!!!!!!!!!!!!!!!!!!!!!!")]
    [InlineData("AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA=")]
    [InlineData("AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA+")]
    [InlineData("AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAé")]
    public void A_string_that_is_not_an_id_is_not_looked_up(string? text) =>
        CallbackIds.LooksLikeId(text).Should().BeFalse();

    [Fact]
    public void An_id_of_two_kilobytes_is_not_an_id() =>
        CallbackIds.LooksLikeId(new string('A', 2048)).Should().BeFalse();

    [Theory]
    [InlineData("default", true)]
    [InlineData("acme-1", true)]
    [InlineData("", false)]
    [InlineData("a/b", false)]
    [InlineData("a b", false)]
    public void A_tenant_in_the_address_is_a_short_handle(string tenant, bool expected) =>
        CallbackIds.LooksLikeTenant(tenant).Should().Be(expected);

    [Fact]
    public void A_tenant_longer_than_a_handle_may_be_is_refused() =>
        CallbackIds.LooksLikeTenant(new string('a', CallbackIds.MaxTenantLength + 1)).Should().BeFalse();

    [Fact]
    public void Hashes_are_compared_whole_and_a_missing_one_matches_nothing()
    {
        var hash = CallbackIds.Hash(CallbackIds.NewId());

        CallbackIds.SameHash(hash, hash).Should().BeTrue();
        CallbackIds.SameHash(hash, CallbackIds.Hash(CallbackIds.NewId())).Should().BeFalse();
        CallbackIds.SameHash(null, hash).Should().BeFalse();
        CallbackIds.SameHash(hash[..^1], hash).Should().BeFalse();
    }

    [Fact]
    public void The_address_is_the_public_url_the_tenant_and_the_id()
    {
        var id = CallbackIds.NewId();

        CallbackIds.UrlFor("https://cms.example.test", "acme", id)
            .Should().Be($"https://cms.example.test/api/workflow-callbacks/acme/{id}");
    }

    [Fact]
    public void The_handoff_never_prints_the_id()
    {
        var id = CallbackIds.NewId();
        var handoff = new CallbackHandoff(id, CallbackIds.Hash(id), DateTimeOffset.UtcNow.AddHours(1), $"https://x.test/{id}");

        handoff.ToString().Should().NotContain(id);
        $"{handoff}".Should().NotContain(id);
    }

    [Fact]
    public void A_failed_step_that_no_callback_ended_drops_its_wait_which_voids_the_address()
    {
        var attempt = ParkedOn(CallbackIds.NewId());

        CallbackAttempts.Settle(attempt, AttemptStatus.Failed);

        attempt.Wait.Should().BeNull();
    }

    [Fact]
    public void A_wait_a_callback_ended_is_kept_so_the_step_does_not_send_again()
    {
        var attempt = ParkedOn(CallbackIds.NewId());
        attempt.Wait!.ResumedBy = WorkflowResume.ConditionMet;
        attempt.Wait.Received = new() { ["plan"] = "ship it" };

        CallbackAttempts.Settle(attempt, AttemptStatus.Failed);
        attempt.Wait.Should().NotBeNull();
        attempt.Wait!.Received.Should().NotBeNull("the failed second half may be tried again");

        CallbackAttempts.Settle(attempt, AttemptStatus.Succeeded);
        attempt.Wait!.Received.Should().BeNull("the values are on the outputs now, and the wait does not keep a second copy");
    }

    [Fact]
    public void A_callback_that_came_before_the_send_was_recorded_is_seen_when_the_step_asks_to_park()
    {
        var id = CallbackIds.NewId();
        var attempt = ParkedOn(id);
        attempt.Status = AttemptStatus.Running;
        attempt.Wait!.ResumedBy = WorkflowResume.ConditionMet;

        var asked = new WorkflowWait { Kind = WorkflowWait.CallbackKind, Key = CallbackIds.Hash(id) };
        var another = new WorkflowWait { Kind = WorkflowWait.CallbackKind, Key = CallbackIds.Hash(CallbackIds.NewId()) };

        CallbackAttempts.ResumedBeforeParking(attempt, asked).Should().BeTrue();
        CallbackAttempts.ResumedBeforeParking(attempt, another).Should().BeFalse("a wait of another address is not the one that was ended");
    }

    [Fact]
    public void Only_a_request_that_names_resumeOn_is_a_callback_step()
    {
        var plain = new Dictionary<string, string> { ["Request"] = "x" };
        var callback = new Dictionary<string, string> { ["Request"] = "x", ["resumeon"] = "Callback" };
        var other = new Dictionary<string, string> { ["Request"] = "x", ["ResumeOn"] = "poll" };

        CallbackAttempts.WantsCallback("Request", plain).Should().BeFalse();
        CallbackAttempts.WantsCallback("Request", callback).Should().BeTrue("the name and the value are read in any casing");
        CallbackAttempts.WantsCallback("Webhook", callback).Should().BeFalse();
        CallbackAttempts.NamesResumeOn("Request", other).Should().BeTrue();
        CallbackAttempts.WantsCallback("Request", other).Should().BeFalse();
    }

    [Fact]
    public void The_rate_limit_partition_is_the_tenant_in_the_address_and_the_caller()
    {
        string KeyOf(string tenant, string ip)
        {
            var context = new DefaultHttpContext();
            context.Request.RouteValues["tenant"] = tenant;
            context.Connection.RemoteIpAddress = IPAddress.Parse(ip);
            return RateLimitSetup.WorkflowCallbackPartitionKey(context);
        }

        KeyOf("acme", "10.0.0.1").Should().Be(KeyOf("ACME", "10.0.0.1"), "a tenant handle is read in lowercase");
        KeyOf("acme", "10.0.0.1").Should().NotBe(KeyOf("other", "10.0.0.1"));
        KeyOf("acme", "10.0.0.1").Should().NotBe(KeyOf("acme", "10.0.0.2"));
        KeyOf(new string('a', 500), "10.0.0.1").Length.Should().BeLessThan(200, "the partitions a caller can make up are bounded by what it may send");
    }

    [Fact]
    public void An_execution_log_holds_the_type_of_a_failure_and_no_parameter_it_does_not_know()
    {
        var id = CallbackIds.NewId();
        var parameters = new Dictionary<string, string>
        {
            ["Request"] = "start-render",
            ["ResumeOn"] = "callback",
            ["Notify"] = $"https://cms.example.test/api/workflow-callbacks/default/{id}",
        };
        var debugger = new WorkflowDebugger(null!, NullLogger<WorkflowDebugger>.Instance);
        var log = debugger.StartExecution(Guid.NewGuid(), Guid.NewGuid());

        debugger.LogActionFailure(
            log, "Request", System.Diagnostics.Stopwatch.StartNew(), new InvalidOperationException($"the service echoed {id}"), parameters);

        System.Text.Json.JsonSerializer.Serialize(log).Should().NotContain(id);
        log.Actions.Single().ErrorMessage.Should().Be(nameof(InvalidOperationException));
    }

    private static WorkflowActionAttempt ParkedOn(string id) => new()
    {
        ActionType = "Request",
        Status = AttemptStatus.Parked,
        Wait = new WorkflowWait
        {
            Kind = WorkflowWait.CallbackKind,
            Key = CallbackIds.Hash(id),
            Description = "a callback",
            Deadline = DateTimeOffset.UtcNow.AddHours(1),
        },
    };
}
