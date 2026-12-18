using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Collections.Concurrent;
using System.IO.Compression;
using System.Text.Json;
using System.Text.Json.Nodes;
using barakoCMS.Features.Tenants;
using barakoCMS.Features.Tenants.Erase;
using barakoCMS.Features.Tenants.Exports;
using barakoCMS.Features.Tenants.Imports;
using barakoCMS.Features.Tenants.TenantDocuments;
using barakoCMS.Infrastructure.Auth;
using barakoCMS.Infrastructure.Multitenancy;
using barakoCMS.Models;
using FluentAssertions;
using Marten;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Serilog.Core;
using Serilog.Events;
using Xunit;

namespace BarakoCMS.Tests.Features.Tenants;

/// <summary>
/// The members of a tenant import (#897, pass 3a). Archives are lines of a hand built archive, except the round trip, which
/// reads the real export of a seeded tenant. Every account in a test has an address of this run's own domain, so nothing here
/// matches an account another class made. Nothing waits on a clock.
/// </summary>
[Collection("IntegrationSerial")]
public class TenantImportMemberTests : IAsyncLifetime
{
    private const string Marker = "MEMBERMARK";
    private const string CheckRoute = "/api/tenants/{0}/imports/check";
    private const string StartRoute = "/api/tenants/{0}/imports";

