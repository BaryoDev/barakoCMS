using barakoCMS.Events;
using barakoCMS.Features.Tenants.TenantDocuments;
using barakoCMS.Infrastructure.Filters;
using barakoCMS.Models;
using FluentAssertions;
using Marten;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace BarakoCMS.Tests;

/// <summary>
/// The walker counts a tenant's rows in every table that holds them, and never another tenant's
/// (#897). Two tenants get different numbers of rows in each place, so a count that mixed them up, or
/// read the wrong key, comes out wrong for at least one of them.
/// </summary>
[Collection("Integration2")]
public class TenantDocumentWalkerTests : IAsyncLifetime
{
    private readonly IntegrationTestFixture _factory;
    private readonly List<string> _seeded = [];

    public TenantDocumentWalkerTests(IntegrationTestFixture factory) => _factory = factory;

    public ValueTask InitializeAsync() => ValueTask.CompletedTask;

    /// <summary>
    /// Removes the rows of the shared tables, which other classes of the collection read as a whole (a
    /// list of client errors, the audit log). The per tenant rows sit in partitions nobody else opens.
    /// </summary>
    public async ValueTask DisposeAsync()
    {
        var store = _factory.Services.GetRequiredService<IDocumentStore>();
        var schema = store.Options.DatabaseSchemaName;
        foreach (var slug in _seeded)
        {
            var prefix = IdempotencyKeyScope.TenantPrefix(slug);
            await using var session = store.LightweightSession();
            session.DeleteWhere<Role>(x => x.TenantSlug == slug);
            session.DeleteWhere<ApiKey>(x => x.TenantSlug == slug);
            session.DeleteWhere<AuditEvent>(x => x.TenantSlug == slug);
            session.DeleteWhere<Membership>(x => x.TenantSlug == slug);
            session.DeleteWhere<TenantSettings>(x => x.TenantSlug == slug);
            session.DeleteWhere<IdempotencyRecord>(x => x.Key.StartsWith(prefix));
            session.DeleteWhere<BarakoCMS.Diagnostics.ClientError>(x => x.Tenant == slug);
            session.DeleteWhere<BarakoCMS.ExternalAuth.ExternalRoleMap>(x => x.Id == slug);
            session.DeleteWhere<BarakoCMS.ExternalAuth.ExternalProviderSettings>(x => x.Id == slug);
            session.QueueSqlCommand($"delete from {schema}.{Counters} where tenant_id = ?", slug);
            await session.SaveChangesAsync();
        }
    }

    private const string Counters = "barako_number_counters";

    // The second slug opens with the first, which a filter that matched on a prefix of the slug would confuse.
    private sealed record Tenants(string A, string B, string Untouched)
    {
        public static Tenants New()
        {
            var id = Guid.NewGuid().ToString("N")[..10];
            return new Tenants($"walker-{id}", $"walker-{id}-b", $"walker-{id}-none");
        }
    }

    private static string Name<T>() => typeof(T).FullName!;

    private static Dictionary<string, long> ExpectedFor(int content, int redirects, int roles, int keys, int audits,
        int memberships, int roleMaps, int providerSettings, int idempotency, int clientErrors, int settings,
        int events, int counters) => new()
    {
        [Name<Content>()] = content,
        [Name<UrlRedirect>()] = redirects,
        [Name<Role>()] = roles,
        [Name<ApiKey>()] = keys,
        [Name<AuditEvent>()] = audits,
        [Name<Membership>()] = memberships,
        [Name<BarakoCMS.ExternalAuth.ExternalRoleMap>()] = roleMaps,
        [Name<BarakoCMS.ExternalAuth.ExternalProviderSettings>()] = providerSettings,
        [Name<IdempotencyRecord>()] = idempotency,
        [Name<BarakoCMS.Diagnostics.ClientError>()] = clientErrors,
        [Name<TenantSettings>()] = settings,
        ["events"] = events,
        [Counters] = counters,
    };

