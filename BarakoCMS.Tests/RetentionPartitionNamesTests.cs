using barakoCMS.Features.WebhookDeliveries;
using barakoCMS.Infrastructure.Partitioning;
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
    public void A_pass_that_dropped_every_window_due_and_read_every_child_is_complete()
    {
        new PartitionDropResult(true, ["a", "b"], Due: 2).IsComplete.Should().BeTrue();
        new PartitionDropResult(true, [], Due: 0).IsComplete.Should().BeTrue("nothing was due");
    }

    [Theory]
    [InlineData("a window short, nothing else says why")]
    [InlineData("lock timed out")]
    [InlineData("remaining")]
    [InlineData("lease lost")]
    [InlineData("refused")]
    [InlineData("failure")]
    public void A_pass_that_dropped_fewer_windows_than_were_due_is_not_complete_whatever_stopped_it(string what)
    {
        var result = what switch
        {
            "a window short, nothing else says why" => new PartitionDropResult(true, ["a"], Due: 2),
            "lock timed out" => new PartitionDropResult(true, ["a"], Due: 2, LockTimedOut: true),
            "remaining" => new PartitionDropResult(true, ["a"], Due: 2, Remaining: 1),
            "lease lost" => new PartitionDropResult(true, ["a"], Due: 2, LeaseLost: true),
            "refused" => new PartitionDropResult(true, ["a"], Due: 2, Refused: true),
            _ => new PartitionDropResult(true, ["a"], Due: 2, Failure: new InvalidOperationException()),
        };

        result.IsComplete.Should().BeFalse("the row delete has to run for what the drop did not reach");
    }

    [Fact]
    public void A_pass_that_left_a_child_unread_or_did_not_engage_is_not_complete()
    {
        new PartitionDropResult(true, ["a"], Due: 1, UnknownNames: ["public.other"]).IsComplete.Should().BeFalse();
        PartitionDropResult.NotEngaged.IsComplete.Should().BeFalse();
    }

    [Fact]
    public void A_detach_another_session_left_pending_is_unknown_and_named_and_not_a_window()
    {
        var day = new DateOnly(2026, 12, 1);
        var name = WebhookDeliveryPartitioning.WindowName("mt_doc_webhook_deliveries", day);
        var children = new[]
        {
            new PartitionChild("public", name, Pending: true, IsDefault: false, PartitionDropper.StartOf(day), PartitionDropper.EndOf(day)),
            new PartitionChild("public", "mt_doc_webhook_deliveries_default", Pending: false, IsDefault: true, null, null),
        };

        var (windows, unknown) = PartitionDropper.Classify(Table, children);

        windows.Should().BeEmpty("a pending detach is not ours to finish");
        unknown.Should().Equal($"public.{name}");
    }

    [Theory]
    [InlineData("55P03", "TimedOut")]
    [InlineData("57014", "TimedOut")]
    [InlineData("55000", "Refused")]
    [InlineData("42P01", "Gone")]
    public void The_errors_a_drop_expects_map_to_an_outcome_that_stops_or_skips_the_window(string sqlState, string expected)
    {
        PartitionDropper.OutcomeFor(sqlState)?.ToString().Should().Be(expected);
    }

    [Fact]
    public void Any_other_error_is_not_mapped_so_it_fails_the_pass()
    {
        PartitionDropper.OutcomeFor("2BP01").Should().BeNull();
    }
}
