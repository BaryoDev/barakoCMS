using barakoCMS.Modules;

namespace barakoCMS.Features.Config.Test;

/// <summary>
/// The kinds of expected outcome and of <c>when</c> event modules added to the test cases, by key. Filled once, while
/// the host adds its modules, and only read after that.
/// </summary>
internal sealed class ConfigTestKinds
{
    /// <summary>The keys of <c>expect</c> core reads itself. A module key never takes one.</summary>
    public static readonly IReadOnlyList<string> BuiltInExpectations =
        [.. ConfigTestExpectations.RunKinds, "skipped"];

    private readonly Dictionary<string, IConfigTestExpectation> _expectations = new(StringComparer.Ordinal);
    private readonly Dictionary<string, IConfigTestEvent> _events = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _eventModules = new(StringComparer.Ordinal);

    /// <summary>The kind of expected outcome a module added under this key, or null.</summary>
    public IConfigTestExpectation? Expectation(string key) => _expectations.GetValueOrDefault(key);

    /// <summary>The kind of event a module added under this name, or null.</summary>
    public IConfigTestEvent? Event(string name) => _events.GetValueOrDefault(name);

    /// <summary>The name of the module that added the event <paramref name="name"/>, or null.</summary>
    public string? EventModule(string name) => _eventModules.GetValueOrDefault(name);

    /// <summary>The names of the events modules added, in order.</summary>
    public IReadOnlyList<string> EventNames => [.. _events.Keys.Order(StringComparer.Ordinal)];

    internal void AddExpectation(string key, IConfigTestExpectation kind) => _expectations.Add(key, kind);

    internal void AddEvent(string name, IConfigTestEvent kind, string module)
    {
        _events.Add(name, kind);
        _eventModules.Add(name, module);
    }
}

/// <summary>Where a module adds kinds for test cases, with the same naming rules as its workflow actions.</summary>
internal sealed class ModuleConfigTestRegistry
{
    private readonly Dictionary<string, string> _expectationOwners = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _eventOwners = new(StringComparer.Ordinal);

    /// <summary>The registry adds to <paramref name="kinds"/>, or to a new set when none is given.</summary>
    public ModuleConfigTestRegistry(ConfigTestKinds? kinds = null) => Kinds = kinds ?? new ConfigTestKinds();

    /// <summary>What the modules added so far. The host registers this one instance.</summary>
    public ConfigTestKinds Kinds { get; }

    public IModuleConfigTests For(IBarakoModule module) => new Collector(this, module.Name);

    private void Claim(string module, string what, string key, IReadOnlyCollection<string> core, Dictionary<string, string> owners)
    {
        if (core.Contains(key, StringComparer.Ordinal))
        {
            throw new InvalidOperationException($"Module '{module}' tried to add the {what} '{key}', which core already owns.");
        }

        if (string.IsNullOrWhiteSpace(key) || !key.StartsWith(module + ".", StringComparison.Ordinal) || key.Length == module.Length + 1)
        {
            throw new InvalidOperationException(
                $"Module '{module}' tried to add the {what} '{key}'. A module {what} starts with '{module}.' and has a name after the dot.");
        }

        if (!owners.TryAdd(key, module))
        {
            throw new InvalidOperationException($"Module '{module}' tried to add the {what} '{key}', which module '{owners[key]}' already added.");
        }
    }

    private sealed class Collector(ModuleConfigTestRegistry owner, string module) : IModuleConfigTests
    {
        public void AddExpectation(string key, IConfigTestExpectation kind)
        {
            ArgumentNullException.ThrowIfNull(kind);
            owner.Claim(module, "config test expectation", key, ConfigTestKinds.BuiltInExpectations, owner._expectationOwners);
            owner.Kinds.AddExpectation(key, kind);
        }

        public void AddEvent(string name, IConfigTestEvent kind)
        {
            ArgumentNullException.ThrowIfNull(kind);
            owner.Claim(module, "config test event", name, TestCases.TestCaseRules.Events, owner._eventOwners);
            owner.Kinds.AddEvent(name, kind, module);
        }
    }
}
