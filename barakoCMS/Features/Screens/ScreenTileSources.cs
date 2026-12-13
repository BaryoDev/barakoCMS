using System.Text.RegularExpressions;
using barakoCMS.Modules;
using Microsoft.Extensions.DependencyInjection;

namespace barakoCMS.Features.Screens;

/// <summary>One data source a module added for dashboard tiles: its name, the module that added it and the type to make.</summary>
internal sealed record ScreenTileSourceEntry(string Name, string Module, Type Type);

/// <summary>How long a tile source may take to answer. A constant of the host, replaced only by a test that must not wait for it.</summary>
internal sealed record ScreenTileSourceLimits(TimeSpan Timeout)
{
    public static readonly ScreenTileSourceLimits Default = new(TimeSpan.FromSeconds(30));
}

/// <summary>Where a module adds tile sources, with the naming rules its workflow actions and wait triggers have.</summary>
internal sealed class ModuleScreenTileSourceRegistry
{
    private readonly Dictionary<string, string> _owners = new(StringComparer.Ordinal);

    public IModuleScreenTileSources For(IServiceCollection services, IBarakoModule module) =>
        new Collector(this, services, module.Name);

    private void Claim(string module, string name)
    {
        if (string.IsNullOrWhiteSpace(name) || !name.StartsWith(module + ".", StringComparison.Ordinal) || name.Length == module.Length + 1)
        {
            throw new InvalidOperationException(
                $"Module '{module}' tried to add the tile source '{name}'. A module tile source starts with '{module}.' and has a name after the dot.");
        }

        if (!ScreenTileSources.IsName(name))
        {
            throw new InvalidOperationException(
                $"Module '{module}' tried to add the tile source '{name}'. A tile source name is letters, digits, dots, hyphens and underscores, 3 to {ScreenTileSources.NameLength} characters, starting with a letter.");
        }

        if (!_owners.TryAdd(name, module))
        {
            throw new InvalidOperationException(
                $"Module '{module}' tried to add the tile source '{name}', which module '{_owners[name]}' already added.");
        }
    }

    private sealed class Collector(ModuleScreenTileSourceRegistry owner, IServiceCollection services, string module) : IModuleScreenTileSources
    {
        public void Add<TSource>(string name) where TSource : class, IScreenTileSource
        {
            owner.Claim(module, name);
            services.AddSingleton(new ScreenTileSourceEntry(name, module, typeof(TSource)));
        }
    }
}

/// <summary>The tile sources this host has, found by the name a tile writes. A source is made anew for each call from the request's services.</summary>
internal sealed partial class ScreenTileSources(IEnumerable<ScreenTileSourceEntry> entries, IServiceProvider services)
{
    /// <summary>The longest name a tile may give, so a name that is echoed is short.</summary>
    public const int NameLength = 120;

    private readonly Dictionary<string, ScreenTileSourceEntry> _byName = entries.ToDictionary(e => e.Name, StringComparer.Ordinal);

    [GeneratedRegex(@"\A[A-Za-z][A-Za-z0-9_.-]{1,118}[A-Za-z0-9_-]\z", RegexOptions.NonBacktracking | RegexOptions.CultureInvariant)]
    private static partial Regex NamePattern();

    /// <summary>Whether <paramref name="name"/> has the form of a source name. A name that passes is safe to quote.</summary>
    public static bool IsName(string? name) => name is not null && name.Contains('.', StringComparison.Ordinal) && NamePattern().IsMatch(name);

    public bool IsInstalled(string name) => _byName.ContainsKey(name);

    /// <summary>A new instance of the source, or null when no installed module added that name.</summary>
    public IScreenTileSource? Create(string name) =>
        _byName.TryGetValue(name, out var entry) ? (IScreenTileSource)ActivatorUtilities.CreateInstance(services, entry.Type) : null;

    /// <summary>
    /// Gives up an instance a call is done with. The container does not track one it did not make, so a source that holds
    /// something to close is closed here. A throw from closing it is logged by type and goes no further.
    /// </summary>
    public static async Task ReleaseAsync(object source, ILogger log)
    {
        try
        {
            if (source is IAsyncDisposable async)
            {
                await async.DisposeAsync();
            }
            else if (source is IDisposable sync)
            {
                sync.Dispose();
            }
        }
        catch (Exception e)
        {
            log.LogWarning("A tile source of type {Type} did not close cleanly: {Exception}", source.GetType().Name, e.GetType().Name);
        }
    }
}
