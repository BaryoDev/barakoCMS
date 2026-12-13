using System.Collections.Concurrent;
using System.Net.Http.Headers;
using System.Text.Json;
using Marten;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using barakoCMS.Features.Screens;
using barakoCMS.Models;
using barakoCMS.Modules;
using BarakoCMS.Tests.Features.Config;
using static BarakoCMS.Tests.Features.Screens.Dashboards.TileKit;

namespace BarakoCMS.Tests.Features.Screens.Dashboards;

/// <summary>What a test source saw, and the gates a test opens to let it go on. One for each test, found by the <c>probe</c> setting.</summary>
public sealed class ShopProbe
{
    private static readonly ConcurrentDictionary<string, ShopProbe> All = new();

    public static ShopProbe New(out string key)
    {
        key = Guid.NewGuid().ToString("n");
        return All[key] = new ShopProbe();
    }

    public static ShopProbe Of(IReadOnlyDictionary<string, string> settings) =>
        settings.TryGetValue("probe", out var key) && All.TryGetValue(key, out var found) ? found : new ShopProbe();

    public int Calls;
    public int Running;
    public int Ends;
    public int MaxRunning;
    public ConcurrentQueue<string> Tenants { get; } = new();
    public ConcurrentQueue<string> Users { get; } = new();
    public ConcurrentQueue<(DateOnly? From, DateOnly? To)> Days { get; } = new();
    public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public TaskCompletionSource FourRunning { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    /// <summary>Done when four held sources have ended.</summary>
    public TaskCompletionSource Ended { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    /// <summary>Done when a <c>watch</c> source has seen its token cancelled.</summary>
    public TaskCompletionSource Watching { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public TaskCompletionSource Cancelled { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public ConcurrentQueue<string> SettingKeys { get; } = new();
    /// <summary>What a <c>Shop.scoped</c> source found after it had waited: whether the scoped service it was made with was already disposed.</summary>
    public bool? ScopedDisposedLate { get; set; }
    public TaskCompletionSource ScopedDone { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public string? LateError { get; set; }
    public bool LateRead { get; set; }

    public int Enter()
    {
        var now = Interlocked.Increment(ref Running);
        int seen;
        while ((seen = Volatile.Read(ref MaxRunning)) < now && Interlocked.CompareExchange(ref MaxRunning, now, seen) != seen)
        {
        }

        if (now >= 4)
        {
            FourRunning.TrySetResult();
        }

        return now;
    }

    public void Leave() => Interlocked.Decrement(ref Running);
}

/// <summary>The answers of a test source, chosen by its <c>mode</c> setting. A neutral shop, with no name of a real module.</summary>
internal static class ShopAnswers
{
    public const string Detail = "exception-text-8841";

    public static async Task<ScreenTileData> RunAsync(ScreenTileContext context, IQuerySession session, CancellationToken ct)
    {
        var probe = ShopProbe.Of(context.Settings);
        Interlocked.Increment(ref probe.Calls);
        probe.Tenants.Enqueue(context.Tenant);
        probe.Users.Enqueue(context.Caller.FindFirst("UserId")?.Value ?? string.Empty);
        probe.Days.Enqueue((context.From, context.To));
        probe.SettingKeys.Enqueue(string.Join("|", context.Settings.Keys.Order(StringComparer.Ordinal)));
        var mode = context.Settings.GetValueOrDefault("mode", "normal");
        switch (mode)
        {
            case "throw":
                throw new InvalidOperationException(Detail);
            case "owntimeout":
                throw new TimeoutException(Detail);
            case "owncancel":
                throw new TaskCanceledException(Detail, new TimeoutException(Detail));
            case "watch":
                return await WatchAsync(probe, ct);
            case "late":
                await probe.Release.Task;
                throw new InvalidOperationException(Detail);
            case "hang":
                await Task.Delay(Timeout.Infinite, ct);
                break;
            case "deaf":
                await new TaskCompletionSource().Task;
                break;
            case "gate":
                probe.Enter();
                try
                {
                    await probe.Release.Task;
                }
                finally
                {
                    probe.Leave();
                }

                break;
            case "held":
                return await HeldAsync(probe, session);
            case "block":
                probe.Release.Task.Wait(TimeSpan.FromSeconds(20));
                break;
            case "who":
                return Who(context);
            case "badshape":
                return new ScreenTileData([], new Dictionary<string, object?> { ["total"] = 1 }, ["label"], ["total"]);
            case "extrakey":
                return new ScreenTileData([], new Dictionary<string, object?> { ["total"] = 1, ["hidden"] = 2 }, [], ["total"]);
            case "badcolumn":
                return new ScreenTileData([], new Dictionary<string, object?> { ["to tal"] = 1 }, [], ["to tal"]);
            case "nonplain":
                return new ScreenTileData([], new Dictionary<string, object?> { ["total"] = new object() }, [], ["total"]);
            case "nan":
                return new ScreenTileData([], new Dictionary<string, object?> { ["total"] = double.NaN }, [], ["total"]);
            case "infinity":
                return new ScreenTileData([], new Dictionary<string, object?> { ["total"] = float.PositiveInfinity }, [], ["total"]);
            case "nototal":
                return new ScreenTileData([], new Dictionary<string, object?>(), [], ["total"]);
            case "rowkey":
                return new ScreenTileData([new Dictionary<string, object?> { ["label"] = "a", ["hidden"] = 1 }], new Dictionary<string, object?>(), ["label"], ["total"]);
            case "nogroup":
                return new ScreenTileData([], new Dictionary<string, object?>(), [], ["total"]);
            case "twogroups":
                return new ScreenTileData([], new Dictionary<string, object?>(), ["label", "other"], ["total"]);
            case "noseries":
                return new ScreenTileData([], new Dictionary<string, object?>(), ["label"], ["n"]);
            case "manycolumns":
                return new ScreenTileData([], new Dictionary<string, object?>(), ["label"], [.. Enumerable.Range(1, 24).Select(i => $"m{i}")]);
            case "dupcolumn":
                return new ScreenTileData([], new Dictionary<string, object?>(), ["total"], ["total"]);
        }

        return Normal(context.Settings);
    }

    /// <summary>Notes it started, then waits on its token only, and notes that the token was cancelled.</summary>
    private static async Task<ScreenTileData> WatchAsync(ShopProbe probe, CancellationToken ct)
    {
        probe.Watching.TrySetResult();
        try
        {
            await Task.Delay(Timeout.Infinite, ct);
        }
        finally
        {
            probe.Cancelled.TrySetResult();
            Interlocked.Increment(ref probe.Ends);
        }

        return new ScreenTileData([], new Dictionary<string, object?> { ["total"] = 1 }, [], ["total"]);
    }

    /// <summary>Ignores its token, holds until a test lets it go, then reads through the service it was made with.</summary>
    private static async Task<ScreenTileData> HeldAsync(ShopProbe probe, IQuerySession session)
    {
        probe.Enter();
        try
        {
            await probe.Release.Task;
            await Task.Yield();
            await session.Query<ScreenDefinition>().AnyAsync();
            probe.LateRead = true;
        }
        catch (Exception e)
        {
            probe.LateError = e.GetType().Name;
        }
        finally
        {
            probe.Leave();
            if (Interlocked.Increment(ref probe.Ends) == 4)
            {
                probe.Ended.TrySetResult();
            }
        }

        return new ScreenTileData([], new Dictionary<string, object?> { ["total"] = 1 }, [], ["total"]);
    }

    private static ScreenTileData Who(ScreenTileContext context)
    {
        var user = context.Caller.FindFirst("UserId")?.Value;
        return new ScreenTileData(
            [new Dictionary<string, object?> { ["tenant"] = context.Tenant, ["user"] = user }],
            new Dictionary<string, object?> { ["user"] = user }, ["tenant"], ["user"]);
    }

    private static ScreenTileData Normal(IReadOnlyDictionary<string, string> settings)
    {
        var groups = int.Parse(settings.GetValueOrDefault("groups", "0"), System.Globalization.CultureInfo.InvariantCulture);
        if (groups == 0)
        {
            return new ScreenTileData(
                [], new Dictionary<string, object?> { ["total"] = 42m, ["n"] = 3 }, [], ["total", "n"]);
        }

        var rows = Enumerable.Range(1, groups)
            .Select(i => (IReadOnlyDictionary<string, object?>)new Dictionary<string, object?> { ["label"] = $"g{i}", ["total"] = (decimal)i, ["n"] = 1 })
            .ToList();
        return new ScreenTileData(rows, new Dictionary<string, object?> { ["total"] = rows.Count * (rows.Count + 1) / 2m, ["n"] = rows.Count }, ["label"], ["total", "n"]);
    }
}

/// <summary>A source that is strict about its settings: a region, nothing it does not take, and a number tile that reads <c>total</c>.</summary>
public sealed class RevenueSource(IQuerySession session) : IScreenTileSource
{
    private static readonly string[] Known = ["region", "probe", "mode", "groups"];

    public IReadOnlyList<string> Validate(IReadOnlyDictionary<string, string> settings, ScreenTileShapeInfo shape)
    {
        var problems = settings.Keys.Where(k => !Known.Contains(k)).Select(k => $"The setting '{k}' is not one Shop.revenue takes.").ToList();
        if (!settings.TryGetValue("region", out var region) || string.IsNullOrWhiteSpace(region))
        {
            problems.Add("The 'region' setting is needed.");
        }

        if (shape.Kind == "number" && shape.Measure != "total")
        {
            problems.Add("A number tile of this source reads the measure 'total'.");
        }

        return problems;
    }

    public Task<ScreenTileData> ComputeAsync(ScreenTileContext context, CancellationToken ct) => ShopAnswers.RunAsync(context, session, ct);
}

/// <summary>A source that takes any setting, whose <c>validate</c> setting says how it checks them, for the bounds and the messages.</summary>
public sealed class OpenSource(IQuerySession session) : IScreenTileSource
{
    public IReadOnlyList<string> Validate(IReadOnlyDictionary<string, string> settings, ScreenTileShapeInfo shape) =>
        settings.GetValueOrDefault("validate") switch
        {
            "throw" => throw new InvalidOperationException(ShopAnswers.Detail),
            "many" => [.. Enumerable.Range(1, 9).Select(i => $"Problem number {i}.")],
            "long" => ["abc" + "\u202E" + "def" + new string('x', 900)],
            _ => [],
        };

    public Task<ScreenTileData> ComputeAsync(ScreenTileContext context, CancellationToken ct) => ShopAnswers.RunAsync(context, session, ct);
}

/// <summary>A scoped service that can only be disposed asynchronously, as a scope's synchronous dispose throws on.</summary>
public sealed class AsyncOnlyService : IAsyncDisposable
{
    public static readonly SemaphoreSlim Disposed = new(0);

    public ValueTask DisposeAsync()
    {
        Disposed.Release();
        return ValueTask.CompletedTask;
    }
}

/// <summary>A scoped service that says whether its scope has been closed.</summary>
public sealed class ScopedFlag : IDisposable
{
    public bool Disposed { get; private set; }

    public void Dispose() => Disposed = true;
}

/// <summary>Takes a scoped service, ignores its token, waits for a test, then says whether that service was disposed meanwhile.</summary>
public sealed class ScopedSource(ScopedFlag flag) : IScreenTileSource
{
    public IReadOnlyList<string> Validate(IReadOnlyDictionary<string, string> settings, ScreenTileShapeInfo shape) => [];

    public async Task<ScreenTileData> ComputeAsync(ScreenTileContext context, CancellationToken ct)
    {
        var probe = ShopProbe.Of(context.Settings);
        Interlocked.Increment(ref probe.Calls);
        await probe.Release.Task;
        probe.ScopedDisposedLate = flag.Disposed;
        probe.ScopedDone.TrySetResult();
        return new ScreenTileData([], new Dictionary<string, object?> { ["total"] = 1 }, [], ["total"]);
    }
}

/// <summary>A source that is <see cref="IDisposable"/>, and counts the disposals.</summary>
public sealed class DisposableSource(IQuerySession session) : IScreenTileSource, IDisposable
{
    public static int Disposals;

    public IReadOnlyList<string> Validate(IReadOnlyDictionary<string, string> settings, ScreenTileShapeInfo shape) => [];

    public Task<ScreenTileData> ComputeAsync(ScreenTileContext context, CancellationToken ct) => ShopAnswers.RunAsync(context, session, ct);

    public void Dispose() => Interlocked.Increment(ref Disposals);
}

/// <summary>A source that is <see cref="IAsyncDisposable"/> and takes a service of that kind, so its scope cannot be closed synchronously.</summary>
public sealed class AsyncDisposableSource(IQuerySession session, AsyncOnlyService service) : IScreenTileSource, IAsyncDisposable
{
    public static int Disposals;

    public AsyncOnlyService Service { get; } = service;

    public IReadOnlyList<string> Validate(IReadOnlyDictionary<string, string> settings, ScreenTileShapeInfo shape) => [];

    public Task<ScreenTileData> ComputeAsync(ScreenTileContext context, CancellationToken ct) => ShopAnswers.RunAsync(context, session, ct);

    public ValueTask DisposeAsync()
    {
        Interlocked.Increment(ref Disposals);
        return ValueTask.CompletedTask;
    }
}

/// <summary>A source whose constructor throws, so making it fails.</summary>
public sealed class BrokenSource : IScreenTileSource
{
    public BrokenSource() => throw new InvalidOperationException(ShopAnswers.Detail);

    public IReadOnlyList<string> Validate(IReadOnlyDictionary<string, string> settings, ScreenTileShapeInfo shape) => [];

    public Task<ScreenTileData> ComputeAsync(ScreenTileContext context, CancellationToken ct) => throw new NotSupportedException();
}

/// <summary>The test module. It is written as a module would be, with the member the contract gave it a default for left alone. It is internal so module discovery, which takes public top-level types, does not add it to every test host.</summary>
internal sealed class ShopModule : IBarakoModule
{
    public string Name => "Shop";

    public string Version => "1.0.0";

    public void ConfigureServices(IServiceCollection services, IConfiguration configuration)
    {
        services.AddScoped<AsyncOnlyService>();
        services.AddScoped<ScopedFlag>();
    }

    public void ConfigureScreenTileSources(IModuleScreenTileSources sources)
    {
        sources.Add<RevenueSource>("Shop.revenue");
        sources.Add<OpenSource>("Shop.open");
        sources.Add<DisposableSource>("Shop.disposable");
        sources.Add<AsyncDisposableSource>("Shop.asyncdisposable");
        sources.Add<BrokenSource>("Shop.broken");
        sources.Add<ScopedSource>("Shop.scoped");
    }
}

/// <summary>A host that has the test module's tile sources, and callers made for it.</summary>
internal sealed class ModuleTileKit
{
    private readonly ConfigCallers _callers;

    public ModuleTileKit(IntegrationTestFixture fixture, Action<IServiceCollection>? configure = null)
    {
        Tiles = new TileKit(fixture);
        _callers = new ConfigCallers(fixture);
        Host = fixture.WithWebHostBuilder(builder => builder.ConfigureServices(services =>
        {
            var module = new ShopModule();
            module.ConfigureServices(services, new ConfigurationBuilder().Build());
            module.ConfigureScreenTileSources(new ModuleScreenTileSourceRegistry().For(services, module));
            configure?.Invoke(services);
        }));
    }

    public TileKit Tiles { get; }

    public WebApplicationFactory<Program> Host { get; }

    /// <summary>The count of runs of each source that were answered and have not ended, on this host.</summary>
    public ScreenTileStrays Strays => Host.Services.GetRequiredService<ScreenTileStrays>();

    /// <summary>A caller of the module host who holds the capabilities that save a dashboard.</summary>
    public async Task<HttpClient> ManagerAsync(Shop shop) =>
        await _callers.ClientAsync(shop.Tenant, [], [(await Tiles.Screens.ManagerRoleAsync(shop.Tenant, SystemCapabilities.ManageQueries)).Id], Host);

    /// <summary>A role that reads the shop's type and a member of the module host who holds it.</summary>
    public async Task<Viewer> ViewerAsync(Shop shop)
    {
        var role = await Tiles.Screens.RoleAsync(shop.Tenant, [ScreenKit.Reads(shop.Type.Name)]);
        return new Viewer(role, await _callers.ClientAsync(shop.Tenant, [], [role.Id], Host));
    }

    /// <summary>A member of the module host who holds an existing role.</summary>
    public Task<HttpClient> MemberAsync(string tenant, Guid role) => _callers.ClientAsync(tenant, [], [role], Host);

    public static object Tile(string name, string kind, string source, object settings, string? measure = null, string? bindFrom = null) => kind switch
    {
        "number" => new { name, kind, title = name, source, settings, measure = measure ?? "total", from = bindFrom },
        "chart" => new
        {
            name, kind, title = name, source, settings, chartType = "bar", from = bindFrom,
            series = new[] { new { field = "total", label = "total", unit = (string?)null } },
        },
        _ => (object)new { name, kind, title = name, source, settings, from = bindFrom },
    };

    public static Dictionary<string, string> SourceSettings(ShopProbe? probe = null, string? key = null, params (string Key, string Value)[] more)
    {
        var settings = new Dictionary<string, string> { ["region"] = "north" };
        if (probe is not null && key is not null)
        {
            settings["probe"] = key;
        }

        foreach (var (k, v) in more)
        {
            settings[k] = v;
        }

        return settings;
    }

    /// <summary>The <c>UserId</c> claim of the caller's token.</summary>
    public static string UserIdOf(HttpClient client)
    {
        var payload = client.DefaultRequestHeaders.Authorization!.Parameter!.Split('.')[1].Replace('-', '+').Replace('_', '/');
        using var claims = JsonDocument.Parse(Convert.FromBase64String(payload.PadRight(payload.Length + ((4 - (payload.Length % 4)) % 4), '=')));
        return claims.RootElement.GetProperty("UserId").GetString()!;
    }

    /// <summary>What <c>GET /api/screens?all=true</c> answers for a manager, as JSON.</summary>
    public static async Task<JsonElement> ManagerViewAsync(HttpClient manager) =>
        await DashboardKit.JsonAsync(manager, "/api/screens?all=true");

    public static AuthenticationHeaderValue? Auth(HttpClient client) => client.DefaultRequestHeaders.Authorization;
}
