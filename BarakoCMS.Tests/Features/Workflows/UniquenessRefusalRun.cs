using barakoCMS.Core.Interfaces;
using barakoCMS.Events;
using barakoCMS.Models;
using FluentAssertions;
using Marten;
using Microsoft.Extensions.DependencyInjection;

namespace BarakoCMS.Tests.Features.Workflows;

/// <summary>
/// A content type with a uniqueness rule on one field, an entry already holding a value, and a
/// workflow step run through the runner that tries to write that value again.
/// </summary>
internal sealed class UniquenessRefusalRun(IntegrationTestFixture fixture)
{
    public const string Rule = "OneHolderPerBadge";

    public string Type { get; } = "badge" + Guid.NewGuid().ToString("n")[..10];

    private WorkflowStopHarness Harness { get; } = new(fixture);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async Task StoreTypeAsync()
    {
        using var scope = fixture.Services.CreateScope();
        var session = scope.ServiceProvider.GetRequiredService<IDocumentSession>();
        session.Store(new ContentTypeDefinition
        {
            Id = Guid.NewGuid(),
            Name = Type,
            DisplayName = Type,
            Fields =
            [
                new FieldDefinition { Name = "Title", DisplayName = "Title", Type = "string" },
                new FieldDefinition { Name = "Badge", DisplayName = "Badge", Type = "string" },
            ],
            Uniqueness = [new UniquenessRule { Name = Rule, Fields = ["Badge"] }],
        });
        await session.SaveChangesAsync(Ct);
    }

    /// <summary>An entry of the type holding the badge, made through the writer so it has a stream.</summary>
    public async Task<Guid> StoreEntryAsync(string badge)
    {
        using var scope = fixture.Services.CreateScope();
        var created = await scope.ServiceProvider.GetRequiredService<IContentWriter>().CreateAsync(
            new ContentCreated(
                Guid.NewGuid(), Type, new Dictionary<string, object> { ["Badge"] = badge },
                ContentStatus.Draft, Guid.NewGuid(), null, SensitivityLevel.Public, DateTime.UtcNow),
            Ct);
        await scope.ServiceProvider.GetRequiredService<IDocumentSession>().SaveChangesAsync(Ct);
        return created.Id;
    }

    /// <summary>An entry for a step to run on, of a type no rule covers.</summary>
    public Task<Guid> StoreSubjectAsync() => Harness.StoreContentAsync();

    /// <summary>Runs one step on the subject through the runner and returns what the run recorded of it.</summary>
    public async Task<WorkflowActionAttempt> RunStepAsync(string actionType, Dictionary<string, string> parameters, Guid subject)
    {
        var workflowId = await Harness.StoreWorkflowAsync();
        var attempt = WorkflowStopHarness.Waiting(actionType, due: true);
        attempt.Parameters = parameters;
        WorkflowRun run = null!;

        await Harness.WithHostedRunnerPausedAsync(async () =>
        {
            var seeded = await Harness.SeedRunAsync(workflowId, subject, [attempt]);
            await RunnerDrain.DrainAsync(fixture.Services, Ct);
            run = await Harness.LoadRunAsync(seeded.Id);
        });

        return run.Actions.Should().ContainSingle().Subject;
    }

    /// <summary>The step failed once, for good, and the run keeps the rule's words and nothing about the holder.</summary>
    public void ShouldBeRefusedOnce(WorkflowActionAttempt attempt)
    {
        attempt.Status.Should().Be(AttemptStatus.Failed, attempt.Error);
        attempt.Attempts.Should().Be(1, "a uniqueness rule refuses the same values the same way, so the step is not retried");
        attempt.Retryable.Should().BeFalse();
        attempt.Error.Should().Contain($"The {Type} entry was refused")
            .And.Contain(Rule).And.Contain($"'{Type}'").And.Contain("another entry already holds this one");
    }
}
