using System.Text;

namespace BarakoCMS.Service.Conformance;

/// <summary>How one check ended. <see cref="Detail"/> says what the service did wrong, or why the check was skipped.</summary>
public sealed record CheckResult(string Id, bool Passed, bool Skipped, string Detail);

/// <summary>What <see cref="ServiceConformance.RunAsync"/> found.</summary>
public sealed class ConformanceReport
{
    internal ConformanceReport(IReadOnlyList<CheckResult> results) => Results = results;

    public IReadOnlyList<CheckResult> Results { get; }

    /// <summary>True when at least one check passed and no check failed. A skipped check neither passes nor fails, so a run of only skipped checks proved nothing and is not a pass.</summary>
    public bool Passed => Results.Any(r => r.Passed) && Results.All(r => r.Passed || r.Skipped);

    /// <summary>Throws <see cref="ConformanceFailedException"/> naming each failed check, what was sent and the status seen.</summary>
    public void AssertPassed()
    {
        if (Passed)
        {
            return;
        }

        var text = new StringBuilder();
        var failed = Results.Where(r => !r.Passed && !r.Skipped).ToList();
        if (failed.Count == 0)
        {
            text.Append("No conformance check ran, so nothing was proved.");
            foreach (var skipped in Results.Where(r => r.Skipped))
            {
                text.AppendLine().Append("  ").Append(skipped.Id).Append(" was skipped: ").Append(skipped.Detail);
            }
        }
        else
        {
            text.Append("The service failed ").Append(failed.Count).Append(" of ").Append(Results.Count).Append(" conformance checks:");
            foreach (var result in failed)
            {
                text.AppendLine().Append("  ").Append(result.Id).Append(": ").Append(result.Detail);
            }
        }

        throw new ConformanceFailedException(text.ToString());
    }
}

/// <summary>Thrown by <see cref="ConformanceReport.AssertPassed"/>. The message lists the failed checks.</summary>
public sealed class ConformanceFailedException(string message) : Exception(message);
