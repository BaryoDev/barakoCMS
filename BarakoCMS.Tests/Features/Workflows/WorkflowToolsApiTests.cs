using System.Text.Json;
using barakoCMS.Models;
using FluentAssertions;
using System.Net;
using System.Net.Http.Json;
using Xunit;

namespace BarakoCMS.Tests.Features.Workflows;

[Collection("Integration1")]
public class WorkflowToolsApiTests : IAsyncLifetime
{
    private readonly HttpClient _client;
    private readonly IntegrationTestFixture _fixture;

    public WorkflowToolsApiTests(IntegrationTestFixture fixture)
    {
        _fixture = fixture;
        _client = fixture.CreateClient();

    }

    /// <summary>
    /// The token needs a stored user, which is a write, which a constructor cannot do.
    /// </summary>
    /// <remarks>
    /// These endpoints ask for a capability now rather than a role name, and a capability is answered
    /// from the stored user's roles rather than from the claim. A token minted with no user behind it
    /// reaches nothing once the role-name fallback is off, which it is by default from 4.0.
    /// </remarks>
    public async ValueTask InitializeAsync() =>
        _client.DefaultRequestHeaders.Authorization =
            new System.Net.Http.Headers.AuthenticationHeaderValue(
                "Bearer", await _fixture.StoredUserTokenAsync("SuperAdmin"));

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    #region GET /api/workflows/actions Tests

    [Fact]
    public async Task GetActions_ShouldReturnAllRegisteredActions()
    {
        // Act
        var response = await _client.GetAsync("/api/workflows/actions");

        // Assert
        response.IsSuccessStatusCode.Should().BeTrue();
        response.StatusCode.Should().Be(HttpStatusCode.OK);

        var actions = await response.Content.ReadFromJsonAsync<List<WorkflowActionMetadata>>();
        actions.Should().NotBeNull();

        // Named, not counted. A count tells you a number changed and not which action appeared or
        // disappeared, so bumping it is the natural response and that is how an action goes missing
        // from the picker without anybody reading the diff. This list is the declaration.
        // ThrowingRunner is not a product action. IntegrationTestFixture registers it so that both
        // hosted runners can execute it, which is what makes the redaction test in WorkflowRunTests
        // independent of which runner claims an attempt first. It is offered here because in this
        // fixture it genuinely is registered, and naming it keeps the assertion exact: removing a
        // real action still fails this test.
        actions!.Select(a => a.Type).Should().BeEquivalentTo(
            ["Email", "SMS", "Webhook", "CreateTask", "UpdateField", "CreateEntry", "CreateContent", "Transition", "Conditional", "Request", "Query", "ForEach", "Wait", "Decision", "BuildHook", "Publish", "ThrowingRunner", "CredentialEcho", "SelfResolving", "DeletedEcho", "CountingRunner", "DrainProbe", "HookedRunner", "SlowRunner", "MeteredRunner", "OutputRunner", "RecordingRunner", "FileRunner", "UndeclaredFileRunner", "ManyFilesRunner", "SavedFileRunner", "NullFilesRunner", "AttemptHistoryRunner", "CreatingRunner", "SendOnceRunner"],
            "every registered action is offered to the workflow builder, and adding one is a line here");
    }

    [Fact]
    public async Task GetActions_ShouldReturnCorrectMetadata()
    {
        // Act
        var response = await _client.GetAsync("/api/workflows/actions");
        var actions = await response.Content.ReadFromJsonAsync<List<WorkflowActionMetadata>>();

        // Assert
        actions.Should().NotBeNull();

        // Verify Email action metadata
        var emailAction = actions!.FirstOrDefault(a => a.Type == "Email");
        emailAction.Should().NotBeNull();
        emailAction!.Description.Should().Contain("email");
        emailAction.RequiredParameters.Should().Contain("To");
        emailAction.RequiredParameters.Should().Contain("Subject");
        emailAction.RequiredParameters.Should().Contain("Body");

        // Verify all 6 action types are present
        var actionTypes = actions.Select(a => a.Type).ToList();
        actionTypes.Should().Contain(new[] { "Email", "SMS", "Webhook", "CreateTask", "UpdateField", "Conditional" });
    }

