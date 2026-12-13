using barakoCMS.Events;
using barakoCMS.Features.Tenants.TenantDocuments;
using barakoCMS.Features.Workflows;
using barakoCMS.Infrastructure.Multitenancy;
using barakoCMS.Infrastructure.Services;
using barakoCMS.Models;
using FluentAssertions;
using Marten;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;

namespace BarakoCMS.Tests.Features.Tenants;

/// <summary>
/// Rows under one slug in each kind of place a scratch run can write: per tenant documents, an event stream, a
/// projection floor and the shared tables keyed by slug. The walker's count is the proof, before and after.
/// </summary>
internal static class ScratchSeed
{
    private const string FloorTable = "mt_event_projection_floors";

    /// <summary>Writes <paramref name="scale"/> rows in each place under <paramref name="slug"/>, through sessions that name it.</summary>
    public static async Task WriteAsync(IDocumentStore store, string slug, int scale, CancellationToken ct)
    {
        await using (var perTenant = store.LightweightSession(slug))
        {
            for (var i = 0; i < scale; i++)
            {
                var stream = Guid.NewGuid();
                perTenant.Store(new Content { Id = Guid.NewGuid(), ContentType = $"scratch_{i}", Data = new() { ["v"] = "scratch-seed" } });
                perTenant.Store(new UrlRedirect { Id = Guid.NewGuid(), FromPath = $"/{slug}/{i}", ToPath = "/elsewhere" });
                perTenant.Events.StartStream<Content>(stream, new ContentCreated(
                    stream, $"scratch_{i}", new Dictionary<string, object> { ["v"] = "scratch-seed" },
                    ContentStatus.Draft, Guid.NewGuid(), null, SensitivityLevel.Public, DateTime.UtcNow));
                perTenant.Store(new WorkflowDefinition { Id = Guid.NewGuid(), Name = $"scratch-flow-{i}", TriggerContentType = $"scratch_{i}", TriggerEvent = "Created" });
                perTenant.Store(new barakoCMS.Features.Config.TestCases.ConfigTestCase { Id = Guid.NewGuid(), Key = $"scratch-case-{i}" });
            }

            await perTenant.SaveChangesAsync(ct);
        }

        await using var shared = store.LightweightSession();
        for (var i = 0; i < scale; i++)
        {
            shared.Store(new Role { Id = Guid.NewGuid(), Name = $"scratch-role-{slug}-{i}", TenantSlug = slug });
            shared.Store(new Membership { Id = Guid.NewGuid(), UserId = Guid.NewGuid(), TenantSlug = slug });
            shared.Store(new ApiKey { Name = $"scratch-{i}", KeyHash = $"{slug}-{i}-{Guid.NewGuid():N}", TenantSlug = slug });
            shared.Store(new AuditEvent { Action = "scratch.seeded", TenantSlug = slug });
            shared.Store(TenantDomain.Claim($"{slug}-{i}.scratch.test", slug));
            shared.QueueSqlCommand(
                $"insert into {store.Options.DatabaseSchemaName}.{FloorTable} (name, tenant_id, floor) values (?, ?, 1)",
                $"scratch-{i}", slug);
        }

        await shared.SaveChangesAsync(ct);
    }

    /// <summary>What the walker counts under the slug, by source, apart from the tenant's own row.</summary>
    public static async Task<Dictionary<string, long>> CountsAsync(IServiceProvider services, string slug, CancellationToken ct)
    {
        var counted = await services.GetRequiredService<TenantDocumentWalker>().CountAsync(slug, ct);
        return counted.Counts.Where(c => c.DocumentType != typeof(Tenant)).ToDictionary(c => c.Name, c => c.Rows);
    }

    /// <summary>The rows in the event store tables the walker does not count by name.</summary>
    public static async Task<long> FloorsAsync(IDocumentStore store, string slug, CancellationToken ct)
    {
        await using var query = store.QuerySession();
        return (await query.QueryAsync<long>(
            $"select count(*) from {store.Options.DatabaseSchemaName}.{FloorTable} where tenant_id = ?", ct, slug)).Single();
    }

    public static async Task<long> TotalAsync(IServiceProvider services, IDocumentStore store, string slug, CancellationToken ct) =>
        (await CountsAsync(services, slug, ct)).Values.Sum() + await FloorsAsync(store, slug, ct);

    /// <summary>Fails the test unless every source this seed writes holds rows, so a zero afterwards means something was removed.</summary>
    public static async Task ShouldHoldRowsInEverySourceAsync(IServiceProvider services, string slug, CancellationToken ct)
    {
        var counts = await CountsAsync(services, slug, ct);
        foreach (var name in new[]
        {
            typeof(Content).FullName!, typeof(UrlRedirect).FullName!, "events", typeof(WorkflowDefinition).FullName!,
            typeof(Role).FullName!, typeof(Membership).FullName!, typeof(ApiKey).FullName!, typeof(AuditEvent).FullName!,
            typeof(TenantDomain).FullName!, typeof(barakoCMS.Features.Config.TestCases.ConfigTestCase).FullName!,
        })
        {
            counts.Should().ContainKey(name);
            counts[name].Should().BeGreaterThan(0, $"{name} is seeded under {slug}");
        }
    }

