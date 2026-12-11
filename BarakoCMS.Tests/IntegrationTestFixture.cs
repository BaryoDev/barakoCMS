using FastEndpoints;
using static BarakoCMS.Tests.ModuleSchemaTestHelper;
using barakoCMS.Modules;
using Microsoft.AspNetCore.Mvc.Testing;
using Testcontainers.PostgreSql;
using Xunit;
using Xunit.v3;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Marten;
using barakoCMS.Extensions;
using Microsoft.Extensions.Configuration;

namespace BarakoCMS.Tests;

public class IntegrationTestFixture : WebApplicationFactory<Program>, IAsyncLifetime, INotifyTestLifecycle
{
    // One fixture runs one test at a time, and every host it builds saves through this ledger, so a
    // job saved by any of them is blamed on the class using this fixture. See JobRunLedger.
    private readonly JobRunLedger _jobs = new(IntegrationClassLists.Files, IntegrationClassLists.Serial);

    private const int MaxConnections = 500;

    private readonly PostgreSqlContainer _postgresContainer = new PostgreSqlBuilder()
        .WithImage("pgvector/pgvector:pg16")
        .WithDatabase("barako_test_db")
        .WithUsername("postgres")
        // Not "postgres": DatabasePasswordGuard refuses that outside Development, and several tests start
        // a Production host against this container.
        .WithPassword("barako-test-db-not-an-example")
        // Every class in one integration collection shares this container, and every host a test
        // derives with WithWebHostBuilder stays alive until another class derives one (see
        // ReleaseDerivedHostsExcept).
        // Each one runs the projection daemon and the workflow runner, polling on unpooled
        // connections, so peak connections grow with the number of live hosts. The Postgres default
        // of 100 ran out at 72 and 94 hosts on CI, failing whichever host was starting with 53300.
        // 500 covers one collection's share of the ~112 hosts at 4 connections each. Each collection
        // has a container of its own, so a second collection splits a container's hosts, it does not
        // add to them. The peak is logged when the fixture is disposed.
        .WithCommand("-c", $"max_connections={MaxConnections}")
        .Build();

    /// <summary>
    /// The key this host signs and validates with. Each host now validates with the key from its own
    /// configuration (#1408), so a host that sets another is only reached with a token signed for it.
    /// </summary>
    public const string JwtKey = "test-super-secret-key-that-is-at-least-32-chars-long";

    public IntegrationTestFixture()
    {
        Environment.SetEnvironmentVariable("ASPNETCORE_ENVIRONMENT", "Development");
        Environment.SetEnvironmentVariable("JWT__Key", JwtKey);
        _fallbacks = FastEndpointsResolver.RegisterFallbacks(() => _startedHosts.Reverse());
        _ownCluster = new(OwnClusterIdAsync);
    }

    private readonly IDisposable _fallbacks;

    private ConnectionPeak? _connections;

    private readonly Lazy<Task<string>> _ownCluster;

    /// <summary>
    /// Held while a host of any fixture starts. <c>AddBarakoCMS</c> reads the connection string from
    /// process-wide environment variables while it registers Marten and the health probes, before the
    /// factory's in-memory settings apply, so with several fixtures alive each host start has to see
    /// its own fixture's database in those two variables and no other start may change them.
    /// </summary>
    private static readonly Lock HostStart = new();

    private T StartAgainstOwnDatabase<T>(Func<T> start)
    {
        lock (HostStart)
        {
            Environment.SetEnvironmentVariable("DATABASE_URL", ConnectionString);
            Environment.SetEnvironmentVariable("ConnectionStrings__DefaultConnection", ConnectionString);
            return start();
        }
    }

    protected override Microsoft.Extensions.Hosting.IHost CreateHost(Microsoft.Extensions.Hosting.IHostBuilder builder) =>
        StartAgainstOwnDatabase(() => base.CreateHost(builder));

    /// <summary>
    /// A client with its own limiter bucket unless the test sends its own address (#1392). Without
    /// one, every client of this host shares the "unknown" bucket, so a class waits on the traffic
    /// of the classes before it.
    /// </summary>
    protected override void ConfigureClient(HttpClient client)
    {
        base.ConfigureClient(client);
        TestClientIp.Give(client);
    }

    /// <summary>The API key this host is configured with, standing in for a deployment's own.</summary>
    public const string ConfiguredEmailKey = "key_from_the_deployment_not_the_admin";

    private int _hostsBuilt;

    private readonly System.Collections.Concurrent.ConcurrentQueue<IServiceProvider> _startedHosts = new();

    /// <summary>The owner of a host that belongs to the run rather than to one test class.</summary>
    public const string RunOwner = "";

    private readonly Lock _derivedGate = new();
    private readonly List<DerivedHost> _derived = [];

    /// <summary>Resolvable from a derived host's provider, so teardown knows which class built it.</summary>
    private sealed record DerivedHostOwner(string Owner);

    /// <summary>
    /// A host derived from the fixture that fails clearly once released, instead of handing out a
    /// disposed provider that throws <see cref="ObjectDisposedException"/> deep inside whatever test
    /// cached it.
    /// </summary>
    /// <remarks>
    /// Built the way <c>WebApplicationFactory.WithWebHostBuilder</c> builds one, the fixture's own
    /// configuration and then the caller's, but as a type this file owns so <see cref="Services"/>
    /// and every client can check whether the host was released.
    /// </remarks>
    private sealed class DerivedHost(IntegrationTestFixture root, string owner, Action<IWebHostBuilder> configuration)
        : WebApplicationFactory<Program>
    {
        private string? _released;

        public string Owner => owner;

        /// <summary>Marks the host released. <paramref name="when"/> finishes "disposed ...".</summary>
        public void MarkReleased(string when) => _released = when;

        public override IServiceProvider Services
        {
            get
            {
                ThrowIfReleased();
                return base.Services;
            }
        }

        // The first step of starting a server, so a released host that never started fails here
        // rather than starting a new one before ConfigureClient gets a chance to refuse it.
        protected override Microsoft.Extensions.Hosting.IHostBuilder? CreateHostBuilder()
        {
            ThrowIfReleased();
            return base.CreateHostBuilder();
        }

        protected override Microsoft.Extensions.Hosting.IHost CreateHost(Microsoft.Extensions.Hosting.IHostBuilder builder) =>
            root.StartAgainstOwnDatabase(() => base.CreateHost(builder));

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            root.ConfigureWebHost(builder);
            configuration(builder);
            builder.ConfigureServices(services => services.AddSingleton(new DerivedHostOwner(owner)));
        }

        protected override void ConfigureClient(HttpClient client)
        {
            ThrowIfReleased();
            base.ConfigureClient(client);
            TestClientIp.Give(client);
        }

