using FluentAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using barakoCMS.Features.Screens;
using barakoCMS.Modules;

namespace BarakoCMS.Tests.Features.Screens.Dashboards;

/// <summary>How a module names the tile sources it adds, and that a module that never heard of them still loads (#1202, slice 2c).</summary>
public class ModuleTileSourceRegistryTests
{
    public sealed class PlainSource : IScreenTileSource
    {
        public IReadOnlyList<string> Validate(IReadOnlyDictionary<string, string> settings, ScreenTileShapeInfo shape) => [];

        public Task<ScreenTileData> ComputeAsync(ScreenTileContext context, CancellationToken ct) =>
            Task.FromResult(new ScreenTileData([], new Dictionary<string, object?>(), [], []));
    }

    private sealed class Named(string name) : IBarakoModule
    {
        public string Name { get; } = name;

        public string Version => "1.0.0";

        public void ConfigureServices(IServiceCollection services, IConfiguration configuration) { }
    }

    private static IEnumerable<ScreenTileSourceEntry> Entries(IServiceCollection services) =>
        services.Where(d => d.ServiceType == typeof(ScreenTileSourceEntry)).Select(d => (ScreenTileSourceEntry)d.ImplementationInstance!);

    [Fact]
    public void A_module_adds_a_tile_source_under_its_own_name_and_the_host_finds_it()
    {
        var services = new ServiceCollection();
        var module = new ShopModule();

        module.ConfigureScreenTileSources(new ModuleScreenTileSourceRegistry().For(services, module));
        var entries = Entries(services).ToList();

        entries.Select(e => e.Name).Should().Contain(["Shop.revenue", "Shop.open"]).And.OnlyContain(n => n.StartsWith("Shop.", StringComparison.Ordinal));
        entries.Should().OnlyContain(e => e.Module == "Shop");
    }

    [Fact]
    public void A_tile_source_found_by_name_is_made_for_the_caller_and_an_unknown_name_finds_none()
    {
        var services = new ServiceCollection();
        new ModuleScreenTileSourceRegistry().For(services, new Named("Shop")).Add<PlainSource>("Shop.plain");
        services.AddScoped<ScreenTileSources>();
        using var provider = services.BuildServiceProvider();
        using var scope = provider.CreateScope();
        var sources = scope.ServiceProvider.GetRequiredService<ScreenTileSources>();

        sources.IsInstalled("Shop.plain").Should().BeTrue();
        sources.Create("Shop.plain").Should().BeOfType<PlainSource>();
        sources.Create("Shop.plain").Should().NotBeSameAs(sources.Create("Shop.plain"), "a source is made anew for each call");
        sources.IsInstalled("Shop.other").Should().BeFalse();
        sources.Create("Shop.other").Should().BeNull();
    }

    [Theory]
    [InlineData("revenue")]
    [InlineData("Other.revenue")]
    [InlineData("Shop.")]
    [InlineData("Shop")]
    [InlineData("")]
    [InlineData("Shop.has space")]
    [InlineData("Shop.quote'")]
    public void A_tile_source_name_must_start_with_the_module_name_and_a_dot(string name)
    {
        var add = () => new ModuleScreenTileSourceRegistry().For(new ServiceCollection(), new Named("Shop")).Add<PlainSource>(name);

        add.Should().Throw<InvalidOperationException>().Which.Message.Should().Contain("Module 'Shop'");
    }

    [Fact]
    public void A_name_added_twice_is_refused_naming_both_modules()
    {
        var registry = new ModuleScreenTileSourceRegistry();
        var services = new ServiceCollection();
        registry.For(services, new Named("Shop")).Add<PlainSource>("Shop.revenue");

        var again = () => registry.For(services, new Named("Shop")).Add<PlainSource>("Shop.revenue");
        var longer = () => registry.For(services, new Named("Shop.Extra")).Add<PlainSource>("Shop.Extra.x");

        again.Should().Throw<InvalidOperationException>().Which.Message.Should().Contain("Module 'Shop'").And.Contain("'Shop.revenue'").And.Contain("already added");
        longer.Should().NotThrow("a module whose name holds a dot has names under it");
        Entries(services).Select(e => e.Name).Should().BeEquivalentTo("Shop.revenue", "Shop.Extra.x");
    }

