using System.Net;
using System.Text.Json;
using FluentAssertions;
using barakoCMS.Features.Screens;
using barakoCMS.Features.Screens.Tile;
using barakoCMS.Models;
using static BarakoCMS.Tests.Features.Screens.Dashboards.DashboardKit;
using static BarakoCMS.Tests.Features.Screens.Dashboards.ModuleTileKit;
using static BarakoCMS.Tests.Features.Screens.Dashboards.TileKit;

namespace BarakoCMS.Tests.Features.Screens.Dashboards;

/// <summary>A dashboard tile that a module's source feeds: save, fetch, and what core holds the source to (#1202, slice 2c).</summary>
[Collection("Integration1")]
public class DashboardModuleTileTests(IntegrationTestFixture fixture)
{
    private readonly ModuleTileKit _kit = new(fixture);

    private sealed record Scene(Shop Shop, HttpClient Manager, Viewer Viewer, ShopProbe Probe, string Key);

    private async Task<Scene> SceneAsync()
    {
        var shop = await _kit.Tiles.ShopAsync();
        var probe = ShopProbe.New(out var key);
        return new Scene(shop, await _kit.ManagerAsync(shop), await _kit.ViewerAsync(shop), probe, key);
    }

    private static async Task<string> SaveAsync(Scene s, object[] tiles, object[]? parameters = null)
    {
        var slug = NewSlug();
        var saved = await TrySaveAsync(s.Manager, Dashboard(slug, [s.Viewer.Role.Name], tiles, parameters));
        saved.Status.Should().Be(HttpStatusCode.OK, saved.Text);
        return slug;
    }

    /// <summary>The sentences of a refused save, as a caller reads them.</summary>
    private static List<string> Reasons(string text)
    {
        using var document = JsonDocument.Parse(text);
        return [.. document.RootElement.GetProperty("errors").EnumerateArray().Select(e => e.GetProperty("reason").GetString()!)];
    }

    private static object SourceTile(Scene s, string name, string kind, params (string Key, string Value)[] more) =>
        ModuleTileKit.Tile(name, kind, "Shop.revenue", SourceSettings(s.Probe, s.Key, more));

    [Fact]
    public async Task A_module_adds_a_tile_source_from_a_test_module_and_a_dashboard_uses_it()
    {
        var s = await SceneAsync();
        var slug = await SaveAsync(s, [SourceTile(s, "paid", "number"), SourceTile(s, "by-label", "chart", ("groups", "3")), SourceTile(s, "top", "table", ("groups", "3"))]);

        var number = await FetchAsync(s.Viewer.Client, Url(slug, "paid"));
        var chart = await FetchAsync(s.Viewer.Client, Url(slug, "by-label"));
        var table = await FetchAsync(s.Viewer.Client, Url(slug, "top"));
        var asCaller = await FetchAsync(s.Viewer.Client, "/api/screens");
        var asManager = (await ManagerViewAsync(s.Manager)).GetProperty("items").EnumerateArray().Single(i => i.GetProperty("slug").GetString() == slug);

        number.Status.Should().Be(HttpStatusCode.OK, number.Text);
        Total(number.Json).Should().Be(42m);
        number.Json.GetProperty("kind").GetString().Should().Be("number");
        number.Json.GetProperty("groups").GetArrayLength().Should().Be(0);
        foreach (var grouped in new[] { chart, table })
        {
            grouped.Status.Should().Be(HttpStatusCode.OK, grouped.Text);
            grouped.Json.GetProperty("rows").GetArrayLength().Should().Be(3);
            grouped.Json.GetProperty("count").GetInt32().Should().Be(3);
            grouped.Json.GetProperty("groups").EnumerateArray().Select(g => g.GetString()).Should().Equal("label");
            Total(grouped.Json).Should().Be(6m, "1 + 2 + 3");
        }

        chart.Json.GetProperty("kind").GetString().Should().Be("chart");
        table.Json.GetProperty("kind").GetString().Should().Be("table");
        s.Probe.Calls.Should().Be(3, "each fetch asked the source once");

        asCaller.Text.Should().NotContain("Shop.revenue").And.NotContain("region").And.NotContain(s.Key).And.NotContain("\"query\"");
        var tiles = asManager.GetProperty("tiles").EnumerateArray().ToList();
        tiles.Should().HaveCount(3);
        tiles[0].GetProperty("source").GetString().Should().Be("Shop.revenue");
        tiles[0].GetProperty("settings").GetProperty("region").GetString().Should().Be("north");
        tiles[0].TryGetProperty("query", out _).Should().BeFalse("a module tile reads no saved query");
        tiles[0].TryGetProperty("problem", out _).Should().BeFalse("the source is installed");
    }

