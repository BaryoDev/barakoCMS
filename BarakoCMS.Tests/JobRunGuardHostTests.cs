using FluentAssertions;
using Marten;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace BarakoCMS.Tests;

/// <summary>
/// The job check reaches every host the fixture builds. The rules are in <see cref="JobRunGuardTests"/>;
/// this is only that the listener is on the store of the fixture's host and of a host derived from it.
/// </summary>
[Collection("Integration1")]
public class JobRunGuardHostTests(IntegrationTestFixture fixture)
{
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
}
