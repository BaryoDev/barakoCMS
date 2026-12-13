using Prometheus;

namespace barakoCMS.Infrastructure.Multitenancy;

/// <summary>What the scratch tenant ledger publishes on <c>/metrics</c>.</summary>
/// <remarks>
/// Two numbers for the whole deployment and no label, so a scratch tenant never makes a series. Both are as of the last
/// janitor pass, which runs when the host starts and then every <c>Config:Tests:JanitorSeconds</c>. One instance per host,
/// built from the host's metric factory and handed out by DI.
/// </remarks>
internal sealed class ScratchMetrics
{
    public ScratchMetrics(CollectorRegistry registry) : this(Prometheus.Metrics.WithCustomRegistry(registry))
    {
    }

    public ScratchMetrics(IMetricFactory factory)
    {
        Runs = factory.CreateGauge(
            "barakocms_scratch_runs",
            "Scratch tenant runs in the ledger, running or waiting to be cleaned, as of the last janitor pass.",
            new GaugeConfiguration { SuppressInitialValue = true });

        Stuck = factory.CreateGauge(
            "barakocms_scratch_runs_stuck",
            "Scratch tenant runs the janitor has failed to clean for Config:Tests:StuckAfterPasses passes or more, as of the last janitor pass. They no longer count toward admission and are still tried.",
            new GaugeConfiguration { SuppressInitialValue = true });
    }

    public Gauge Runs { get; }

    public Gauge Stuck { get; }

    /// <param name="ledger">The failed passes of each row of the ledger.</param>
    /// <param name="stuckAfter">The failed passes at which a row is stuck.</param>
    public void Measured(IReadOnlyCollection<int> ledger, int stuckAfter)
    {
        Runs.Set(ledger.Count);
        Stuck.Set(ledger.Count(failed => failed >= stuckAfter));
    }
}
