using System.Text.Json;
using barakoCMS.Features.Workflows;
using barakoCMS.Features.Workflows.Actions;
using barakoCMS.Features.Workflows.Decisions;
using barakoCMS.Infrastructure.Services;
using barakoCMS.Models;
using FluentAssertions;
using Moq;
using Xunit;

namespace BarakoCMS.Tests.Features.Workflows;

/// <summary>
/// Issue #1203, slice 2: what a save refuses in a Decision step, and that its <c>Branch.&lt;id&gt;</c>
/// parameters are read by every walker the other branch parameters are.
/// </summary>
public class WorkflowDecisionValidationTests
{
    private const string Approve = "approve";
    private readonly WorkflowSchemaValidator _validator;

    public WorkflowDecisionValidationTests()
    {
        var registry = new Mock<IWorkflowPluginRegistry>();
        foreach (var type in new[] { "Email", "Webhook", "Conditional", "Wait", "Request", "Decision", "CreateContent", "Publish" })
        {
            registry.Setup(r => r.IsActionRegistered(type)).Returns(true);
        }

        registry.Setup(r => r.IsActionRegistered(It.IsNotIn("Email", "Webhook", "Conditional", "Wait", "Request", "Decision", "CreateContent", "Publish"))).Returns(false);
        registry.Setup(r => r.GetActionMetadata("Decision")).Returns(new WorkflowActionMetadata
        {
            Type = "Decision",
            RequiredParameters = new List<string> { "Title", "Options", "Timeout" },
        });
        registry.Setup(r => r.GetAllActions()).Returns(new List<WorkflowActionMetadata> { new() { Type = "Email" }, new() { Type = "Decision" } });

        _validator = new WorkflowSchemaValidator(registry.Object, Mock.Of<Marten.IQuerySession>(), null,
            WorkflowTriggerRegistry.BuiltIn, new WorkflowExecutors([]));
    }

    private static string Options(params string[] ids) =>
        JsonSerializer.Serialize(ids.Select(id => new { id, label = id.ToUpperInvariant() }));

    private static string Steps(params object[] children) => JsonSerializer.Serialize(children);

    private static object Child(string type, Dictionary<string, string>? parameters = null) =>
        new { Type = type, Parameters = parameters ?? new Dictionary<string, string>() };

    private static object EmailChild() =>
        Child("Email", new() { ["To"] = "a@example.com", ["Subject"] = "s", ["Body"] = "b" });

    private static Dictionary<string, string> Decision(Action<Dictionary<string, string>>? shape = null)
    {
        var parameters = new Dictionary<string, string>
        {
            ["AssigneeRole"] = "Finance",
            ["Title"] = "Approve the refund",
            ["Options"] = Options(Approve, "reject"),
            ["Timeout"] = "24h",
        };
        shape?.Invoke(parameters);
        return parameters;
    }

    private static WorkflowDefinition WorkflowWith(Dictionary<string, string> parameters, string trigger = "Created") => new()
    {
        Name = "Decide",
        TriggerContentType = "ticket",
        TriggerEvent = trigger,
        Actions = [new WorkflowAction { Type = "Decision", Parameters = parameters }],
    };

    private List<ValidationError> Errors(Dictionary<string, string> parameters, string trigger = "Created") =>
        _validator.Validate(WorkflowWith(parameters, trigger)).Errors;

    [Fact]
    public void A_sound_decision_is_accepted()
    {
        var parameters = Decision(p => p["Branch.approve"] = Steps(EmailChild()));

        Errors(parameters).Should().BeEmpty();
    }

    [Theory]
    [InlineData(1)]
    [InlineData(9)]
    public void The_options_are_two_to_eight(int count)
    {
        var ids = Enumerable.Range(0, count).Select(i => $"o{i}").ToArray();

        Errors(Decision(p => p["Options"] = Options(ids))).Should().Contain(e => e.Field == "actions[0].parameters.Options");
    }

