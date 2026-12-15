using System.Text.Json;
using System.Text.Json.Nodes;
using barakoCMS.Core.Interfaces;
using barakoCMS.Core.Validation;
using barakoCMS.Events;
using barakoCMS.Features.Tenants;
using barakoCMS.Features.Tenants.Erase;
using barakoCMS.Features.Tenants.Exports;
using barakoCMS.Features.Tenants.Imports;
using barakoCMS.Features.Tenants.TenantDocuments;
using barakoCMS.Features.Users;
using barakoCMS.Features.Workflows;
using barakoCMS.Infrastructure.Envelope;
using barakoCMS.Infrastructure.Numbering;
using barakoCMS.Infrastructure.Services;
using barakoCMS.Models;
using FluentAssertions;
using JasperFx.Events;
using Marten;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using Xunit;
using ContentDoc = barakoCMS.Models.Content;

namespace BarakoCMS.Tests.Features.Tenants;

/// <summary>
/// The event list an import starts for an entry (#897, pass 2c). No archive and no database: the list is built from a row and
/// folded the way <c>ContentProjection.Fold</c> folds a stream, and the fold has to be the row. The workflow projection is shown to
/// return at once for an event that carries the import header, with a real tenant's event as the control.
/// </summary>
public class TenantImportEntryFoldTests
{
    private static readonly DateTime Created = new(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc);
    private static readonly DateTime Edited = new(2026, 2, 3, 4, 5, 6, DateTimeKind.Utc);
    private static readonly Guid Author = Guid.Parse("11111111-1111-1111-1111-111111111111");
    private static readonly Guid Editor = Guid.Parse("22222222-2222-2222-2222-222222222222");

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static ContentDoc Row() => new()
    {
        Id = Guid.NewGuid(), ContentType = "entry_t", Data = new() { ["v"] = "one", ["claim"] = "tok" },
        Status = ContentStatus.Draft, Sensitivity = SensitivityLevel.Public,
        CreatedAt = Created, UpdatedAt = Created, CreatedBy = Author, LastModifiedBy = Author, SearchText = null,
    };

    private static ContentDoc Edit(ContentDoc row)
    {
        row.UpdatedAt = Edited;
        row.LastModifiedBy = Editor;
        row.SearchText = "one";
        return row;
    }

    private static IReadOnlyList<IEvent> Stored(IReadOnlyList<object> events, Guid? branch = null)
    {
        var at = Created;
        var list = new List<IEvent>();
        foreach (var data in events)
        {
            var stored = Substitute.For<IEvent>();
            stored.Data.Returns(data);
            stored.Timestamp.Returns(new DateTimeOffset(at.AddMinutes(list.Count), TimeSpan.Zero));
            stored.GetHeader(Arg.Any<string>()).Returns(_ => null);
            if (branch is { } b && list.Count == 0)
            {
                stored.GetHeader(EnvelopeHeaders.BranchId).Returns(b.ToString());
            }

            list.Add(stored);
        }

        return list;
    }

    private static void FoldMustEqual(ContentDoc row, int events)
    {
        var list = TenantImportEntryStreams.EventsFor(row);
        list.Should().HaveCount(events, string.Join(", ", list.Select(e => e.GetType().Name)));

        var folded = ContentProjection.Fold(Stored(list, row.BranchId))!;

        folded.Id.Should().Be(row.Id);
        folded.ContentType.Should().Be(row.ContentType);
        JsonNode.DeepEquals(JsonSerializer.SerializeToNode(folded.Data), JsonSerializer.SerializeToNode(row.Data)).Should().BeTrue();
        folded.Status.Should().Be(row.Status);
        folded.Sensitivity.Should().Be(row.Sensitivity);
        folded.CreatedAt.Should().Be(row.CreatedAt);
        folded.UpdatedAt.Should().Be(row.UpdatedAt);
        folded.CreatedBy.Should().Be(row.CreatedBy);
        folded.LastModifiedBy.Should().Be(row.LastModifiedBy);
        folded.SearchText.Should().Be(row.SearchText);
        folded.ScheduledPublishAt.Should().Be(row.ScheduledPublishAt);
        folded.ScheduledUnpublishAt.Should().Be(row.ScheduledUnpublishAt);
        folded.ScheduledSensitivity.Should().Be(row.ScheduledSensitivity);
        folded.ScheduledSensitivityAt.Should().Be(row.ScheduledSensitivityAt);
        folded.LifecycleState.Should().Be(row.LifecycleState);
        folded.RollupsAt.Should().Be(row.RollupsAt);
        folded.BranchId.Should().Be(row.BranchId);
    }

