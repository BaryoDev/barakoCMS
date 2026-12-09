using barakoCMS.Events;
using barakoCMS.Features.Tenants.TenantDocuments;
using barakoCMS.Infrastructure.Caching.Purge;
using barakoCMS.Infrastructure.Filters;
using barakoCMS.Infrastructure.Multitenancy;
using barakoCMS.Models;
using FluentAssertions;
using JasperFx.Events.Daemon;
using Marten;
using Microsoft.AspNetCore.Http;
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
    private readonly List<Guid> _streams = [];
    private readonly List<Guid> _deadLetters = [];
    private readonly List<string> _counterTenants = [];

    public TenantDocumentWalkerTests(IntegrationTestFixture factory) => _factory = factory;

    public ValueTask InitializeAsync() => ValueTask.CompletedTask;

    /// <summary>
    /// Removes the rows of the shared tables, which other classes of the collection read as a whole (a
    /// list of client errors, the audit log, the tenant list), and the events and counters this class
    /// wrote. The per tenant rows sit in partitions nobody else opens.
    /// </summary>
    public async ValueTask DisposeAsync()
    {
        var store = _factory.Services.GetRequiredService<IDocumentStore>();
        var schema = store.Options.DatabaseSchemaName;
        foreach (var slug in _seeded)
        {
            var prefix = IdempotencyKeyScope.TenantPrefix(slug);
            var tenantId = TenantScopes.TenantIdFor(slug);
            await using var session = store.LightweightSession();
            session.DeleteWhere<Role>(x => x.TenantSlug == slug);
            session.DeleteWhere<ApiKey>(x => x.TenantSlug == slug);
            session.DeleteWhere<AuditEvent>(x => x.TenantSlug == slug);
            session.DeleteWhere<Membership>(x => x.TenantSlug == slug);
            session.DeleteWhere<TenantSettings>(x => x.TenantSlug == slug);
            session.DeleteWhere<ServicePrincipal>(x => x.TenantSlug == slug);
            session.DeleteWhere<Station>(x => x.TenantSlug == slug);
            session.DeleteWhere<TenantDomain>(x => x.TenantSlug == slug);
            session.DeleteWhere<MagicLinkToken>(x => x.TenantSlug == slug);
            session.DeleteWhere<PasskeyCredential>(x => x.TenantSlug == slug);
            session.DeleteWhere<PasskeyChallenge>(x => x.TenantSlug == slug);
            session.DeleteWhere<PendingRegistration>(x => x.TenantSlug == slug);
            session.DeleteWhere<EmailSettings>(x => x.TenantSlug == slug);
            session.DeleteWhere<CdnPurgeSettings>(x => x.TenantSlug == slug);
            session.DeleteWhere<Tenant>(x => x.Slug == slug);
            session.DeleteWhere<DeadLetterEvent>(x => x.TenantId == tenantId);
            session.DeleteWhere<IdempotencyRecord>(x => x.Key.StartsWith(prefix));
            session.DeleteWhere<BarakoCMS.Diagnostics.ClientError>(x => x.Tenant == slug);
            session.DeleteWhere<BarakoCMS.ExternalAuth.ExternalRoleMap>(x => x.Id == slug);
            session.DeleteWhere<BarakoCMS.ExternalAuth.ExternalProviderSettings>(x => x.Id == slug);
            await session.SaveChangesAsync();
        }

        await using var cleanup = store.LightweightSession();
        foreach (var tenant in _counterTenants.Concat(_seeded).Distinct())
        {
            cleanup.QueueSqlCommand($"delete from {schema}.{Counters} where tenant_id = ?", tenant);
        }

        foreach (var stream in _streams)
        {
            cleanup.QueueSqlCommand($"delete from {schema}.mt_events where stream_id = ?", stream);
            cleanup.QueueSqlCommand($"delete from {schema}.mt_streams where id = ?", stream);
        }

        foreach (var id in _deadLetters)
        {
            cleanup.Delete<DeadLetterEvent>(id);
        }

        cleanup.DeleteWhere<Content>(x => x.ContentType.StartsWith(DefaultContentPrefix));
        await cleanup.SaveChangesAsync();
    }

    private const string Counters = "barako_number_counters";

    private const string DefaultContentPrefix = "walker_default_";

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

    private static long Of<T>(Dictionary<string, long> rows) => rows.GetValueOrDefault(Name<T>());

    /// <summary>What a tenant gets, by source. A source left out gets none.</summary>
    private static Dictionary<string, long> Plan(
        int content = 0, int redirects = 0, int roles = 0, int keys = 0, int audits = 0, int memberships = 0,
        int roleMaps = 0, int providerSettings = 0, int idempotency = 0, int clientErrors = 0, int settings = 0,
        int events = 0, int counters = 0, int tenantRows = 0, int principals = 0, int stations = 0, int domains = 0,
        int magicLinks = 0, int pending = 0, int mail = 0, int cdn = 0, int deadLetters = 0, int passkeys = 0, int passkeyChallenges = 0) => new()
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
        [Name<Tenant>()] = tenantRows,
        [Name<ServicePrincipal>()] = principals,
        [Name<Station>()] = stations,
        [Name<TenantDomain>()] = domains,
        [Name<MagicLinkToken>()] = magicLinks,
        [Name<PasskeyCredential>()] = passkeys,
        [Name<PasskeyChallenge>()] = passkeyChallenges,
        [Name<PendingRegistration>()] = pending,
        [Name<EmailSettings>()] = mail,
        [Name<CdnPurgeSettings>()] = cdn,
        [Name<DeadLetterEvent>()] = deadLetters,
    };

    /// <summary>A key built the way the idempotency filter builds it, for the tenant the request is in.</summary>
    private static string IdempotencyKeyFor(string slug)
    {
        var http = new DefaultHttpContext
        {
            RequestServices = new ServiceCollection().AddSingleton(new TenantContext { Slug = slug }).BuildServiceProvider(),
        };
        return IdempotencyKeyScope.Build(http, Guid.NewGuid().ToString("N"));
    }

    private static ContentCreated NewCreated(Guid id, string slug, int i) => new(
        id, $"walker_{i}", new Dictionary<string, object> { ["v"] = slug },
        ContentStatus.Draft, Guid.NewGuid(), null, SensitivityLevel.Public, DateTime.UtcNow);

    private async Task SeedAsync(IDocumentStore store, string slug, Dictionary<string, long> rows, CancellationToken ct)
    {
        _seeded.Add(slug);

        // The tenant's own partition for what is stored per tenant; the default session for what is shared.
        await using (var perTenant = store.LightweightSession(slug))
        {
            for (var i = 0; i < Of<Content>(rows); i++)
            {
                perTenant.Store(new Content { Id = Guid.NewGuid(), ContentType = $"walker_{i}", Data = new() { ["v"] = slug } });
            }

            for (var i = 0; i < Of<UrlRedirect>(rows); i++)
            {
                perTenant.Store(new UrlRedirect { Id = Guid.NewGuid(), FromPath = $"/{slug}/{i}", ToPath = "/elsewhere" });
            }

            for (var i = 0; i < rows["events"]; i++)
            {
                var id = Guid.NewGuid();
                _streams.Add(id);
                perTenant.Events.StartStream<Content>(id, NewCreated(id, slug, i));
            }

            await perTenant.SaveChangesAsync(ct);
        }

        await using var shared = store.LightweightSession();
        SeedRoleAndKeyRows(shared, slug, rows);
        SeedIdentityRows(shared, slug, rows);
        SeedSettingsRows(shared, slug, rows);

        for (var i = 0; i < rows[Counters]; i++)
        {
            shared.QueueSqlCommand(
                $"insert into {store.Options.DatabaseSchemaName}.{Counters} (tenant_id, series, period, last_value) values (?, ?, ?, 1)",
                slug, $"walker-{i}", "all");
        }

        await shared.SaveChangesAsync(ct);
    }

    private static void SeedRoleAndKeyRows(IDocumentSession shared, string slug, Dictionary<string, long> rows)
    {
        for (var i = 0; i < Of<Role>(rows); i++)
        {
            shared.Store(new Role { Id = Guid.NewGuid(), Name = $"walker-role-{slug}-{i}", TenantSlug = slug });
        }

        for (var i = 0; i < Of<ApiKey>(rows); i++)
        {
            shared.Store(new ApiKey { Name = $"walker-{i}", KeyHash = $"{slug}-{i}-{Guid.NewGuid():N}", TenantSlug = slug });
        }

        for (var i = 0; i < Of<AuditEvent>(rows); i++)
        {
            shared.Store(new AuditEvent { Action = "walker.seeded", TenantSlug = slug });
        }

        for (var i = 0; i < Of<Membership>(rows); i++)
        {
            shared.Store(new Membership { Id = Guid.NewGuid(), UserId = Guid.NewGuid(), TenantSlug = slug });
        }

        for (var i = 0; i < Of<ServicePrincipal>(rows); i++)
        {
            shared.Store(new ServicePrincipal { TenantSlug = slug, Name = $"walker-principal-{i}" });
        }

        for (var i = 0; i < Of<Station>(rows); i++)
        {
            shared.Store(new Station { Id = Guid.NewGuid(), Name = $"walker-station-{i}", TenantSlug = slug, KeyHash = $"{slug}-{i}-{Guid.NewGuid():N}" });
        }
    }

    private static void SeedIdentityRows(IDocumentSession shared, string slug, Dictionary<string, long> rows)
    {
        var expires = DateTime.UtcNow.AddHours(1);

        for (var i = 0; i < Of<TenantDomain>(rows); i++)
        {
            shared.Store(TenantDomain.Claim($"{slug}-{i}.walker.test", slug));
        }

        for (var i = 0; i < Of<MagicLinkToken>(rows); i++)
        {
            shared.Store(new MagicLinkToken { Email = $"{i}@walker.test", TenantSlug = slug, TokenHash = $"{slug}-{i}-{Guid.NewGuid():N}", ExpiresAt = expires });
        }

        for (var i = 0; i < Of<PasskeyCredential>(rows); i++)
        {
            shared.Store(new PasskeyCredential
            {
                CredentialId = $"{slug}-{i}-{Guid.NewGuid():N}", PublicKey = "k", UserId = Guid.NewGuid(), TenantSlug = slug, Name = "walker",
            });
        }

        for (var i = 0; i < Of<PasskeyChallenge>(rows); i++)
        {
            shared.Store(new PasskeyChallenge
            {
                Id = $"{slug}-{i}-{Guid.NewGuid():N}", Purpose = PasskeyChallenge.SignInPurpose, TenantSlug = slug, OptionsJson = "{}", ExpiresAt = expires,
            });
        }

        for (var i = 0; i < Of<PendingRegistration>(rows); i++)
        {
            shared.Store(new PendingRegistration
            {
                Username = $"walker-{i}-{Guid.NewGuid():N}", Email = $"{i}-{Guid.NewGuid():N}@walker.test",
                TokenHash = $"{slug}-{i}-{Guid.NewGuid():N}", TenantSlug = slug, ExpiresAt = expires,
            });
        }

        for (var i = 0; i < Of<Tenant>(rows); i++)
        {
            shared.Store(new Tenant { Id = Guid.NewGuid(), Slug = slug, Name = slug });
        }

        for (var i = 0; i < Of<DeadLetterEvent>(rows); i++)
        {
            shared.Store(new DeadLetterEvent
            {
                Id = Guid.NewGuid(), ProjectionName = "walker", ShardName = "all", Timestamp = DateTimeOffset.UtcNow,
                ExceptionMessage = "seeded", ExceptionType = "Seeded", EventSequence = 1, TenantId = TenantScopes.TenantIdFor(slug),
            });
        }
    }

    private static void SeedSettingsRows(IDocumentSession shared, string slug, Dictionary<string, long> rows)
    {
        if (Of<BarakoCMS.ExternalAuth.ExternalRoleMap>(rows) > 0)
        {
            shared.Store(new BarakoCMS.ExternalAuth.ExternalRoleMap { Id = slug, Claim = "groups" });
        }

        if (Of<BarakoCMS.ExternalAuth.ExternalProviderSettings>(rows) > 0)
        {
            shared.Store(new BarakoCMS.ExternalAuth.ExternalProviderSettings { Id = slug, Providers = ["oauth:google"] });
        }

        for (var i = 0; i < Of<IdempotencyRecord>(rows); i++)
        {
            shared.Store(new IdempotencyRecord { Key = IdempotencyKeyFor(slug) });
        }

        for (var i = 0; i < Of<BarakoCMS.Diagnostics.ClientError>(rows); i++)
        {
            shared.Store(new BarakoCMS.Diagnostics.ClientError { Fingerprint = $"{slug}-{i}", Message = "seeded", Tenant = slug });
        }

        if (Of<TenantSettings>(rows) > 0)
        {
            shared.Store(new TenantSettings { Id = TenantSettings.IdForTenant(slug), TenantSlug = slug });
        }

        if (Of<EmailSettings>(rows) > 0)
        {
            shared.Store(new EmailSettings { Id = EmailSettings.IdForTenant(slug), TenantSlug = slug });
        }

        if (Of<CdnPurgeSettings>(rows) > 0)
        {
            shared.Store(new CdnPurgeSettings { Id = CdnPurgeSettings.IdForTenant(slug), TenantSlug = slug });
        }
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

        var a = Plan(content: 3, redirects: 2, roles: 2, keys: 2, audits: 3, memberships: 1, roleMaps: 1, idempotency: 2,
            clientErrors: 1, settings: 1, events: 2, counters: 2, tenantRows: 1, principals: 2, stations: 1, domains: 2,
            magicLinks: 1, pending: 2, mail: 1, cdn: 1, deadLetters: 2, passkeys: 2, passkeyChallenges: 1);
        var b = Plan(content: 1, redirects: 1, roles: 1, keys: 1, audits: 2, memberships: 2, providerSettings: 1, idempotency: 1,
            clientErrors: 2, events: 1, counters: 1, tenantRows: 1, principals: 1, stations: 2, domains: 1, magicLinks: 2,
            pending: 1, cdn: 1, deadLetters: 1, passkeys: 1, passkeyChallenges: 2);
        await SeedAsync(store, slugs.A, a, ct);
        await SeedAsync(store, slugs.B, b, ct);

        var countedA = await walker.CountAsync(slugs.A, ct);
        var countedB = await walker.CountAsync(slugs.B, ct);

        ShouldHold(countedA, a);
        ShouldHold(countedB, b);
        countedA.Total.Should().BeGreaterThanOrEqualTo(a.Values.Sum());
        countedA.Unregistered.Should().BeEmpty();
        countedA.NotCounted.Should().NotBeEmpty("what the walker cannot count is part of the answer");
    }

    [Fact]
    public async Task A_valid_slug_with_no_registry_row_and_no_rows_counts_zero_in_every_source_even_beside_busy_ones()
    {
        var ct = TestContext.Current.CancellationToken;
        var store = _factory.Services.GetRequiredService<IDocumentStore>();
        var walker = _factory.Services.GetRequiredService<TenantDocumentWalker>();
        var slugs = Tenants.New();
        var busy = Plan(content: 2, redirects: 1, roles: 1, keys: 1, audits: 1, memberships: 1, roleMaps: 1, providerSettings: 1,
            idempotency: 1, clientErrors: 1, settings: 1, events: 1, counters: 1, tenantRows: 1, principals: 1, stations: 1,
            domains: 1, magicLinks: 1, pending: 1, mail: 1, cdn: 1, deadLetters: 1, passkeys: 1, passkeyChallenges: 1);
        await SeedAsync(store, slugs.A, busy, ct);
        await SeedAsync(store, slugs.B, busy, ct);

        var counted = await walker.CountAsync(slugs.Untouched, ct);

        counted.Counts.Should().HaveCountGreaterThan(30, "every source is asked, not only the ones that were seeded");
        counted.NoUnknownTables.Should().BeTrue();
        counted.Counts.Where(c => c.Rows != 0).Select(c => $"{c.Name}={c.Rows}").Should().BeEmpty(
            "nothing was written for this tenant, and a count that included a neighbour's rows would show here");
        counted.Total.Should().Be(0);
    }

    /// <summary>
    /// Exact, by the difference a seed makes, since the default partition has rows of other tests. The
    /// literal <c>default</c> partition is the one a session opened with the slug and not Marten's id writes to.
    /// </summary>
    [Fact]
    public async Task The_default_tenant_is_counted_from_both_default_partitions_for_content_events_and_counters()
    {
        var ct = TestContext.Current.CancellationToken;
        var store = _factory.Services.GetRequiredService<IDocumentStore>();
        var walker = _factory.Services.GetRequiredService<TenantDocumentWalker>();
        var schema = store.Options.DatabaseSchemaName;
        var before = await walker.CountAsync("default", ct);

        await using (var session = store.LightweightSession())
        {
            for (var i = 0; i < 2; i++)
            {
                session.Store(new Content { Id = Guid.NewGuid(), ContentType = $"{DefaultContentPrefix}{i}" });
            }

            var stream = Guid.NewGuid();
            _streams.Add(stream);
            session.Events.StartStream<Content>(stream, NewCreated(stream, "default", 0));
            session.QueueSqlCommand(
                $"insert into {schema}.{Counters} (tenant_id, series, period, last_value) values (?, ?, ?, 1)",
                JasperFx.StorageConstants.DefaultTenantId, $"walker-{Guid.NewGuid():N}", "all");
            await session.SaveChangesAsync(ct);
        }

        _counterTenants.AddRange([JasperFx.StorageConstants.DefaultTenantId, "default"]);
        await using (var letters = store.LightweightSession())
        {
            foreach (var partition in new[] { JasperFx.StorageConstants.DefaultTenantId, "default" })
            {
                var id = Guid.NewGuid();
                _deadLetters.Add(id);
                letters.Store(new DeadLetterEvent
                {
                    Id = id, ProjectionName = "walker", ShardName = "all", Timestamp = DateTimeOffset.UtcNow,
                    ExceptionMessage = "seeded", ExceptionType = "Seeded", EventSequence = 1, TenantId = partition,
                });
            }

            await letters.SaveChangesAsync(ct);
        }

        await using (var literal = store.LightweightSession("default"))
        {
            literal.Store(new Content { Id = Guid.NewGuid(), ContentType = $"{DefaultContentPrefix}literal" });
            var stream = Guid.NewGuid();
            _streams.Add(stream);
            literal.Events.StartStream<Content>(stream, NewCreated(stream, "default", 1));
            literal.QueueSqlCommand(
                $"insert into {schema}.{Counters} (tenant_id, series, period, last_value) values (?, ?, ?, 1)",
                "default", $"walker-{Guid.NewGuid():N}", "all");
            await literal.SaveChangesAsync(ct);
        }

        var after = await walker.CountAsync("default", ct);

        long Delta(string name) => after.Counts.Single(c => c.Name == name).Rows - before.Counts.Single(c => c.Name == name).Rows;
        Delta(Name<Content>()).Should().Be(3, "two in Marten's default partition and one in the partition named default");
        Delta("events").Should().Be(2);
        Delta(Counters).Should().Be(2);
        Delta(Name<DeadLetterEvent>()).Should().Be(2, "one under Marten's default id and one under the literal default");
    }

    [Fact]
    public async Task A_slug_that_is_not_a_handle_is_refused_on_the_live_host_too()
    {
        var walker = _factory.Services.GetRequiredService<TenantDocumentWalker>();

        var act = async () => await walker.CountAsync("Acme", TestContext.Current.CancellationToken);

        await act.Should().ThrowAsync<ArgumentException>();
    }

    [Fact]
    public void The_list_names_each_source_once_with_how_it_is_keyed()
    {
        var walker = _factory.Services.GetRequiredService<TenantDocumentWalker>();

        var inventory = walker.Inventory();
        var sources = inventory.Sources;

        inventory.Unregistered.Select(t => t.FullName).Should().BeEmpty(
            "every module this host maps went through the host's registry, so none of its documents is undecided");
        inventory.DisabledModules.Should().BeEmpty("this host switches no module off");
        inventory.Declarations.Should().Contain(d => d.DocumentType == typeof(BarakoCMS.ExternalAuth.ExternalRoleMap));
        sources.Select(s => s.Name).Should().OnlyHaveUniqueItems();
        sources.Single(s => s.Name == Name<ApiKey>()).KeyedBy.Should().Be(nameof(ApiKey.TenantSlug));
        sources.Single(s => s.Name == Name<Content>()).Key.Should().Be(TenantKey.Conjoined);
        sources.Single(s => s.Name == Name<BarakoCMS.ExternalAuth.ExternalRoleMap>()).KeyedBy.Should().Be("Id");
        sources.Should().Contain(s => s.DocumentType == typeof(WorkflowExecutionLog), "it is registered, so it is listed before anything touches it");
    }
}
