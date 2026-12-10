using System.Text;

namespace BarakoCMS.Service.Conformance;

/// <summary>How one check ended. <see cref="Detail"/> says what the service did wrong, or why the check was skipped.</summary>
public sealed record CheckResult(string Id, bool Passed, bool Skipped, string Detail);

/// <summary>What <see cref="ServiceConformance.RunAsync"/> found.</summary>
public sealed class ConformanceReport
{
    internal ConformanceReport(IReadOnlyList<CheckResult> results) => Results = results;

    public IReadOnlyList<CheckResult> Results { get; }

    /// <summary>True when at least one check ran and every check passed or was skipped on purpose.</summary>
    public bool Passed => Results.Count > 0 && Results.All(r => r.Passed || r.Skipped);

    /// <summary>Throws <see cref="ConformanceFailedException"/> naming each failed check, what was sent and the status seen.</summary>
    public void AssertPassed()
    {
        if (Passed)
        {
            return;
        }

        var text = new StringBuilder();
        if (Results.Count == 0)
        {
            text.Append("No conformance check ran, so nothing was proved.");
        }
        else
        {
            var failed = Results.Where(r => !r.Passed && !r.Skipped).ToList();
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