    private async Task SeedAsync(IDocumentStore store, string slug, Dictionary<string, long> rows, CancellationToken ct)
    {
        _seeded.Add(slug);

        // The tenant's own partition for what is stored per tenant; the default session for what is shared.
        await using (var perTenant = store.LightweightSession(slug))
        {
            for (var i = 0; i < rows[Name<Content>()]; i++)
            {
                perTenant.Store(new Content { Id = Guid.NewGuid(), ContentType = $"walker_{i}", Data = new() { ["v"] = slug } });
            }

            for (var i = 0; i < rows[Name<UrlRedirect>()]; i++)
            {
                perTenant.Store(new UrlRedirect { Id = Guid.NewGuid(), FromPath = $"/{slug}/{i}", ToPath = "/elsewhere" });
            }

            for (var i = 0; i < rows["events"]; i++)
            {
                var id = Guid.NewGuid();
                perTenant.Events.StartStream<Content>(id, new ContentCreated(
                    id, $"walker_{i}", new Dictionary<string, object> { ["v"] = slug },
                    ContentStatus.Draft, Guid.NewGuid(), null, SensitivityLevel.Public, DateTime.UtcNow));
            }

            await perTenant.SaveChangesAsync(ct);
        }

        await using var shared = store.LightweightSession();
        var schema = store.Options.DatabaseSchemaName;

        for (var i = 0; i < rows[Name<Role>()]; i++)
        {
            shared.Store(new Role { Id = Guid.NewGuid(), Name = $"walker-role-{slug}-{i}", TenantSlug = slug });
        }

        for (var i = 0; i < rows[Name<ApiKey>()]; i++)
        {
            shared.Store(new ApiKey { Name = $"walker-{i}", KeyHash = $"{slug}-{i}-{Guid.NewGuid():N}", TenantSlug = slug });
        }

        for (var i = 0; i < rows[Name<AuditEvent>()]; i++)
        {
            shared.Store(new AuditEvent { Action = "walker.seeded", TenantSlug = slug });
        }

        for (var i = 0; i < rows[Name<Membership>()]; i++)
        {
            shared.Store(new Membership { Id = Guid.NewGuid(), UserId = Guid.NewGuid(), TenantSlug = slug });
        }

        if (rows[Name<BarakoCMS.ExternalAuth.ExternalRoleMap>()] > 0)
        {
            shared.Store(new BarakoCMS.ExternalAuth.ExternalRoleMap { Id = slug, Claim = "groups" });
        }

        if (rows[Name<BarakoCMS.ExternalAuth.ExternalProviderSettings>()] > 0)
        {
            shared.Store(new BarakoCMS.ExternalAuth.ExternalProviderSettings { Id = slug, Providers = ["oauth:google"] });
        }

        for (var i = 0; i < rows[Name<IdempotencyRecord>()]; i++)
        {
            shared.Store(new IdempotencyRecord { Key = $"{IdempotencyKeyScope.TenantPrefix(slug)}anon\u001f{Guid.NewGuid():N}" });
        }

        for (var i = 0; i < rows[Name<BarakoCMS.Diagnostics.ClientError>()]; i++)
        {
            shared.Store(new BarakoCMS.Diagnostics.ClientError { Fingerprint = $"{slug}-{i}", Message = "seeded", Tenant = slug });
        }

        if (rows[Name<TenantSettings>()] > 0)
        {
            shared.Store(new TenantSettings { Id = TenantSettings.IdForTenant(slug), TenantSlug = slug });
        }

        for (var i = 0; i < rows[Counters]; i++)
        {
            shared.QueueSqlCommand(
                $"insert into {schema}.{Counters} (tenant_id, series, period, last_value) values (?, ?, ?, 1)",
                slug, $"walker-{i}", "all");
        }

        await shared.SaveChangesAsync(ct);
    }

    private static void ShouldHold(TenantDocumentCounts counted, Dictionary<string, long> expected)
    {
        counted.Counts.Should().NotBeEmpty();
        foreach (var (name, rows) in expected)
        {
            counted.Counts.Should().ContainSingle(c => c.Name == name, $"{name} is one source").Which.Rows.Should().Be(rows,
                $"{counted.Tenant} has {rows} rows of {name}, and only its own");
        }
    }

