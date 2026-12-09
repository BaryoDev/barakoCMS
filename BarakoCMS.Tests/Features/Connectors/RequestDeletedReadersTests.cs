using FluentAssertions;
using Xunit;
using static BarakoCMS.Tests.Features.Connectors.GrantKit;

namespace BarakoCMS.Tests.Features.Connectors;

/// <summary>
/// Where a workflow step or a collection sync reaches a request definition, a deleted one is
/// missing: nothing is composed for it and nothing is sent or fetched.
/// </summary>
[Collection("Integration2")]
public class RequestDeletedReadersTests(IntegrationTestFixture fixture)
{
    [Fact]
    public async Task A_request_step_naming_a_deleted_request_fails_naming_it_missing_and_sends_nothing()
    {
        var subject = await GrantKit.SeedAsync(fixture, []);
        var definition = Definition(subject, "{}");
        var sender = new GrantCountingSender();

        var live = await RunStepAsync(fixture, subject, definition, sender);
        live.Succeeded.Should().BeTrue("the control: the same step sends while the request is live");
        sender.Sent.Should().Be(1);

        // The step helper stores the definition it is handed, so the mark goes on that object.
        definition.DeletedAt = DateTime.UtcNow;
        var result = await RunStepAsync(fixture, subject, definition, sender);

        result.Succeeded.Should().BeFalse();
        result.Error.Should().Contain(definition.Slug).And.Contain("No request definition");
        sender.Sent.Should().Be(1, "nothing was sent for the deleted request");
    }

    [Fact]
    public async Task A_collection_sync_through_a_deleted_request_fails_naming_it_missing_and_fetches_nothing()
    {
        var subject = await GrantKit.SeedAsync(fixture, []);
        var definition = Definition(subject, null);
        var fetcher = new GrantCountingFetcher();

        await SyncAsync(fixture, subject, definition, fetcher);
        fetcher.Fetched.Should().Be(1, "the control: the live request is fetched through");

        // The step helper stores the definition it is handed, so the mark goes on that object.
        definition.DeletedAt = DateTime.UtcNow;
        var outcome = await SyncAsync(fixture, subject, definition, fetcher);

        outcome.Succeeded.Should().BeFalse();
        outcome.Error.Should().Contain(definition.Slug).And.Contain("No request definition");
        fetcher.Fetched.Should().Be(1, "nothing was fetched for the deleted request");
    }
}
