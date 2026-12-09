using System.Globalization;
using System.Security.Claims;
using barakoCMS.Core.Interfaces;
using barakoCMS.Features.Queries.Run;
using barakoCMS.Infrastructure.Auth;
using barakoCMS.Infrastructure.Multitenancy;
using barakoCMS.Infrastructure.Services;
using barakoCMS.Models;
using Marten;
using Microsoft.Extensions.DependencyInjection;

namespace barakoCMS.Features.Accounts.Aggregate;

/// <summary>A tenant to read, or the reason it is not read.</summary>
internal sealed record AggregateTarget(string Tenant, string? SkipReason);

internal sealed record AggregateOutcome(
    List<TenantRow> Rows, List<TenantResult> Tenants, Dictionary<string, object?> Totals, bool Complete, List<string> Notes);

/// <summary>
/// Runs one aggregate over each tenant of an account and adds the figures up.
/// </summary>
/// <remarks>
/// Each tenant is read by <see cref="AggregateQuery"/>, the code a single tenant's saved aggregate
/// runs, in a scope bound to that tenant: its own query session (so <c>Tenancy:DatabaseEnforcement</c>
/// narrows the read to that tenant's rows), its own permission resolver and its own sensitivity
/// service. The caller is judged in each tenant by the roles they hold there, so a field they may not
/// read, a row their Read rules hide and a sensitivity they may not see are left out of that tenant's
/// figures exactly as in a one tenant run. Tenants are read one after another, never in parallel, so a
/// run holds one session at a time, and the whole run shares one time budget: a tenant not reached when
/// it runs out is skipped, so a run of many slow tenants cannot hold the request open for long.
/// </remarks>
internal sealed class AccountAggregateRunner(IServiceProvider services, TimeSpan? budget = null)
{
    /// <summary>The time one run may take in all, however many tenants it reads.</summary>
    public static readonly TimeSpan TotalBudget = TimeSpan.FromSeconds(60);

    internal const string OutOfTime = "The run's time budget ran out before this tenant was read.";
    internal const string ZoneRefusal = "The tenant's site time zone setting cannot be used to tell days apart.";

    /// <summary>The most tenants one run reads.</summary>
    public const int MaxTenants = 50;

    /// <summary>The most rows (groups) one tenant returns. A tenant with more keeps its totals and says how many rows it left out.</summary>
    public const int MaxRowsPerTenant = 200;

    public async Task<AggregateOutcome> RunAsync(
        QueryDefinition spec, string? from, string? to, IReadOnlyList<AggregateTarget> targets,
        ClaimsPrincipal caller, CancellationToken ct)
    {
        var (prepared, weights) = WithWeights(spec);
        var hiddenMeasures = prepared.Measures!.Count - (spec.Measures?.Count ?? 0);
        using var clock = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var limit = budget ?? TotalBudget;
        // CancelAfter with nothing left still fires on a timer, so a spent budget is cancelled here.
        if (limit <= TimeSpan.Zero) clock.Cancel();
        else clock.CancelAfter(limit);
        var rows = new List<TenantRow>();
        var results = new List<TenantResult>();
        var ran = new List<Dictionary<string, object?>>();
        var hidden = weights.Values.ToHashSet(StringComparer.Ordinal);

        foreach (var target in targets)
        {
            if (target.SkipReason is not null)
            {
                results.Add(Left(target.Tenant, "skipped", target.SkipReason));
                continue;
            }

            if (clock.IsCancellationRequested)
            {
                results.Add(Left(target.Tenant, "skipped", OutOfTime));
                continue;
            }

            var (result, refusal) = await ReadAsync(prepared, hiddenMeasures, from, to, target.Tenant, caller, clock.Token);
            ct.ThrowIfCancellationRequested();
            if (clock.IsCancellationRequested && result is null && refusal?.Status != "skipped")
            {
                // What the budget cut off is not a verdict on the tenant, whatever the cancelled read reported.
                results.Add(Left(target.Tenant, "skipped", OutOfTime));
                continue;
            }

            if (result is null)
            {
                results.Add(Left(target.Tenant, refusal!.Value.Status, refusal.Value.Reason));
                continue;
            }

            ran.Add(result.Totals);
            var kept = result.Rows.Take(MaxRowsPerTenant).ToList();
            foreach (var row in kept)
                rows.Add(new TenantRow(target.Tenant, Without(row, hidden)));

            results.Add(new TenantResult(
                target.Tenant, "ok", null, result.Rows.Count, result.Rows.Count - kept.Count, Without(result.Totals, hidden)));
        }

        var notes = new List<string>();
        var totals = Merge(spec, weights, ran, notes);
        return new AggregateOutcome(rows, results, totals, results.Count > 0 && results.All(r => r.Status == "ok") && notes.Count == 0, notes);
    }