        private void ThrowIfReleased()
        {
            if (_released is { } when)
            {
                throw new InvalidOperationException(
                    $"IntegrationTestFixture: this host was derived by {owner} and disposed {when} "
                    + "(#1171). Something kept it past its class, most likely a cache shared by more than "
                    + "one test class. Build a shared host with WithRunScopedHost or WithRunScopedSettings.");
            }
        }
    }

    private static string CurrentClass() =>
        TestContext.Current.TestClass?.TestClassName
        ?? throw new InvalidOperationException(
            "IntegrationTestFixture: a derived host was requested outside a test class, so no class can own it. "
            + "Use WithRunScopedHost for a host that should live for the whole run.");

    /// <summary>
    /// A host derived from this one. It belongs to the test class that asked for it and is disposed
    /// when a different class derives its first host, or when this fixture is disposed (#1171).
    /// </summary>
    /// <remarks>
    /// A collection runs one class at a time, so by the time another class derives a
    /// host the earlier class has finished with its own. A static host cache only its own class
    /// reaches is therefore safe, and one several classes reach is not: such a host asks for
    /// <see cref="WithRunScopedHost"/> instead. A released host handed out again throws, naming
    /// the class that built it.
    /// </remarks>
    public new WebApplicationFactory<Program> WithWebHostBuilder(Action<IWebHostBuilder> configuration) =>
        Derive(CurrentClass(), configuration);

    /// <summary>
    /// A derived host that outlives the class that built it, for a cache several classes share.
    /// Disposed with this fixture.
    /// </summary>
    public WebApplicationFactory<Program> WithRunScopedHost(Action<IWebHostBuilder> configuration) =>
        Derive(RunOwner, configuration);

    private WebApplicationFactory<Program> Derive(string owner, Action<IWebHostBuilder> configuration)
    {
        if (owner != RunOwner)
        {
            ReleaseDerivedHostsExcept(owner);
        }

        var derived = new DerivedHost(this, owner, configuration);
        lock (_derivedGate)
        {
            _derived.Add(derived);
        }

        return derived;
    }

    /// <summary>Every derived host not yet disposed, for a diagnostic that looks across hosts.</summary>
    internal IReadOnlyList<WebApplicationFactory<Program>> LiveDerivedHosts()
    {
        lock (_derivedGate)
        {
            return [.. _derived];
        }
    }

    /// <summary>Derived hosts built by <paramref name="owner"/> and not yet disposed.</summary>
    internal int LiveDerivedHosts(string owner)
    {
        lock (_derivedGate)
        {
            return _derived.Count(d => d.Owner == owner);
        }
    }

    /// <summary>
    /// Disposes every derived host that a class other than <paramref name="owner"/> built, then puts
    /// FastEndpoints' static resolver back on a host that is still up.
    /// </summary>
    /// <remarks>
    /// <c>MapFastEndpoints</c> sets a static <c>ServiceResolver.Instance</c> to the provider of each
    /// host that maps endpoints, so the last host started owns it. Disposing that host leaves the
    /// static on a disposed provider, and every lookup through it made
    /// outside a request then throws <see cref="ObjectDisposedException"/>. That is the reason these
    /// hosts were never disposed. <see cref="FastEndpointsResolver.RepairIfDisposed"/> moves the
    /// static to the newest host still up (this fixture's own at the latest), which is what it
    /// pointed at before the disposed host started.
    /// </remarks>
    /// <returns>How many factories were disposed.</returns>
    internal int ReleaseDerivedHostsExcept(string owner)
    {
        List<DerivedHost> doomed;
        HashSet<string> owners;
        lock (_derivedGate)
        {
            doomed = _derived.Where(d => d.Owner != owner && d.Owner != RunOwner).ToList();
            owners = doomed.Select(d => d.Owner).ToHashSet();
            _derived.RemoveAll(doomed.Contains);
        }

        if (doomed.Count > 0)
        {
            var providers = _startedHosts.Where(sp => OwnerOf(sp) is { } o && owners.Contains(o)).ToList();
            try
            {
                StopProjectionCoordinatorsAsync(providers).GetAwaiter().GetResult();
            }
            catch (TimeoutException e)
            {
                Console.Error.WriteLine(
                    "IntegrationTestFixture: a projection coordinator did not stop in time while releasing derived "
                    + $"hosts (#1171). Disposal carries on.{Environment.NewLine}{e}");
            }

        }

        var failures = new List<Exception>();
        FastEndpointsResolver.Exclusively(() =>
        {
            failures.AddRange(DisposeEach(doomed, $"when {owner} derived its first host"));
            FastEndpointsResolver.RepairFromFallbacks();
        });

        if (failures.Count > 0)
        {
            throw new AggregateException(
                $"IntegrationTestFixture: {failures.Count} derived host(s) failed to dispose (#1171).", failures);
        }

        return doomed.Count;
    }

    /// <summary>
    /// Marks and disposes each host, carrying on past one that throws so the rest still stop.
    /// </summary>
    private static List<Exception> DisposeEach(IEnumerable<DerivedHost> hosts, string when)
    {
        var failures = new List<Exception>();
        foreach (var host in hosts)
        {
            host.MarkReleased(when);
            try
            {
                host.Dispose();
            }
            catch (Exception e)
            {
                failures.Add(e);
            }
        }

        return failures;
    }

    private static string? OwnerOf(IServiceProvider services)
    {
        try
        {
            return services.GetService<DerivedHostOwner>()?.Owner;
        }
        catch (ObjectDisposedException)
        {
            return null;
        }
    }

    public string ConnectionString => _postgresContainer.GetConnectionString().Replace("localhost", "127.0.0.1").Replace("Host=", "Server=") + PoolingSetting;

    /// <summary>
    /// Unpooled by default, so every session pays a fresh connection and a SCRAM handshake. Set
    /// <c>BARAKO_TEST_POOLING=1</c> to pool, to measure what that costs. Off by default because a
    /// pooled connection keeps session state between requests.
    /// </summary>
    private static string PoolingSetting =>
        Environment.GetEnvironmentVariable("BARAKO_TEST_POOLING") == "1"
            ? ";Pooling=true;Maximum Pool Size=10;Connection Idle Lifetime=10"
            : ";Pooling=false";

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        // Every host of this process shares Serilog's static logger, and a test may have put its own
        // on it. Program leaves it alone for a host that says so. A host setting, not an in-memory
        // source below: Program reads it before those sources are added.
        builder.UseSetting("Serilog:PreserveStaticLogger", "true");

        // The database, as a host setting too. A command-line value outranks the process variables
        // StartAgainstOwnDatabase sets, so a host reads its own fixture's container whatever another
        // fixture does to the environment meanwhile.
        builder.UseSetting("DATABASE_URL", ConnectionString);

        // The host's own scratch janitor does its one pass at start and then sleeps a day, so the tests that drive a
        // janitor over rows they made are not raced by it. A setting, not a configuration source: the janitor's interval
        // is read while the services are added, before a source added in ConfigureAppConfiguration exists.
        builder.UseSetting("Config:Tests:JanitorSeconds", "86400");

        builder.ConfigureAppConfiguration((ctx, config) =>
        {
            config.AddInMemoryCollection(new Dictionary<string, string?>
            {
                { "ConnectionStrings:DefaultConnection", ConnectionString },
                { "JWT:Key", JwtKey },
                { "JWT:Issuer", "BarakoTest" },
                { "JWT:Audience", "BarakoClient" },
                // The OpenAPI document is a shipped artifact (tags group a generated client, and the
                // delivery paths are generated per tenant), so tests assert against it. Explicit
                // rather than relying on ASPNETCORE_ENVIRONMENT, which is process-global and set by
                // whichever factory happened to construct last.
                { "Swagger:Enabled", "true" },
                // Seeded the way a deployment with no database row yet seeds it, so the precedence
                // tests have a configured value for a stored one to beat, and a value to fall back
                // to when the stored one is cleared.
                { "Email:ApiKey", ConfiguredEmailKey },
                // Deliberately not the JWT key. ConnectorOptions.Validate refuses a Connectors:Key
                // that matches another control's, so the test host proves that rule holds every run.
                { "Connectors:Key", "test-connectors-key-that-is-its-own-and-long-enough" },
                { "Feeds:SiteUrl", "https://test.example.com" },
                { "Feeds:Paths:sitemap_paths", "/articles/{slug}" },
                // The collection sync schedule is off here, and the tests that cover it drive the
                // sweep themselves. Left on, every host in the run would sweep every tenant once a
                // minute for ninety minutes, running whichever sync a test had just configured at a
                // moment the test did not choose.
                { "CollectionSyncs:Enabled", "false" },
                // The hosted outbox sender is removed below, so this is a second line of defence for
                // a test that builds a sender from the host's configuration. PublishActionTests
                // drives delivery itself.
                { barakoCMS.Features.Workflows.Outbox.OutboxSender.PollSecondsKey, "3600" },
                // The CDN purge sender waits ten minutes before it takes a row and polls once an hour, so a
                // host left over from another class never sends a purge a purge test is waiting on. The
                // purge tests drive the sender themselves with a clock past the window.
                { "Delivery:CdnPurge:DebounceMs", "600000" },
                { "Delivery:CdnPurge:PollSeconds", "3600" },
                // The job queue, tuned for a test run: a retry waits nothing, so a job that fails
                // five times dead-letters in seconds. The backoff arithmetic itself is
                // JobBackoffTests, a unit test.
                //
                // The storage probe keeps its default of a minute. Every host a test builds with
                // WithSettings stays alive for the rest of the run (see WithSetting), and each one
                // runs a worker per command type that opens an unpooled connection on every probe.
                // At one second that was two connections a second per host, times the ninety-odd
                // hosts a full run accumulates, against the hundred postgres:16 allows: a new
                // host's schema apply then failed to connect, Program.cs logged the failure and
                // returned, and WebApplicationFactory reported a server that had never started. A
                // test that waits on a retry wakes the worker itself instead; see
                // TransactionalEnqueueTests.WaitForDeadLetterAsync.
                //
                // The lease is short for the same test: a claim the worker drops (that method says
                // how) is picked up again once the lease has passed, and no handler here runs for
                // more than a few seconds.
                { "Jobs:BackoffBaseSeconds", "0" },
                { "Jobs:LeaseSeconds", "5" },
                // Pages runs over its own probe type, so no other test's "page" entries meet its rules.
                { "Modules:Pages:ContentType", "pagetreeprobe" },
                { "Modules:Pages:MaxDepth", "3" },
                { "Modules:Pages:ReservedSlugs:0", "api" },
                { "Modules:Pages:ReservedSlugs:1", "Blog" },
                { "Modules:Pages:ReservedSlugs:2", "admin" },
            });
        });

        // The test project references the Files module, so FastEndpoints discovers its endpoints.
        // Register the module's services + schema so those endpoints can activate (Postgres storage;
        // S3 stays dormant with no Files:S3 config). This also gives us a host that can test the
        // Files endpoints end to end.
        //
        // By hand, and with module discovery off for the process (see DiscoveryDefault), so this
        // host registers no IBarakoModule singletons: ModulesEndpointTests uses it as a deployment
        // running no modules, and the fakes below stand in for the real clients.
        builder.ConfigureServices((ctx, services) =>
        {
            // Its own metrics registry, so two hosts in one process do not write to the same series.
            services.UseIsolatedMetricsRegistry();

            // Fails a test that queues a job from a class the serial list does not name, on every host
            // the fixture builds, derived ones included. See JobRunLedger.
            services.ConfigureMarten(opts => opts.Listeners.Add(new JobRunGuardListener(_jobs)));

            // Let a test choose its own client IP so the auth rate limiter (5 attempts /
            // 15 min per IP) partitions per test instead of sharing one loopback bucket.
            // Without this, xunit v3 ordering packs enough auth calls into one window that a
            // later login gets 429 and a test asserting success fails. See TestRemoteIpFilter.
            services.AddSingleton<Microsoft.AspNetCore.Hosting.IStartupFilter, TestRemoteIpFilter>();

            // The background scheduler does not run in tests.
            //
            // It waits thirty seconds after startup and then sweeps every minute, publishing
            // whatever is due. Every scheduling test drives SweepTenantAsync directly, so it adds
            // nothing, and it is a third writer nobody asked for: it can publish a test's draft
            // between the arrange and the act, or collide with a sweep a test is running itself.
            //
            // That is why #424 failed only in CI. A class in isolation finishes inside the thirty
            // second delay, so the timer never fires and the test passes every time locally. A full
            // suite runs for six minutes and gets six sweeps, any of which can land on a test's
            // item. Both recorded failure modes are consistent with it: a title reverted to v1 when
            // the sweeper published before the editor committed, and a document saying Draft against
            // a stream replaying to Published when it published after.
            //
            // Removed by implementation type rather than by clearing IHostedService, which would
            // also take the projection daemon and anything a module registers. The assertion below
            // is the point: a rename or a re-registration must fail here rather than quietly restore
            // the timer and make the suite intermittent again.
            var sweeper = services.SingleOrDefault(d =>
                d.ImplementationType == typeof(barakoCMS.Infrastructure.Services.ScheduledContentService));
            if (sweeper is null)
            {
                throw new InvalidOperationException(
                    "ScheduledContentService is no longer registered the way this fixture expects, so "
                  + "the background sweeper may still be running in tests. See #424.");
            }

            services.Remove(sweeper);

            // The retention sweep, for the same reason and with the same assertion. It deletes
            // finished workflow runs, so leaving it running would let it delete a run a test had just
            // created and asserted on, and the failure would look like the runner losing work.
            var retention = services.SingleOrDefault(d =>
                d.ImplementationType == typeof(barakoCMS.Features.Workflows.WorkflowRunRetentionService));
            if (retention is null)
            {
                throw new InvalidOperationException(
                    "WorkflowRunRetentionService is no longer registered the way this fixture expects, "
                  + "so the retention sweep may still be running in tests and deleting their runs.");
            }

            services.Remove(retention);

            // The rollup sweep, for the same reason: it marks the headers of every tenant by the
            // real clock, so a test that reads the marks it expects would find the sweep's too.
            // The rollup sweep tests run RollupSweep themselves, on a fixed clock.
            var rollupSweep = services.SingleOrDefault(d =>
                d.ImplementationType == typeof(barakoCMS.Infrastructure.Rollups.RollupSweepService));
            if (rollupSweep is null)
            {
                throw new InvalidOperationException(
                    "RollupSweepService is no longer registered the way this fixture expects, "
                  + "so the rollup sweep may still be marking headers in tests.");
            }

            services.Remove(rollupSweep);

            // The delivery log sweep, for the same reason: it would delete a row a test seeded as
            // old on purpose to prove the sweep removes it.
            var deliveryRetention = services.SingleOrDefault(d =>
                d.ImplementationType == typeof(barakoCMS.Features.WebhookDeliveries.WebhookDeliveryRetentionService));
            if (deliveryRetention is null)
            {
                throw new InvalidOperationException(
                    "WebhookDeliveryRetentionService is no longer registered the way this fixture expects, "
                  + "so the delivery log sweep may still be running in tests.");
            }

            services.Remove(deliveryRetention);

            // The job dead letter sweep, for the same reason: a test seeds old dead letters on
            // purpose to prove the sweep removes them, and drives the sweep itself.
            var jobRetention = services.SingleOrDefault(d =>
                d.ImplementationType == typeof(barakoCMS.Infrastructure.Jobs.JobDeadLetterRetentionService));
            if (jobRetention is null)
            {
                throw new InvalidOperationException(
                    "JobDeadLetterRetentionService is no longer registered the way this fixture expects, "
                  + "so the job dead letter sweep may still be running in tests.");
            }

            services.Remove(jobRetention);

            // The idempotency key sweep, for the same reason: a test seeds expired records on
            // purpose to prove the sweep removes them, and drives the sweep itself.
            var idempotencyRetention = services.SingleOrDefault(d =>
                d.ImplementationType == typeof(barakoCMS.Infrastructure.Services.IdempotencyRetentionService));
            if (idempotencyRetention is null)
            {
                throw new InvalidOperationException(
                    "IdempotencyRetentionService is no longer registered the way this fixture expects, "
                  + "so the idempotency key sweep may still be running in tests.");
            }

            services.Remove(idempotencyRetention);

            // The deleted object sweep, for the same reason: it erases what a test deleted on
            // purpose and is waiting to restore or erase itself, and the tests that cover it run
            // the sweep on a fixed clock.
            var deletedObjectRetention = services.SingleOrDefault(d =>
                d.ImplementationType == typeof(barakoCMS.Infrastructure.Retention.DeletedObjectRetentionService));
            if (deletedObjectRetention is null)
            {
                throw new InvalidOperationException(
                    "DeletedObjectRetentionService is no longer registered the way this fixture expects, "
                  + "so the deleted object sweep may still be running in tests.");
            }

            services.Remove(deletedObjectRetention);

            // The startup pass that redacts stored execution logs, for the same reason: it would
            // rewrite a log a test seeded unredacted on purpose, before the test gets to look at it.
            var logRedaction = services.SingleOrDefault(d =>
                d.ImplementationType == typeof(barakoCMS.Features.Workflows.WorkflowExecutionLogRedactionService));
            if (logRedaction is null)
            {
                throw new InvalidOperationException(
                    "WorkflowExecutionLogRedactionService is no longer registered the way this fixture expects, "
                  + "so it may still rewrite logs tests seed unredacted.");
            }

            services.Remove(logRedaction);

            // The outbox sender, for the same reason as the runner below: every derived host shares
            // this database, and a host starting sweeps every tenant at once. That sweep leases a
            // message a test just queued, or sends it through the host's own guarded transport, which
            // refuses the test's loopback listener, so the test's own delivery finds nothing due
            // (#1389). The tests that cover delivery build an OutboxSender and call DeliverDueAsync
            // themselves, and none waits on a background send.
            var outboxSender = services.SingleOrDefault(d =>
                d.ImplementationType == typeof(barakoCMS.Features.Workflows.Outbox.OutboxSender));
            if (outboxSender is null)
            {
                throw new InvalidOperationException(
                    "OutboxSender is no longer registered the way this fixture expects, so a host's "
                  + "sweep may still reach messages tests queue. See #1389.");
            }

            services.Remove(outboxSender);

            // Only this fixture's own host runs the workflow runner. Every host a test derives with
            // WithWebHostBuilder shares this database and lives until another class derives a host, and each
            // one polled the queue with its own services: its own recording transport, or the mock
            // or failing one a test put there. A run a test queued could be claimed by any of them,
            // so its email landed in a recorder nobody reads, or failed on a provider the test never
            // chose. The fixture is always built first, in InitializeAsync, so any later build is a
            // derived host. A test that needs a particular host to run an attempt builds a
            // WorkflowRunner on that host's services and calls RunOnceAsync.
            if (Interlocked.Increment(ref _hostsBuilt) > 1)
            {
                var runner = services.SingleOrDefault(d =>
                    d.ImplementationType == typeof(barakoCMS.Features.Workflows.WorkflowRunner));
                if (runner is null)
                {
                    throw new InvalidOperationException(
                        "WorkflowRunner is no longer registered the way this fixture expects, so derived "
                      + "hosts may be claiming runs queued on the fixture.");
                }

                services.Remove(runner);
            }

            new BarakoCMS.Files.FilesModule().ConfigureServices(services, ctx.Configuration);
            ConfigureOnHost(services, new BarakoCMS.Files.FilesModule());

            // Files.S3 after Files, as a host registers it. Dormant with no bucket configured, so
            // every other test still stores in Postgres; it is here for the S3 provider a tenant can
            // choose through /api/settings/storage, and for the keys a derived host sets.
            new BarakoCMS.Files.S3.S3FilesModule().ConfigureServices(
                services, ctx.Configuration.GetSection("Modules:Files.S3"));

            // AI module: register its schema/endpoints, but swap the Ollama client for a deterministic
            // fake so the search tests run without an embedding backend.
            new BarakoCMS.AI.AiModule().ConfigureServices(services, ctx.Configuration.GetSection("Modules:AI"));
            ConfigureOnHost(services, new BarakoCMS.AI.AiModule());
            services.RemoveAll<BarakoCMS.AI.IEmbeddingClient>();
            services.AddSingleton<BarakoCMS.AI.IEmbeddingClient, FakeEmbeddingClient>();

            // The fixture module: a capability, a content hook and a gated endpoint for the tests
            // of core mechanisms that need a module and not a domain.
            new BarakoCMS.Testing.Fixture.FixtureModule().ConfigureServices(services, ctx.Configuration);

            // Diagnostics: the test project references it, so FastEndpoints already discovers
            // /api/client-errors — register its schema too so those endpoints can actually run.
            ConfigureOnHost(services, new BarakoCMS.Diagnostics.DiagnosticsModule());

            // Pages: its hook guards the probe type configured above, and its three endpoints read
            // the same options. Registered with its own section, as the host scopes it.
            new BarakoCMS.Pages.PagesModule().ConfigureServices(services, ctx.Configuration.GetSection("Modules:Pages"));

            // A data source of the test project's own, gated on a capability Admin holds, so the
            // data source list has one a caller without it must not see.
            services.AddSingleton<barakoCMS.Core.Interfaces.IBlockDataSource, BarakoCMS.Tests.ProbeBlockDataSource>();

            // Portability: its contents section, so a bundle applies through the config engine. Called
            // through IBarakoModule, the way the host calls every module's ConfigureServices.
            ((barakoCMS.Modules.IBarakoModule)new BarakoCMS.Portability.PortabilityModule()).ConfigureServices(services, ctx.Configuration);

            // Diagnostics: the incidents view reads its sources from the container, and the report
            // endpoint hands reports to the forwarder, which stays off unless a test turns it on.
            // Scoped to its own section, as the host scopes it.
            new BarakoCMS.Diagnostics.DiagnosticsModule().ConfigureServices(services, ctx.Configuration.GetSection("Modules:Diagnostics"));

            // FeatureFlags: /api/feature-flags is anonymous, so which keys it hands out is a test
            // this project has to be able to run.
            new BarakoCMS.FeatureFlags.FeatureFlagsModule().ConfigureServices(services, ctx.Configuration);
            ConfigureOnHost(services, new BarakoCMS.FeatureFlags.FeatureFlagsModule());

            // ExternalAuth: the OAuth start/callback endpoints are anonymous, so what they refuse
            // is only checkable over real HTTP. ConfigureServices gives them IHttpClientFactory.
            new BarakoCMS.ExternalAuth.ExternalAuthModule().ConfigureServices(services, ctx.Configuration);
            ConfigureOnHost(services, new BarakoCMS.ExternalAuth.ExternalAuthModule());

            // Import: its analyze keeps the sheet in a document of the module's, so the schema is
            // registered here. Its services are not: the sweep of expired sheets is driven by the
            // tests that cover it, and a hosted one would delete a row a test just aged on purpose.
            ConfigureOnHost(services, new BarakoCMS.Import.ImportModule());

            // The throwing action WorkflowRunTests uses, registered on the shared fixture rather
            // than only on the host that test builds. The fixture's hosted runner polls the same
            // database and can claim the attempt first; without the action registered here it
            // records "No handler is registered for action type" instead of the exception the test
            // is about.
            services.AddScoped<barakoCMS.Features.Workflows.IWorkflowAction, BarakoCMS.Tests.Features.Workflows.ThrowingRunnerAction>();
            services.AddScoped<barakoCMS.Features.Workflows.IWorkflowAction, BarakoCMS.Tests.Features.Workflows.CredentialEchoAction>();
            services.AddScoped<barakoCMS.Features.Workflows.IWorkflowAction, BarakoCMS.Tests.Features.Workflows.SelfResolvingRunnerAction>();
            services.AddScoped<barakoCMS.Features.Workflows.IWorkflowAction, BarakoCMS.Tests.Features.Workflows.DeletedEchoAction>();
            services.AddScoped<barakoCMS.Features.Workflows.IWorkflowAction, BarakoCMS.Tests.Features.Workflows.CountingRunnerAction>();
            services.AddScoped<barakoCMS.Features.Workflows.IWorkflowAction, BarakoCMS.Tests.Features.Workflows.DrainProbeAction>();
            services.AddScoped<barakoCMS.Features.Workflows.IWorkflowAction, BarakoCMS.Tests.Features.Workflows.SendOnceRunnerAction>();
            services.AddScoped<barakoCMS.Modules.IWorkflowRunFailureHandler, BarakoCMS.Tests.Features.Workflows.RecordingFailureHandler>();
            services.AddScoped<barakoCMS.Features.Workflows.IWorkflowAction, BarakoCMS.Tests.Features.Workflows.HookedRunnerAction>();
            services.AddScoped<barakoCMS.Features.Workflows.IWorkflowAction, BarakoCMS.Tests.Features.Workflows.SlowRunnerAction>();
            services.AddScoped<barakoCMS.Features.Workflows.IWorkflowAction, BarakoCMS.Tests.Features.Workflows.MeteredRunnerAction>();
            services.AddScoped<barakoCMS.Features.Workflows.IWorkflowAction, BarakoCMS.Tests.Features.Workflows.OutputRunnerAction>();
            services.AddScoped<barakoCMS.Features.Workflows.IWorkflowAction, BarakoCMS.Tests.Features.Workflows.RecordingRunnerAction>();
            services.AddScoped<barakoCMS.Features.Workflows.IWorkflowAction, BarakoCMS.Tests.Features.Workflows.FileRunnerAction>();
            services.AddScoped<barakoCMS.Features.Workflows.IWorkflowAction, BarakoCMS.Tests.Features.Workflows.UndeclaredFileRunnerAction>();
            services.AddScoped<barakoCMS.Features.Workflows.IWorkflowAction, BarakoCMS.Tests.Features.Workflows.ManyFilesRunnerAction>();
            services.AddScoped<barakoCMS.Features.Workflows.IWorkflowAction, BarakoCMS.Tests.Features.Workflows.SavedFileRunnerAction>();
            services.AddScoped<barakoCMS.Features.Workflows.IWorkflowAction, BarakoCMS.Tests.Features.Workflows.NullFilesRunnerAction>();
            services.AddScoped<barakoCMS.Features.Workflows.IWorkflowAction, BarakoCMS.Tests.Features.Workflows.AttemptHistoryRunnerAction>();
            services.ConfigureMarten(opts => opts.Listeners.Add(new BarakoCMS.Tests.Features.Workflows.RunnerSaveRaceListener()));
            services.AddScoped<barakoCMS.Features.Workflows.IWorkflowAction, BarakoCMS.Tests.Features.Workflows.CreatingRunnerAction>();
            // A second executor, so a test can route a workflow away from the built-in runner.
            services.AddSingleton<barakoCMS.Features.Workflows.IWorkflowExecutor, BarakoCMS.Tests.Features.Workflows.ElsewhereExecutor>();

            // Email transport, replacing the mock core registers, which delivers nothing and keeps
            // nothing. Registration needs the opposite: a test has to be able to read a token that
            // only exists in an email.
            services.RemoveAll<barakoCMS.Core.Interfaces.IEmailService>();
            services.AddSingleton<RecordingEmailService>();

            // Every host this fixture or a test derived from it starts, so teardown can stop each
            // one's projection coordinator before the host's own stop reaches it (#1063).
            services.AddHostedService(sp => new StartedHostTracker(_startedHosts, sp, RequireOwnDatabaseAsync));
            services.AddSingleton<barakoCMS.Core.Interfaces.IEmailService>(
                sp => sp.GetRequiredService<RecordingEmailService>());

            // FastEndpoints 8 discovers endpoints eagerly inside AddFastEndpoints, which ran in
            // Program.cs before any module assembly above was loaded, so none of the module
            // endpoints exist in that scan. Re-register with the module assemblies explicit;
            // FE registers EndpointData with a plain AddSingleton, so this last one wins.
            //
            // It skips the assemblies core's scan skips. LegacyModuleHostTests loads one that
            // cannot load into this process, and without the filter every later host fails here.
            // The unmarked probe is left out too: it is loaded by any test that runs discovery, and
            // its endpoint needs a service no host here registers. So is the Kubernetes module,
            // for the same reason: this host does not register it, any test that touches the
            // assembly loads it, and when it is loaded before this host starts the scan finds its
            // endpoint, which asks for a monitor nobody added, and the host never starts.
            services.AddFastEndpoints(o =>
            {
                o.Assemblies = ModuleEndpointAssemblies;
                o.AssemblyFilter = a => a != typeof(ContractOnlyProbe.UnmarkedProbeModule).Assembly
                    && a != typeof(BarakoCMS.Kubernetes.KubernetesModule).Assembly
                    && barakoCMS.Extensions.ServiceCollectionExtensions.LoadsOrIsSkipped(a);
            });
        });
    }

    /// <summary>
    /// Every module assembly whose endpoints this host serves. Named rather than inlined so a test
    /// that has to rebuild the host cannot quietly serve a smaller API than the fixture does.
    /// </summary>
    public static readonly System.Reflection.Assembly[] ModuleEndpointAssemblies =
    [
        typeof(BarakoCMS.Files.FilesModule).Assembly,
        typeof(BarakoCMS.AI.AiModule).Assembly,
        typeof(BarakoCMS.Testing.Fixture.FixtureModule).Assembly,
        typeof(BarakoCMS.Diagnostics.DiagnosticsModule).Assembly,
        typeof(BarakoCMS.Pages.PagesModule).Assembly,
        typeof(BarakoCMS.FeatureFlags.FeatureFlagsModule).Assembly,
        // Portability owns no documents of its own, so beside its endpoints it needs only the
        // config section it registers, which ConfigureWebHost adds.
        typeof(BarakoCMS.Portability.PortabilityModule).Assembly,
        typeof(BarakoCMS.ExternalAuth.ExternalAuthModule).Assembly,
        typeof(BarakoCMS.Import.ImportModule).Assembly,
    ];

    /// <summary>
    /// What the host tried to email, for the flows whose only output is a message. Valid for clients
    /// made with <c>CreateClient()</c>; a host built by <c>WithWebHostBuilder</c> has its own.
    /// </summary>
    public RecordingEmailService Email => Services.GetRequiredService<RecordingEmailService>();

    /// <summary>
    /// Runs before the class is built, so a job saved by its constructor or InitializeAsync is blamed
    /// on it too.
    /// </summary>
    public void OnTestStarting(IXunitTest test) => _jobs.Begin(test.TestCase.TestClass.TestClassName);

    /// <summary>
    /// Fails the test that tried to queue a job from a class outside the serial list. xunit runs this
    /// inside the test's own exception aggregator, so a throw here is the test's failure.
    /// </summary>
    public void OnTestFinished(IXunitTest test)
    {
        if (_jobs.End(test.TestCase.TestClass.TestClassName) is { } failure)
        {
            throw new InvalidOperationException(failure);
        }
    }

    public async ValueTask InitializeAsync()
    {
        await _postgresContainer.StartAsync();
        _connections = ConnectionPeak.Start(ConnectionString);
        // The database variables are not set here. Two fixtures initialise at the same time, and a write
        // outside HostStart can land between another fixture's host taking the lock and reading them, so
        // that host connects to this container: its seed and every user it stores go to the wrong
        // database while its derived hosts use the right one. StartAgainstOwnDatabase sets them for
        // each start, and ConfigureWebHost names the database as a host setting.
        Environment.SetEnvironmentVariable("SKIP_SEEDER", "true");
        // The Memory health check reads the private memory of the process, and a full run keeps
        // every host it built alive in this one process, which passes the default 4096 MB ceiling.
        // Liveness and readiness then answer 503 for reasons no test chose. An environment
        // variable, because AddBarakoCMS reads the ceiling while it registers the check, before
        // the in-memory settings below are applied. HealthProbeTests proves the check itself still
        // fails at a low ceiling. See #1081.
        Environment.SetEnvironmentVariable("HealthChecks__MaxPrivateMemoryMegabytes", "1048576");

        // Canonical system roles with their well-known ids, before any test runs.
        // xunit v3 changed execution order inside a collection, and
        // several tests create a role named SuperAdmin with a random id when none
        // exists by name; the fixed-id insert that used to run first then dies on
        // the unique name index. Seeding here makes role state order-proof.
        using var scope = Services.CreateScope();
        var store = scope.ServiceProvider.GetRequiredService<IDocumentStore>();
        await using var session = store.LightweightSession();
        foreach (var role in new[]
                 {
                     new barakoCMS.Models.Role { Id = barakoCMS.Data.DataSeeder.SuperAdminRoleId, Name = "SuperAdmin", Description = "Full system access" },
                     new barakoCMS.Models.Role { Id = barakoCMS.Data.DataSeeder.AdminRoleId, Name = "Admin", Description = "Administrator with full access" },
                     // What a database seeded before HR moved behind the demo content still holds.
                     new barakoCMS.Models.Role { Id = barakoCMS.Data.DataSeeder.DemoHrRoleId, Name = "HR", Description = "Human Resources - manage attendance" },
                     new barakoCMS.Models.Role { Id = barakoCMS.Data.DataSeeder.UserRoleId, Name = "User", Description = "Standard user" },
                 })
        {
            var existing = await session.Query<barakoCMS.Models.Role>()
                .FirstOrDefaultAsync(r => r.Name == role.Name);

            // Through the same call the real seeder makes, so a system role here holds what a system
            // role holds in production. Building them by hand without it gave the fixture an "Admin"
            // that carried no capabilities at all, which was invisible while
            // Auth:LegacyRoleFallback let the role name open the gate, and which turned into
            // forty-odd failures the moment that default went off. A test double that does not match
            // the thing it doubles hides exactly the behaviour you are trying to test.
            if (existing is null)
            {
                barakoCMS.Data.DataSeeder.ApplyCapabilityDefaults(role);
                barakoCMS.Data.DataSeeder.GrantSensitiveToSeededHr(role);
                barakoCMS.Data.DataSeeder.MarkPlatform(role);
                session.Store(role);
            }
            else if (barakoCMS.Data.DataSeeder.ApplyCapabilityDefaults(existing)
                     | barakoCMS.Data.DataSeeder.GrantSensitiveToSeededHr(existing)
                     | barakoCMS.Data.DataSeeder.MarkPlatform(existing))
            {
                session.Store(existing);
            }
        }
        await session.SaveChangesAsync();

        // The modules registered above seed too, and a module's capabilities reach the Admin role
        // only from its own seeder, because core cannot name them. Skipping this gave the fixture a
        // host that had every module's endpoints and none of the capabilities those endpoints ask
        // for, which was invisible while the role-name fallback answered instead. BarakoCMS.Suite
        // makes the same call for the same reason, right after the core seeder.
        var modules = DiscoverModules();
        if (modules.Count < 8)
        {
            // Finding almost none means the discovery stopped working rather than that the modules
            // stopped existing, and a fixture that silently seeds nothing is what this replaced.
            throw new InvalidOperationException(
                $"Only {modules.Count} module(s) were discovered to seed. The suite references every "
              + "first-party module, so this is a discovery failure rather than a real answer.");
        }

        foreach (var module in modules)
        {
            using var moduleScope = Services.CreateScope();
            var moduleSession = moduleScope.ServiceProvider.GetRequiredService<IDocumentSession>();
            await module.SeedAsync(new ModuleSeedContext(moduleSession, moduleScope.ServiceProvider, module.Name), CancellationToken.None);
            await moduleSession.SaveChangesAsync();
        }
    }

    /// <summary>
    /// The modules this fixture configures, so it can seed the same ones it wires up.
    /// </summary>
    /// <remarks>
    /// A module's capabilities reach the Admin role only from its own seeder, because core cannot
    /// name them. The fixture configured seven modules' services and seeded none of them, so their
    /// endpoints were present and the capabilities those endpoints ask for were not, which was
    /// invisible while the role-name fallback answered instead.
    ///
    /// Seeded directly rather than through <c>RunBarakoModuleSeedersAsync</c>, which reads
    /// <c>IBarakoModule</c> singletons out of the container. This fixture deliberately registers
    /// none: <see cref="ModulesEndpointTests"/> uses the shared host as a deployment running no
    /// modules, and registering them here would take that case away. Same instances, same seeds,
    /// one list.
    /// </remarks>
    /// <summary>
    /// Every module type the loaded assemblies define, constructed and seeded.
    /// </summary>
    /// <remarks>
    /// A module's capabilities reach the Admin role only from its own seeder, because core cannot
    /// name them. The fixture configured module services and seeded none of them, so their endpoints
    /// were present and the capabilities those endpoints ask for were not, which was invisible while
    /// the role-name fallback answered instead.
    ///
    /// Discovered rather than listed. The first version of this was a hand-written array of eleven,
    /// and it was stale within the day: BarakoCMS.Import gained a capability and a seeder in #494 and
    /// was not in it, so three tests failed on a capability nothing had granted. A list of modules
    /// maintained beside the modules is the same defect the capability gates were changed to stop
    /// relying on.
    /// </remarks>
    private static IReadOnlyList<barakoCMS.Modules.IBarakoModule> DiscoverModules() =>
        AppDomain.CurrentDomain.GetAssemblies()
            .Where(a => a.GetName().Name?.StartsWith("BarakoCMS.", StringComparison.Ordinal) == true)
            .SelectMany(LoadableTypes.In)
            .Where(t => t is { IsAbstract: false, IsInterface: false }
                     && typeof(barakoCMS.Modules.IBarakoModule).IsAssignableFrom(t)
                     && t.GetConstructor(Type.EmptyTypes) is not null)
            .Select(t => (barakoCMS.Modules.IBarakoModule)Activator.CreateInstance(t)!)
            .ToList();


    public new async ValueTask DisposeAsync()
    {
        await StopProjectionCoordinatorsAsync(_startedHosts.Reverse());

        // The hosts first. Stopping one stops the projection daemon and the workflow runner, and with
        // the database already gone those fail their passes and Marten's coordinator threw
        // ObjectDisposedException out of StopAsync, failing every test in the collection.
        // A derived host is not one the root made, so the root's disposal does not reach it.
        List<DerivedHost> derived;
        lock (_derivedGate)
        {
            derived = [.. _derived];
            _derived.Clear();
        }

        var failures = new List<Exception>();
        FastEndpointsResolver.Exclusively(() =>
            failures.AddRange(DisposeEach(derived, "when the fixture was disposed")));

        try
        {
            await base.DisposeAsync();
        }
        catch (Exception e)
        {
            failures.Add(e);
        }

        _fallbacks.Dispose();
        FastEndpointsResolver.RepairFromFallbacks();
        await LogConnectionPeakAsync();
        try
        {
            await _postgresContainer.DisposeAsync();
        }
        catch (Exception e)
        {
            failures.Add(e);
        }

        if (failures.Count > 0)
        {
            throw new AggregateException(
                $"IntegrationTestFixture: {failures.Count} failure(s) while disposing the fixture (#1171).", failures);
        }

        // Anything still up now is a host the fixture lost track of, and the run would have kept
        // it polling.
        var leftover = _startedHosts.Count(IsUp);
        if (leftover > 0)
        {
            throw new InvalidOperationException(
                $"IntegrationTestFixture: {leftover} host(s) were still running after the fixture was disposed (#1171).");
        }
    }

    /// <summary>
    /// One line per container: the most client connections it held, against its limit, so a run
    /// shows how much room is left as hosts and collections are added. See <see cref="ConnectionPeak.Report"/>
    /// for where the line goes.
    /// </summary>
    private async Task LogConnectionPeakAsync()
    {
        if (_connections is not { } sampler)
        {
            return;
        }

        await sampler.DisposeAsync();
        sampler.Report(MaxConnections, _startedHosts.Count);
    }

    /// <summary>
    /// Runs the body with the workflow runner of every host that is up stopped, and starts them again
    /// afterwards.
    /// </summary>
    /// <remarks>
    /// Not only this fixture's own host. A host a test class derived stays alive until another class
    /// derives one, and its hosted runner polls this same database. Left running it claims runs a
    /// later class seeds, and its failure handlers and scans change what that class counts (#1301).
    /// </remarks>
    internal async Task WithWorkflowRunnersPausedAsync(Func<Task> body, CancellationToken ct)
    {
        var runners = _startedHosts
            .Where(IsUp)
            .SelectMany(sp => sp.GetServices<Microsoft.Extensions.Hosting.IHostedService>())
            .OfType<barakoCMS.Features.Workflows.WorkflowRunner>()
            .Distinct()
            .ToList();

        var stopped = new List<barakoCMS.Features.Workflows.WorkflowRunner>();

        try
        {
            foreach (var runner in runners)
            {
                await runner.StopAsync(ct);
                stopped.Add(runner);
            }

            await body();
        }
        finally
        {
            // Not the test's token: the runner's loop is linked to the one it is started with, and
            // this one is cancelled when the test ends.
            foreach (var runner in stopped)
            {
                await runner.StartAsync(CancellationToken.None);
            }
        }
    }

    private static bool IsUp(IServiceProvider services)
    {
        try
        {
            services.GetService<Microsoft.Extensions.Hosting.IHostApplicationLifetime>();
            return true;
        }
        catch (ObjectDisposedException)
        {
            return false;
        }
    }

    /// <summary>
    /// Stops the projection coordinator of every host that started, before any host stops (#1063).
    /// </summary>
    /// <remarks>
    /// <para>
    /// JasperFx.Events 2.75.2, <c>ProjectionCoordinatorBase.stopRunnerAsync</c>: line 151 returns when
    /// there is no loop, line 155 cancels the loop's token source, and lines 160 and 161 dispose it and
    /// clear the field, with no lock around any of it. A disposed source at line 155 can only be one
    /// another stop of the same coordinator disposed while this one was already past line 151, so the
    /// throw on 2 October, out of the host's own stop inside <c>WebApplicationFactory.DisposeAsync</c>,
    /// was two stops of one coordinator overlapping.
    /// </para>
    /// <para>
    /// Stopping each coordinator here, once and awaited, while every host and the database are still
    /// up, leaves the field cleared before the host's stop, anything that stop sets off, or the
    /// container's disposal of the coordinator calls it again. Each of those then returns at line 151
    /// and touches no token source. Nothing in barakoCMS starts a coordinator again after that: nothing
    /// calls <c>ResumeAsync</c>.
    /// </para>
    /// <para>
    /// Only one throw is caught: an <see cref="ObjectDisposedException"/> from a coordinator's stop is
    /// written to stderr and teardown carries on. Anything else, a timeout included, still fails the
    /// collection.
    /// </para>
    /// </remarks>
    private static async Task StopProjectionCoordinatorsAsync(IEnumerable<IServiceProvider> hosts)
    {
        foreach (var services in hosts)
        {
            Marten.Events.Daemon.Coordination.IProjectionCoordinator? coordinator;
            try
            {
                coordinator = services.GetService<Marten.Events.Daemon.Coordination.IProjectionCoordinator>();
            }
            catch (ObjectDisposedException)
            {
                // A host a test disposed itself, which stopped its coordinator on the way.
                continue;
            }

            if (coordinator is null)
            {
                continue;
            }

            try
            {
                await coordinator.StopAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(30));
            }
            catch (ObjectDisposedException e)
            {
                await Console.Error.WriteLineAsync(
                    "IntegrationTestFixture: a projection coordinator threw ObjectDisposedException while stopping "
                    + $"at teardown (#1063). Teardown carries on; no test failed because of it.{Environment.NewLine}{e}");
            }
        }
    }

    /// <summary>
    /// Fails the start of a host whose store points at another fixture's container. Without it the
    /// host runs, its writes land somewhere the fixture never reads, and a hundred tests fail on
    /// "Caller not found" and missing capabilities with nothing naming the cause.
    /// </summary>
    /// <remarks>
    /// Compares the Postgres cluster's own identifier, read through the host's store and through this
    /// fixture's connection string. Marten hands out connections that hold no host or port until they
    /// are opened, and the string may be a URI or key-value form, so nothing is parsed here.
    /// </remarks>
    private async Task RequireOwnDatabaseAsync(IServiceProvider services, CancellationToken ct)
    {
        await using var connection = services.GetRequiredService<IDocumentStore>().Storage.Database.CreateConnection();
        await connection.OpenAsync(ct);
        var hosts = await ClusterIdAsync(connection, ct);
        var own = await _ownCluster.Value;
        if (hosts != own)
        {
            throw new InvalidOperationException(
                $"IntegrationTestFixture: a host this fixture built connects to Postgres cluster {hosts}, "
                + $"not to its own container's cluster {own}. Another fixture's host start or environment "
                + "write reached it (see StartAgainstOwnDatabase).");
        }
    }

    private async Task<string> OwnClusterIdAsync()
    {
        await using var connection = new Npgsql.NpgsqlConnection(ConnectionString);
        await connection.OpenAsync();
        return await ClusterIdAsync(connection, CancellationToken.None);
    }

    private static async Task<string> ClusterIdAsync(Npgsql.NpgsqlConnection connection, CancellationToken ct)
    {
        await using var command = new Npgsql.NpgsqlCommand("select system_identifier::text from pg_control_system()", connection);
        return (string)(await command.ExecuteScalarAsync(ct))!;
    }

    /// <summary>Records the provider of a host once it has started, for teardown.</summary>
    private sealed class StartedHostTracker(
        System.Collections.Concurrent.ConcurrentQueue<IServiceProvider> started,
        IServiceProvider services,
        Func<IServiceProvider, CancellationToken, Task> verify) : Microsoft.Extensions.Hosting.IHostedService
    {
        public async Task StartAsync(CancellationToken cancellationToken)
        {
            await verify(services, cancellationToken);
            started.Enqueue(services);
        }

        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    }

    /// <summary>
    /// Creates a JWT token using standard libraries, avoiding FastEndpoints' static ServiceResolver issue.
    /// </summary>
    /// <summary>
    /// A host with one configuration value overridden, for tests about configuration-dependent
    /// behaviour. Null removes the key, which is the case worth testing: a setting nobody set.
    ///
    /// Do not dispose the result. The fixture disposes it once the class that asked for it is done
    /// (see <see cref="WithWebHostBuilder"/>).
    /// </summary>
    public WebApplicationFactory<Program> WithSetting(string key, string? value) =>
        WithSettings(new Dictionary<string, string?> { { key, value } });

    /// <summary>
    /// The same, for behaviour that only appears once several settings agree. Turning a module on
    /// usually takes more than one key, and setting them one host at a time gets you a host that
    /// has the flag but not the URL.
    ///
    /// Do not dispose the result, for the reason given above.
    /// </summary>
    public WebApplicationFactory<Program> WithSettings(IDictionary<string, string?> settings) =>
        WithWebHostBuilder(Settings(settings));

    /// <summary>
    /// <see cref="WithSettings"/> for a host cached where more than one test class reaches it.
    /// Disposed with the fixture rather than with the class that first asked.
    /// </summary>
    public WebApplicationFactory<Program> WithRunScopedSettings(IDictionary<string, string?> settings) =>
        WithRunScopedHost(Settings(settings));

    private static Action<IWebHostBuilder> Settings(IDictionary<string, string?> settings) =>
        b => b.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(settings));

    private readonly Lock _storedCallers = new();
    private readonly Dictionary<string, Task<string>> _storedTokens = new(StringComparer.Ordinal);

    /// <summary>
    /// A token for a user that exists, holding the seeded roles named.
    /// </summary>
    /// <remarks>
    /// <see cref="CreateToken"/> mints role claims and a random <c>UserId</c> with no stored user
    /// behind it. That is not a token this system issues: <c>TokenIssuer</c> mints claims for a user
    /// that exists, and a capability gate answers from the stored user's roles rather than from the
    /// claim. The difference was invisible while <c>Auth:LegacyRoleFallback</c> honoured the role
    /// name, which is exactly why forty-five tests broke the moment it was turned off.
    ///
    /// The role is the seeded one where the seeder made it, so it carries the capabilities the
    /// seeder and the backfill gave it. A name the seeder does not create gets a role with no
    /// capabilities, which is the correct answer and what makes a "wrong role" caller meaningful.
    ///
    /// Cached per role set. <see cref="RoleGateTests"/> records why: a hundred throwaway users sit
    /// at the top of <c>GET /api/users</c>, where other tests read the first row.
    /// </remarks>
    public Task<string> StoredUserTokenAsync(params string[] roleNames)
    {
        var key = string.Join('\u001f', roleNames);

        lock (_storedCallers)
        {
            if (_storedTokens.TryGetValue(key, out var cached))
            {
                return cached;
            }

            var minted = MintForStoredUserAsync(roleNames);
            _storedTokens[key] = minted;
            return minted;
        }
    }

    /// <summary>
    /// A client of this host carrying a bearer token for a stored user holding <paramref name="roleNames"/>.
    /// </summary>
    public async Task<HttpClient> CreateClientAsync(params string[] roleNames)
    {
        var client = CreateClient();
        client.DefaultRequestHeaders.Authorization =
            new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", await StoredUserTokenAsync(roleNames));
        return client;
    }

    private async Task<string> MintForStoredUserAsync(string[] roleNames)
    {
        using var scope = Services.CreateScope();
        var session = scope.ServiceProvider.GetRequiredService<Marten.IDocumentSession>();

        var roleIds = new List<Guid>();
        foreach (var roleName in roleNames)
        {
            // A tenant may own a role of the same name, and a test that stores one (an empty
            // "SuperAdmin" for the legacy-name fallback) must not hand every later caller its
            // empty capabilities. The role without a tenant is the seeded one.
            var named = await session.Query<barakoCMS.Models.Role>()
                .Where(r => r.Name == roleName)
                .ToListAsync();
            var role = named.OrderBy(r => r.TenantSlug is not null).FirstOrDefault();

            // A name the seeder does not create is left alone rather than invented. Such a role
            // holds nothing, so the user reaches nothing through it, which is the answer these
            // callers are for. Creating one would also take the name: role names are uniquely
            // indexed, and tests that create "Editor" through POST /api/roles then fail on a
            // document that this helper quietly made first.
            if (role is not null)
            {
                roleIds.Add(role.Id);
            }
        }

        var userId = Guid.NewGuid();
        session.Store(new barakoCMS.Models.User
        {
            Id = userId,
            Username = $"stored-{userId:n}",
            Email = $"stored-{userId:n}@example.com",
            RoleIds = roleIds,
        });
        await session.SaveChangesAsync();

        // Username as well as UserId, because TokenIssuer mints both and endpoints record the name
        // as the actor. Without it an endpoint that stores who did something reads null here and a
        // real sign-in never would.
        return CreateToken(roleNames, userId.ToString(),
            new Dictionary<string, string> { ["Username"] = $"stored-{userId:n}" });
    }

    public string CreateToken(string[] roles, string? userId = null, Dictionary<string, string>? additionalClaims = null)
    {
        var signingKey = "test-super-secret-key-that-is-at-least-32-chars-long";
        var issuer = "BarakoTest";
        var audience = "BarakoClient";

        var securityKey = new Microsoft.IdentityModel.Tokens.SymmetricSecurityKey(
            System.Text.Encoding.UTF8.GetBytes(signingKey));
        var credentials = new Microsoft.IdentityModel.Tokens.SigningCredentials(
            securityKey, Microsoft.IdentityModel.Tokens.SecurityAlgorithms.HmacSha256);

        var claims = new List<System.Security.Claims.Claim>();

        foreach (var role in roles)
        {
            claims.Add(new System.Security.Claims.Claim(System.Security.Claims.ClaimTypes.Role, role));
        }

        claims.Add(new System.Security.Claims.Claim("UserId", userId ?? Guid.NewGuid().ToString()));

        // Matches what TokenIssuer mints. Without it the session epoch check has nothing to compare
        // against and serves every request, so a test suite using this helper would report the
        // control as working while it did nothing.
        claims.Add(new System.Security.Claims.Claim(
            System.IdentityModel.Tokens.Jwt.JwtRegisteredClaimNames.Iat,
            DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString(System.Globalization.CultureInfo.InvariantCulture)));

        if (additionalClaims != null)
        {
            foreach (var kvp in additionalClaims)
            {
                claims.Add(new System.Security.Claims.Claim(kvp.Key, kvp.Value));
            }
        }

        var token = new System.IdentityModel.Tokens.Jwt.JwtSecurityToken(
            issuer: issuer,
            audience: audience,
            claims: claims,
            expires: DateTime.UtcNow.AddDays(1),
            signingCredentials: credentials);

        return new System.IdentityModel.Tokens.Jwt.JwtSecurityTokenHandler().WriteToken(token);
    }
}
