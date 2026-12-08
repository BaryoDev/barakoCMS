using barakoCMS.Features.Workflows;
using barakoCMS.Models;
using barakoCMS.Modules;

namespace Barako.Fixture.OldAction;

// A module as a third party built it against BarakoCMS.Abstractions 5.10.0. The module type
// loads. Its two workflow actions do not, once IWorkflowAction has no ExecuteAsync and RunAsync
// with parameters has no default: one implements only ExecuteAsync and leans on the default that
// forwarded to it, the other adds the RunAsync overload that takes a context and nothing else.
public sealed class OldActionFixtureModule : IBarakoModule
{
    public string Name => "OldActionFixture";

    public void ConfigureWorkflowActions(IModuleWorkflowActions actions) =>
        actions.Add<OldShapeAction>("OldActionFixture.Old");
}

#pragma warning disable CS0618 // the member this fixture exists to implement
public sealed class OldShapeAction : IWorkflowAction
{
    public string Type => "OldShape";

    public Task ExecuteAsync(Dictionary<string, string> parameters, Content content, CancellationToken ct) =>
        Task.CompletedTask;
}

public sealed class ContextOnlyAction : IWorkflowAction
{
    public string Type => "ContextOnly";

    public Task ExecuteAsync(Dictionary<string, string> parameters, Content content, CancellationToken ct) =>
        Task.CompletedTask;

    public Task<WorkflowActionResult> RunAsync(WorkflowContext context, CancellationToken ct) =>
        Task.FromResult(WorkflowActionResult.Success());
}
#pragma warning restore CS0618
