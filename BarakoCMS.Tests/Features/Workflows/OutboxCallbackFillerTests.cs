using System.Text.Json;
using barakoCMS.Features.Workflows.Callbacks;
using barakoCMS.Features.Workflows.Outbox;
using barakoCMS.Infrastructure.Security;
using barakoCMS.Models;
using FluentAssertions;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace BarakoCMS.Tests.Features.Workflows;

/// <summary>
/// Issue #1268, slice 2: the sender gives a Publish message its one-time address on a copy, signs and
/// sends the copy, derives the same id for every redelivery, and refuses a message the address cannot be
/// made for with a reason that names nothing secret.
/// </summary>
public class OutboxCallbackFillerTests
{
    private const string MaterialA = "filler-material-a-for-the-callback-address-tests-001";
    private const string MaterialB = "filler-material-b-for-the-callback-address-tests-002";
    private const string Route = "https://cms.example.test/api/workflow-callbacks/default";

    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    private static SecretProtector ProtectorOf(params string[] keysOldestFirst)
    {
        var settings = new Dictionary<string, string?>();
        for (var i = 0; i < keysOldestFirst.Length; i++)
        {
            settings[$"Secrets:Keys:k{i}"] = keysOldestFirst[i];
        }

        settings["Secrets:CurrentKey"] = $"k{keysOldestFirst.Length - 1}";
        return new SecretProtector(new ConfigurationBuilder().AddInMemoryCollection(settings).Build());
    }

    private static KeyRing RingOf(SecretProtector protector) => ((IKeyRingProtector)protector).Ring;

    /// <summary>A message as the Publish step stores it, with the id it was minted for, derived but not stored.</summary>
    private static (OutboxMessage Message, string Id) MessageFor(SecretProtector protector, string tenant = "default")
    {
        var runId = Guid.NewGuid();
        var nonce = CallbackIds.NewNonce();
        var id = CallbackIds.Derive(RingOf(protector), tenant, runId, 2, nonce).First();
        var callback = new OutboxCallback
        {
            Nonce = nonce,
            Hash = CallbackIds.Hash(id),
            Ordinal = 2,
            ExpiresAt = DateTimeOffset.UtcNow.AddHours(1),
            Route = Route,
            UrlHole = "callback-url-" + Guid.NewGuid().ToString("N"),
            IdHole = "callback-id-" + Guid.NewGuid().ToString("N"),
        };

        var message = new OutboxMessage
        {
            Id = Guid.NewGuid(),
            Tenant = tenant,
            RunId = runId,
            Url = "https://receiver.example/in",
            Topic = "articles",
            MessageType = "article.published",
            CreatedAt = DateTimeOffset.UtcNow,
            NextAttemptAt = DateTimeOffset.UtcNow,
            Callback = callback,
            Body = JsonSerializer.Serialize(new
            {
                messageId = Guid.NewGuid(),
                payload = new Dictionary<string, string> { ["notify"] = callback.UrlHole, ["callbackId"] = callback.IdHole, ["title"] = "hello" },
            }, Web),
        };

        return (message, id);
    }

    private static OutboxCallbackFiller FillerFor(SecretProtector? protector) => new(protector);

    [Fact]
    public void The_address_and_the_id_are_filled_into_a_copy_and_the_stored_message_is_not_changed()
    {
        var protector = ProtectorOf(MaterialA);
        var (message, id) = MessageFor(protector);
        var stored = JsonSerializer.Serialize(message);

        var filled = FillerFor(protector).Fill(message, DateTimeOffset.UtcNow);

        filled.Refusal.Should().BeNull();
        using var body = JsonDocument.Parse(filled.Message!.Body);
        var payload = body.RootElement.GetProperty("payload");
        payload.GetProperty("notify").GetString().Should().Be($"{Route}/{id}");
        payload.GetProperty("callbackId").GetString().Should().Be(id);
        payload.GetProperty("title").GetString().Should().Be("hello");

        filled.Message.Should().NotBeSameAs(message);
        JsonSerializer.Serialize(message).Should().Be(stored, "nothing of the filled copy is written back to the message that is saved");
        message.Body.Should().NotContain(id);
        stored.Should().NotContain(id, "the stored message holds a reference and the stand-ins, never the id");
    }

