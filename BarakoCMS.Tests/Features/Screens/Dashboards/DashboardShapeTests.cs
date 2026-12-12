using barakoCMS.Features.Screens;
using barakoCMS.Modules;
using FluentAssertions;

namespace BarakoCMS.Tests.Features.Screens.Dashboards;

/// <summary>What a dashboard body must look like before any lookup is made. Each case starts from a body that has no error.</summary>
public class DashboardShapeTests
{
    private static ScreenTileBody Number(string name = "paid", string query = "orders", string measure = "total") =>
        new() { Name = name, Kind = "number", Title = name, Query = query, Measure = measure };

    private static ScreenTileBody Chart(string chartType = "bar", params string[] series) => new()
    {
        Name = "by-month", Kind = "chart", Title = "By month", Query = "orders-by-month", ChartType = chartType,
        Series = [.. (series.Length == 0 ? ["total"] : series).Select(s => new ScreenSeriesBody { Field = s })],
    };

    private static ScreenBody Dashboard(Action<ScreenBody>? change = null)
    {
        var body = new ScreenBody { Title = "Sales", Kind = "dashboard", Roles = ["Manager"], Tiles = [Number()] };
        change?.Invoke(body);
        return body;
    }

    private static List<string> Errors(ScreenBody body) => [.. ScreenShape.Errors(body).Select(e => $"{e.Property}: {e.Message}")];

    private static ScreenBody Listed(Action<ScreenBody> change)
    {
        var body = new ScreenBody
        {
            Title = "Front desk", Kind = "list", ContentType = "visit", Fields = [new ScreenFieldBody { Name = "Name" }], Roles = ["Clerk"],
        };
        change(body);
        return body;
    }

    [Fact]
    public void A_dashboard_with_a_number_tile_has_no_error_and_a_dashboard_with_a_content_type_fields_or_actions_is_refused_by_name()
    {
        Errors(Dashboard()).Should().BeEmpty("the control: every case below changes one thing in this body");
        Errors(Listed(_ => { })).Should().BeEmpty("the control for a list");

        Errors(Dashboard(b => b.ContentType = "visit")).Should().ContainSingle().Which.Should().StartWith("contentType: ");
        Errors(Dashboard(b => b.Fields = [new ScreenFieldBody { Name = "Name" }])).Should().ContainSingle().Which.Should().StartWith("fields: ");
        Errors(Dashboard(b => b.Actions = [new ScreenActionBody { Name = "go", Label = "Go", Kind = "workflow", Target = "x" }]))
            .Should().ContainSingle().Which.Should().StartWith("actions: ");
    }

    [Fact]
    public void A_list_with_tiles_or_parameters_is_no_error_for_the_save_routes_and_is_named_for_a_config_document()
    {
        var parameters = new List<ScreenParameterBody> { new() { Name = "start", Type = "date" } };
        var withTiles = Listed(b => b.Tiles = [Number()]);
        var withParameters = Listed(b => b.Parameters = parameters);
        var found = new List<(string, string)>();

        Errors(withTiles).Should().BeEmpty("the routes ignored a member they did not know, and still do");
        Errors(withParameters).Should().BeEmpty();
        ScreenTileShape.ForeignErrors(withTiles, found);
        ScreenTileShape.ForeignErrors(withParameters, found);
        found.Should().Equal(("tiles", "a screen has no such property."), ("parameters", "a screen has no such property."));
    }

    [Fact]
    public void A_series_that_names_the_same_field_twice_is_refused_as_the_module_rule_does()
    {
        Errors(Dashboard(b => b.Tiles = [Chart("bar", "total", "n")])).Should().BeEmpty("the control: two different fields");
        Errors(Dashboard(b => b.Tiles = [Chart("bar", "total", "total")])).Should().ContainSingle().Which.Should().Contain("the series field 'total' appears twice");
    }

    [Fact]
    public void A_list_or_form_that_names_no_tiles_is_checked_as_it_was_and_an_empty_tiles_array_is_not_a_tile()
    {
        Errors(Listed(b => b.Tiles = [])).Should().BeEmpty();
        Errors(Listed(b => b.ContentType = null)).Should().ContainSingle().Which.Should().Contain("The content type must be");
        Errors(Dashboard(b => { b.ContentType = null; b.Fields = []; b.Actions = []; })).Should().BeEmpty();
    }

