using barakoCMS.Infrastructure.Jobs;
using barakoCMS.Models;
using FluentAssertions;
using Marten;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace BarakoCMS.Tests;

/// <summary>
/// The job check reaches every host the fixture builds, and works on a real session and a real
/// queue command. The rules are in <see cref="JobRunGuardTests"/>; this is the part that needs a host.
/// </summary>
[Collection("Integration2")]
public class JobRunGuardHostTests(IntegrationTestFixture fixture)
{
    private static readonly string FieldChange = typeof(FieldChangeCommand).FullName!;

    [Fact]
    public void The_fixtures_host_has_the_job_listener_once()
    {
        var listeners = fixture.Services.GetRequiredService<StoreOptions>().Listeners;

        listeners.OfType<JobRunGuardListener>().Should().ContainSingle();
    }

    [Fact]
    public void A_host_derived_from_the_fixture_has_the_job_listener_once()
    {
        var derived = fixture.WithSetting("Tests:JobRunGuard", "derived");

        var listeners = derived.Services.GetRequiredService<StoreOptions>().Listeners;

        listeners.OfType<JobRunGuardListener>().Should().ContainSingle();
    }

    [Fact]
    public void A_field_change_is_a_command_a_started_host_has_a_queue_for()
    {
        FastEndpointsResolver.IsJobCommand(FieldChange).Should().BeTrue(
            "the job check only counts commands that have a queue, and the queues exist once a host has started");
    }

    [Fact]
    public async Task A_real_session_holding_a_real_job_reaches_the_ledger_without_being_saved()
    {
        var ledger = new JobRunLedger(
            new Dictionary<string, string> { ["Tests.OutsideTests"] = "OutsideTests.cs" }, new HashSet<string>());
        ledger.Begin("Tests.OutsideTests");
        var listener = new JobRunGuardListener(ledger, testThreadClass: () => "Tests.OutsideTests");
        await using var session = fixture.Services.GetRequiredService<IDocumentStore>().LightweightSession();
        session.Store(new JobRecord
        {
            TrackingID = Guid.NewGuid(),
            CommandType = FieldChange,
            QueueID = "field-change",
            State = JobState.Pending,
        });

        await listener.BeforeSaveChangesAsync(session, TestContext.Current.CancellationToken);

        ledger.End("Tests.OutsideTests").Should().Contain(FieldChange, "a stored JobRecord is found among the session's pending operations");
    }
}