    [Fact]
    public void Two_to_eight_options_are_accepted()
    {
        foreach (var count in new[] { 2, 8 })
        {
            Errors(Decision(p => p["Options"] = Options(Enumerable.Range(0, count).Select(i => $"o{i}").ToArray()))).Should().BeEmpty($"{count} options");
        }
    }

    [Theory]
    [InlineData("Approve")]
    [InlineData("has space")]
    [InlineData("a/b")]
    [InlineData("")]
    [InlineData("0123456789012345678901234567890123456789x")]
    public void An_option_id_is_a_short_lower_case_token(string id)
    {
        Errors(Decision(p => p["Options"] = Options(id, "ok"))).Should().Contain(e => e.Field == "actions[0].parameters.Options");
    }

    [Fact]
    public void A_duplicate_option_id_is_refused()
    {
        Errors(Decision(p => p["Options"] = Options("same", "same"))).Should().Contain(e => e.Field == "actions[0].parameters.Options");
    }

    [Theory]
    [InlineData("<b>Approve</b>")]
    [InlineData("Approve {{name}}")]
    [InlineData("")]
    [InlineData("   ")]
    public void An_option_label_is_plain_text(string label)
    {
        var options = JsonSerializer.Serialize(new[] { new { id = Approve, label }, new { id = "reject", label = "Reject" } });

        Errors(Decision(p => p["Options"] = options)).Should().Contain(e => e.Field == "actions[0].parameters.Options");
    }

    [Fact]
    public void An_option_label_is_at_most_eighty_characters()
    {
        string With(int length) => JsonSerializer.Serialize(new[] { new { id = Approve, label = new string('x', length) }, new { id = "reject", label = "Reject" } });

        Errors(Decision(p => p["Options"] = With(80))).Should().BeEmpty();
        Errors(Decision(p => p["Options"] = With(81))).Should().Contain(e => e.Field == "actions[0].parameters.Options");
    }

    [Fact]
    public void Options_that_are_not_a_list_are_refused_without_echoing_them()
    {
        var errors = Errors(Decision(p => p["Options"] = "{\"id\":\"secret-looking-text\"}"));

        errors.Should().Contain(e => e.Field == "actions[0].parameters.Options");
        errors.Should().NotContain(e => e.Message.Contains("secret-looking-text"));
    }

    [Fact]
    public void A_branch_for_an_option_that_does_not_exist_is_refused()
    {
        Errors(Decision(p => p["Branch.other"] = Steps(EmailChild()))).Should().Contain(e => e.Field == "actions[0].parameters.Branch.other");
    }

    [Fact]
    public void A_branch_named_with_another_casing_of_the_prefix_is_refused_since_it_would_never_run()
    {
        Errors(Decision(p => p["branch.approve"] = Steps(EmailChild()))).Should().Contain(e => e.Field == "actions[0].parameters.branch.approve");
    }

    [Fact]
    public void Exactly_one_assignee_is_named()
    {
        Errors(Decision(p => p.Remove("AssigneeRole"))).Should().Contain(e => e.Field == "actions[0].parameters.AssigneeUser");
        Errors(Decision(p => p["AssigneeUser"] = Guid.NewGuid().ToString())).Should().Contain(e => e.Field == "actions[0].parameters.AssigneeUser");
    }

    [Theory]
    [InlineData("someone@example.com")]
    [InlineData("{{data.Owner}}")]
    [InlineData("{{data.Owner}}-{{data.Other}}")]
    [InlineData("")]
    public void A_user_is_named_by_an_id_written_out_and_never_by_a_placeholder(string user)
    {
        var errors = Errors(Decision(p =>
        {
            p.Remove("AssigneeRole");
            if (user.Length > 0) p["AssigneeUser"] = user;
        }));

        errors.Should().Contain(e => e.Field == "actions[0].parameters.AssigneeUser");
    }

