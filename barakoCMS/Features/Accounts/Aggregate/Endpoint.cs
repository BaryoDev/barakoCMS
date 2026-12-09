using barakoCMS.Features.Accounts.ContentTypes;
using barakoCMS.Infrastructure.Auth;
using barakoCMS.Infrastructure.Multitenancy;
using barakoCMS.Models;
using FastEndpoints;
using Marten;

namespace barakoCMS.Features.Accounts.Aggregate;

/// <summary>POST /api/accounts/{slug}/aggregate: one aggregate over every tenant of an account that shares a content type.</summary>
/// <remarks>
/// For a platform manager (<c>manage_tenants</c>) or a manager of the account. Anyone else is
/// refused with 403, and an account the caller does not manage answers 404, as the account's
/// content type routes do. The content type has to be one the account owns. The aggregate runs once
/// per tenant, in that tenant's own session, under what the caller may read in that tenant (see
/// <see cref="AccountAggregateRunner"/>), and the answer carries the tenant on every row. A tenant
/// that is not active, or where the caller reads nothing of the type, is listed with the reason and
/// left out of the totals. A caller signed in with an API key is refused with 403 whoever owns the key (the
/// key scope processor does it first, and the handler repeats it): a key is limited to its own tenant, and this route reads others. A run has a total time budget of
/// <see cref="AccountAggregateRunner.TotalBudget"/>, and a tenant not reached by then is skipped. An account with more than
/// <see cref="AccountAggregateRunner.MaxTenants"/> tenants answers 400 until the request names the
/// tenants to read, and a tenant returns at most <see cref="AccountAggregateRunner.MaxRowsPerTenant"/> rows.
/// </remarks>
internal sealed class Endpoint(
    IQuerySession session,
    IServiceProvider services,
    TenancyOptions tenancy) : Endpoint<Request, Response>
{
    public override void Configure()
    {
        Post("/api/accounts/{slug}/aggregate");
        Definition.ChecksCapability(SystemCapabilities.ManageTenants);
    }

    public override async Task HandleAsync(Request req, CancellationToken ct)
    {
        // An API key never gets this far today: ApiKeyScopeProcessor refuses every key on a route that is
        // not a content route and carries no RequiredCapability gate (this one declares ChecksCapability).
        // An owner key would otherwise act as its owner in every tenant, past the key's own tenant,
        // scopes and type limits, so the refusal is kept here in case that processor rule ever loosens.
        if (User.HasClaim("auth_method", "apikey"))
        {
            await Send.ForbiddenAsync(ct);
            return;
        }

        var account = await AccountOwnedTypes.ManagedAsync(
            HttpContext, session, req.Slug, () => Send.ForbiddenAsync(ct), () => Send.NotFoundAsync(ct), ct);
        if (account is null) return;

        var wanted = req.ContentType.Trim().ToLowerInvariant();
        var owned = await session.Query<AccountContentType>()
            .FirstOrDefaultAsync(t => t.AccountId == account.Id && t.Name.ToLowerInvariant() == wanted, ct);
        if (owned is null) ThrowError($"The account owns no content type named '{req.ContentType}'.", 404);

        var targets = await TargetsAsync(account, req.Tenants, ct);

        var spec = new QueryDefinition
        {
            ContentType = owned.Name,
            Filters = req.Filters ?? [],
            GroupBy = req.GroupBy,
            Measures = req.Measures,
            Range = req.Range,
        };

        var outcome = await new AccountAggregateRunner(services).RunAsync(spec, req.From, req.To, targets, User, ct);

        // A spec the aggregate refuses for every tenant is a bad request, not a set of bad tenants.
        var ran = outcome.Tenants.Where(t => t.Status != "skipped").ToList();
        var refusals = ran.Where(t => t.Status == "refused").Select(t => t.Reason).Distinct().ToList();
        if (ran.Count > 0 && ran.All(t => t.Status == "refused") && refusals.Count == 1)
            ThrowError(refusals[0]!, 400);

        await Send.OkAsync(new Response
        {
            Account = account.Slug,
            ContentType = owned.Name,
            Complete = outcome.Complete,
            Totals = outcome.Totals,
            Rows = outcome.Rows,
            Tenants = outcome.Tenants,
            Notes = outcome.Notes,
            MaxTenants = AccountAggregateRunner.MaxTenants,
            MaxRowsPerTenant = AccountAggregateRunner.MaxRowsPerTenant,
        }, ct);
    }

    /// <summary>The tenants of the account to read, by handle, each with the reason it is not read when it is not.</summary>
    private async Task<List<AggregateTarget>> TargetsAsync(TenantAccount account, List<string>? named, CancellationToken ct)
    {
        var stored = account.Id == TenantAccount.DefaultId
            ? await session.Query<Tenant>().Where(t => t.AccountId == null && t.Status != TenantStatus.Erased).ToListAsync(ct)
            : await session.Query<Tenant>().Where(t => t.AccountId == account.Id && t.Status != TenantStatus.Erased).ToListAsync(ct);
        var tenants = stored.ToDictionary(t => t.Slug, t => t, StringComparer.OrdinalIgnoreCase);

        // The default partition has no Tenant document in a single tenant deployment, and is not served in Multi.
        var withDefault = account.Id == TenantAccount.DefaultId && !tenancy.IsMulti && !tenants.ContainsKey(Tenant.DefaultSlug);

        List<string> handles;
        if (named is { Count: > 0 })
        {
            handles = named.Select(h => h.Trim().ToLowerInvariant()).Distinct(StringComparer.Ordinal).ToList();
        }
        else
        {
            handles = tenants.Keys.Select(k => k.ToLowerInvariant()).Order(StringComparer.Ordinal).ToList();
            if (withDefault) handles.Insert(0, Tenant.DefaultSlug);
            if (handles.Count > AccountAggregateRunner.MaxTenants)
            {
                ThrowError(
                    $"The account has {handles.Count} tenants and one aggregate reads at most {AccountAggregateRunner.MaxTenants}. "
                    + "Name the tenants to read in tenants.", 400);
            }
        }

        return handles.Select(h => Target(h, tenants, withDefault)).ToList();
    }

    private static AggregateTarget Target(string handle, Dictionary<string, Tenant> tenants, bool withDefault)
    {
        if (!tenants.TryGetValue(handle, out var tenant))
        {
            return handle == Tenant.DefaultSlug && withDefault
                ? new AggregateTarget(handle, null)
                : new AggregateTarget(handle, "This is not a tenant of the account.");
        }

        if (tenant.Erasure is not null)
            return new AggregateTarget(tenant.Slug, "The tenant is being erased.");

        return tenant.Status == TenantStatus.Active
            ? new AggregateTarget(tenant.Slug, null)
            : new AggregateTarget(tenant.Slug, $"The tenant is {tenant.Status.ToString().ToLowerInvariant()}.");
    }
}
