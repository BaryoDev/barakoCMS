using barakoCMS.Features.Config.Test;
using barakoCMS.Infrastructure.Connectors;
using barakoCMS.Infrastructure.Multitenancy;
using barakoCMS.Models;
using FluentAssertions;
using Marten;
using Microsoft.Extensions.DependencyInjection;

namespace BarakoCMS.Tests.Features.Config.TestRoute;

/// <summary>
/// What the reads behind a case's outcomes keep and leave out: the live saved queries of one tenant, the rows of each kind up to
/// the bound, and how a saved query is run in the scratch tenant.
/// </summary>
/// <remarks>The class makes scratch tenants through the host, and so is on the serial list with the other route classes.</remarks>
[Collection("IntegrationSerial")]
public class ConfigTestEffectsReadTests
{
    private readonly IntegrationTestFixture _fixture;

    public ConfigTestEffectsReadTests(IntegrationTestFixture fixture) => _fixture = fixture;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static QueryDefinition Query(string slug, bool deleted = false) => new()
    {
        Id = Guid.NewGuid(), Name = slug, Slug = slug, ContentType = "ticket", Fields = ["Title"], DeletedAt = deleted ? DateTime.UtcNow : null,
    };

    /// <summary>The services of a scope, but for a runner that records what it is asked and answers with this many rows.</summary>
    private sealed class Recording(IServiceProvider inner, int rows) : IServiceProvider, IContextQueryRunner
    {
        public List<(QueryDefinition Definition, QueryRunContext Context)> Runs { get; } = [];

        public object? GetService(Type serviceType) => serviceType == typeof(IContextQueryRunner) ? this : inner.GetService(serviceType);

        public Task<QueryResult> RunAsync(QueryDefinition definition, QueryRunContext context, CancellationToken ct)
        {
            Runs.Add((definition, context));
            return Task.FromResult(new QueryResult([.. Enumerable.Range(0, rows).Select(_ => new Dictionary<string, object>())], null));
        }

        public Task<string?> ValidateAsync(QueryDefinition definition, QueryRunContext context, CancellationToken ct) => Task.FromResult<string?>(null);
    }

    private async Task CleanAsync(string slug)
    {
        var store = _fixture.Services.GetRequiredService<IDocumentStore>();
        await using var session = store.LightweightSession(slug);
        session.DeleteWhere<QueryDefinition>(_ => true);
        session.DeleteWhere<OutboxMessage>(_ => true);
        session.DeleteWhere<PendingBuild>(_ => true);
        await session.SaveChangesAsync(Ct);
    }

    [Fact]
    public async Task The_saved_queries_read_for_a_call_are_the_live_ones_of_the_callers_tenant_alone()
    {
        await using var host = new ConfigTestHost(_fixture);
        var (tenant, _) = await host.TenantAsync();
        var other = await host.Callers.TenantAsync();
        await host.Callers.StoreInTenantAsync(tenant, Query("live"), Query("gone", deleted: true));
        await host.Callers.StoreInTenantAsync(other, Query("theirs"));

        var read = await host.Callers.InTenantAsync(tenant, s => ConfigTestQueries.ReadAsync(s, ["live", "gone", "theirs"], Ct));

        read!.Select(q => q.Slug).Should().Equal("live");
    }

    [Fact]
    public async Task A_deleted_saved_query_in_the_scratch_tenant_is_missing_and_a_live_one_reports_the_rows_the_runner_counted()
    {
        await using var host = new ConfigTestHost(_fixture);
        var slug = ScratchTenants.NewSlug();
        try
        {
            await host.Callers.StoreInTenantAsync(slug, Query("live"), Query("gone", deleted: true));
            using var scope = host.Host.Services.CreateScopeForTenant(slug);
            var services = new Recording(scope.ServiceProvider, rows: 3);

            var effects = await ConfigTestEffects.ReadAsync(new ScratchScope(slug, services), new Dictionary<string, Guid>(), ["live", "gone"], Ct);

            effects.MissingQuery.Should().Be("gone");
            effects.Queries["live"].Rows.Should().Be(3);
            services.Runs.Select(r => r.Definition.Slug).Should().Equal("live");
        }
        finally
        {
            await CleanAsync(slug);
        }
    }