    [Fact]
    public void An_entry_nobody_edited_is_one_created_event()
    {
        FoldMustEqual(Row(), 1);
    }

    [Fact]
    public void An_entry_with_a_later_edit_adds_one_updated_event_that_carries_the_edit()
    {
        var row = Edit(Row());

        FoldMustEqual(row, 2);

        TenantImportEntryStreams.EventsFor(row)[1].Should().BeOfType<ContentUpdated>();
    }

    [Fact]
    public void A_published_hidden_entry_takes_its_status_and_sensitivity_from_the_created_event()
    {
        var row = Row();
        row.Status = ContentStatus.Published;
        row.Sensitivity = SensitivityLevel.Hidden;
        row.SearchText = "found";

        FoldMustEqual(row, 1);
    }

    [Fact]
    public void A_scheduled_entry_adds_one_scheduled_event_that_carries_the_updated_time_and_the_last_modifier()
    {
        var row = Edit(Row());
        row.ScheduledPublishAt = Edited.AddDays(1);
        row.ScheduledUnpublishAt = Edited.AddDays(9);

        FoldMustEqual(row, 2);

        TenantImportEntryStreams.EventsFor(row)[1].Should().BeOfType<ContentScheduled>("the schedule carries the edit, so no updated event is added");
    }

    [Fact]
    public void An_entry_in_a_lifecycle_state_with_every_schedule_and_a_recount_is_five_events_and_still_folds_to_the_row()
    {
        var row = Edit(Row());
        row.Status = ContentStatus.Published;
        row.ScheduledPublishAt = Edited.AddDays(1);
        row.ScheduledSensitivity = SensitivityLevel.Hidden;
        row.ScheduledSensitivityAt = Edited.AddDays(2);
        row.LifecycleState = "review";
        row.RollupsAt = Edited.AddHours(1);
        row.BranchId = Guid.NewGuid();

        FoldMustEqual(row, 5);

        TenantImportEntryStreams.EventsFor(row).Select(e => e.GetType()).Should().Equal(
            typeof(ContentCreated), typeof(ContentScheduled), typeof(ContentSensitivityScheduled), typeof(ContentTransitioned), typeof(ContentFieldChanged));
    }

    [Fact]
    public void An_entry_with_only_a_lifecycle_state_is_created_then_transitioned_and_the_transition_carries_the_updated_time()
    {
        var row = Edit(Row());
        row.LifecycleState = "live";

        FoldMustEqual(row, 2);

        TenantImportEntryStreams.EventsFor(row)[1].Should().BeOfType<ContentTransitioned>().Which.Transition.Should().Be(TenantImportEntryStreams.TransitionName);
    }

    // ---------------------------------------------------------------- the workflow projection

