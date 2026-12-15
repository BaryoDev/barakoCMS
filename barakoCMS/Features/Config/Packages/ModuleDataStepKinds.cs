using barakoCMS.Modules;

namespace barakoCMS.Features.Config.Packages;

/// <summary>
/// The kinds of data step modules added, by key. Filled once, while the host adds its modules, and only read after that.
/// </summary>
internal sealed class ModuleDataStepKinds
{
    private readonly Dictionary<string, IDataStepKind> _kinds = new(StringComparer.Ordinal);

    /// <summary>The kind a module added under this key, or null.</summary>
    public IDataStepKind? Find(string key) => _kinds.GetValueOrDefault(key);

    /// <summary>The keys modules added, in order.</summary>
    public IReadOnlyList<string> Keys => [.. _kinds.Keys.Order(StringComparer.Ordinal)];

    internal void Add(string key, IDataStepKind kind) => _kinds.Add(key, kind);
}

/// <summary>Where a module adds kinds of data step, with the same naming rules as its workflow actions.</summary>
internal sealed class ModuleDataStepRegistry
{
    private readonly Dictionary<string, string> _owners = new(StringComparer.Ordinal);

    /// <summary>The registry adds to <paramref name="kinds"/>, or to a new set when none is given.</summary>
    public ModuleDataStepRegistry(ModuleDataStepKinds? kinds = null) => Kinds = kinds ?? new ModuleDataStepKinds();

    /// <summary>What the modules added so far. The host registers this one instance.</summary>
    public ModuleDataStepKinds Kinds { get; }

    public IModuleDataSteps For(IBarakoModule module) => new Collector(this, module.Name);

    private void Claim(string module, string key)
    {
        if (DataStepKinds.BuiltIn.Contains(key, StringComparer.Ordinal))
        {
            throw new InvalidOperationException($"Module '{module}' tried to add the data step kind '{key}', which core already owns.");
        }

        if (string.IsNullOrWhiteSpace(key) || !key.StartsWith(module + ".", StringComparison.Ordinal) || key.Length == module.Length + 1
            || key.Length > DataStep.MaxNameLength || key.Any(char.IsControl))
        {
            throw new InvalidOperationException(
                $"Module '{module}' tried to add the data step kind '{key}'. A module data step kind starts with '{module}.', has a name after the dot, and is at most {DataStep.MaxNameLength} characters with no control character.");
        }

        if (!_owners.TryAdd(key, module))
        {
            throw new InvalidOperationException($"Module '{module}' tried to add the data step kind '{key}', which module '{_owners[key]}' already added.");
        }
    }

    private sealed class Collector(ModuleDataStepRegistry owner, string module) : IModuleDataSteps
    {
        public void AddKind(string key, IDataStepKind kind)
        {
            ArgumentNullException.ThrowIfNull(kind);
            owner.Claim(module, key);
            owner.Kinds.Add(key, kind);
        }
    }
}
