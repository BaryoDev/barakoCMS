using barakoCMS.Features.Workflows;
using barakoCMS.Features.Workflows.Actions;
using barakoCMS.Infrastructure.Services;
using barakoCMS.Models;
using Microsoft.Extensions.Configuration;
using Moq;
using Xunit;

namespace BarakoCMS.Tests.Features.Workflows;

public class WorkflowSchemaValidatorTests
{
    private readonly Mock<IWorkflowPluginRegistry> _mockRegistry;
    private readonly WorkflowSchemaValidator _validator;

    public WorkflowSchemaValidatorTests()
    {
        _mockRegistry = new Mock<IWorkflowPluginRegistry>();
        SetupMockRegistry();
        // These cover the synchronous checks, which never read the session. The transition trigger
        // needs the content type it names, so its tests go through the real store in
        // WorkflowTransitionTriggerTests rather than being mocked here.
        _validator = new WorkflowSchemaValidator(_mockRegistry.Object, Mock.Of<Marten.IQuerySession>(), null,
            barakoCMS.Features.Workflows.WorkflowTriggerRegistry.BuiltIn, new barakoCMS.Features.Workflows.WorkflowExecutors([]));
    }

    [Fact]
    public void Validate_ValidWorkflow_ShouldReturnValid()
    {
        // Arrange
        var workflow = new WorkflowDefinition
        {
            Name = "Test Workflow",
            TriggerContentType = "PurchaseOrder",
            TriggerEvent = "Created",
            Conditions = new Dictionary<string, string> { { "Status", "Approved" } },
            Actions = new List<WorkflowAction>
            {
                new()
                {
                    Type = "Email",
                    Parameters = new Dictionary<string, string>
                    {
                        { "To", "admin@example.com" },
                        { "Subject", "Test" },
                        { "Body", "Test message" }
                    }
                }
            }
        };

        // Act
        var result = _validator.Validate(workflow);

        // Assert
        Assert.True(result.IsValid);
        Assert.Empty(result.Errors);
    }

    [Fact]
    public void Validate_MissingName_ShouldReturnError()
    {
        // Arrange
        var workflow = new WorkflowDefinition
        {
            Name = "",
            TriggerContentType = "PurchaseOrder",
            TriggerEvent = "Created",
            Actions = new List<WorkflowAction>
            {
                new() { Type = "Email", Parameters = new() { { "To", "test@test.com" }, { "Subject", "Test" }, { "Body", "Body" } } }
            }
        };

        // Act
        var result = _validator.Validate(workflow);

        // Assert
        Assert.False(result.IsValid);
        Assert.Contains(result.Errors, e => e.Field == "name" && e.Message.Contains("required"));
    }

    [Fact]
    public void Validate_MissingTriggerContentType_ShouldReturnError()
    {
        // Arrange
        var workflow = new WorkflowDefinition
        {
            Name = "Test",
            TriggerContentType = "",
            TriggerEvent = "Created",
            Actions = new List<WorkflowAction>
            {
                new() { Type = "Email", Parameters = new() { { "To", "test@test.com" }, { "Subject", "Test" }, { "Body", "Body" } } }
            }
        };

        // Act
        var result = _validator.Validate(workflow);

        // Assert
        Assert.False(result.IsValid);
        Assert.Contains(result.Errors, e => e.Field == "triggerContentType");
    }

    [Fact]
    public void An_empty_list_with_no_single_type_is_refused_as_a_missing_trigger()
    {
        var workflow = EmailWorkflow(single: "", list: []);

        var result = _validator.Validate(workflow);

        Assert.False(result.IsValid);
        var error = Assert.Single(result.Errors);
        Assert.Equal("triggerContentType", error.Field);
        Assert.Contains("required", error.Message);
    }

    [Fact]
    public void A_list_of_types_without_the_single_field_is_valid()
    {
        var result = _validator.Validate(EmailWorkflow(single: "", list: ["page", "post"]));

        Assert.True(result.IsValid, string.Join("; ", result.Errors.Select(e => $"{e.Field}: {e.Message}")));
    }

