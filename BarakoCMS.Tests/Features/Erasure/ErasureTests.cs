using System.Net;
using barakoCMS.Infrastructure.Erasure;
using FluentAssertions;
using Marten;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Xunit;

namespace BarakoCMS.Tests.Features.Erasure;

/// <summary>
/// Erasure removes the bytes, and a mode that cannot do what its name says is refused at startup.
/// </summary>
/// <remarks>
/// DECISIONS.md D9. The guard is the part that matters most: crypto-shredding cannot be applied to
/// events already written in plaintext, so an operator who selects it and is allowed to start has
/// the belief without the property, and only finds out in a regulator's letter.
/// </remarks>
[Collection("Integration1")]
public class ErasureTests
{
    private readonly IntegrationTestFixture _factory;
    private readonly HttpClient _client;

    public ErasureTests(IntegrationTestFixture factory)
    {
        _factory = factory;
        _client = factory.CreateClient();
    }

    /// <summary>
    /// The payload is gone from the tables, not hidden from the API.
    /// </summary>
    /// <remarks>
    /// Asserted against <c>mt_events</c> directly. Reading it back through Marten would pass on an
    /// archived stream, where every byte is still on disk, and that difference is the whole subject.
    /// </remarks>
    [Fact]
    public async Task Erasing_content_removes_its_events_its_stream_and_its_document()
    {
        await AuthenticateAsync("SuperAdmin");
        var needle = $"erasure-{Guid.NewGuid():n}";
        var id = await SeedAsync(needle);

        (await RowsContainingAsync(needle)).Should().BeGreaterThan(0,
            "the probe has to be in the table first, or the assertion below proves nothing");

        var response = await _client.DeleteAsync($"/api/contents/{id}/erase");
        response.StatusCode.Should().Be(HttpStatusCode.NoContent);

        (await RowsContainingAsync(needle)).Should().Be(0, "the event payload has to go");
        (await ScalarAsync("select count(*) from public.mt_streams where id = @p", id))
            .Should().Be(0, "the stream row goes too, or the id stays discoverable");
        (await ScalarAsync("select count(*) from public.mt_doc_contents where id = @p", id))
            .Should().Be(0, "the read model holds the same data");
    }

    /// <summary>
    /// Erasing one item leaves the others alone.
    /// </summary>
    /// <remarks>
    /// The positive control. A delete with a broken predicate would satisfy the test above
    /// completely, and would be the worst possible defect in this particular feature.
    /// </remarks>
    [Fact]
    public async Task Erasing_one_item_does_not_touch_another()
    {
        await AuthenticateAsync("SuperAdmin");
        var survivorNeedle = $"survivor-{Guid.NewGuid():n}";
        var survivor = await SeedAsync(survivorNeedle);
        var doomed = await SeedAsync($"doomed-{Guid.NewGuid():n}");

        (await _client.DeleteAsync($"/api/contents/{doomed}/erase")).StatusCode
            .Should().Be(HttpStatusCode.NoContent);

        (await RowsContainingAsync(survivorNeedle)).Should().BeGreaterThan(0);
        (await ScalarAsync("select count(*) from public.mt_doc_contents where id = @p", survivor))
            .Should().Be(1);
    }

    /// <summary>
    /// Erasing an entry leaves another tenant's entry with the same id alone.
    /// </summary>
    /// <remarks>
    /// Ids are unique per tenant and not across them: a collection sync derives an entry's id from
    /// the type and the source key, so two tenants syncing the same source hold the same ids.
    /// </remarks>
    [Fact]
    public async Task Erasing_an_entry_does_not_touch_another_tenants_entry_with_the_same_id()
    {
        await AuthenticateAsync("SuperAdmin");
        var otherTenant = $"erasure-{Guid.NewGuid():n}";
        var doomedNeedle = $"doomed-{Guid.NewGuid():n}";
        var survivorNeedle = $"survivor-{Guid.NewGuid():n}";
        var id = await SeedAsync(doomedNeedle);
        await SeedInTenantAsync(otherTenant, id, survivorNeedle);

        (await RowsContainingAsync(doomedNeedle)).Should().Be(2);
        (await RowsContainingAsync(survivorNeedle)).Should().Be(2,
            "the other tenant's history has to be there first, or its survival below proves nothing");

        (await _client.DeleteAsync($"/api/contents/{id}/erase")).StatusCode
            .Should().Be(HttpStatusCode.NoContent);

        (await RowsContainingAsync(doomedNeedle)).Should().Be(0);
        (await RowsContainingAsync(survivorNeedle)).Should().Be(2, "the other tenant erased nothing");

        await using var other = _factory.Services.GetRequiredService<IDocumentStore>().QuerySession(otherTenant);
        (await other.LoadAsync<barakoCMS.Models.Content>(id)).Should().NotBeNull();
        (await other.Events.FetchStreamStateAsync(id)).Should().NotBeNull("the stream row is the other tenant's too");
    }

