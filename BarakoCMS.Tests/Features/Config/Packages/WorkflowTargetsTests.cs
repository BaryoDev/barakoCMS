using System.Text.Json;
using barakoCMS.Features.Workflows;
using barakoCMS.Models;
using FluentAssertions;

namespace BarakoCMS.Tests.Features.Config.Packages;

/// <summary>
/// The addresses a plan names for a workflow. A step nested in a branch and a step's compensation run
/// as the top level ones do, so each shows its destination in the plan details (#1204).
/// </summary>
public class WorkflowTargetsTests
{
    private static string Branch(string url) => JsonSerializer.Serialize(new[]
    {
        new { Type = "Webhook", Parameters = new Dictionary<string, string> { ["Url"] = url } },
    });

    private static WorkflowAction Action(string type, params (string Name, string Value)[] parameters) => new()
    {
        Type = type,
        Parameters = parameters.ToDictionary(p => p.Name, p => p.Value),
    };

    private static List<string> Targets(params WorkflowAction[] actions) =>
        WorkflowConfigProvider.Targets(new WorkflowDefinition { Name = "w", Actions = [.. actions] });

    [Fact]
    public void A_top_level_webhook_names_its_address()
    {
        var targets = Targets(Action("Webhook", ("Url", "https://top.example.com/in")));

        targets.Should().Equal("action 0 (Webhook) sends to https://top.example.com/in");
    }

    [Fact]
    public void A_webhook_in_either_branch_of_a_conditional_names_its_address()
    {
        var targets = Targets(Action("Conditional",
            ("ThenActions", Branch("https://then.example.com/in")), ("ElseActions", Branch("https://else.example.com/in"))));

        targets.Should().HaveCount(2);
        targets.Should().Contain(t => t.Contains("sends to https://then.example.com/in"));
        targets.Should().Contain(t => t.Contains("sends to https://else.example.com/in"));
        targets.Should().OnlyContain(t => t.StartsWith("action 0, in a branch (Webhook)", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("Wait")]
    [InlineData("Webhook")]
    [InlineData("Request")]
    [InlineData("Decision")]
    public void A_webhook_in_an_OnTimeout_names_its_address(string type)
    {
        var targets = Targets(Action(type, ("OnTimeout", Branch("https://late.example.com/in"))));

        targets.Should().ContainSingle().Which.Should().Contain("sends to https://late.example.com/in");
    }

    [Fact]
    public void A_webhook_in_a_decision_option_names_its_address()
    {
        var targets = Targets(Action("Decision",
            ("Branch.approve", Branch("https://yes.example.com/in")), ("Branch.reject", Branch("https://no.example.com/in"))));

        targets.Should().HaveCount(2);
        targets.Should().Contain(t => t.Contains("sends to https://yes.example.com/in"));
        targets.Should().Contain(t => t.Contains("sends to https://no.example.com/in"));
    }

    [Fact]
    public void A_webhook_nested_two_deep_names_its_address()
    {
        var inner = JsonSerializer.Serialize(new[]
        {
            new { Type = "Conditional", Parameters = new Dictionary<string, string> { ["ThenActions"] = Branch("https://deep.example.com/in") } },
        });

        var targets = Targets(Action("Conditional", ("ThenActions", inner)));

        targets.Should().ContainSingle().Which.Should().Contain("sends to https://deep.example.com/in");
    }

    [Fact]
    public void A_compensation_names_its_address_and_says_it_is_one()
    {
        var step = Action("Email");
        step.Compensate = new WorkflowCompensation
        {
            Type = "Webhook",
            Parameters = new Dictionary<string, string> { ["Url"] = "https://undo.example.com/in" },
        };

        var targets = Targets(step);

        targets.Should().Equal("action 0 compensation (Webhook) sends to https://undo.example.com/in");
    }

    [Fact]
    public void A_branch_that_is_not_json_or_holds_no_address_adds_nothing()
    {
        var targets = Targets(
            Action("Conditional", ("ThenActions", "not json"), ("ElseActions", "{}")),
            Action("Webhook", ("Connector", "crm")),
            Action("ForEach", ("Workflow", "other")));

        targets.Should().BeEmpty();
    }

    [Fact]
    public void A_parameter_that_is_not_a_branch_is_not_read_as_one()
    {
        var targets = Targets(Action("Email", ("ThenActions", Branch("https://email.example.com/in"))));

        targets.Should().BeEmpty("an Email step carries no branches, so the parameter is never run");
    }
}