    [Fact]
    public void A_user_id_written_out_is_accepted_and_a_role_is_not_a_placeholder()
    {
        Errors(Decision(p => { p.Remove("AssigneeRole"); p["AssigneeUser"] = Guid.NewGuid().ToString(); })).Should().BeEmpty();
        Errors(Decision(p => p["AssigneeRole"] = "{{data.Team}}")).Should().Contain(e => e.Field == "actions[0].parameters.AssigneeRole");
    }

    [Fact]
    public void A_workflow_on_a_schedule_names_its_user_as_an_id_like_any_other()
    {
        var parameters = Decision(p => { p.Remove("AssigneeRole"); p["AssigneeUser"] = "{{data.Owner}}"; });
        var workflow = WorkflowWith(parameters, WorkflowEvents.Schedule);
        workflow.Schedule = "0 9 * * *";

        _validator.Validate(workflow).Errors.Should().Contain(e => e.Field == "actions[0].parameters.AssigneeUser");
    }

    [Theory]
    [InlineData("30s")]
    [InlineData("31d")]
    [InlineData("soon")]
    public void The_timeout_is_within_the_bound(string timeout)
    {
        Errors(Decision(p => p["Timeout"] = timeout)).Should().Contain(e => e.Field == "actions[0].parameters.Timeout");
    }

    [Fact]
    public void A_title_is_bounded()
    {
        Errors(Decision(p => p["Title"] = new string('x', 201))).Should().Contain(e => e.Field == "actions[0].parameters.Title");
    }

    [Theory]
    [InlineData("OnTimeout")]
    [InlineData("Branch.approve")]
    public void An_unknown_action_type_in_a_branch_of_a_decision_is_refused_with_its_path(string branch)
    {
        var errors = Errors(Decision(p => p[branch] = Steps(EmailChild(), Child("Bogus"))));

        errors.Should().ContainSingle(e => e.Field == $"actions[0].parameters.{branch}[1].type" && e.Message.StartsWith("Unknown action type 'Bogus'"));
    }

    [Theory]
    [InlineData("OnTimeout")]
    [InlineData("Branch.approve")]
    public void A_wait_in_a_branch_of_a_decision_is_refused_at_depth_three(string branch)
    {
        var wait = Child("Wait", new() { ["Until"] = "EntryState", ["Timeout"] = "1h" });
        var third = Child("Conditional", new() { ["Condition"] = "a == b", ["ThenActions"] = Steps(wait) });
        var second = Child("Conditional", new() { ["Condition"] = "a == b", ["ThenActions"] = Steps(third) });
        var first = Child("Conditional", new() { ["Condition"] = "a == b", ["ThenActions"] = Steps(second) });

        Errors(Decision(p => p[branch] = Steps(first))).Should().Contain(e => e.Message.StartsWith("A Wait cannot be inside a branch"));
    }

    [Fact]
    public void A_decision_in_a_branch_is_refused_at_any_depth()
    {
        var inner = Child("Decision", Decision());
        var nested = Child("Conditional", new() { ["Condition"] = "a == b", ["ThenActions"] = Steps(inner) });

        Errors(Decision(p => p["Branch.approve"] = Steps(nested))).Should().Contain(e => e.Message.StartsWith("A Decision cannot be inside a branch"));
    }

    [Fact]
    public void A_decision_inside_a_conditional_is_refused()
    {
        var parameters = new Dictionary<string, string> { ["Condition"] = "a == b", ["ThenActions"] = Steps(Child("Decision", Decision())) };
        var workflow = WorkflowWith(parameters);
        workflow.Actions[0].Type = "Conditional";

        _validator.Validate(workflow).Errors.Should().Contain(e => e.Message.StartsWith("A Decision cannot be inside a branch"));
    }