    /// <summary>
    /// The same from a named tenant: its own history goes, and the default tenant's stays.
    /// </summary>
    [Fact]
    public async Task Erasing_in_a_named_tenant_removes_its_history_and_not_the_default_tenants()
    {
        var tenant = $"erasure-{Guid.NewGuid():n}";
        var doomedNeedle = $"doomed-{Guid.NewGuid():n}";
        var survivorNeedle = $"survivor-{Guid.NewGuid():n}";
        var id = await SeedAsync(survivorNeedle);
        await SeedInTenantAsync(tenant, id, doomedNeedle);

        (await RowsContainingAsync(doomedNeedle)).Should().Be(2);
        (await RowsContainingAsync(survivorNeedle)).Should().Be(2);

        await using (var session = _factory.Services.GetRequiredService<IDocumentStore>().LightweightSession(tenant))
        {
            var eraser = new ContentEraser(session, new ErasureOptions(),
                Microsoft.Extensions.Logging.Abstractions.NullLogger<ContentEraser>.Instance);
            (await eraser.QueueEraseAsync(id, CancellationToken.None)).Should().BeTrue();
            await session.SaveChangesAsync();
            (await session.Events.FetchStreamStateAsync(id)).Should().BeNull();
        }

        (await RowsContainingAsync(doomedNeedle)).Should().Be(0);
        (await RowsContainingAsync(survivorNeedle)).Should().Be(2);
        (await ScalarAsync("select count(*) from public.mt_streams where id = @p", id)).Should().Be(1);
    }

    /// <summary>
    /// The audit entry records that an erasure happened and nothing about what was erased.
    /// </summary>
    [Fact]
    public async Task The_audit_entry_records_the_erasure_without_the_erased_data()
    {
        await AuthenticateAsync("SuperAdmin");
        var needle = $"audited-{Guid.NewGuid():n}";
        var id = await SeedAsync(needle);

        (await _client.DeleteAsync($"/api/contents/{id}/erase")).StatusCode
            .Should().Be(HttpStatusCode.NoContent);

        using var scope = _factory.Services.CreateScope();
        var session = scope.ServiceProvider.GetRequiredService<IQuerySession>();
        var entry = await session.Query<barakoCMS.Models.AuditEvent>()
            .Where(a => a.Action == "content.erased" && a.TargetId == id.ToString())
            .FirstOrDefaultAsync();

        entry.Should().NotBeNull("an erasure is exactly the kind of thing an audit trail is for");
        System.Text.Json.JsonSerializer.Serialize(entry).Should().NotContain(needle,
            "an audit entry that quotes what was erased puts it back");
    }

    /// <summary>
    /// A content editor cannot erase.
    /// </summary>
    [Fact]
    public async Task Erasing_is_refused_below_SuperAdmin()
    {
        await AuthenticateAsync("SuperAdmin");
        var id = await SeedAsync($"gated-{Guid.NewGuid():n}");

        await AuthenticateAsync("Admin");
        (await _client.DeleteAsync($"/api/contents/{id}/erase")).StatusCode
            .Should().Be(HttpStatusCode.Forbidden,
                "erasure destroys history irrecoverably, so it sits above content administration");
    }

