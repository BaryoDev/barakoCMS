using barakoCMS.Features.Workflows;
using barakoCMS.Features.Workflows.Actions;
using barakoCMS.Infrastructure.Attributes;
using barakoCMS.Infrastructure.Services;
using barakoCMS.Models;
using Xunit;

namespace BarakoCMS.Tests.Features.Workflows;

public class WorkflowPluginRegistryTests
{
    [Fact]
    public void GetAllActions_ShouldReturnAllRegisteredActions()
    {
        // Arrange
        var actions = GetTestActions();
        var registry = new WorkflowPluginRegistry(actions);

        // Act
        var result = registry.GetAllActions();

        // Assert
        Assert.NotNull(result);
        Assert.Equal(6, result.Count);
        Assert.Contains(result, a => a.Type == "Email");
        Assert.Contains(result, a => a.Type == "SMS");
        Assert.Contains(result, a => a.Type == "Webhook");
        Assert.Contains(result, a => a.Type == "CreateTask");
        Assert.Contains(result, a => a.Type == "UpdateField");
        Assert.Contains(result, a => a.Type == "Conditional");
    }

    [Fact]
    public void GetActionMetadata_ShouldReturnCorrectMetadata()
    {
        // Arrange
        var actions = GetTestActions();
        var registry = new WorkflowPluginRegistry(actions);

        // Act
        var metadata = registry.GetActionMetadata("Email");

        // Assert
        Assert.NotNull(metadata);
        Assert.Equal("Email", metadata.Type);
        Assert.Equal("Send email notifications", metadata.Description);
        Assert.Contains("To", metadata.RequiredParameters);
        Assert.Contains("Subject", metadata.RequiredParameters);
        Assert.Contains("Body", metadata.RequiredParameters);
    }

    [Fact]
    public void GetActionMetadata_WithUnknownType_ShouldReturnNull()
    {
        // Arrange
        var actions = GetTestActions();
        var registry = new WorkflowPluginRegistry(actions);

        // Act
        var metadata = registry.GetActionMetadata("UnknownAction");

        // Assert
        Assert.Null(metadata);
    }

    [Fact]
    public void IsActionRegistered_WithKnownType_ShouldReturnTrue()
    {
        // Arrange
        var actions = GetTestActions();
        var registry = new WorkflowPluginRegistry(actions);

        // Act
        var result = registry.IsActionRegistered("Email");

        // Assert
        Assert.True(result);
    }

    [Fact]
    public void IsActionRegistered_WithUnknownType_ShouldReturnFalse()
    {
        // Arrange
        var actions = GetTestActions();
        var registry = new WorkflowPluginRegistry(actions);

        // Act
        var result = registry.IsActionRegistered("UnknownAction");

        // Assert
        Assert.False(result);
    }

    [Fact]
    public void Optional_parameters_are_reported_and_credential_names_among_them_are_marked_secret()
    {
        var registry = new WorkflowPluginRegistry(new List<IWorkflowAction> { new MockSignedAction() });

        var metadata = registry.GetActionMetadata("Signed");

        Assert.NotNull(metadata);
        Assert.Equal(["Url", "ApiToken"], metadata.RequiredParameters);
        Assert.Equal(["Secret", "Label"], metadata.OptionalParameters);
        Assert.Equal(["ApiToken", "Secret"], metadata.SecretParameters);
    }

    [Fact]
    public void An_action_that_declares_no_optional_parameters_reports_empty_lists()
    {
        var registry = new WorkflowPluginRegistry(new List<IWorkflowAction> { new MockEmailAction(), new MockSmsAction() });

        var declared = registry.GetActionMetadata("Email");
        var undecorated = registry.GetActionMetadata("SMS");

        Assert.NotNull(declared);
        Assert.Equal(3, declared.RequiredParameters.Count);
        Assert.Empty(declared.OptionalParameters);
        Assert.Empty(declared.SecretParameters);

        Assert.NotNull(undecorated);
        Assert.Empty(undecorated.OptionalParameters);
        Assert.Empty(undecorated.SecretParameters);
    }

    [Fact]
    public void A_declared_group_is_reported_by_name_and_an_undeclared_one_is_null()
    {
        var registry = new WorkflowPluginRegistry(new List<IWorkflowAction>
        {
            new MockGroupedAction(), new MockSignedAction(), new MockSmsAction()
        });

        Assert.Equal("Data", registry.GetActionMetadata("Grouped")?.Group);
        Assert.NotNull(registry.GetActionMetadata("Signed"));
        Assert.Null(registry.GetActionMetadata("Signed")!.Group);
        Assert.NotNull(registry.GetActionMetadata("SMS"));
        Assert.Null(registry.GetActionMetadata("SMS")!.Group);
    }