    [Fact]
    public async Task The_source_gets_the_days_the_parameters_hold()
    {
        var s = await SceneAsync();
        var tile = ModuleTileKit.Tile("paid", "number", "Shop.revenue", SourceSettings(s.Probe, s.Key), bindFrom: "start");
        var slug = await SaveAsync(s, [tile], [Day("start", "2026-01-05")]);

        var sent = await FetchAsync(s.Viewer.Client, Url(slug, "paid", "?start=2026-03-04"));
        var saved = await FetchAsync(s.Viewer.Client, Url(slug, "paid"));
        var bad = await FetchAsync(s.Viewer.Client, Url(slug, "paid", "?start=2026-02-30"));

        sent.Status.Should().Be(HttpStatusCode.OK, sent.Text);
        saved.Status.Should().Be(HttpStatusCode.OK, saved.Text);
        s.Probe.Days.Select(d => d.From).Should().Equal(new DateOnly(2026, 3, 4), new DateOnly(2026, 1, 5));
        s.Probe.Days.Should().OnlyContain(d => d.To == null);
        bad.Status.Should().Be(HttpStatusCode.BadRequest, "core reads the parameter, so the source is not asked");
        s.Probe.Calls.Should().Be(2);
    }

    [Fact]
    public async Task A_tile_with_both_query_and_source_or_neither_is_refused()
    {
        var s = await SceneAsync();
        var query = await _kit.Tiles.QueryAsync(s.Shop, Measures());
        var settings = SourceSettings(s.Probe, s.Key);
        object[] Bodies() =>
        [
            new { name = "paid", kind = "number", title = "paid", query, source = "Shop.revenue", settings, measure = "total" },
            new { name = "paid", kind = "number", title = "paid", measure = "total" },
            new { name = "paid", kind = "number", title = "paid", query, settings, measure = "total" },
            new { name = "paid", kind = "number", title = "paid", source = "nodot", measure = "total" },
        ];

        var refused = new List<List<string>>();
        foreach (var body in Bodies())
        {
            var saved = await TrySaveAsync(s.Manager, Dashboard(NewSlug(), [s.Viewer.Role.Name], [body]));
            saved.Status.Should().Be(HttpStatusCode.BadRequest, saved.Text);
            refused.Add(Reasons(saved.Text));
        }

        refused[0].Should().Contain("Tile 'paid': a tile names a saved query or a tile source, not both.");
        refused[1].Should().Contain("Tile 'paid': the query must be the slug of a saved query.", "a tile with neither says what it reads as it did before");
        refused[2].Should().Contain("Tile 'paid': 'settings' belong to a tile that names a 'source'.");
        refused[3].Should().Contain("Tile 'paid': the source must be the name of a tile source a module added, such as Shop.revenue.");
        var control = await TrySaveAsync(s.Manager, Dashboard(NewSlug(), [s.Viewer.Role.Name], [Number("q", query), SourceTile(s, "m", "number")]));
        control.Status.Should().Be(HttpStatusCode.OK, "the control: one tile of each reading saves together: " + control.Text);
    }

