using System.Net;
using BarakoCMS.Tests.Features.Config;
using barakoCMS.Features.Connectors;
using barakoCMS.Features.Requests;
using barakoCMS.Features.UserGroups;
using barakoCMS.Infrastructure.Retention;
using barakoCMS.Models;
using FluentAssertions;
using Marten;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace BarakoCMS.Tests;

/// <summary>
/// The timed sweep that erases soft-deleted roles, user groups, saved queries, connectors and request
/// definitions once they have been deleted longer than the window (#625).
/// </summary>
/// <remarks>
/// Every test runs the sweep on a fixed clock, scoped to the tenants it made, so a pass cannot touch
/// what another test owns. Every assertion about what is gone first asserts that it existed.
/// </remarks>
[Collection("Integration2")]
public class TimedPurgeSweepTests(IntegrationTestFixture fixture) : IAsyncLifetime
{
    // Roles are swept over the whole deployment, so a role one test keeps would be erased, and
    // counted, by a later test that sweeps at a later clock. Each test removes the roles it seeded.
    private readonly List<Guid> _roles = [];

    private static readonly DateTimeOffset Now = new(2026, 9, 2, 12, 0, 0, TimeSpan.Zero);

    public ValueTask InitializeAsync() => ValueTask.CompletedTask;

    public async ValueTask DisposeAsync()
    {
        if (_roles.Count == 0) return;
        var ids = _roles.ToArray();
        await using var cleanup = Store.LightweightSession();
        cleanup.DeleteWhere<Role>(r => ids.Contains(r.Id));
        await cleanup.SaveChangesAsync(CancellationToken.None);
    }
    private const int Window = 30;
    private const int Batch = 100;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private IDocumentStore Store => fixture.Services.GetRequiredService<IDocumentStore>();
    private IConfiguration Config => fixture.Services.GetRequiredService<IConfiguration>();

    private DeletedObjectRetentionService Service => new(
        Store, Config, NullLogger<DeletedObjectRetentionService>.Instance);

    private static string PartitionsSql(params string[] tenants) =>
        "select unnest(array[" + string.Join(",", tenants.Select(t => $"'{t}'")) + "])";

    private static string NewTenant() => $"del-{Guid.NewGuid():N}"[..20];

    private static DateTime DeletedDaysAgo(int days) => Now.UtcDateTime.AddDays(-days);

    private Task<int> SweepAsync(int days, params string[] tenants) =>
        Service.SweepAsync(Now, days, Batch, PartitionsSql(tenants), Ct);

    private sealed record Seeded(Guid Group, Guid Query, Guid Connector, string ConnectorSlug, Guid Request, string RequestSlug, Guid Role);

    private static string Tag() => Guid.NewGuid().ToString("N")[..10];

    private async Task<Guid> SeedGroupAsync(string tenant, DateTime? deletedAt, string? name = null)
    {
        var group = new UserGroup { Id = Guid.NewGuid(), Name = name ?? "group-" + Tag(), DeletedAt = deletedAt };
        await using var session = Store.LightweightSession(tenant);
        session.Store(group);
        await session.SaveChangesAsync(Ct);
        return group.Id;
    }

    private async Task<Guid> SeedQueryAsync(string tenant, DateTime? deletedAt)
    {
        var query = new QueryDefinition { Id = Guid.NewGuid(), Name = "query", Slug = "q" + Tag(), ContentType = "article", DeletedAt = deletedAt };
        await using var session = Store.LightweightSession(tenant);
        session.Store(query);
        await session.SaveChangesAsync(Ct);
        return query.Id;
    }

    private async Task<(Guid Id, string Slug)> SeedConnectorAsync(string tenant, DateTime? deletedAt, int secrets = 2)
    {
        var connector = new Connector
        {
            Id = Guid.NewGuid(), Name = "connector", Slug = "c" + Tag(), BaseUrl = "https://example.invalid",
            SecretKeys = Enumerable.Range(0, secrets).Select(i => "Key" + i).ToList(), DeletedAt = deletedAt,
        };

        await using var session = Store.LightweightSession(tenant);
        session.Store(connector);
        for (var i = 0; i < secrets; i++)
        {
            session.Store(new ConnectorSecret { Id = Guid.NewGuid(), ConnectorId = connector.Id, Key = "Key" + i, ProtectedValue = "sealed" });
        }

        await session.SaveChangesAsync(Ct);
        return (connector.Id, connector.Slug);
    }

    private async Task<(Guid Id, string Slug)> SeedRequestAsync(string tenant, DateTime? deletedAt)
    {
        var request = new RequestDefinition
        {
            Id = Guid.NewGuid(), Name = "request", Slug = "r" + Tag(), ConnectorSlug = "c" + Tag(), PathTemplate = "/x", DeletedAt = deletedAt,
        };

        await using var session = Store.LightweightSession(tenant);
        session.Store(request);
        await session.SaveChangesAsync(Ct);
        return (request.Id, request.Slug);
    }

    /// <summary>A role of <paramref name="owner"/>. Roles are stored once for the deployment, so no partition is named.</summary>
    private async Task<Guid> SeedRoleAsync(string owner, DateTime? deletedAt)
    {
        var role = new Role { Id = Guid.NewGuid(), Name = "role-" + Tag(), TenantSlug = owner, DeletedAt = deletedAt };
        await using var session = Store.LightweightSession();
        session.Store(role);
        await session.SaveChangesAsync(Ct);
        _roles.Add(role.Id);
        return role.Id;
    }

