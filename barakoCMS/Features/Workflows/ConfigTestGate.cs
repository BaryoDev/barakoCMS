using barakoCMS.Core.Interfaces;

namespace barakoCMS.Features.Workflows;

/// <summary>
/// Decides whether an action runs in a configuration test, which is a workflow run in a scratch tenant, and what a step
/// that does not run says.
/// </summary>
/// <remarks>
/// An action runs unless its scope is a scratch tenant's and the action does not say
/// <see cref="IWorkflowAction.SafeInConfigTest"/>. Whether the scope is a scratch tenant's is what
/// <see cref="IOutboundCapture.Active"/> says, which also covers a scope whose tenant could not be read. A real tenant's
/// scope is never refused, whatever the action says.
/// </remarks>
internal static class ConfigTestGate
{
    /// <summary>Why the step is not run, or null when the action runs.</summary>
    /// <param name="scope">The scope the action was built in.</param>
    /// <param name="action">The action the step names.</param>
    public static string? SkipReason(IServiceProvider scope, IWorkflowAction action) =>
        action.SafeInConfigTest || !InTest(scope)
            ? null
            : $"The {action.Type} action does not say it is safe in a configuration test, so the step was not run.";

    /// <summary>Whether the scope is a configuration test's.</summary>
    public static bool InTest(IServiceProvider scope) => scope.GetService(typeof(IOutboundCapture)) is IOutboundCapture { Active: true };
}