    [Fact]
    public async Task Settings_over_the_bound_are_refused_at_save_with_the_limit_in_the_message()
    {
        var s = await SceneAsync();
        async Task<(HttpStatusCode Status, List<string> Reasons)> TryAsync(Dictionary<string, string?> settings)
        {
            var saved = await TrySaveAsync(s.Manager, Dashboard(NewSlug(), [s.Viewer.Role.Name], [ModuleTileKit.Tile("paid", "number", "Shop.open", settings)]));
            return (saved.Status, saved.Status == HttpStatusCode.OK ? [] : Reasons(saved.Text));
        }

        var tooMany = await TryAsync(Enumerable.Range(1, 21).ToDictionary(i => $"k{i}", _ => (string?)"v"));
        var tooBig = await TryAsync(new() { ["a"] = new string('x', 6000) });
        var bytesNotCharacters = await TryAsync(new() { ["a"] = new string('é', 2100) });
        var badName = await TryAsync(new() { ["1abc"] = "v" });
        var noValue = await TryAsync(new() { ["a"] = null });
        var atTheBound = await TryAsync(new() { ["a"] = new string('x', ScreenLimits.TileSettingsBytes - 1) });
        var oneOver = await TryAsync(new() { ["a"] = new string('x', ScreenLimits.TileSettingsBytes) });
        var twentyEntries = await TryAsync(Enumerable.Range(1, 20).ToDictionary(i => $"k{i}", _ => (string?)"v"));

        tooMany.Reasons.Should().Contain("Tile 'paid': the settings take at most 20 entries.");
        tooBig.Reasons.Should().Contain(r => r.Contains("at most 4096 bytes", StringComparison.Ordinal));
        bytesNotCharacters.Reasons.Should().Contain(r => r.Contains("at most 4096 bytes", StringComparison.Ordinal), "2100 characters are 4200 bytes");
        badName.Reasons.Should().Contain(r => r.Contains("a setting name must start with a letter", StringComparison.Ordinal));
        noValue.Reasons.Should().Contain("Tile 'paid': every setting must be text.");
        oneOver.Reasons.Should().Contain(r => r.Contains("4096 bytes", StringComparison.Ordinal), "a name and a value of 4096 in all is one over");
        atTheBound.Status.Should().Be(HttpStatusCode.OK, "the bound is 4096 bytes in all, and this is exactly that");
        twentyEntries.Status.Should().Be(HttpStatusCode.OK, "the bound is 20 entries, and this is exactly that");
    }

    [Fact]
    public async Task The_source_checks_the_settings_at_save_and_core_quotes_what_it_says()
    {
        var s = await SceneAsync();
        async Task<List<string>> RefusedAsync(object tile)
        {
            var saved = await TrySaveAsync(s.Manager, Dashboard(NewSlug(), [s.Viewer.Role.Name], [tile]));
            saved.Status.Should().Be(HttpStatusCode.BadRequest, saved.Text);
            saved.Text.Should().NotContain(ShopAnswers.Detail);
            return Reasons(saved.Text);
        }

        var noRegion = await RefusedAsync(ModuleTileKit.Tile("paid", "number", "Shop.revenue", new Dictionary<string, string> { ["colour"] = "red" }));
        var wrongMeasure = await RefusedAsync(ModuleTileKit.Tile("paid", "number", "Shop.revenue", SourceSettings(), measure: "n"));
        var thrown = await RefusedAsync(ModuleTileKit.Tile("paid", "number", "Shop.open", new Dictionary<string, string> { ["validate"] = "throw" }));
        var many = await RefusedAsync(ModuleTileKit.Tile("paid", "number", "Shop.open", new Dictionary<string, string> { ["validate"] = "many" }));
        var long_ = await RefusedAsync(ModuleTileKit.Tile("paid", "number", "Shop.open", new Dictionary<string, string> { ["validate"] = "long" }));

        noRegion.Should().BeEquivalentTo(
            "Tile 'paid': The setting 'colour' is not one Shop.revenue takes.", "Tile 'paid': The 'region' setting is needed.");
        wrongMeasure.Should().Equal("Tile 'paid': A number tile of this source reads the measure 'total'.");
        thrown.Should().Equal("Tile 'paid': the tile source 'Shop.open' could not check these settings.");
        many.Should().HaveCount(ScreenLimits.SourceMessagesPerTile, "a source says at most five things about a tile").And.Contain("Tile 'paid': Problem number 5.");
        many.Should().NotContain("Tile 'paid': Problem number 6.");
        long_.Should().ContainSingle().Which.Length.Should().BeLessThan(340, "what a source says is cut");
        long_[0].Should().Contain("abc?def").And.NotContain("\u202E", "a format character is turned to a question mark");
    }

