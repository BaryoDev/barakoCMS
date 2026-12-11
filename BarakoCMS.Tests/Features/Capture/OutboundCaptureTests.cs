using System.Text;
using barakoCMS.Core.Interfaces;
using barakoCMS.Infrastructure.Capture;
using barakoCMS.Infrastructure.Multitenancy;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace BarakoCMS.Tests.Features.Capture;

/// <summary>
/// The capture of a scope is on exactly when the scope's tenant is a scratch tenant or cannot be read, records
/// only then, stays inside its bounds and keeps what it holds to the run.
/// </summary>
public class OutboundCaptureTests
{
    private static OutboundCapture For(string? slug) => new(slug is null ? null : new TenantContext { Slug = slug });

    private static Dictionary<string, string?> Item(string body = "hello") => new() { ["body"] = body };

    [Fact]
    public void It_is_active_for_a_scratch_slug()
    {
        var capture = For(ScratchTenants.NewSlug());

        capture.Active.Should().BeTrue();
        capture.Tenant.Should().StartWith(ScratchTenants.Prefix);
    }

    [Theory]
    [InlineData("default")]
    [InlineData("acme")]
    [InlineData("cfgtest-0123456789abcdef0123")]
    [InlineData("cfgtest_0123456789ABCDEF0123")]
    [InlineData("")]
    public void It_is_not_active_for_any_other_slug_and_records_nothing(string slug)
    {
        var capture = For(slug);

        capture.Active.Should().BeFalse();
        capture.Record("email", Item()).Should().BeFalse();
        capture.SetResponse("k", new CannedResponse(500, "no"));

        capture.Items.Should().BeEmpty();
        capture.Truncated.Should().BeFalse();
        capture.ResponseFor("k").Should().Be(CannedResponse.Default, "a scope that is not capturing keeps no answer");
    }

    [Fact]
    public void A_scope_whose_tenant_cannot_be_read_is_active_and_says_unknown()
    {
        var noContext = For(null);

        noContext.Active.Should().BeTrue("a scope that cannot say whose it is sends nothing");
        noContext.Tenant.Should().Be(OutboundCapture.UnknownTenant);
        noContext.Record("email", Item()).Should().BeTrue();
        noContext.Items.Should().ContainSingle().Which.Tenant.Should().Be(OutboundCapture.UnknownTenant);

        var nullSlug = new OutboundCapture(new TenantContext { Slug = null! });
        nullSlug.Active.Should().BeTrue();
    }

    [Fact]
    public void A_tenant_context_that_throws_when_resolved_leaves_the_capture_active()
    {
        using var provider = new ThrowingProvider();

        OutboundCapture.For(provider).Active.Should().BeTrue();
    }

    [Fact]
    public void A_capture_made_for_a_scope_with_no_tenant_context_registered_is_active_and_records()
    {
        using var provider = new ServiceCollection().BuildServiceProvider();

        var capture = OutboundCapture.For(provider);

        capture.Active.Should().BeTrue();
        capture.Record("email", Item()).Should().BeTrue();
        capture.Items.Should().ContainSingle().Which.Tenant.Should().Be(OutboundCapture.UnknownTenant);
    }

    [Fact]
    public void A_capture_made_for_a_scope_whose_tenant_context_throws_records_and_says_unknown()
    {
        using var provider = new ThrowingProvider();

        var capture = OutboundCapture.For(provider);

        capture.Record("email", Item()).Should().BeTrue();
        capture.Items.Should().ContainSingle().Which.Tenant.Should().Be(OutboundCapture.UnknownTenant);
    }

    [Fact]
    public void A_capture_made_for_a_scope_whose_tenant_context_has_no_slug_is_active_and_records()
    {
        using var provider = new ServiceCollection().AddSingleton(new TenantContext { Slug = null! }).BuildServiceProvider();

        var capture = OutboundCapture.For(provider);

        capture.Active.Should().BeTrue();
        capture.Record("email", Item()).Should().BeTrue();
        capture.Items.Should().ContainSingle();
    }

    [Fact]
    public void The_tenant_is_read_each_time_so_a_slug_set_later_is_the_one_used()
    {
        var context = new TenantContext { Slug = "acme" };
        var capture = new OutboundCapture(context);
        capture.Active.Should().BeFalse();

        context.Slug = ScratchTenants.NewSlug();

        capture.Active.Should().BeTrue();
    }

    [Fact]
    public void An_item_keeps_its_kind_tenant_and_fields_and_null_stays_null()
    {
        var capture = For(ScratchTenants.NewSlug());

        capture.Record("sms", new Dictionary<string, string?> { ["to"] = "+1", ["note"] = null }).Should().BeTrue();

        var item = capture.Items.Should().ContainSingle().Subject;
        item.Kind.Should().Be("sms");
        item.Tenant.Should().Be(capture.Tenant);
        item.Fields["to"].Should().Be("+1");
        item.Fields.Should().ContainKey("note").WhoseValue.Should().BeNull();
        capture.Truncated.Should().BeFalse();
    }

