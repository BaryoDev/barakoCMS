using System.Diagnostics;
using Microsoft.Extensions.Logging;

namespace barakoCMS.Infrastructure.Multitenancy;

/// <summary>
/// The warnings of one job whose <see cref="TenantPartitions.NarrowToDueAsync"/> fails: on the first
/// failure in a row, then at most every <see cref="WarnEvery"/>.
/// </summary>
/// <remarks>
/// The query is tried again on every pass, so one stored value that does not cast would otherwise write
/// the same line for as long as it stays. No exception is logged: the type says which kind of failure it
/// is, and a message can quote the stored value.
/// </remarks>
internal sealed class NarrowingFailures(ILogger logger)
{
    internal static readonly TimeSpan WarnEvery = TimeSpan.FromMinutes(5);

    private int _failures;
    private long _warnedAt;

    public void Succeeded() => _failures = 0;

    public void Note(Exception failure)
    {
        _failures++;

        if (_failures > 1 && Stopwatch.GetElapsedTime(_warnedAt) < WarnEvery) return;

        _warnedAt = Stopwatch.GetTimestamp();
        logger.LogWarning(
            "Narrowing the tenants to those with work due failed ({Reason}), {Failures} time(s) in a row. "
          + "Every listed tenant is visited until it succeeds",
            failure.GetType().Name, _failures);
    }
}
