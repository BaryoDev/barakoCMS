namespace barakoCMS.Modules;

/// <summary>
/// Lets a module add data sources for the tiles of a dashboard. A source answers the figures of a tile, and the tile
/// is still drawn as one of the three kinds core knows (<c>number</c>, <c>table</c> or <c>chart</c>), so a console
/// learns nothing new. Names must start with the module name and a dot.
/// </summary>
public interface IModuleScreenTileSources
{
    /// <param name="name">The name a tile writes in <c>source</c>, for example <c>Shop.revenue</c>.</param>
    void Add<TSource>(string name) where TSource : class, IScreenTileSource;
}