    [Fact]
    public void A_child_of_a_branch_may_not_set_onFailure()
    {
        var child = new { Type = "Email", onFailure = "Halt", Parameters = new Dictionary<string, string>() };

        Errors(Decision(p => p["Branch.approve"] = Steps(child))).Should().Contain(e => e.Field == "actions[0].parameters.Branch.approve[0].onFailure");
    }

    [Fact]
    public void A_decision_cannot_be_the_undo_of_a_step()
    {
        var workflow = new WorkflowDefinition
        {
            Name = "Undo",
            TriggerContentType = "ticket",
            TriggerEvent = "Created",
            Actions =
            [
                new WorkflowAction
                {
                    Type = "Email",
                    Parameters = new() { ["To"] = "a@example.com", ["Subject"] = "s", ["Body"] = "b" },
                    Compensate = new WorkflowCompensation { Type = "Decision", Parameters = Decision() },
                },
            ],
        };

        _validator.Validate(workflow).Errors.Should().Contain(e => e.Field == "actions[0].compensate.type");
    }

    [Fact]
    public void A_decision_with_no_failure_policy_halts_the_run_like_a_wait()
    {
        WaitAction.PolicyOf(new WorkflowAction { Type = "Decision" }).Should().Be(WorkflowFailurePolicy.Halt);
        WaitAction.PolicyOf(new WorkflowAction { Type = "Decision", OnFailure = WorkflowFailurePolicy.Continue }).Should().Be(WorkflowFailurePolicy.Continue);
        WaitAction.PolicyOf(new WorkflowAction { Type = "Email" }).Should().Be(WorkflowFailurePolicy.Continue);
    }

    // ---- The walkers that read branches also read a Decision's. ----

    [Fact]
    public void A_credential_in_a_child_of_an_option_branch_is_found()
    {
        var hook = Child("Webhook", new() { ["Url"] = "https://hooks.example.com/x", ["Secret"] = "whsec_x" });

        WebhookSigning.HasCredential("Decision", new Dictionary<string, string> { ["Branch.approve"] = Steps(hook) }).Should().BeTrue();
        WebhookSigning.HasCredential("Decision", new Dictionary<string, string> { ["Branch.approve"] = Steps(EmailChild()) }).Should().BeFalse();
    }

    [Fact]
    public void A_credential_in_a_conditional_inside_an_option_branch_is_found()
    {
        var hook = Child("Webhook", new() { ["Url"] = "https://hooks.example.com/x", ["Secret"] = "whsec_x" });
        var nested = Child("Conditional", new() { ["Condition"] = "a == b", ["ThenActions"] = Steps(hook) });

        WebhookSigning.HasCredential("Decision", new Dictionary<string, string> { ["Branch.approve"] = Steps(nested) }).Should().BeTrue();
    }

    [Fact]
    public void A_credential_in_a_decision_nested_in_a_conditional_is_found_through_its_own_branches()
    {
        // The Decision is refused in a branch at save, but a stored definition that predates the refusal is still read.
        var hook = Child("Webhook", new() { ["Url"] = "https://hooks.example.com/x", ["Secret"] = "whsec_x" });
        var decision = Child("Decision", new() { ["Branch.approve"] = Steps(hook) });

        WebhookSigning.HasCredential("Conditional", new Dictionary<string, string> { ["ThenActions"] = Steps(decision) }).Should().BeTrue();
    }

    [Fact]
    public void A_save_asks_for_create_on_the_task_type_and_on_what_the_branches_create()
    {
        var create = Child("CreateContent", new() { ["ContentType"] = "invoice" });
        var workflow = WorkflowWith(Decision(p =>
        {
            p["TaskType"] = "approval";
            p["Branch.approve"] = Steps(create);
        }));

        var needs = WorkflowSaveRights.Needs(workflow).Select(n => (n.Type, n.Action)).ToList();

        needs.Should().Contain(("approval", "create"));
        needs.Should().Contain(("invoice", "create"));
        WorkflowSaveRights.Needs(WorkflowWith(Decision())).Select(n => (n.Type, n.Action)).Should().ContainSingle().Which.Should().Be(("Task", "create"));
    }

