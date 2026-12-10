namespace BarakoCMS.Service.Conformance;

/// <summary>
/// Runs the checks against a service that receives barakoCMS <c>Publish</c> messages. Each check sends
/// the service deliveries the way a Publish step does, reads the replies the way barakoCMS does, and
/// looks at what the service wrote to the <see cref="FakeBarako"/> in the options.
/// </summary>
/// <remarks>
/// The checks run one after another, each on a fresh message id, with the fake barakoCMS cleared first.
/// A check's failure says what was sent and what the service answered. Run one check at a time to get
/// one row per check from a test framework: see <see cref="CheckIds"/>.
/// </remarks>
public static class ServiceConformance
{
    /// <summary>The ids of the checks, in the order they run.</summary>
    public static IReadOnlyList<string> CheckIds { get; } = CheckList.All.Select(c => c.Id).ToList();

    /// <param name="service">A client for the service. Its base address and handler are used as they are.</param>
    /// <param name="options">What the service verifies with, and the fake barakoCMS it writes to.</param>
    /// <param name="only">Check ids to run. Null runs every check.</param>
    /// <param name="cancellationToken">Stops the run. A check that had not finished is not reported.</param>
    public static async Task<ConformanceReport> RunAsync(
        HttpClient service, ConformanceOptions options, IReadOnlyCollection<string>? only = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(service);
        ArgumentNullException.ThrowIfNull(options);
        Validate(options, only);

        var results = new List<CheckResult>();
        foreach (var check in CheckList.All)
        {
            if (only is not null && !only.Contains(check.Id))
            {
                continue;
            }
            results.Add(await RunOneAsync(check, service, options, cancellationToken));
        }

        return new ConformanceReport(results);
    }

    private static async Task<CheckResult> RunOneAsync(Check check, HttpClient service, ConformanceOptions options, CancellationToken ct)
    {
        if (options.Skip.TryGetValue(check.Id, out var reason))
        {
            return new CheckResult(check.Id, false, true, reason);
        }
        if (check.SkipReason(options) is { } cannot)
        {
            return new CheckResult(check.Id, false, true, cannot);
        }

        options.Sink.Reset();
        try
        {
            var failure = await check.RunAsync(new Run(service, options, ct));
            return failure is null ? new CheckResult(check.Id, true, false, "Passed.") : new CheckResult(check.Id, false, false, failure);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return new CheckResult(check.Id, false, false, "The check was cancelled before it finished.");
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            return new CheckResult(check.Id, false, false, $"The check could not finish: {error.GetType().Name}: {error.Message}");
        }
    }

    private static void Validate(ConformanceOptions options, IReadOnlyCollection<string>? only)
    {
        if (string.IsNullOrWhiteSpace(options.Secret))
        {
            throw new ArgumentException("Secret is not set.", nameof(options));
        }
        if (string.IsNullOrWhiteSpace(options.MessageType))
        {
            throw new ArgumentException("MessageType is not set.", nameof(options));
        }
        if (string.IsNullOrWhiteSpace(options.Tenant))
        {
            throw new ArgumentException("Tenant is not set.", nameof(options));
        }
        if (!options.Path.StartsWith('/'))
        {
            throw new ArgumentException("Path has to start with a slash, for example /messages.", nameof(options));
        }
        if (options.Payload.Count == 0)
        {
            throw new ArgumentException("Payload is empty. Give it a payload the service's handler accepts.", nameof(options));
        }
        if (options.Tolerance < TimeSpan.FromSeconds(2))
        {
            throw new ArgumentException("Tolerance has to be at least two seconds.", nameof(options));
        }
        if (options.AttemptTimeout <= TimeSpan.Zero)
        {
            throw new ArgumentException("AttemptTimeout has to be above zero.", nameof(options));
        }
        if (options.OversizeBytes is <= 0)
        {
            throw new ArgumentException("OversizeBytes has to be above zero, or null to skip the check.", nameof(options));
        }

        var unknown = options.Skip.Keys.Concat(only ?? []).Where(id => !CheckIds.Contains(id)).ToList();
        if (unknown.Count > 0)
        {
            throw new ArgumentException($"No check is named {string.Join(", ", unknown)}. The checks are: {string.Join(", ", CheckIds)}.", nameof(options));
        }
    }
}
