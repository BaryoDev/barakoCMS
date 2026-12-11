using barakoCMS.Core.Interfaces;
using barakoCMS.Infrastructure.Capture;
using barakoCMS.Infrastructure.Multitenancy;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace BarakoCMS.Tests.Features.Capture;

/// <summary>
/// What a run captured is held for its scratch slug, so the scopes the workflow runner opens for one run (one for each
/// attempt) read and write one list, one bound and one set of answers, and a run's state is gone when the run ends.
/// </summary>
public class OutboundCaptureRunStateTests
{
    private static ServiceProvider Host(out OutboundCaptureRegistry registry)
    {
        var services = new ServiceCollection();
        services.AddScoped<TenantContext>();
        OutboundCaptureSwap.Add(services);
        var provider = services.BuildServiceProvider();
        registry = provider.GetRequiredService<OutboundCaptureRegistry>();
        return provider;
    }

    private static Dictionary<string, string?> Item(string body = "hello") => new() { ["body"] = body };

    private static IOutboundCapture CaptureOf(IServiceScope scope) => scope.ServiceProvider.GetRequiredService<IOutboundCapture>();

    [Fact]
    public void Two_scopes_of_one_run_see_one_list_and_one_set_of_answers()
    {
        using var provider = Host(out var registry);
        var slug = ScratchTenants.NewSlug();
        registry.Begin(slug);
        using var first = provider.CreateScopeForTenant(slug);
        using var second = provider.CreateScopeForTenant(slug);

        CaptureOf(first).Record("email", Item("from the first"));
        CaptureOf(second).Record("sms", Item("from the second"));
        CaptureOf(first).SetResponse("notify", new CannedResponse(503, "down"));

        CaptureOf(first).Items.Select(i => i.Kind).Should().Equal("email", "sms");
        CaptureOf(second).Items.Select(i => i.Kind).Should().Equal("email", "sms");
        CaptureOf(second).ResponseFor("notify").Should().Be(new CannedResponse(503, "down"));
    }

    [Fact]
    public void What_an_earlier_scope_recorded_is_there_for_a_scope_opened_after_it_was_disposed()
    {
        using var provider = Host(out var registry);
        var slug = ScratchTenants.NewSlug();
        registry.Begin(slug);

        using (var attempt = provider.CreateScopeForTenant(slug))
        {
            CaptureOf(attempt).Record("email", Item());
            CaptureOf(attempt).SetResponse("k", new CannedResponse(201, "x"));
        }

        using var retry = provider.CreateScopeForTenant(slug);
        CaptureOf(retry).Items.Should().ContainSingle();
        CaptureOf(retry).ResponseFor("k").Status.Should().Be(201);
    }

    [Fact]
    public void The_bounds_are_counted_for_the_run_and_not_for_each_scope()
    {
        using var provider = Host(out var registry);
        var slug = ScratchTenants.NewSlug();
        registry.Begin(slug);
        using var first = provider.CreateScopeForTenant(slug);
        using var second = provider.CreateScopeForTenant(slug);

        var kept = Enumerable.Range(0, OutboundCaptureLimits.MaxItems + 10)
            .Count(i => CaptureOf(i % 2 == 0 ? first : second).Record("sms", Item($"m{i}")));

        kept.Should().Be(OutboundCaptureLimits.MaxItems);
        CaptureOf(first).Items.Should().HaveCount(OutboundCaptureLimits.MaxItems);
        CaptureOf(second).Truncated.Should().BeTrue("a drop in one scope is a drop for the run");
    }

    [Fact]
    public async Task Scopes_that_record_at_the_same_time_keep_exactly_the_bound()
    {
        using var provider = Host(out var registry);
        var slug = ScratchTenants.NewSlug();
        registry.Begin(slug);
        var scopes = Enumerable.Range(0, 8).Select(_ => provider.CreateScopeForTenant(slug)).ToList();

        await Task.WhenAll(scopes.Select(scope => Task.Run(() =>
        {
            for (var i = 0; i < 40; i++)
            {
                CaptureOf(scope).Record("sms", Item());
            }
        }, TestContext.Current.CancellationToken)));

        CaptureOf(scopes[0]).Items.Should().HaveCount(OutboundCaptureLimits.MaxItems);
        scopes.ForEach(s => s.Dispose());
    }