    [Fact]
    public void Every_send_of_one_message_gives_the_same_bytes()
    {
        var protector = ProtectorOf(MaterialA);
        var (message, _) = MessageFor(protector);

        var first = FillerFor(protector).Fill(message, DateTimeOffset.UtcNow).Message!.Body;
        var second = FillerFor(protector).Fill(message, DateTimeOffset.UtcNow.AddMinutes(5)).Message!.Body;

        second.Should().Be(first, "a redelivery sends the body it signed before");
    }

    [Fact]
    public void The_filled_body_is_the_body_serializing_the_real_values_would_have_written()
    {
        var protector = ProtectorOf(MaterialA);
        var (message, id) = MessageFor(protector);
        var messageId = Guid.NewGuid();
        message.Callback!.Route = "https://cms.example.test/api/workflow-callbacks/a&b+c";

        // Characters the serializer escapes, in the route and in a value next to the holes.
        string BodyWith(string notify, string callbackId) => JsonSerializer.Serialize(new
        {
            messageId,
            payload = new Dictionary<string, string> { ["notify"] = notify, ["callbackId"] = callbackId, ["title"] = "a \"quoted\" <b>" },
        }, Web);

        message.Body = BodyWith(message.Callback.UrlHole, message.Callback.IdHole);

        var filled = FillerFor(protector).Fill(message, DateTimeOffset.UtcNow);

        filled.Message!.Body.Should().Be(BodyWith($"{message.Callback.Route}/{id}", id));
        filled.Message.Body.Should().Contain("\\u0026", "the route is escaped the way the serializer escapes it");
    }

    [Fact]
    public void A_message_with_no_callback_reference_is_sent_as_it_was_stored()
    {
        var oldShape = new OutboxMessage { Id = Guid.NewGuid(), Url = "https://receiver.example/in", Body = "{\"payload\":{\"notify\":\"callback-url-looks-like-a-stand-in\"}}" };

        var withKeys = FillerFor(ProtectorOf(MaterialA)).Fill(oldShape, DateTimeOffset.UtcNow);
        var withNone = FillerFor(null).Fill(oldShape, DateTimeOffset.UtcNow);

        withKeys.Message.Should().BeSameAs(oldShape);
        withNone.Message.Should().BeSameAs(oldShape, "it needs no key at all");
        withKeys.Refusal.Should().BeNull();
    }

    [Fact]
    public void An_id_derived_under_a_key_that_was_rotated_out_of_current_is_still_found()
    {
        var before = ProtectorOf(MaterialA);
        var (message, id) = MessageFor(before);
        var after = ProtectorOf(MaterialA, MaterialB);

        var filled = FillerFor(after).Fill(message, DateTimeOffset.UtcNow);

        filled.Refusal.Should().BeNull();
        JsonDocument.Parse(filled.Message!.Body).RootElement.GetProperty("payload").GetProperty("callbackId").GetString().Should().Be(id);
    }

    [Fact]
    public void A_hash_that_no_key_of_the_ring_matches_is_refused_with_a_reason_that_names_nothing_secret()
    {
        var (message, id) = MessageFor(ProtectorOf(MaterialA));

        var filled = FillerFor(ProtectorOf(MaterialB)).Fill(message, DateTimeOffset.UtcNow);

        filled.Message.Should().BeNull("nothing is sent");
        filled.Refusal.Should().NotBeNullOrEmpty();
        filled.Refusal.Should().NotContain(id).And.NotContain(message.Callback!.Hash).And.NotContain(message.Callback.Nonce)
            .And.NotContain(MaterialA).And.NotContain(MaterialB);
    }

    [Fact]
    public void A_message_of_another_tenant_cannot_be_given_the_address_of_this_tenants_run()
    {
        var protector = ProtectorOf(MaterialA);
        var (message, _) = MessageFor(protector, tenant: "acme");
        message.Tenant = "other";

        var filled = FillerFor(protector).Fill(message, DateTimeOffset.UtcNow);

        filled.Message.Should().BeNull();
        filled.Refusal.Should().NotBeNullOrEmpty();
    }

