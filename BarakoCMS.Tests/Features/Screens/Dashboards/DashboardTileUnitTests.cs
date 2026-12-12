using System.Text.RegularExpressions;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Primitives;
using Npgsql;
using barakoCMS.Features.Queries.Run;
using barakoCMS.Features.Screens;
using barakoCMS.Features.Screens.Tile;

namespace BarakoCMS.Tests.Features.Screens.Dashboards;

/// <summary>The parts of a tile fetch that need no host: the days read from the query string, the row cut and what counts as a capacity refusal (#1202).</summary>
public class DashboardTileUnitTests
{
    private static ScreenDefinition Dashboard(params ScreenParameter[] parameters) => new() { Parameters = [.. parameters] };

    private static ScreenParameter Day(string name, string? @default = null, bool required = false) =>
        new() { Name = name, Type = ScreenParameterTypes.Date, Default = @default, Required = required };

    private static ScreenTile Tile(string? from = "start", string? to = "end") => new() { Name = "paid", Kind = ScreenTileKinds.Number, From = from, To = to };

    private static QueryCollection Sent(params (string Name, string Value)[] values) =>
        new(values.GroupBy(v => v.Name, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => new StringValues([.. g.Select(v => v.Value)]), StringComparer.OrdinalIgnoreCase));

    [Fact]
    public void A_day_is_read_as_the_run_route_reads_one_and_each_end_is_independent()
    {
        var screen = Dashboard(Day("start"), Day("end"));

        var both = TileDates.Read(screen, Tile(), Sent(("start", "2026-03-01"), ("end", " 2026-03-31 ")));
        var startOnly = TileDates.Read(screen, Tile(), Sent(("START", "2026-03-01")));
        var none = TileDates.Read(screen, Tile(), Sent());
        var unbound = TileDates.Read(screen, Tile(null, null), Sent(("start", "garbage"), ("end", "x")));
        var onlyEnd = TileDates.Read(screen, Tile(null), Sent(("start", "garbage"), ("end", "2026-03-31")));

        both.Should().Be(new TileDates("2026-03-01", "2026-03-31", null));
        startOnly.Should().Be(new TileDates("2026-03-01", null, null), "a name is matched without regard to case");
        none.Should().Be(new TileDates(null, null, null));
        unbound.Should().Be(new TileDates(null, null, null), "a tile that binds nothing reads nothing");
        onlyEnd.Should().Be(new TileDates(null, "2026-03-31", null), "a parameter the tile does not bind is not read");
    }

    [Theory]
    [InlineData("2026-3-1")]
    [InlineData("01/03/2026")]
    [InlineData("0001-01-01")]
    [InlineData("9999-12-31")]
    [InlineData("2026-02-30")]
    [InlineData("2026-03-01T00:00:00")]
    [InlineData("'; drop table x; --")]
    public void A_bad_day_gives_a_problem_that_names_the_parameter_and_not_the_value(string value)
    {
        var read = TileDates.Read(Dashboard(Day("start"), Day("end")), Tile(), Sent(("start", value)));

        read.Problem.Should().Contain("'start'").And.Contain("yyyy-MM-dd");
        read.Problem.Should().NotContain(value);
        read.From.Should().BeNull();
        read.Broken.Should().BeFalse();
    }

    [Fact]
    public void A_repeated_name_a_missing_required_day_and_a_start_after_the_end_are_problems()
    {
        var screen = Dashboard(Day("start", required: true), Day("end"));

        var twice = TileDates.Read(screen, Tile(), Sent(("start", "2026-03-01"), ("Start", "2026-03-02")));
        var missing = TileDates.Read(screen, Tile(), Sent(("end", "2026-03-31")));
        var after = TileDates.Read(screen, Tile(), Sent(("start", "2026-04-01"), ("end", "2026-03-31")));
        var same = TileDates.Read(screen, Tile(), Sent(("start", "2026-03-31"), ("end", "2026-03-31")));

        twice.Problem.Should().Contain("'start'").And.Contain("more than once");
        missing.Problem.Should().Contain("'start'").And.Contain("required");
        after.Problem.Should().Contain("'start'").And.Contain("'end'");
        same.Problem.Should().BeNull();
        same.From.Should().Be("2026-03-31");
    }

    [Fact]
    public void A_default_stands_in_for_a_blank_or_missing_value_and_a_bad_default_is_a_problem()
    {
        var screen = Dashboard(Day("start", "2026-03-10", required: true), Day("end"));
        var broken = Dashboard(Day("start", "2026-02-30"), Day("end"));

        var missing = TileDates.Read(screen, Tile(), Sent());
        var blank = TileDates.Read(screen, Tile(), Sent(("start", "  ")));
        var given = TileDates.Read(screen, Tile(), Sent(("start", "2026-04-01")));
        var bad = TileDates.Read(broken, Tile(), Sent());

        missing.From.Should().Be("2026-03-10");
        blank.From.Should().Be("2026-03-10");
        given.From.Should().Be("2026-04-01");
        bad.Problem.Should().Contain("'start'");
    }