    [Fact]
    public async Task A_save_naming_a_source_that_is_not_installed_is_refused_naming_the_source()
    {
        var s = await SceneAsync();

        var saved = await TrySaveAsync(s.Manager, Dashboard(NewSlug(), [s.Viewer.Role.Name], [ModuleTileKit.Tile("paid", "number", "Gone.revenue", SourceSettings())]));

        saved.Status.Should().Be(HttpStatusCode.BadRequest, saved.Text);
        Reasons(saved.Text).Should().Equal("Tile 'paid': the tile source 'Gone.revenue' is not installed on this server.");
    }

    [Fact]
    public async Task A_tile_whose_source_is_not_installed_answers_the_fixed_403_and_the_manager_view_says_the_module_is_not_installed()
    {
        var s = await SceneAsync();
        var slug = NewSlug();
        ScreenTile Stored(string name, string source) => new()
        {
            Name = name, Kind = ScreenTileKinds.Number, Title = name, Measure = "total", Source = source,
            Settings = SourceSettings(s.Probe, s.Key),
        };

        await _kit.Tiles.Kit.StoreAsync(s.Shop.Tenant, slug, [s.Viewer.Role.Id], Stored("gone", "Gone.revenue"), Stored("here", "Shop.revenue"));

        var gone = await FetchAsync(s.Viewer.Client, Url(slug, "gone"));
        var missing = await FetchAsync(s.Viewer.Client, Url(slug, "nope"));
        var here = await FetchAsync(s.Viewer.Client, Url(slug, "here"));
        var view = (await ManagerViewAsync(s.Manager)).GetProperty("items").EnumerateArray().Single(i => i.GetProperty("slug").GetString() == slug);
        var tiles = view.GetProperty("tiles").EnumerateArray().ToDictionary(t => t.GetProperty("name").GetString()!);

        missing.Status.Should().Be(HttpStatusCode.NotFound, "a tile name the dashboard does not have stays a 404");
        gone.Status.Should().Be(HttpStatusCode.Forbidden, "a tile the dashboard lists whose module is gone is refused as a tile the caller may not read, and never a 500");
        gone.Text.Should().Contain(TileMessages.Unavailable).And.NotContain("Gone.");
        here.Status.Should().Be(HttpStatusCode.OK, here.Text);
        s.Probe.Calls.Should().Be(1, "the source that is not installed was never asked, and the one that is, once");
        tiles["gone"].GetProperty("problem").GetString().Should().Contain("module is not installed");
        tiles["gone"].GetProperty("source").GetString().Should().Be("Gone.revenue");
        tiles["here"].TryGetProperty("problem", out _).Should().BeFalse();
    }

    [Fact]
    public async Task A_source_that_cannot_be_made_is_told_at_save_as_a_fixed_sentence_and_at_fetch_as_a_failed_tile()
    {
        var s = await SceneAsync();
        var slug = NewSlug();

        var saved = await TrySaveAsync(s.Manager, Dashboard(slug, [s.Viewer.Role.Name], [ModuleTileKit.Tile("paid", "number", "Shop.broken", SourceSettings())]));
        await _kit.Tiles.Kit.StoreAsync(s.Shop.Tenant, slug, [s.Viewer.Role.Id], new ScreenTile
        {
            Name = "paid", Kind = ScreenTileKinds.Number, Title = "paid", Measure = "total", Source = "Shop.broken", Settings = SourceSettings(),
        });
        var fetched = await FetchAsync(s.Viewer.Client, Url(slug, "paid"));

        saved.Status.Should().Be(HttpStatusCode.BadRequest, saved.Text);
        Reasons(saved.Text).Should().Equal("Tile 'paid': the tile source 'Shop.broken' could not check these settings.");
        saved.Text.Should().NotContain(ShopAnswers.Detail);
        fetched.Status.Should().Be(HttpStatusCode.InternalServerError, fetched.Text);
        fetched.Text.Should().Contain(TileMessages.SourceFailed).And.NotContain(ShopAnswers.Detail);
    }