    /// <summary>
    /// A mode that cannot do what its name says is refused, and the message says what to use instead.
    /// </summary>
    /// <remarks>
    /// Both cases are about the same failure: a setting that reads as a policy while no policy is in
    /// force. CryptoShred is refused because it is unimplemented and the subject-mapping question is
    /// open; None is refused without an acknowledgement because arriving at "no erasure" by leaving a
    /// value unset is not a decision.
    /// </remarks>
    [Theory]
    [InlineData("CryptoShred", null, "not available yet")]
    [InlineData("None", null, "AcknowledgeNoErasure")]
    [InlineData("Nonsense", null, "not a mode")]
    public void An_unusable_erasure_mode_is_refused(string mode, string? acknowledge, string expected)
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Erasure:Mode"] = mode,
            ["Erasure:AcknowledgeNoErasure"] = acknowledge,
        }).Build();

        var act = () =>
        {
            var options = ErasureOptions.FromConfiguration(configuration);
            options.Validate();
        };

        act.Should().Throw<InvalidOperationException>().WithMessage($"*{expected}*");
    }

    /// <summary>
    /// The positive controls for the guard: the default works, and None works once acknowledged.
    /// </summary>
    /// <remarks>
    /// Without these, a Validate that threw unconditionally would pass every case above.
    /// </remarks>
    [Theory]
    [InlineData(null, null, ErasureMode.Delete)]
    [InlineData("Delete", null, ErasureMode.Delete)]
    [InlineData("None", "true", ErasureMode.None)]
    public void A_usable_erasure_mode_is_accepted(string? mode, string? acknowledge, ErasureMode expected)
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Erasure:Mode"] = mode,
            ["Erasure:AcknowledgeNoErasure"] = acknowledge,
        }).Build();

        var options = ErasureOptions.FromConfiguration(configuration);
        options.Validate();
        options.Mode.Should().Be(expected);
    }

    private async Task<Guid> SeedAsync(string needle)
    {
        using var scope = _factory.Services.CreateScope();
        var session = scope.ServiceProvider.GetRequiredService<IDocumentSession>();
        var writer = scope.ServiceProvider.GetRequiredService<barakoCMS.Core.Interfaces.IContentWriter>();
        var id = Guid.NewGuid();

        var content = await writer.CreateAsync(new barakoCMS.Events.ContentCreated(
            id, "erasure-probe", new Dictionary<string, object> { ["FullName"] = needle },
            barakoCMS.Models.ContentStatus.Draft, Guid.NewGuid(), needle,
            barakoCMS.Models.SensitivityLevel.Public, DateTime.UtcNow), default);
        await writer.AppendAsync(content, new barakoCMS.Events.ContentUpdated(
            id, new Dictionary<string, object> { ["FullName"] = needle }, Guid.NewGuid(), needle, DateTime.UtcNow), default);

        await session.SaveChangesAsync();
        return id;
    }

    private async Task SeedInTenantAsync(string tenant, Guid id, string needle)
    {
        await using var session = _factory.Services.GetRequiredService<IDocumentStore>().LightweightSession(tenant);
        var writer = new barakoCMS.Infrastructure.Services.ContentWriter(
            session,
            new barakoCMS.Infrastructure.Services.ContentSourcingPolicyService(session),
            new ConfigurationBuilder().Build());

        var content = await writer.CreateAsync(new barakoCMS.Events.ContentCreated(
            id, "erasure-probe", new Dictionary<string, object> { ["FullName"] = needle },
            barakoCMS.Models.ContentStatus.Draft, Guid.NewGuid(), needle,
            barakoCMS.Models.SensitivityLevel.Public, DateTime.UtcNow), default);
        await writer.AppendAsync(content, new barakoCMS.Events.ContentUpdated(
            id, new Dictionary<string, object> { ["FullName"] = needle }, Guid.NewGuid(), needle, DateTime.UtcNow), default);

        await session.SaveChangesAsync();
    }

    private Task<long> RowsContainingAsync(string needle) =>
        ScalarAsync("select count(*) from public.mt_events where data::text like @p", $"%{needle}%");

    private async Task<long> ScalarAsync(string sql, object parameter)
    {
        await using var connection = new NpgsqlConnection(_factory.ConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("p", parameter);
        return Convert.ToInt64(await command.ExecuteScalarAsync());
    }

    private async Task AuthenticateAsync(params string[] roles)
    {
        using var scope = _factory.Services.CreateScope();
        var session = scope.ServiceProvider.GetRequiredService<IDocumentSession>();

        var roleIds = new List<Guid>();
        foreach (var roleName in roles)
        {
            var role = await session.Query<barakoCMS.Models.Role>().FirstOrDefaultAsync(r => r.Name == roleName);
            if (role is null)
            {
                role = new barakoCMS.Models.Role { Id = Guid.NewGuid(), Name = roleName };
                session.Store(role);
            }

            roleIds.Add(role.Id);
        }

        var userId = Guid.NewGuid();
        session.Store(new barakoCMS.Models.User
        {
            Id = userId,
            Username = $"erasure-{userId:n}",
            Email = $"erasure-{userId:n}@example.com",
            RoleIds = roleIds,
        });
        await session.SaveChangesAsync();

        _client.DefaultRequestHeaders.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue(
            "Bearer", _factory.CreateToken(roles: roles, userId: userId.ToString()));
    }

    /// <summary>
    /// The deletion and its audit entry commit together, or neither does.
    /// </summary>
    /// <remarks>
    /// Erasing first and auditing second leaves a window where the content is irrecoverably gone and
    /// the record of it failed to save. A retry then returns not found, so the operation is an
    /// erasure nobody can prove happened, which for this feature is the worst possible half-state.
    ///
    /// Driven through the eraser rather than the endpoint, because the point is that queueing does
    /// not commit on its own. Abandoning the session without saving must leave the content intact.
    /// </remarks>
    [Fact]
    public async Task Queueing_an_erasure_without_saving_leaves_the_content_intact()
    {
        var needle = $"unsaved-{Guid.NewGuid():n}";
        var id = await SeedAsync(needle);

        using (var scope = _factory.Services.CreateScope())
        {
            var eraser = scope.ServiceProvider.GetRequiredService<barakoCMS.Infrastructure.Erasure.IContentEraser>();
            (await eraser.QueueEraseAsync(id, CancellationToken.None)).Should().BeTrue();
            // No SaveChangesAsync. The scope disposes and the session goes with it.
        }

        (await RowsContainingAsync(needle)).Should().BeGreaterThan(0,
            "queueing must not commit on its own, or the audit entry cannot share its transaction");
        (await ScalarAsync("select count(*) from public.mt_doc_contents where id = @p", id))
            .Should().Be(1);
    }

    /// <summary>
    /// An erased entry's share links and preview tokens go in the same save.
    /// </summary>
    /// <remarks>
    /// Left behind they open nothing, but they also cannot be listed or revoked, because both go
    /// through the entry. Another entry's link and a link to the whole site are the controls: a
    /// delete with too wide a predicate would pass the first assertion and fail those.
    /// </remarks>
    [Fact]
    public async Task Erasing_an_entry_deletes_its_share_links_and_no_others()
    {
        await AuthenticateAsync("SuperAdmin");
        var erased = await SeedAsync($"links-{Guid.NewGuid():n}");
        var kept = await SeedAsync($"links-{Guid.NewGuid():n}");
        var link = await StoreLinkAsync(erased, preview: false);
        var token = await StoreLinkAsync(erased, preview: true);
        var keptLink = await StoreLinkAsync(kept, preview: false);
        var siteLink = await StoreLinkAsync(null, preview: false);

        (await StoredLinkIdsAsync(link, token, keptLink, siteLink)).Should().HaveCount(4,
            "the rows have to be there first, or their absence below proves nothing");

        var response = await _client.DeleteAsync($"/api/contents/{erased}/erase");
        response.StatusCode.Should().Be(HttpStatusCode.NoContent);

        (await StoredLinkIdsAsync(link, token, keptLink, siteLink)).Should().BeEquivalentTo(new[] { keptLink, siteLink });
    }

    private async Task<Guid> StoreLinkAsync(Guid? entryId, bool preview)
    {
        using var scope = _factory.Services.CreateScope();
        var session = scope.ServiceProvider.GetRequiredService<IDocumentSession>();
        var id = Guid.NewGuid();
        session.Store(new barakoCMS.Models.SiteShareLink
        {
            Id = id,
            Label = "Stored",
            KeyHash = Guid.NewGuid().ToString("N"),
            CreatedAt = DateTimeOffset.UtcNow,
            ExpiresAt = DateTimeOffset.UtcNow.AddDays(1),
            EntryId = entryId,
            Preview = preview,
        });
        await session.SaveChangesAsync();
        return id;
    }

    private async Task<List<Guid>> StoredLinkIdsAsync(params Guid[] ids)
    {
        using var scope = _factory.Services.CreateScope();
        var session = scope.ServiceProvider.GetRequiredService<IQuerySession>();
        var found = await session.LoadManyAsync<barakoCMS.Models.SiteShareLink>(ids);
        return found.Select(l => l.Id).ToList();
    }

    /// <summary>
    /// Erasing an entry removes the values its published messages and workflow runs copied.
    /// </summary>
    /// <remarks>
    /// The outbox body is the exact JSON sent, so it holds field values. A run's captured outputs and
    /// error text can hold what a provider returned. Another entry's rows are the control.
    /// </remarks>
    [Fact]
    public async Task Erasing_an_entry_clears_its_outbox_messages_and_run_values_and_no_others()
    {
        await AuthenticateAsync("SuperAdmin");
        var needle = $"cascade-{Guid.NewGuid():n}";
        var erased = await SeedAsync(needle);
        var kept = await SeedAsync($"cascade-{Guid.NewGuid():n}");
        var erasedMessage = await StoreMessageAsync(erased, needle);
        var keptMessage = await StoreMessageAsync(kept, needle);
        var erasedRun = await StoreRunAsync(erased, needle);
        var keptRun = await StoreRunAsync(kept, needle);
        var erasedDelivery = await StoreDeliveryAsync(erasedRun, needle);
        var keptDelivery = await StoreDeliveryAsync(keptRun, needle);

        (await StoredMessageIdsAsync(erasedMessage, keptMessage)).Should().HaveCount(2,
            "the rows have to be there first, or their absence below proves nothing");

        (await _client.DeleteAsync($"/api/contents/{erased}/erase")).StatusCode.Should().Be(HttpStatusCode.NoContent);

        (await StoredMessageIdsAsync(erasedMessage, keptMessage)).Should().BeEquivalentTo(new[] { keptMessage });

        using var scope = _factory.Services.CreateScope();
        var session = scope.ServiceProvider.GetRequiredService<IQuerySession>();
        var gone = await session.LoadAsync<barakoCMS.Models.WorkflowRun>(erasedRun);
        gone.Should().NotBeNull("the run stays as history");
        gone!.Actions.Should().HaveCount(1);
        System.Text.Json.JsonSerializer.Serialize(gone).Should().NotContain(needle);
        gone.ContentId.Should().Be(erased);

        var survivor = await session.LoadAsync<barakoCMS.Models.WorkflowRun>(keptRun);
        survivor.Should().NotBeNull();
        System.Text.Json.JsonSerializer.Serialize(survivor).Should().Contain(needle);

        gone.Actions[0].Compensation.Should().NotBeNull();
        gone.Actions[0].Compensation!.Error.Should().BeNull("a compensation error can quote the entry too");
        survivor!.Actions[0].Compensation!.Error.Should().Contain(needle);

        (await session.LoadAsync<barakoCMS.Models.WebhookDelivery>(erasedDelivery))!.ResponseBody
            .Should().BeNull("a provider response to this entry's run can echo what it held");
        (await session.LoadAsync<barakoCMS.Models.WebhookDelivery>(keptDelivery))!.ResponseBody
            .Should().Contain(needle);
    }

    /// <summary>
    /// A runner save between the erase's load of a run and its commit does not fail the erase.
    /// </summary>
    /// <remarks>
    /// The extra cascade bumps the run's version from another session on its first call only, after
    /// the real cascade has loaded it, so the first commit conflicts and the second attempt reloads.
    /// </remarks>
    [Fact]
    public async Task An_erase_that_conflicts_with_a_runner_save_is_retried_and_clears_the_rows()
    {
        await AuthenticateAsync("SuperAdmin");
        var needle = $"retry-{Guid.NewGuid():n}";
        var erased = await SeedAsync(needle);
        var run = await StoreRunAsync(erased, needle);
        var message = await StoreMessageAsync(erased, needle);
        var conflicting = new ConflictOnce(_factory.Services.GetRequiredService<IServiceScopeFactory>(), run);
        var client = _factory.WithWebHostBuilder(b => b.ConfigureServices(s =>
            s.AddSingleton(conflicting)
                .AddScoped<barakoCMS.Core.Interfaces.IContentErasureCascade>(sp => sp.GetRequiredService<ConflictOnce>())))
            .CreateClient();
        client.DefaultRequestHeaders.Authorization = _client.DefaultRequestHeaders.Authorization;

        (await StoredMessageIdsAsync(message)).Should().HaveCount(1);

        (await client.DeleteAsync($"/api/contents/{erased}/erase")).StatusCode.Should().Be(HttpStatusCode.NoContent);

        conflicting.Calls.Should().Be(2, "the first attempt conflicted and the second ran");
        (await StoredMessageIdsAsync(message)).Should().BeEmpty();
        using var scope = _factory.Services.CreateScope();
        var session = scope.ServiceProvider.GetRequiredService<IQuerySession>();
        var gone = await session.LoadAsync<barakoCMS.Models.WorkflowRun>(run);
        gone.Should().NotBeNull();
        System.Text.Json.JsonSerializer.Serialize(gone).Should().NotContain(needle);
        (await ScalarAsync("select count(*) from public.mt_doc_contents where id = @p", erased)).Should().Be(0);
    }

    /// <summary>
    /// A cascade that throws rolls back the whole erase.
    /// </summary>
    /// <remarks>
    /// The first extra cascade queues a delete of a row of its own and the second throws, so the
    /// row only survives if nothing was committed before the cascades finished. Each check reads the
    /// table directly or through a fresh session, so a save made ahead of the cascades shows up as a
    /// missing row.
    /// </remarks>
    [Fact]
    public async Task A_cascade_that_throws_leaves_the_entry_and_its_rows_in_place()
    {
        await AuthenticateAsync("SuperAdmin");
        var needle = $"rollback-{Guid.NewGuid():n}";
        var erased = await SeedAsync(needle);
        var linkId = Guid.NewGuid();
        var otherRow = await StoreMessageAsync(erased, needle);
        using (var seed = _factory.Services.CreateScope())
        {
            var session = seed.ServiceProvider.GetRequiredService<IDocumentSession>();
            session.Store(new barakoCMS.Models.SiteShareLink
            {
                Id = linkId,
                Label = "Rollback",
                KeyHash = Guid.NewGuid().ToString("N"),
                CreatedAt = DateTimeOffset.UtcNow,
                ExpiresAt = DateTimeOffset.UtcNow.AddDays(1),
                EntryId = erased,
            });
            await session.SaveChangesAsync();
        }

        var client = _factory.WithWebHostBuilder(b => b.ConfigureServices(s =>
            s.AddScoped<barakoCMS.Core.Interfaces.IContentErasureCascade>(_ => new QueuesDelete(otherRow))
                .AddScoped<barakoCMS.Core.Interfaces.IContentErasureCascade, Throws>()))
            .CreateClient();
        client.DefaultRequestHeaders.Authorization = _client.DefaultRequestHeaders.Authorization;

        (await StoredMessageIdsAsync(otherRow)).Should().HaveCount(1, "the row has to be there first");
        (await ScalarAsync("select count(*) from public.mt_events where stream_id = @p", erased))
            .Should().BeGreaterThan(0, "the events have to be there first");

        HttpStatusCode? status = null;
        Exception? thrown = null;
        try
        {
            status = (await client.DeleteAsync($"/api/contents/{erased}/erase")).StatusCode;
        }
        catch (Exception ex)
        {
            thrown = ex;
        }

        (thrown is not null || status!.Value >= HttpStatusCode.InternalServerError)
            .Should().BeTrue("the erase fails when a cascade throws, and does not report success");

        using var scope = _factory.Services.CreateScope();
        var query = scope.ServiceProvider.GetRequiredService<IQuerySession>();
        (await query.LoadAsync<barakoCMS.Models.Content>(erased)).Should().NotBeNull("the document is still there");
        (await ScalarAsync("select count(*) from public.mt_doc_contents where id = @p", erased)).Should().Be(1);
        (await ScalarAsync("select count(*) from public.mt_events where stream_id = @p", erased))
            .Should().BeGreaterThan(0, "the events are still there");
        (await ScalarAsync("select count(*) from public.mt_streams where id = @p", erased))
            .Should().Be(1, "the stream is still there");
        (await query.LoadAsync<barakoCMS.Models.SiteShareLink>(linkId)).Should().NotBeNull("the share link is still there");
        (await StoredMessageIdsAsync(otherRow)).Should().HaveCount(1,
            "the delete the earlier cascade queued did not commit on its own");
    }

    private sealed class QueuesDelete(Guid messageId) : barakoCMS.Core.Interfaces.IContentErasureCascade
    {
        public Task QueueAsync(IDocumentSession session, Guid contentId, string contentType, CancellationToken ct)
        {
            session.Delete<barakoCMS.Models.OutboxMessage>(messageId);
            return Task.CompletedTask;
        }
    }

    private sealed class Throws : barakoCMS.Core.Interfaces.IContentErasureCascade
    {
        public Task QueueAsync(IDocumentSession session, Guid contentId, string contentType, CancellationToken ct) =>
            throw new InvalidOperationException("a module could not queue its delete");
    }

    private sealed class ConflictOnce(IServiceScopeFactory scopes, Guid runId) : barakoCMS.Core.Interfaces.IContentErasureCascade
    {
        public int Calls;

        public async Task QueueAsync(IDocumentSession session, Guid contentId, string contentType, CancellationToken ct)
        {
            if (Interlocked.Increment(ref Calls) != 1)
            {
                return;
            }

            using var scope = scopes.CreateScope();
            var other = scope.ServiceProvider.GetRequiredService<IDocumentSession>();
            var run = await other.LoadAsync<barakoCMS.Models.WorkflowRun>(runId, ct);
            run!.WorkflowName = "touched by the runner";
            other.Store(run);
            await other.SaveChangesAsync(ct);
        }
    }

    private async Task<Guid> StoreDeliveryAsync(Guid runId, string needle)
    {
        using var scope = _factory.Services.CreateScope();
        var session = scope.ServiceProvider.GetRequiredService<IDocumentSession>();
        var id = Guid.NewGuid();
        session.Store(new barakoCMS.Models.WebhookDelivery
        {
            Id = id,
            WorkflowId = Guid.NewGuid(),
            RunId = runId,
            Url = "https://example.com",
            ResponseStatus = 400,
            ResponseBody = "echo " + needle,
        });
        await session.SaveChangesAsync();
        return id;
    }

    private async Task<Guid> StoreMessageAsync(Guid contentId, string needle)
    {
        using var scope = _factory.Services.CreateScope();
        var session = scope.ServiceProvider.GetRequiredService<IDocumentSession>();
        var id = Guid.NewGuid();
        session.Store(new barakoCMS.Models.OutboxMessage
        {
            Id = id,
            Tenant = "default",
            ContentType = "erasure-probe",
            ContentId = contentId,
            Topic = "t",
            MessageType = "m",
            Url = "https://example.com/hook",
            Body = "{\"payload\":{\"name\":\"" + needle + "\"}}",
            CreatedAt = DateTimeOffset.UtcNow,
            NextAttemptAt = DateTimeOffset.UtcNow.AddDays(1),
        });
        await session.SaveChangesAsync();
        return id;
    }

    private async Task<Guid> StoreRunAsync(Guid contentId, string needle)
    {
        using var scope = _factory.Services.CreateScope();
        var session = scope.ServiceProvider.GetRequiredService<IDocumentSession>();
        var id = Guid.NewGuid();
        session.Store(new barakoCMS.Models.WorkflowRun
        {
            Id = id,
            ContentId = contentId,
            ContentType = "erasure-probe",
            WorkflowName = "probe",
            TriggerEvent = "Created",
            // Terminal throughout, so the runner's due query (Status Pending or Running) and its
            // compensation pass (a Pending or Running compensation) never select the probe and
            // overwrite the error text the erasure assertions read.
            Status = barakoCMS.Models.RunStatus.Succeeded,
            NextDueAt = null,
            CompletedAt = DateTimeOffset.UtcNow,
            Actions =
            [
                new barakoCMS.Models.WorkflowActionAttempt
                {
                    ActionType = "Webhook",
                    Status = barakoCMS.Models.AttemptStatus.Succeeded,
                    Outputs = new Dictionary<string, string> { ["email"] = needle },
                    Error = "refused " + needle,
                    Compensation = new barakoCMS.Models.CompensationState { Status = barakoCMS.Models.CompensationStatus.Failed, Error = "undo " + needle },
                    History = [new barakoCMS.Models.WorkflowAttemptEntry { Number = 1, Error = needle }],
                },
            ],
        });
        await session.SaveChangesAsync();
        return id;
    }

    private async Task<List<Guid>> StoredMessageIdsAsync(params Guid[] ids)
    {
        using var scope = _factory.Services.CreateScope();
        var session = scope.ServiceProvider.GetRequiredService<IQuerySession>();
        var found = await session.LoadManyAsync<barakoCMS.Models.OutboxMessage>(ids);
        return found.Select(m => m.Id).ToList();
    }
}
