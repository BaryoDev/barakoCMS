using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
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
    public void A_chunk_of_entries_is_full_at_a_quarter_of_the_byte_bound_and_a_chunk_of_any_other_source_at_the_bound()
    {
        TenantImportEntryStreams.IsFull(entries: true, bytes: 249, limit: 1000).Should().BeFalse();
        TenantImportEntryStreams.IsFull(entries: true, bytes: 250, limit: 1000).Should().BeTrue("the row and up to three events hold its data");
        TenantImportEntryStreams.IsFull(entries: false, bytes: 999, limit: 1000).Should().BeFalse();
        TenantImportEntryStreams.IsFull(entries: false, bytes: 1000, limit: 1000).Should().BeTrue();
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
    private const string Plain = "plain_t";
    private const string Sourced = "es_t";
    private static readonly DateTime Created = new(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc);

    private readonly IntegrationTestFixture _fixture;
    private readonly List<string> _handles = [];
    private readonly List<Guid> _users = [];
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"barako-import-entry-{Guid.NewGuid():N}");
    private Guid? _node;
    private bool _append = true;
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
        if (!_append)
        {
            settings[ContentWriter.DocumentTypesAppendKey] = "false";
        }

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

    private sealed record Scenario(string Handle, Guid JobId, Guid UserId);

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

    private static WorkflowDefinition OnCreated() => new()
    {
        Id = Guid.NewGuid(), Name = "on", TriggerContentType = Type, TriggerContentTypes = [Type], TriggerEvent = "Created", TriggerEvents = ["Created"],
        Enabled = true, Actions = [Mail()],
    };

    private static WorkflowDefinition OnClock() => new()
    {
        Id = Guid.NewGuid(), Name = "clock", TriggerContentType = Type, TriggerContentTypes = [Type], TriggerEvent = WorkflowEvents.Schedule,
        TriggerEvents = [WorkflowEvents.Schedule], Schedule = "0 0 * * *", ScheduleTimeZone = "UTC", Enabled = true, Actions = [Mail()],
    };

    private static WorkflowAction Mail() => new() { Type = "Email", Parameters = new() { ["To"] = "a@example.com", ["Subject"] = "s", ["Body"] = "b" } };

    /// <summary>Clears the mark of every imported definition of the handle, as a person's save does, so a test can show what else holds a run back.</summary>
    private async Task ClearMarksAsync(string handle)
    {
        await using var session = Store.LightweightSession(handle);
        foreach (var definition in await session.Query<WorkflowDefinition>().ToListAsync(Ct))
        {
            definition.Imported = false;
            session.Store(definition);
        }

        await session.SaveChangesAsync(Ct);
    }

    private static ContentTypeDefinition PlainType() => new()
    {
        Id = Guid.NewGuid(), Name = Plain, Fields = [new FieldDefinition { Name = "v", Type = "text" }],
    };

    /// <summary>An entry nobody edited since it was created: its last modifier is its creator, so its stream is one event.</summary>
    private static ContentDoc Entry(string type = Type, Dictionary<string, object>? data = null)
    {
        var by = Guid.NewGuid();
        return new()
        {
            Id = Guid.NewGuid(), ContentType = type, Data = data ?? new() { ["v"] = "text" },
            Status = ContentStatus.Draft, Sensitivity = SensitivityLevel.Public,
            CreatedAt = Created, UpdatedAt = Created, CreatedBy = by, LastModifiedBy = by,
        };
    }

    private async Task<Scenario> NewAsync(
        IReadOnlyList<ContentDoc> entries, bool withType = true, bool enableWorkflows = false, IEnumerable<ArchiveSource>? more = null,
        IReadOnlyList<WorkflowDefinition>? workflows = null)
    {
        var handle = $"ie-{Guid.NewGuid():N}"[..16];
        _handles.Add(handle);
        var file = $"{handle}.tenant-export.zip";
        var sources = new List<ArchiveSource>();
        if (withType)
        {
            sources.Add(ArchiveSource.Of(typeof(ContentTypeDefinition), [Json(TypeWithToken()), Json(PlainType())]));
        }

        sources.AddRange(more ?? []);

        sources.Add(ArchiveSource.Of(typeof(ContentDoc), [.. entries.Select(Json)]));
        sources.Add(ArchiveSource.Of(typeof(WorkflowDefinition), [.. (workflows ?? [OnCreated()]).Select(Json)]));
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
        return new Scenario(handle, created.Job!.Id, user);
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
    public async Task The_stream_of_an_imported_entry_starts_at_version_one_so_a_later_write_appends_after_it()
    {
        var entry = Entry();
        entry.UpdatedAt = Created.AddDays(1);
        entry.LastModifiedBy = Guid.NewGuid();
        var s = await NewAsync([entry]);
        (await RunToEndAsync(s)).State.Should().Be(TenantImportState.Completed);

        var stored = (await StoredAsync(s.Handle)).Single();
        var stream = await StreamAsync(s.Handle, stored.Id);

        stream.Select(e => e.Version).Should().Equal(Enumerable.Range(1, stream.Count).Select(i => (long)i));
        stream.First().Data.Should().BeOfType<ContentCreated>();
    }

    [Fact]
    public async Task An_entry_of_an_event_sourced_type_rebuilds_from_the_imported_streams_to_the_row_that_was_stored()
    {
        var plain = Entry(Plain);
        var edited = Entry(Plain);
        edited.UpdatedAt = Created.AddDays(2);
        edited.LastModifiedBy = Guid.NewGuid();
        edited.Status = ContentStatus.Published;
        edited.LifecycleState = "live";
        edited.ScheduledUnpublishAt = Created.AddDays(40);
        edited.SearchText = "text";
        var s = await NewAsync([plain, edited], more: [ArchiveSource.Of(typeof(ContentTypeSourcingPolicy), [Json(new ContentTypeSourcingPolicy { Name = Plain, EventSourced = true })])]);
        (await RunToEndAsync(s)).State.Should().Be(TenantImportState.Completed);
        var before = (await StoredAsync(s.Handle)).ToDictionary(r => r.Id);

        await using (var session = Store.LightweightSession(s.Handle))
        {
            foreach (var id in before.Keys)
            {
                session.Delete<ContentDoc>(id);
            }

            await session.SaveChangesAsync(Ct);
        }

        await using (var session = Store.LightweightSession(s.Handle))
        {
            var result = await new ContentRebuilder(session, new ContentSourcingPolicyService(session)).RebuildAsync(Plain, Ct);
            result.Rebuilt.Should().Be(2);
            await session.SaveChangesAsync(Ct);
        }

        var after = (await StoredAsync(s.Handle)).ToDictionary(r => r.Id);
        after.Keys.Should().BeEquivalentTo(before.Keys);
        foreach (var (id, row) in before)
        {
            var back = after[id];
            SameData(back, row).Should().BeTrue();
            (back.ContentType, back.Status, back.Sensitivity, back.CreatedAt, back.UpdatedAt, back.CreatedBy, back.LastModifiedBy, back.SearchText, back.LifecycleState, back.ScheduledUnpublishAt)
                .Should().Be((row.ContentType, row.Status, row.Sensitivity, row.CreatedAt, row.UpdatedAt, row.CreatedBy, row.LastModifiedBy, row.SearchText, row.LifecycleState, row.ScheduledUnpublishAt));
        }
    }

    [Fact]
    public async Task An_imported_entry_can_be_updated_and_rolled_back_through_the_api_and_history_lists_the_import()
    {
        var entry = Entry(Plain, new() { ["v"] = "orig" });
        var s = await NewAsync([entry]);
        (await RunToEndAsync(s)).State.Should().Be(TenantImportState.Completed);
        var client = Host.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue(
            "Bearer", _fixture.CreateToken(["SuperAdmin"], s.UserId.ToString(), new Dictionary<string, string> { ["tenant"] = s.Handle }));
        client.DefaultRequestHeaders.Add("X-Tenant", s.Handle);

        var update = await client.PutAsJsonAsync($"/api/contents/{entry.Id}", new { Id = entry.Id, Data = new Dictionary<string, object> { ["v"] = "changed" }, Version = 1 }, Ct);
        update.StatusCode.Should().Be(HttpStatusCode.OK, await update.Content.ReadAsStringAsync(Ct));
        (await StoredAsync(s.Handle)).Single().Data["v"].ToString().Should().Be("changed");

        var history = await (await client.GetAsync($"/api/contents/{entry.Id}/history", Ct)).Content.ReadFromJsonAsync<JsonElement>(Ct);
        var versions = history.GetProperty("items").EnumerateArray().ToList();
        versions.Should().HaveCount(2, "the imported created event and the update");
        var original = versions.Single(v => v.GetProperty("data").GetProperty("v").GetString() == "orig").GetProperty("versionId").GetGuid();

        var rollback = await client.PostAsJsonAsync($"/api/contents/{entry.Id}/rollback/{original}", new { }, Ct);
        rollback.StatusCode.Should().Be(HttpStatusCode.OK, await rollback.Content.ReadAsStringAsync(Ct));
        (await StoredAsync(s.Handle)).Single().Data["v"].ToString().Should().Be("orig");
    }

    // ---------------------------------------------------------------- when no stream is written

    [Fact]
    public async Task With_appending_off_a_type_that_is_not_event_sourced_gets_no_stream_and_an_event_sourced_one_does()
    {
        _append = false;
        var plain = Entry(Plain, new() { ["v"] = "p" });
        var sourced = Entry(Sourced, new() { ["v"] = "s" });
        var s = await NewAsync([plain, sourced], more: [ArchiveSource.Of(typeof(ContentTypeSourcingPolicy), [Json(new ContentTypeSourcingPolicy { Name = Sourced, EventSourced = true })])]);

        var job = await RunToEndAsync(s);

        job.State.Should().Be(TenantImportState.Completed, job.Message);
        (await StoredAsync(s.Handle)).Should().HaveCount(2, "the rows are written either way");
        (await StreamAsync(s.Handle, plain.Id)).Should().BeEmpty("the writer appends nothing for this type here, so a stream would stop at the import");
        (await StreamAsync(s.Handle, sourced.Id)).Should().NotBeEmpty("the stream is the record of an event sourced type");
    }

    [Fact]
    public async Task With_appending_on_every_type_gets_a_stream()
    {
        var plain = Entry(Plain, new() { ["v"] = "p" });
        var s = await NewAsync([plain]);

        (await RunToEndAsync(s)).State.Should().Be(TenantImportState.Completed);

        (await StreamAsync(s.Handle, plain.Id)).Should().NotBeEmpty();
    }

    // ---------------------------------------------------------------- rows that cannot have a stream

    [Fact]
    public async Task An_entry_with_no_created_or_updated_date_ends_the_job_with_a_fixed_sentence_and_nothing_is_committed()
    {
        var bad = Entry(Plain);
        bad.CreatedAt = default;
        bad.UpdatedAt = default;
        var s = await NewAsync([bad]);

        var job = await RunToEndAsync(s);

        job.State.Should().Be(TenantImportState.Failed);
        job.Message.Should().Be(TenantImportMessages.Stopped(TenantImportMessages.BadRow));
        (await StoredAsync(s.Handle)).Should().BeEmpty();
    }

    [Fact]
    public async Task An_entry_id_repeated_in_one_chunk_ends_the_job_as_a_duplicate_and_nothing_is_committed()
    {
        var entry = Entry(Plain);
        var s = await NewAsync([entry, entry]);

        var job = await RunToEndAsync(s);

        job.State.Should().Be(TenantImportState.Failed);
        job.Message.Should().Be(TenantImportMessages.Stopped(TenantImportMessages.DuplicateRow), "whether the stream or the row fails first, the repeat is not retried");
        (await StoredAsync(s.Handle)).Should().BeEmpty();
        (await StreamAsync(s.Handle, entry.Id)).Should().BeEmpty();
    }

    [Fact]
    public async Task Only_the_content_source_counts_its_lines_with_the_weight_of_the_events_against_the_chunk_bound()
    {
        var sources = Host.Services.GetRequiredService<TenantDocumentWalker>().Inventory().Sources;

        sources.Where(TenantImportEntryStreams.IsEntries).Select(x => x.DocumentType).Should().Equal(typeof(ContentDoc));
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
        await ClearMarksAsync(s.Handle);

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

        // The control: the same event with the header taken off is the event of an ordinary write, and it starts a run.
        var written = (await StreamAsync(s.Handle, entries[0].Id)).OfType<IEvent<ContentCreated>>().Single();
        var ordinary = Substitute.For<IEvent<ContentCreated>>();
        ordinary.TenantId.Returns(s.Handle);
        ordinary.Sequence.Returns(written.Sequence);
        ordinary.Timestamp.Returns(written.Timestamp);
        ordinary.Data.Returns(written.Data);
        await using (var session = Store.LightweightSession(s.Handle))
        {
            await new WorkflowProjection(Host.Services).Project(ordinary, session, Ct);
            await session.SaveChangesAsync(Ct);
        }

        await using var after = Store.QuerySession(s.Handle);
        (await after.Query<WorkflowRun>().CountAsync(Ct)).Should().BeGreaterThan(0, "so the zero above is the header and not a definition that matches nothing");
    }

    // ---------------------------------------------------------------- imported workflows

    private async Task<int> RunsAsync(string handle, string? trigger = null)
    {
        await using var session = Store.QuerySession(handle);
        return await session.Query<WorkflowRun>().CountAsync(r => trigger == null || r.TriggerEvent == trigger, Ct);
    }

    private async Task<int> ScheduleClaimsAsync(string handle)
    {
        await using var session = Store.QuerySession(handle);
        return await session.Query<ScheduleClaim>().CountAsync(Ct);
    }

    private async Task<int> TickAsync(string handle)
    {
        await using var session = Store.LightweightSession(handle);
        await WorkflowSchedule.FireDueAsync(
            session, new WorkflowMetrics(Prometheus.Metrics.NewCustomRegistry()), DateTime.UtcNow.AddDays(10), null, Ct);
        return await RunsAsync(handle, WorkflowEvents.Schedule);
    }

    private async Task<int> SaveOfEntryAsync(string handle, ContentDoc entry)
    {
        await using var session = Store.LightweightSession(handle);
        var queue = ActivatorUtilities.CreateInstance<WorkflowRunQueue>(Host.Services, session);
        var queued = await queue.EnqueueAsync(entry, WorkflowEvents.Created, 1, Ct);
        await session.SaveChangesAsync(Ct);
        return queued;
    }

    [Fact]
    public async Task An_imported_workflow_starts_no_run_on_a_clock_or_a_content_save_until_a_person_saves_it_and_then_it_does()
    {
        var onCreated = OnCreated();
        var onClock = OnClock();
        var entry = Entry();
        var s = await NewAsync([entry], enableWorkflows: true, workflows: [onCreated, onClock]);
        (await RunToEndAsync(s)).State.Should().Be(TenantImportState.Completed);
        var row = (await StoredAsync(s.Handle)).Single();
        await using (var read = Store.QuerySession(s.Handle))
        {
            var stored = await read.Query<WorkflowDefinition>().ToListAsync(Ct);
            stored.Should().OnlyContain(w => w.Enabled && w.Imported && w.LastSavedBy == null, "imported, switched on as the job asked, and with no saver");
        }

        (await TickAsync(s.Handle)).Should().Be(0, "a definition with no saver would act as nobody, which judges no rights");
        (await SaveOfEntryAsync(s.Handle, row)).Should().Be(0);
        (await RunsAsync(s.Handle)).Should().Be(0, "nothing was written");
        (await ScheduleClaimsAsync(s.Handle)).Should().Be(0);

        // A person saves both, and the mark is gone.
        var client = Host.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue(
            "Bearer", _fixture.CreateToken(["SuperAdmin"], s.UserId.ToString(), new Dictionary<string, string> { ["tenant"] = s.Handle }));
        client.DefaultRequestHeaders.Add("X-Tenant", s.Handle);
        foreach (var (id, body) in new[]
        {
            (onCreated.Id, new { Name = onCreated.Name, TriggerContentType = Type, TriggerContentTypes = new[] { Type }, TriggerEvent = "Created", TriggerEvents = new[] { "Created" }, Actions = new[] { Mail() }, Enabled = true, Schedule = (string?)null, ScheduleTimeZone = (string?)null }),
            (onClock.Id, new { Name = onClock.Name, TriggerContentType = Type, TriggerContentTypes = new[] { Type }, TriggerEvent = WorkflowEvents.Schedule, TriggerEvents = new[] { WorkflowEvents.Schedule }, Actions = new[] { Mail() }, Enabled = true, Schedule = (string?)"0 0 * * *", ScheduleTimeZone = (string?)"UTC" }),
        })
        {
            var saved = await client.PutAsJsonAsync($"/api/workflows/{id}", body, Ct);
            saved.StatusCode.Should().Be(HttpStatusCode.OK, await saved.Content.ReadAsStringAsync(Ct));
        }

        await using (var read = Store.QuerySession(s.Handle))
        {
            (await read.Query<WorkflowDefinition>().ToListAsync(Ct)).Should().OnlyContain(w => !w.Imported && w.LastSavedBy == s.UserId);
        }

        (await SaveOfEntryAsync(s.Handle, row)).Should().Be(1, "saved by a person, the workflow starts a run on a content save");
        (await TickAsync(s.Handle)).Should().BeGreaterThan(0, "and on its clock");
    }

    private HttpClient AdminOf(Scenario s)
    {
        var client = Host.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue(
            "Bearer", _fixture.CreateToken(["SuperAdmin"], s.UserId.ToString(), new Dictionary<string, string> { ["tenant"] = s.Handle }));
        client.DefaultRequestHeaders.Add("X-Tenant", s.Handle);
        return client;
    }

    [Fact]
    public async Task An_imported_workflow_on_a_date_schedule_queues_no_run_from_a_sweep_until_a_person_saves_it()
    {
        var entry = Entry(Type, new() { ["v"] = "x", ["when"] = DateTime.UtcNow.AddMinutes(-5).ToString("O") });
        var dated = new WorkflowDefinition
        {
            Id = Guid.NewGuid(), Name = "dated", TriggerContentType = Type, TriggerContentTypes = [Type],
            TriggerEvent = ScheduleOffset.EventOf("dated"), TriggerEvents = [ScheduleOffset.EventOf("dated")], Enabled = true, Actions = [Mail()],
            DateSchedule = new ScheduleTrigger { ContentType = Type, DateField = "when", Offset = "0m" },
        };
        var s = await NewAsync([entry], enableWorkflows: true, workflows: [dated]);
        (await RunToEndAsync(s)).State.Should().Be(TenantImportState.Completed);

        async Task<int> SweepAsync()
        {
            await using var session = Store.LightweightSession(s.Handle);
            var queue = ActivatorUtilities.CreateInstance<WorkflowRunQueue>(Host.Services, session);
            return await ScheduleSweep.RunAsync(session, queue, DateTime.UtcNow, Ct);
        }

        (await SweepAsync()).Should().Be(0);
        (await RunsAsync(s.Handle)).Should().Be(0, "nothing was written");

        await ClearMarksAsync(s.Handle);
        (await SweepAsync()).Should().Be(1, "so the zero above is the mark and not a date that is not due");
    }

    [Fact]
    public async Task A_manual_start_of_an_imported_workflow_is_409_with_the_fixed_sentence_and_writes_no_run()
    {
        var onCreated = OnCreated();
        var entry = Entry();
        var s = await NewAsync([entry], enableWorkflows: true, workflows: [onCreated]);
        (await RunToEndAsync(s)).State.Should().Be(TenantImportState.Completed);
        var client = AdminOf(s);

        var refused = await client.PostAsJsonAsync($"/api/workflows/{onCreated.Id}/run", new { EntryId = entry.Id }, Ct);

        refused.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await refused.Content.ReadAsStringAsync(Ct)).Should().Contain(ScheduledRunIdentity.ImportedWorkflowRefusal);
        (await RunsAsync(s.Handle)).Should().Be(0);

        await ClearMarksAsync(s.Handle);
        var started = await client.PostAsJsonAsync($"/api/workflows/{onCreated.Id}/run", new { EntryId = entry.Id }, Ct);
        started.StatusCode.Should().Be(HttpStatusCode.Accepted, await started.Content.ReadAsStringAsync(Ct));
        (await RunsAsync(s.Handle)).Should().Be(1, "so the refusal above is the mark");
    }

    [Fact]
    public async Task A_retry_of_a_run_of_an_imported_workflow_is_409_with_the_fixed_sentence_and_changes_nothing()
    {
        var onCreated = OnCreated();
        var entry = Entry();
        var s = await NewAsync([entry], enableWorkflows: true, workflows: [onCreated]);
        (await RunToEndAsync(s)).State.Should().Be(TenantImportState.Completed);
        var run = WorkflowRunQueue.NewRun(onCreated, entry.Id, Type, WorkflowEvents.Created, eventSequence: 0);
        run.Status = RunStatus.Failed;
        run.Actions[0].Status = AttemptStatus.Failed;
        await using (var write = Store.LightweightSession(s.Handle))
        {
            write.Insert(run);
            await write.SaveChangesAsync(Ct);
        }

        var client = AdminOf(s);
        var refused = await client.PostAsync($"/api/workflow-runs/{run.Id}/actions/0/retry", null, Ct);

        refused.StatusCode.Should().Be(HttpStatusCode.Conflict, await refused.Content.ReadAsStringAsync(Ct));
        (await refused.Content.ReadAsStringAsync(Ct)).Should().Contain(ScheduledRunIdentity.ImportedWorkflowRefusal);
        await using (var read = Store.QuerySession(s.Handle))
        {
            (await read.LoadAsync<WorkflowRun>(run.Id, Ct))!.Actions[0].Status.Should().Be(AttemptStatus.Failed, "the attempt was not queued again");
        }

        await ClearMarksAsync(s.Handle);
        var retried = await client.PostAsync($"/api/workflow-runs/{run.Id}/actions/0/retry", null, Ct);
        retried.StatusCode.Should().Be(HttpStatusCode.OK, await retried.Content.ReadAsStringAsync(Ct));
    }

    [Fact]
    public async Task A_fan_out_step_that_names_an_imported_workflow_stages_no_run_and_fails_with_the_fixed_sentence()
    {
        var target = OnCreated();
        var parent = new WorkflowDefinition
        {
            Id = Guid.NewGuid(), Name = "parent", TriggerContentType = Type, TriggerContentTypes = [Type],
            TriggerEvent = WorkflowEvents.Manual, TriggerEvents = [WorkflowEvents.Manual], Enabled = true,
            Actions = [new WorkflowAction { Type = ForEachTargets.Type, Parameters = new() { ["Query"] = "none", ["Workflow"] = target.Name } }],
        };
        var entry = Entry();
        var s = await NewAsync([entry], enableWorkflows: true, workflows: [target]);
        (await RunToEndAsync(s)).State.Should().Be(TenantImportState.Completed);

        // The parent is saved here, by a person, so it is not the one the runner holds back: the guard under test is the target's.
        var run = WorkflowRunQueue.NewRun(parent, entry.Id, Type, WorkflowEvents.Manual, eventSequence: 0);
        await _fixture.WithWorkflowRunnersPausedAsync(async () =>
        {
            await using (var write = Store.LightweightSession(s.Handle))
            {
                write.Store(parent);
                write.Insert(run);
                await write.SaveChangesAsync(Ct);
            }

            for (var pass = 0; pass < 5; pass++)
            {
                await ActivatorUtilities.CreateInstance<WorkflowRunner>(Host.Services).RunOnceAsync(Ct);
                await using var read = Store.QuerySession(s.Handle);
                var stored = (await read.LoadAsync<WorkflowRun>(run.Id, Ct))!;
                if (stored.Actions[0].Status == AttemptStatus.Failed)
                {
                    stored.Actions[0].Error.Should().Contain($"The workflow '{target.Name}': {ScheduledRunIdentity.ImportedWorkflowRefusal}");
                    (await read.Query<WorkflowRun>().CountAsync(Ct)).Should().Be(1, "only the parent's run is there, no run was staged for the target");
                    return;
                }
            }

            Assert.Fail("the run was never attempted");
        }, Ct);
    }

    [Fact]
    public async Task A_run_of_an_imported_workflow_that_was_queued_anyway_is_refused_by_the_runner_with_a_fixed_sentence()
    {
        var onCreated = OnCreated();
        var entry = Entry();
        var s = await NewAsync([entry], enableWorkflows: true, workflows: [onCreated]);
        (await RunToEndAsync(s)).State.Should().Be(TenantImportState.Completed);
        var run = WorkflowRunQueue.NewRun(onCreated, entry.Id, Type, WorkflowEvents.Created, eventSequence: 0);
        await _fixture.WithWorkflowRunnersPausedAsync(async () =>
        {
            await using (var write = Store.LightweightSession(s.Handle))
            {
                write.Insert(run);
                await write.SaveChangesAsync(Ct);
            }

            for (var pass = 0; pass < 5; pass++)
            {
                await ActivatorUtilities.CreateInstance<WorkflowRunner>(Host.Services).RunOnceAsync(Ct);
                await using var read = Store.QuerySession(s.Handle);
                var stored = (await read.LoadAsync<WorkflowRun>(run.Id, Ct))!;
                if (stored.Actions[0].Status == AttemptStatus.Failed)
                {
                    stored.Actions[0].Error.Should().Contain(ScheduledRunIdentity.ImportedWorkflowRefusal);
                    return;
                }
            }

            Assert.Fail("the run was never attempted");
        }, Ct);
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
