using barakoCMS.Features.Workflows;
using barakoCMS.Models;
using barakoCMS.Modules;

namespace Barako.Fixture.OldActionBoth;

// Two actions that implement both members, built against BarakoCMS.Abstractions 5.10.0. One
// declares ExecuteAsync as a public method, which is only an extra method once the interface drops
// it. The other implements it explicitly, which names a member the interface no longer has.
public sealed class OldActionBothModule : IBarakoModule
{
    public string Name => "OldActionBothFixture";
}

#pragma warning disable CS0618 // the member this fixture exists to implement
public sealed class PublicBothAction : IWorkflowAction
{
    public string Type => "PublicBoth";

    public Task ExecuteAsync(Dictionary<string, string> parameters, Content content, CancellationToken ct) =>
        Task.CompletedTask;

    public Task<WorkflowActionResult> RunAsync(Dictionary<string, string> parameters, Content content, CancellationToken ct) =>
        Task.FromResult(WorkflowActionResult.Success());
}

public sealed class ExplicitBothAction : IWorkflowAction
{
    public string Type => "ExplicitBoth";

    Task IWorkflowAction.ExecuteAsync(Dictionary<string, string> parameters, Content content, CancellationToken ct) =>
        Task.CompletedTask;

    public Task<WorkflowActionResult> RunAsync(Dictionary<string, string> parameters, Content content, CancellationToken ct) =>
        Task.FromResult(WorkflowActionResult.Success());
}
#pragma warning restore CS0618