    [Fact]
    public void A_blank_entry_in_the_list_is_refused_and_named_by_its_position()
    {
        var result = _validator.Validate(EmailWorkflow(single: "", list: ["page", " "]));

        Assert.False(result.IsValid);
        var error = Assert.Single(result.Errors);
        Assert.Equal("triggerContentTypes[1]", error.Field);
    }

    private static WorkflowDefinition EmailWorkflow(string single, List<string> list) => new()
    {
        Name = "Test",
        TriggerContentType = single,
        TriggerContentTypes = list,
        TriggerEvent = "Created",
        Actions = new List<WorkflowAction>
        {
            new() { Type = "Email", Parameters = new() { { "To", "test@test.com" }, { "Subject", "Test" }, { "Body", "Body" } } }
        }
    };

    [Fact]
    public void Validate_InvalidTriggerEvent_ShouldReturnError()
    {
        // Arrange
        var workflow = new WorkflowDefinition
        {
            Name = "Test",
            TriggerContentType = "PurchaseOrder",
            TriggerEvent = "InvalidEvent",
            Actions = new List<WorkflowAction>
            {
                new() { Type = "Email", Parameters = new() { { "To", "test@test.com" }, { "Subject", "Test" }, { "Body", "Body" } } }
            }
        };

        // Act
        var result = _validator.Validate(workflow);

        // Assert
        Assert.False(result.IsValid);
        Assert.Contains(result.Errors, e => e.Field == "triggerEvent" && e.Message.Contains("must be one of"));
    }

    [Fact]
    public void Validate_NoActions_ShouldReturnError()
    {
        // Arrange
        var workflow = new WorkflowDefinition
        {
            Name = "Test",
            TriggerContentType = "PurchaseOrder",
            TriggerEvent = "Created",
            Actions = new List<WorkflowAction>()
        };

        // Act
        var result = _validator.Validate(workflow);

        // Assert
        Assert.False(result.IsValid);
        Assert.Contains(result.Errors, e => e.Field == "actions" && e.Message.Contains("At least one action is required"));
    }

    [Fact]
    public void Validate_UnknownActionType_ShouldReturnError()
    {
        // Arrange
        var workflow = new WorkflowDefinition
        {
            Name = "Test",
            TriggerContentType = "PurchaseOrder",
            TriggerEvent = "Created",
            Actions = new List<WorkflowAction>
            {
                new() { Type = "UnknownAction", Parameters = new() }
            }
        };

        // Act
        var result = _validator.Validate(workflow);

        // Assert
        Assert.False(result.IsValid);
        Assert.Contains(result.Errors, e => e.Field == "actions[0].type" && e.Message.Contains("Unknown action type"));
    }

    [Fact]
    public void Validate_MissingRequiredParameter_ShouldReturnError()
    {
        // Arrange
        var workflow = new WorkflowDefinition
        {
            Name = "Test",
            TriggerContentType = "PurchaseOrder",
            TriggerEvent = "Created",
            Actions = new List<WorkflowAction>
            {
                new()
                {
                    Type = "Email",
                    Parameters = new Dictionary<string, string>
                    {
                        { "To", "admin@example.com" }
                        // Missing Subject and Body
                    }
                }
            }
        };

        // Act
        var result = _validator.Validate(workflow);

        // Assert
        Assert.False(result.IsValid);
        Assert.Contains(result.Errors, e => e.Field.Contains("Subject"));
        Assert.Contains(result.Errors, e => e.Field.Contains("Body"));
    }

    [Fact]
    public void Validate_MultipleErrors_ShouldReturnAllErrors()
    {
        // Arrange
        var workflow = new WorkflowDefinition
        {
            Name = "",
            TriggerContentType = "",
            TriggerEvent = "",
            Actions = new List<WorkflowAction>()
        };

        // Act
        var result = _validator.Validate(workflow);

        // Assert
        Assert.False(result.IsValid);
        Assert.True(result.Errors.Count >= 4); // name, triggerContentType, triggerEvent, actions
    }

