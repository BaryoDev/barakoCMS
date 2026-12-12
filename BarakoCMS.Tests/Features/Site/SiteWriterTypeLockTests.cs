using System.Net;
using System.Net.Http.Json;
using barakoCMS.Events;
using barakoCMS.Infrastructure.Jobs;
using barakoCMS.Infrastructure.Services;
using barakoCMS.Models;
using BarakoCMS.Tests.Features.Tenants;
using FluentAssertions;
using Marten;
using Microsoft.Extensions.DependencyInjection;
using Xunit;
using static BarakoCMS.Tests.Features.Config.ConfigCallers;

namespace BarakoCMS.Tests.Features.Site;

/// <summary>
/// The two writes of a tenant's <c>site</c> entry that are not an entry update, a site mode change and
/// an apply of the <c>siteSettings</c> config section, take the type's lock, shared, before they read
/// the entry, so a field change that finishes while they wait is never overwritten by an older copy.
/// </summary>
/// <remarks>
/// Each test holds the exclusive lock from a second session, as a field change that is starting does,
/// starts the write, waits until pg_locks shows it queued on that key, then commits a change to the
/// entry and releases the lock. The write cannot have read before the change, so what is stored
/// proves it read afterwards. The one wait is a bounded poll of pg_locks.
/// </remarks>
[Collection("Integration2")]
public class SiteWriterTypeLockTests(IntegrationTestFixture fixture)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static int _ip;

    private IDocumentStore Store => fixture.Services.GetRequiredService<IDocumentStore>();

    private static string NextIp()
    {
        var n = Interlocked.Increment(ref _ip);
        return $"10.93.{n / 250 % 250 + 1}.{n % 250 + 1}";
    }

    private static ContentWriter WriterOver(IDocumentSession session) =>
        new(session, new ContentSourcingPolicyService(session), new Microsoft.Extensions.Configuration.ConfigurationBuilder().Build());

    private async Task<Content> StoredAsync(string tenant, Guid id)
    {
        await using var read = Store.QuerySession(tenant);
        return (await read.LoadAsync<Content>(id, Ct))!;
    }

    [Fact]
    public async Task A_site_mode_write_waits_for_a_field_change_starting_on_the_site_type_and_keeps_what_the_change_left()
    {
        var slug = await TenantProfileSeed.TenantAsync(fixture, Ct);
        var tenantAdmin = await TenantProfileSeed.AdminInAsync(fixture, slug, Ct);
        await TenantProfileSeed.ApplySiteBlueprintAsync(tenantAdmin, Ct);
        var id = await TenantProfileSeed.CreateSiteEntryAsync(
            tenantAdmin, new Dictionary<string, object> { ["Name"] = "Before", ["Mode"] = "Live" }, Ct);
        await TenantProfileSeed.PublishAsync(tenantAdmin, id, Ct);

        var platform = await fixture.CreateClientAsync("SuperAdmin");
        platform.DefaultRequestHeaders.Add(TestRemoteIpFilter.Header, NextIp());

        Task<HttpResponseMessage> put;
        await using (var holder = Store.LightweightSession(slug))
        {
            await FieldChanges.LockTypeAsync(holder, "site", Ct);

            put = Task.Run(() => platform.PutAsJsonAsync($"/api/tenants/{slug}/site-mode", new { mode = "Holding" }, Ct), Ct);
            (await TypeLockProbe.QueuedBeforeAsync(Store, slug, "site", put, Ct))
                .Should().BeTrue("the write is queued behind the exclusive lock, not past it");

            // What a change leaves in the entry, committed while the write waits.
            var entry = (await holder.LoadAsync<Content>(id, Ct))!;
            var data = new Dictionary<string, object>(entry.Data) { ["Name"] = "After" };
            await WriterOver(holder).AppendAsync(entry, new ContentUpdated(id, data, Guid.NewGuid(), entry.SearchText, DateTime.UtcNow), Ct);
            await holder.SaveChangesAsync(Ct);
        }

        var answer = await put.WaitAsync(TypeLockProbe.Limit, Ct);

        answer.StatusCode.Should().Be(HttpStatusCode.OK, await answer.Content.ReadAsStringAsync(Ct));
        var stored = await StoredAsync(slug, id);
        stored.Data["Mode"].ToString().Should().Be("Holding");
        stored.Data["Name"].ToString().Should().Be("After", "the write was made from the entry the change left");
    }

    [Fact]
    public async Task A_siteSettings_apply_waits_for_a_field_change_starting_on_the_site_type_and_keeps_what_the_change_left()
    {
        var callers = new Features.Config.ConfigCallers(fixture);
        var slug = await callers.TenantAsync();
        await callers.StoreInTenantAsync(slug, Type("site", ("Name", "string")));

        var id = Guid.NewGuid();
        await using (var seed = Store.LightweightSession(slug))
        {
            await WriterOver(seed).CreateAsync(
                new ContentCreated(id, "site", new Dictionary<string, object> { ["Name"] = "Old" }, ContentStatus.Published, Guid.NewGuid(), null, SensitivityLevel.Public, DateTime.UtcNow), Ct);
            await seed.SaveChangesAsync(Ct);
        }

        var client = await callers.SuperAdminAsync(slug);
        var document = new
        {
            version = 1,
            siteSettings = new Dictionary<string, object>
            {
                ["site"] = new { status = "Published", data = new Dictionary<string, object> { ["Name"] = "New" } },
            },
        };

        Task<(HttpResponseMessage Response, System.Text.Json.JsonElement Body)> apply;
        await using (var holder = Store.LightweightSession(slug))
        {
            await FieldChanges.LockTypeAsync(holder, "site", Ct);

            apply = Task.Run(() => ApplyAsync(client, document), Ct);
            (await TypeLockProbe.QueuedBeforeAsync(Store, slug, "site", apply, Ct))
                .Should().BeTrue("the apply is queued behind the exclusive lock, not past it");

            // The entry is taken out of Published while the apply waits. An apply that read the entry
            // before the lock sees it published already and puts nothing back.
            var entry = (await holder.LoadAsync<Content>(id, Ct))!;
            await WriterOver(holder).AppendAsync(entry, new ContentStatusChanged(id, ContentStatus.Draft, Guid.NewGuid(), DateTime.UtcNow), Ct);
            await holder.SaveChangesAsync(Ct);
        }

        var (response, body) = await apply.WaitAsync(TypeLockProbe.Limit, Ct);

        response.StatusCode.Should().Be(HttpStatusCode.OK, body.ToString());
        var stored = await StoredAsync(slug, id);
        stored.Data["Name"].ToString().Should().Be("New");
        stored.Status.Should().Be(ContentStatus.Published, "the apply was made from the entry as the change left it, which was a draft");
    }

    [Fact]
    public async Task A_siteSettings_apply_asks_for_the_site_lock_before_it_locks_a_type_that_sorts_after_it()
    {
        var callers = new Features.Config.ConfigCallers(fixture);
        var slug = await callers.TenantAsync();
        await callers.StoreInTenantAsync(slug, Type("site", ("Name", "string")));
        await using (var seed = Store.LightweightSession(slug))
        {
            await WriterOver(seed).CreateAsync(
                new ContentCreated(Guid.NewGuid(), "site", new Dictionary<string, object> { ["Name"] = "Old" }, ContentStatus.Published, Guid.NewGuid(), null, SensitivityLevel.Public, DateTime.UtcNow), Ct);
            await seed.SaveChangesAsync(Ct);
        }

        var zebra = "zz" + Guid.NewGuid().ToString("n")[..8];
        var client = await callers.SuperAdminAsync(slug);
        var document = new
        {
            version = 1,
            contentTypes = new Dictionary<string, object>
            {
                [zebra] = new { name = zebra, displayName = zebra, fields = new object[] { new { name = "Title", type = "string" } } },
            },
            siteSettings = new Dictionary<string, object>
            {
                ["site"] = new { status = "Published", data = new Dictionary<string, object> { ["Name"] = "New" } },
            },
        };

        Task<(HttpResponseMessage Response, System.Text.Json.JsonElement Body)> apply;
        await using (var holder = Store.LightweightSession(slug))
        {
            await FieldChanges.LockTypeAsync(holder, "site", Ct);

            apply = Task.Run(() => ApplyAsync(client, document), Ct);
            (await TypeLockProbe.QueuedBeforeAsync(Store, slug, "site", apply, Ct))
                .Should().BeTrue("the apply is queued behind the exclusive lock, not past it");

            // Waiting on site, which sorts first, the apply holds nothing it could make another wait on.
            (await TypeLockProbe.LocksAsync(Store, slug, zebra, granted: true, Ct))
                .Should().Be(0, "the apply asks for site before the type that sorts after it");
        }

        var (response, body) = await apply.WaitAsync(TypeLockProbe.Limit, Ct);

        response.StatusCode.Should().Be(HttpStatusCode.OK, body.ToString());
        await using var read = Store.QuerySession(slug);
        (await read.Query<ContentTypeDefinition>().AnyAsync(d => d.Name == zebra, Ct)).Should().BeTrue();
    }

    [Fact]
    public async Task A_document_over_the_content_type_cap_with_siteSettings_answers_400_without_waiting_for_any_type_lock()
    {
        var callers = new Features.Config.ConfigCallers(fixture);
        var slug = await callers.TenantAsync();
        await callers.StoreInTenantAsync(slug, Type("site", ("Name", "string")));

        var types = Enumerable.Range(0, barakoCMS.Features.ContentType.ContentTypeConfigProvider.MaxPerApply + 1)
            .ToDictionary(i => $"cap{i:D4}", i => (object)new { name = $"cap{i:D4}", displayName = $"cap{i:D4}", fields = new object[] { new { name = "Title", type = "string" } } });
        var document = new
        {
            version = 1,
            contentTypes = types,
            siteSettings = new Dictionary<string, object>
            {
                ["site"] = new { status = "Published", data = new Dictionary<string, object> { ["Name"] = "New" } },
            },
        };
        var client = await callers.SuperAdminAsync(slug);

        await using var holder = Store.LightweightSession(slug);
        await FieldChanges.LockTypeAsync(holder, "site", Ct);

        // The holder keeps the exclusive lock the whole time: an apply that asked for it would wait here.
        var (response, body) = await Task.Run(() => ApplyAsync(client, document), Ct).WaitAsync(TypeLockProbe.Limit, Ct);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest, body.ToString());
        body.ToString().Should().Contain("at most");
        (await TypeLockProbe.LocksAsync(Store, slug, "site", granted: false, Ct)).Should().Be(0, "nothing queued for the site lock");
    }
}