    /// <summary>
    /// One object of each type. Roles are swept in one pass over the whole deployment, so a test that
    /// seeds an overdue role has to sweep it away, and one that sweeps a partition it did not seed a
    /// role for passes <paramref name="role"/> as false.
    /// </summary>
    private async Task<Seeded> SeedAllAsync(string tenant, DateTime? deletedAt, bool role = true, int secrets = 2)
    {
        var connector = await SeedConnectorAsync(tenant, deletedAt, secrets);
        var request = await SeedRequestAsync(tenant, deletedAt);
        return new Seeded(
            await SeedGroupAsync(tenant, deletedAt), await SeedQueryAsync(tenant, deletedAt), connector.Id, connector.Slug,
            request.Id, request.Slug, role ? await SeedRoleAsync(tenant, deletedAt) : Guid.Empty);
    }

    private async Task<bool> ExistsAsync<T>(string tenant, Guid id) where T : notnull
    {
        await using var session = Store.QuerySession(tenant);
        return await session.LoadAsync<T>(id, Ct) is not null;
    }

    private async Task<int> SecretsAsync(string tenant, Guid connectorId)
    {
        await using var session = Store.QuerySession(tenant);
        return await session.Query<ConnectorSecret>().CountAsync(s => s.ConnectorId == connectorId, Ct);
    }

    private async Task<List<AuditEvent>> AuditAsync(string action, Guid target)
    {
        var id = target.ToString();
        await using var session = Store.QuerySession();
        return (await session.Query<AuditEvent>().Where(e => e.Action == action && e.TargetId == id).ToListAsync(Ct)).ToList();
    }

    private async Task AssertAllExistAsync(string tenant, Seeded s, string because)
    {
        (await ExistsAsync<UserGroup>(tenant, s.Group)).Should().BeTrue(because);
        (await ExistsAsync<QueryDefinition>(tenant, s.Query)).Should().BeTrue(because);
        (await ExistsAsync<Connector>(tenant, s.Connector)).Should().BeTrue(because);
        (await ExistsAsync<RequestDefinition>(tenant, s.Request)).Should().BeTrue(because);
        if (s.Role != Guid.Empty) (await ExistsAsync<Role>(tenant, s.Role)).Should().BeTrue(because);
    }

    [Fact]
    public async Task An_object_deleted_longer_than_the_window_is_erased_with_its_audit_row_and_a_connector_loses_its_secrets()
    {
        var tenant = NewTenant();
        var seeded = await SeedAllAsync(tenant, DeletedDaysAgo(Window + 10));
        await AssertAllExistAsync(tenant, seeded, "the seed has to exist before the sweep means anything");
        (await SecretsAsync(tenant, seeded.Connector)).Should().Be(2, "the connector kept its secrets through the window");

        var erased = await SweepAsync(Window, tenant);

        erased.Should().Be(5);
        (await ExistsAsync<UserGroup>(tenant, seeded.Group)).Should().BeFalse();
        (await ExistsAsync<QueryDefinition>(tenant, seeded.Query)).Should().BeFalse();
        (await ExistsAsync<Connector>(tenant, seeded.Connector)).Should().BeFalse();
        (await ExistsAsync<RequestDefinition>(tenant, seeded.Request)).Should().BeFalse();
        (await ExistsAsync<Role>(tenant, seeded.Role)).Should().BeFalse();
        (await SecretsAsync(tenant, seeded.Connector)).Should().Be(0, "an erase takes the secrets with the connector");

        foreach (var (action, id) in new[]
        {
            ("usergroup.erased", seeded.Group), ("query.erased", seeded.Query), ("connector.erased", seeded.Connector),
            ("request.erased", seeded.Request), ("role.erased", seeded.Role),
        })
        {
            var rows = await AuditAsync(action, id);
            var row = rows.Should().ContainSingle(because: action).Subject;
            row.TenantSlug.Should().Be(tenant);
            row.ActorUsername.Should().Be("retention");
            row.ActorUserId.Should().BeNull();
            row.Metadata.Should().NotBeNull();
            row.Metadata!["reason"].ToString().Should().Be("retention window");
        }
    }

    [Fact]
    public async Task An_object_deleted_inside_the_window_stays_with_its_secrets()
    {
        var tenant = NewTenant();
        var seeded = await SeedAllAsync(tenant, DeletedDaysAgo(Window - 10));
        await AssertAllExistAsync(tenant, seeded, "the seed has to exist before the sweep means anything");

        var erased = await SweepAsync(Window, tenant);

        erased.Should().Be(0);
        await AssertAllExistAsync(tenant, seeded, "ten days left in the window is not past it");
        (await SecretsAsync(tenant, seeded.Connector)).Should().Be(2);
        (await AuditAsync("connector.erased", seeded.Connector)).Should().BeEmpty();
    }