    [Fact]
    public async Task A_saved_query_runs_with_no_user_a_bound_on_its_time_and_no_values_to_bind()
    {
        await using var host = new ConfigTestHost(_fixture);
        var slug = ScratchTenants.NewSlug();
        try
        {
            await host.Callers.StoreInTenantAsync(slug, Query("live"));
            using var scope = host.Host.Services.CreateScopeForTenant(slug);
            var services = new Recording(scope.ServiceProvider, rows: 0);

            await ConfigTestEffects.ReadAsync(new ScratchScope(slug, services), new Dictionary<string, Guid>(), ["live"], Ct);

            var context = services.Runs.Should().ContainSingle().Subject.Context;
            context.AsActor.Should().BeFalse();
            context.Timeout.Should().Be(TimeSpan.FromSeconds(5));
            context.Values.Should().NotBeNull().And.BeEmpty();
        }
        finally
        {
            await CleanAsync(slug);
        }
    }

    [Theory]
    [InlineData(ConfigTestEffects.MaxRead, false)]
    [InlineData(ConfigTestEffects.MaxRead + 1, true)]
    public async Task A_kind_with_more_rows_than_the_bound_is_read_to_the_bound_and_said_to_be_cut(int rows, bool cut)
    {
        await using var host = new ConfigTestHost(_fixture);
        var slug = ScratchTenants.NewSlug();
        try
        {
            var store = _fixture.Services.GetRequiredService<IDocumentStore>();
            await using (var session = store.LightweightSession(slug))
            {
                for (var i = 0; i < rows; i++)
                {
                    session.Store(new OutboxMessage { Id = Guid.NewGuid(), Tenant = slug, Topic = "t", MessageType = "m", CreatedAt = DateTimeOffset.UtcNow.AddSeconds(i), Body = "{}" });
                    session.Store(new PendingBuild
                    {
                        Id = $"build-{i}", TenantId = slug, ActionKey = $"build-{i}", FireAt = DateTimeOffset.UtcNow.AddMinutes(i),
                        Parameters = new() { ["Preset"] = "netlify", ["Url"] = "https://api.netlify.com/build_hooks/x" },
                    });
                }

                await session.SaveChangesAsync(Ct);
            }

            using var scope = host.Host.Services.CreateScopeForTenant(slug);
            var effects = await ConfigTestEffects.ReadAsync(new ScratchScope(slug, scope.ServiceProvider), new Dictionary<string, Guid>(), [], Ct);

            effects.Items.Count(i => i.Kind == ConfigTestEffects.PublishedKind).Should().Be(ConfigTestEffects.MaxRead);
            effects.Items.Count(i => i.Kind == ConfigTestEffects.BuildKind).Should().Be(ConfigTestEffects.MaxRead);
            effects.Cut.Contains(ConfigTestEffects.PublishedKind).Should().Be(cut);
            effects.Cut.Contains(ConfigTestEffects.BuildKind).Should().Be(cut);
        }
        finally
        {
            await CleanAsync(slug);
        }
    }

    [Fact]
    public async Task More_saved_queries_than_a_call_copies_throw_instead_of_being_cut_to_the_bound()
    {
        await using var host = new ConfigTestHost(_fixture);
        var (tenant, _) = await host.TenantAsync();
        var atBound = Enumerable.Range(0, ConfigTestQueries.MaxCopied).Select(i => $"q{i}").ToArray();
        var overBound = Enumerable.Range(0, ConfigTestQueries.MaxCopied + 1).Select(i => $"q{i}").ToArray();

        var within = await host.Callers.InTenantAsync(tenant, s => ConfigTestQueries.ReadAsync(s, atBound, Ct));
        var read = () => host.Callers.InTenantAsync(tenant, s => ConfigTestQueries.ReadAsync(s, overBound, Ct));

        within.Should().NotBeNull("the control: a call at the bound is read");
        await read.Should().ThrowAsync<ArgumentException>().WithMessage("*101 saved queries*");
    }

    [Fact]
    public async Task Copying_more_saved_queries_than_a_call_copies_throws_and_stores_none()
    {
        await using var host = new ConfigTestHost(_fixture);
        var slug = ScratchTenants.NewSlug();
        try
        {
            using var scope = host.Host.Services.CreateScopeForTenant(slug);
            var many = Enumerable.Range(0, ConfigTestQueries.MaxCopied + 1).Select(i => Query($"c{i}")).ToList();

            var copy = () => ConfigTestQueries.CopyAsync(new ScratchScope(slug, scope.ServiceProvider), many, Ct);

            await copy.Should().ThrowAsync<ArgumentException>();
            (await host.Callers.InTenantAsync(slug, s => s.Query<QueryDefinition>().CountAsync(Ct))).Should().Be(0);
        }
        finally
        {
            await CleanAsync(slug);
        }
    }
}
