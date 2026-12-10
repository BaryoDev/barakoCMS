using System.Security.Claims;
using barakoCMS.Core.Interfaces;
using barakoCMS.Features.Modules;
using barakoCMS.Modules;
using FluentAssertions;
using Marten;
using Microsoft.Extensions.Configuration;
using NSubstitute;
using Xunit;

namespace BarakoCMS.Tests;

/// <summary>
/// The rule that decides which screens a caller sees, asked without a host. The routes that use it
/// are covered by <see cref="ModuleScreensRouteTests"/> and <see cref="ModulesEndpointTests"/>.
/// </summary>
public class ModuleScreenAccessTests
{
    private static readonly CancellationToken Ct = TestContext.Current.CancellationToken;

    private static ModuleCatalogueEntry Entry(string name, bool enabled, params string[] capabilities) =>
        new(name, 0, enabled)
        {
            Screens = capabilities
                .Select((capability, i) => new ModuleScreen(ModuleScreenKind.List, $"screen-{i}", $"Screen {i}", capability)
                {
                    ContentType = "probe-report",
                    Fields = [new ModuleScreenField("Title", "string")],
                })
                .ToArray(),
        };

    private static ClaimsPrincipal Caller() => new(new ClaimsIdentity("test"));

    private static ModuleScreenAccess AccessFor(ICallerCapabilities capabilities) =>
        new(capabilities, Substitute.For<IQuerySession>(), new ConfigurationBuilder().Build());

    [Fact]
    public async Task ModuleScreenAccess_asks_for_each_capability_once_per_request_across_modules()
    {
        var capabilities = Substitute.For<ICallerCapabilities>();
        capabilities.HoldsAsync(Arg.Any<ClaimsPrincipal>(), Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(true);
        var access = AccessFor(capabilities);
        var caller = Caller();

        var first = await access.VisibleAsync(caller, Entry("One", true, "view_shared", "view_one"), Ct);
        var second = await access.VisibleAsync(caller, Entry("Two", true, "view_shared", "view_two"), Ct);

        first.Should().HaveCount(2);
        second.Should().HaveCount(2);
        await capabilities.Received(1).HoldsAsync(caller, "view_shared", Arg.Any<CancellationToken>());
        await capabilities.Received(1).HoldsAsync(caller, "view_one", Arg.Any<CancellationToken>());
        await capabilities.Received(1).HoldsAsync(caller, "view_two", Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_held_answer_is_not_reused_for_a_different_caller()
    {
        var holder = Caller();
        var stranger = Caller();
        var capabilities = Substitute.For<ICallerCapabilities>();
        capabilities.HoldsAsync(holder, "view_shared", Arg.Any<CancellationToken>()).Returns(true);
        capabilities.HoldsAsync(stranger, "view_shared", Arg.Any<CancellationToken>()).Returns(false);
        var access = AccessFor(capabilities);

        var forHolder = await access.VisibleAsync(holder, Entry("One", true, "view_shared"), Ct);
        var forStranger = await access.VisibleAsync(stranger, Entry("One", true, "view_shared"), Ct);

        forHolder.Should().ContainSingle();
        forStranger.Should().BeEmpty("the answer held for the first caller is dropped when another asks");
    }

    [Fact]
    public async Task A_module_that_is_not_enabled_shows_no_screen_and_asks_nothing()
    {
        var capabilities = Substitute.For<ICallerCapabilities>();
        capabilities.HoldsAsync(Arg.Any<ClaimsPrincipal>(), Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(true);

        var visible = await AccessFor(capabilities).VisibleAsync(Caller(), Entry("Off", false, "view_shared"), Ct);

        visible.Should().BeEmpty();
        await capabilities.DidNotReceiveWithAnyArgs().HoldsAsync(default!, default!, Ct);
    }

    [Fact]
    public async Task Screens_are_sorted_by_declared_order_and_renumbered_from_zero()
    {
        var capabilities = Substitute.For<ICallerCapabilities>();
        capabilities.HoldsAsync(Arg.Any<ClaimsPrincipal>(), "view_shared", Arg.Any<CancellationToken>()).Returns(true);
        capabilities.HoldsAsync(Arg.Any<ClaimsPrincipal>(), "view_other", Arg.Any<CancellationToken>()).Returns(false);
        var declared = Entry("One", true, "view_shared", "view_other", "view_shared");
        var entry = declared with
        {
            Screens = [.. declared.Screens.Select((s, i) => s with { Order = 10 - i })],
        };

        var visible = await AccessFor(capabilities).VisibleAsync(Caller(), entry, Ct);

        visible.Select(s => s.Slug).Should().Equal("screen-2", "screen-0");
        visible.Select(s => s.Order).Should().Equal(0, 1);
    }
}