    [Theory]
    [InlineData("Conditional", "ThenActions")]
    [InlineData("Conditional", "ElseActions")]
    [InlineData("Wait", "OnTimeout")]
    [InlineData("Request", "OnTimeout")]
    public void An_unknown_action_type_in_a_branch_is_refused_with_its_path(string parent, string branch)
    {
        var result = _validator.Validate(WorkflowWith(Step(parent, [EmailChild(), Child("Bogus")], branch)));

        Assert.False(result.IsValid);
        var error = Assert.Single(result.Errors, e => e.Field == $"actions[0].parameters.{branch}[1].type");
        Assert.StartsWith("Unknown action type 'Bogus'. Available types:", error.Message);
    }

    [Fact]
    public void An_unknown_action_type_two_levels_down_is_refused_with_its_path()
    {
        var inner = Step("Conditional", [Child("Bogus")], "ThenActions");
        var middle = Step("Conditional", [EmailChild(), ChildOf(inner)], "ElseActions");

        var result = _validator.Validate(WorkflowWith(Email(), middle));

        Assert.False(result.IsValid);
        Assert.Contains(result.Errors,
            e => e.Field == "actions[1].parameters.ElseActions[1].parameters.ThenActions[0].type"
                && e.Message.StartsWith("Unknown action type 'Bogus'"));
    }

    [Fact]
    public void A_branch_child_with_no_type_is_refused_like_a_top_level_step()
    {
        var result = _validator.Validate(WorkflowWith(Step("Conditional", [Child("")], "ThenActions")));

        Assert.Contains(result.Errors, e => e.Field == "actions[0].parameters.ThenActions[0].type" && e.Message == "Action type is required");
    }

    [Fact]
    public void A_workflow_with_known_types_in_nested_branches_is_still_valid()
    {
        var inner = Step("Conditional", [EmailChild()], "ThenActions");
        var outer = Step("Conditional", [EmailChild(), ChildOf(inner)], "ThenActions");
        outer.Parameters["ElseActions"] = Branch(EmailChild());

        var result = _validator.Validate(WorkflowWith(outer));

        Assert.True(result.IsValid, string.Join("; ", result.Errors.Select(e => $"{e.Field}: {e.Message}")));
        Assert.Empty(result.Errors);
    }

    [Fact]
    public void A_branch_child_whose_type_key_is_not_spelled_Type_is_refused_as_having_none()
    {
        var branch = """[{"type":"Email","Parameters":{"To":"a@b.c","Subject":"s","Body":"b"}}]""";
        var step = new WorkflowAction { Type = "Conditional", Parameters = new() { ["ThenActions"] = branch } };

        var result = _validator.Validate(WorkflowWith(step));

        Assert.Contains(result.Errors, e => e.Field == "actions[0].parameters.ThenActions[0].type" && e.Message == "Action type is required");
    }

    [Fact]
    public void A_branch_with_a_lone_surrogate_in_a_parameter_is_read_without_throwing()
    {
        var branch = """[{"Type":"Email","Parameters":{"To":"a@b.c","Subject":"s","Body":"\ud83d"}}]""";
        var step = new WorkflowAction { Type = "Conditional", Parameters = new() { ["ThenActions"] = branch } };
        var nested = new WorkflowAction
        {
            Type = "Conditional",
            Parameters = new() { ["ThenActions"] = """[{"Type":"Conditional","Parameters":{"Note":"\ud83d","ThenActions":"[{\"Type\":\"Bogus\"}]"}}]""" },
        };

        var valid = Record.Exception(() => _validator.Validate(WorkflowWith(step)));
        var deep = _validator.Validate(WorkflowWith(nested));

        Assert.Null(valid);
        Assert.Contains(deep.Errors, e => e.Field == "actions[0].parameters.ThenActions[0].parameters.ThenActions[0].type");
    }

    // The branches below hold the JSON escape for half of a surrogate pair, not the character. It
    // parses, and reading it as a string throws.

    [Theory]
    [InlineData("""[{"Type":"Email","Parameters":{"To":"a@b.c","Subject":"s","Body":"\ud83d"}}]""")]
    [InlineData("""[{"Type":"Email","\ud83d":"x","Parameters":{"To":"a@b.c","Subject":"s","Body":"b"}}]""")]
    public void A_valid_branch_with_a_lone_surrogate_goes_on_to_the_save_rights_without_throwing(string branch)
    {
        var workflow = WorkflowWith(new WorkflowAction { Type = "Conditional", Parameters = new() { ["ThenActions"] = branch } });

        Assert.True(_validator.Validate(workflow).IsValid);
        Assert.Null(Record.Exception(() => WorkflowSaveRights.Needs(workflow).ToList()));
    }

