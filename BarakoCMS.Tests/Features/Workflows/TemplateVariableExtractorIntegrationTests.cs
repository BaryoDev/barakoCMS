using barakoCMS.Infrastructure.Services;
using barakoCMS.Models;
using Marten;
using Xunit;

namespace BarakoCMS.Tests.Features.Workflows;

[Collection("Integration2")]
public class TemplateVariableExtractorIntegrationTests
{
    private readonly IntegrationTestFixture _fixture;
    private readonly IDocumentStore _store;

    public TemplateVariableExtractorIntegrationTests(IntegrationTestFixture fixture)
    {
        _fixture = fixture;
        _store = DocumentStore.For(_fixture.ConnectionString);
    }

    [Fact]
    public async Task GetVariablesAsync_ShouldReturnSystemVariables()
    {
        // Arrange
        using var session = _store.LightweightSession();
        var extractor = new TemplateVariableExtractor(session, null, null, null);

        // Act
        var result = await extractor.GetVariablesAsync("TestType");

        // Assert
        Assert.NotNull(result.SystemVariables);
        Assert.Equal(20, result.SystemVariables.Count);
        Assert.Contains(result.SystemVariables, v => v.Name == "{{id}}");
        Assert.Contains(result.SystemVariables, v => v.Name == "{{contentType}}");
        Assert.Contains(result.SystemVariables, v => v.Name == "{{status}}");
        Assert.Contains(result.SystemVariables, v => v.Name == "{{createdAt}}");
        Assert.Contains(result.SystemVariables, v => v.Name == "{{updatedAt}}");
        Assert.Contains(result.SystemVariables, v => v.Name == "{{createdBy.name}}");
        Assert.Contains(result.SystemVariables, v => v.Name == "{{createdBy.email}}");
        Assert.Contains(result.SystemVariables, v => v.Name == "{{transition.name}}");
        Assert.Contains(result.SystemVariables, v => v.Name == "{{transition.at}}");
        Assert.Contains(result.SystemVariables, v => v.Name == "{{transition.by.name}}");
        Assert.Contains(result.SystemVariables, v => v.Name == "{{transition.by.email}}");
        Assert.Contains(result.SystemVariables, v => v.Name == "{{links.console}}");
        Assert.Contains(result.SystemVariables, v => v.Name == "{{links.edit}}");
        Assert.Contains(result.SystemVariables, v => v.Name == "{{links.entry}}");
        Assert.Contains(result.SystemVariables, v => v.Name == "{{links.site}}");
        Assert.Contains(result.SystemVariables, v => v.Name == "{{links.public}}");
        Assert.Contains(result.SystemVariables, v => v.Name == "{{schedule.at}}");
        Assert.Contains(result.SystemVariables, v => v.Name == "{{schedule.previousAt}}");
    }

