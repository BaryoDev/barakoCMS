using barakoCMS.Models;

namespace barakoCMS.Features.Accounts.Aggregate;

/// <summary>
/// The aggregate spec of a saved query (<c>POST /api/queries</c>), run over every tenant of an
/// account. Grouping, measures, filters and range mean what they mean there.
/// </summary>
internal sealed class Request
{
    /// <summary>The account, from the route.</summary>
    public string Slug { get; set; } = string.Empty;

    /// <summary>A content type the account owns.</summary>
    public string ContentType { get; set; } = string.Empty;

    public List<QueryFilter>? Filters { get; set; }
    public List<QueryGroup>? GroupBy { get; set; }
    public List<QueryMeasure>? Measures { get; set; }
    public QueryRange? Range { get; set; }

    /// <summary>First day of the range, yyyy-MM-dd, as for a saved query's run.</summary>
    public string? From { get; set; }

    /// <summary>Last day of the range, yyyy-MM-dd.</summary>
    public string? To { get; set; }

    /// <summary>
    /// Handles of the tenants to read, when the account has more than
    /// <see cref="AccountAggregateRunner.MaxTenants"/>. Omit it to read every tenant of the account.
    /// </summary>
    public List<string>? Tenants { get; set; }
}

internal sealed class Response
{
    public string Account { get; init; } = string.Empty;
    public string ContentType { get; init; } = string.Empty;

    /// <summary>True when at least one tenant ran and every tenant asked for did. False when a tenant is listed as skipped or refused, the totals leave it out, or Notes is not empty.</summary>
    public bool Complete { get; init; }

    /// <summary>Every measure over the tenants that ran, ignoring the grouping.</summary>
    public Dictionary<string, object?> Totals { get; init; } = new();

    /// <summary>One row per group and tenant, or one per tenant when the spec groups on nothing. The tenant is on every row.</summary>
    public List<TenantRow> Rows { get; init; } = [];

    /// <summary>One entry per tenant asked for, whether it ran or not.</summary>
    public List<TenantResult> Tenants { get; init; } = [];

    /// <summary>Anything else that makes the totals incomplete, such as a total too large to report.</summary>
    public List<string> Notes { get; init; } = [];

    /// <summary>The most tenants one run reads.</summary>
    public int MaxTenants { get; init; }

    /// <summary>The most rows one tenant returns.</summary>
    public int MaxRowsPerTenant { get; init; }
}

internal sealed record TenantRow(string Tenant, Dictionary<string, object?> Values);

/// <summary>How one tenant went.</summary>
/// <param name="Tenant">The tenant's handle.</param>
/// <param name="Status"><c>ok</c>, <c>skipped</c> (not read, see Reason) or <c>refused</c> (the aggregate refused the spec for this tenant).</param>
/// <param name="Reason">Why the tenant was skipped or refused, or null when it ran.</param>
/// <param name="Groups">How many groups the tenant has.</param>
/// <param name="RowsOmitted">Groups past the per-tenant row bound. They are in the tenant's totals and not in Rows.</param>
/// <param name="Totals">Every measure over the tenant's whole set, ignoring the grouping.</param>
internal sealed record TenantResult(
    string Tenant, string Status, string? Reason, int Groups, int RowsOmitted, Dictionary<string, object?> Totals);