    /// <summary>The ledger row a run would have written, with a lease that ends at <paramref name="lease"/>.</summary>
    public static async Task<ScratchRun> LedgerAsync(
        IDocumentStore store, string slug, string realTenant, DateTimeOffset lease, ScratchRunState state, CancellationToken ct,
        int failedPasses = 0)
    {
        var run = new ScratchRun
        {
            Id = Guid.NewGuid(), Slug = slug, RealTenant = realTenant,
            StartedAt = DateTimeOffset.UtcNow.AddMinutes(-5), LeaseUntil = lease, State = state, FailedPasses = failedPasses,
        };
        await using var session = store.LightweightSession();
        session.Store(run);
        await session.SaveChangesAsync(ct);
        return run;
    }

    public static async Task<IReadOnlyList<ScratchRun>> LedgerRowsAsync(IDocumentStore store, string slug, CancellationToken ct)
    {
        await using var query = store.QuerySession();
        return await query.Query<ScratchRun>().Where(r => r.Slug == slug).ToListAsync(ct);
    }

    /// <summary>
    /// Takes the host's own scratch janitor out of a host a test derives only for its cleaner. That janitor does a pass when
    /// the host starts, in the background, and it would clean a row the test had already made due, with the same cleaner,
    /// before or while the test's own pass runs.
    /// </summary>
    public static void WithoutJanitor(IServiceCollection services)
    {
        foreach (var janitor in services.Where(d => d.ImplementationType == typeof(ScratchTenantJanitor)).ToList())
        {
            services.Remove(janitor);
        }
    }

    /// <summary>Removes what a failed test left under the slugs, the walker's sources and the ledger, so the next test starts clean.</summary>
    public static async Task ForgetAsync(IDocumentStore store, IEnumerable<string> slugs)
    {
        var schema = store.Options.DatabaseSchemaName;
        foreach (var slug in slugs)
        {
            await using var shared = store.LightweightSession();
            shared.DeleteWhere<ScratchRun>(r => r.Slug == slug);
            shared.DeleteWhere<Tenant>(t => t.Slug == slug);
            shared.DeleteWhere<Role>(r => r.TenantSlug == slug);
            shared.DeleteWhere<ApiKey>(k => k.TenantSlug == slug);
            shared.DeleteWhere<Membership>(m => m.TenantSlug == slug);
            shared.DeleteWhere<TenantDomain>(d => d.TenantSlug == slug);
            shared.DeleteWhere<AuditEvent>(a => a.TenantSlug == slug);
            shared.QueueSqlCommand($"delete from {schema}.{FloorTable} where tenant_id = ?", slug);
            shared.QueueSqlCommand($"delete from {schema}.mt_events where tenant_id = ?", slug);
            shared.QueueSqlCommand($"delete from {schema}.mt_streams where tenant_id = ?", slug);
            await shared.SaveChangesAsync();

            await using var perTenant = store.LightweightSession(slug);
            perTenant.DeleteWhere<Content>(_ => true);
            perTenant.DeleteWhere<UrlRedirect>(_ => true);
            perTenant.DeleteWhere<WorkflowDefinition>(_ => true);
            perTenant.DeleteWhere<ContentTypeDefinition>(_ => true);
            await perTenant.SaveChangesAsync();
        }
    }
}

/// <summary>
/// A clean up step that puts a row back under the slug after every source was cleaned, so the recount finds one: the
/// way a clean up ends with rows left and no failure. Set <see cref="Adds"/> for the slug: a positive number adds that
/// many times, a negative one always.
/// </summary>
internal sealed class LateRowCleanup(IDocumentStore store) : barakoCMS.Modules.ITenantEraseCleanup
{
    public static readonly System.Collections.Concurrent.ConcurrentDictionary<string, int> Adds = new();

    public string Name => "late row probe";

    public async Task<int> CleanUpAsync(string tenantSlug, int batchSize, CancellationToken cancellationToken)
    {
        if (Adds.TryGetValue(tenantSlug, out var times) && times != 0)
        {
            if (times > 0)
            {
                Adds[tenantSlug] = times - 1;
            }

            await using var session = store.LightweightSession(tenantSlug);
            session.Store(new Content { Id = Guid.NewGuid(), ContentType = "late_probe", Data = new() { ["v"] = "row-contents-that-must-not-be-logged" } });
            await session.SaveChangesAsync(cancellationToken);
        }

        return 0;
    }

    /// <summary>A host like the fixture's with <see cref="LateRowCleanup"/> registered, so the cleaner it builds runs it last.</summary>
    public static Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactory<Program> HostOf(IntegrationTestFixture fixture) =>
        fixture.WithWebHostBuilder(b => b.ConfigureTestServices(services =>
        {
            ScratchSeed.WithoutJanitor(services);
            services.AddScoped<barakoCMS.Modules.ITenantEraseCleanup>(sp => new LateRowCleanup(sp.GetRequiredService<IDocumentStore>()));
        }));
}

/// <summary>A logger that keeps what it was given, formatted, so a test can read what an operator would.</summary>
internal sealed class ListLogger<T> : Microsoft.Extensions.Logging.ILogger<T>
{
    public List<(Microsoft.Extensions.Logging.LogLevel Level, string Message)> Entries { get; } = [];

    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

    public bool IsEnabled(Microsoft.Extensions.Logging.LogLevel logLevel) => true;

    public void Log<TState>(
        Microsoft.Extensions.Logging.LogLevel logLevel, Microsoft.Extensions.Logging.EventId eventId, TState state,
        Exception? exception, Func<TState, Exception?, string> formatter)
    {
        lock (Entries)
        {
            Entries.Add((logLevel, formatter(state, exception)));
        }
    }
}
