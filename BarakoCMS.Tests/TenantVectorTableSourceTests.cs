using BarakoCMS.AI;
using barakoCMS.Features.Tenants.TenantDocuments;
using FluentAssertions;
using JasperFx;
using Marten;
using Microsoft.Extensions.DependencyInjection;
using Xunit;
using static BarakoCMS.Tests.VectorTestSupport;

namespace BarakoCMS.Tests;

/// <summary>
/// A tenant's count and erase cover the vectors tables the AI module makes at run time, whatever
/// dimensions exist, and cost nothing when there are none (#621, #897).
/// </summary>
[Collection("Integration2")]
public class TenantVectorTableSourceTests(IntegrationTestFixture factory)
{
    private static TenantColumnTableSetSource Source() => new(CoreTenantDocuments.AiVectorTablePrefix, "tenant_id");

    private async Task<(IDocumentStore Store, string TenantA, string TenantB)> SeedTwoTenantsAsync()
    {
        await FreshAsync(factory.ConnectionString);
        var host = Host(factory);
        var store = host.Services.GetRequiredService<IDocumentStore>();
        var tenantA = "vt-a-" + Guid.NewGuid().ToString("n")[..8];
        var tenantB = "vt-b-" + Guid.NewGuid().ToString("n")[..8];
        var type = NewType();
        foreach (var (tenant, count) in new[] { (tenantA, 5), (tenantB, 3) })
        {
            var entries = await SeedAsync(store, tenant, type, Enumerable.Range(0, count).Select(i => ($"s-{i}", Words)).ToArray());
            foreach (var entry in entries)
            {
                await StoreEmbeddingDocumentAsync(store, tenant, entry);
            }
        }

        await StartAsync(host.Services);
        return (store, tenantA, tenantB);
    }

    [Fact]
    public async Task The_count_is_the_tenants_rows_in_every_vectors_table_and_nobody_elses()
    {
        var (store, tenantA, tenantB) = await SeedTwoTenantsAsync();
        // A table of another dimension, made the way the module would for a model with shorter vectors.
        await ExecuteAsync(factory.ConnectionString,
            "create table public.barako_ai_embedding_vectors_16 (tenant_id varchar not null, id uuid not null, content_type varchar not null, "
            + "model varchar not null, embedding public.vector(16) not null, updated_at timestamptz not null, primary key (tenant_id, id)); "
            + $"insert into public.barako_ai_embedding_vectors_16 values ('{tenantA}', gen_random_uuid(), 't', 'm', array_fill(0.1::real, array[16])::public.vector(16), now())");

        (await Source().CountAsync(store, tenantA, Ct)).Should().Be(6, "five in the 128 table and one in the 16 table");
        (await Source().CountAsync(store, tenantB, Ct)).Should().Be(3);
        (await Source().CountAsync(store, "vt-none", Ct)).Should().Be(0);
    }

    [Fact]
    public async Task An_erase_removes_the_tenants_vectors_in_batches_and_leaves_another_tenants_alone()
    {
        var (store, tenantA, tenantB) = await SeedTwoTenantsAsync();

        var first = await Source().EraseBatchAsync(store, tenantA, 2, Ct);
        var second = await Source().EraseBatchAsync(store, tenantA, 2, Ct);
        var third = await Source().EraseBatchAsync(store, tenantA, 2, Ct);
        var done = await Source().EraseBatchAsync(store, tenantA, 2, Ct);

        new[] { first, second, third, done }.Should().Equal(2, 2, 1, 0);
        (await RowsAsync(factory.ConnectionString, tenantA)).Should().Be(0);
        (await RowsAsync(factory.ConnectionString, tenantB)).Should().Be(3, "another tenant's rows are never touched");
    }

    [Fact]
    public async Task With_no_vectors_table_the_count_is_zero_and_the_erase_removes_nothing()
    {
        await DropVectorTablesAsync(factory.ConnectionString);
        var store = Host(factory).Services.GetRequiredService<IDocumentStore>();

        (await Source().CountAsync(store, StorageConstants.DefaultTenantId, Ct)).Should().Be(0);
        (await Source().EraseBatchAsync(store, StorageConstants.DefaultTenantId, 10, Ct)).Should().Be(0);
    }

    [Fact]
    public async Task A_table_that_only_looks_like_one_is_not_counted()
    {
        await FreshAsync(factory.ConnectionString);
        await ExecuteAsync(factory.ConnectionString,
            "create table if not exists public.barako_ai_embedding_vectors_old (tenant_id varchar); "
            + "insert into public.barako_ai_embedding_vectors_old values ('vt-lookalike')");
        try
        {
            var store = Host(factory).Services.GetRequiredService<IDocumentStore>();

            (await Source().CountAsync(store, "vt-lookalike", Ct)).Should().Be(0, "only names ending in a dimension are the module's tables");
        }
        finally
        {
            await ExecuteAsync(factory.ConnectionString, "drop table if exists public.barako_ai_embedding_vectors_old");
        }
    }
}