    [Fact]
    public void A_dashboard_takes_at_most_12_tiles_and_the_13th_is_refused_with_12_in_the_message()
    {
        List<ScreenTileBody> Many(int count) => [.. Enumerable.Range(0, count).Select(i => Number($"tile-{i}"))];

        Errors(Dashboard(b => b.Tiles = Many(12))).Should().BeEmpty("12 is within the cap");
        var over = Errors(Dashboard(b => b.Tiles = Many(13)));
        var none = Errors(Dashboard(b => b.Tiles = []));

        over.Should().ContainSingle().Which.Should().Contain("at most 12 tiles");
        none.Should().ContainSingle().Which.Should().Contain("at least one tile");
        ScreenLimits.TilesPerDashboard.Should().Be(12);
    }

    [Fact]
    public void A_tile_name_is_a_slug_unique_in_the_dashboard_and_a_title_is_plain_text()
    {
        Errors(Dashboard(b => b.Tiles = [Number("Bad Name")])).Should().ContainSingle().Which.Should().Contain("A tile name must be");
        Errors(Dashboard(b => b.Tiles = [Number("paid"), Number("paid")])).Should().ContainSingle().Which.Should().Contain("'paid' appears twice");

        var control = Number("shown");
        var bell = Number("rung");
        bell.Title = "Paid\u0007";
        var blank = Number("blank");
        blank.Title = "  ";
        control.Title = "Paid";

        Errors(Dashboard(b => b.Tiles = [control])).Should().BeEmpty();
        Errors(Dashboard(b => b.Tiles = [bell])).Should().ContainSingle().Which.Should().Contain("Tile 'rung': the title");
        Errors(Dashboard(b => b.Tiles = [blank])).Should().ContainSingle().Which.Should().Contain("Tile 'blank': the title");
    }

    [Fact]
    public void A_tile_has_one_of_three_kinds_and_a_member_of_another_kind_is_refused_by_name()
    {
        var odd = Number();
        odd.Kind = "gauge";
        var numberWithChart = Number();
        numberWithChart.ChartType = "bar";
        var tableWithMeasure = new ScreenTileBody { Name = "top", Kind = "table", Title = "Top", Query = "orders", Measure = "total" };
        var chartWithMeasure = Chart();
        chartWithMeasure.Measure = "total";
        var chartWithUnit = Chart();
        chartWithUnit.Unit = "PHP";

        Errors(Dashboard(b => b.Tiles = [new ScreenTileBody { Name = "top", Kind = "table", Title = "Top", Query = "orders" }])).Should().BeEmpty("a table needs nothing more");
        Errors(Dashboard(b => b.Tiles = [odd])).Should().ContainSingle().Which.Should().Contain("must be 'number', 'table' or 'chart'");
        Errors(Dashboard(b => b.Tiles = [numberWithChart])).Should().ContainSingle().Which.Should().Contain("a number tile takes no 'chartType'");
        Errors(Dashboard(b => b.Tiles = [tableWithMeasure])).Should().ContainSingle().Which.Should().Contain("a table tile takes no 'measure'");
        Errors(Dashboard(b => b.Tiles = [chartWithMeasure])).Should().ContainSingle().Which.Should().Contain("a chart tile takes no 'measure'");
        Errors(Dashboard(b => b.Tiles = [chartWithUnit])).Should().ContainSingle().Which.Should().Contain("a chart tile takes no 'unit'");
    }

    [Fact]
    public void A_number_tile_needs_a_measure_name_and_a_plain_unit_and_every_tile_a_query_slug()
    {
        var noMeasure = Number();
        noMeasure.Measure = null;
        var badMeasure = Number(measure: "1total");
        var unit = Number();
        unit.Unit = "PHP\u200E";
        var badQuery = Number(query: "Orders Total");

        Errors(Dashboard(b => b.Tiles = [noMeasure])).Should().ContainSingle().Which.Should().Contain("needs a measure");
        Errors(Dashboard(b => b.Tiles = [badMeasure])).Should().ContainSingle().Which.Should().Contain("needs a measure");
        Errors(Dashboard(b => b.Tiles = [unit])).Should().ContainSingle().Which.Should().Contain("the unit");
        Errors(Dashboard(b => b.Tiles = [badQuery])).Should().ContainSingle().Which.Should().Contain("the query must be the slug");
    }