    [Fact]
    public void A_lone_surrogate_in_a_branch_childs_property_name_is_read_without_throwing()
    {
        var branch = """[{"Type":"Email","\ud83d":"x","onFailure":"Continue","Parameters":{"To":"a@b.c","Subject":"s","Body":"b"}}]""";
        var step = new WorkflowAction { Type = "Conditional", Parameters = new() { ["ThenActions"] = branch } };

        var result = ValidatedWithoutThrowing(step);

        Assert.Contains(result.Errors, e => e.Field == "actions[0].parameters.ThenActions[0].onFailure");
    }

    [Fact]
    public void A_lone_surrogate_in_a_branch_childs_type_is_refused_as_a_missing_type()
    {
        var step = new WorkflowAction { Type = "Conditional", Parameters = new() { ["ElseActions"] = """[{"Type":"\ud83d"}]""" } };

        var result = ValidatedWithoutThrowing(step);

        Assert.Contains(result.Errors, e => e.Field == "actions[0].parameters.ElseActions[0].type" && e.Message == "Action type is required");
    }

    [Theory]
    [InlineData("""[{"Type":"Wait","\ud83d":"x","Parameters":{"Delay":"1h"}}]""", "A Wait cannot be inside a branch")]
    [InlineData("""[{"Type":"Wait\ud83d","Parameters":{"Delay":"1h"}}]""", "Action type is required")]
    public void A_lone_surrogate_in_a_Wait_inside_a_branch_is_read_without_throwing(string branch, string message)
    {
        var step = new WorkflowAction { Type = "Conditional", Parameters = new() { ["ThenActions"] = branch } };

        var result = ValidatedWithoutThrowing(step);

        Assert.Contains(result.Errors, e => e.Field == "actions[0].parameters.ThenActions[0].type" && e.Message.StartsWith(message));
    }

    [Fact]
    public void A_lone_surrogate_in_a_Request_OnTimeout_childs_ResumeOn_is_read_without_throwing()
    {
        var branch = """[{"Type":"Request","Parameters":{"Url":"https://hooks.example.com/x","ResumeOn":"\ud83d"}}]""";
        var step = new WorkflowAction
        {
            Type = "Request",
            Parameters = new() { ["Url"] = "https://hooks.example.com/x", ["OnTimeout"] = branch },
        };

        ValidatedWithoutThrowing(step);
    }

    private WorkflowValidationResult ValidatedWithoutThrowing(WorkflowAction step)
    {
        WorkflowValidationResult? result = null;

        var error = Record.Exception(() => result = _validator.Validate(WorkflowWith(step)));

        Assert.Null(error);
        Assert.NotNull(result);
        return result;
    }

    [Theory]
    [InlineData("not json")]
    [InlineData("{\"Type\":\"Bogus\"}")]
    [InlineData("\"Bogus\"")]
    [InlineData("[1,\"x\",null,[]]")]
    public void A_branch_that_is_not_a_list_of_steps_does_not_throw(string branch)
    {
        var step = new WorkflowAction { Type = "Conditional", Parameters = new() { ["ThenActions"] = branch } };

        var error = Record.Exception(() => _validator.Validate(WorkflowWith(step)));

        Assert.Null(error);
    }

    [Fact]
    public void Unknown_types_in_a_long_branch_are_listed_up_to_a_cap_and_the_rest_summarised()
    {
        var children = Enumerable.Range(0, 200).Select(_ => Child("Bogus")).ToArray();

        var result = _validator.Validate(WorkflowWith(Step("Conditional", children, "ThenActions")));

        var unknown = result.Errors.Where(e => e.Message.StartsWith("Unknown action type")).ToList();
        Assert.Equal(WorkflowSchemaValidator.MaxBranchTypeErrors, unknown.Count);
        var more = Assert.Single(result.Errors, e => e.Message.StartsWith("More than"));
        Assert.Contains(WorkflowSchemaValidator.MaxBranchTypeErrors.ToString(), more.Message);
    }