    [Fact]
    public async Task Counts_match_each_tenants_rows_in_every_kind_of_table_and_never_include_the_others()
    {
        var ct = TestContext.Current.CancellationToken;
        var store = _factory.Services.GetRequiredService<IDocumentStore>();
        var walker = _factory.Services.GetRequiredService<TenantDocumentWalker>();
        var slugs = Tenants.New();

        //                                content, redirects, roles, keys, audits, memberships, roleMaps, providers, idempotency, errors, settings, events, counters
        var a = ExpectedFor(3, 2, 2, 2, 3, 1, 1, 0, 2, 1, 1, 2, 2);
        var b = ExpectedFor(1, 1, 1, 1, 2, 2, 0, 1, 1, 2, 0, 1, 1);
        await SeedAsync(store, slugs.A, a, ct);
        await SeedAsync(store, slugs.B, b, ct);

        var countedA = await walker.CountAsync(slugs.A, ct);
        var countedB = await walker.CountAsync(slugs.B, ct);

        ShouldHold(countedA, a);
        ShouldHold(countedB, b);
        countedA.Total.Should().BeGreaterThanOrEqualTo(a.Values.Sum());
        countedA.Unregistered.Should().BeEmpty();
    }

    [Fact]
    public async Task A_tenant_with_no_rows_counts_zero_in_every_source_even_beside_busy_ones()
    {
        var ct = TestContext.Current.CancellationToken;
        var store = _factory.Services.GetRequiredService<IDocumentStore>();
        var walker = _factory.Services.GetRequiredService<TenantDocumentWalker>();
        var slugs = Tenants.New();
        await SeedAsync(store, slugs.A, ExpectedFor(2, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1), ct);
        await SeedAsync(store, slugs.B, ExpectedFor(1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1), ct);

        var counted = await walker.CountAsync(slugs.Untouched, ct);

        counted.Counts.Should().HaveCountGreaterThan(30, "every source is asked, not only the ones that were seeded");
        counted.Counts.Where(c => c.Rows != 0).Select(c => $"{c.Name}={c.Rows}").Should().BeEmpty(
            "nothing was written for this tenant, and a count that included a neighbour's rows would show here");
        counted.Total.Should().Be(0);
    }

    [Fact]
    public async Task The_default_tenant_is_counted_from_the_default_partition()
    {
        var ct = TestContext.Current.CancellationToken;
        var store = _factory.Services.GetRequiredService<IDocumentStore>();
        var walker = _factory.Services.GetRequiredService<TenantDocumentWalker>();
        await using (var session = store.LightweightSession())
        {
            for (var i = 0; i < 2; i++)
            {
                session.Store(new Content { Id = Guid.NewGuid(), ContentType = $"walker_default_{i}" });
            }

            await session.SaveChangesAsync(ct);
        }

        var counted = await walker.CountAsync("default", ct);

        counted.Counts.Single(c => c.Name == Name<Content>()).Rows.Should().BeGreaterThanOrEqualTo(2,
            "the default tenant's rows sit in Marten's default partition, not in one named default");
    }

    [Fact]
    public async Task A_blank_tenant_is_refused()
    {
        var walker = _factory.Services.GetRequiredService<TenantDocumentWalker>();

        var act = async () => await walker.CountAsync(" ", TestContext.Current.CancellationToken);

        await act.Should().ThrowAsync<ArgumentException>();
    }

    [Fact]
    public void The_list_names_each_source_once_with_how_it_is_keyed()
    {
        var walker = _factory.Services.GetRequiredService<TenantDocumentWalker>();

        var sources = walker.Inventory().Sources;

        walker.Inventory().Unregistered.Select(t => t.FullName).Should().BeEmpty(
            "every module this host maps went through the host's registry, so none of its documents is undecided");
        walker.Inventory().Declarations.Should().Contain(d => d.DocumentType == typeof(BarakoCMS.ExternalAuth.ExternalRoleMap));
        sources.Select(s => s.Name).Should().OnlyHaveUniqueItems();
        sources.Single(s => s.Name == Name<ApiKey>()).KeyedBy.Should().Be(nameof(ApiKey.TenantSlug));
        sources.Single(s => s.Name == Name<Content>()).Key.Should().Be(TenantKey.Conjoined);
        sources.Single(s => s.Name == Name<BarakoCMS.ExternalAuth.ExternalRoleMap>()).KeyedBy.Should().Be("Id");
    }
}