    [Fact]
    public void A_chart_tile_needs_a_known_type_one_to_eight_series_and_a_pie_takes_one()
    {
        var odd = Chart("radar");
        var none = Chart();
        none.Series = [];
        var nine = Chart("bar", [.. Enumerable.Range(0, 9).Select(i => $"m{i}")]);
        var eight = Chart("line", [.. Enumerable.Range(0, 8).Select(i => $"m{i}")]);
        var pie = Chart("pie", "a", "b");
        var labelled = Chart();
        labelled.Series![0].Label = "Total\u0007";

        Errors(Dashboard(b => b.Tiles = [Chart("donut", "a")])).Should().BeEmpty("a donut takes one series");
        Errors(Dashboard(b => b.Tiles = [eight])).Should().BeEmpty("8 series is the module cap");
        Errors(Dashboard(b => b.Tiles = [odd])).Should().ContainSingle().Which.Should().Contain("chart type must be one of line, bar, pie, donut");
        Errors(Dashboard(b => b.Tiles = [none])).Should().ContainSingle().Which.Should().Contain("at least one series");
        Errors(Dashboard(b => b.Tiles = [nine])).Should().ContainSingle().Which.Should().Contain("at most 8 series");
        Errors(Dashboard(b => b.Tiles = [pie])).Should().ContainSingle().Which.Should().Contain("a pie chart takes one series");
        Errors(Dashboard(b => b.Tiles = [labelled])).Should().ContainSingle().Which.Should().Contain("label and unit of series 'total'");
        ScreenLimits.SeriesPerChart.Should().Be(8);
    }

    [Fact]
    public void A_tile_binds_only_a_declared_parameter_by_its_exact_name()
    {
        var bound = Number();
        bound.From = "start";
        bound.To = "end";
        var undeclared = Number();
        undeclared.From = "begin";
        var cased = Number();
        cased.To = "END";
        ScreenParameterBody Day(string name) => new() { Name = name, Type = "date" };

        Errors(Dashboard(b => { b.Parameters = [Day("start"), Day("end")]; b.Tiles = [bound]; })).Should().BeEmpty();
        Errors(Dashboard(b => { b.Parameters = [Day("start"), Day("end")]; b.Tiles = [undeclared]; })).Should().ContainSingle().Which.Should().Contain("'from' names no parameter");
        Errors(Dashboard(b => { b.Parameters = [Day("start"), Day("end")]; b.Tiles = [cased]; })).Should().ContainSingle().Which.Should().Contain("'to' names no parameter");
        Errors(Dashboard(b => b.Tiles = [bound])).Should().HaveCount(2, "no parameter is declared");
    }

    [Theory]
    [InlineData("page")]
    [InlineData("PageSize")]
    [InlineData("access_token")]
    public void A_reserved_parameter_name_is_refused_in_any_case(string name)
    {
        Errors(Dashboard(b => b.Parameters = [new ScreenParameterBody { Name = name, Type = "date" }]))
            .Should().ContainSingle().Which.Should().Contain("is reserved");
    }

    [Fact]
    public void A_dashboard_parameter_is_a_date_with_a_legal_name_and_at_most_8()
    {
        ScreenParameterBody Day(string name, Action<ScreenParameterBody>? change = null)
        {
            var parameter = new ScreenParameterBody { Name = name, Type = "date", Default = "2026-12-31", Label = "From" };
            change?.Invoke(parameter);
            return parameter;
        }

        List<string> With(params ScreenParameterBody[] parameters) => Errors(Dashboard(b => b.Parameters = [.. parameters]));

        With(Day("start"), Day("end", p => { p.Required = true; p.Default = null; })).Should().BeEmpty("the control");
        With(Day("1start")).Should().ContainSingle().Which.Should().Contain("must start with a letter");
        With(Day("start"), Day("START")).Should().ContainSingle().Which.Should().Contain("appears twice");
        With(Day("start", p => p.Type = "string")).Should().ContainSingle().Which.Should().Contain("the type must be 'date'");
        With(Day("start", p => p.Label = "From\u0007")).Should().ContainSingle().Which.Should().Contain("the label");
        With(Day("start", p => p.Choices = [new ScreenOptionBody { Value = "2026-01-01" }])).Should().ContainSingle().Which.Should().Contain("no choices");
        With(Day("start", p => p.ChoicesRoute = "/api/x")).Should().ContainSingle().Which.Should().Contain("no choices");
        With(Day("start", p => p.Choices = [])).Should().BeEmpty("an empty choices array, as a read answers it, is not a choice");
        With(Day("start", p => p.Default = "2026-02-30")).Should().ContainSingle().Which.Should().Contain("real day");
        With(Day("start", p => p.Default = "0001-01-01")).Should().ContainSingle().Which.Should().Contain("real day");
        With(Day("start", p => p.Default = "9999-12-31")).Should().ContainSingle().Which.Should().Contain("real day");
        With(Day("start", p => p.Default = "2026-1-5")).Should().ContainSingle().Which.Should().Contain("real day");

        var eight = Enumerable.Range(0, 8).Select(i => Day($"p{i}")).ToArray();
        With(eight).Should().BeEmpty("8 parameters is the cap");
        With([.. eight, Day("p8")]).Should().ContainSingle().Which.Should().Contain("at most 8 parameters");
        ScreenLimits.ParametersPerDashboard.Should().Be(ModuleCatalogue.MaxScreenParameters).And.Be(8);
    }