    [Fact]
    public async Task A_live_object_is_never_touched_even_one_whose_deleted_mark_was_set_and_cleared_by_a_restore()
    {
        var tenant = NewTenant();
        var live = await SeedAllAsync(tenant, null);
        var restored = await SeedAllAsync(tenant, DeletedDaysAgo(Window + 100));

        await using (var session = Store.LightweightSession(tenant))
        {
            var group = await session.LoadAsync<UserGroup>(restored.Group, Ct);
            var query = await session.LoadAsync<QueryDefinition>(restored.Query, Ct);
            var connector = await session.LoadAsync<Connector>(restored.Connector, Ct);
            var request = await session.LoadAsync<RequestDefinition>(restored.Request, Ct);
            group!.DeletedAt = null;
            query!.DeletedAt = null;
            connector!.DeletedAt = null;
            request!.DeletedAt = null;
            session.Store(group);
            session.Store(query);
            session.Store(connector);
            session.Store(request);
            await session.SaveChangesAsync(Ct);
        }

        await using (var session = Store.LightweightSession())
        {
            var role = await session.LoadAsync<Role>(restored.Role, Ct);
            role!.DeletedAt = null;
            session.Store(role);
            await session.SaveChangesAsync(Ct);
        }

        await AssertAllExistAsync(tenant, live, "the control: live objects exist");
        await AssertAllExistAsync(tenant, restored, "the control: restored objects exist");

        var erased = await SweepAsync(Window, tenant);

        erased.Should().Be(0);
        await AssertAllExistAsync(tenant, live, "a live object has no deleted mark to age");
        await AssertAllExistAsync(tenant, restored, "a restore cleared the mark, so the old delete date no longer counts");
        (await SecretsAsync(tenant, restored.Connector)).Should().Be(2);
    }

    [Fact]
    public async Task Each_tenant_is_swept_in_its_own_partition_and_a_tenant_outside_the_list_is_left_alone()
    {
        var first = NewTenant();
        var second = NewTenant();
        var outside = NewTenant();
        var inFirst = await SeedAllAsync(first, DeletedDaysAgo(Window + 5));
        var inSecond = await SeedAllAsync(second, DeletedDaysAgo(Window + 5));
        var inOutside = await SeedAllAsync(outside, DeletedDaysAgo(Window + 5), role: false);
        await AssertAllExistAsync(first, inFirst, "seeded");
        await AssertAllExistAsync(second, inSecond, "seeded");

        var erased = await SweepAsync(Window, first, second);

        erased.Should().Be(10, "four tenant documents in each of two tenants, and both tenants' roles");
        foreach (var (tenant, seeded) in new[] { (first, inFirst), (second, inSecond) })
        {
            (await ExistsAsync<UserGroup>(tenant, seeded.Group)).Should().BeFalse();
            (await ExistsAsync<QueryDefinition>(tenant, seeded.Query)).Should().BeFalse();
            (await ExistsAsync<Connector>(tenant, seeded.Connector)).Should().BeFalse();
            (await ExistsAsync<RequestDefinition>(tenant, seeded.Request)).Should().BeFalse();
            (await SecretsAsync(tenant, seeded.Connector)).Should().Be(0);
            (await AuditAsync("usergroup.erased", seeded.Group)).Should().ContainSingle().Which.TenantSlug.Should().Be(tenant);
            (await AuditAsync("connector.erased", seeded.Connector)).Should().ContainSingle().Which.TenantSlug.Should().Be(tenant);
        }

        (await ExistsAsync<UserGroup>(outside, inOutside.Group)).Should().BeTrue("this tenant was not in the pass");
        (await ExistsAsync<Connector>(outside, inOutside.Connector)).Should().BeTrue();
        (await SecretsAsync(outside, inOutside.Connector)).Should().Be(2);
    }

    [Fact]
    public async Task A_deleted_group_is_swept_in_its_own_tenants_pass_and_not_in_another()
    {
        var first = NewTenant();
        var second = NewTenant();
        var group = await SeedGroupAsync(first, DeletedDaysAgo(Window + 5));
        (await ExistsAsync<UserGroup>(first, group)).Should().BeTrue("seeded");

        (await SweepAsync(Window, second)).Should().Be(0, "nothing is deleted in the second tenant's partition");
        (await ExistsAsync<UserGroup>(first, group)).Should().BeTrue();

        (await SweepAsync(Window, first)).Should().Be(1);
        (await ExistsAsync<UserGroup>(first, group)).Should().BeFalse();
    }

