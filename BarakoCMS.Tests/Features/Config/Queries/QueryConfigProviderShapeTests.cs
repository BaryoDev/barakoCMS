using System.Runtime.CompilerServices;
using System.Text.Json;
using barakoCMS.Core.Interfaces;
using barakoCMS.Features.Connectors;
using barakoCMS.Features.Queries;
using barakoCMS.Features.Roles;
using barakoCMS.Features.Screens;
using barakoCMS.Features.Workflows;
using barakoCMS.Models;
using FluentAssertions;

namespace BarakoCMS.Tests.Features.Config.Queries;

/// <summary>What the <c>queries</c> section declares about itself to the config engine, and what it decides before it reads the database (#1202).</summary>
public class QueryConfigProviderShapeTests
{
    private static QueryConfigProvider Provider() => new(null!, null!, null!, null!, null!, null!, new ConfigQueryScope());

    private static int OrderOf<T>() where T : IConfigProvider => ((IConfigProvider)RuntimeHelpers.GetUninitializedObject(typeof(T))).Order;

    [Fact]
    public void The_section_is_named_queries_and_runs_after_the_permission_rules_and_before_the_workflows_and_screens()
    {
        Provider().Section.Should().Be("queries");
        Provider().Order.Should().Be(350);
        Provider().Order.Should().BeGreaterThan(OrderOf<PermissionRuleConfigProvider>(), "an aggregate is planned for its author, whose rules the same document may create");
        Provider().Order.Should().BeLessThan(OrderOf<WorkflowConfigProvider>(), "a Query step names a saved query the same document may create");
        Provider().Order.Should().BeLessThan(OrderOf<ScreenConfigProvider>(), "a dashboard tile names a saved query the same document may create");
        Provider().Order.Should().BeLessThan(OrderOf<ConnectorConfigProvider>());
    }

    [Fact]
    public void The_section_is_read_and_written_with_manage_queries_and_a_seed_file_does_not_apply_it()
    {
        Provider().ReadCapability.Should().Be(SystemCapabilities.ManageQueries);
        Provider().WriteCapability.Should().Be(SystemCapabilities.ManageQueries);
        Provider().AppliesAsHost.Should().BeFalse("a query is checked against what the person who saves it may read");
        IConfigProvider provider = Provider();
        provider.ExportsByDefault.Should().BeTrue();
        provider.PlanShowsStoredValues.Should().BeTrue();
    }

    [Fact]
    public async Task A_caller_that_is_not_a_signed_in_person_is_refused_before_anything_is_read()
    {
        var one = JsonSerializer.SerializeToElement(new { name = "N", contentType = "ghost" });

        var plan = await Provider().PlanAsync(new Dictionary<string, JsonElement> { ["a-query"] = one }, ConfigCaller.System, TestContext.Current.CancellationToken);

        plan.Refusals.Should().Equal([QueryConfigProvider.PersonOnlyMessage]);
        plan.Errors.Should().BeEmpty();
        plan.Changes.Should().BeEmpty();
    }
}
