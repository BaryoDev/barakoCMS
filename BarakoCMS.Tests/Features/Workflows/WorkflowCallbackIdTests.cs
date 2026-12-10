using System.Net;
using barakoCMS.Features.Workflows;
using barakoCMS.Features.Workflows.Callbacks;
using barakoCMS.Infrastructure.Security;
using barakoCMS.Infrastructure.Services;
using barakoCMS.Models;
using FluentAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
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
    public void Only_a_resuming_step_that_names_resumeOn_is_a_callback_step()
    {
        var plain = new Dictionary<string, string> { ["Request"] = "x" };
        var callback = new Dictionary<string, string> { ["Request"] = "x", ["resumeon"] = "Callback" };
        var other = new Dictionary<string, string> { ["Request"] = "x", ["ResumeOn"] = "poll" };

        CallbackAttempts.WantsCallback("Request", plain).Should().BeFalse();
        CallbackAttempts.WantsCallback("Request", callback).Should().BeTrue("the name and the value are read in any casing");
        CallbackAttempts.WantsCallback("Webhook", callback).Should().BeTrue("a Webhook step resumes on a callback too");
        CallbackAttempts.WantsCallback("Publish", callback).Should().BeTrue("so does a Publish step");
        CallbackAttempts.WantsCallback("Email", callback).Should().BeFalse("only Request, Webhook and Publish steps can resume on a callback");
        CallbackAttempts.NamesResumeOn("Request", other).Should().BeTrue();
        CallbackAttempts.WantsCallback("Request", other).Should().BeFalse();
    }

    [Fact]
    public void The_rate_limit_partition_does_not_grow_with_the_slugs_a_caller_makes_up()
    {
        string KeyOf(string tenant, string ip, bool multi)
        {
            var services = new Microsoft.Extensions.DependencyInjection.ServiceCollection();
            services.AddSingleton(new barakoCMS.Infrastructure.Multitenancy.TenancyOptions
            {
                Mode = multi ? barakoCMS.Infrastructure.Multitenancy.TenancyMode.Multi : barakoCMS.Infrastructure.Multitenancy.TenancyMode.Single,
            });
            var context = new DefaultHttpContext { RequestServices = services.BuildServiceProvider() };
            context.Request.RouteValues["tenant"] = tenant;
            context.Connection.RemoteIpAddress = IPAddress.Parse(ip);
            return RateLimitSetup.WorkflowCallbackPartitionKey(context);
        }

        var made = Enumerable.Range(0, 5000).Select(i => KeyOf($"slug-{i}", "10.0.0.1", multi: true)).Distinct().ToList();
        made.Count.Should().BeLessThanOrEqualTo(RateLimitSetup.WorkflowCallbackBuckets, "varying the slug cannot make a new limiter each time");

        Enumerable.Range(0, 500).Select(i => KeyOf($"not a tenant {i}/../", "10.0.0.1", multi: true)).Distinct()
            .Should().HaveCount(1, "a value that is not shaped like a tenant shares one bucket");
        Enumerable.Range(0, 500).Select(i => KeyOf($"slug-{i}", "10.0.0.1", multi: false)).Distinct()
            .Should().HaveCount(1, "a single-tenant deployment has one key");

        KeyOf("acme", "10.0.0.1", true).Should().Be(KeyOf("ACME", "10.0.0.1", true), "a tenant handle is read in lowercase");
        KeyOf("acme", "10.0.0.1", true).Should().NotBe(KeyOf("acme", "10.0.0.2", true), "callers still have a bucket each");
    }

    private static WorkflowRun RunOf(params WorkflowActionAttempt[] attempts)
    {
        var run = new WorkflowRun { Id = Guid.NewGuid(), WorkflowName = "w", ContentType = "t" };
        for (var i = 0; i < attempts.Length; i++)
        {
            attempts[i].Ordinal = i;
            run.Actions.Add(attempts[i]);
        }

        run.Recompute();
        return run;
    }

    [Fact]
    public void A_wait_step_after_a_callback_step_keeps_its_own_parked_key_and_the_callback_does_not_take_its_place()
    {
        var id = CallbackIds.NewId();
        var callback = ParkedOn(id);
        callback.Status = AttemptStatus.Succeeded;
        callback.Wait!.ResumedBy = WorkflowResume.ConditionMet;
        var wait = new WorkflowActionAttempt
        {
            ActionType = "Wait",
            Status = AttemptStatus.Parked,
            Wait = new WorkflowWait { Kind = "EntryState", Key = "entry-key", Description = "d", Deadline = DateTimeOffset.UtcNow.AddHours(1) },
        };

        var run = RunOf(callback, wait);

        run.ParkedKey.Should().Be("entry-key", "the index meant for the runs that are waiting holds the wait's own key");
        run.UsedCallbackKey.Should().Be(CallbackIds.Hash(id));

        wait.Wait!.Key = null!;
        run.Recompute();
        run.ParkedKey.Should().BeNull("a wait with no key does not fall back to the hash of an old callback");
    }

    [Fact]
    public void A_run_holds_a_callbacks_key_as_parked_only_while_the_callback_is_open_and_as_used_after()
    {
        var id = CallbackIds.NewId();
        var step = ParkedOn(id);

        var parked = RunOf(step);
        parked.ParkedKey.Should().Be(CallbackIds.Hash(id));
        parked.UsedCallbackKey.Should().BeNull();

        var sending = RunOf(new WorkflowActionAttempt
        {
            ActionType = "Request",
            Status = AttemptStatus.Running,
            Wait = new WorkflowWait { Kind = WorkflowWait.CallbackKind, Key = CallbackIds.Hash(id), Deadline = DateTimeOffset.UtcNow.AddHours(1) },
        });
        sending.ParkedKey.Should().Be(CallbackIds.Hash(id), "a callback can come before the send is recorded");

        step.Wait!.ResumedBy = WorkflowResume.ConditionMet;
        step.Status = AttemptStatus.Succeeded;
        parked.Recompute();
        parked.ParkedKey.Should().BeNull();
        parked.UsedCallbackKey.Should().Be(CallbackIds.Hash(id), "a repeat is still found, and answered 200");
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

    // ---- A derived id: the id of a step whose message is sent later by the outbox ---------------------

    private const string RingMaterial = "ring-material-for-the-derived-callback-id-tests-0001";
    private const string OtherMaterial = "other-material-for-the-derived-callback-id-tests-0002";

    private static KeyRing RingOf(params string[] keysOldestFirst)
    {
        var settings = new Dictionary<string, string?>();
        for (var i = 0; i < keysOldestFirst.Length; i++)
        {
            settings[$"Secrets:Keys:k{i}"] = keysOldestFirst[i];
        }

        settings["Secrets:CurrentKey"] = $"k{keysOldestFirst.Length - 1}";

        return KeyRing.FromConfiguration(new ConfigurationBuilder().AddInMemoryCollection(settings).Build(), "Secrets", null, true);
    }

    private static string DerivedBy(KeyRing ring, string tenant = "default", Guid? run = null, int ordinal = 0, string nonce = "n0nce") =>
        CallbackIds.Derive(ring, tenant, run ?? Guid.Empty, ordinal, nonce).First();

    [Fact]
    public void A_derived_id_is_shaped_like_any_other_id_and_is_the_same_for_the_same_inputs()
    {
        var ring = RingOf(RingMaterial);
        var run = Guid.NewGuid();
        var nonce = CallbackIds.NewNonce();

        var id = DerivedBy(ring, run: run, nonce: nonce);

        CallbackIds.LooksLikeId(id).Should().BeTrue();
        DerivedBy(ring, run: run, nonce: nonce).Should().Be(id, "a redelivery derives the id it derived before");
        CallbackIds.NewNonce().Should().NotBe(nonce);
    }

    [Fact]
    public void A_derived_id_changes_with_the_tenant_the_run_the_step_the_nonce_and_the_key()
    {
        var ring = RingOf(RingMaterial);
        var run = Guid.NewGuid();
        var id = DerivedBy(ring, "acme", run, 1, "nonce-a");

        new[]
        {
            DerivedBy(ring, "other", run, 1, "nonce-a"),
            DerivedBy(ring, "acme", Guid.NewGuid(), 1, "nonce-a"),
            DerivedBy(ring, "acme", run, 2, "nonce-a"),
            DerivedBy(ring, "acme", run, 1, "nonce-b"),
            DerivedBy(RingOf(OtherMaterial), "acme", run, 1, "nonce-a"),
        }.Should().NotContain(id).And.OnlyHaveUniqueItems("a message of one tenant never gives the id of a run of another");
    }

    [Fact]
    public void The_key_a_derivation_uses_is_not_the_key_that_encrypts_and_is_not_the_material()
    {
        var ring = RingOf(RingMaterial);

        var derived = ring.DerivedKeys(CallbackIds.DerivationContext).Should().ContainSingle().Subject;

        derived.Should().NotEqual(AesGcmEnvelope.DeriveKey(RingMaterial), "what derives is not what encrypts");
        derived.Should().NotEqual(System.Text.Encoding.UTF8.GetBytes(RingMaterial));
        ring.DerivedKeys("another purpose").Single().Should().NotEqual(derived, "each purpose has its own key");
    }

    [Fact]
    public void Every_key_of_a_rotated_ring_derives_and_the_current_key_comes_first()
    {
        var before = RingOf(RingMaterial);
        var after = RingOf(RingMaterial, OtherMaterial);

        var ids = CallbackIds.Derive(after, "default", Guid.Empty, 0, "n0nce").ToList();

        ids.Should().HaveCount(2).And.OnlyHaveUniqueItems();
        ids[1].Should().Be(DerivedBy(before), "an id derived before the rotation is still one of the ring's");
        ids[0].Should().NotBe(ids[1], "the current key is the first one tried");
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