    [Fact]
    public async Task A_source_that_is_disposable_is_disposed_after_it_checks_and_after_it_answers_and_its_scope_closes_with_an_async_only_service()
    {
        var s = await SceneAsync();
        var slug = NewSlug();
        var before = (DisposableSource.Disposals, AsyncDisposableSource.Disposals);
        var tiles = new[]
        {
            ModuleTileKit.Tile("sync", "number", "Shop.disposable", SourceSettings()),
            ModuleTileKit.Tile("async", "number", "Shop.asyncdisposable", SourceSettings()),
        };

        var saved = await TrySaveAsync(s.Manager, Dashboard(slug, [s.Viewer.Role.Name], tiles));
        var afterSave = (DisposableSource.Disposals, AsyncDisposableSource.Disposals);
        while (await AsyncOnlyService.Disposed.WaitAsync(TimeSpan.FromMilliseconds(200), TestContext.Current.CancellationToken))
        {
            // The save's own request scope held one, and gave it up: only the fetch's is counted below.
        }

        var sync = await FetchAsync(s.Viewer.Client, Url(slug, "sync"));
        var async = await FetchAsync(s.Viewer.Client, Url(slug, "async"));
        var closed = await AsyncOnlyService.Disposed.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);

        saved.Status.Should().Be(HttpStatusCode.OK, saved.Text);
        sync.Status.Should().Be(HttpStatusCode.OK, sync.Text);
        async.Status.Should().Be(HttpStatusCode.OK, async.Text);
        afterSave.Should().Be((before.Item1 + 1, before.Item2 + 1), "the save asked each source to check its settings, and gave each instance up");
        DisposableSource.Disposals.Should().Be(before.Item1 + 2);
        AsyncDisposableSource.Disposals.Should().Be(before.Item2 + 2);
        closed.Should().BeTrue("the scope of the fetch was closed even though a service in it can only be disposed asynchronously");
    }

    [Fact]
    public async Task A_setting_name_is_kept_as_written_through_save_fetch_and_the_manager_view()
    {
        var s = await SceneAsync();
        var slug = NewSlug();
        var settings = SourceSettings(s.Probe, s.Key, ("Mixed-Case", "a"), ("mixed-case", "b"));

        var saved = await TrySaveAsync(s.Manager, Dashboard(slug, [s.Viewer.Role.Name], [ModuleTileKit.Tile("paid", "number", "Shop.open", settings)]));
        var fetched = await FetchAsync(s.Viewer.Client, Url(slug, "paid"));
        var view = (await ManagerViewAsync(s.Manager)).GetProperty("items").EnumerateArray().Single(i => i.GetProperty("slug").GetString() == slug);
        var shown = view.GetProperty("tiles")[0].GetProperty("settings");

        saved.Status.Should().Be(HttpStatusCode.OK, saved.Text);
        fetched.Status.Should().Be(HttpStatusCode.OK, fetched.Text);
        s.Probe.SettingKeys.Should().ContainSingle().Which.Should().Be("Mixed-Case|mixed-case|probe|region", "two names that differ in case are two settings");
        shown.GetProperty("Mixed-Case").GetString().Should().Be("a");
        shown.GetProperty("mixed-case").GetString().Should().Be("b");
    }

    [Fact]
    public async Task A_caller_who_leaves_cancels_the_token_of_a_source_that_is_still_running()
    {
        var s = await SceneAsync();
        var slug = await SaveAsync(s, [SourceTile(s, "paid", "number", ("mode", "watch"))]);
        using var leaves = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);

        var call = s.Viewer.Client.GetAsync(Url(slug, "paid"), leaves.Token);
        await s.Probe.Watching.Task.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);
        s.Probe.Cancelled.Task.IsCompleted.Should().BeFalse("the caller is still there and the limit is 30 seconds");
        await leaves.CancelAsync();
        await s.Probe.Cancelled.Task.WaitAsync(TimeSpan.FromSeconds(20), TestContext.Current.CancellationToken);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => call);
    }

    [Fact]
    public async Task Callers_who_leave_early_from_a_source_that_stops_at_its_token_do_not_make_strays()
    {
        var s = await SceneAsync();
        var slug = await SaveAsync(s, [SourceTile(s, "paid", "number", ("mode", "watch")), SourceTile(s, "fine", "number")]);
        var changes = new System.Collections.Concurrent.ConcurrentQueue<int>();
        _kit.Strays.Changed += (_, count) => changes.Enqueue(count);

        for (var i = 0; i < 4; i++)
        {
            using var leaves = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
            var call = s.Viewer.Client.GetAsync(Url(slug, "paid"), leaves.Token);
            while (s.Probe.Calls < i + 1)
            {
                await Task.Delay(20, TestContext.Current.CancellationToken);
            }

            await leaves.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => call);
        }

        while (s.Probe.Ends < 4)
        {
            await Task.Delay(20, TestContext.Current.CancellationToken);
        }

        await Task.Delay(200, TestContext.Current.CancellationToken);
        var fifth = await FetchAsync(s.Viewer.Client, Url(slug, "fine"));

        changes.Should().BeEmpty("a caller who leaves early is not counted, so the count never moved");
        fifth.Status.Should().Be(HttpStatusCode.OK, "the callers left and the source stopped at its token inside its limit, so none of the four is a stray: " + fifth.Text);
        _kit.Strays.Count("Shop.revenue").Should().Be(0);
    }

    [Fact]
    public async Task A_tile_source_runs_as_the_caller_in_the_callers_tenant_and_no_other()
    {
        var a = await SceneAsync();
        var b = await SceneAsync();
        var slug = NewSlug();
        foreach (var s in new[] { a, b })
        {
            var saved = await TrySaveAsync(s.Manager, Dashboard(slug, [s.Viewer.Role.Name], [SourceTile(s, "who", "table", ("mode", "who"))]));
            saved.Status.Should().Be(HttpStatusCode.OK, saved.Text);
        }

        var asA = await FetchAsync(a.Viewer.Client, Url(slug, "who", $"?tenant={b.Shop.Tenant}"));
        var asB = await FetchAsync(b.Viewer.Client, Url(slug, "who"));

        asA.Status.Should().Be(HttpStatusCode.OK, asA.Text);
        asB.Status.Should().Be(HttpStatusCode.OK, asB.Text);
        asA.Json.GetProperty("rows")[0].GetProperty("tenant").GetString().Should().Be(a.Shop.Tenant, "the tenant is the caller's, and a query string cannot name another");
        asA.Json.GetProperty("rows")[0].GetProperty("user").GetString().Should().Be(UserIdOf(a.Viewer.Client), "the principal is the caller's");
        asB.Json.GetProperty("rows")[0].GetProperty("tenant").GetString().Should().Be(b.Shop.Tenant);
        asB.Json.GetProperty("rows")[0].GetProperty("user").GetString().Should().Be(UserIdOf(b.Viewer.Client));
        a.Shop.Tenant.Should().NotBe(b.Shop.Tenant);
        a.Probe.Tenants.Should().Equal(a.Shop.Tenant);
        b.Probe.Tenants.Should().Equal(b.Shop.Tenant);
    }

    [Fact]
    public async Task Core_applies_the_role_gate_the_row_cap_and_the_chart_cap_to_a_source_tile()
    {
        var s = await SceneAsync();
        var outsider = await _kit.ViewerAsync(s.Shop);
        var slug = await SaveAsync(s,
        [
            SourceTile(s, "top150", "table", ("groups", "150")), SourceTile(s, "chart150", "chart", ("groups", "150")),
            SourceTile(s, "chart100", "chart", ("groups", "100")), SourceTile(s, "huge", "table", ("groups", "1001")),
        ]);

        var hidden = await FetchAsync(outsider.Client, Url(slug, "top150"));
        var callsAfterHidden = s.Probe.Calls;
        var cut = await FetchAsync(s.Viewer.Client, Url(slug, "top150"));
        var chart150 = await FetchAsync(s.Viewer.Client, Url(slug, "chart150"));
        var chart100 = await FetchAsync(s.Viewer.Client, Url(slug, "chart100"));
        var huge = await FetchAsync(s.Viewer.Client, Url(slug, "huge"));

        hidden.Status.Should().Be(HttpStatusCode.NotFound, "a caller the dashboard is not for never reaches the source");
        callsAfterHidden.Should().Be(0);
        cut.Status.Should().Be(HttpStatusCode.OK, cut.Text);
        cut.Json.GetProperty("rows").GetArrayLength().Should().Be(ScreenLimits.TileRows);
        cut.Json.GetProperty("count").GetInt32().Should().Be(150, "the real count, as for a saved query");
        cut.Json.GetProperty("truncated").GetBoolean().Should().BeTrue();
        chart150.Status.Should().Be(HttpStatusCode.BadRequest);
        chart150.Text.Should().Contain("at most 100 groups");
        chart100.Status.Should().Be(HttpStatusCode.OK, "the cap is 100 and this is exactly 100");
        huge.Status.Should().Be(HttpStatusCode.BadRequest);
        huge.Text.Should().Contain("more than 1000 groups");
    }

    [Fact]
    public async Task The_tile_route_counts_a_source_tile_per_user_and_the_61st_in_a_minute_is_429_without_asking_the_source()
    {
        var s = await SceneAsync();
        var slug = await SaveAsync(s, [SourceTile(s, "paid", "number")]);

        var statuses = new List<HttpStatusCode>();
        for (var i = 0; i < 61; i++)
        {
            statuses.Add((await FetchAsync(s.Viewer.Client, Url(slug, "paid"))).Status);
        }

        statuses.Take(60).Should().OnlyContain(x => x == HttpStatusCode.OK);
        statuses[60].Should().Be(HttpStatusCode.TooManyRequests);
        s.Probe.Calls.Should().Be(60, "the refused fetch never reached the source");
    }

    [Theory]
    [InlineData("throw", "number")]
    [InlineData("throw", "table")]
    [InlineData("badshape", "number")]
    [InlineData("extrakey", "number")]
    [InlineData("badcolumn", "number")]
    [InlineData("nonplain", "number")]
    [InlineData("owntimeout", "number")]
    [InlineData("owncancel", "number")]
    [InlineData("nan", "number")]
    [InlineData("infinity", "number")]
    [InlineData("nototal", "number")]
    [InlineData("rowkey", "table")]
    [InlineData("nogroup", "chart")]
    [InlineData("twogroups", "chart")]
    [InlineData("noseries", "chart")]
    [InlineData("manycolumns", "table")]
    [InlineData("dupcolumn", "table")]
    public async Task A_source_that_throws_or_answers_a_shape_its_kind_cannot_draw_is_answered_with_a_fixed_sentence(string mode, string kind)
    {
        var s = await SceneAsync();
        var slug = await SaveAsync(s, [SourceTile(s, "paid", kind, ("mode", mode)), SourceTile(s, "fine", "number")]);

        var failed = await FetchAsync(s.Viewer.Client, Url(slug, "paid"));
        var control = await FetchAsync(s.Viewer.Client, Url(slug, "fine"));

        control.Status.Should().Be(HttpStatusCode.OK, "the control: the same source answers the other tile");
        failed.Status.Should().Be(HttpStatusCode.InternalServerError, failed.Text);
        failed.Text.Should().Contain(TileMessages.SourceFailed);
        failed.Text.Should().NotContain(ShopAnswers.Detail).And.NotContain("InvalidOperation").And.NotContain("hidden").And.NotContain("Shop.");
    }
}
