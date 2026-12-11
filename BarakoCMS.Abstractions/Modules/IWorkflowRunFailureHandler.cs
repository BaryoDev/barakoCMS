using barakoCMS.Models;

namespace barakoCMS.Modules;

/// <summary>
/// What a handler is told when a run ends Failed or PartiallyFailed: the run as saved, and the role
/// its workflow names in <c>NotifyRoleOnFailure</c> (null when it names none).
/// </summary>
public sealed record WorkflowRunFailure(WorkflowRun Run, string? NotifyRole);

/// <summary>
/// Lets a module react when a workflow run fails, for example to tell the role the workflow names.
/// Core calls every registered handler once the failed outcome is saved. Core has no handler of its
/// own, so with none registered nothing happens beyond the run's own record.
/// </summary>
/// <remarks>
/// A handler resolves in the run's tenant scope, so it can take that tenant's <c>IDocumentSession</c>.
/// A handler that throws is logged and skipped; it cannot change the run or stop the next handler.
/// The same run can be reported again after a retry of the record, so a handler writes idempotently.
/// </remarks>
public interface IWorkflowRunFailureHandler
{
    Task OnRunFailedAsync(WorkflowRunFailure failure, CancellationToken ct);

    /// <summary>
    /// Whether the handler may run when the run that failed is a configuration test, which is a run in a scratch tenant.
    /// </summary>
    /// <remarks>
    /// False by default, and then the handler is not called in a test run: core logs one line that names the handler type
    /// and the run, and goes on with the next handler. Return true only when everything the handler does stays behind what
    /// a test run captures: the email and SMS services, the connector sender, the file store, an <c>HttpClient</c> made by
    /// <c>IHttpClientFactory</c>, or <see cref="barakoCMS.Core.Interfaces.IOutboundCapture"/>. A handler that opens a socket,
    /// builds its own <c>HttpClient</c> or calls a vendor SDK is not covered and must leave this false. A real tenant's
    /// failure reaches the handler whatever this says.
    /// </remarks>
    bool SafeInConfigTest => false;
}
