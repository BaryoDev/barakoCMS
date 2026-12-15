using System.Runtime.CompilerServices;
using System.Security.Claims;
using System.Text.Json;
using barakoCMS.Core.Interfaces;
using barakoCMS.Features.Connectors;
using barakoCMS.Features.Queries;
using barakoCMS.Features.Roles;
using barakoCMS.Features.Screens;
using barakoCMS.Features.Workflows;
using barakoCMS.Models;
using FluentAssertions;

namespace BarakoCMS.Tests.Features.Config.Screens;

/// <summary>What the <c>screens</c> section declares about itself to the config engine, and what it decides before it reads the database (#1202).</summary>
public class ScreenConfigProviderShapeTests
{
    private static ScreenConfigProvider Provider() => new(null!, null!, null!, null!, new ConfigQueryScope());

    /// <summary>The order a provider declares, read from an instance made without its services since the order needs none.</summary>
    private static int OrderOf<T>() where T : IConfigProvider => ((IConfigProvider)RuntimeHelpers.GetUninitializedObject(typeof(T))).Order;

    private static Dictionary<string, JsonElement> Screens(int count)
    {
        var body = JsonSerializer.SerializeToElement(new { title = "T", kind = "list", contentType = "ghost", fields = new[] { new { name = "A" } }, roles = new[] { "R" } });
        return Enumerable.Range(0, count).ToDictionary(i => $"s{i}", _ => body);
    }

    private static ConfigCaller PersonWithoutAStoredUser() =>
        ConfigCaller.ForUser(new ClaimsPrincipal(new ClaimsIdentity([new Claim("Username", "nobody")], "test")));

    [Fact]
    public void The_section_is_named_screens_and_runs_after_workflows_and_before_connectors()
    {
        Provider().Section.Should().Be("screens");
        Provider().Order.Should().BeGreaterThan(OrderOf<WorkflowConfigProvider>(), "a screen's action names a workflow the same document may create");
        Provider().Order.Should().BeLessThan(OrderOf<ConnectorConfigProvider>());
        Provider().Order.Should().BeGreaterThan(OrderOf<PermissionRuleConfigProvider>(), "a role with no Read rule is refused, and the rule may be in the same document");
    }

    [Fact]
    public void The_section_is_read_and_written_with_manage_screens()
    {
        Provider().ReadCapability.Should().Be(SystemCapabilities.ManageScreens);
        Provider().WriteCapability.Should().Be(SystemCapabilities.ManageScreens);
        Provider().ReadCapability.Should().NotBe(SystemCapabilities.ManageConfig);
    }

    [Fact]
    public void A_seed_file_does_not_apply_the_section_and_an_export_carries_it()
    {
        Provider().AppliesAsHost.Should().BeFalse("a seed file has no stored person to judge a screen's roles against");
        IConfigProvider provider = Provider();
        provider.ExportsByDefault.Should().BeTrue();
        provider.PlanShowsStoredValues.Should().BeTrue();
    }

    [Fact]
    public async Task A_caller_with_no_stored_person_is_refused_for_a_document_that_holds_a_screen()
    {
        foreach (var caller in new[] { PersonWithoutAStoredUser(), ConfigCaller.System })
        {
            var plan = await Provider().PlanAsync(Screens(1), caller, TestContext.Current.CancellationToken);

            plan.Refusals.Should().Equal([ScreenSave.PersonOnlyMessage]);
            plan.Errors.Should().BeEmpty();
            plan.Changes.Should().BeEmpty();
        }
    }

    [Fact]
    public async Task A_document_of_101_screens_is_refused_before_anything_is_read_and_100_get_as_far_as_the_person()
    {
        var caller = PersonWithoutAStoredUser();

        var over = await Provider().PlanAsync(Screens(101), caller, TestContext.Current.CancellationToken);
        var exactly = await Provider().PlanAsync(Screens(100), caller, TestContext.Current.CancellationToken);

        over.Errors.Should().Equal(["'screens' holds 101 screens, and a tenant holds at most 100."]);
        over.Refusals.Should().BeEmpty("the count is judged before the person");
        exactly.Errors.Should().BeEmpty();
        exactly.Refusals.Should().Equal([ScreenSave.PersonOnlyMessage], "the control: 100 is within the limit, so the next rule is the one that speaks");
    }
}
