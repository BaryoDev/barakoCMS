using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using barakoCMS.Core.Interfaces;
using barakoCMS.Data;
using barakoCMS.Features.Tenants.Erase;
using barakoCMS.Features.Tenants.Exports;
using barakoCMS.Features.Tenants.Imports;
using barakoCMS.Infrastructure.Multitenancy;
using barakoCMS.Models;
using FluentAssertions;
using Marten;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Xunit;

namespace BarakoCMS.Tests.Features.Tenants;

/// <summary>
/// Moving a tenant to another instance (#897): the archive of one host is imported into a host on a database of its own that
/// never held the tenant, and what was moved is read back through that host's API.
/// </summary>
[Collection("IntegrationSerial")]
public class TenantImportSecondInstanceTests : IAsyncLifetime
{
    private const string TypeName = "movedpage";
    private const string EntrySlug = "moved-entry";
    private const string FromPath = "/old-tag";
    private const string ToPath = "/new-tag";

    private readonly IntegrationTestFixture _fixture;
    private readonly string _handle = $"sec-{Guid.NewGuid():N}"[..16];
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"barako-second-instance-{Guid.NewGuid():N}");
    private readonly List<Guid> _sourceUsers = [];
    private WebApplicationFactory<Program>? _source;

    public TenantImportSecondInstanceTests(IntegrationTestFixture fixture) => _fixture = fixture;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private sealed record Seeded(Guid Member, string Email, Guid Role, string RoleName, Guid File, byte[] Bytes, string Marker);

    [Fact]
    public async Task A_tenant_exported_here_is_served_by_a_second_instance_on_an_empty_database()
    {
        using var resolver = FastEndpointsResolver.Keep();
        _source = Build("source", connectionString: null);
        var sourceAdmin = await AdminAsync(_source);
        _sourceUsers.Add(sourceAdmin.Id);
        var seeded = await SeedSourceAsync(_source, sourceAdmin.Id);

        var here = Client(_source, sourceAdmin, _handle);
        var publicHere = Anonymous(_source);
        await AssertDeliveryAsync(publicHere, seeded);
        var memberHere = await ListedMemberAsync(here, seeded);
        var workflowsHere = await ItemsAsync(here, "/api/workflows");
        workflowsHere.Should().ContainSingle("the control: the source has the one workflow");
        var file = await ExportAsync(_source);

        var target = Build("target", await EmptyDatabaseAsync());
        var importer = await AdminAsync(target, seedRoles: true);
        await AssertNothingThereAsync(target);
        File.Copy(file, Path.Combine(Folder("target", "import"), Path.GetFileName(file)));
        await ImportAsync(target, Client(target, importer, tenant: null), Path.GetFileName(file));

        var there = Client(target, importer, _handle);
        await AssertDeliveryAsync(Anonymous(target), seeded);

        var memberThere = await ListedMemberAsync(there, seeded);
        memberThere.GetProperty("status").GetRawText().Should().Be(memberHere.GetProperty("status").GetRawText());
        await AssertNoPasswordMovedAsync(target, seeded);

        var workflowsThere = await ItemsAsync(there, "/api/workflows");
        workflowsThere.Should().ContainSingle().Which.GetRawText().Should().Be(workflowsHere[0].GetRawText());
    }

    public async ValueTask DisposeAsync()
    {
        if (_source is not null)
        {
            await RemoveFromSourceAsync(_source);
        }

        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }

        // The target's start took the job queues, and it is on another database than every later test.
        FastEndpointsResolver.ClaimJobQueues(_fixture.Services);
    }

    public ValueTask InitializeAsync() => ValueTask.CompletedTask;

    private string Folder(string instance, string kind) => Directory.CreateDirectory(Path.Combine(_root, instance, kind)).FullName;

    private WebApplicationFactory<Program> Build(string instance, string? connectionString)
    {
        var settings = new Dictionary<string, string?>
        {
            ["Tenants:Import:Directory"] = Folder(instance, "import"),
            ["Tenants:Export:Directory"] = Folder(instance, "export"),
        };
        if (connectionString is not null)
        {
            settings["DATABASE_URL"] = connectionString;
            settings["ConnectionStrings:DefaultConnection"] = connectionString;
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

    private async Task<string> EmptyDatabaseAsync()
    {
        var name = "second_instance_" + Guid.NewGuid().ToString("N")[..12];
        await using (var admin = new NpgsqlConnection(_fixture.ConnectionString))
        {
            await admin.OpenAsync(Ct);
            await using var create = new NpgsqlCommand($"CREATE DATABASE \"{name}\"", admin);
            await create.ExecuteNonQueryAsync(Ct);
        }

        return new NpgsqlConnectionStringBuilder(_fixture.ConnectionString) { Database = name }.ConnectionString;
    }

    private sealed record Admin(Guid Id, string Username);

    private static async Task<Admin> AdminAsync(WebApplicationFactory<Program> host, bool seedRoles = false)
    {
        var store = host.Services.GetRequiredService<IDocumentStore>();
        await using var session = store.LightweightSession();
        if (seedRoles)
        {
            await DataSeeder.SeedRolesAsync(session);
            await session.SaveChangesAsync(Ct);
        }

        var admin = new Admin(Guid.NewGuid(), $"mover-{Guid.NewGuid():N}"[..18]);
        session.Store(new User
        {
            Id = admin.Id, Username = admin.Username, Email = $"{admin.Username}@example.test", RoleIds = [SystemRoles.SuperAdminRoleId],
        });
        await session.SaveChangesAsync(Ct);
        return admin;
    }

    private HttpClient Client(WebApplicationFactory<Program> host, Admin admin, string? tenant)
    {
        var client = host.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue(
            "Bearer",
            _fixture.CreateToken(["SuperAdmin"], admin.Id.ToString(), new Dictionary<string, string> { ["Username"] = admin.Username }));
        if (tenant is not null)
        {
            client.DefaultRequestHeaders.Add("X-Tenant", tenant);
        }

        return client;
    }

    private HttpClient Anonymous(WebApplicationFactory<Program> host)
    {
        var client = host.CreateClient();
        client.DefaultRequestHeaders.Add("X-Tenant", _handle);
        return client;
    }

    // ---------------------------------------------------------------- the source

    private async Task<Seeded> SeedSourceAsync(WebApplicationFactory<Program> host, Guid adminId)
    {
        var suffix = Guid.NewGuid().ToString("N")[..10];
        var bytes = FileSamples.Png(Guid.NewGuid().ToByteArray());
        var fileId = await SaveFileAsync(host, adminId, bytes);
        var seeded = new Seeded(
            Guid.NewGuid(), $"member-{suffix}@example.test", Guid.NewGuid(), $"moved-editor-{suffix}", fileId, bytes, $"marker-{suffix}");
        _sourceUsers.Add(seeded.Member);

        var store = host.Services.GetRequiredService<IDocumentStore>();
        await using (var shared = store.LightweightSession())
        {
            shared.Store(new Tenant { Id = Guid.NewGuid(), Slug = _handle, Name = "Moved", Status = TenantStatus.Active });
            shared.Store(new Role { Id = seeded.Role, Name = seeded.RoleName, TenantSlug = _handle });
            shared.Store(new User { Id = seeded.Member, Username = $"member-{suffix}", Email = seeded.Email, PasswordHash = $"hash-{suffix}" });
            shared.Store(new Membership
            {
                Id = Guid.NewGuid(), UserId = seeded.Member, TenantSlug = _handle, Status = MembershipStatus.Active,
                RoleIds = [seeded.Role], Profile = new(), JoinedAt = DateTime.UtcNow,
            });
            await shared.SaveChangesAsync(Ct);
        }

        await SeedPartitionAsync(store, seeded.Marker);
        return seeded;
    }

    private async Task<Guid> SaveFileAsync(WebApplicationFactory<Program> host, Guid owner, byte[] bytes)
    {
        using var scope = host.Services.CreateScopeForTenant(_handle);
        using var content = new MemoryStream(bytes);
        var saved = await scope.ServiceProvider.GetRequiredService<IFileStore>().SaveAsync(
            new FileToStore { Content = content, FileName = "moved.png", ContentType = "image/png", IsPublic = true, Owner = owner }, Ct);
        saved.File.Should().NotBeNull(saved.Refused ?? string.Empty);
        return saved.File!.Id;
    }

    private async Task SeedPartitionAsync(IDocumentStore store, string marker)
    {
        await using var session = store.LightweightSession(_handle);
        session.Store(new ContentTypeDefinition
        {
            Id = Guid.NewGuid(), Name = TypeName, DisplayName = "Moved page", IsPubliclyDeliverable = true,
            Fields = new List<FieldDefinition>
            {
                new() { Name = "Title", Type = "string", Sensitivity = SensitivityLevel.Public },
                new() { Name = "Slug", Type = "slug", Sensitivity = SensitivityLevel.Public },
            },
        });
        session.Store(new barakoCMS.Models.Content
        {
            Id = Guid.NewGuid(), ContentType = TypeName, Status = ContentStatus.Published, Sensitivity = SensitivityLevel.Public,
            Data = new Dictionary<string, object> { ["Title"] = marker, ["Slug"] = EntrySlug },
            CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow,
        });
        session.Store(new UrlRedirect { Id = Guid.NewGuid(), FromPath = FromPath, ToPath = ToPath, Permanent = true });
        session.Store(new WorkflowDefinition
        {
            Id = Guid.NewGuid(), Name = "moved-flow", TriggerContentType = TypeName, TriggerEvent = "Created", Enabled = true,
            Conditions = new() { ["Title"] = marker },
            Actions =
            [
                new WorkflowAction
                {
                    Type = "Email",
                    Parameters = new() { ["To"] = "team@example.test", ["Subject"] = marker, ["Body"] = "moved" },
                },
            ],
        });
        await session.SaveChangesAsync(Ct);
    }

    // ---------------------------------------------------------------- the move

    private async Task<string> ExportAsync(WebApplicationFactory<Program> host)
    {
        var exports = host.Services.GetRequiredService<TenantExportService>();
        exports.EnqueueRuns = false;
        var started = await exports.StartAsync(_handle, false, Guid.NewGuid(), "move-test", Ct);
        started.Kind.Should().Be(TenantExportKind.Ok, started.Message);
        var runner = host.Services.GetRequiredService<TenantExportRunner>();
        for (var slice = 0; slice < 60; slice++)
        {
            if (!await runner.RunAsync(_handle, started.Job!.Id, TimeSpan.FromMinutes(5), Ct))
            {
                break;
            }
        }

        var job = (await exports.FindAsync(_handle, started.Job!.Id, Ct))!;
        job.State.Should().Be(TenantExportState.Completed, job.Message);
        var copy = Path.Combine(_root, $"{_handle}.tenant-export.zip");
        await using var archive = exports.OpenArchive(_handle, job)!;
        await using var file = File.Create(copy);
        await archive.CopyToAsync(file, Ct);
        return copy;
    }

    private async Task AssertNothingThereAsync(WebApplicationFactory<Program> target)
    {
        var store = target.Services.GetRequiredService<IDocumentStore>();
        await using var shared = store.QuerySession();
        (await shared.Query<Tenant>().AnyAsync(t => t.Slug == _handle, Ct)).Should().BeFalse("the control: the target never held the tenant");
        await using var partition = store.QuerySession(_handle);
        (await partition.Query<barakoCMS.Models.Content>().AnyAsync(Ct)).Should().BeFalse("the control: the target has none of its content");
    }

    private async Task ImportAsync(WebApplicationFactory<Program> target, HttpClient platform, string file)
    {
        var imports = target.Services.GetRequiredService<TenantImportService>();
        imports.EnqueueRuns = false;
        using var response = await platform.PostAsJsonAsync(
            $"/api/tenants/{_handle}/imports", new { file, enableWorkflows = true, importMembers = true }, Ct);
        var text = await response.Content.ReadAsStringAsync(Ct);
        response.StatusCode.Should().Be(HttpStatusCode.Accepted, text);
        using var accepted = JsonDocument.Parse(text);
        var jobId = accepted.RootElement.GetProperty("id").GetGuid();

        var runner = target.Services.GetRequiredService<TenantImportRunner>();
        for (var slice = 0; slice < 60; slice++)
        {
            if (!await runner.RunAsync(_handle, jobId, TimeSpan.FromMinutes(5), Ct))
            {
                break;
            }
        }

        var job = (await imports.FindAsync(_handle, jobId, Ct))!;
        job.State.Should().Be(TenantImportState.Completed, job.Message);
    }

    // ---------------------------------------------------------------- what an instance answers

    private async Task AssertDeliveryAsync(HttpClient anonymous, Seeded seeded)
    {
        using var page = await anonymous.GetAsync($"/api/public/{TypeName}/{EntrySlug}", Ct);
        var text = await page.Content.ReadAsStringAsync(Ct);
        page.StatusCode.Should().Be(HttpStatusCode.OK, text);
        text.Should().Contain(seeded.Marker);

        using var file = await anonymous.GetAsync($"/api/public/files/{seeded.File}", Ct);
        file.StatusCode.Should().Be(HttpStatusCode.OK);
        (await file.Content.ReadAsByteArrayAsync(Ct)).Should().Equal(seeded.Bytes);

        using var moved = await anonymous.GetAsync($"/api/public/redirects/resolve?path={Uri.EscapeDataString(FromPath)}", Ct);
        moved.StatusCode.Should().Be(HttpStatusCode.OK);
        using var rule = JsonDocument.Parse(await moved.Content.ReadAsStringAsync(Ct));
        rule.RootElement.GetProperty("toPath").GetString().Should().Be(ToPath);
        rule.RootElement.GetProperty("status").GetInt32().Should().Be(301);
    }

    private static async Task<List<JsonElement>> ItemsAsync(HttpClient client, string url)
    {
        using var response = await client.GetAsync(url, Ct);
        var text = await response.Content.ReadAsStringAsync(Ct);
        response.StatusCode.Should().Be(HttpStatusCode.OK, text);
        using var body = JsonDocument.Parse(text);
        return body.RootElement.GetProperty("items").EnumerateArray().Select(item => item.Clone()).ToList();
    }

    private static async Task<JsonElement> ListedMemberAsync(HttpClient client, Seeded seeded)
    {
        var members = await ItemsAsync(client, "/api/tenants/members");
        var member = members.Should().ContainSingle(m => m.GetProperty("email").GetString() == seeded.Email).Which;
        member.GetProperty("userId").GetGuid().Should().Be(seeded.Member);
        member.GetProperty("roleIds").EnumerateArray().Select(id => id.GetGuid()).Should().Equal(seeded.Role);

        var roles = await ItemsAsync(client, "/api/tenants/members/roles");
        roles.Should().ContainSingle(r => r.GetProperty("id").GetGuid() == seeded.Role)
            .Which.GetProperty("name").GetString().Should().Be(seeded.RoleName);
        return member;
    }

    private static async Task AssertNoPasswordMovedAsync(WebApplicationFactory<Program> target, Seeded seeded)
    {
        await using var session = target.Services.GetRequiredService<IDocumentStore>().QuerySession();
        var user = (await session.LoadAsync<User>(seeded.Member, Ct))!;
        user.PasswordHash.Should().BeNullOrEmpty("no password moves");
        user.RoleIds.Should().BeEmpty("a moved member holds no role outside the tenant");
    }

    // ---------------------------------------------------------------- cleanup

    private async Task RemoveFromSourceAsync(WebApplicationFactory<Program> source)
    {
        var store = source.Services.GetRequiredService<IDocumentStore>();
        await using (var partition = store.LightweightSession(_handle))
        {
            partition.DeleteWhere<TenantExportJob>(x => x.Id != Guid.Empty);
            await partition.SaveChangesAsync();
        }

        await using var shared = store.LightweightSession();
        if (await shared.Query<Tenant>().FirstOrDefaultAsync(t => t.Slug == _handle) is { } tenant)
        {
            tenant.Status = TenantStatus.Suspended;
            shared.Store(tenant);
            await shared.SaveChangesAsync();
            var eraser = ActivatorUtilities.CreateInstance<TenantEraser>(source.Services);
            for (var call = 0; call < 20; call++)
            {
                var outcome = await eraser.EraseAsync(_handle, Guid.NewGuid(), "move-test", new TenantEraseLimits(50, 100_000), CancellationToken.None);
                if (outcome.Kind != TenantEraseKind.Partial)
                {
                    break;
                }
            }
        }

        await using var cleanup = store.LightweightSession();
        cleanup.DeleteWhere<Role>(r => r.TenantSlug == _handle);
        cleanup.DeleteWhere<Tenant>(x => x.Slug == _handle);
        cleanup.DeleteWhere<Membership>(x => x.TenantSlug == _handle);
        cleanup.DeleteWhere<AuditEvent>(x => x.TargetId == _handle || x.TenantSlug == _handle);
        foreach (var id in _sourceUsers)
        {
            cleanup.DeleteWhere<User>(u => u.Id == id);
        }

        await cleanup.SaveChangesAsync();
    }
}