    [Fact]
    public void A_tile_that_names_a_parameter_the_dashboard_lacks_is_broken_and_gets_no_problem_text()
    {
        var read = TileDates.Read(Dashboard(Day("start")), Tile(), Sent(("start", "2026-03-01"), ("end", "2026-03-31")));
        var noParameters = TileDates.Read(new ScreenDefinition(), Tile("start", null), Sent());

        var oddName = TileDates.Read(Dashboard(Day("a b'")), Tile("a b'", null), Sent(("a b'", "2026-03-01")));
        var fine = TileDates.Read(Dashboard(Day("start")), Tile("start", null), Sent(("start", "2026-03-01")));

        read.Broken.Should().BeTrue();
        read.Problem.Should().BeNull("the cause is the stored tile, so the caller is told only the fixed sentence");
        noParameters.Broken.Should().BeTrue();
        oddName.Broken.Should().BeTrue("a parameter name that fails the save rule is never read or echoed");
        fine.Broken.Should().BeFalse("the control: a name that passes the rule is read");
    }

    private static AggregateResult Result(int rows)
    {
        var made = Enumerable.Range(0, rows).Select(i => new Dictionary<string, object?> { ["Title"] = $"t{i}", ["n"] = 1m }).ToList();
        return new AggregateResult(made, new Dictionary<string, object?> { ["n"] = (decimal)rows }, null)
        {
            GroupColumns = ["Title"], MeasureColumns = ["n"],
        };
    }

    private static ScreenTile OfKind(string kind) => new() { Name = "t", Kind = kind };

    [Fact]
    public void A_table_is_cut_at_the_row_cap_and_says_so_and_a_chart_past_it_has_no_answer()
    {
        ScreenLimits.TileRows.Should().Be(100);

        var cut = TileAnswer.Of(OfKind(ScreenTileKinds.Table), Result(101))!;
        var exact = TileAnswer.Of(OfKind(ScreenTileKinds.Table), Result(100))!;
        var chart = TileAnswer.Of(OfKind(ScreenTileKinds.Chart), Result(101));
        var chartExact = TileAnswer.Of(OfKind(ScreenTileKinds.Chart), Result(100));
        var number = TileAnswer.Of(OfKind(ScreenTileKinds.Number), Result(1))!;

        cut.Rows.Should().HaveCount(100);
        cut.Rows[0]["Title"].Should().Be("t0");
        cut.Count.Should().Be(101);
        cut.Truncated.Should().BeTrue();
        cut.Totals["n"].Should().Be(101m, "the totals are the whole set's");
        cut.Groups.Should().Equal("Title");
        cut.Measures.Should().Equal("n");
        exact.Rows.Should().HaveCount(100);
        exact.Truncated.Should().BeFalse();
        chart.Should().BeNull();
        chartExact.Should().NotBeNull();
        number.Rows.Should().HaveCount(1);
        number.Kind.Should().Be("number");
        number.Tile.Should().Be("t");
    }

    [Fact]
    public void The_size_of_the_work_is_a_capacity_refusal_at_each_of_its_four_sites_and_nothing_else_is()
    {
        var timeout = AggregateQuery.RefusalOf(new NpgsqlException("timeout", new TimeoutException()), "UTC");
        var canceled = AggregateQuery.RefusalOf(new PostgresException("canceled", "ERROR", "ERROR", "57014"), "UTC");
        var overflow = AggregateQuery.RefusalOf(new OverflowException(), "UTC");
        var zone = AggregateQuery.RefusalOf(new PostgresException("zone", "ERROR", "ERROR", "22023"), "Mars/Base");

        foreach (var state in new[] { "22008", "22009", "22007", "22003" })
        {
            var range = AggregateQuery.RefusalOf(new PostgresException("range", "ERROR", "ERROR", state), "UTC");
            range.Should().NotBeNull(state);
            range!.Capacity.Should().BeTrue($"{state}: a value outside what the database can compute with is the size of the work");
            range.FromTenantSetting.Should().BeFalse();
        }

        timeout!.Capacity.Should().BeTrue();
        timeout.Refusal.Should().Contain("30 seconds");
        canceled!.Capacity.Should().BeTrue();
        overflow!.Capacity.Should().BeTrue();
        zone!.Capacity.Should().BeFalse("an unknown time zone is a tenant setting, which a tile answers with the fixed sentence");
        zone.FromTenantSetting.Should().BeTrue();
        AggregateQuery.RefusalOf(new InvalidOperationException(), "UTC").Should().BeNull("an unexpected fault is not turned into a refusal");
        AggregateResult.Refused("a field name").Capacity.Should().BeFalse("a refusal that can name a field is not a capacity one");
    }

    [Fact]
    public void Every_refusal_about_the_size_of_the_work_tells_the_caller_to_narrow_it_once()
    {
        var states = new[] { "57014", "22008", "22009", "22007", "22003" };
        var refusals = states.Select(s => AggregateQuery.RefusalOf(new PostgresException("m", "ERROR", "ERROR", s), "UTC")!.Refusal!)
            .Append(AggregateQuery.RefusalOf(new NpgsqlException("x", new TimeoutException()), "UTC")!.Refusal!)
            .Append(AggregateQuery.RefusalOf(new OverflowException(), "UTC")!.Refusal!)
            .ToList();

        foreach (var refusal in refusals)
        {
            TileMessages.Capacity(refusal).Should().Contain("Narrow it with a filter or a date range.");
            Regex.Matches(TileMessages.Capacity(refusal), "Narrow").Should().HaveCount(1, "a text that already says it is not said twice");
        }

        refusals.Should().Contain(r => !r.Contains("Narrow"), "the control: two of the run route's texts do not say it, and stay as they are there");
    }
}