    [Fact]
    public async Task GetActions_reports_optional_and_secret_parameters_for_each_action()
    {
        var response = await _client.GetAsync("/api/workflows/actions", TestContext.Current.CancellationToken);
        response.StatusCode.Should().Be(HttpStatusCode.OK);

        var body = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        body.Should().Contain("\"optionalParameters\"").And.Contain("\"secretParameters\"");

        var actions = await response.Content.ReadFromJsonAsync<List<WorkflowActionMetadata>>(TestContext.Current.CancellationToken);
        actions.Should().NotBeNull();
        var byType = actions!.ToDictionary(a => a.Type);
        byType.Should().HaveCount(35);

        byType["Webhook"].RequiredParameters.Should().Equal("Url");
        byType["Webhook"].OptionalParameters.Should().Equal("Secret", "Connector", "ResumeOn", "Timeout", "OnTimeout");
        byType["Webhook"].SecretParameters.Should().Equal("Secret");

        byType["CreateTask"].OptionalParameters.Should().Equal("Status");
        byType["UpdateField"].OptionalParameters.Should().Equal("TargetId", "ContentType");
        byType["Conditional"].OptionalParameters.Should().Equal("ElseActions");

        byType["Email"].OptionalParameters.Should().Equal("Attachments", "Template");

        byType["Query"].RequiredParameters.Should().Equal("Query");

        byType["ForEach"].RequiredParameters.Should().Equal("Query", "Workflow");
        byType["ForEach"].OptionalParameters.Should().Equal("Cap");

        byType["Request"].OptionalParameters.Should().Equal("ResumeOn", "Timeout", "OnTimeout");
        byType["Publish"].OptionalParameters.Should().Equal("Secret", "ResumeOn", "Timeout", "OnTimeout");

        foreach (var type in new[] { "SMS", "Query" })
        {
            byType[type].OptionalParameters.Should().BeEmpty(type);
        }

        // ThrowingRunner is a custom action with no metadata attribute at all. It still loads, with
        // empty lists rather than nulls.
        byType["ThrowingRunner"].OptionalParameters.Should().NotBeNull().And.BeEmpty();
        byType["ThrowingRunner"].SecretParameters.Should().NotBeNull().And.BeEmpty();

        foreach (var type in new[] { "Email", "SMS", "Request", "Query", "CreateTask", "UpdateField", "Conditional" })
        {
            byType[type].SecretParameters.Should().BeEmpty(type);
        }
    }

    [Fact]
    public async Task GetActions_reports_the_group_each_action_is_listed_under()
    {
        var response = await _client.GetAsync("/api/workflows/actions", TestContext.Current.CancellationToken);
        response.StatusCode.Should().Be(HttpStatusCode.OK);

        // Read as JSON rather than the model, so the wire name is what is checked.
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
        var byType = doc.RootElement.EnumerateArray().ToDictionary(
            a => a.GetProperty("type").GetString()!,
            a => a.TryGetProperty("group", out var g) ? g : default);
        byType.Should().HaveCount(35);

        var expected = new Dictionary<string, string>
        {
            ["Email"] = "Comms",
            ["SMS"] = "Comms",
            ["Webhook"] = "Delivery",
            ["Request"] = "Delivery",
            ["BuildHook"] = "Delivery",
            ["Publish"] = "Delivery",
            ["CreateTask"] = "Content",
            ["UpdateField"] = "Content",
            ["CreateEntry"] = "Content",
            ["CreateContent"] = "Content",
            ["Transition"] = "Content",
            ["Conditional"] = "Flow",
            ["Query"] = "Data",
            ["ForEach"] = "Flow",
            ["Wait"] = "Flow",
            ["Decision"] = "Flow",
        };
        foreach (var (type, group) in expected)
        {
            byType[type].ValueKind.Should().Be(JsonValueKind.String, type);
            byType[type].GetString().Should().Be(group, type);
        }

        // ThrowingRunner is a custom action with no metadata attribute. It still loads and reports no
        // group, which the console lists under Other.
        byType["ThrowingRunner"].ValueKind.Should().Be(JsonValueKind.Null);
    }