    private readonly IntegrationTestFixture _fixture;
    private readonly string _tag = $"m{Guid.NewGuid():N}"[..10];
    private readonly List<string> _handles = [];
    private readonly List<string> _seeded = [];
    private readonly List<Guid> _users = [];
    private readonly List<Guid> _roles = [];
    private readonly ConcurrentQueue<string> _logs = new();
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"barako-import-members-{Guid.NewGuid():N}");
    private WebApplicationFactory<Program>? _host;

    public TenantImportMemberTests(IntegrationTestFixture fixture) => _fixture = fixture;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private string ImportDir => Directory.CreateDirectory(Path.Combine(_root, "import")).FullName;

    private string ExportDir => Directory.CreateDirectory(Path.Combine(_root, "export")).FullName;

    private string Domain => $"{_tag}.test";

    private WebApplicationFactory<Program> Host => _host ??= BuildHost();

    private IDocumentStore Store => Host.Services.GetRequiredService<IDocumentStore>();

    private IConfiguration Config => Host.Services.GetRequiredService<IConfiguration>();

    private TenantDocumentWalker Walker => Host.Services.GetRequiredService<TenantDocumentWalker>();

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

    private TenantExportService Exports
    {
        get
        {
            var service = Host.Services.GetRequiredService<TenantExportService>();
            service.EnqueueRuns = false;
            return service;
        }
    }

    private WebApplicationFactory<Program> BuildHost()
    {
        var settings = new Dictionary<string, string?>
        {
            ["Tenants:Import:Directory"] = ImportDir,
            ["Tenants:Export:Directory"] = ExportDir,
            ["Tenants:Export:BatchSize"] = "2",
            ["Tenants:Export:PartMaxRows"] = "3",
        };
        return _fixture.WithWebHostBuilder(builder =>
        {
            builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(settings));
            foreach (var (key, value) in settings)
            {
                builder.UseSetting(key, value);
            }

            builder.ConfigureServices(services => services.AddSingleton<ILogEventSink>(new CapturingSink(_logs)));
        });
    }

    public ValueTask InitializeAsync() => ValueTask.CompletedTask;

    public async ValueTask DisposeAsync()
    {
        if (_host is not null)
        {
            Runner.BeforeChunkSave = null;
            var eraser = ActivatorUtilities.CreateInstance<TenantEraser>(Host.Services);
            foreach (var slug in _seeded)
            {
                await EraseIfThereAsync(eraser, slug);
            }

            foreach (var slug in _handles)
            {
                await using var partition = Store.LightweightSession(slug);
                partition.DeleteWhere<TenantImportJob>(x => x.Id != Guid.Empty);
                partition.DeleteWhere<TenantExportJob>(x => x.Id != Guid.Empty);
                partition.DeleteWhere<barakoCMS.Models.JobRecord>(r => r.CommandType.Contains("TenantImportCommand"));
                await partition.SaveChangesAsync();
                await using var shared = Store.LightweightSession();
                shared.DeleteWhere<Role>(r => r.TenantSlug == slug);
                shared.DeleteWhere<Tenant>(x => x.Slug == slug);
                shared.DeleteWhere<Membership>(x => x.TenantSlug == slug);
                shared.DeleteWhere<AuditEvent>(x => x.TargetId == slug || x.TenantSlug == slug);
                await shared.SaveChangesAsync();
            }

            await using var users = Store.LightweightSession();
            foreach (var id in _roles)
            {
                users.DeleteWhere<Role>(r => r.Id == id);
            }

            foreach (var id in _users)
            {
                users.DeleteWhere<Membership>(m => m.UserId == id);
                users.DeleteWhere<User>(u => u.Id == id);
            }

            foreach (var left in await users.Query<User>().Where(u => u.NormalizedEmail.EndsWith("@" + Domain)).ToListAsync())
            {
                users.DeleteWhere<Membership>(m => m.UserId == left.Id);
                users.Delete(left);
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

    // ---------------------------------------------------------------- archives, lines and jobs

    private sealed record Ctx(string Handle, Guid RequesterId, string RequesterEmail);

    private sealed record Scenario(string Handle, string File, string Path, Guid JobId, Guid UserId, string RequesterEmail);

    private string NewHandle()
    {
        var handle = $"im-{Guid.NewGuid():N}"[..16];
        _handles.Add(handle);
        return handle;
    }

    private string Email(string name = "p") => $"{name}-{Guid.NewGuid():N}"[..14] + "@" + Domain;

    private string Json(object document) => Store.Options.Serializer().ToJson(document);

    private string RoleLine(string handle, Guid id, string name) => Json(new Role { Id = id, Name = name, TenantSlug = handle });

    private static string Name(string prefix = "rt") => $"{prefix}-{Guid.NewGuid():N}"[..14];

    /// <summary>A line of <c>members.ndjson</c> as the export writes one. <paramref name="edit"/> may change it, for a line the export never writes.</summary>
    private static string Line(
        string? email, Guid? id = null, string[]? roles = null, string status = "Active", string? name = null, DateTime? joined = null,
        Dictionary<string, string>? profile = null, Action<JsonObject>? edit = null)
    {
        var line = new JsonObject
        {
            ["userId"] = (id ?? Guid.NewGuid()).ToString(),
            ["email"] = email,
            ["displayName"] = name,
            ["roles"] = new JsonArray([.. (roles ?? []).Select(r => (JsonNode)JsonValue.Create(r)!)]),
            ["status"] = status,
            ["joinedAt"] = (joined ?? DateTime.UtcNow.AddDays(-3)).ToString("O"),
            ["profile"] = JsonSerializer.SerializeToNode(profile ?? []),
        };
        edit?.Invoke(line);
        return line.ToJsonString();
    }

    private async Task<(Guid Id, string Email)> RequesterAsync()
    {
        var id = Guid.NewGuid();
        var email = $"req-{id:n}"[..16] + "@" + Domain;
        _users.Add(id);
        await using var session = Store.LightweightSession();
        session.Store(new User { Id = id, Username = $"im-{id:n}"[..14], Email = email, RoleIds = [SystemRoles.SuperAdminRoleId] });
        await session.SaveChangesAsync(Ct);
        return (id, email);
    }

    private async Task<User> AccountAsync(string email, Action<User>? edit = null)
    {
        var user = new User { Id = Guid.NewGuid(), Username = $"u-{Guid.NewGuid():N}"[..14], Email = email, PasswordHash = "KEEP_HASH", RoleIds = [SystemRoles.UserRoleId] };
        edit?.Invoke(user);
        _users.Add(user.Id);
        await using var session = Store.LightweightSession();
        session.Store(user);
        await session.SaveChangesAsync(Ct);
        return user;
    }

    /// <summary>Builds the archive of a new handle with the member lines (and role lines) given, plans it and creates the job, the claim included. Nothing is run.</summary>
    private async Task<Scenario> NewAsync(
        Func<Ctx, IEnumerable<string>> members, Func<string, IEnumerable<string>>? roles = null, bool importMembers = true)
    {
        var handle = NewHandle();
        var requester = await RequesterAsync();
        var lines = members(new Ctx(handle, requester.Id, requester.Email)).ToList();
        List<ArchiveSource> sources = [ArchiveSource.Of(typeof(Membership), lines)];
        if (roles is not null)
        {
            sources.Add(ArchiveSource.Of(typeof(Role), [.. roles(handle)]));
        }

        var file = $"{handle}.tenant-export.zip";
        var path = TenantImportTestArchive.Write(Walker.Inventory(), ImportDir, handle, sources, file);
        return await CreateJobAsync(handle, file, path, importMembers, requester);
    }

    private async Task<Scenario> CreateJobAsync(string handle, string file, string path, bool importMembers, (Guid Id, string Email)? requester = null)
    {
        var who = requester ?? await RequesterAsync();
        TenantImportHandleState state;
        await using (var registry = Store.QuerySession())
        {
            state = await TenantImportAccess.StateOfAsync(registry, handle, Ct);
        }

        var planned = await TenantImportPlans.PlanAsync(path, handle, state, TenantExportOptions.From(Config), Walker, Ct, importMembers);
        planned.Accepted.Should().BeTrue(string.Join("; ", planned.Plan.Refusals));
        var created = await Service.CreateAsync(handle, file, enableWorkflows: false, planned, who.Id, "import-test", Ct, importMembers);
        created.Kind.Should().Be(TenantImportCreateKind.Created);
        return new Scenario(handle, file, path, created.Job!.Id, who.Id, who.Email);
    }

    private async Task<TenantImportJob> JobAsync(Scenario s) => (await Service.FindAsync(s.Handle, s.JobId, Ct))!;

    private async Task<TenantImportJob> RunToEndAsync(Scenario s)
    {
        for (var slice = 0; slice < 60; slice++)
        {
            if (!await Runner.RunAsync(s.Handle, s.JobId, TimeSpan.FromMinutes(5), Ct))
            {
                break;
            }
        }

        return await JobAsync(s);
    }

    private async Task<TenantImportJob> CompletedAsync(Scenario s)
    {
        var job = await RunToEndAsync(s);
        job.State.Should().Be(TenantImportState.Completed, job.Message);
        return job;
    }

    private async Task<User?> UserAsync(string email)
    {
        await using var session = Store.QuerySession();
        var normalized = email.Trim().ToLowerInvariant();
        return await session.Query<User>().FirstOrDefaultAsync(u => u.NormalizedEmail == normalized, Ct);
    }

    private async Task<Membership?> MembershipAsync(string handle, Guid userId)
    {
        await using var session = Store.QuerySession();
        return await session.Query<Membership>().FirstOrDefaultAsync(m => m.TenantSlug == handle && m.UserId == userId, Ct);
    }

    private async Task<IReadOnlyList<Membership>> MembershipsAsync(string handle)
    {
        await using var session = Store.QuerySession();
        return await session.Query<Membership>().Where(m => m.TenantSlug == handle).ToListAsync(Ct);
    }

    private async Task<IReadOnlyList<AuditEvent>> MemberAuditAsync(string handle)
    {
        await using var session = Store.QuerySession();
        return await session.Query<AuditEvent>().Where(a => a.TenantSlug == handle && a.Action == "tenant.member.added").ToListAsync(Ct);
    }

    private async Task<Guid> PlatformRoleAsync(string name, params string[] capabilities)
    {
        var role = new Role { Id = Guid.NewGuid(), Name = name, IsPlatform = true, SystemCapabilities = [.. capabilities] };
        _roles.Add(role.Id);
        await using var session = Store.LightweightSession();
        session.Store(role);
        await session.SaveChangesAsync(Ct);
        return role.Id;
    }

    private static string Fixed(string reason) => TenantImportMessages.Stopped(reason);

    private async Task AssertNoMarkerAsync(params Scenario[] scenarios)
    {
        foreach (var s in scenarios)
        {
            JsonSerializer.Serialize(await JobAsync(s)).Should().NotContainEquivalentOf(Marker);
        }

        await using var session = Store.QuerySession();
        var handles = scenarios.Select(s => s.Handle).ToList();
        var audit = await session.Query<AuditEvent>().Where(a => handles.Contains(a.TargetId!) || handles.Contains(a.TenantSlug)).ToListAsync(Ct);
        audit.Should().NotBeEmpty();
        JsonSerializer.Serialize(audit).Should().NotContainEquivalentOf(Marker);
        _logs.Should().NotBeEmpty();
        string.Join('\n', _logs).Should().NotContainEquivalentOf(Marker);
    }

    // ---------------------------------------------------------------- the request and the plan

    private async Task<HttpClient> PlatformAsync()
    {
        var client = Host.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", await _fixture.StoredUserTokenAsync("SuperAdmin"));
        return client;
    }

    private static async Task<(HttpStatusCode Status, JsonElement Body)> PostAsync(HttpClient client, string url, object body)
    {
        var response = await client.PostAsJsonAsync(url, body, Ct);
        var text = await response.Content.ReadAsStringAsync(Ct);
        return (response.StatusCode, text.StartsWith('{') ? JsonDocument.Parse(text).RootElement.Clone() : default);
    }

    private static List<string> Names(JsonElement list, string property) =>
        [.. list.EnumerateArray().Select(e => e.GetProperty(property).GetString()!)];

    [Fact]
    public async Task Members_are_skipped_unless_the_request_asks_and_a_job_stored_before_this_release_resumes_without_them()
    {
        var member = typeof(Membership).FullName!;
        var s = await NewAsync(_ => [Line(Email()), Line(Email())], importMembers: false);
        var client = await PlatformAsync();

        var without = await PostAsync(client, string.Format(CheckRoute, s.Handle), new { file = s.File });
        var asked = await PostAsync(client, string.Format(CheckRoute, s.Handle), new { file = s.File, importMembers = true });

        without.Status.Should().Be(HttpStatusCode.OK);
        Names(without.Body.GetProperty("willSkip"), "source").Should().Contain(member);
        Names(without.Body.GetProperty("willImport"), "source").Should().NotContain(member);
        without.Body.GetProperty("members").GetProperty("imported").GetBoolean().Should().BeFalse();
        without.Body.GetProperty("willSkip").EnumerateArray().Single(e => e.GetProperty("source").GetString() == member)
            .GetProperty("reason").GetString().Should().Contain("importMembers");
        Names(asked.Body.GetProperty("willImport"), "source").Should().Contain(member);
        Names(asked.Body.GetProperty("willSkip"), "source").Should().NotContain(member);
        asked.Body.GetProperty("members").GetProperty("imported").GetBoolean().Should().BeTrue();
        asked.Body.GetProperty("members").GetProperty("rows").GetInt64().Should().Be(2);

        // The one import slot is free for the start below only when the job made for the checks is gone.
        (await client.DeleteAsync($"/api/tenants/{s.Handle}/imports/{s.JobId}", Ct)).StatusCode.Should().Be(HttpStatusCode.OK);

        // A start that asks takes the source, and the job says so. It is cancelled too, which frees the slot again.
        var fresh = NewHandle();
        var freshFile = $"{fresh}.tenant-export.zip";
        TenantImportTestArchive.Write(Walker.Inventory(), ImportDir, fresh, [ArchiveSource.Of(typeof(Membership), [Line(Email())])], freshFile);
        var started = await PostAsync(client, string.Format(StartRoute, fresh), new { file = freshFile, importMembers = true });
        started.Status.Should().Be(HttpStatusCode.Accepted, started.Body.ToString());
        started.Body.GetProperty("importMembers").GetBoolean().Should().BeTrue();
        started.Body.GetProperty("sources").EnumerateArray().Select(e => e.GetProperty("name").GetString()).Should().Contain(member);
        (await client.DeleteAsync($"/api/tenants/{fresh}/imports/{started.Body.GetProperty("id").GetGuid()}", Ct)).StatusCode.Should().Be(HttpStatusCode.OK);

        // The same file without the option: no members source in the job, no account after the run, and a job stored before the
        // option existed (no such field in its document) reads as not asking and runs the same way.
        var plain = await NewAsync(_ => [Line(Email("legacy"))], importMembers: false);
        var created = await JobAsync(plain);
        created.ImportMembers.Should().BeFalse();
        created.Sources.Select(p => p.Name).Should().NotContain(member);
        created.WillSkip.Select(w => w.Source).Should().Contain(member);
        await using (var session = Store.LightweightSession(plain.Handle))
        {
            session.QueueSqlCommand($"update {Store.Options.DatabaseSchemaName}.mt_doc_tenant_import_jobs set data = data - 'ImportMembers' where id = ?", plain.JobId);
            await session.SaveChangesAsync(Ct);
        }

        await using (var read = Store.QuerySession(plain.Handle))
        {
            (await read.QueryAsync<string>($"select data::text from {Store.Options.DatabaseSchemaName}.mt_doc_tenant_import_jobs where id = ?", Ct, plain.JobId))
                .Should().ContainSingle().Which.Should().NotContain("ImportMembers");
        }

        var job = await CompletedAsync(plain);
        job.ImportMembers.Should().BeFalse();
        (await MembershipsAsync(plain.Handle)).Should().ContainSingle("only the requester is a member").Which.UserId.Should().Be(plain.UserId);
    }

    // ---------------------------------------------------------------- accounts and memberships

    [Fact]
    public async Task A_new_email_becomes_an_account_with_no_password_no_global_roles_no_groups_and_a_membership_with_the_named_roles()
    {
        var email = Email("ada");
        var joined = new DateTime(2024, 5, 6, 7, 8, 9, DateTimeKind.Utc);
        var role = (Id: Guid.NewGuid(), Name: Name());
        var id = Guid.NewGuid();
        var s = await NewAsync(
            _ => [Line($"  {email.ToUpperInvariant()} ", id, [role.Name], name: "  Ada \u0007Lovelace​ ", joined: joined, profile: new() { ["ward"] = "w1" })],
            h => [RoleLine(h, role.Id, role.Name)]);

        var job = await CompletedAsync(s);

        var user = await UserAsync(email);
        user.Should().NotBeNull();
        user!.Id.Should().Be(id, "the id of the line was free");
        user.Email.Should().Be(email, "stored as sign in compares it");
        user.Username.Should().Be(email);
        user.DisplayName.Should().Be("Ada Lovelace", "cleaned and cut");
        user.PasswordHash.Should().BeEmpty("a person signs in by emailed code or a reset");
        user.RoleIds.Should().BeEmpty();
        user.GroupIds.Should().BeEmpty();
        user.BlockedAt.Should().BeNull();
        var membership = await MembershipAsync(s.Handle, user.Id);
        membership.Should().NotBeNull();
        membership!.RoleIds.Should().Equal(role.Id);
        membership.Status.Should().Be(MembershipStatus.Active);
        membership.JoinedAt.Should().BeCloseTo(joined, TimeSpan.FromSeconds(1));
        membership.Profile.Should().Equal(new Dictionary<string, string> { ["ward"] = "w1" });
        job.Warnings.Should().NotContainKey(TenantImportMembers.IdChanged);
        job.Sources.Single(p => p.Name == typeof(Membership).FullName).Done.Should().Be(1);
    }

    [Fact]
    public async Task An_email_that_matches_an_account_in_any_case_gets_a_membership_and_the_account_is_unchanged()
    {
        var plain = Email("match");
        var blocked = Email("blocked");
        var group = Guid.NewGuid();
        var a = await AccountAsync(plain, u =>
        {
            u.DisplayName = "Original";
            u.GroupIds = [group];
            u.FailedLoginAttempts = 2;
            u.TokensValidFrom = DateTime.UtcNow.AddDays(-1);
        });
        var b = await AccountAsync(blocked, u => { u.BlockedAt = DateTime.UtcNow.AddDays(-2); u.BlockedBy = Guid.NewGuid(); });
        var (beforeA, beforeB) = (Json((await UserAsync(plain))!), Json((await UserAsync(blocked))!));
        var role = (Id: Guid.NewGuid(), Name: Name());
        var s = await NewAsync(
            _ => [Line($" {plain.ToUpperInvariant()} ", roles: [role.Name], name: "Changed"), Line(blocked.ToUpperInvariant(), roles: [role.Name])],
            h => [RoleLine(h, role.Id, role.Name)]);

        await CompletedAsync(s);

        Json((await UserAsync(plain))!).Should().Be(beforeA, "a match changes nothing on the account");
        Json((await UserAsync(blocked))!).Should().Be(beforeB, "a block is global and stays");
        (await UserAsync(blocked))!.BlockedAt.Should().NotBeNull();
        foreach (var user in new[] { a, b })
        {
            var membership = await MembershipAsync(s.Handle, user.Id);
            membership.Should().NotBeNull();
            membership!.RoleIds.Should().Equal(role.Id);
        }

        (await MembershipsAsync(s.Handle)).Should().HaveCount(3, "the two matched accounts and the requester");
    }

    [Fact]
    public async Task A_user_id_in_a_line_is_never_used_to_find_an_account()
    {
        var other = await AccountAsync(Email("other"));
        var before = Json((await UserAsync(other.Email))!);
        var fresh = Email("fresh");
        var s = await NewAsync(_ => [Line(fresh, other.Id)]);

        var job = await CompletedAsync(s);

        var created = await UserAsync(fresh);
        created.Should().NotBeNull();
        created!.Id.Should().NotBe(other.Id);
        (await MembershipAsync(s.Handle, other.Id)).Should().BeNull("the account the id names gets nothing");
        (await MembershipAsync(s.Handle, created.Id)).Should().NotBeNull();
        Json((await UserAsync(other.Email))!).Should().Be(before);
        job.Warnings[TenantImportMembers.IdChanged].Should().Be(1);
    }

    [Fact]
    public async Task A_new_account_keeps_the_line_id_when_it_is_free_and_takes_a_new_one_when_it_is_not()
    {
        var taken = await AccountAsync(Email("taken"));
        var (free, twice) = (Guid.NewGuid(), Guid.NewGuid());
        var emails = new[] { Email("a"), Email("b"), Email("c"), Email("d"), Email("e") };
        var s = await NewAsync(_ =>
        [
            Line(emails[0], free), Line(emails[1], taken.Id), Line(emails[2], twice), Line(emails[3], twice), Line(emails[4], Guid.Empty),
        ]);

        var job = await CompletedAsync(s);

        (await UserAsync(emails[0]))!.Id.Should().Be(free);
        (await UserAsync(emails[1]))!.Id.Should().NotBe(taken.Id);
        (await UserAsync(emails[2]))!.Id.Should().Be(twice);
        (await UserAsync(emails[3]))!.Id.Should().NotBe(twice, "the chunk had given it away");
        (await UserAsync(emails[4]))!.Id.Should().NotBe(Guid.Empty);
        job.Warnings[TenantImportMembers.IdChanged].Should().Be(3);
    }

    [Fact]
    public async Task Fields_the_export_never_writes_are_not_read()
    {
        var existing = await AccountAsync(Email("exists"));
        var before = Json((await UserAsync(existing.Email))!);
        var fresh = Email("extras");
        void Hostile(JsonObject o)
        {
            o["passwordHash"] = "SENT_HASH";
            o["roleIds"] = new JsonArray(JsonValue.Create(SystemRoles.SuperAdminRoleId.ToString()));
            o["blockedAt"] = "2020-01-01T00:00:00Z";
            o["isSuperAdmin"] = true;
            o["mfa"] = new JsonObject { ["secret"] = "SENT_MFA" };
        }

        var s = await NewAsync(_ => [Line(existing.Email, edit: Hostile), Line(fresh, edit: Hostile)]);

        var job = await CompletedAsync(s);

        Json((await UserAsync(existing.Email))!).Should().Be(before);
        var created = (await UserAsync(fresh))!;
        created.PasswordHash.Should().BeEmpty();
        created.RoleIds.Should().BeEmpty();
        created.BlockedAt.Should().BeNull();
        (await MembershipAsync(s.Handle, created.Id))!.RoleIds.Should().BeEmpty();
        job.Warnings[TenantImportMembers.ExtraFields].Should().Be(2);
    }

    // ---------------------------------------------------------------- roles, status, email, profile

    [Fact]
    public async Task SuperAdmin_a_platform_capability_role_an_unknown_name_and_a_shared_name_are_dropped_and_counted_and_the_member_is_kept()
    {
        var (capability, shared, keep) = (Name("cap"), Name("shared"), (Id: Guid.NewGuid(), Name: Name("keep")));
        await PlatformRoleAsync(capability, "manage_users");
        await PlatformRoleAsync(shared);
        var email = Email("dropped");
        var s = await NewAsync(
            _ => [Line(email, roles: ["SuperAdmin", capability, "no-such-role", shared, keep.Name])],
            h => [RoleLine(h, keep.Id, keep.Name), RoleLine(h, Guid.NewGuid(), shared)]);

        var job = await CompletedAsync(s);

        var user = (await UserAsync(email))!;
        (await MembershipAsync(s.Handle, user.Id))!.RoleIds.Should().Equal(keep.Id);
        job.Warnings[TenantImportMembers.RolesDropped].Should().Be(4);
    }

    [Fact]
    public async Task A_role_named_Admin_resolves_to_Admin_and_a_tenant_role_to_the_imported_role()
    {
        await using (var read = Store.QuerySession())
        {
            (await read.LoadAsync<Role>(SystemRoles.AdminRoleId, Ct)).Should().NotBeNull("the seeded platform role");
        }

        var role = (Id: Guid.NewGuid(), Name: Name());
        var email = Email("admin");
        var s = await NewAsync(_ => [Line(email, roles: ["Admin", role.Name])], h => [RoleLine(h, role.Id, role.Name)]);

        var job = await CompletedAsync(s);

        var user = (await UserAsync(email))!;
        (await MembershipAsync(s.Handle, user.Id))!.RoleIds.Should().BeEquivalentTo([SystemRoles.AdminRoleId, role.Id]);
        user.RoleIds.Should().BeEmpty("the account itself gets no role");
        job.Warnings[TenantImportMembers.Admin].Should().Be(1);
    }

    [Fact]
    public async Task Removed_members_are_skipped_and_Suspended_ones_come_in_suspended_with_their_joined_time()
    {
        var (removed, suspended, future) = (Email("removed"), Email("susp"), Email("future"));
        var joined = new DateTime(2020, 1, 2, 3, 4, 5, DateTimeKind.Utc);
        var s = await NewAsync(_ =>
        [
            Line(removed, status: "Removed"), Line(suspended, status: "Suspended", joined: joined), Line(future, joined: DateTime.UtcNow.AddYears(5)),
        ]);
        var before = DateTime.UtcNow;

        var job = await CompletedAsync(s);

        (await UserAsync(removed)).Should().BeNull("a removed member creates no account");
        var one = (await UserAsync(suspended))!;
        var membership = (await MembershipAsync(s.Handle, one.Id))!;
        membership.Status.Should().Be(MembershipStatus.Suspended);
        membership.JoinedAt.Should().BeCloseTo(joined, TimeSpan.FromSeconds(1));
        (await MembershipAsync(s.Handle, (await UserAsync(future))!.Id))!.JoinedAt.Should().BeOnOrBefore(DateTime.UtcNow).And.BeOnOrAfter(before.AddMinutes(-5));
        job.Warnings[TenantImportMembers.Removed].Should().Be(1);
    }

    [Fact]
    public async Task A_line_with_no_email_a_bad_email_or_a_repeated_email_is_skipped_and_counted_and_the_job_goes_on()
    {
        var (one, two, three) = (Email("good"), Email("more"), Email("last"));
        var s = await NewAsync(_ =>
        [
            Line(null), Line("   "), Line("a b@x.test"), Line("two@@x.test"), Line("noatsign"), Line(new string('a', 250) + "@x.test"),
            Line("ctl\u0007@x.test"), Line("zw​@x.test"),
            Line(one), Line(one.ToUpperInvariant()), Line(two), Line($" {one} "), Line(three),
        ]);

        var job = await CompletedAsync(s);

        job.Warnings[TenantImportMembers.NoEmail].Should().Be(2);
        job.Warnings[TenantImportMembers.BadEmail].Should().Be(6);
        job.Warnings[TenantImportMembers.Repeated].Should().Be(2, "once inside a chunk and once against a chunk that was committed");
        foreach (var email in new[] { one, two, three })
        {
            (await UserAsync(email)).Should().NotBeNull();
        }

        (await MembershipsAsync(s.Handle)).Should().HaveCount(4, "three people and the requester");
        job.Sources.Single(p => p.Name == typeof(Membership).FullName).Done.Should().Be(13, "a skipped line is still a line of the part");
    }

    [Fact]
    public async Task A_profile_that_fails_the_member_rules_is_dropped_whole_and_counted()
    {
        var ok = Email("ok");
        var bad = Enumerable.Range(0, 6).Select(i => Email($"bad{i}")).ToList();
        var many = Enumerable.Range(0, 33).ToDictionary(i => $"attr{i}", _ => "v");
        var twice = Line(Email("twice"), profile: new() { ["ward"] = "a" }).Replace("\"profile\":{\"ward\":\"a\"}", "\"profile\":{\"ward\":\"a\",\"ward\":\"b\"}");
        var s = await NewAsync(_ =>
        [
            Line(ok, profile: new() { ["ward"] = "w1", ["clinic"] = "c2" }),
            Line(bad[0], profile: many),
            Line(bad[1], profile: new() { ["1bad"] = "x" }),
            Line(bad[2], profile: new() { ["ward"] = " " }),
            Line(bad[3], profile: new() { ["ward"] = "a\nb" }),
            Line(bad[4], profile: new() { ["branch"] = "x" }),
            twice,
        ]);

        var job = await CompletedAsync(s);

        (await MembershipAsync(s.Handle, (await UserAsync(ok))!.Id))!.Profile.Should().Equal(new Dictionary<string, string> { ["ward"] = "w1", ["clinic"] = "c2" });
        for (var i = 0; i < 5; i++)
        {
            var membership = (await MembershipAsync(s.Handle, (await UserAsync(bad[i]))!.Id))!;
            membership.Profile.Should().BeEmpty($"the profile {i} is dropped whole, not trimmed");
        }

        job.Warnings[TenantImportMembers.ProfileDropped].Should().Be(6);
    }

    [Fact]
    public async Task A_handle_that_is_closed_to_new_accounts_creates_none_and_counts_them()
    {
        var (fresh, known) = (Email("closed"), await AccountAsync(Email("known")));
        var s = await NewAsync(_ => [Line(fresh), Line(known.Email)]);
        await using (var shared = Store.LightweightSession())
        {
            var claimed = await shared.Query<Tenant>().FirstAsync(t => t.Slug == s.Handle, Ct);
            claimed.SignUp = TenantSignUp.Closed;
            shared.Store(claimed);
            await shared.SaveChangesAsync(Ct);
        }

        var job = await CompletedAsync(s);

        (await UserAsync(fresh)).Should().BeNull();
        (await MembershipAsync(s.Handle, known.Id)).Should().NotBeNull("an account that exists is not a new account");
        job.Warnings[TenantImportMembers.Closed].Should().Be(1);
    }

    [Fact]
    public async Task An_address_an_erase_leaves_on_a_person_is_skipped_and_counted_and_never_linked_or_made_again()
    {
        var tombstone = await AccountAsync($"erased-{Guid.NewGuid():N}@erased.invalid", u => u.Username = $"erased-{Guid.NewGuid():N}");
        var before = Json((await UserAsync(tombstone.Email))!);
        var absent = $"erased-{Guid.NewGuid():N}@erased.invalid";
        var good = Email("alive");
        var s = await NewAsync(_ => [Line(tombstone.Email), Line($" {absent.ToUpperInvariant()} "), Line(good)]);

        var job = await CompletedAsync(s);

        job.Warnings[TenantImportMembers.ErasedPerson].Should().Be(2);
        (await MembershipAsync(s.Handle, tombstone.Id)).Should().BeNull("a person who was erased is not given a membership");
        (await UserAsync(absent)).Should().BeNull("an erased person's row is not made again");
        Json((await UserAsync(tombstone.Email))!).Should().Be(before);
        (await UserAsync(good)).Should().NotBeNull();
        (await MembershipsAsync(s.Handle)).Should().HaveCount(2, "the live person and the requester");
    }

    [Fact]
    public async Task An_address_of_254_characters_is_taken_and_one_of_255_is_not()
    {
        string Of(int length) => new string('a', length - Domain.Length - 1) + "@" + Domain;
        var (longest, over) = (Of(254), Of(255));
        longest.Length.Should().Be(254, "the longest address the sign up route accepts");
        over.Length.Should().Be(255);
        var s = await NewAsync(_ => [Line(longest), Line(over)]);

        var job = await CompletedAsync(s);

        (await UserAsync(longest)).Should().NotBeNull();
        (await UserAsync(over)).Should().BeNull();
        job.Warnings[TenantImportMembers.BadEmail].Should().Be(1);
        job.Warnings.Should().NotContainKey(TenantImportMembers.NoEmail);
    }

    // ---------------------------------------------------------------- shape, chunks and races

    public static TheoryData<string> WrongShapes() => new()
    {
        "email-number", "roles-object", "roles-number", "status-lower", "status-number", "joined-number", "id-not-guid", "name-object", "profile-array",
        "profile-number-value", "dollar-name", "email-twice",
    };

    [Theory]
    [MemberData(nameof(WrongShapes))]
    public async Task A_line_of_the_wrong_shape_stops_the_job_with_a_fixed_sentence_and_the_chunk_commits_no_account(string shape)
    {
        var good = Email("good");
        Action<JsonObject> edit = shape switch
        {
            "email-number" => o => o["email"] = 5,
            "roles-object" => o => o["roles"] = new JsonObject { ["x"] = Marker },
            "roles-number" => o => o["roles"] = new JsonArray(JsonValue.Create(5)),
            "status-lower" => o => o["status"] = "active",
            "status-number" => o => o["status"] = 0,
            "joined-number" => o => o["joinedAt"] = 1700000000,
            "id-not-guid" => o => o["userId"] = Marker,
            "name-object" => o => o["displayName"] = new JsonObject { ["x"] = Marker },
            "profile-array" => o => o["profile"] = new JsonArray(JsonValue.Create(Marker)),
            "profile-number-value" => o => o["profile"] = new JsonObject { ["ward"] = 7 },
            "dollar-name" => o => o["$type"] = Marker,
            _ => _ => { },
        };
        var bad = Line($"{Marker}@{Domain}", edit: edit);
        if (shape == "email-twice")
        {
            bad = bad.Replace("\"status\":", "\"email\":\"x@y.test\",\"status\":");
        }

        var s = await NewAsync(_ => [Line(good), bad]);

        var job = await RunToEndAsync(s);

        job.State.Should().Be(TenantImportState.Failed);
        job.Message.Should().Be(Fixed(TenantImportMessages.BadRow));
        (await UserAsync(good)).Should().BeNull("the chunk that held the bad line committed nothing");
        (await UserAsync($"{Marker}@{Domain}")).Should().BeNull();
        (await MembershipsAsync(s.Handle)).Should().BeEmpty();
        await AssertNoMarkerAsync(s);
    }

    [Fact]
    public async Task A_chunk_commits_accounts_memberships_audit_rows_and_cursor_together_and_a_killed_run_makes_no_second_account()
    {
        var emails = Enumerable.Range(0, 4).Select(i => Email($"chunk{i}")).ToList();
        var s = await NewAsync(_ => emails.Select(e => Line(e)));
        var saves = 0;
        Runner.BeforeChunkSave = () => ++saves == 2 ? throw new InvalidOperationException("killed") : Task.CompletedTask;

        var killed = async () => await Runner.RunAsync(s.Handle, s.JobId, TimeSpan.FromMinutes(5), Ct);
        await killed.Should().ThrowAsync<TenantImportRetryException>();
        Runner.BeforeChunkSave = null;

        (await JobAsync(s)).Sources.Single(p => p.Name == typeof(Membership).FullName).Done.Should().Be(2, "the cursor holds the closed chunk");
        (await UserAsync(emails[0])).Should().NotBeNull();
        (await UserAsync(emails[1])).Should().NotBeNull();
        (await UserAsync(emails[2])).Should().BeNull("the chunk that was killed left no account");
        (await UserAsync(emails[3])).Should().BeNull();
        (await MembershipsAsync(s.Handle)).Should().HaveCount(2);
        (await MemberAuditAsync(s.Handle)).Should().HaveCount(2, "one entry per member, in the chunk's own save");

        var job = await CompletedAsync(s);

        foreach (var email in emails)
        {
            (await UserAsync(email)).Should().NotBeNull();
        }

        (await MembershipsAsync(s.Handle)).Should().HaveCount(5, "four people and the requester");
        (await MemberAuditAsync(s.Handle)).Should().HaveCount(5);
        job.Sources.Single(p => p.Name == typeof(Membership).FullName).Done.Should().Be(4);
    }

    [Fact]
    public async Task A_unique_violation_from_a_sign_up_at_the_same_time_is_retried_and_then_matches_the_account()
    {
        var email = Email("race");
        var s = await NewAsync(_ => [Line(email)]);
        Guid racer = default;
        Runner.BeforeChunkSave = async () =>
        {
            racer = (await AccountAsync(email)).Id;
            Runner.BeforeChunkSave = null;
        };

        var first = async () => await Runner.RunAsync(s.Handle, s.JobId, TimeSpan.FromMinutes(5), Ct);
        await first.Should().ThrowAsync<TenantImportRetryException>("the account was made between the lookup and the commit, which is not the row's fault");
        (await JobAsync(s)).State.Should().NotBe(TenantImportState.Failed);

        var job = await CompletedAsync(s);

        (await UserAsync(email))!.Id.Should().Be(racer);
        (await MembershipAsync(s.Handle, racer)).Should().NotBeNull("the second attempt matches the account that won");
        job.Warnings.Should().NotContainKey(TenantImportMembers.IdChanged, "the first attempt's counts went with its chunk");
    }

    // ---------------------------------------------------------------- the requester and the archive's administrators

    [Fact]
    public async Task The_requester_keeps_their_archive_roles_and_gains_Admin_and_is_the_only_administrator_when_members_are_off()
    {
        var role = (Id: Guid.NewGuid(), Name: Name());
        var (admin, offEmail) = (Email("archadmin"), Email("off"));
        var on = await NewAsync(
            c => [Line(c.RequesterEmail, roles: [role.Name], status: "Suspended", profile: new() { ["ward"] = "w1" }), Line(admin, roles: ["Admin"])],
            h => [RoleLine(h, role.Id, role.Name)]);
        var off = await NewAsync(c => [Line(c.RequesterEmail, roles: ["Admin"]), Line(offEmail, roles: ["Admin"])], importMembers: false);

        await CompletedAsync(on);
        await CompletedAsync(off);

        var mine = (await MembershipsAsync(on.Handle)).Where(m => m.UserId == on.UserId).ToList();
        mine.Should().ContainSingle("the archive's row is changed and not added to");
        mine[0].RoleIds.Should().BeEquivalentTo([role.Id, SystemRoles.AdminRoleId]);
        mine[0].Status.Should().Be(MembershipStatus.Active);
        mine[0].Profile.Should().Equal(new Dictionary<string, string> { ["ward"] = "w1" });
        (await MembershipAsync(on.Handle, (await UserAsync(admin))!.Id))!.RoleIds.Should().Equal(SystemRoles.AdminRoleId);

        var only = await MembershipsAsync(off.Handle);
        only.Should().ContainSingle().Which.Should().Match<Membership>(m => m.UserId == off.UserId);
        only[0].RoleIds.Should().Equal(SystemRoles.AdminRoleId);
        (await UserAsync(offEmail)).Should().BeNull();
    }

    [Fact]
    public async Task Archive_administrators_become_administrators_and_each_audit_row_names_the_requester_and_holds_no_email_or_profile_value()
    {
        var role = (Id: Guid.NewGuid(), Name: Name());
        var fresh = $"{Marker}-new@{Domain}";
        var known = await AccountAsync($"{Marker}-known@{Domain}");
        var s = await NewAsync(
            _ =>
            [
                Line(fresh, roles: ["Admin", role.Name], name: $"{Marker} Name", profile: new() { ["ward"] = $"{Marker}-ward" }),
                Line(known.Email, roles: ["Admin"], profile: new() { ["ward"] = $"{Marker}-other" }),
            ],
            h => [RoleLine(h, role.Id, role.Name)]);

        var job = await CompletedAsync(s);

        job.Warnings[TenantImportMembers.Admin].Should().Be(2);
        var created = (await UserAsync(fresh))!;
        (await MembershipAsync(s.Handle, created.Id))!.RoleIds.Should().Contain(SystemRoles.AdminRoleId);
        (await MembershipAsync(s.Handle, known.Id))!.RoleIds.Should().Equal(SystemRoles.AdminRoleId);
        var audit = await MemberAuditAsync(s.Handle);
        audit.Should().HaveCount(3, "two members and the requester's grant at the end");
        var rows = audit.Where(a => a.TargetId == created.Id.ToString() || a.TargetId == known.Id.ToString()).ToList();
        rows.Should().HaveCount(2);
        rows.Should().OnlyContain(a => a.ActorUserId == s.UserId && a.ActorUsername == "import-test");
        var text = JsonSerializer.Serialize(audit);
        text.Should().Contain("importJobId").And.Contain("roleNames").And.Contain("profileAdded");
        text.Should().NotContainEquivalentOf(Marker, "no email, name or profile value is in an audit row");
        text.Should().NotContain(Domain);
    }

    [Fact]
    public async Task An_imported_member_gets_a_token_for_the_handle_with_the_roles_the_archive_named()
    {
        var role = (Id: Guid.NewGuid(), Name: Name());
        var email = Email("token");
        var s = await NewAsync(_ => [Line(email, roles: [role.Name])], h => [RoleLine(h, role.Id, role.Name)]);
        await CompletedAsync(s);
        var user = (await UserAsync(email))!;

        await using var session = Store.QuerySession();
        var (roleIds, membership) = await MembershipRoles.ResolveAsync(session, user, s.Handle, Ct);
        using var scope = Host.Services.CreateScope();
        var issued = await scope.ServiceProvider.GetRequiredService<ITokenIssuer>().IssueAccessTokenAsync(user, s.Handle, null, Ct);

        membership.Should().NotBeNull();
        roleIds.Should().Equal(role.Id);
        issued.Allowed.Should().BeTrue(issued.DenialReason);
        issued.Roles.Should().Equal(role.Name);
    }

    // ---------------------------------------------------------------- the cap

    private string BigArchive(string handle, int lines, string file)
    {
        var inventory = Walker.Inventory();
        return TenantImportTestArchive.Write(inventory, ImportDir, handle, [ArchiveSource.Of(typeof(Membership), Enumerable.Repeat("{\"status\":\"Active\"}", lines).ToList())], file);
    }

    [Fact]
    public async Task An_archive_with_more_member_rows_than_the_cap_is_refused_by_check_and_409_at_start_and_claims_nothing()
    {
        TenantImportLimits.MaxMemberRows.Should().Be(100_000);
        var (over, exact) = (NewHandle(), NewHandle());
        var overFile = $"{over}.tenant-export.zip";
        BigArchive(over, 100_001, overFile);
        var exactFile = $"{exact}.tenant-export.zip";
        BigArchive(exact, 100_000, exactFile);
        var client = await PlatformAsync();

        var check = await PostAsync(client, string.Format(CheckRoute, over), new { file = overFile, importMembers = true });
        var plainCheck = await PostAsync(client, string.Format(CheckRoute, over), new { file = overFile });
        var exactCheck = await PostAsync(client, string.Format(CheckRoute, exact), new { file = exactFile, importMembers = true });
        var start = await PostAsync(client, string.Format(StartRoute, over), new { file = overFile, importMembers = true });

        check.Body.GetProperty("canImport").GetBoolean().Should().BeFalse();
        check.Body.GetProperty("refusals").EnumerateArray().Select(e => e.GetString()).Should().Contain(TenantImportSentences.TooManyMembers);
        plainCheck.Body.GetProperty("canImport").GetBoolean().Should().BeTrue("the cap is for the members, and they are not asked for");
        exactCheck.Body.GetProperty("canImport").GetBoolean().Should().BeTrue("a hundred thousand rows are the most");
        start.Status.Should().Be(HttpStatusCode.Conflict);
        start.Body.GetProperty("refusals").EnumerateArray().Select(e => e.GetString()).Should().Contain(TenantImportSentences.TooManyMembers);
        await using var read = Store.QuerySession();
        (await read.Query<Tenant>().AnyAsync(t => t.Slug == over, Ct)).Should().BeFalse("nothing was claimed");
        await using var partition = Store.QuerySession(over);
        (await partition.Query<TenantImportJob>().AnyAsync(Ct)).Should().BeFalse();
    }

    // ---------------------------------------------------------------- erase, round trip and what is said

    [Fact]
    public async Task The_erase_of_an_imported_handle_removes_its_memberships_counts_peopleKept_and_leaves_the_accounts()
    {
        var elsewhere = await AccountAsync(Email("elsewhere"));
        var other = NewHandle();
        await using (var session = Store.LightweightSession())
        {
            session.Store(new Membership { Id = Guid.NewGuid(), UserId = elsewhere.Id, TenantSlug = other });
            await session.SaveChangesAsync(Ct);
        }

        var fresh = Email("sole");
        var s = await NewAsync(_ => [Line(fresh), Line(elsewhere.Email)]);
        await CompletedAsync(s);
        (await MembershipAsync(s.Handle, elsewhere.Id)).Should().NotBeNull("the import gave the member of another tenant one here, which the erase has to take back");
        await using (var shared = Store.LightweightSession())
        {
            var tenant = await shared.Query<Tenant>().FirstAsync(t => t.Slug == s.Handle, Ct);
            tenant.Status = TenantStatus.Suspended;
            shared.Store(tenant);
            await shared.SaveChangesAsync(Ct);
        }

        var eraser = ActivatorUtilities.CreateInstance<TenantEraser>(Host.Services);
        TenantEraseOutcome outcome;
        var calls = 0;
        do
        {
            outcome = await eraser.EraseAsync(s.Handle, Guid.NewGuid(), "import-test", new TenantEraseLimits(50, 100_000), Ct);
        }
        while (outcome.Kind == TenantEraseKind.Partial && ++calls < 20);

        outcome.Kind.Should().Be(TenantEraseKind.Erased, outcome.Message);
        (await MembershipsAsync(s.Handle)).Should().BeEmpty("the memberships go with the handle");
        outcome.PeopleKept.Should().Be(2, "the new account and the requester belong to no other tenant, and the account that has another does not count");
        (await UserAsync(fresh)).Should().NotBeNull("an account is not a tenant's data and stays");
        (await UserAsync(elsewhere.Email)).Should().NotBeNull();
        (await MembershipAsync(s.Handle, elsewhere.Id)).Should().BeNull("the erase took the membership of this handle");
        (await MembershipsAsync(other)).Should().ContainSingle().Which.UserId.Should().Be(elsewhere.Id, "the membership in another tenant is not touched");
    }

    private static List<JsonNode> MembersOf(string zipPath)
    {
        using var zip = ZipFile.OpenRead(zipPath);
        using var reader = new StreamReader(zip.GetEntry(TenantExportPaths.MembersEntry)!.Open());
        var lines = new List<JsonNode>();
        while (reader.ReadLine() is { Length: > 0 } line)
        {
            lines.Add(JsonNode.Parse(line)!);
        }

        return lines;
    }

    private async Task<string> ExportAsync(string handle)
    {
        var started = await Exports.StartAsync(handle, false, Guid.NewGuid(), "import-test", Ct);
        started.Kind.Should().Be(TenantExportKind.Ok, started.Message);
        for (var slice = 0; slice < 60; slice++)
        {
            if (!await Host.Services.GetRequiredService<TenantExportRunner>().RunAsync(handle, started.Job!.Id, TimeSpan.FromMinutes(5), Ct))
            {
                break;
            }
        }

        var job = (await Exports.FindAsync(handle, started.Job!.Id, Ct))!;
        job.State.Should().Be(TenantExportState.Completed, job.Message);
        await using var archive = Exports.OpenArchive(handle, job)!;
        var copy = Path.Combine(Directory.CreateDirectory(Path.Combine(_root, "copies")).FullName, $"{handle}-{Guid.NewGuid():N}.zip");
        await using (var target = File.Create(copy))
        {
            await archive.CopyToAsync(target, Ct);
        }

        return copy;
    }

    /// <summary>The members a tenant of every kind of member would export: each status, a tenant role, the platform Admin, a profile and a name.</summary>
    private async Task SeedMembersAsync(string handle)
    {
        var role = new Role { Id = Guid.NewGuid(), Name = Name("seedrole"), TenantSlug = handle };
        await using var shared = Store.LightweightSession();
        shared.Store(role);
        (string Email, MembershipStatus Status, Guid[] Roles, string? Name, Dictionary<string, string> Profile)[] people =
        [
            (Email("seeda"), MembershipStatus.Active, [role.Id], "Ada Lovelace", new() { ["ward"] = "w1" }),
            (Email("seedb"), MembershipStatus.Suspended, [], null, []),
            (Email("seedc"), MembershipStatus.Removed, [role.Id], null, []),
            (Email("seedd"), MembershipStatus.Active, [SystemRoles.AdminRoleId], null, []),
        ];
        var day = new DateTime(2024, 5, 6, 7, 8, 9, DateTimeKind.Utc);
        foreach (var (email, status, roles, name, profile) in people)
        {
            var user = new User { Id = Guid.NewGuid(), Username = $"seed-{Guid.NewGuid():N}"[..14], Email = email, DisplayName = name, PasswordHash = "SENT_HASH" };
            shared.Store(user);
            shared.Store(new Membership
            {
                Id = Guid.NewGuid(), UserId = user.Id, TenantSlug = handle, Status = status, RoleIds = [.. roles], Profile = profile, JoinedAt = day.AddDays(people.Length),
            });
        }

        await shared.SaveChangesAsync(Ct);
    }

    [Fact]
    public async Task Export_erase_import_export_gives_equal_members_for_new_accounts()
    {
        var handle = NewHandle();
        _seeded.Add(handle);
        await TenantExportSeed.SeedAsync(Store, handle, 3, _tag, TenantStatus.Suspended, secrets: false, Ct);
        await SeedMembersAsync(handle);
        var exported = await ExportAsync(handle);
        var file = $"{handle}.tenant-export.zip";
        var path = Path.Combine(ImportDir, file);
        File.Copy(exported, path, overwrite: true);
        var eraser = ActivatorUtilities.CreateInstance<TenantEraser>(Host.Services);
        TenantEraseOutcome outcome;
        var calls = 0;
        do
        {
            outcome = await eraser.EraseAsync(handle, Guid.NewGuid(), "import-test", new TenantEraseLimits(50, 100_000), Ct);
        }
        while (outcome.Kind == TenantEraseKind.Partial && ++calls < 20);

        outcome.Kind.Should().Be(TenantEraseKind.Erased, outcome.Message);

        // The accounts stay after an erase, so the people are removed to make the import create them again.
        await using (var people = Store.LightweightSession())
        {
            foreach (var left in await people.Query<User>().Where(u => u.NormalizedEmail.EndsWith("@" + Domain)).ToListAsync(Ct))
            {
                people.Delete(left);
            }

            await people.SaveChangesAsync(Ct);
        }

        var s = await CreateJobAsync(handle, file, path, importMembers: true);
        var job = await CompletedAsync(s);

        var before = MembersOf(path);
        var after = MembersOf(await ExportAsync(handle));
        before.Should().NotBeEmpty();
        var wanted = before.Where(l => l["status"]!.GetValue<string>() != "Removed").ToList();
        wanted.Should().HaveCountGreaterThan(3);
        var kept = after.Where(l => l["userId"]!.GetValue<string>() != s.UserId.ToString()).ToList();
        kept.Should().HaveCount(wanted.Count, "every member but the removed one, and the requester");
        foreach (var line in wanted)
        {
            var back = kept.Single(l => l["userId"]!.GetValue<string>() == line["userId"]!.GetValue<string>());
            JsonNode.DeepEquals(back, line).Should().BeTrue($"{line.ToJsonString()} against {back.ToJsonString()}");
        }

        after.Single(l => l["userId"]!.GetValue<string>() == s.UserId.ToString())["roles"]!.AsArray().Select(r => r!.GetValue<string>()).Should().Equal("Admin");
        job.Warnings[TenantImportMembers.Removed].Should().Be(1);
        job.Warnings.Should().NotContainKey(TenantImportMembers.IdChanged);
    }

    [Fact]
    public async Task The_marker_words_in_an_email_a_name_and_a_profile_value_are_in_no_job_record_last_error_log_or_audit_row()
    {
        var role = (Id: Guid.NewGuid(), Name: Name());
        var good = await NewAsync(
            _ => [Line($"{Marker}-ok@{Domain}", roles: [role.Name, $"{Marker}-role"], name: $"{Marker} name", profile: new() { ["ward"] = $"{Marker}-ward" }),
                  Line($"{Marker}-bad profile@{Domain}"), Line($"{Marker}-x@@{Domain}"), Line(null, name: Marker)],
            h => [RoleLine(h, role.Id, role.Name)]);
        var failing = await NewAsync(_ => [Line($"{Marker}-f@{Domain}", edit: o => o["roles"] = new JsonObject { ["x"] = Marker })]);

        var done = await CompletedAsync(good);
        var failed = await RunToEndAsync(failing);

        done.Warnings[TenantImportMembers.BadEmail].Should().Be(2);
        failed.State.Should().Be(TenantImportState.Failed);
        failed.Message.Should().Be(Fixed(TenantImportMessages.BadRow));
        (await UserAsync($"{Marker}-ok@{Domain}")).Should().NotBeNull("the marker is in the account, which has to hold it, and nowhere else");
        await AssertNoMarkerAsync(good, failing);
    }

    private sealed class CapturingSink(ConcurrentQueue<string> lines) : ILogEventSink
    {
        public void Emit(LogEvent logEvent) => lines.Enqueue($"{logEvent.RenderMessage()} {logEvent.Exception}");
    }
}