    private async Task<(AggregateResult? Result, (string Status, string Reason)? Refusal)> ReadAsync(
        QueryDefinition spec, int hiddenMeasures, string? from, string? to, string tenant, ClaimsPrincipal caller, CancellationToken ct)
    {
        using var scope = services.CreateScopeForTenant(tenant);
        var sp = scope.ServiceProvider;
        var session = sp.GetRequiredService<IQuerySession>();
        var permissions = sp.GetRequiredService<IPermissionResolver>();

        var user = await ActingCaller.LoadAsync(session, caller, ct);
        if (user is null)
            return (null, ("skipped", "The caller is not a user this tenant can resolve."));

        // A caller with no role that reads the type here gets no rows. Say so, rather than report
        // a tenant of zeros that looks like a tenant with no entries.
        if ((await permissions.ReadPredicateAsync(user, spec.ContentType, ct)).Sql == ReadPredicate.Nothing.Sql)
            return (null, ("skipped", $"The caller holds no role in this tenant that reads '{spec.ContentType}'."));

        AggregateResult result;
        try
        {
            result = await new AggregateQuery(session, permissions, sp.GetRequiredService<ISensitivityService>())
                .RunAsync(spec, caller, from, to, execute: true, ct, hiddenMeasures);
        }
        catch (Exception) when (ct.IsCancellationRequested)
        {
            return (null, ("refused", "The read was cancelled."));
        }

        // A tenant's own settings are not for another tenant's manager to read in a refusal.
        return result.Ok ? (result, null) : (null, ("refused", result.FromTenantSetting ? ZoneRefusal : result.Refusal!));
    }

    private static TenantResult Left(string tenant, string status, string reason) =>
        new(tenant, status, reason, 0, 0, new Dictionary<string, object?>());

    private static Dictionary<string, object?> Without(Dictionary<string, object?> row, HashSet<string> hidden) =>
        row.Where(p => !hidden.Contains(p.Key)).ToDictionary(p => p.Key, p => p.Value, StringComparer.Ordinal);

    /// <summary>
    /// An average of averages is wrong when tenants hold different numbers of values, so each average
    /// is read with a count of the values behind it, under a name the caller did not use.
    /// </summary>
    private static (QueryDefinition Spec, Dictionary<string, string> Weights) WithWeights(QueryDefinition spec)
    {
        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var m in spec.Measures ?? []) used.Add(m?.As ?? string.Empty);
        foreach (var g in spec.GroupBy ?? []) used.Add(g?.Field ?? string.Empty);

        var measures = (spec.Measures ?? []).ToList();
        var weights = new Dictionary<string, string>(StringComparer.Ordinal);
        var byInput = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var m in (spec.Measures ?? []).Where(m => m is not null && IsAverage(m) && !string.IsNullOrWhiteSpace(m.As)))
        {
            var input = $"{m.Via}\u001f{m.Field}";
            if (!byInput.TryGetValue(input, out var alias))
            {
                var n = 0;
                while (!used.Add($"w{n}")) n++;
                alias = $"w{n}";
                byInput[input] = alias;
                measures.Add(new QueryMeasure { Fn = "count", Field = m.Field, Via = m.Via, As = alias });
            }

            weights[m.As] = alias;
        }

        var prepared = new QueryDefinition
        {
            ContentType = spec.ContentType,
            Filters = spec.Filters,
            Range = spec.Range,
            GroupBy = spec.GroupBy,
            Measures = measures,
        };
        return (prepared, weights);
    }

    private static bool IsAverage(QueryMeasure m) =>
        string.Equals(m.Fn?.Trim(), "avg", StringComparison.OrdinalIgnoreCase);

    /// <summary>The account's figure for each measure, over the tenants that ran: sums and counts add, min and max compare, an average is weighted by its count.</summary>
    private static Dictionary<string, object?> Merge(
        QueryDefinition spec, Dictionary<string, string> weights, List<Dictionary<string, object?>> ran, List<string> notes)
    {
        var totals = new Dictionary<string, object?>(StringComparer.Ordinal);
        foreach (var measure in spec.Measures ?? [])
        {
            if (measure is null || string.IsNullOrWhiteSpace(measure.As)) continue;

            var values = ran.Select(t => (Value: Number(t, measure.As), Weight: weights.TryGetValue(measure.As, out var w) ? Number(t, w) : null))
                .Where(v => v.Value is not null).ToList();
            if (values.Count == 0)
            {
                totals[measure.As] = null;
                continue;
            }

            var (combined, overflowed) = Combine(measure.Fn?.Trim().ToLowerInvariant(), values);
            totals[measure.As] = combined;
            if (overflowed)
                notes.Add($"The total of '{measure.As}' is too large to report, so it is left empty.");
        }

        return totals;
    }

    private static (decimal? Value, bool Overflowed) Combine(string? fn, List<(decimal? Value, decimal? Weight)> values)
    {
        try
        {
            switch (fn)
            {
                case "min": return (values.Min(v => v.Value), false);
                case "max": return (values.Max(v => v.Value), false);
                case "avg":
                    var n = values.Sum(v => v.Weight ?? 0m);
                    return (n == 0m ? null : values.Sum(v => v.Value!.Value * (v.Weight ?? 0m)) / n, false);
                default: return (values.Sum(v => v.Value!.Value), false);
            }
        }
        catch (OverflowException)
        {
            return (null, true);
        }
    }

    private static decimal? Number(Dictionary<string, object?> row, string key) =>
        row.TryGetValue(key, out var v) && v is not null ? Convert.ToDecimal(v, CultureInfo.InvariantCulture) : null;
}