    /// <summary>
    /// Red without the change: the list had no formats. Every example in it is one the engine
    /// fills, checked against the engine and not against a second list written here.
    /// </summary>
    [Fact]
    public async Task The_variables_list_the_formats_and_each_listed_example_resolves()
    {
        using var session = _store.LightweightSession();
        var extractor = new TemplateVariableExtractor(session, null, null, null);

        var result = await extractor.GetVariablesAsync("TestType");

        Assert.Equal(14, result.Formats.Count);
        Assert.Contains(result.Formats, v => v.Name == "{{createdAt | date \"MMM d, h:mm tt\"}}");
        Assert.Contains(result.Formats, v => v.Name == "{{data.Field | money}}");
        Assert.Contains(result.Formats, v => v.Name == "{{duration createdAt updatedAt}}");
        Assert.Contains(result.Formats, v => v.Name == "{{links.transition \"Approve\"}}");
        Assert.Contains(result.Formats, v => v.Name == "{{#each data.References}}{{data.Field}} {{/each}}");
        Assert.Contains(result.SystemVariables, v => v.Name == "{{links.console}}");

        var entry = new Content
        {
            Id = Guid.NewGuid(),
            ContentType = "TestType",
            CreatedAt = new DateTime(2026, 9, 14, 0, 30, 0, DateTimeKind.Utc),
            UpdatedAt = new DateTime(2026, 9, 14, 9, 0, 0, DateTimeKind.Utc),
            Data = new Dictionary<string, object> { ["Field"] = "12.5", ["Qty"] = 2m, ["Price"] = 625m },
        };
        var context = new TemplateContext(
            TimeZoneInfo.Utc,
            null,
            new TemplatePerson("maria", "maria@example.com"),
            new TemplateTransition("Approve", entry.UpdatedAt, new TemplatePerson("ramon", "ramon@example.com")),
            new TemplateLinks("https://api.example.com", "https://console.example.com", "https://example.com"),
            new Dictionary<string, TemplateFollowed>
            {
                ["Reference"] = new(false, 1, [entry]),
                ["References"] = new(true, 1, [entry]),
            },
            Datasets: new Dictionary<string, TemplateDataset>
            {
                ["lines"] = new("invoice-lines", [new() { ["Qty"] = 2m, ["Product.Name"] = "Widget", ["Total"] = 1250m }]),
            });

        // These resolve only in the request a callback step sends. WorkflowCallbackTests checks them there.
        foreach (var name in TemplateVariableExtractor.CallbackVariables)
        {
            Assert.Contains(result.SystemVariables, v => v.Name == name);
        }

        foreach (var listed in result.SystemVariables.Concat(result.Formats)
                     .Where(v => !TemplateVariableExtractor.CallbackVariables.Contains(v.Name)))
        {
            var subject = listed.Name.StartsWith("{{schedule.", StringComparison.Ordinal)
                ? new barakoCMS.Features.Workflows.ScheduledContent(
                    "TestType", entry.UpdatedAt, entry.CreatedAt)
                : entry;
            var resolved = TemplateVariableExtractor.Resolve(listed.Name, subject, TemplateValueEncoding.None, context);

            Assert.DoesNotContain("{{", resolved);
            Assert.Empty(TemplateExpression.Problems(listed.Name, onTransition: true));
        }
    }

    [Fact]
    public async Task GetVariablesAsync_WithSampleContent_ShouldExtractDataFields()
    {
        // Arrange
        using var session = _store.LightweightSession();
        var extractor = new TemplateVariableExtractor(session, null, null, null);

        var sampleContent = new Content
        {
            Id = Guid.NewGuid(),
            ContentType = "PurchaseOrder",
            Status = ContentStatus.Draft,
            Data = new Dictionary<string, object>
            {
                { "OrderNumber", "PO-12345" },
                { "TotalAmount", 1000.50 },
                { "IsApproved", true }
            },
            CreatedAt = DateTime.UtcNow,
            UpdatedAt = DateTime.UtcNow
        };

        session.Store(sampleContent);
        await session.SaveChangesAsync();

        // Act
        var result = await extractor.GetVariablesAsync("PurchaseOrder");

        // Assert
        Assert.NotEmpty(result.DataFields);
        Assert.Contains(result.DataFields, v => v.Name == "{{data.OrderNumber}}" && v.Type == "string");
        Assert.Contains(result.DataFields, v => v.Name == "{{data.TotalAmount}}" && v.Type == "number");
        Assert.Contains(result.DataFields, v => v.Name == "{{data.IsApproved}}" && v.Type == "boolean");

        // Cleanup
        session.Delete(sampleContent);
        await session.SaveChangesAsync();
    }

    [Fact]
    public async Task GetVariablesAsync_WithNoContent_ShouldReturnEmptyDataFields()
    {
        // Arrange
        using var session = _store.LightweightSession();
        var extractor = new TemplateVariableExtractor(session, null, null, null);

        // Act
        var result = await extractor.GetVariablesAsync("NonExistentType");

        // Assert
        Assert.NotNull(result.SystemVariables);
        Assert.Empty(result.DataFields);
    }
}
