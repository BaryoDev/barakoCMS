using barakoCMS.Events;
using barakoCMS.Features.Workflows;
using barakoCMS.Features.Workflows.Actions;
using barakoCMS.Infrastructure.Capture;
using barakoCMS.Infrastructure.Multitenancy;
using barakoCMS.Infrastructure.Services;
using barakoCMS.Models;
using FluentAssertions;
using Marten;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace BarakoCMS.Tests.Features.Capture;

/// <summary>
/// <c>UpdateFieldAction</c> on a file field, handed the file store of a scratch scope: a scratch tenant holds no
/// files, so the id is not a public stored file and the step fails permanently, as it does against a real store
/// that does not hold the id. It does not fail as a read that could not be done.
/// </summary>
[Collection("Integration1")]
public class ScratchUpdateFieldFileTests
{
    private readonly IntegrationTestFixture _fixture;

    public ScratchUpdateFieldFileTests(IntegrationTestFixture fixture) => _fixture = fixture;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_file_field_set_to_an_id_fails_permanently_in_a_scratch_scope_as_it_does_against_a_store_that_does_not_hold_it()
    {
        var store = _fixture.Services.GetRequiredService<IDocumentStore>();
        var tenant = "update-field-file-" + Guid.NewGuid().ToString("n")[..8];
        var type = "gallery" + Guid.NewGuid().ToString("n")[..8];
        var contentId = Guid.NewGuid();

        await using (var seed = store.LightweightSession(tenant))
        {
            seed.Store(new ContentTypeDefinition
            {
                Id = Guid.NewGuid(),
                Name = type,
                DisplayName = type,
                Fields = [new FieldDefinition { Name = "Cover", DisplayName = "Cover", Type = "file" }],
            });

            var seedWriter = new ContentWriter(seed, new ContentSourcingPolicyService(seed), new Microsoft.Extensions.Configuration.ConfigurationBuilder().Build());
            await seedWriter.CreateAsync(
                new ContentCreated(
                    contentId, type, new Dictionary<string, object> { ["Title"] = "Acme" }, ContentStatus.Draft,
                    Guid.NewGuid(), null, SensitivityLevel.Public, DateTime.UtcNow),
                Ct);
            await seed.SaveChangesAsync(Ct);
        }

        var files = new ScratchFileStore(new OutboundCapture(new TenantContext { Slug = ScratchTenants.NewSlug() }));
        WorkflowActionResult result;
        await using (var session = store.LightweightSession(tenant))
        {
            var writer = new ContentWriter(session, new ContentSourcingPolicyService(session), new Microsoft.Extensions.Configuration.ConfigurationBuilder().Build());
            var action = new UpdateFieldAction(
                session, writer, new ContentLifecycleRunner([], session), NullLogger<UpdateFieldAction>.Instance, files);

            result = await action.RunAsync(
                new Dictionary<string, string> { ["Field"] = "data.Cover", ["Value"] = Guid.NewGuid().ToString() },
                new Content { Id = contentId, LastModifiedBy = Guid.NewGuid() },
                Ct);
        }

        result.Succeeded.Should().BeFalse();
        result.Retryable.Should().BeFalse("a scratch tenant holds no file, so a retry gives the same answer");
        result.Error.Should().Contain("takes the id of a public stored file");
    }
}