    [Fact]
    public void A_name_is_held_to_the_shape_a_tile_may_carry_so_it_is_safe_to_quote()
    {
        ScreenTileSources.IsName("Shop.revenue").Should().BeTrue();
        ScreenTileSources.IsName("Shop.a-b_c.d").Should().BeTrue();
        ScreenTileSources.IsName("S.x").Should().BeTrue();
        ScreenTileSources.IsName("nodot").Should().BeFalse();
        ScreenTileSources.IsName("1Shop.revenue").Should().BeFalse();
        ScreenTileSources.IsName("Shop.revenue.").Should().BeFalse();
        ScreenTileSources.IsName("Shop." + new string('x', ScreenTileSources.NameLength)).Should().BeFalse();
        ScreenTileSources.IsName(null).Should().BeFalse();
    }

    private sealed class Silent : IBarakoModule
    {
        public string Name => "Silent";

        public string Version => "1.0.0";

        public void ConfigureServices(IServiceCollection services, IConfiguration configuration) { }
    }

    [Fact]
    public void A_module_built_without_the_new_member_still_loads_and_adds_nothing()
    {
        var services = new ServiceCollection();
        IBarakoModule module = new Silent();

        module.ConfigureScreenTileSources(new ModuleScreenTileSourceRegistry().For(services, module));

        Entries(services).Should().BeEmpty();
        typeof(IBarakoModule).GetMethod(nameof(IBarakoModule.ConfigureScreenTileSources))!.IsAbstract
            .Should().BeFalse("the member has a default, so a module compiled before it keeps working");
        ModuleContract.Version.Should().Be(2, "an additive member does not move the module contract");
    }

    [Fact]
    public void A_run_that_ends_while_it_is_being_counted_never_leaves_the_count_raised()
    {
        var strays = new ScreenTileStrays();

        for (var i = 0; i < 20000; i++)
        {
            var run = strays.Begin("Shop.revenue", "t1");
            Parallel.Invoke(run.GaveUp, run.Ended);
        }

        strays.Count("Shop.revenue").Should().Be(0, "every run ended, whichever of the two came first");
        strays.Count("Shop.revenue", "t1").Should().Be(0);
        strays.Full("Shop.revenue", "t1").Should().BeFalse();
    }

    [Fact]
    public void A_run_counts_once_and_off_once_whichever_of_giving_up_and_ending_comes_first()
    {
        var strays = new ScreenTileStrays();

        var counted = strays.Begin("Shop.revenue", "t1");
        counted.GaveUp();
        strays.Count("Shop.revenue").Should().Be(1);
        counted.Ended();
        strays.Count("Shop.revenue").Should().Be(0, "given up, then ended");
        counted.Ended();
        strays.Count("Shop.revenue").Should().Be(0, "ending twice counts off once");

        var early = strays.Begin("Shop.revenue", "t1");
        early.Ended();
        early.GaveUp();
        strays.Count("Shop.revenue").Should().Be(0, "ended, then asked to give up: never counted");
        strays.Count("Shop.revenue", "t1").Should().Be(0);

        var again = strays.Begin("Shop.revenue", "t1");
        again.GaveUp();
        again.GaveUp();
        strays.Count("Shop.revenue").Should().Be(1, "counted once however often it is asked");
        again.Ended();
        strays.Count("Shop.revenue").Should().Be(0);
    }

    [Fact]
    public void A_tenant_is_full_at_four_and_the_host_at_sixteen_and_a_run_that_ends_frees_its_place()
    {
        var strays = new ScreenTileStrays();
        var runs = Enumerable.Range(0, 4).Select(_ => strays.Begin("Shop.revenue", "a")).ToList();
        runs.ForEach(r => r.GaveUp());
        var others = Enumerable.Range(0, 12).Select(i => strays.Begin("Shop.revenue", "t" + i)).ToList();
        others.ForEach(r => r.GaveUp());
        runs[0].GaveUp();

        strays.Count("Shop.revenue", "a").Should().Be(4, "a run is counted once however often it is asked");
        strays.Full("Shop.revenue", "a").Should().BeTrue();
        strays.Full("Shop.revenue", "b").Should().BeTrue("the host holds 16");
        strays.Full("Shop.other", "b").Should().BeFalse("another source is not touched");
        runs[0].Ended();
        runs[0].GaveUp();
        strays.Count("Shop.revenue").Should().Be(15, "a run that ended is not counted if it is asked late");
        strays.Full("Shop.revenue", "b").Should().BeFalse();
        strays.Full("Shop.revenue", "a").Should().BeFalse();
    }
}