    [Fact]
    public async Task The_workflow_projection_returns_at_once_for_an_event_with_the_import_header_and_looks_at_one_without()
    {
        var services = Substitute.For<IServiceProvider>();
        var projection = new WorkflowProjection(services);
        var ops = Substitute.For<IDocumentOperations>();

        foreach (var (header, looked) in new[] { ((object?)null, true), ("job-id", false) })
        {
            services.ClearReceivedCalls();
            var id = Guid.NewGuid();
            var created = Substitute.For<IEvent<ContentCreated>>();
            created.TenantId.Returns("acme-import");
            created.GetHeader(ImportedEvents.Header).Returns(header);
            created.Data.Returns(new ContentCreated(
                id, "entry_t", new Dictionary<string, object>(), ContentStatus.Published, Guid.NewGuid(), null, SensitivityLevel.Public, DateTime.UtcNow));
            var updated = Substitute.For<IEvent<ContentUpdated>>();
            updated.TenantId.Returns("acme-import");
            updated.GetHeader(ImportedEvents.Header).Returns(header);
            updated.Data.Returns(new ContentUpdated(id, new Dictionary<string, object>(), Guid.NewGuid(), null, DateTime.UtcNow));
            var transitioned = Substitute.For<IEvent<ContentTransitioned>>();
            transitioned.TenantId.Returns("acme-import");
            transitioned.GetHeader(ImportedEvents.Header).Returns(header);
            transitioned.Data.Returns(new ContentTransitioned(id, "go", "draft", "live", Guid.NewGuid(), DateTime.UtcNow));
            var status = Substitute.For<IEvent<ContentStatusChanged>>();
            status.TenantId.Returns("acme-import");
            status.GetHeader(ImportedEvents.Header).Returns(header);
            status.Data.Returns(new ContentStatusChanged(id, ContentStatus.Published, Guid.NewGuid(), DateTime.UtcNow));
            var field = Substitute.For<IEvent<ContentFieldChanged>>();
            field.TenantId.Returns("acme-import");
            field.GetHeader(ImportedEvents.Header).Returns(header);
            field.Data.Returns(new ContentFieldChanged(id, "f", new Dictionary<string, object>(), null, Guid.NewGuid(), DateTime.UtcNow));

            try
            {
                await projection.Project(created, ops, Ct);
                await projection.Project(updated, ops, Ct);
                await projection.Project(transitioned, ops, Ct);
                await projection.Project(status, ops, Ct);
                await projection.Project(field, ops, Ct);
            }
            catch (Exception) when (looked)
            {
                // An event without the header goes on into the engine, which a substitute services cannot satisfy.
            }

            (services.ReceivedCalls().Any() || ops.ReceivedCalls().Any()).Should().Be(looked,
                looked ? "an event without the header reaches the engine" : "an event the import wrote stops at the first line");
            ops.ClearReceivedCalls();
        }
    }
}

/// <summary>
/// The entries a tenant import writes (#897, pass 2c): each one with its event stream in the chunk's transaction, new values for
/// its token fields, the import header on every event, and no workflow run for any of them. Archives are built by hand.
/// </summary>
[Collection("IntegrationSerial")]
public class TenantImportEntryTests : IAsyncLifetime
{
    private const string Type = "entry_t";
    private static readonly DateTime Created = new(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc);