    [Fact]
    public void Items_beyond_the_count_bound_are_dropped_and_flagged_and_nothing_throws()
    {
        var capture = For(ScratchTenants.NewSlug());

        var kept = Enumerable.Range(0, OutboundCaptureLimits.MaxItems + 5).Count(i => capture.Record("sms", Item($"m{i}")));

        kept.Should().Be(OutboundCaptureLimits.MaxItems);
        capture.Items.Should().HaveCount(OutboundCaptureLimits.MaxItems);
        capture.Items[^1].Fields["body"].Should().Be($"m{OutboundCaptureLimits.MaxItems - 1}", "the first items stay and the later ones are dropped");
        capture.Truncated.Should().BeTrue();
    }

    [Fact]
    public void One_field_is_cut_at_the_field_bound_and_flagged()
    {
        var capture = For(ScratchTenants.NewSlug());
        var longText = new string('a', OutboundCaptureLimits.MaxFieldBytes + 100);

        capture.Record("email", Item(longText)).Should().BeTrue("the item is kept, its field is cut");

        capture.Items.Should().ContainSingle().Which.Fields["body"]!.Should().HaveLength(OutboundCaptureLimits.MaxFieldBytes);
        capture.Truncated.Should().BeTrue();
    }

    [Fact]
    public void The_text_of_all_items_together_stays_inside_the_byte_bound()
    {
        var capture = For(ScratchTenants.NewSlug());
        var chunk = new string('b', OutboundCaptureLimits.MaxFieldBytes);
        var rounds = OutboundCaptureLimits.MaxBytes / OutboundCaptureLimits.MaxFieldBytes + 3;

        var results = Enumerable.Range(0, rounds).Select(_ => capture.Record("email", Item(chunk))).ToList();

        capture.Items.Should().NotBeEmpty();
        capture.Items.Sum(i => i.Fields.Values.Sum(v => Encoding.UTF8.GetByteCount(v ?? ""))).Should().BeLessThanOrEqualTo(OutboundCaptureLimits.MaxBytes);
        results.Should().Contain(false, "an item that finds the budget spent is dropped");
        capture.Truncated.Should().BeTrue();
    }

    [Fact]
    public void A_cut_never_splits_a_character()
    {
        var text = "a" + new string('é', 10);

        var cut = OutboundCapture.CutTo(text, 4);

        cut.Should().Be("aé");
        Encoding.UTF8.GetByteCount(cut).Should().BeLessThanOrEqualTo(4);

        var pair = "a\U0001F600b";
        OutboundCapture.CutTo(pair, 4).Should().Be("a", "an emoji takes four bytes and is dropped whole when it does not fit");
        OutboundCapture.CutTo(pair, 0).Should().BeEmpty();
        OutboundCapture.CutTo(pair, 100).Should().Be(pair);
    }

    [Fact]
    public void The_items_read_back_are_a_copy()
    {
        var capture = For(ScratchTenants.NewSlug());
        capture.Record("sms", Item());
        var before = capture.Items;

        capture.Record("sms", Item("again"));

        before.Should().HaveCount(1);
        capture.Items.Should().HaveCount(2);
    }

    [Fact]
    public void A_canned_answer_is_200_and_empty_until_one_is_set_and_each_key_has_its_own()
    {
        var capture = For(ScratchTenants.NewSlug());

        capture.ResponseFor("notify-erp").Should().Be(new CannedResponse(200, string.Empty));

        capture.SetResponse("notify-erp", new CannedResponse(503, "down"));

        capture.ResponseFor("notify-erp").Should().Be(new CannedResponse(503, "down"));
        capture.ResponseFor("other").Should().Be(CannedResponse.Default);
    }

    [Fact]
    public void Only_so_many_canned_answers_are_held_and_a_set_key_can_still_change()
    {
        var capture = For(ScratchTenants.NewSlug());
        for (var i = 0; i < OutboundCaptureLimits.MaxResponses; i++)
        {
            capture.SetResponse($"k{i}", new CannedResponse(201, "x"));
        }

        capture.SetResponse("extra", new CannedResponse(500, "x"));
        capture.SetResponse("k0", new CannedResponse(404, "y"));

        capture.ResponseFor("extra").Should().Be(CannedResponse.Default);
        capture.ResponseFor("k0").Should().Be(new CannedResponse(404, "y"));
    }

    [Fact]
    public void Two_scopes_never_see_each_others_items()
    {
        var first = For(ScratchTenants.NewSlug());
        var second = For(ScratchTenants.NewSlug());

        first.Record("email", Item("for the first"));

        first.Items.Should().HaveCount(1);
        second.Items.Should().BeEmpty();
    }

    private sealed class ThrowingProvider : IServiceProvider, IDisposable
    {
        public object? GetService(Type serviceType) => throw new InvalidOperationException("cannot resolve a scoped service");

        public void Dispose()
        {
        }
    }
}