    [Fact]
    public void A_decision_leaves_its_options_branches_and_assignee_to_the_step_to_read()
    {
        foreach (var name in new[] { "Options", "OnTimeout", "Branch.approve", "Branch.anything", "AssigneeUser", "AssigneeRole" })
        {
            ActionParameters.IsResolvedByTheAction("Decision", name).Should().BeTrue(name, "the step reads it as written, so a placeholder in it is seen and refused");
        }

        ActionParameters.IsResolvedByTheAction("Decision", "Title").Should().BeFalse();
        ActionParameters.IsResolvedByTheAction("Email", "AssigneeUser").Should().BeFalse();
    }

    [Fact]
    public void The_branch_names_of_each_type_are_the_ones_it_runs()
    {
        BranchParameters.IsBranch("Conditional", "ThenActions").Should().BeTrue();
        BranchParameters.IsBranch("Conditional", "OnTimeout").Should().BeFalse("a Conditional does not run it, though the walkers read it");
        BranchParameters.IsWalked("Conditional", "OnTimeout").Should().BeTrue();
        BranchParameters.IsBranch("Wait", "OnTimeout").Should().BeTrue();
        BranchParameters.IsBranch("Wait", "ThenActions").Should().BeFalse();
        BranchParameters.IsBranch("Decision", "Branch.approve").Should().BeTrue();
        BranchParameters.IsWalked("decision", "BRANCH.approve").Should().BeTrue();
        BranchParameters.IsWalked("Wait", "Branch.approve").Should().BeFalse("only a Decision has option branches");
        BranchParameters.IsWalked("Email", "OnTimeout").Should().BeFalse();
    }

    [Fact]
    public void A_request_a_webhook_and_a_publish_run_the_onTimeout_branch_and_no_other_type_that_cannot_resume_does()
    {
        BranchParameters.IsBranch("Request", "OnTimeout").Should().BeTrue();
        BranchParameters.IsBranch("Webhook", "OnTimeout").Should().BeTrue();
        BranchParameters.IsBranch("Publish", "OnTimeout").Should().BeTrue();
        BranchParameters.IsBranch("Publish", "ThenActions").Should().BeFalse("a Publish runs only its OnTimeout");
        BranchParameters.IsBranch("Webhook", "onTimeout").Should().BeTrue("the name is read in any casing");
        BranchParameters.IsBranch("Webhook", "ThenActions").Should().BeFalse("a Webhook runs only its OnTimeout");
        BranchParameters.IsBranch("webhook", "OnTimeout").Should().BeFalse("the type is exact, as the runner looks it up");
        BranchParameters.IsBranch("Email", "OnTimeout").Should().BeFalse();
        BranchParameters.IsBranch("CreateContent", "OnTimeout").Should().BeFalse();

        BranchParameters.Carries("Webhook").Should().BeTrue();
        BranchParameters.Carries("Publish").Should().BeTrue();
        BranchParameters.Carries("webhook").Should().BeTrue("the safety walks read any casing");
        BranchParameters.Carries("Email").Should().BeFalse();
        BranchParameters.IsWalked("WEBHOOK", "ontimeout").Should().BeTrue();
        BranchParameters.IsWalked("Request", "ElseActions").Should().BeTrue();
        BranchParameters.IsWalked("Webhook", "Branch.approve").Should().BeFalse("only a Decision has option branches");

        foreach (var type in new[] { "Request", "Webhook", "Publish" })
        {
            ActionParameters.IsResolvedByTheAction(type, "OnTimeout").Should().BeTrue($"{type} runs its branch itself, with no registry to say so");
            ActionParameters.IsResolvedByTheAction(type, "Url").Should().BeFalse(type);
        }

        ActionParameters.IsResolvedByTheAction("Email", "OnTimeout").Should().BeFalse();
    }