    [Fact]
    public void A_dashboard_is_a_kind_a_module_kind_is_still_not_available_and_roles_are_still_one_to_twenty()
    {
        Errors(Dashboard(b => b.Kind = "gauge")).Should().Contain(e => e.Contains("'list', 'form' or 'dashboard'"));
        Errors(Dashboard(b => b.Kind = "chart")).Should().Contain(e => e.Contains("'chart' is not available yet"));
        Errors(Dashboard(b => b.Roles = [])).Should().ContainSingle().Which.Should().Contain("at least one role");
        Errors(Dashboard(b => b.Roles = [.. Enumerable.Range(0, 21).Select(i => $"role-{i}")])).Should().ContainSingle().Which.Should().Contain("at most 20 roles");
        Errors(Dashboard(b => b.Roles = [.. Enumerable.Range(0, 20).Select(i => $"role-{i}")])).Should().BeEmpty();
    }

    [Fact]
    public void A_row_stored_before_dashboards_has_no_tiles_and_no_parameters()
    {
        const string Row = """{"Slug":"front-desk","Kind":"list","ContentType":"visit","RoleIds":["a"]}""";
        var old = System.Text.Json.JsonSerializer.Deserialize<ScreenDefinition>(Row);

        old.Should().NotBeNull();
        old!.Tiles.Should().BeNull("a row with no tiles member reads with none, as a list or form stores none");
        old.Parameters.Should().BeNull();
        using var written = System.Text.Json.JsonDocument.Parse(System.Text.Json.JsonSerializer.Serialize(old));
        var names = written.RootElement.EnumerateObject().Select(p => p.Name).ToList();
        names.Should().Contain("Slug", "the control: the row is written back");
        names.Should().NotContain(["Tiles", "Parameters"], "written back, the row gains no member: nulls are written by default and these two are not");
    }

    [Fact]
    public void A_route_body_reads_at_most_one_item_past_the_limit_and_no_item_past_the_byte_limit()
    {
        var options = new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web);
        foreach (var converter in ScreenBodyListConverter.All)
        {
            options.Converters.Add(converter);
        }

        ScreenBody Read(string json) => System.Text.Json.JsonSerializer.Deserialize<ScreenBody>(json, options)!;
        var many = "[" + string.Join(",", Enumerable.Repeat("{}", 200_000)) + "]";
        var big = new string('x', ScreenLimits.BodyItemBytes);

        var body = Read($$"""{"tiles":{{many}},"parameters":{{many}},"kind":"list"}""");
        var sized = Read($$"""{"kind":"dashboard","title":"Sales","roles":["Manager"],"tiles":[{"name":"big","title":"{{big}}"},{"name":"paid","kind":"number","title":"Paid","query":"orders","measure":"total"}]}""");

