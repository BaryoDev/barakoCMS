using barakoCMS.Modules;
using Microsoft.Extensions.DependencyInjection;

namespace barakoCMS.Features.Workflows;

/// <summary>Reports the module-prefixed kind for a wait trigger the module wrote.</summary>
internal sealed class ModuleWorkflowWaitTrigger(IWorkflowWaitTrigger inner, string kind) : IWorkflowWaitTrigger
{
    public string Kind { get; } = kind;

    public IReadOnlyList<string> Validate(IReadOnlyDictionary<string, string> parameters) => inner.Validate(parameters);

    public Task<WorkflowWaitTarget> OpenAsync(WorkflowContext context, CancellationToken ct) => inner.OpenAsync(context, ct);

    public Task<bool> IsMetAsync(Models.WorkflowWait wait, CancellationToken ct) => inner.IsMetAsync(wait, ct);

    public bool ChecksCurrentState => inner.ChecksCurrentState;
}

/// <summary>Where a module adds wait triggers, with the same naming rules as its workflow actions.</summary>
internal sealed class ModuleWorkflowWaitRegistry
{
    private readonly Dictionary<string, string> _owners = new(StringComparer.Ordinal)
    {
        [EntryStateWaitTrigger.KindName] = string.Empty,
        [EntryFieldWaitTrigger.KindName] = string.Empty,
    };

    public IModuleWorkflowWaits For(IServiceCollection services, IBarakoModule module) =>
        new Collector(this, services, module.Name);

    private void Claim(string module, string kind)
    {
        if (string.IsNullOrWhiteSpace(kind) || !kind.StartsWith(module + ".", StringComparison.Ordinal) || kind.Length == module.Length + 1)
            throw new InvalidOperationException(
                $"Module '{module}' tried to add the wait trigger '{kind}'. A module wait trigger starts with '{module}.' and has a name after the dot.");
        if (!_owners.TryAdd(kind, module))
            throw new InvalidOperationException(
                _owners[kind].Length == 0
                    ? $"Module '{module}' tried to add the wait trigger '{kind}', which core already owns."
                    : $"Module '{module}' tried to add the wait trigger '{kind}', which module '{_owners[kind]}' already added.");
    }

    private sealed class Collector(ModuleWorkflowWaitRegistry owner, IServiceCollection services, string module) : IModuleWorkflowWaits
    {
        public void Add<TTrigger>(string kind) where TTrigger : class, IWorkflowWaitTrigger
        {
            owner.Claim(module, kind);
            services.AddScoped<IWorkflowWaitTrigger>(sp => new ModuleWorkflowWaitTrigger(ActivatorUtilities.CreateInstance<TTrigger>(sp), kind));
        }
    }
}
