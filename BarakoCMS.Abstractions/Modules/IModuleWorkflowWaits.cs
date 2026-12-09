using barakoCMS.Features.Workflows;

namespace barakoCMS.Modules;

/// <summary>Lets a module add wait triggers for the <c>Wait</c> step. Kinds must start with the module name and a dot.</summary>
public interface IModuleWorkflowWaits
{
    /// <param name="kind">The name a workflow writes in <c>Until</c>, for example <c>Shop.OrderPaid</c>.</param>
    void Add<TTrigger>(string kind) where TTrigger : class, IWorkflowWaitTrigger;
}
