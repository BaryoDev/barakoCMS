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
        var result = _validator.Validate(WorkflowWith(Step(parent, [Email(), Child("Bogus")], branch)));

        Assert.False(result.IsValid);
        var error = Assert.Single(result.Errors, e => e.Field == $"actions[0].parameters.{branch}[1].type");
        Assert.StartsWith("Unknown action type 'Bogus'. Available types:", error.Message);
    }

    [Fact]
    public void An_unknown_action_type_two_levels_down_is_refused_with_its_path()
    {
        var inner = Step("Conditional", [Child("Bogus")], "ThenActions");
        var middle = Step("Conditional", [Email(), ChildOf(inner)], "ElseActions");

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
        var inner = Step("Conditional", [Email()], "ThenActions");
        var outer = Step("Conditional", [Email(), ChildOf(inner)], "ThenActions");
        outer.Parameters["ElseActions"] = Branch(Email());

        var result = _validator.Validate(WorkflowWith(outer));

        Assert.True(result.IsValid, string.Join("; ", result.Errors.Select(e => $"{e.Field}: {e.Message}")));
        Assert.Empty(result.Errors);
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

    private static string Branch(params object[] children) =>
        System.Text.Json.JsonSerializer.Serialize(children);

    private static string Branch(WorkflowAction email) => Branch(ChildOf(email));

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
