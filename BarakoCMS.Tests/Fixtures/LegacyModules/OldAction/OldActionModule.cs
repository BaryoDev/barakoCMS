using barakoCMS.Features.Workflows;
using barakoCMS.Models;
using barakoCMS.Modules;

namespace Barako.Fixture.OldAction;

// A module as a third party built it against BarakoCMS.Abstractions 5.10.0: its workflow action
// implements only ExecuteAsync and leans on the default RunAsync that forwarded to it. The module
// type itself loads. The action does not, once IWorkflowAction has no ExecuteAsync and RunAsync has
// no default.
public sealed class OldActionFixtureModule : IBarakoModule
{
    public string Name => "OldActionFixture";
}

public sealed class OldShapeAction : IWorkflowAction
{
    public string Type => "OldShape";

#pragma warning disable CS0618 // the member this fixture exists to implement
    public Task ExecuteAsync(Dictionary<string, string> parameters, Content content, CancellationToken ct) =>
        Task.CompletedTask;
#pragma warning restore CS0618
}