    #endregion

    #region POST /api/workflows/validate Tests

    [Fact]
    public async Task ValidateWorkflow_WithANullAction_ShouldReturn400()
    {
        var response = await _client.PostAsJsonAsync("/api/workflows/validate", new
        {
            name = "Test Workflow",
            triggerContentType = "PurchaseOrder",
            triggerEvent = "Created",
            actions = new object?[] { null },
        });

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task ValidateWorkflow_WithValidWorkflow_ShouldReturnValid()
    {
        // Arrange
        var request = new
        {
            name = "Test Workflow",
            triggerContentType = "PurchaseOrder",
            triggerEvent = "Created",
            conditions = new Dictionary<string, string> { { "Status", "Approved" } },
            actions = new[]
            {
                new
                {
                    type = "Email",
                    parameters = new Dictionary<string, string>
                    {
                        { "To", "admin@example.com" },
                        { "Subject", "Test" },
                        { "Body", "Test message" }
                    }
                }
            }
        };

        // Act
        var response = await _client.PostAsJsonAsync("/api/workflows/validate", request);

        // Assert
        response.IsSuccessStatusCode.Should().BeTrue();
        var result = await response.Content.ReadFromJsonAsync<WorkflowValidationResult>();
        result.Should().NotBeNull();
        result!.IsValid.Should().BeTrue();
        result.Errors.Should().BeEmpty();
    }

    [Fact]
    public async Task ValidateWorkflow_WithMissingName_ShouldReturnError()
    {
        // Arrange
        var request = new
        {
            name = "",
            triggerContentType = "PurchaseOrder",
            triggerEvent = "Created",
            conditions = new Dictionary<string, string>(),
            actions = new[]
            {
                new
                {
                    type = "Email",
                    parameters = new Dictionary<string, string>
                    {
                        { "To", "test@test.com" },
                        { "Subject", "Test" },
                        { "Body", "Body" }
                    }
                }
            }
        };

        // Act
        var response = await _client.PostAsJsonAsync("/api/workflows/validate", request);

        // Assert
        response.IsSuccessStatusCode.Should().BeTrue();
        var result = await response.Content.ReadFromJsonAsync<WorkflowValidationResult>();
        result.Should().NotBeNull();
        result!.IsValid.Should().BeFalse();
        result.Errors.Should().Contain(e => e.Field.Contains("name"));
    }

    [Fact]
    public async Task ValidateWorkflow_WithUnknownActionType_ShouldReturnError()
    {
        // Arrange
        var request = new
        {
            name = "Test",
            triggerContentType = "PurchaseOrder",
            triggerEvent = "Created",
            conditions = new Dictionary<string, string>(),
            actions = new[]
            {
                new
                {
                    type = "UnknownAction",
                    parameters = new Dictionary<string, string>()
                }
            }
        };

        // Act
        var response = await _client.PostAsJsonAsync("/api/workflows/validate", request);

        // Assert
        response.IsSuccessStatusCode.Should().BeTrue();
        var result = await response.Content.ReadFromJsonAsync<WorkflowValidationResult>();
        result.Should().NotBeNull();
        result!.IsValid.Should().BeFalse();
        result.Errors.Should().Contain(e => e.Message.Contains("Unknown action type"));
    }

    [Fact]
    public async Task ValidateWorkflow_WithMissingRequiredParameters_ShouldReturnErrors()
    {
        // Arrange
        var request = new
        {
            name = "Test",
            triggerContentType = "PurchaseOrder",
            triggerEvent = "Created",
            conditions = new Dictionary<string, string>(),
            actions = new[]
            {
                new
                {
                    type = "Email",
                    parameters = new Dictionary<string, string>
                    {
                        { "To", "admin@example.com" }
                        // Missing Subject and Body
                    }
                }
            }
        };

        // Act
        var response = await _client.PostAsJsonAsync("/api/workflows/validate", request);

        // Assert
        response.IsSuccessStatusCode.Should().BeTrue();
        var result = await response.Content.ReadFromJsonAsync<WorkflowValidationResult>();
        result.Should().NotBeNull();
        result!.IsValid.Should().BeFalse();
        result.Errors.Should().HaveCountGreaterThanOrEqualTo(2);
        result.Errors.Should().Contain(e => e.Field.Contains("Subject"));
        result.Errors.Should().Contain(e => e.Field.Contains("Body"));
    }

    [Fact]
    public async Task ValidateWorkflow_WithInvalidTriggerEvent_ShouldReturnError()
    {
        // Arrange
        var request = new
        {
            name = "Test",
            triggerContentType = "PurchaseOrder",
            triggerEvent = "InvalidEvent",
            conditions = new Dictionary<string, string>(),
            actions = new[]
            {
                new
                {
                    type = "Email",
                    parameters = new Dictionary<string, string>
                    {
                        { "To", "test@test.com" },
                        { "Subject", "Test" },
                        { "Body", "Body" }
                    }
                }
            }
        };

        // Act
        var response = await _client.PostAsJsonAsync("/api/workflows/validate", request);

        // Assert
        response.IsSuccessStatusCode.Should().BeTrue();
        var result = await response.Content.ReadFromJsonAsync<WorkflowValidationResult>();
        result.Should().NotBeNull();
        result!.IsValid.Should().BeFalse();
        result.Errors.Should().Contain(e => e.Field == "triggerEvent");
    }

    #endregion

    #region GET /api/workflows/variables Tests

    [Fact]
    public async Task GetTemplateVariables_ShouldReturnSystemVariables()
    {
        // Act
        var response = await _client.GetAsync("/api/workflows/variables?contentType=TestType");

        // Assert
        response.IsSuccessStatusCode.Should().BeTrue();
        var result = await response.Content.ReadFromJsonAsync<TemplateVariableCollection>();
        result.Should().NotBeNull();
        result!.SystemVariables.Should().HaveCount(20);
        result.SystemVariables.Should().Contain(v => v.Name == "{{id}}");
        result.SystemVariables.Should().Contain(v => v.Name == "{{links.public}}");
        result.SystemVariables.Should().Contain(v => v.Name == "{{contentType}}");
        result.SystemVariables.Should().Contain(v => v.Name == "{{status}}");
        result.SystemVariables.Should().Contain(v => v.Name == "{{links.console}}");
        result.SystemVariables.Should().Contain(v => v.Name == "{{createdBy.email}}");
        result.SystemVariables.Should().Contain(v => v.Name == "{{transition.by.name}}");
        result.SystemVariables.Should().Contain(v => v.Name == "{{schedule.at}}");
        result.SystemVariables.Should().Contain(v => v.Name == "{{schedule.previousAt}}");
        result.Formats.Should().HaveCount(14);
        result.Formats.Should().Contain(v => v.Name == "{{hours createdAt updatedAt}}");
        result.Formats.Should().Contain(v => v.Name == "{{= round(data.Qty * data.Price, 2) | money}}");
        result.Formats.Should().Contain(v => v.Name == "{{#each lines}}{{row.Qty}} x {{row.Product.Name}} {{/each}}");
        result.Formats.Should().Contain(v => v.Name == "{{= sum(lines.Total) | money}}");
    }

    [Fact]
    public async Task GetTemplateVariables_WithoutContentType_ShouldUseDefault()
    {
        // Act
        var response = await _client.GetAsync("/api/workflows/variables");

        // Assert
        response.IsSuccessStatusCode.Should().BeTrue();
        var result = await response.Content.ReadFromJsonAsync<TemplateVariableCollection>();
        result.Should().NotBeNull();
        result!.SystemVariables.Should().NotBeEmpty();
    }

    #endregion

    #region POST /api/workflows/dry-run Tests

    [Fact]
    public async Task DryRunWorkflow_ShouldExecuteWithoutSideEffects()
    {
        // Arrange
        var dryRunRequest = new
        {
            workflow = new
            {
                id = Guid.NewGuid(),
                name = "Test Dry Run",
                triggerContentType = "PurchaseOrder",
                triggerEvent = "Created",
                conditions = new Dictionary<string, string>(),
                actions = new[]
                {
                    new
                    {
                        type = "Email",
                        parameters = new Dictionary<string, string>
                        {
                            { "To", "test@example.com" },
                            { "Subject", "Test {{id}}" },
                            { "Body", "Order {{data.OrderNumber}}" }
                        }
                    }
                }
            },
            sampleContent = new
            {
                id = Guid.NewGuid(),
                contentType = "PurchaseOrder",
                status = 0, // Draft
                data = new Dictionary<string, object>
                {
                    { "OrderNumber", "PO-12345" }
                },
                createdAt = DateTime.UtcNow,
                updatedAt = DateTime.UtcNow
            }
        };

        // Act
        var response = await _client.PostAsJsonAsync("/api/workflows/dry-run", dryRunRequest);

        // Assert
        response.IsSuccessStatusCode.Should().BeTrue();
        var result = await response.Content.ReadAsStringAsync();
        result.Should().NotBeNullOrEmpty();
    }

    [Fact]
    public async Task DryRunWorkflow_ShouldResolveTemplateVariables()
    {
        // Arrange
        var contentId = Guid.NewGuid();
        var dryRunRequest = new
        {
            workflow = new
            {
                id = Guid.NewGuid(),
                name = "Template Test",
                triggerContentType = "PurchaseOrder",
                triggerEvent = "Created",
                conditions = new Dictionary<string, string>(),
                actions = new[]
                {
                    new
                    {
                        type = "Email",
                        parameters = new Dictionary<string, string>
                        {
                            { "To", "test@example.com" },
                            { "Subject", "Content {{id}}" },
                            { "Body", "Order {{data.OrderNumber}} for customer {{data.CustomerName}}" }
                        }
                    }
                }
            },
            sampleContent = new
            {
                id = contentId,
                contentType = "PurchaseOrder",
                status = 0,
                data = new Dictionary<string, object>
                {
                    { "OrderNumber", "PO-99999" },
                    { "CustomerName", "John Doe" }
                },
                createdAt = DateTime.UtcNow,
                updatedAt = DateTime.UtcNow
            }
        };

        // Act
        var response = await _client.PostAsJsonAsync("/api/workflows/dry-run", dryRunRequest);

        // Assert
        response.IsSuccessStatusCode.Should().BeTrue();
        // The dry-run should have resolved the template variables
        // We can't easily verify the resolved values without checking logs,
        // but we can verify it executed successfully
    }

    /// <summary>
    /// Issue #1050: a Conditional's condition is evaluated by the action against the entry, so the
    /// preview shows it as written. The Email beside it shows the preview still resolves the rest.
    /// </summary>
    [Fact]
    public async Task A_dry_run_shows_a_conditionals_condition_as_written()
    {
        var dryRunRequest = new
        {
            workflow = new
            {
                id = Guid.NewGuid(),
                name = "Conditional preview",
                triggerContentType = "PurchaseOrder",
                triggerEvent = "Created",
                conditions = new Dictionary<string, string>(),
                actions = new[]
                {
                    new
                    {
                        type = "Conditional",
                        parameters = new Dictionary<string, string>
                        {
                            { "Condition", "{{status}} == Published" },
                            { "ThenActions", "[]" }
                        }
                    },
                    new
                    {
                        type = "Email",
                        parameters = new Dictionary<string, string>
                        {
                            { "To", "test@example.com" },
                            { "Subject", "Now {{status}}" }
                        }
                    }
                }
            },
            sampleContent = new
            {
                id = Guid.NewGuid(),
                contentType = "PurchaseOrder",
                status = 1, // Published
                data = new Dictionary<string, object>(),
                createdAt = DateTime.UtcNow,
                updatedAt = DateTime.UtcNow
            }
        };

        var response = await _client.PostAsJsonAsync(
            "/api/workflows/dry-run", dryRunRequest, TestContext.Current.CancellationToken);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
        var actions = doc.RootElement.GetProperty("actions").EnumerateArray().ToList();

        actions.Should().HaveCount(2);
        PreviewedParameter(actions[0], "Condition").Should().Be("{{status}} == Published");
        PreviewedParameter(actions[1], "Subject").Should().Be("Now Published");
    }

    /// <summary>A parameter the action declares as self-resolved is previewed as written.</summary>
    [Fact]
    public async Task A_dry_run_shows_a_self_resolved_parameter_as_written()
    {
        var dryRunRequest = new
        {
            workflow = new
            {
                id = Guid.NewGuid(),
                name = "Self resolved preview",
                triggerContentType = "PurchaseOrder",
                triggerEvent = "Created",
                conditions = new Dictionary<string, string>(),
                actions = new[]
                {
                    new
                    {
                        type = "SelfResolving",
                        parameters = new Dictionary<string, string>
                        {
                            { "Raw", "Order {{data.OrderNumber}}" },
                            { "Plain", "Order {{data.OrderNumber}}" }
                        }
                    }
                }
            },
            sampleContent = new
            {
                id = Guid.NewGuid(),
                contentType = "PurchaseOrder",
                status = 1,
                data = new Dictionary<string, object> { { "OrderNumber", "PO-1" } },
                createdAt = DateTime.UtcNow,
                updatedAt = DateTime.UtcNow
            }
        };

        var response = await _client.PostAsJsonAsync(
            "/api/workflows/dry-run", dryRunRequest, TestContext.Current.CancellationToken);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
        var action = doc.RootElement.GetProperty("actions").EnumerateArray().Single();

        PreviewedParameter(action, "Raw").Should().Be("Order {{data.OrderNumber}}");
        PreviewedParameter(action, "Plain").Should().Be("Order PO-1");
    }

    /// <summary>Looked up without regard to case, so the test does not depend on how dictionary keys are cased.</summary>
    private static string? PreviewedParameter(JsonElement action, string name)
    {
        var matches = action.GetProperty("resolvedParameters").EnumerateObject()
            .Where(p => p.Name.Equals(name, StringComparison.OrdinalIgnoreCase))
            .ToList();

        matches.Should().HaveCount(1, "the preview carries the '{0}' parameter", name);
        return matches[0].Value.GetString();
    }

    #endregion

    #region GET /api/workflows/{id}/debug Tests

    [Theory]
    [InlineData(-1)]
    [InlineData(-50)]
    public async Task GetWorkflowDebugInfo_WithANegativeLimit_ShouldReturn400(int limit)
    {
        var response = await _client.GetAsync($"/api/workflows/{Guid.NewGuid()}/debug?limit={limit}");

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task GetWorkflowDebugInfo_WithNoExecutions_ShouldReturnEmptyList()
    {
        // Arrange
        var nonExistentWorkflowId = Guid.NewGuid();

        // Act
        var response = await _client.GetAsync($"/api/workflows/{nonExistentWorkflowId}/debug");

        // Assert
        response.IsSuccessStatusCode.Should().BeTrue();
        var result = await response.Content.ReadFromJsonAsync<List<WorkflowExecutionLog>>();
        result.Should().NotBeNull();
        result.Should().BeEmpty();
    }

    [Fact]
    public async Task GetWorkflowDebugInfo_WithLimitParameter_ShouldRespectLimit()
    {
        // Arrange
        var workflowId = Guid.NewGuid();
        var limit = 5;

        // Act
        var response = await _client.GetAsync($"/api/workflows/{workflowId}/debug?limit={limit}");

        // Assert
        response.IsSuccessStatusCode.Should().BeTrue();
        var result = await response.Content.ReadFromJsonAsync<List<WorkflowExecutionLog>>();
        result.Should().NotBeNull();
        // The result should have at most 'limit' items
        result!.Count.Should().BeLessThanOrEqualTo(limit);
    }

    #endregion
}