    [WorkflowActionMetadata(Description = "Grouped test action", Group = WorkflowActionGroup.Data)]
    private class MockGroupedAction : IWorkflowAction
    {
        public string Type => "Grouped";
        public Task<barakoCMS.Features.Workflows.WorkflowActionResult> RunAsync(Dictionary<string, string> parameters, barakoCMS.Models.Content content, CancellationToken ct)
            => Task.FromResult(barakoCMS.Features.Workflows.WorkflowActionResult.Success());
    }

    [WorkflowActionMetadata(
        Description = "Signed test action",
        RequiredParameters = new[] { "Url", "ApiToken" },
        OptionalParameters = new[] { "Secret", "Label" }
    )]
    private class MockSignedAction : IWorkflowAction
    {
        public string Type => "Signed";
        public Task<barakoCMS.Features.Workflows.WorkflowActionResult> RunAsync(Dictionary<string, string> parameters, barakoCMS.Models.Content content, CancellationToken ct)
            => Task.FromResult(barakoCMS.Features.Workflows.WorkflowActionResult.Success());
    }

    private List<IWorkflowAction> GetTestActions()
    {
        return new List<IWorkflowAction>
        {
            new MockEmailAction(),
            new MockSmsAction(),
            new MockWebhookAction(),
            new MockCreateTaskAction(),
            new MockUpdateFieldAction(),
            new MockConditionalAction()
        };
    }

    // Mock action classes for testing (simplified versions)
    [WorkflowActionMetadata(
        Description = "Send email notifications",
        RequiredParameters = new[] { "To", "Subject", "Body" },
        ExampleJson = @"{""Type"":""Email"",""Parameters"":{""To"":""test@test.com"",""Subject"":""Test"",""Body"":""Body""}}"
    )]
    private class MockEmailAction : IWorkflowAction
    {
        public string Type => "Email";
        public Task<barakoCMS.Features.Workflows.WorkflowActionResult> RunAsync(Dictionary<string, string> parameters, barakoCMS.Models.Content content, CancellationToken ct)
            => Task.FromResult(barakoCMS.Features.Workflows.WorkflowActionResult.Success());
    }

    private class MockSmsAction : IWorkflowAction
    {
        public string Type => "SMS";
        public Task<barakoCMS.Features.Workflows.WorkflowActionResult> RunAsync(Dictionary<string, string> parameters, barakoCMS.Models.Content content, CancellationToken ct)
            => Task.FromResult(barakoCMS.Features.Workflows.WorkflowActionResult.Success());
    }

    private class MockWebhookAction : IWorkflowAction
    {
        public string Type => "Webhook";
        public Task<barakoCMS.Features.Workflows.WorkflowActionResult> RunAsync(Dictionary<string, string> parameters, barakoCMS.Models.Content content, CancellationToken ct)
            => Task.FromResult(barakoCMS.Features.Workflows.WorkflowActionResult.Success());
    }

    private class MockCreateTaskAction : IWorkflowAction
    {
        public string Type => "CreateTask";
        public Task<barakoCMS.Features.Workflows.WorkflowActionResult> RunAsync(Dictionary<string, string> parameters, barakoCMS.Models.Content content, CancellationToken ct)
            => Task.FromResult(barakoCMS.Features.Workflows.WorkflowActionResult.Success());
    }

    private class MockUpdateFieldAction : IWorkflowAction
    {
        public string Type => "UpdateField";
        public Task<barakoCMS.Features.Workflows.WorkflowActionResult> RunAsync(Dictionary<string, string> parameters, barakoCMS.Models.Content content, CancellationToken ct)
            => Task.FromResult(barakoCMS.Features.Workflows.WorkflowActionResult.Success());
    }

    private class MockConditionalAction : IWorkflowAction
    {
        public string Type => "Conditional";
        public Task<barakoCMS.Features.Workflows.WorkflowActionResult> RunAsync(Dictionary<string, string> parameters, barakoCMS.Models.Content content, CancellationToken ct)
            => Task.FromResult(barakoCMS.Features.Workflows.WorkflowActionResult.Success());
    }
}