    [Fact]
    public void A_message_for_another_run_or_step_is_refused()
    {
        var protector = ProtectorOf(MaterialA);
        var (message, _) = MessageFor(protector);
        var other = MessageFor(protector).Message;
        other.RunId = message.RunId;

        FillerFor(protector).Fill(other, DateTimeOffset.UtcNow).Message.Should().BeNull("the nonce is of another run");

        message.Callback!.Ordinal++;
        FillerFor(protector).Fill(message, DateTimeOffset.UtcNow).Message.Should().BeNull("the step is part of the derivation");
    }

    [Fact]
    public void A_message_past_the_deadline_of_its_address_is_refused()
    {
        var protector = ProtectorOf(MaterialA);
        var (message, _) = MessageFor(protector);
        message.Callback!.ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(-1);

        var filled = FillerFor(protector).Fill(message, DateTimeOffset.UtcNow);

        filled.Message.Should().BeNull();
        filled.Refusal.Should().Contain("expired");
    }

    [Fact]
    public void A_sender_with_no_key_ring_refuses_a_message_that_needs_one()
    {
        var (message, id) = MessageFor(ProtectorOf(MaterialA));

        var filled = FillerFor(null).Fill(message, DateTimeOffset.UtcNow);

        filled.Message.Should().BeNull();
        filled.Refusal.Should().NotContain(id);
    }

    [Fact]
    public void A_hole_that_appears_twice_in_a_body_is_filled_in_both_places()
    {
        var protector = ProtectorOf(MaterialA);
        var (message, id) = MessageFor(protector);
        var callback = message.Callback!;
        message.Body = JsonSerializer.Serialize(new
        {
            payload = new Dictionary<string, string>
            {
                ["a"] = callback.UrlHole,
                ["b"] = "see " + callback.UrlHole + " and " + callback.IdHole,
                ["c"] = callback.IdHole,
            },
        }, Web);

        var filled = FillerFor(protector).Fill(message, DateTimeOffset.UtcNow);

        var address = $"{Route}/{id}";
        using var body = JsonDocument.Parse(filled.Message!.Body);
        var payload = body.RootElement.GetProperty("payload");
        payload.GetProperty("a").GetString().Should().Be(address);
        payload.GetProperty("b").GetString().Should().Be($"see {address} and {id}");
        payload.GetProperty("c").GetString().Should().Be(id);
        filled.Message.Body.Should().NotContain(callback.UrlHole).And.NotContain(callback.IdHole);
    }

    [Fact]
    public void A_message_with_no_run_is_refused_and_not_sent_unfilled()
    {
        var protector = ProtectorOf(MaterialA);
        var (message, id) = MessageFor(protector);
        message.RunId = null;

        var filled = FillerFor(protector).Fill(message, DateTimeOffset.UtcNow);

        filled.Message.Should().BeNull("the run is part of what the id is derived from");
        filled.Refusal.Should().NotBeNullOrEmpty().And.NotContain(id);
    }

    [Theory]
    [InlineData("url-hole-empty")]
    [InlineData("id-hole-empty")]
    [InlineData("holes-the-same")]
    [InlineData("route-missing")]
    [InlineData("route-blank")]
    [InlineData("nonce-missing")]
    [InlineData("hash-missing")]
    public void A_reference_built_by_hand_that_cannot_be_filled_is_refused_and_does_not_throw(string flaw)
    {
        var protector = ProtectorOf(MaterialA);
        var (message, _) = MessageFor(protector);
        var callback = message.Callback!;

        switch (flaw)
        {
            case "url-hole-empty": callback.UrlHole = string.Empty; break;
            case "id-hole-empty": callback.IdHole = string.Empty; break;
            case "holes-the-same": callback.IdHole = callback.UrlHole; break;
            case "route-missing": callback.Route = null!; break;
            case "route-blank": callback.Route = "  "; break;
            case "nonce-missing": callback.Nonce = null!; break;
            default: callback.Hash = string.Empty; break;
        }

        var filled = FillerFor(protector).Fill(message, DateTimeOffset.UtcNow);

        filled.Message.Should().BeNull();
        filled.Refusal.Should().NotBeNullOrEmpty().And.Contain("incomplete");
    }
}
