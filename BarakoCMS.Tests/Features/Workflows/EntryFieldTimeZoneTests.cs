using barakoCMS.Features.Workflows;
using barakoCMS.Models;
using FluentAssertions;

namespace BarakoCMS.Tests.Features.Workflows;

[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class EntryFieldTimeZoneCollection
{
    public const string Name = "EntryFieldTimeZone";
}

/// <summary>
/// A date or datetime with no offset is read as UTC, whatever zone the machine is in. The test sets the
/// zone itself, to one that is not UTC, because on a machine in UTC the rule and its absence read the
/// same, which is what CI is. Alone in its collection, since the zone is the process's.
/// </summary>
[Collection(EntryFieldTimeZoneCollection.Name)]
public class EntryFieldTimeZoneTests
{
    [Fact]
    public void A_datetime_with_no_offset_is_UTC_in_a_zone_that_is_not()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "The zone is set through TZ, which Windows does not read.");

        var before = Environment.GetEnvironmentVariable("TZ");
        try
        {
            Environment.SetEnvironmentVariable("TZ", "Asia/Manila");
            TimeZoneInfo.ClearCachedData();
            TimeZoneInfo.Local.BaseUtcOffset.Should().Be(TimeSpan.FromHours(8), "the test has to run in a zone with an offset");

            var field = new FieldDefinition { Name = "F", DisplayName = "F", Type = "datetime" };
            EntryFieldValues.Holds(field, "2026-12-11T10:00:00", "2026-12-11T10:00:00Z").Should().BeTrue();
            EntryFieldValues.Holds(field, "2026-12-11T10:00:00", "2026-12-11T10:00:00+08:00").Should().BeFalse();

            var date = new FieldDefinition { Name = "F", DisplayName = "F", Type = "date" };
            EntryFieldValues.Holds(date, "2026-12-11", "2026-12-11").Should().BeTrue();
        }
        finally
        {
            Environment.SetEnvironmentVariable("TZ", before);
            TimeZoneInfo.ClearCachedData();
        }
    }
}