    [Fact]
    public void Two_runs_never_see_each_others_items_or_answers()
    {
        using var provider = Host(out var registry);
        var one = ScratchTenants.NewSlug();
        var two = ScratchTenants.NewSlug();
        registry.Begin(one);
        registry.Begin(two);
        using var first = provider.CreateScopeForTenant(one);
        using var second = provider.CreateScopeForTenant(two);

        CaptureOf(first).Record("email", Item());
        CaptureOf(first).SetResponse("k", new CannedResponse(500, "x"));

        CaptureOf(second).Items.Should().BeEmpty();
        CaptureOf(second).ResponseFor("k").Should().Be(CannedResponse.Default);
    }

    [Fact]
    public void A_scratch_scope_with_no_run_open_keeps_a_capture_of_its_own_and_makes_no_entry()
    {
        using var provider = Host(out var registry);
        var slug = ScratchTenants.NewSlug();
        using var first = provider.CreateScopeForTenant(slug);
        using var second = provider.CreateScopeForTenant(slug);

        CaptureOf(first).Record("email", Item());

        CaptureOf(first).Items.Should().ContainSingle();
        CaptureOf(second).Items.Should().BeEmpty();
        registry.Open.Should().Be(0);
    }

    [Fact]
    public void No_state_is_made_for_a_slug_that_is_not_scratch()
    {
        using var provider = Host(out var registry);

        var begin = () => registry.Begin("acme");
        using var scope = provider.CreateScopeForTenant("acme");

        begin.Should().Throw<ArgumentException>();
        CaptureOf(scope).Active.Should().BeFalse();
        CaptureOf(scope).Record("email", Item()).Should().BeFalse();
        registry.Open.Should().Be(0);
        registry.Find("acme").Should().BeNull();
    }

    [Fact]
    public void Ending_a_run_removes_its_state_and_a_later_scope_keeps_none_of_it()
    {
        using var provider = Host(out var registry);
        var slug = ScratchTenants.NewSlug();
        registry.Begin(slug);
        using (var run = provider.CreateScopeForTenant(slug))
        {
            CaptureOf(run).Record("email", Item());
        }

        registry.End(slug);

        registry.Open.Should().Be(0);
        registry.Find(slug).Should().BeNull();
        using var after = provider.CreateScopeForTenant(slug);
        CaptureOf(after).Items.Should().BeEmpty();
    }

    [Fact]
    public void A_reset_empties_the_run_for_the_next_case_and_clears_the_flag_and_the_answers()
    {
        using var provider = Host(out var registry);
        var slug = ScratchTenants.NewSlug();
        registry.Begin(slug);
        using var scope = provider.CreateScopeForTenant(slug);
        var capture = CaptureOf(scope);
        for (var i = 0; i < OutboundCaptureLimits.MaxItems + 1; i++)
        {
            capture.Record("sms", Item());
        }

        capture.SetResponse("k", new CannedResponse(500, "x"));
        capture.Truncated.Should().BeTrue();

        registry.Reset(slug);

        capture.Items.Should().BeEmpty();
        capture.Truncated.Should().BeFalse();
        capture.ResponseFor("k").Should().Be(CannedResponse.Default);
        capture.Record("sms", Item()).Should().BeTrue("the bound starts again");
    }

    [Fact]
    public void Canned_answers_have_their_own_bounds_outside_the_bytes_of_the_items()
    {
        using var provider = Host(out var registry);
        var slug = ScratchTenants.NewSlug();
        registry.Begin(slug);
        using var scope = provider.CreateScopeForTenant(slug);
        var capture = CaptureOf(scope);
        var chunk = new string('b', OutboundCaptureLimits.MaxFieldBytes);
        for (var i = 0; i < OutboundCaptureLimits.MaxBytes / OutboundCaptureLimits.MaxFieldBytes + 1; i++)
        {
            capture.Record("email", Item(chunk));
        }

        capture.Record("email", Item()).Should().BeFalse("the bytes of the items are spent");
        capture.SetResponse("k", new CannedResponse(200, new string('c', OutboundCaptureLimits.MaxFieldBytes + 50)));

        capture.ResponseFor("k").Body!.Length.Should().Be(OutboundCaptureLimits.MaxFieldBytes, "an answer is cut at the size of one field and still held");
    }
}
