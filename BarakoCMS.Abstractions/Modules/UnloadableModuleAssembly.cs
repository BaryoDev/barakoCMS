using System.Reflection;

namespace barakoCMS.Modules;

/// <summary>A module assembly with a type that cannot load, and what the loader said about each.</summary>
internal sealed record UnloadableModuleAssembly(Assembly Assembly, IReadOnlyList<string> Missing)
{
    public override string ToString()
    {
        var name = Assembly.GetName();
        return $"{name.Name} {name.Version} ({string.Join("; ", Missing)})";
    }
}