    private readonly IntegrationTestFixture _fixture;
    private readonly List<string> _handles = [];
    private readonly List<Guid> _users = [];
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"barako-import-entry-{Guid.NewGuid():N}");
    private Guid? _node;
    private WebApplicationFactory<Program>? _host;

    public TenantImportEntryTests(IntegrationTestFixture fixture) => _fixture = fixture;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private string ImportDir => Directory.CreateDirectory(Path.Combine(_root, "import")).FullName;

    private WebApplicationFactory<Program> Host => _host ??= BuildHost();

    private IDocumentStore Store => Host.Services.GetRequiredService<IDocumentStore>();

    private IConfiguration Config => Host.Services.GetRequiredService<IConfiguration>();

    private TenantImportRunner Runner => Host.Services.GetRequiredService<TenantImportRunner>();

    private TenantImportService Service
    {
        get
        {
            var service = Host.Services.GetRequiredService<TenantImportService>();
            service.EnqueueRuns = false;
            return service;
        }
    }

    private WebApplicationFactory<Program> BuildHost()
    {
        var settings = new Dictionary<string, string?>
        {
            ["Tenants:Import:Directory"] = ImportDir,
            ["Tenants:Export:BatchSize"] = "2",
        };
        if (_node is { } node)
        {
            settings[EventEnvelopeContext.NodeIdKey] = node.ToString();
        }

        return _fixture.WithWebHostBuilder(builder =>
        {
            builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(settings));
            foreach (var (key, value) in settings)
            {
                builder.UseSetting(key, value);
            }
        });
    }

    public ValueTask InitializeAsync() => ValueTask.CompletedTask;

    public async ValueTask DisposeAsync()
    {
        if (_host is not null)
        {
            var eraser = ActivatorUtilities.CreateInstance<TenantEraser>(Host.Services);
            foreach (var slug in _handles)
            {
                await using (var partition = Store.LightweightSession(slug))
                {
                    partition.DeleteWhere<TenantImportJob>(x => x.Id != Guid.Empty);
                    partition.DeleteWhere<barakoCMS.Models.JobRecord>(r => r.CommandType.Contains("TenantImportCommand"));
                    await partition.SaveChangesAsync();
                }

                await EraseIfThereAsync(eraser, slug);
                await using var shared = Store.LightweightSession();
                shared.DeleteWhere<Tenant>(x => x.Slug == slug);
                shared.DeleteWhere<Membership>(x => x.TenantSlug == slug);
                shared.DeleteWhere<AuditEvent>(x => x.TargetId == slug || x.TenantSlug == slug);
                await shared.SaveChangesAsync();
            }

            await using var users = Store.LightweightSession();
            foreach (var id in _users)
            {
                users.DeleteWhere<User>(u => u.Id == id);
            }

            await users.SaveChangesAsync();
        }

        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    private async Task EraseIfThereAsync(TenantEraser eraser, string slug)
    {
        await using var shared = Store.LightweightSession();
        var tenant = await shared.Query<Tenant>().FirstOrDefaultAsync(t => t.Slug == slug);
        if (tenant is null || tenant.Status == TenantStatus.Erased)
        {
            return;
        }

        tenant.Status = TenantStatus.Suspended;
        shared.Store(tenant);
        await shared.SaveChangesAsync();
        for (var call = 0; call < 20; call++)
        {
            var outcome = await eraser.EraseAsync(slug, Guid.NewGuid(), "import-test", new TenantEraseLimits(50, 100_000), CancellationToken.None);
            if (outcome.Kind != TenantEraseKind.Partial)
            {
                break;
            }
        }
    }

    // ---------------------------------------------------------------- archives and jobs

    private sealed record Scenario(string Handle, Guid JobId);

    private string Json(object document) => Store.Options.Serializer().ToJson(document);

    private static ContentTypeDefinition TypeWithToken() => new()
    {
        Id = Guid.NewGuid(), Name = Type,
        Fields =
        [
            new FieldDefinition { Name = "v", Type = "text" },
            new FieldDefinition { Name = "claim", Type = "token", Sensitivity = SensitivityLevel.Hidden },
        ],
    };

    private static ContentDoc Entry(string type = Type, Dictionary<string, object>? data = null) => new()
    {
        Id = Guid.NewGuid(), ContentType = type, Data = data ?? new() { ["v"] = "text" },
        Status = ContentStatus.Draft, Sensitivity = SensitivityLevel.Public,
        CreatedAt = Created, UpdatedAt = Created, CreatedBy = Guid.NewGuid(),
    };

    private async Task<Scenario> NewAsync(IReadOnlyList<ContentDoc> entries, bool withType = true, bool enableWorkflows = false)
    {
        var handle = $"ie-{Guid.NewGuid():N}"[..16];
        _handles.Add(handle);
        var file = $"{handle}.tenant-export.zip";
        var sources = new List<ArchiveSource>();
        if (withType)
        {
            sources.Add(ArchiveSource.Of(typeof(ContentTypeDefinition), [Json(TypeWithToken())]));
        }

        sources.Add(ArchiveSource.Of(typeof(ContentDoc), [.. entries.Select(Json)]));
        sources.Add(ArchiveSource.Of(typeof(WorkflowDefinition), [
            Json(new WorkflowDefinition { Id = Guid.NewGuid(), Name = "on", TriggerContentType = Type, TriggerEvent = "Created", Enabled = true }),
        ]));
        var path = TenantImportTestArchive.Write(Host.Services.GetRequiredService<TenantDocumentWalker>().Inventory(), ImportDir, handle, sources, file);

        var user = Guid.NewGuid();
        _users.Add(user);
        await using (var session = Store.LightweightSession())
        {
            session.Store(new User { Id = user, Username = $"ie-{user:n}"[..14], Email = $"ie-{user:n}@example.com", RoleIds = [SystemRoles.SuperAdminRoleId] });
            await session.SaveChangesAsync(Ct);
        }

        TenantImportHandleState state;
        await using (var registry = Store.QuerySession())
        {
            state = await TenantImportAccess.StateOfAsync(registry, handle, Ct);
        }

        var planned = await TenantImportPlans.PlanAsync(path, handle, state, TenantExportOptions.From(Config), Host.Services.GetRequiredService<TenantDocumentWalker>(), Ct);
        planned.Accepted.Should().BeTrue(string.Join("; ", planned.Plan.Refusals));
        var created = await Service.CreateAsync(handle, file, enableWorkflows, planned, user, "import-test", Ct);
        created.Kind.Should().Be(TenantImportCreateKind.Created);
        return new Scenario(handle, created.Job!.Id);
    }

    private async Task<TenantImportJob> RunToEndAsync(Scenario s)
    {
        for (var slice = 0; slice < 60; slice++)
        {
            if (!await Runner.RunAsync(s.Handle, s.JobId, TimeSpan.FromMinutes(5), Ct))
            {
                break;
            }
        }

        return (await Service.FindAsync(s.Handle, s.JobId, Ct))!;
    }

    private async Task<IReadOnlyList<ContentDoc>> StoredAsync(string handle)
    {
        await using var session = Store.QuerySession(handle);
        return await session.Query<ContentDoc>().ToListAsync(Ct);
    }

    private async Task<IReadOnlyList<IEvent>> StreamAsync(string handle, Guid id)
    {
        await using var session = Store.QuerySession(handle);
        return await session.Events.FetchStreamAsync(id, token: Ct);
    }

    private static bool SameData(ContentDoc a, ContentDoc b) =>
        JsonNode.DeepEquals(JsonSerializer.SerializeToNode(a.Data), JsonSerializer.SerializeToNode(b.Data));

    // ---------------------------------------------------------------- the stream of each entry

    [Fact]
    public async Task Each_imported_entry_has_a_stream_whose_fold_is_the_stored_row_and_every_event_carries_the_job_id()
    {
        var plain = Entry();
        var edited = Entry();
        edited.UpdatedAt = Created.AddDays(3);
        edited.LastModifiedBy = Guid.NewGuid();
        edited.SearchText = "text";
        var rich = Entry();
        rich.Status = ContentStatus.Published;
        rich.UpdatedAt = Created.AddDays(5);
        rich.LastModifiedBy = Guid.NewGuid();
        rich.ScheduledUnpublishAt = Created.AddDays(30);
        rich.LifecycleState = "review";
        rich.RollupsAt = Created.AddDays(4);
        rich.BranchId = Guid.NewGuid();
        var s = await NewAsync([plain, edited, rich]);

        var job = await RunToEndAsync(s);

        job.State.Should().Be(TenantImportState.Completed, job.Message);
        var stored = await StoredAsync(s.Handle);
        stored.Should().HaveCount(3);
        foreach (var row in stored)
        {
            var stream = await StreamAsync(s.Handle, row.Id);
            var folded = ContentProjection.Fold(stream)!;

            stream.Should().HaveCount(TenantImportEntryStreams.EventsFor(row).Count, "the smallest list the row needs");
            stream.Should().OnlyContain(e => e.GetHeader(ImportedEvents.Header) != null && e.GetHeader(ImportedEvents.Header)!.ToString() == s.JobId.ToString());
            folded.Id.Should().Be(row.Id);
            folded.ContentType.Should().Be(row.ContentType);
            SameData(folded, row).Should().BeTrue();
            folded.Status.Should().Be(row.Status);
            folded.CreatedAt.Should().Be(row.CreatedAt);
            folded.UpdatedAt.Should().Be(row.UpdatedAt);
            folded.CreatedBy.Should().Be(row.CreatedBy);
            folded.LastModifiedBy.Should().Be(row.LastModifiedBy);
            folded.SearchText.Should().Be(row.SearchText);
            folded.ScheduledUnpublishAt.Should().Be(row.ScheduledUnpublishAt);
            folded.LifecycleState.Should().Be(row.LifecycleState);
            folded.RollupsAt.Should().Be(row.RollupsAt);
            folded.BranchId.Should().Be(row.BranchId, "the branch is on the envelope of the first event");
        }

        (await StreamAsync(s.Handle, stored.Single(r => r.Id == plain.Id).Id)).Should().HaveCount(1);
    }

    [Fact]
    public async Task An_imported_entry_can_be_rebuilt_from_its_stream_to_the_stored_row()
    {
        var entry = Entry();
        entry.UpdatedAt = Created.AddDays(1);
        entry.LastModifiedBy = Guid.NewGuid();
        var s = await NewAsync([entry]);
        (await RunToEndAsync(s)).State.Should().Be(TenantImportState.Completed);

        var stored = (await StoredAsync(s.Handle)).Single();
        var stream = await StreamAsync(s.Handle, stored.Id);

        stream.Select(e => e.Version).Should().Equal(Enumerable.Range(1, stream.Count).Select(i => (long)i), "a stream a later write appends to starts at version 1");
        stream.First().Data.Should().BeOfType<ContentCreated>();
    }

    // ---------------------------------------------------------------- tokens

    [Fact]
    public async Task Token_fields_get_new_values_and_no_value_equals_the_one_the_file_carried_or_another_entrys()
    {
        var withUpper = Entry(data: new() { ["v"] = "a", ["Claim"] = "SOURCE_TOKEN_ONE" });
        var withLower = Entry(data: new() { ["v"] = "b", ["claim"] = "SOURCE_TOKEN_TWO" });
        var without = Entry(data: new() { ["v"] = "c" });
        var s = await NewAsync([withUpper, withLower, without]);

        var job = await RunToEndAsync(s);

        job.State.Should().Be(TenantImportState.Completed, job.Message);
        job.Warnings.Should().NotContainKey(TenantImportEntryStreams.WithoutType);
        var stored = await StoredAsync(s.Handle);
        var tokens = new List<string>();
        foreach (var row in stored)
        {
            row.Data.Keys.Where(k => string.Equals(k, "claim", StringComparison.OrdinalIgnoreCase)).Should().Equal(["claim"], "one key, named as the field is");
            var token = row.Data["claim"].ToString()!;
            TokenFields.IsWellFormed(token).Should().BeTrue();
            token.Should().NotStartWith("SOURCE_TOKEN");
            tokens.Add(token);

            var folded = ContentProjection.Fold(await StreamAsync(s.Handle, row.Id))!;
            folded.Data["claim"].ToString().Should().Be(token, "the stream holds the value the row holds, not the one in the file");
        }

        tokens.Should().OnlyHaveUniqueItems();
        stored.Single(r => r.Id == withUpper.Id).Data["v"].ToString().Should().Be("a", "the other fields are as stored");
    }

    [Fact]
    public async Task An_entry_whose_type_has_no_definition_is_written_as_stored_with_its_stream_and_counted_once_each()
    {
        var one = Entry(data: new() { ["v"] = "x", ["claim"] = "AS_STORED_ONE" });
        var two = Entry(data: new() { ["v"] = "y" });
        var s = await NewAsync([one, two], withType: false);

        var job = await RunToEndAsync(s);

        job.State.Should().Be(TenantImportState.Completed, job.Message);
        job.Warnings[TenantImportEntryStreams.WithoutType].Should().Be(2);
        var stored = await StoredAsync(s.Handle);
        stored.Single(r => r.Id == one.Id).Data["claim"].ToString().Should().Be("AS_STORED_ONE");
        foreach (var row in stored)
        {
            (await StreamAsync(s.Handle, row.Id)).Should().NotBeEmpty();
        }
    }

    // ---------------------------------------------------------------- workflows

    [Fact]
    public async Task The_workflow_projection_starts_no_run_for_an_imported_entry_whatever_enable_workflows_says()
    {
        var entries = new[] { Entry(), Entry(), Entry() };
        var s = await NewAsync(entries, enableWorkflows: true);
        (await RunToEndAsync(s)).State.Should().Be(TenantImportState.Completed);

        foreach (var entry in entries)
        {
            var stream = await StreamAsync(s.Handle, entry.Id);
            await using var session = Store.LightweightSession(s.Handle);
            var projection = new WorkflowProjection(Host.Services);
            foreach (var @event in stream.OfType<IEvent<ContentCreated>>())
            {
                await projection.Project(@event, session, Ct);
            }

            await session.SaveChangesAsync(Ct);
        }

        await using var query = Store.QuerySession(s.Handle);
        (await query.Query<WorkflowRun>().CountAsync(Ct)).Should().Be(0, "an event the import wrote starts no run, with the definition enabled and the trigger matching");
    }

    // ---------------------------------------------------------------- origin numbers

    [Fact]
    public async Task On_a_host_with_a_node_each_event_of_an_import_takes_the_next_origin_number_and_the_counter_matches()
    {
        var node = Guid.NewGuid();
        _node = node;
        _host.Should().BeNull("the node is read when the host starts");
        EventEnvelopeContext.NodeOf(Store).Should().Be(node, "the host was started with the node");
        var edited = Entry();
        edited.UpdatedAt = Created.AddDays(1);
        edited.LastModifiedBy = Guid.NewGuid();
        var s = await NewAsync([Entry(), edited]);

        var job = await RunToEndAsync(s);

        job.State.Should().Be(TenantImportState.Completed, job.Message);
        var numbers = new List<long>();
        foreach (var row in await StoredAsync(s.Handle))
        {
            foreach (var @event in await StreamAsync(s.Handle, row.Id))
            {
                @event.GetHeader(EnvelopeHeaders.OriginNodeId)!.ToString().Should().Be(node.ToString());
                numbers.Add(long.Parse(@event.GetHeader(EnvelopeHeaders.OriginSequence)!.ToString()!));
            }
        }

        numbers.Order().Should().Equal(Enumerable.Range(1, numbers.Count).Select(i => (long)i), "gapless, from 1, with no number given twice");
        await using var session = Store.QuerySession(s.Handle);
        var counter = await session.QueryAsync<long>(
            $"select last_value from {Store.Options.DatabaseSchemaName}.{NumberCounterTable.Name} where tenant_id = ? and series = ?",
            Ct, TenantIdOf(s.Handle), $"origin.{node:N}");
        counter.Should().ContainSingle().Which.Should().Be(numbers.Count);
    }

    private static string TenantIdOf(string handle) => barakoCMS.Infrastructure.Multitenancy.TenantScopes.TenantIdFor(handle);
}
