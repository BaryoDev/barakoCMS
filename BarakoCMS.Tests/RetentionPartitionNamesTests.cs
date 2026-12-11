using barakoCMS.Features.WebhookDeliveries;
using barakoCMS.Infrastructure.Retention;
using barakoCMS.Models;
using FluentAssertions;
using Xunit;

namespace BarakoCMS.Tests;

/// <summary>
/// The parts of the partition drop that need no database: which names a statement can hold, which
/// days may be dropped, and which declaration the delivery retention service builds for each setting.
/// </summary>
public class RetentionPartitionNamesTests
{
    private static readonly PartitionedTable Table = new("public", "mt_doc_webhook_deliveries", "created_at");

    [Fact]
    public void A_partition_name_is_the_table_a_marker_and_one_valid_date_and_nothing_else()
    {
        Table.DayOf("mt_doc_webhook_deliveries_p20261210").Should().Be(new DateOnly(2026, 12, 10));
        Table.DayOf("mt_doc_webhook_deliveries_default").Should().BeNull("the DEFAULT partition is not a day");
        Table.DayOf("mt_doc_webhook_deliveries_p2026121").Should().BeNull();
        Table.DayOf("mt_doc_webhook_deliveries_p20261310").Should().BeNull("there is no thirteenth month");
        Table.DayOf("mt_doc_webhook_deliveries_p20261210x").Should().BeNull();
        Table.DayOf("other_table_p20261210").Should().BeNull();
    }

    [Fact]
    public void Identifiers_are_built_from_constants_and_a_date_and_quoted()
    {
        Table.Qualified.Should().Be("\"public\".\"mt_doc_webhook_deliveries\"");
        Table.QualifiedWindow(new DateOnly(2026, 12, 10)).Should().Be("\"public\".\"mt_doc_webhook_deliveries_p20261210\"");
        Table.QualifiedDefault.Should().Be("\"public\".\"mt_doc_webhook_deliveries_default\"");

        var injected = () => new PartitionedTable("public", "x\"; drop table y; --", "created_at").Qualified;
        var upper = () => new PartitionedTable("Public", "mt_doc_webhook_deliveries", "created_at").Qualified;

        injected.Should().Throw<ArgumentException>();
        upper.Should().Throw<ArgumentException>();
    }

    [Fact]
    public void A_day_is_droppable_only_when_it_has_ended_before_the_cutoff_and_is_not_one_of_the_newest()
    {
        var today = new DateOnly(2026, 12, 10);
        var seven = new PartitionDropRequest(new DateTimeOffset(2026, 12, 3, 12, 0, 0, TimeSpan.Zero), today, _ => null);
        var everything = new PartitionDropRequest(new DateTimeOffset(2026, 12, 11, 0, 0, 0, TimeSpan.Zero), today, _ => null);

        PartitionDropper.IsDroppable(new DateOnly(2026, 12, 2), seven).Should().BeTrue("it ended before the cutoff");
        PartitionDropper.IsDroppable(new DateOnly(2026, 12, 3), seven).Should().BeFalse("it ends after the cutoff, so rows in it are kept one window longer");
        PartitionDropper.IsDroppable(new DateOnly(2026, 12, 9), everything).Should().BeFalse("yesterday is never dropped");
        PartitionDropper.IsDroppable(new DateOnly(2026, 12, 10), everything).Should().BeFalse("today is never dropped");
        PartitionDropper.IsDroppable(new DateOnly(2026, 12, 8), everything).Should().BeTrue();
    }

    [Fact]
    public void The_service_builds_a_dropping_declaration_only_when_partitioning_is_on()
    {
        var off = WebhookDeliveryRetentionService.Declarations(30);
        var offExplicit = WebhookDeliveryRetentionService.Declarations(30, partitioned: false);
        var on = WebhookDeliveryRetentionService.Declarations(30, partitioned: true);

        off.Should().ContainSingle().Which.Should().BeOfType<RetentionDeclaration<WebhookDelivery>>();
        offExplicit.Should().ContainSingle().Which.Should().BeOfType<RetentionDeclaration<WebhookDelivery>>();
        on.Should().ContainSingle().Which.Should().BeAssignableTo<IPartitionDropping>();
    }

    [Fact]
    public void A_child_is_one_day_only_when_both_bounds_are_that_utc_day_as_instants()
    {
        var day = new DateOnly(2026, 12, 2);
        var start = new DateTimeOffset(2026, 12, 2, 0, 0, 0, TimeSpan.Zero);

        PartitionDropper.IsExactlyOneDay(day, start, start.AddDays(1)).Should().BeTrue();
        PartitionDropper.IsExactlyOneDay(day, start.ToOffset(TimeSpan.FromHours(8)), start.AddDays(1).ToOffset(TimeSpan.FromHours(8)))
            .Should().BeTrue("the same instants written in another zone are the same day");
        PartitionDropper.IsExactlyOneDay(day, start, start.AddDays(7)).Should().BeFalse("a week is not a day");
        PartitionDropper.IsExactlyOneDay(day, start.AddDays(-1), start).Should().BeFalse("the day before is another day");
        PartitionDropper.IsExactlyOneDay(day, null, null).Should().BeFalse("a bound that is not a timestamp pair is not a day");
        PartitionDropper.IsExactlyOneDay(DateOnly.MaxValue, start, start).Should().BeFalse();
    }

    [Fact]
    public void A_pass_with_nothing_left_behind_is_complete()
    {
        new PartitionDropResult(true, ["a"]).IsComplete.Should().BeTrue();
    }

    [Theory]
    [InlineData("not partitioned")]
    [InlineData("lock timed out")]
    [InlineData("remaining")]
    [InlineData("retained")]
    [InlineData("interrupted")]
    [InlineData("lease lost")]
    [InlineData("unknown child")]
    [InlineData("failure")]
    public void A_pass_that_left_something_behind_is_not_complete(string what)
    {
        var result = what switch
        {
            "not partitioned" => new PartitionDropResult(false, []),
            "lock timed out" => new PartitionDropResult(true, [], LockTimedOut: true),
            "remaining" => new PartitionDropResult(true, [], Remaining: 1),
            "retained" => new PartitionDropResult(true, [], Retained: 1),
            "interrupted" => new PartitionDropResult(true, [], Interrupted: 1),
            "lease lost" => new PartitionDropResult(true, [], LeaseLost: true),
            "unknown child" => new PartitionDropResult(true, [], Unknown: 1),
            _ => new PartitionDropResult(true, [], Failure: new InvalidOperationException()),
        };

        result.IsComplete.Should().BeFalse("the row delete has to run for what the drop did not reach");
    }
}
