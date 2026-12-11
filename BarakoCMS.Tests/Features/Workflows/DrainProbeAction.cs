using System.Collections.Concurrent;
using barakoCMS.Models;

namespace BarakoCMS.Tests.Features.Workflows;

/// <summary>
/// An action for the drain tests: it counts its runs by idempotency key, honours the key, and can hold, fail or
/// queue another run while it runs.
/// </summary>
/// <remarks>
/// <c>Mode</c> is <c>ok</c> or <c>fail</c> (a retryable failure). A hook is keyed by the run's id and is given the
/// token the runner gave the action, so a test can cancel the drain from inside an attempt or hold the attempt
/// under its lease. Registered on <see cref="IntegrationTestFixture"/> for the same reason as
/// <see cref="CountingRunnerAction"/>: any runner of the host can claim the attempt.
/// </remarks>
internal sealed class DrainProbeAction : barakoCMS.Features.Workflows.IWorkflowAction
{
    public const string ActionType = "DrainProbe";

    public static readonly ConcurrentDictionary<string, int> RunsByKey = new();

    public static readonly ConcurrentDictionary<string, Func<CancellationToken, Task>> Hooks = new();

    public string Type => ActionType;

    public bool HonoursIdempotencyKey => true;

    /// <summary>It sends nothing, so a scratch tenant runs it. Without this the gate skips every step the drain claims.</summary>
    public bool SafeInConfigTest => true;

    public static int TimesRun(string idempotencyKey) => RunsByKey.GetValueOrDefault(idempotencyKey);

    public async Task<barakoCMS.Features.Workflows.WorkflowActionResult> RunAsync(
        Dictionary<string, string> parameters, Content content, CancellationToken ct)
    {
        RunsByKey.AddOrUpdate(parameters.GetValueOrDefault("IdempotencyKey") ?? string.Empty, 1, (_, runs) => runs + 1);

        if (Hooks.TryGetValue(parameters.GetValueOrDefault("RunId") ?? string.Empty, out var hook))
        {
            await hook(ct);
        }

        return parameters.GetValueOrDefault("Mode") == "fail"
            ? barakoCMS.Features.Workflows.WorkflowActionResult.Failure("the provider answered 503")
            : barakoCMS.Features.Workflows.WorkflowActionResult.Success();
    }
}
