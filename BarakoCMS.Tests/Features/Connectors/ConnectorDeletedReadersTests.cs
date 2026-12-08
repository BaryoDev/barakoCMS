using FluentAssertions;
using Xunit;
using static BarakoCMS.Tests.Features.Connectors.GrantKit;

namespace BarakoCMS.Tests.Features.Connectors;

/// <summary>
/// Where a workflow step or a collection sync reaches a connector, a deleted one is missing: nothing
/// is composed for it and nothing is sent or fetched through it.
/// </summary>
[Collection("Integration1")]
public class ConnectorDeletedReadersTests(IntegrationTestFixture fixture)
{
    [Fact]
    public async Task A_request_step_naming_a_deleted_connector_fails_naming_it_missing_and_sends_nothing()
    {
        var subject = await GrantKit.SeedAsync(fixture, []);
        var definition = Definition(subject, "{}");
        var sender = new GrantCountingSender();

        var live = await RunStepAsync(fixture, subject, definition, sender);
        live.Succeeded.Should().BeTrue("the control: the same step sends through the live connector");
        sender.Sent.Should().Be(1);

        await RequestKit.MarkDeletedAsync(fixture, subject);
        var result = await RunStepAsync(fixture, subject, definition, sender);

        result.Succeeded.Should().BeFalse();
        result.Error.Should().Contain(subject.ConnectorSlug).And.Contain("does not exist");
        sender.Sent.Should().Be(1, "nothing was sent through the deleted connector");
    }

    [Fact]
    public async Task A_collection_sync_through_a_deleted_connector_fails_naming_it_missing_and_fetches_nothing()
    {
        var subject = await GrantKit.SeedAsync(fixture, []);
        var definition = Definition(subject, null);
        var fetcher = new GrantCountingFetcher();

        await SyncAsync(fixture, subject, definition, fetcher);
        fetcher.Fetched.Should().Be(1, "the control: the live connector is fetched through");

        await RequestKit.MarkDeletedAsync(fixture, subject);
        var outcome = await SyncAsync(fixture, subject, definition, fetcher);

        outcome.Succeeded.Should().BeFalse();
        outcome.Error.Should().Contain(subject.ConnectorSlug).And.Contain("does not exist");
        fetcher.Fetched.Should().Be(1, "nothing was fetched through the deleted connector");
    }
}