    [Fact]
    public async Task The_batch_bound_leaves_the_rest_for_the_next_pass_oldest_first()
    {
        var tenant = NewTenant();
        var ids = new List<Guid>();
        for (var i = 0; i < 5; i++)
        {
            ids.Add(await SeedGroupAsync(tenant, DeletedDaysAgo(Window + 10 + i)));
        }

        // ids[4] is the oldest and ids[0] the newest of the five.
        var service = Service;
        var sql = PartitionsSql(tenant);

        (await service.SweepAsync(Now, Window, 2, sql, Ct)).Should().Be(2);
        (await ExistsAsync<UserGroup>(tenant, ids[4])).Should().BeFalse("the oldest goes first");
        (await ExistsAsync<UserGroup>(tenant, ids[3])).Should().BeFalse();
        (await ExistsAsync<UserGroup>(tenant, ids[2])).Should().BeTrue("three are left for the next pass");
        (await ExistsAsync<UserGroup>(tenant, ids[1])).Should().BeTrue();
        (await ExistsAsync<UserGroup>(tenant, ids[0])).Should().BeTrue();

        (await service.SweepAsync(Now, Window, 2, sql, Ct)).Should().Be(2);
        (await ExistsAsync<UserGroup>(tenant, ids[0])).Should().BeTrue();

        (await service.SweepAsync(Now, Window, 2, sql, Ct)).Should().Be(1);
        (await ExistsAsync<UserGroup>(tenant, ids[0])).Should().BeFalse("the last pass takes the last one");
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public async Task A_window_of_zero_or_less_is_off_and_sweeps_nothing(int days)
    {
        var tenant = NewTenant();
        var seeded = await SeedAllAsync(tenant, DeletedDaysAgo(4000));
        try
        {
            await AssertAllExistAsync(tenant, seeded, "the seed has to exist before the sweep means anything");

            var erased = await SweepAsync(days, tenant);

            erased.Should().Be(0, "zero reads as off, not as erase now");
            await AssertAllExistAsync(tenant, seeded, "an object deleted ten years ago still stays when the sweep is off");
            (await SecretsAsync(tenant, seeded.Connector)).Should().Be(2);
        }
        finally
        {
            // A role this old would be erased by the next test that runs the sweep on, and counted there.
            await using var cleanup = Store.LightweightSession();
            cleanup.DeleteWhere<Role>(r => r.Id == seeded.Role);
            await cleanup.SaveChangesAsync(Ct);
        }
    }

    [Fact]
    public void The_window_defaults_to_thirty_days_and_reads_the_setting()
    {
        DeletedObjectRetentionService.DefaultDays.Should().Be(30);
        DeletedObjectRetentionService.ReadDays(new ConfigurationBuilder().Build()).Should().Be(30);
        DeletedObjectRetentionService.ReadDays(Configured("7")).Should().Be(7);
        DeletedObjectRetentionService.ReadDays(Configured("0")).Should().Be(0);
        DeletedObjectRetentionService.ReadDays(Configured("-1")).Should().Be(-1);
    }

    [Fact]
    public async Task The_hosted_service_does_not_start_a_loop_when_the_window_is_zero()
    {
        // BackgroundService runs all of ExecuteAsync on a background thread from .NET 10, so the task
        // is not finished when StartAsync returns. It is awaited with a limit instead.
        using var disabled = new DeletedObjectRetentionService(
            Store, Configured("0"), NullLogger<DeletedObjectRetentionService>.Instance);
        await disabled.StartAsync(Ct);
        (await Task.WhenAny(disabled.ExecuteTask!, Task.Delay(TimeSpan.FromSeconds(20), Ct))).Should().BeSameAs(
            disabled.ExecuteTask, "zero turns the sweep off, so there is no timer to wait on");
        disabled.ExecuteTask!.IsCompletedSuccessfully.Should().BeTrue();

        using var enabled = new DeletedObjectRetentionService(
            Store, Configured("30"), NullLogger<DeletedObjectRetentionService>.Instance);
        await enabled.StartAsync(Ct);
        await Task.Delay(TimeSpan.FromSeconds(2), Ct);
        enabled.ExecuteTask!.IsCompleted.Should().BeFalse("a window of thirty days leaves the loop waiting on its start delay");
        await enabled.StopAsync(Ct);

        await RemoveMarkerAsync();
    }

    private Task RemoveMarkerAsync() => Service.EnsureEnabledAtAsync(0, Now, Ct);

    [Fact]
    public async Task The_first_start_with_the_sweep_on_writes_the_marker_once_and_turning_it_off_removes_it()
    {
        await RemoveMarkerAsync();
        var service = Service;
        var first = Now;

        (await service.EnsureEnabledAtAsync(30, first, Ct)).Should().Be(first, "the first call with a window stores when it ran");
        (await service.EnsureEnabledAtAsync(30, first.AddDays(5), Ct)).Should().Be(first, "a later call reads it back and does not move it");
        await using (var session = Store.QuerySession())
        {
            (await session.Query<SystemSetting>().CountAsync(x => x.Key == DeletedObjectRetentionService.EnabledAtKey, Ct)).Should().Be(1);
        }

        (await service.EnsureEnabledAtAsync(0, first.AddDays(10), Ct)).Should().BeNull("off keeps no marker");
        await using (var session = Store.QuerySession())
        {
            (await session.Query<SystemSetting>().CountAsync(x => x.Key == DeletedObjectRetentionService.EnabledAtKey, Ct)).Should().Be(0);
        }

        var back = first.AddDays(400);
        (await service.EnsureEnabledAtAsync(30, back, Ct)).Should().Be(back, "back on after an off period starts a full window again");

        await RemoveMarkerAsync();
    }

    [Fact]
    public async Task An_object_deleted_before_the_sweep_was_first_on_waits_a_full_window_from_then()
    {
        var tenant = NewTenant();
        var seeded = await SeedAllAsync(tenant, DeletedDaysAgo(90));
        try
        {
            await AssertAllExistAsync(tenant, seeded, "the seed has to exist before the sweep means anything");
            var sql = PartitionsSql(tenant);

            // The sweep came on today: deleted 90 days ago counts for nothing until a window has passed.
            (await Service.SweepAsync(Now, Window, Batch, sql, Ct, enabledAt: Now)).Should().Be(0);
            (await Service.SweepAsync(Now.AddDays(Window - 1), Window, Batch, sql, Ct, enabledAt: Now)).Should().Be(0);
            await AssertAllExistAsync(tenant, seeded, "a day short of the window since the marker");
            (await SecretsAsync(tenant, seeded.Connector)).Should().Be(2);

            // Once the marker is a window old, the 90 days count.
            (await Service.SweepAsync(Now.AddDays(Window), Window, Batch, sql, Ct, enabledAt: Now)).Should().Be(5);
            (await ExistsAsync<UserGroup>(tenant, seeded.Group)).Should().BeFalse();
            (await ExistsAsync<Connector>(tenant, seeded.Connector)).Should().BeFalse();
            (await SecretsAsync(tenant, seeded.Connector)).Should().Be(0);
        }
        finally
        {
            await using var cleanup = Store.LightweightSession();
            cleanup.DeleteWhere<Role>(r => r.Id == seeded.Role);
            await cleanup.SaveChangesAsync(Ct);
        }
    }

    [Fact]
    public async Task An_object_deleted_after_the_marker_goes_a_window_after_its_own_delete_date()
    {
        var tenant = NewTenant();
        var group = await SeedGroupAsync(tenant, Now.UtcDateTime);
        var sql = PartitionsSql(tenant);

        (await Service.SweepAsync(Now.AddDays(Window - 1), Window, Batch, sql, Ct, enabledAt: Now.AddDays(-100))).Should().Be(0);
        (await ExistsAsync<UserGroup>(tenant, group)).Should().BeTrue();
        (await Service.SweepAsync(Now.AddDays(Window + 1), Window, Batch, sql, Ct, enabledAt: Now.AddDays(-100))).Should().Be(1);
        (await ExistsAsync<UserGroup>(tenant, group)).Should().BeFalse();
    }

    [Fact]
    public void A_window_larger_than_the_cap_is_read_as_the_cap()
    {
        new DeletedObjectRetentionService(Store, Configured("2147483647"), NullLogger<DeletedObjectRetentionService>.Instance)
            .Days.Should().Be(DeletedObjectRetentionService.MaxDays);
    }

    [Fact]
    public async Task A_huge_window_keeps_everything_and_does_not_throw()
    {
        var tenant = NewTenant();
        var group = await SeedGroupAsync(tenant, DeletedDaysAgo(4000));

        (await Service.SweepAsync(Now, int.MaxValue, Batch, PartitionsSql(tenant), Ct)).Should().Be(0);
        (await ExistsAsync<UserGroup>(tenant, group)).Should().BeTrue();

        await using var cleanup = Store.LightweightSession(tenant);
        cleanup.DeleteWhere<UserGroup>(g => g.Id == group);
        await cleanup.SaveChangesAsync(Ct);
    }

    private static IConfiguration Configured(string days) => new ConfigurationBuilder()
        .AddInMemoryCollection(new Dictionary<string, string?> { [DeletedObjectRetentionService.DaysKey] = days })
        .Build();

    private DeletedObjectDeclaration<UserGroup> GroupDeclaration(ILogger logger, Func<UserGroup, bool>? fails = null) => new(
        Store, logger, "user groups", _ => TimeSpan.FromDays(Window), Batch,
        g => g.DeletedAt != null,
        cutoff => g => g.DeletedAt != null && g.DeletedAt < cutoff,
        g => g.DeletedAt, g => g.Id,
        (session, group, ct) => DeletedObjectLock.TakeAsync(session, DeletedObjectLock.GroupKey(group.Id), ct),
        (session, tenantId, group, ct) => fails?.Invoke(group) == true
            ? throw new InvalidOperationException("this one cannot be erased")
            : UserGroupErasure.QueueEraseAsync(session, tenantId, group, null, "retention", "retention window", ct));

    private sealed class ListLogger : ILogger
    {
        public List<LogLevel> Levels { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            lock (Levels) Levels.Add(logLevel);
        }
    }

    private async Task<List<Guid>> SeedGroupsAsync(string tenant, int count)
    {
        var ids = new List<Guid>();
        await using var session = Store.LightweightSession(tenant);
        for (var i = 0; i < count; i++)
        {
            var group = new UserGroup { Id = Guid.NewGuid(), Name = $"many-{i}-{Tag()}", DeletedAt = DeletedDaysAgo(Window + 10) };
            ids.Add(group.Id);
            session.Store(group);
        }

        await session.SaveChangesAsync(Ct);
        return ids;
    }

    private async Task<int> CountAsync(string tenant, List<Guid> ids)
    {
        var present = 0;
        foreach (var id in ids) if (await ExistsAsync<UserGroup>(tenant, id)) present++;
        return present;
    }

    [Fact]
    public async Task A_batch_stops_when_the_sweep_no_longer_holds_its_lock_and_checks_every_few_objects()
    {
        var tenant = NewTenant();
        var ids = await SeedGroupsAsync(tenant, 60);
        var declaration = GroupDeclaration(NullLogger.Instance);
        var checks = 0;
        declaration.BindLease(_ => { checks++; return Task.FromResult(false); });

        await using var session = Store.LightweightSession(tenant);
        var erased = await declaration.SweepAsync(session, tenant, Now, Ct);

        checks.Should().Be(1, "the first check comes after the first few objects, and a lost lock ends the batch");
        erased.Should().Be(DeletedObjectDeclaration<UserGroup>.LeaseCheckEvery);
        (await CountAsync(tenant, ids)).Should().Be(60 - erased, "the rest wait for a pass that holds the lock");
    }

    [Fact]
    public async Task A_shutdown_partway_through_a_batch_stops_it_without_logging_an_error_per_object()
    {
        var tenant = NewTenant();
        await SeedGroupsAsync(tenant, 60);
        var logger = new ListLogger();
        var declaration = GroupDeclaration(logger);
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        declaration.BindLease(_ => { cts.Cancel(); return Task.FromResult(true); });

        await using var session = Store.LightweightSession(tenant);
        var sweep = () => declaration.SweepAsync(session, tenant, Now, cts.Token);

        await sweep.Should().ThrowAsync<OperationCanceledException>();
        logger.Levels.Should().NotContain(LogLevel.Error, "a cancelled call is a shutdown, not a failure of each object left");
    }

    [Fact]
    public async Task An_object_that_cannot_be_erased_is_skipped_and_the_rest_of_its_tenant_and_other_tenants_are_still_swept()
    {
        var failing = NewTenant();
        var other = NewTenant();
        var ids = new Dictionary<string, List<Guid>> { [failing] = [], [other] = [] };
        foreach (var tenant in new[] { failing, other })
        {
            for (var i = 0; i < 2; i++)
            {
                ids[tenant].Add(await SeedGroupAsync(tenant, DeletedDaysAgo(Window + 10 + i)));
            }
        }

        // The oldest group of the failing tenant throws as it is erased.
        var poisoned = ids[failing][1];
        var declaration = GroupDeclaration(NullLogger.Instance, group => group.Id == poisoned);

        var result = await barakoCMS.Infrastructure.Retention.RetentionSweeper.TrySweepAllTenantsAsync(
            Store, Config, 9_000_000_000L + Random.Shared.Next(1, int.MaxValue), PartitionsSql(failing, other),
            [declaration], Now, NullLogger.Instance, "Test", Ct);

        result.Removed.Should().Be(3);
        (await ExistsAsync<UserGroup>(failing, poisoned)).Should().BeTrue("the one that threw is still there for the next pass");
        (await ExistsAsync<UserGroup>(failing, ids[failing][0])).Should().BeFalse("the rest of its tenant was swept");
        (await ExistsAsync<UserGroup>(other, ids[other][0])).Should().BeFalse("another tenant was swept");
        (await ExistsAsync<UserGroup>(other, ids[other][1])).Should().BeFalse();
    }

    private sealed record RaceCase(string LockKey, Guid Id, Func<IDocumentSession, Task> Restore, Func<Task<bool>> IsLive, string Action);

    [Fact]
    public async Task A_role_restored_while_the_sweep_waits_for_it_stays_live()
    {
        var tenant = NewTenant();
        var id = await SeedRoleAsync(tenant, DeletedDaysAgo(Window + 5));
        (await LiveAsync<Role>(null, id, r => r.DeletedAt != null)).Should().BeTrue("seeded deleted");

        await SweepLosesToRestoreAsync(tenant, new RaceCase(
            DeletedObjectLock.RoleKey(id), id,
            holder => RestoreAsync<Role>(holder, id, r => r.DeletedAt = null),
            () => LiveAsync<Role>(null, id, r => r.DeletedAt == null), "role.erased"));
    }

    [Fact]
    public async Task A_group_restored_while_the_sweep_waits_for_it_stays_live()
    {
        var tenant = NewTenant();
        var id = await SeedGroupAsync(tenant, DeletedDaysAgo(Window + 5));

        await SweepLosesToRestoreAsync(tenant, new RaceCase(
            DeletedObjectLock.GroupKey(id), id,
            holder => RestoreAsync<UserGroup>(holder, id, g => g.DeletedAt = null),
            () => LiveAsync<UserGroup>(tenant, id, g => g.DeletedAt == null), "usergroup.erased"));
    }

    [Fact]
    public async Task A_query_restored_while_the_sweep_waits_for_it_stays_live()
    {
        var tenant = NewTenant();
        var id = await SeedQueryAsync(tenant, DeletedDaysAgo(Window + 5));
        var slug = await SlugOfQueryAsync(tenant, id);

        await SweepLosesToRestoreAsync(tenant, new RaceCase(
            DeletedObjectLock.QueryKey(tenant, slug), id,
            holder => RestoreAsync<QueryDefinition>(holder, id, q => q.DeletedAt = null),
            () => LiveAsync<QueryDefinition>(tenant, id, q => q.DeletedAt == null), "query.erased"));
    }

    [Fact]
    public async Task A_connector_restored_while_the_sweep_waits_for_it_stays_live_with_its_secrets()
    {
        var tenant = NewTenant();
        var (id, slug) = await SeedConnectorAsync(tenant, DeletedDaysAgo(Window + 5));

        await SweepLosesToRestoreAsync(tenant, new RaceCase(
            ConnectorLock.Key(tenant, slug), id,
            holder => RestoreAsync<Connector>(holder, id, c => c.DeletedAt = null),
            async () => await LiveAsync<Connector>(tenant, id, c => c.DeletedAt == null) && await SecretsAsync(tenant, id) == 2,
            "connector.erased"));
    }

    [Fact]
    public async Task A_request_restored_while_the_sweep_waits_for_it_stays_live()
    {
        var tenant = NewTenant();
        var (id, slug) = await SeedRequestAsync(tenant, DeletedDaysAgo(Window + 5));

        await SweepLosesToRestoreAsync(tenant, new RaceCase(
            RequestLock.Key(tenant, slug), id,
            holder => RestoreAsync<RequestDefinition>(holder, id, r => r.DeletedAt = null),
            () => LiveAsync<RequestDefinition>(tenant, id, r => r.DeletedAt == null), "request.erased"));
    }

    private static async Task RestoreAsync<T>(IDocumentSession holder, Guid id, Action<T> clear) where T : notnull
    {
        var item = await holder.LoadAsync<T>(id, Ct);
        clear(item!);
        holder.Store(item!);
    }

    private async Task<bool> LiveAsync<T>(string? tenant, Guid id, Func<T, bool> isLive) where T : notnull
    {
        await using var session = tenant is null ? Store.QuerySession() : Store.QuerySession(tenant);
        var item = await session.LoadAsync<T>(id, Ct);
        return item is not null && isLive(item);
    }

    /// <summary>
    /// A holder session takes the object's lock, the sweep starts and waits on it, the holder restores
    /// the object and commits, and the sweep then reads a live object and leaves it. The holder's
    /// commit is what releases the lock.
    /// </summary>
    private async Task SweepLosesToRestoreAsync(string tenant, RaceCase c)
    {
        await using var holder = Store.LightweightSession(tenant);
        await DeletedObjectLock.TakeAsync(holder, c.LockKey, Ct);

        var sweep = SweepAsync(Window, tenant);
        (await WaitingOnAdvisoryLockAsync(c.LockKey)).Should().BeTrue("the sweep takes the object's lock before it reads it again");

        await c.Restore(holder);
        await holder.SaveChangesAsync(Ct);

        (await sweep).Should().Be(0, "the object was restored before the sweep read it under the lock");
        (await c.IsLive()).Should().BeTrue("a restore that won leaves a whole live object");
        (await AuditAsync(c.Action, c.Id)).Should().BeEmpty("nothing was erased, so nothing is audited as erased");
    }

    [Fact]
    public async Task A_restore_route_waits_behind_the_sweeps_lock_and_answers_not_found_once_the_object_is_erased()
    {
        var callers = new ConfigCallers(fixture);
        var tenant = await callers.TenantAsync();
        var client = await callers.SuperAdminAsync(tenant);
        var seeded = await SeedAllAsync(tenant, DeletedDaysAgo(5));
        var slug = await SlugOfQueryAsync(tenant, seeded.Query);

        var cases = new (string Url, string Key, Func<IDocumentSession, Task> Erase)[]
        {
            ($"/api/roles/{seeded.Role}/restore", DeletedObjectLock.RoleKey(seeded.Role),
                async h => await barakoCMS.Features.Roles.RoleErasure.QueueEraseAsync(
                    h, tenant, (await h.LoadAsync<Role>(seeded.Role, Ct))!, null, "retention", null, Ct)),
            ($"/api/user-groups/{seeded.Group}/restore", DeletedObjectLock.GroupKey(seeded.Group),
                async h => await UserGroupErasure.QueueEraseAsync(
                    h, tenant, (await h.LoadAsync<UserGroup>(seeded.Group, Ct))!, null, "retention", null, Ct)),
            ($"/api/queries/{slug}/restore", DeletedObjectLock.QueryKey(tenant, slug),
                async h => await barakoCMS.Features.Queries.QueryErasure.QueueEraseAsync(
                    h, tenant, (await h.LoadAsync<QueryDefinition>(seeded.Query, Ct))!, null, "retention", null, Ct)),
        };

        foreach (var (url, key, erase) in cases)
        {
            await using var holder = Store.LightweightSession(tenant);
            await DeletedObjectLock.TakeAsync(holder, key, Ct);

            var restore = client.PostAsync(url, null, Ct);
            (await WaitingOnAdvisoryLockAsync(key)).Should().BeTrue($"{url} takes the object's lock before it reads");

            await erase(holder);
            await holder.SaveChangesAsync(Ct);

            (await restore).StatusCode.Should().Be(HttpStatusCode.NotFound, $"{url} read after the erase committed");
        }

        (await ExistsAsync<UserGroup>(tenant, seeded.Group)).Should().BeFalse("what was erased is not brought back");
        (await ExistsAsync<QueryDefinition>(tenant, seeded.Query)).Should().BeFalse();
        (await ExistsAsync<Role>(tenant, seeded.Role)).Should().BeFalse();
    }

    [Fact]
    public async Task An_erase_route_waits_behind_the_lock_and_answers_not_found_once_the_object_is_restored()
    {
        var callers = new ConfigCallers(fixture);
        var tenant = await callers.TenantAsync();
        var client = await callers.SuperAdminAsync(tenant);
        var seeded = await SeedAllAsync(tenant, DeletedDaysAgo(5));
        var slug = await SlugOfQueryAsync(tenant, seeded.Query);

        var cases = new (string Url, string Key, Func<IDocumentSession, Task> Restore, Func<Task<bool>> IsLive)[]
        {
            ($"/api/roles/{seeded.Role}/erase", DeletedObjectLock.RoleKey(seeded.Role),
                h => RestoreAsync<Role>(h, seeded.Role, r => r.DeletedAt = null),
                () => LiveAsync<Role>(null, seeded.Role, r => r.DeletedAt == null)),
            ($"/api/user-groups/{seeded.Group}/erase", DeletedObjectLock.GroupKey(seeded.Group),
                h => RestoreAsync<UserGroup>(h, seeded.Group, g => g.DeletedAt = null),
                () => LiveAsync<UserGroup>(tenant, seeded.Group, g => g.DeletedAt == null)),
            ($"/api/queries/{slug}/erase", DeletedObjectLock.QueryKey(tenant, slug),
                h => RestoreAsync<QueryDefinition>(h, seeded.Query, q => q.DeletedAt = null),
                () => LiveAsync<QueryDefinition>(tenant, seeded.Query, q => q.DeletedAt == null)),
        };

        foreach (var (url, key, restore, isLive) in cases)
        {
            await using var holder = Store.LightweightSession(tenant);
            await DeletedObjectLock.TakeAsync(holder, key, Ct);

            var erase = client.DeleteAsync(url, Ct);
            (await WaitingOnAdvisoryLockAsync(key)).Should().BeTrue($"{url} takes the object's lock before it reads");

            await restore(holder);
            await holder.SaveChangesAsync(Ct);

            (await erase).StatusCode.Should().Be(HttpStatusCode.NotFound, $"{url} read after the restore committed, and a live object is not erased");
            (await isLive()).Should().BeTrue($"{url} left the restored object whole");
        }
    }

    [Fact]
    public async Task A_create_over_a_deleted_role_name_waits_for_a_restore_and_does_not_erase_the_restored_role()
    {
        var callers = new ConfigCallers(fixture);
        var tenant = await callers.TenantAsync();
        var client = await callers.SuperAdminAsync(tenant);
        var name = "reuse-" + Tag();
        var id = Guid.NewGuid();
        await using (var session = Store.LightweightSession())
        {
            session.Store(new Role { Id = id, Name = name, TenantSlug = tenant, DeletedAt = DeletedDaysAgo(5) });
            await session.SaveChangesAsync(Ct);
        }

        await using var holder = Store.LightweightSession(tenant);
        await DeletedObjectLock.TakeAsync(holder, DeletedObjectLock.RoleKey(id), Ct);

        var create = client.PostAsJsonAsync("/api/roles", new
        {
            name, description = "d", permissions = Array.Empty<object>(), systemCapabilities = Array.Empty<string>(),
        }, Ct);
        (await WaitingOnAdvisoryLockAsync(DeletedObjectLock.RoleKey(id))).Should().BeTrue("a create over a deleted name locks the role it would erase");

        await RestoreAsync<Role>(holder, id, r => r.DeletedAt = null);
        await holder.SaveChangesAsync(Ct);

        (await create).StatusCode.Should().Be(HttpStatusCode.Conflict, "the name is held by a live role again");
        (await LiveAsync<Role>(null, id, r => r.DeletedAt == null)).Should().BeTrue("the queued delete must not take a role a restore just brought back");
        (await AuditAsync("role.erased", id)).Should().BeEmpty();
    }

    [Fact]
    public async Task Saving_a_query_over_a_deleted_slug_takes_the_object_lock_before_it_reads()
    {
        var callers = new ConfigCallers(fixture);
        var tenant = await callers.TenantAsync();
        var client = await callers.SuperAdminAsync(tenant);
        var id = await SeedQueryAsync(tenant, DeletedDaysAgo(5));
        var slug = await SlugOfQueryAsync(tenant, id);
        var key = DeletedObjectLock.QueryKey(tenant, slug);

        await using (var holder = Store.LightweightSession(tenant))
        {
            await DeletedObjectLock.TakeAsync(holder, key, Ct);

            var save = client.PostAsJsonAsync("/api/queries", new
            {
                name = "Again", slug, contentType = "article", filters = Array.Empty<object>(), fields = Array.Empty<string>(),
            }, Ct);
            (await WaitingOnAdvisoryLockAsync(key)).Should().BeTrue("a save clears the deleted mark as a restore does, so it waits on the same lock");

            // Released by disposing the holder, which rolls its transaction back.
            await holder.DisposeAsync();
            await save;
        }
    }

    [Fact]
    public async Task The_real_partition_list_reaches_a_named_tenant_and_the_default_partition()
    {
        var named = NewTenant();
        var defaults = JasperFx.StorageConstants.DefaultTenantId;
        var inNamed = await SeedAllAsync(named, DeletedDaysAgo(Window + 5));
        var inDefault = await SeedAllAsync(defaults, DeletedDaysAgo(Window + 5));
        var service = new DeletedObjectRetentionService(Store, Configured(Window.ToString()), NullLogger<DeletedObjectRetentionService>.Instance);

        try
        {
            await AssertAllExistAsync(named, inNamed, "seeded");
            await AssertAllExistAsync(defaults, inDefault, "seeded");

            // The marker is a window and more old, so the pass is allowed to erase.
            await using (var session = Store.LightweightSession())
            {
                session.Store(new SystemSetting
                {
                    Id = Guid.Parse("8f4f3c1e-5d0a-4b6e-9a57-2c1d6a0e7b31"),
                    Key = DeletedObjectRetentionService.EnabledAtKey,
                    Value = Now.AddDays(-100).UtcDateTime.ToString("O"),
                });
                await session.SaveChangesAsync(Ct);
            }

            var erased = await service.SweepAsync(Now, Ct);

            erased.Should().BeGreaterThanOrEqualTo(10, "four tenant documents and a role in each of the two partitions, and whatever other tests left overdue");
            foreach (var (tenant, seeded) in new[] { (named, inNamed), (defaults, inDefault) })
            {
                (await ExistsAsync<UserGroup>(tenant, seeded.Group)).Should().BeFalse(tenant);
                (await ExistsAsync<QueryDefinition>(tenant, seeded.Query)).Should().BeFalse(tenant);
                (await ExistsAsync<Connector>(tenant, seeded.Connector)).Should().BeFalse(tenant);
                (await ExistsAsync<RequestDefinition>(tenant, seeded.Request)).Should().BeFalse(tenant);
                (await ExistsAsync<Role>(tenant, seeded.Role)).Should().BeFalse(tenant);
                (await SecretsAsync(tenant, seeded.Connector)).Should().Be(0, tenant);
            }
        }
        finally
        {
            await RemoveMarkerAsync();
        }
    }

    private async Task<string> SlugOfQueryAsync(string tenant, Guid id)
    {
        await using var read = Store.QuerySession(tenant);
        return (await read.LoadAsync<QueryDefinition>(id, Ct))!.Slug;
    }

    /// <summary>Whether a session is waiting on this advisory key, polled for up to ten seconds.</summary>
    private async Task<bool> WaitingOnAdvisoryLockAsync(string key)
    {
        for (var i = 0; i < 200; i++)
        {
            await using var conn = Store.Storage.Database.CreateConnection();
            await conn.OpenAsync(Ct);
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = "select count(*) from pg_locks where locktype = 'advisory' and granted = false "
                + "and ((classid::bigint << 32) | objid::bigint) = hashtextextended(@key::text, 0)";
            var parameter = cmd.CreateParameter();
            parameter.ParameterName = "key";
            parameter.Value = key;
            cmd.Parameters.Add(parameter);
            if (Convert.ToInt32(await cmd.ExecuteScalarAsync(Ct)) > 0) return true;

            await Task.Delay(50, Ct);
        }

        return false;
    }
}