    private static WorkflowDefinition WorkflowWith(params WorkflowAction[] actions) => new()
    {
        Name = "Nested",
        TriggerContentType = "PurchaseOrder",
        TriggerEvent = "Created",
        Actions = actions.ToList(),
    };

    private static WorkflowAction Email() => new()
    {
        Type = "Email",
        Parameters = new() { ["To"] = "admin@example.com", ["Subject"] = "Hi", ["Body"] = "Hello" },
    };

    private static object Child(string type) => new { Type = type, Parameters = new Dictionary<string, string>() };

    private static object ChildOf(WorkflowAction action) => new { action.Type, action.Parameters };

    private static object EmailChild() => ChildOf(Email());

    private static string Branch(params object[] children) =>
        System.Text.Json.JsonSerializer.Serialize(children);

    private static WorkflowAction Step(string type, object[] children, string branch) => new()
    {
        Type = type,
        Parameters = new() { [branch] = Branch(children) },
    };

    [Fact]
    public void A_webhook_with_a_secret_and_an_http_url_is_refused()
    {
        var result = _validator.Validate(SignedWebhook("http://hooks.example.com/x", secret: "whsec_x"));

        Assert.False(result.IsValid);
        var error = Assert.Single(result.Errors, e => e.Field == "actions[0].parameters.Url");
        Assert.Contains("https", error.Message);
        Assert.Contains(WebhookSigning.AllowInsecureSignedUrlsKey, error.Message);
    }

    [Fact]
    public void An_http_url_is_accepted_without_a_secret_and_with_the_opt_in()
    {
        Assert.True(_validator.Validate(SignedWebhook("http://hooks.example.com/x", secret: null)).IsValid);
        Assert.True(_validator.Validate(SignedWebhook("https://hooks.example.com/x", secret: "whsec_x")).IsValid);

        var optedIn = new WorkflowSchemaValidator(_mockRegistry.Object, Mock.Of<Marten.IQuerySession>(),
            new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                [WebhookSigning.AllowInsecureSignedUrlsKey] = "true",
            }).Build(),
            barakoCMS.Features.Workflows.WorkflowTriggerRegistry.BuiltIn, new barakoCMS.Features.Workflows.WorkflowExecutors([]));

        Assert.True(optedIn.Validate(SignedWebhook("http://hooks.example.com/x", secret: "whsec_x")).IsValid);
    }

    private static WorkflowDefinition SignedWebhook(string url, string? secret)
    {
        var parameters = new Dictionary<string, string> { ["Url"] = url };
        if (secret is not null) parameters["Secret"] = secret;

        return new WorkflowDefinition
        {
            Name = "Signed hook",
            TriggerContentType = "PurchaseOrder",
            TriggerEvent = "Created",
            Actions = new List<WorkflowAction> { new() { Type = "Webhook", Parameters = parameters } },
        };
    }

    private void SetupMockRegistry()
    {
        _mockRegistry.Setup(r => r.IsActionRegistered("Email")).Returns(true);
        _mockRegistry.Setup(r => r.IsActionRegistered("SMS")).Returns(true);
        _mockRegistry.Setup(r => r.IsActionRegistered("Webhook")).Returns(true);
        _mockRegistry.Setup(r => r.IsActionRegistered("Conditional")).Returns(true);
        _mockRegistry.Setup(r => r.IsActionRegistered("Wait")).Returns(true);
        _mockRegistry.Setup(r => r.IsActionRegistered("Request")).Returns(true);
        _mockRegistry.Setup(r => r.IsActionRegistered(It.IsNotIn("Email", "SMS", "Webhook", "Conditional", "Wait", "Request"))).Returns(false);

        _mockRegistry.Setup(r => r.GetActionMetadata("Email")).Returns(new WorkflowActionMetadata
        {
            Type = "Email",
            RequiredParameters = new List<string> { "To", "Subject", "Body" }
        });

        _mockRegistry.Setup(r => r.GetAllActions()).Returns(new List<WorkflowActionMetadata>
        {
            new() { Type = "Email" },
            new() { Type = "SMS" },
            new() { Type = "Webhook" }
        });
    }
}