        body.Tiles.Should().HaveCount(ScreenLimits.TilesPerDashboard + 1, "200,000 items build one past the limit, enough to be refused as too many");
        body.Parameters.Should().HaveCount(ScreenLimits.ParametersPerDashboard + 1);
        body.Kind.Should().Be("list", "the member after the skipped items is still read");
        sized.Tiles.Should().HaveCount(2);
        sized.Tiles![0].Should().BeNull("an item past the byte limit is never built");
        sized.Tiles[1].Name.Should().Be("paid", "the control: the small item after it is built");
        Errors(sized).Should().Equal($"tiles: {ScreenTileShape.TileShapeMessage}");
    }

    [Theory]
    [InlineData("stream")]
    [InlineData("pipe")]
    public async Task A_route_body_read_a_few_bytes_at_a_time_reads_as_it_does_whole(string source)
    {
        var options = new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web) { DefaultBufferSize = 1 };
        foreach (var converter in ScreenBodyListConverter.All)
        {
            options.Converters.Add(converter);
        }

        // The padding after the members keeps the body unfinished while they are read, as a request body is.
        async Task<ScreenBody> Read(string json)
        {
            var padded = json[..^1] + ",\"pad\":[" + string.Join(",", Enumerable.Repeat("0", 50_000)) + "]}";
            var stream = new FewBytesStream(System.Text.Encoding.UTF8.GetBytes(padded));
            return source == "stream"
                ? (await System.Text.Json.JsonSerializer.DeserializeAsync<ScreenBody>(stream, options))!
                : (await System.Text.Json.JsonSerializer.DeserializeAsync<ScreenBody>(
                    System.IO.Pipelines.PipeReader.Create(stream, new System.IO.Pipelines.StreamPipeReaderOptions(bufferSize: 16, minimumReadSize: 1)),
                    options))!;
        }

        var many = "[" + string.Join(",", Enumerable.Repeat("{}", 50)) + "]";
        var big = new string('x', ScreenLimits.BodyItemBytes);

        var body = await Read($$"""{"tiles":{{many}},"parameters":{{many}},"kind":"list"}""");
        var sized = await Read($$"""{"kind":"dashboard","title":"Sales","roles":["Manager"],"tiles":[{"name":"big","title":"{{big}}"},{"name":"paid","kind":"number","title":"Paid","query":"orders","measure":"total"}]}""");
        var shaped = await Read("""{"kind":"dashboard","tiles":"x","parameters":[1,{"name":"from","type":"date"}]}""");

        body.Tiles.Should().HaveCount(ScreenLimits.TilesPerDashboard + 1);
        body.Parameters.Should().HaveCount(ScreenLimits.ParametersPerDashboard + 1);
        body.Kind.Should().Be("list");
        sized.Tiles.Should().HaveCount(2);
        sized.Tiles![0].Should().BeNull("an item past the byte limit is never built");
        sized.Tiles[1].Name.Should().Be("paid");
        shaped.Tiles.Should().Equal([null!], "a value that is not an array reads as one unreadable item");
        shaped.Parameters.Should().HaveCount(2);
        shaped.Parameters![0].Should().BeNull();
        shaped.Parameters[1].Name.Should().Be("from");
    }

    [Fact]
    public void A_tiles_value_read_from_an_unfinished_body_is_read_whole_and_one_cut_off_fails_the_read()
    {
        var converter = new ScreenBodyListConverter<ScreenTileBody>(ScreenLimits.TilesPerDashboard);
        var options = new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web);

        var whole = new System.Text.Json.Utf8JsonReader("""[{"name":"paid"},"x"]"""u8, isFinalBlock: false, state: default);
        whole.Read();
        var tiles = converter.Read(ref whole, typeof(List<ScreenTileBody>), options);

        var cut = new System.Text.Json.Utf8JsonReader("""[{"name":"paid","title":"Pa"""u8, isFinalBlock: false, state: default);
        cut.Read();
        Exception? failed = null;
        try
        {
            converter.Read(ref cut, typeof(List<ScreenTileBody>), options);
        }
        catch (Exception e)
        {
            failed = e;
        }

        tiles.Should().HaveCount(2);
        tiles![0].Name.Should().Be("paid");
        tiles[1].Should().BeNull();
        whole.TokenType.Should().Be(System.Text.Json.JsonTokenType.EndArray);
        failed.Should().BeOfType<System.Text.Json.JsonException>("a value that cannot be stepped over is never read from the wrong place");
    }

    /// <summary>Hands out at most three bytes a read, as a slow request body can.</summary>
    private sealed class FewBytesStream(byte[] bytes) : MemoryStream(bytes)
    {
        private const int Piece = 3;

        public override int Read(byte[] buffer, int offset, int count) => base.Read(buffer, offset, Math.Min(count, Piece));

        public override int Read(Span<byte> buffer) => base.Read(buffer[..Math.Min(buffer.Length, Piece)]);

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            base.ReadAsync(buffer, offset, Math.Min(count, Piece), cancellationToken);

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            base.ReadAsync(buffer[..Math.Min(buffer.Length, Piece)], cancellationToken);
    }
}
