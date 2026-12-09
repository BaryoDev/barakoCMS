using barakoCMS.Core.Interfaces;
using barakoCMS.Infrastructure.Services;
using barakoCMS.Models;
using FluentAssertions;
using Marten;
using Microsoft.Extensions.DependencyInjection;

namespace BarakoCMS.Tests.Features.Workflows;

/// <summary>
/// A content type with a field change running on it, and a workflow step run through the runner
/// that tries to write an entry of it.
/// </summary>
internal sealed class BusyTypeRun(IntegrationTestFixture fixture)
{
    private readonly UniquenessRefusalRun _run = new(fixture);

    public string Type => _run.Type;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>The type stored for the tenant, or with <paramref name="accountOwned"/> for its account, with a change running on it.</summary>
    public async Task StoreBusyTypeAsync(bool accountOwned = false)
    {
        using var scope = fixture.Services.CreateScope();
        var session = scope.ServiceProvider.GetRequiredService<IDocumentSession>();
        if (accountOwned)
        {
            session.Store(new AccountContentType
            {
                Id = Guid.NewGuid(),
                AccountId = await AccountContentTypes.AccountOfAsync(session, AccountContentTypes.TenantSlugOf(session), Ct),
                Name = Type,
                Definition = new ContentTypeDefinition
                {
                    Id = Guid.NewGuid(), Name = Type, DisplayName = Type,
                    Fields = [new FieldDefinition { Name = "Title", DisplayName = "Title", Type = "string" }],
                },
            });
        }
        else
        {
            await _run.StoreTypeAsync();
        }

        session.Store(new FieldChange
        {
            Id = Guid.NewGuid(), ContentType = Type, Field = "Title", Kind = FieldChangeKind.Rename,
            NewName = "Heading", State = FieldChangeState.Running, Total = 5,
            StartedAt = DateTimeOffset.UtcNow, UpdatedAt = DateTimeOffset.UtcNow,
        });
        await session.SaveChangesAsync(Ct);
    }

    public Task<Guid> StoreSubjectAsync() => _run.StoreSubjectAsync();

    public Task<WorkflowActionAttempt> RunStepAsync(string actionType, Dictionary<string, string> parameters, Guid subject) =>
        _run.RunStepAsync(actionType, parameters, subject);

    public async Task<int> EntryCountAsync()
    {
        using var scope = fixture.Services.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<IDocumentSession>()
            .Query<Content>().CountAsync(c => c.ContentType == Type, Ct);
    }

    /// <summary>The step failed once and waits for its next try, and the run keeps words that say the type is busy.</summary>
    public void ShouldWaitToRetry(WorkflowActionAttempt attempt)
    {
        attempt.Status.Should().Be(AttemptStatus.Pending, attempt.Error);
        attempt.Attempts.Should().Be(1);
        attempt.NextAttemptAt.Should().NotBeNull("a later try passes once the field change completes");
        attempt.Error.Should().Contain($"The {Type} type is busy");
        attempt.History.Should().ContainSingle().Which.Retryable.Should().BeTrue();
    }
}