    /// <summary>The parameters a step of this type needs to be a valid one, with no <c>ResumeOn</c>.</summary>
    private static Dictionary<string, string> StepParameters(string type) => type switch
    {
        "Request" => new() { ["Request"] = "x" },
        "Publish" => new()
        {
            ["Url"] = "https://hooks.example.com/x", ["Topic"] = "t", ["MessageType"] = "m", ["Payload"] = "{\"x\":\"{{id}}\"}",
        },
        _ => new() { ["Url"] = "https://hooks.example.com/x" },
    };

    [Theory]
    [InlineData("Request", "OnTimeout")]
    [InlineData("Request", "Branch.approve")]
    [InlineData("Webhook", "OnTimeout")]
    [InlineData("Webhook", "Branch.approve")]
    [InlineData("Publish", "OnTimeout")]
    [InlineData("Publish", "Branch.approve")]
    public void A_step_that_resumes_on_a_callback_is_refused_inside_a_decision_branch(string type, string branch)
    {
        var parameters = StepParameters(type);
        parameters["ResumeOn"] = "callback";
        parameters["Timeout"] = "1h";

        var errors = Errors(Decision(p => p[branch] = Steps(Child(type, parameters))));

        errors.Should().Contain(e => e.Field == $"actions[0].parameters.{branch}[0].parameters"
            && e.Message.StartsWith($"A {type} that resumes on a callback cannot be inside a branch"));

        var nested = Child("Conditional", new() { ["Condition"] = "a == b", ["ThenActions"] = Steps(Child(type, parameters)) });
        Errors(Decision(p => p[branch] = Steps(nested))).Should().Contain(e => e.Message.StartsWith($"A {type} that resumes on a callback cannot be inside a branch"));
    }

    [Theory]
    [InlineData("Request")]
    [InlineData("Webhook")]
    [InlineData("Publish")]
    public void A_step_that_does_not_resume_on_a_callback_is_not_refused_inside_a_decision_branch(string type)
    {
        var parameters = StepParameters(type);

        Errors(Decision(p => p["Branch.approve"] = Steps(Child(type, parameters))))
            .Should().NotContain(e => e.Message.Contains("resumes on a callback"));
    }

    [Theory]
    [InlineData("Request")]
    [InlineData("Webhook")]
    [InlineData("Publish")]
    public void A_step_output_in_a_child_email_of_an_onTimeout_is_warned_about_once(string type)
    {
        var registry = new Mock<IWorkflowPluginRegistry>();
        registry.Setup(r => r.IsActionRegistered(It.IsAny<string>())).Returns(true);
        registry.Setup(r => r.GetActionMetadata(It.IsAny<string>())).Returns((string t) => new WorkflowActionMetadata
        {
            Type = t,
            SelfResolvedParameters = t is "Request" or "Webhook" or "Publish" ? ["OnTimeout"] : [],
        });
        var validator = new WorkflowSchemaValidator(registry.Object, Mock.Of<Marten.IQuerySession>(), null,
            WorkflowTriggerRegistry.BuiltIn, new WorkflowExecutors([]));

        var child = Child("Email", new() { ["To"] = "a@example.com", ["Attachments"] = "{{actions.0.FileId}}" });
        var parameters = StepParameters(type);
        parameters["ResumeOn"] = "callback";
        parameters["Timeout"] = "1h";
        parameters["OnTimeout"] = Steps(child);

        var result = validator.Validate(new WorkflowDefinition
        {
            Name = "Once",
            TriggerContentType = "ticket",
            TriggerEvent = "Created",
            Actions = [new WorkflowAction { Type = type, Parameters = parameters }],
        });

        result.Warnings.Should().ContainSingle("the child email has its own warning, so the branch does not say it again")
            .Which.Field.Should().Be("actions[0].parameters.OnTimeout[0].parameters.Attachments");
    }
}
