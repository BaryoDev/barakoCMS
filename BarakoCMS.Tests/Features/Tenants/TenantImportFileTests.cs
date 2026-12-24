using System.Collections.Concurrent;
using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using barakoCMS.Core.Interfaces;
using barakoCMS.Features.Tenants;
using barakoCMS.Features.Tenants.Erase;
using barakoCMS.Features.Tenants.Exports;
using barakoCMS.Features.Tenants.Imports;
using barakoCMS.Features.Tenants.TenantDocuments;
using barakoCMS.Infrastructure.Auth;
using barakoCMS.Infrastructure.Multitenancy;
using barakoCMS.Models;
using BarakoCMS.Files;
using FluentAssertions;
using Marten;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Xunit;
using ContentDoc = barakoCMS.Models.Content;

namespace BarakoCMS.Tests.Features.Tenants;

/// <summary>
/// The files of a tenant import (#897, pass 3b-2). Archives are hand built, except the round trip, which reads the real export of a
/// seeded tenant. The bytes go through the Files module's own store into Postgres, the host's default storage. Every assertion over
/// a list first asserts it is not empty. Nothing waits on a clock.
/// </summary>
[Collection("IntegrationSerial")]
public class TenantImportFileTests : IAsyncLifetime
{
    private const string CheckRoute = "/api/tenants/{0}/imports/check";
    private const string StartRoute = "/api/tenants/{0}/imports";
    private const string DownMarker = "SCANNER-DOWN";
    private const string InfectedMarker = "INFECTED-SAMPLE";

    private readonly IntegrationTestFixture _fixture;
    private readonly string _tag = $"f{Guid.NewGuid():N}"[..10];
    private readonly List<string> _handles = [];
    private readonly List<string> _seeded = [];
    private readonly List<Guid> _users = [];
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"barako-import-files-{Guid.NewGuid():N}");
    private WebApplicationFactory<Program>? _host;

    public TenantImportFileTests(IntegrationTestFixture fixture) => _fixture = fixture;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private string ImportDir => Directory.CreateDirectory(Path.Combine(_root, "import")).FullName;

    private string ExportDir => Directory.CreateDirectory(Path.Combine(_root, "export")).FullName;

    private string Domain => $"{_tag}.test";

    private WebApplicationFactory<Program> Host => _host ??= BuildHost(null, null);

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

    private WebApplicationFactory<Program> BuildHost(Action<IServiceCollection>? services, Dictionary<string, string?>? extra)
    {
        var settings = new Dictionary<string, string?>
        {
            ["Tenants:Import:Directory"] = ImportDir,
            ["Tenants:Export:Directory"] = ExportDir,
        };
        foreach (var (key, value) in extra ?? [])
        {
            settings[key] = value;
        }

        return _fixture.WithWebHostBuilder(builder =>
        {
            builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(settings));
            foreach (var (key, value) in settings)
            {
                builder.UseSetting(key, value);
            }

            if (services is not null)
            {
                builder.ConfigureServices(services);
            }
        });
    }

    /// <summary>Makes this test's host with a service or a setting of its own. Called before anything else asks for the host.</summary>
    private void UseHost(Action<IServiceCollection>? services = null, Dictionary<string, string?>? settings = null)
    {
        _host.Should().BeNull("a test picks its host before it uses one");
        _host = BuildHost(services, settings);
    }

    public ValueTask InitializeAsync() => ValueTask.CompletedTask;

    public async ValueTask DisposeAsync()
    {
        if (_host is not null)
        {
            Runner.BeforeChunkSave = null;
            Runner.AfterChunk = null;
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
                partition.DeleteWhere<StoredFile>(x => x.Id != Guid.Empty);
                partition.DeleteWhere<FileBlob>(x => x.Id != string.Empty);
                partition.DeleteWhere<UrlRedirect>(x => x.Id != Guid.Empty);
                partition.DeleteWhere<JobRecord>(r => r.CommandType.Contains("TenantImportCommand"));
                await partition.SaveChangesAsync();
                await using var shared = Store.LightweightSession();
                shared.DeleteWhere<Tenant>(x => x.Slug == slug);
                shared.DeleteWhere<Membership>(x => x.TenantSlug == slug);
                shared.DeleteWhere<AuditEvent>(x => x.TargetId == slug || x.TenantSlug == slug);
                await shared.SaveChangesAsync();
            }

            await using var users = Store.LightweightSession();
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
        await EraseAsync(eraser, slug);
    }

    private async Task<TenantEraseOutcome> EraseAsync(TenantEraser eraser, string slug)
    {
        TenantEraseOutcome outcome;
        var calls = 0;
        do
        {
            outcome = await eraser.EraseAsync(slug, Guid.NewGuid(), "import-test", new TenantEraseLimits(50, 100_000), CancellationToken.None);
        }
        while (outcome.Kind == TenantEraseKind.Partial && ++calls < 20);

        return outcome;
    }

    // ---------------------------------------------------------------- archives, lines and jobs

    private sealed record Scenario(string Handle, string File, string Path, Guid JobId, Guid UserId);

    /// <summary>One file of a hand built archive: its bytes, the line that names it, and what is odd about it.</summary>
    private sealed record Spec(
        Guid Id, byte[] Bytes, string Name = "a.pdf", string Type = "application/pdf", bool IsPublic = false, Guid Owner = default,
        bool NoEntry = false, Guid? Parent = null, Action<JsonObject>? Edit = null, Func<string, string>? Raw = null);

    private string NewHandle()
    {
        var handle = $"if-{Guid.NewGuid():N}"[..16];
        _handles.Add(handle);
        return handle;
    }

    private string Email(string name = "p") => $"{name}-{Guid.NewGuid():N}"[..14] + "@" + Domain;

    private string Json(object document) => Store.Options.Serializer().ToJson(document);

    private static byte[] Pdf(int extra = 64) => [.. FileSamples.Pdf(), .. RandomNumberGenerator.GetBytes(extra)];

    private static Spec File(byte[]? bytes = null, Guid? id = null, string name = "a.pdf", Guid owner = default) =>
        new(id ?? Guid.NewGuid(), bytes ?? Pdf(), name, Owner: owner);

    /// <summary>A line of the <c>StoredFile</c> source as the export writes one, with a provider, a key and an address of the source host.</summary>
    private string FileLine(Spec s)
    {
        var line = JsonNode.Parse(Json(new StoredFile
        {
            Id = s.Id, FileName = s.Name, ContentType = s.Type, Size = s.Bytes.Length, Provider = "postgres",
            StorageKey = $"private/{Guid.NewGuid():N}.pdf", IsPublic = s.IsPublic, ParentFileId = s.Parent, UploadedBy = s.Owner,
            CreatedAt = DateTime.UtcNow.AddDays(-2),
        }))!.AsObject();
        s.Edit?.Invoke(line);
        return s.Raw?.Invoke(line.ToJsonString()) ?? line.ToJsonString();
    }

    private static string MemberLine(string email, Guid id) => new JsonObject
    {
        ["userId"] = id.ToString(),
        ["email"] = email,
        ["displayName"] = null,
        ["roles"] = new JsonArray(),
        ["status"] = "Active",
        ["joinedAt"] = DateTime.UtcNow.AddDays(-3).ToString("O"),
        ["profile"] = new JsonObject(),
    }.ToJsonString();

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

    /// <summary>Builds the archive of a new handle with the files given, plans it and creates the job, the claim included. Nothing is run.</summary>
    private async Task<Scenario> NewAsync(
        IReadOnlyList<Spec> specs, IReadOnlyList<string>? members = null, bool importMembers = false, bool? importFiles = null,
        Func<string, byte[], byte[]>? tamper = null, IEnumerable<(Guid Id, byte[] Data)>? extraEntries = null, ArchiveSource? other = null, Action<string>? damage = null,
        IEnumerable<ArchiveSource>? more = null)
    {
        var handle = NewHandle();
        var requester = await RequesterAsync();
        List<ArchiveSource> sources = [];
        if (members is not null)
        {
            sources.Add(ArchiveSource.Of(typeof(Membership), [.. members]));
        }

        if (other is not null)
        {
            sources.Add(other);
        }

        sources.AddRange(more ?? []);
        var lines = specs.Select(FileLine).ToList();
        if (lines.Count > 0)
        {
            sources.Add(ArchiveSource.Of(typeof(StoredFile), lines));
        }

        var entries = specs.Where(s => !s.NoEntry && s.Parent is null).Select(s => (s.Id, s.Bytes)).DistinctBy(e => e.Id).Concat(extraEntries ?? []).ToList();
        var file = $"{handle}.tenant-export.zip";
        var path = TenantImportTestArchive.Write(Walker.Inventory(), ImportDir, handle, sources, file, tamper: tamper, files: entries);
        damage?.Invoke(path);
        return await CreateJobAsync(handle, file, path, importMembers, importFiles, requester);
    }

    private async Task<Scenario> CreateJobAsync(
        string handle, string file, string path, bool importMembers, bool? importFiles = null, (Guid Id, string Email)? requester = null)
    {
        var who = requester ?? await RequesterAsync();
        TenantImportHandleState state;
        await using (var registry = Store.QuerySession())
        {
            state = await TenantImportAccess.StateOfAsync(registry, handle, Ct);
        }

        // As the start asks it: what this host's file store says.
        var files = importFiles ?? Host.Services.GetRequiredService<TenantImportFileHost>().CanImport(handle);
        var planned = await TenantImportPlans.PlanAsync(path, handle, state, TenantExportOptions.From(Config), Walker, Ct, importMembers, files);
        planned.Accepted.Should().BeTrue(string.Join("; ", planned.Plan.Refusals));
        var created = await Service.CreateAsync(handle, file, enableWorkflows: false, planned, who.Id, "import-test", Ct, importMembers);
        created.Kind.Should().Be(TenantImportCreateKind.Created);
        return new Scenario(handle, file, path, created.Job!.Id, who.Id);
    }

    private async Task<TenantImportJob> JobAsync(Scenario s) => (await Service.FindAsync(s.Handle, s.JobId, Ct))!;

    /// <summary>The longest any wait in this class may take. A run that does not end in this time fails the test with a message and does not hang the class.</summary>
    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(60);

    /// <summary>The work budget of one slice of a run. Short, so a run that spins instead of working is cut off and asked again.</summary>
    private static readonly TimeSpan Slice = TimeSpan.FromSeconds(10);

    /// <summary>Runs <paramref name="work"/> with a token that is cancelled after <see cref="Bound"/>, and fails with a clear message when it is.</summary>
    private static async Task<T> WithinAsync<T>(string what, Func<CancellationToken, Task<T>> work)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        limit.CancelAfter(Bound);
        try
        {
            return await work(limit.Token);
        }
        catch (OperationCanceledException) when (limit.IsCancellationRequested && !Ct.IsCancellationRequested)
        {
            throw new TimeoutException($"{what} did not finish in {Bound.TotalSeconds:0} s");
        }
    }

    /// <summary>One slice of the run of a job, with the bound. Throws what the run throws.</summary>
    private Task<bool> SliceAsync(Scenario s, TimeSpan? budget = null) =>
        WithinAsync("a slice of the import run", limit => Runner.RunAsync(s.Handle, s.JobId, budget ?? Slice, limit));

    /// <summary>Runs the job until a slice says it has nothing more to do, for at most <see cref="Bound"/> in all. A job that is still running then fails the test.</summary>
    private async Task<TenantImportJob> RunToEndAsync(Scenario s)
    {
        var clock = System.Diagnostics.Stopwatch.StartNew();
        var ended = false;
        while (!ended && clock.Elapsed < Bound)
        {
            ended = !await SliceAsync(s);
        }

        var job = await JobAsync(s);
        if (!ended)
        {
            throw new TimeoutException($"the import job did not reach a final state in {Bound.TotalSeconds:0} s (state {job.State}, message {job.Message})");
        }

        return job;
    }

    private async Task<TenantImportJob> CompletedAsync(Scenario s)
    {
        var job = await RunToEndAsync(s);
        job.State.Should().Be(TenantImportState.Completed, job.Message);
        return job;
    }

    private static string Fixed(string reason) => TenantImportMessages.Stopped(reason);

    private async Task<List<StoredFile>> RecordsAsync(string handle)
    {
        await using var session = Store.QuerySession(handle);
        return [.. await session.Query<StoredFile>().ToListAsync(Ct)];
    }

    private async Task<List<string>> BlobsAsync(string handle)
    {
        await using var session = Store.QuerySession(handle);
        return [.. (await session.Query<FileBlob>().ToListAsync(Ct)).Select(b => b.Id)];
    }

    private async Task<byte[]?> BytesAsync(string handle, Guid id)
    {
        using var scope = Host.Services.CreateScopeForTenant(handle);
        await using var stream = await scope.ServiceProvider.GetRequiredService<IFileStore>().OpenForRunAsync(id, Ct);
        if (stream is null)
        {
            return null;
        }

        using var copy = new MemoryStream();
        await stream.CopyToAsync(copy, Ct);
        return copy.ToArray();
    }

    private async Task SetTenantStatusAsync(string handle, TenantStatus status)
    {
        await using var shared = Store.LightweightSession();
        var tenant = await shared.Query<Tenant>().FirstAsync(t => t.Slug == handle, Ct);
        tenant.Status = status;
        shared.Store(tenant);
        await shared.SaveChangesAsync(Ct);
    }

    // ---------------------------------------------------------------- the real export, for the round trip

    private async Task<string> ExportAsync(string handle)
    {
        var started = await Exports.StartAsync(handle, false, Guid.NewGuid(), "import-test", Ct);
        started.Kind.Should().Be(TenantExportKind.Ok, started.Message);
        var runner = Host.Services.GetRequiredService<TenantExportRunner>();
        var clock = System.Diagnostics.Stopwatch.StartNew();
        while (clock.Elapsed < Bound
               && await WithinAsync("a slice of the export run", limit => runner.RunAsync(handle, started.Job!.Id, Slice, limit)))
        {
        }

        var job = (await Exports.FindAsync(handle, started.Job!.Id, Ct))!;
        job.State.Should().Be(TenantExportState.Completed, job.Message);
        await using var archive = Exports.OpenArchive(handle, job)!;
        var copy = Path.Combine(Directory.CreateDirectory(Path.Combine(_root, "copies")).FullName, $"{handle}-{Guid.NewGuid():N}.zip");
        await using (var target = System.IO.File.Create(copy))
        {
            await archive.CopyToAsync(target, Ct);
        }

        return copy;
    }

    private static List<JsonNode> LinesOf(string zipPath, string entryStart)
    {
        using var zip = ZipFile.OpenRead(zipPath);
        var lines = new List<JsonNode>();
        foreach (var entry in zip.Entries.Where(e => e.FullName.StartsWith(entryStart, StringComparison.Ordinal)).OrderBy(e => e.FullName, StringComparer.Ordinal))
        {
            using var reader = new StreamReader(entry.Open());
            while (reader.ReadLine() is { Length: > 0 } line)
            {
                lines.Add(JsonNode.Parse(line)!);
            }
        }

        return lines;
    }

    private static List<JsonNode> FileLinesOf(string zipPath) =>
        LinesOf(zipPath, $"data/{TenantExportPaths.SourceFolder(CoreTenantImportPolicies.StoredFileSource)}/part-");

    private static Dictionary<string, byte[]> FileEntriesOf(string zipPath)
    {
        using var zip = ZipFile.OpenRead(zipPath);
        var entries = new Dictionary<string, byte[]>();
        foreach (var entry in zip.Entries.Where(e => e.FullName.StartsWith("files/", StringComparison.Ordinal)))
        {
            using var copy = new MemoryStream();
            using var stream = entry.Open();
            stream.CopyTo(copy);
            entries[entry.FullName] = copy.ToArray();
        }

        return entries;
    }

    /// <summary>Stores a file of the seeded tenant as an upload does, and sets the texts an editor would.</summary>
    private async Task<Guid> UploadAsync(string handle, byte[] bytes, string name, string type, bool isPublic, Guid owner, string? alt = null, string? caption = null)
    {
        using var scope = Host.Services.CreateScopeForTenant(handle);
        using var content = new MemoryStream(bytes);
        var saved = await scope.ServiceProvider.GetRequiredService<IFileStore>().SaveAsync(
            new FileToStore { Content = content, FileName = name, ContentType = type, IsPublic = isPublic, Owner = owner }, Ct);
        saved.File.Should().NotBeNull(saved.Refused ?? string.Empty);
        if (alt is not null || caption is not null)
        {
            await using var session = Store.LightweightSession(handle);
            var record = (await session.LoadAsync<StoredFile>(saved.File!.Id, Ct))!;
            record.Alt = alt;
            record.Caption = caption;
            session.Store(record);
            await session.SaveChangesAsync(Ct);
        }

        return saved.File!.Id;
    }

    [Fact]
    public async Task Export_erase_import_export_gives_equal_bytes_for_every_file_and_equal_rows_but_provider_key_and_public_url()
    {
        var handle = NewHandle();
        _seeded.Add(handle);
        var owner = Guid.NewGuid();
        var ownerEmail = Email("uploader");
        _users.Add(owner);
        var day = new DateTime(2024, 5, 6, 7, 8, 9, DateTimeKind.Utc);
        await using (var shared = Store.LightweightSession())
        {
            shared.Store(new Tenant { Id = Guid.NewGuid(), Slug = handle, Name = "files tenant", Status = TenantStatus.Suspended });
            shared.Store(new User { Id = owner, Username = $"up-{owner:n}"[..14], Email = ownerEmail, PasswordHash = "SENT_HASH", RoleIds = [] });
            shared.Store(new Membership { Id = Guid.NewGuid(), UserId = owner, TenantSlug = handle, Status = MembershipStatus.Active, RoleIds = [], Profile = [], JoinedAt = day });
            await shared.SaveChangesAsync(Ct);
        }

        var ids = new[]
        {
            await UploadAsync(handle, Pdf(), "contract.pdf", "application/pdf", false, owner, alt: "a contract", caption: "signed"),
            await UploadAsync(handle, FileSamples.Image("image/png"), "cover.png", "image/png", true, Guid.Empty, alt: "a cover", caption: "front"),
            await UploadAsync(handle, Pdf(), "readme.pdf", "application/pdf", false, Guid.Empty),
        };
        var exported = await ExportAsync(handle);
        var file = $"{handle}.tenant-export.zip";
        var path = Path.Combine(ImportDir, file);
        System.IO.File.Copy(exported, path, overwrite: true);
        var eraser = ActivatorUtilities.CreateInstance<TenantEraser>(Host.Services);
        (await EraseAsync(eraser, handle)).Kind.Should().Be(TenantEraseKind.Erased);
        (await RecordsAsync(handle)).Should().BeEmpty("the erase took the records");
        (await BlobsAsync(handle)).Should().BeEmpty("and the bytes");

        var s = await CreateJobAsync(handle, file, path, importMembers: true);
        var job = await CompletedAsync(s);

        job.Sources.Select(p => p.Name).Should().Contain(CoreTenantImportPolicies.StoredFileSource);
        job.Warnings.Keys.Where(k => k.StartsWith("files", StringComparison.Ordinal)).Should().BeEmpty("every file is a member's or nobody's, of an allowed type, and has its bytes");
        var again = await ExportAsync(handle);
        var before = FileLinesOf(path);
        var after = FileLinesOf(again);
        before.Should().HaveCount(3);
        after.Should().HaveCount(3);
        foreach (var line in before)
        {
            var back = after.Single(l => l["Id"]!.GetValue<string>() == line["Id"]!.GetValue<string>());
            back["StorageKey"]!.GetValue<string>().Should().NotBe(line["StorageKey"]!.GetValue<string>(), "this host mints the key");
            var (left, right) = (line.DeepClone().AsObject(), back.DeepClone().AsObject());
            foreach (var host in new[] { "Provider", "StorageKey", "PublicUrl" })
            {
                left.Remove(host);
                right.Remove(host);
            }

            JsonNode.DeepEquals(left, right).Should().BeTrue($"{left.ToJsonString()} against {right.ToJsonString()}");
        }

        var (first, second) = (FileEntriesOf(path), FileEntriesOf(again));
        first.Should().HaveCount(3);
        second.Keys.Should().BeEquivalentTo(first.Keys);
        foreach (var (name, bytes) in first)
        {
            second[name].Should().Equal(bytes, name);
        }

        var records = (await RecordsAsync(handle)).ToDictionary(r => r.Id);
        foreach (var id in ids)
        {
            records[id].StorageKey.Should().Be(FileKeys.ForImport(records[id].IsPublic, records[id].ContentType == "image/png" ? ".png" : ".pdf", handle, id));
            (await BytesAsync(handle, id)).Should().Equal(first[$"files/{id:D}"]);
        }

        records[ids[0]].UploadedBy.Should().Be(owner, "the uploader is a member again");

        // The members compare equal too: the member the export wrote is the member the import made.
        var members = LinesOf(path, TenantExportPaths.MembersEntry);
        var membersAgain = LinesOf(again, TenantExportPaths.MembersEntry);
        members.Should().ContainSingle();
        var kept = membersAgain.Single(l => l["userId"]!.GetValue<string>() == owner.ToString());
        JsonNode.DeepEquals(kept, members[0]).Should().BeTrue($"{members[0].ToJsonString()} against {kept.ToJsonString()}");
    }

    // ---------------------------------------------------------------- what a hostile archive cannot do

    [Fact]
    public async Task A_row_naming_another_tenants_key_reads_and_erases_only_the_new_key()
    {
        var other = NewHandle();
        var otherKey = $"private/{Guid.NewGuid():N}.pdf";
        var otherId = Guid.NewGuid();
        var otherBytes = Pdf();
        await using (var partition = Store.LightweightSession(other))
        {
            partition.Store(new StoredFile { Id = otherId, FileName = "theirs.pdf", StorageKey = otherKey, Size = otherBytes.Length, ContentType = "application/pdf" });
            partition.Store(new FileBlob { Id = otherKey, Data = otherBytes });
            await partition.SaveChangesAsync(Ct);
        }

        var id = Guid.NewGuid();
        var mine = Pdf();
        var hostile = File(mine, id) with
        {
            Edit = o =>
            {
                o["Provider"] = "s3";
                o["StorageKey"] = otherKey;
                o["PublicUrl"] = "https://evil.example/theirs.pdf";
                o["Size"] = 999_999;
            },
        };
        var s = await NewAsync([hostile]);

        await CompletedAsync(s);

        var record = (await RecordsAsync(s.Handle)).Should().ContainSingle().Subject;
        record.Provider.Should().Be("postgres", "the provider is this host's");
        record.StorageKey.Should().NotBe(otherKey).And.MatchRegex(new Regex(@"^private/[0-9a-f]{32}\.pdf$"));
        record.StorageKey.Should().Be(FileKeys.ForImport(false, ".pdf", s.Handle, id));
        record.Size.Should().Be(mine.Length, "the size is the verified length");
        (await BlobsAsync(s.Handle)).Should().ContainSingle().Which.Should().Be(record.StorageKey);
        (await BytesAsync(s.Handle, id)).Should().Equal(mine);

        await SetTenantStatusAsync(s.Handle, TenantStatus.Suspended);
        var eraser = ActivatorUtilities.CreateInstance<TenantEraser>(Host.Services);
        var outcome = await EraseAsync(eraser, s.Handle);

        outcome.Kind.Should().Be(TenantEraseKind.Erased, outcome.Message);
        (await RecordsAsync(s.Handle)).Should().BeEmpty();
        (await BlobsAsync(s.Handle)).Should().BeEmpty();
        (await RecordsAsync(other)).Should().ContainSingle().Which.StorageKey.Should().Be(otherKey, "the other tenant's record survived the import and the erase");
        (await BlobsAsync(other)).Should().ContainSingle().Which.Should().Be(otherKey, "and so did its object");
    }

    [Fact]
    public async Task A_public_url_in_the_row_is_not_served_or_redirected_to()
    {
        var png = FileSamples.Image("image/png");
        var id = Guid.NewGuid();
        var spec = new Spec(id, png, "cover.png", "image/png", IsPublic: true, Edit: o => o["PublicUrl"] = "https://evil.example/cover.png");
        var s = await NewAsync([spec]);

        await CompletedAsync(s);

        var record = (await RecordsAsync(s.Handle)).Should().ContainSingle().Subject;
        record.IsPublic.Should().BeTrue();
        record.PublicUrl.Should().BeNull("an address comes from this host's storage, and Postgres has none");
        using var scope = Host.Services.CreateScopeForTenant(s.Handle);
        var files = scope.ServiceProvider.GetRequiredService<IFileStore>();
        (await files.PublicUrlAsync(id, Ct)).Should().Be($"/api/public/files/{id}");
        ((await files.FindPublicAsync(id, Ct))!.PublicUrl ?? string.Empty).Should().NotContain("evil");
    }

    [Fact]
    public async Task A_changed_byte_in_a_file_entry_fails_the_job_with_Changed_and_that_file_leaves_no_record_or_bytes()
    {
        var good = File();
        var bad = File();
        var s = await NewAsync(
            [good, bad], tamper: (path, bytes) => path == $"files/{bad.Id:D}" ? [.. bytes[..^1], (byte)(bytes[^1] ^ 0xFF)] : bytes);

        var job = await RunToEndAsync(s);

        job.State.Should().Be(TenantImportState.Failed);
        job.Message.Should().Be(Fixed(TenantImportMessages.Changed));
        var records = await RecordsAsync(s.Handle);
        records.Select(r => r.Id).Should().Equal([good.Id], "the file before it was stored, and that file was not");
        (await BlobsAsync(s.Handle)).Should().ContainSingle().Which.Should().Be(records[0].StorageKey, "no object but the good file's");
    }

    [Fact]
    public async Task A_line_with_an_empty_id_or_a_field_of_the_wrong_type_stops_the_job_with_a_fixed_sentence()
    {
        var empty = await NewAsync([File() with { Id = Guid.Empty, NoEntry = true }]);
        var wrong = await NewAsync([File() with { Edit = o => o["IsPublic"] = "yes" }]);
        var number = await NewAsync([File() with { Edit = o => o["FileName"] = 7 }]);

        var emptyJob = await RunToEndAsync(empty);
        var wrongJob = await RunToEndAsync(wrong);
        var numberJob = await RunToEndAsync(number);

        emptyJob.State.Should().Be(TenantImportState.Failed);
        emptyJob.Message.Should().Be(Fixed(TenantImportMessages.BadRowId));
        wrongJob.State.Should().Be(TenantImportState.Failed);
        wrongJob.Message.Should().Be(Fixed(TenantImportMessages.BadRow));
        numberJob.Message.Should().Be(Fixed(TenantImportMessages.BadRow));
        foreach (var handle in new[] { empty.Handle, wrong.Handle, number.Handle })
        {
            (await RecordsAsync(handle)).Should().BeEmpty();
            (await BlobsAsync(handle)).Should().BeEmpty();
        }
    }

    [Fact]
    public async Task A_line_with_a_repeated_field_a_bad_time_a_wrong_id_type_or_a_lone_surrogate_stops_the_job_with_the_bad_row_sentence()
    {
        var cases = new Dictionary<string, Spec>
        {
            ["repeated field"] = File() with { Raw = l => l[..^1] + ",\"Alt\":\"x\",\"Alt\":\"y\"}" },
            ["time that is no time"] = File() with { Edit = o => o["CreatedAt"] = "not a time" },
            ["uploader of the wrong type"] = File() with { Edit = o => o["UploadedBy"] = 5 },
            ["parent of the wrong type"] = File() with { Edit = o => o["ParentFileId"] = true },
            ["lone surrogate"] = File() with { Raw = l => l.Replace("\"FileName\":\"a.pdf\"", "\"FileName\":\"\\ud800\"") },
        };
        var scenarios = new Dictionary<string, Scenario>();
        foreach (var (name, spec) in cases)
        {
            scenarios[name] = await NewAsync([spec]);
        }

        scenarios.Should().HaveCount(5);
        foreach (var (name, s) in scenarios)
        {
            var job = await RunToEndAsync(s);

            job.State.Should().Be(TenantImportState.Failed, name);
            job.Message.Should().Be(Fixed(TenantImportMessages.BadRow), name);
            (await RecordsAsync(s.Handle)).Should().BeEmpty(name);
        }
    }

    [Fact]
    public async Task An_entry_whose_compressed_stream_is_cut_fails_the_job_with_Changed_and_leaves_no_record_or_bytes()
    {
        var spec = File();
        var s = await NewAsync([spec], damage: path => BreakDeflate(path, spec.Id));

        var job = await RunToEndAsync(s);

        job.State.Should().Be(TenantImportState.Failed);
        job.Message.Should().Be(Fixed(TenantImportMessages.Changed), "a damaged stream is a damaged archive and not a retry");
        (await RecordsAsync(s.Handle)).Should().BeEmpty();
        (await BlobsAsync(s.Handle)).Should().BeEmpty();
    }

    /// <summary>Overwrites the first bytes of an entry's compressed data in place with a deflate block type that does not exist, so the sizes and the directory stay as they were.</summary>
    private static void BreakDeflate(string path, Guid id)
    {
        var bytes = System.IO.File.ReadAllBytes(path);
        var name = Encoding.ASCII.GetBytes($"files/{id:D}");
        var at = bytes.AsSpan().IndexOf(name);
        at.Should().BeGreaterThan(30);
        var header = at - 30;
        BitConverter.ToUInt16(bytes, header + 8).Should().Be(8, "the entry is deflated, so there is a stream to break");
        var data = at + name.Length + BitConverter.ToUInt16(bytes, header + 28);
        for (var i = 0; i < 4; i++)
        {
            bytes[data + i] = 0xFF;
        }

        System.IO.File.WriteAllBytes(path, bytes);
    }

    [Fact]
    public async Task An_import_with_entries_members_and_other_rows_and_no_files_writes_all_of_them_and_ends()
    {
        var member = Guid.NewGuid();
        _users.Add(member);
        var by = Guid.NewGuid();
        ContentDoc Entry() => new()
        {
            Id = Guid.NewGuid(), ContentType = $"t-{_tag}", Data = new() { ["v"] = "x" }, Status = ContentStatus.Draft, CreatedAt = DateTime.UtcNow,
            UpdatedAt = DateTime.UtcNow, CreatedBy = by, LastModifiedBy = by,
        };
        var entries = new[] { Entry(), Entry() };
        var redirects = new[] { new UrlRedirect { Id = Guid.NewGuid(), FromPath = $"/{_tag}/a", ToPath = "/b" }, new UrlRedirect { Id = Guid.NewGuid(), FromPath = $"/{_tag}/c", ToPath = "/d" } };
        var s = await NewAsync(
            [], [MemberLine(Email("m"), member)], importMembers: true,
            more: [ArchiveSource.Of(typeof(ContentDoc), [.. entries.Select(Json)]), ArchiveSource.Of(typeof(UrlRedirect), [.. redirects.Select(Json)])]);

        var job = await CompletedAsync(s);

        job.Sources.Select(p => p.Name).Should().NotContain(CoreTenantImportPolicies.StoredFileSource);
        job.Sources.Should().NotBeEmpty().And.OnlyContain(p => p.Finished);
        await using var read = Store.QuerySession(s.Handle);
        (await read.Query<ContentDoc>().CountAsync(Ct)).Should().Be(2);
        (await read.Query<UrlRedirect>().CountAsync(Ct)).Should().Be(2);
        await using var shared = Store.QuerySession();
        (await shared.Query<Membership>().Where(m => m.TenantSlug == s.Handle).Select(m => m.UserId).ToListAsync(Ct))
            .Should().BeEquivalentTo([member, s.UserId], "the member of the archive, and the requester the import makes an admin of the handle");
        job.Warnings.Keys.Where(k => k.StartsWith("files", StringComparison.Ordinal)).Should().BeEmpty("no files were listed, so no file is counted");
    }

    [Fact]
    public async Task An_import_with_files_only_and_one_with_entries_that_no_source_names_count_what_no_row_names()
    {
        var spec = File();
        var filesOnly = await NewAsync([spec]);
        var stray = (Guid.NewGuid(), Pdf());
        var strays = await NewAsync([], extraEntries: [stray, (Guid.NewGuid(), Pdf())], more: [ArchiveSource.Of(typeof(UrlRedirect), [Json(new UrlRedirect { Id = Guid.NewGuid(), FromPath = $"/{_tag}/z", ToPath = "/y" })])]);
        var noPart = await NewAsync([], extraEntries: [stray], more: [ArchiveSource.Of(typeof(StoredFile))]);

        var only = await CompletedAsync(filesOnly);
        var none = await CompletedAsync(strays);
        var empty = await CompletedAsync(noPart);

        only.Warnings.Keys.Where(k => k.StartsWith("files", StringComparison.Ordinal)).Should().BeEmpty();
        (await RecordsAsync(filesOnly.Handle)).Should().ContainSingle().Which.Id.Should().Be(spec.Id);
        empty.Warnings[TenantImportFiles.Unreferenced].Should().Be(1, "a StoredFile source with no part has no chunk to count, so the verify pass does");
        none.Warnings[TenantImportFiles.Unreferenced].Should().Be(2, "entries with no StoredFile source are named by no row");
        (await RecordsAsync(strays.Handle)).Should().BeEmpty();
    }

    [Fact]
    public async Task A_store_that_says_it_imports_and_throws_NotSupported_skips_and_counts_the_file_and_the_job_goes_on()
    {
        UseHost(services =>
        {
            services.RemoveAll<IFileStore>();
            services.AddScoped<IFileStore, StoreThatRefusesTheCall>();
        });
        var s = await NewAsync([File(), File()], importFiles: true);

        var job = await CompletedAsync(s);

        job.Warnings[TenantImportFiles.CannotImport].Should().Be(2);
        (await RecordsAsync(s.Handle)).Should().BeEmpty();
    }

    /// <summary>A store that reports it can import and does not override the call.</summary>
    private sealed class StoreThatRefusesTheCall : IFileStore
    {
        public bool CanEraseAll => true;

        public bool CanImport => true;

        public Task<StoredFileInfo?> FindPublicAsync(Guid id, CancellationToken cancellationToken = default) => Task.FromResult<StoredFileInfo?>(null);

        public Task<Stream?> OpenPublicAsync(Guid id, CancellationToken cancellationToken = default) => Task.FromResult<Stream?>(null);

        public Task<FileEraseResult> EraseAllAsync(int batchSize, IReadOnlyCollection<Guid> skip, CancellationToken cancellationToken = default) =>
            Task.FromResult(new FileEraseResult(0, []));

        public Task<FileImportResult> ImportAsync(FileToImport file, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }

    [Fact]
    public async Task A_second_run_over_an_infected_file_writes_the_one_audit_row()
    {
        var scanner = new ContentScanner { Down = false };
        UseHost(services =>
        {
            services.RemoveAll<IFileScanner>();
            services.AddSingleton<IFileScanner>(scanner);
        });
        var infected = File([.. Encoding.ASCII.GetBytes(InfectedMarker), .. Pdf()]);
        var s = await NewAsync([infected]);
        var fired = 0;
        Runner.BeforeChunkSave = () => fired++ == 0 ? throw new IOException("killed") : Task.CompletedTask;

        var killed = () => SliceAsync(s);
        await killed.Should().ThrowAsync<TenantImportRetryException>();
        Runner.BeforeChunkSave = null;
        var job = await CompletedAsync(s);

        job.Warnings[TenantImportFiles.Infected].Should().Be(1);
        await using var read = Store.QuerySession();
        (await read.Query<AuditEvent>().CountAsync(e => e.Action == "file.refused.infected" && e.TenantSlug == s.Handle, Ct)).Should().Be(1, "the rerun judged the file again and wrote no second row");
    }

    [Fact]
    public async Task A_second_line_for_one_id_in_a_chunk_stops_the_job_with_the_repeated_id_sentence()
    {
        var one = File();
        var s = await NewAsync([one, one]);

        var job = await RunToEndAsync(s);

        job.State.Should().Be(TenantImportState.Failed);
        job.Message.Should().Be(Fixed(TenantImportMessages.DuplicateRow));
        (await RecordsAsync(s.Handle)).Should().ContainSingle().Which.Id.Should().Be(one.Id, "the store committed the first line's file on its own session before the second line stopped the job");
        (await BlobsAsync(s.Handle)).Should().ContainSingle();
        await using (var shared = Store.QuerySession())
        {
            (await shared.Query<Tenant>().FirstAsync(t => t.Slug == s.Handle, Ct)).Status.Should().Be(TenantStatus.Suspended);
        }

        var eraser = ActivatorUtilities.CreateInstance<TenantEraser>(Host.Services);
        (await EraseAsync(eraser, s.Handle)).Kind.Should().Be(TenantEraseKind.Erased);
        (await RecordsAsync(s.Handle)).Should().BeEmpty("the erase of the suspended handle removes it");
        (await BlobsAsync(s.Handle)).Should().BeEmpty();
    }

    [Fact]
    public async Task An_id_that_exists_in_the_handle_and_is_not_this_imports_stops_the_job_with_the_repeated_id_sentence()
    {
        var spec = File();
        var s = await NewAsync([spec]);
        await using (var partition = Store.LightweightSession(s.Handle))
        {
            partition.Store(new StoredFile
            {
                Id = spec.Id, FileName = "old.pdf", StorageKey = $"private/{Guid.NewGuid():N}.pdf", Size = 3, ContentType = "application/pdf",
            });
            await partition.SaveChangesAsync(Ct);
        }

        var job = await RunToEndAsync(s);

        job.State.Should().Be(TenantImportState.Failed);
        job.Message.Should().Be(Fixed(TenantImportMessages.DuplicateRow));
        (await RecordsAsync(s.Handle)).Should().ContainSingle().Which.FileName.Should().Be("old.pdf", "the record that was there is not written over");
        (await BlobsAsync(s.Handle)).Should().BeEmpty("no bytes for an id that is not this import's");
    }

    [Fact]
    public async Task A_row_with_no_entry_a_variant_row_and_an_entry_with_no_row_are_counted_and_write_nothing_for_the_bytes()
    {
        var good = File();
        var variant = File() with { Parent = good.Id, NoEntry = true };
        var noEntry = File() with { NoEntry = true };
        var unnamed = (Guid.NewGuid(), Pdf());
        var s = await NewAsync([good, variant, noEntry], extraEntries: [unnamed]);

        var job = await CompletedAsync(s);

        job.Warnings[TenantImportFiles.VariantsSkipped].Should().Be(1);
        job.Warnings[TenantImportFiles.WithoutBytes].Should().Be(1);
        job.Warnings[TenantImportFiles.Unreferenced].Should().Be(1);
        var records = await RecordsAsync(s.Handle);
        records.Select(r => r.Id).Should().Equal([good.Id], "only the file that has a row and an entry");
        (await BlobsAsync(s.Handle)).Should().ContainSingle();
        (await BytesAsync(s.Handle, unnamed.Item1)).Should().BeNull("the entry no row names was never read");
    }

    [Fact]
    public async Task A_file_over_10_MB_an_empty_file_and_an_infected_file_are_skipped_and_counted_and_the_job_goes_on()
    {
        var scanner = new ContentScanner();
        UseHost(services =>
        {
            services.RemoveAll<IFileScanner>();
            services.AddSingleton<IFileScanner>(scanner);
        });
        var ok = File();
        var large = File(new byte[10 * 1024 * 1024 + 1]);
        var empty = File([]);
        var infected = File([.. Encoding.ASCII.GetBytes(InfectedMarker), .. Pdf()]);
        var svg = new Spec(Guid.NewGuid(), Encoding.ASCII.GetBytes("<svg xmlns=\"http://www.w3.org/2000/svg\"/>"), "logo.svg", "image/svg+xml");
        var s = await NewAsync([ok, large, empty, infected, svg]);

        var job = await CompletedAsync(s);

        job.Warnings[TenantImportFiles.TooLarge].Should().Be(1);
        job.Warnings[TenantImportFiles.Empty].Should().Be(1);
        job.Warnings[TenantImportFiles.Infected].Should().Be(1);
        job.Warnings[TenantImportFiles.TypeReset].Should().Be(1);
        job.Sources.Single(p => p.Name == CoreTenantImportPolicies.StoredFileSource).Done.Should().Be(5, "a skip is a row that was read");
        var records = (await RecordsAsync(s.Handle)).ToDictionary(r => r.Id);
        records.Keys.Should().BeEquivalentTo([ok.Id, svg.Id]);
        records[svg.Id].ContentType.Should().Be("application/octet-stream", "an svg is never served as one");
        records[svg.Id].StorageKey.Should().EndWith(".bin");
        (await BlobsAsync(s.Handle)).Should().HaveCount(2);
    }

    // ---------------------------------------------------------------- who owns a file

    [Fact]
    public async Task An_uploader_who_is_a_member_keeps_the_file_one_who_is_not_and_every_uploader_with_members_off_owns_nothing()
    {
        var (member, outsider) = (Guid.NewGuid(), Guid.NewGuid());
        _users.Add(member);
        string[] lines = [MemberLine(Email("owner"), member)];
        var byMember = File(owner: member);
        var byOutsider = File(owner: outsider);
        var byNobody = File();
        var withMembers = await NewAsync([byMember, byOutsider, byNobody], lines, importMembers: true);
        var without = await NewAsync([File(owner: member), File(owner: outsider)], lines, importMembers: false);

        var on = await CompletedAsync(withMembers);
        var off = await CompletedAsync(without);

        var owned = (await RecordsAsync(withMembers.Handle)).ToDictionary(r => r.Id, r => r.UploadedBy);
        owned.Should().HaveCount(3);
        owned[byMember.Id].Should().Be(member, "the account is a member of the new handle, and the members come before the files");
        owned[byOutsider.Id].Should().Be(Guid.Empty, "an account that is not a member of the handle owns nothing here");
        owned[byNobody.Id].Should().Be(Guid.Empty);
        on.Warnings[TenantImportFiles.OwnerDropped].Should().Be(1, "only a named uploader that was dropped is counted");
        var none = await RecordsAsync(without.Handle);
        none.Should().HaveCount(2);
        none.Should().OnlyContain(r => r.UploadedBy == Guid.Empty, "no member was imported, so no one owns a file");
        off.Warnings[TenantImportFiles.OwnerDropped].Should().Be(2);
    }

    [Fact]
    public async Task An_imported_private_file_is_not_readable_by_a_member_who_did_not_upload_it_and_is_by_manage_all_files()
    {
        var (uploader, reader) = (Guid.NewGuid(), Guid.NewGuid());
        _users.Add(uploader);
        _users.Add(reader);
        var kept = File(owner: uploader);
        var s = await NewAsync([kept], [MemberLine(Email("up"), uploader), MemberLine(Email("rd"), reader)], importMembers: true);

        await CompletedAsync(s);

        using var scope = Host.Services.CreateScopeForTenant(s.Handle);
        var files = scope.ServiceProvider.GetRequiredService<IFileStore>();
        (await files.FindAsync(kept.Id, Caller(uploader), Ct)).Should().NotBeNull("the uploader reads it as they would an upload");
        (await files.FindAsync(kept.Id, Caller(reader), Ct)).Should().BeNull("a member who did not upload it does not");
        (await files.FindAsync(kept.Id, Caller(s.UserId), Ct)).Should().NotBeNull("the requester holds manage_all_files through SuperAdmin");
    }

    private static ClaimsPrincipal Caller(Guid userId) => new(new ClaimsIdentity(
        [new Claim("UserId", userId.ToString()), new Claim("Username", $"imp-{userId:N}"), new Claim(ClaimTypes.Role, "User")],
        "Test", "Username", ClaimTypes.Role));

    // ---------------------------------------------------------------- chunks, kills and failures

    [Fact]
    public async Task A_chunk_of_files_ends_at_the_byte_bound_and_commits_inside_the_lease_with_default_settings()
    {
        // The bound is the export's PartMaxBytes. Set to 2 MB here so six files of 700 KB are two chunks of three.
        UseHost(settings: new() { ["Tenants:Export:PartMaxBytes"] = (2L * 1024 * 1024).ToString() });
        var specs = Enumerable.Range(0, 6).Select(_ => File(Pdf(700_000))).ToList();
        var s = await NewAsync(specs);
        var seen = new List<(int Chunk, int Stored)>();
        Runner.AfterChunk = async chunk => seen.Add((chunk, (await RecordsAsync(s.Handle)).Count));

        var job = await CompletedAsync(s);

        seen.Should().Equal([(1, 3), (2, 6)], "a chunk ends once the entries it opened add up to the bound, so it is a few big files and not all of them");
        (await RecordsAsync(s.Handle)).Should().HaveCount(6);
        (await BlobsAsync(s.Handle)).Should().HaveCount(6);
        job.Sources.Single(p => p.Name == CoreTenantImportPolicies.StoredFileSource).Done.Should().Be(6);
        TenantImportRunner.SliceBudget(Config).Should().BeGreaterThan(TimeSpan.Zero, "the slice that holds these chunks is the queue's half lease");
    }

    [Fact]
    public async Task A_chunk_of_files_ends_after_a_file_once_the_slice_is_out_of_time()
    {
        var specs = Enumerable.Range(0, 3).Select(_ => File()).ToList();
        var s = await NewAsync(specs);
        var seen = new List<int>();
        Runner.AfterChunk = async _ => seen.Add((await RecordsAsync(s.Handle)).Count);

        // A budget of one tick is spent as soon as one file is done, so each slice writes one chunk of one file.
        for (var slice = 0; slice < 60 && await SliceAsync(s, TimeSpan.FromTicks(1)); slice++)
        {
        }

        (await JobAsync(s)).State.Should().Be(TenantImportState.Completed);
        seen.Should().Equal([1, 2, 3], "each chunk ended after its first file because the slice was out of time");
    }

    [Fact]
    public async Task A_job_killed_between_the_bytes_and_the_cursor_resumes_at_the_cursor_and_no_file_is_stored_twice()
    {
        var specs = Enumerable.Range(0, 3).Select(_ => File()).ToList();
        var s = await NewAsync(specs);
        var fired = 0;
        Runner.BeforeChunkSave = () => fired++ == 0 ? throw new IOException("killed") : Task.CompletedTask;

        var killed = () => SliceAsync(s);

        await killed.Should().ThrowAsync<TenantImportRetryException>();
        (await RecordsAsync(s.Handle)).Should().HaveCount(3, "the files were stored before the chunk's commit");
        var stored = (await BlobsAsync(s.Handle)).Order(StringComparer.Ordinal).ToList();
        stored.Should().HaveCount(3);
        (await JobAsync(s)).Sources.Single(p => p.Name == CoreTenantImportPolicies.StoredFileSource).Done.Should().Be(0, "the cursor is behind");

        Runner.BeforeChunkSave = null;
        var job = await CompletedAsync(s);

        var records = await RecordsAsync(s.Handle);
        records.Select(r => r.Id).Should().BeEquivalentTo(specs.Select(x => x.Id), "no second record");
        (await BlobsAsync(s.Handle)).Order(StringComparer.Ordinal).Should().Equal(stored, "the rerun wrote the same objects and no other");
        records.Select(r => r.StorageKey).Should().OnlyHaveUniqueItems();
        job.Sources.Single(p => p.Name == CoreTenantImportPolicies.StoredFileSource).Done.Should().Be(3);
        foreach (var spec in specs)
        {
            (await BytesAsync(s.Handle, spec.Id)).Should().Equal(spec.Bytes);
        }
    }

    [Fact]
    public async Task A_failed_import_after_some_files_leaves_a_handle_whose_erase_removes_every_record_and_every_object()
    {
        var (one, two) = (File(), File());
        var bad = File();
        var s = await NewAsync(
            [one, two, bad], tamper: (path, bytes) => path == $"files/{bad.Id:D}" ? [.. bytes[..^1], (byte)(bytes[^1] ^ 0xFF)] : bytes);

        var job = await RunToEndAsync(s);

        job.State.Should().Be(TenantImportState.Failed);
        (await RecordsAsync(s.Handle)).Should().HaveCount(2, "the files stored before the bad one are left");
        (await BlobsAsync(s.Handle)).Should().HaveCount(2);
        await using (var shared = Store.QuerySession())
        {
            (await shared.Query<Tenant>().FirstAsync(t => t.Slug == s.Handle, Ct)).Status.Should().Be(TenantStatus.Suspended);
        }

        var eraser = ActivatorUtilities.CreateInstance<TenantEraser>(Host.Services);
        var outcome = await EraseAsync(eraser, s.Handle);

        outcome.Kind.Should().Be(TenantEraseKind.Erased, outcome.Message);
        outcome.FailedFiles.Should().BeEmpty();
        (await RecordsAsync(s.Handle)).Should().BeEmpty();
        (await BlobsAsync(s.Handle)).Should().BeEmpty();
    }

    [Fact]
    public async Task A_scanner_that_does_not_answer_makes_the_run_retry_and_the_job_does_not_fail()
    {
        var scanner = new ContentScanner();
        UseHost(services =>
        {
            services.RemoveAll<IFileScanner>();
            services.AddSingleton<IFileScanner>(scanner);
        });
        var down = File([.. Encoding.ASCII.GetBytes(DownMarker), .. Pdf()]);
        var s = await NewAsync([down]);

        var first = () => SliceAsync(s);

        await first.Should().ThrowAsync<TenantImportRetryException>();
        var waiting = await JobAsync(s);
        waiting.State.Should().Be(TenantImportState.Running, "a scanner that is down is not a verdict on the file");
        (await RecordsAsync(s.Handle)).Should().BeEmpty();
        (await BlobsAsync(s.Handle)).Should().BeEmpty();
        scanner.Asked.Should().BeGreaterThan(0);

        scanner.Down = false;
        var job = await CompletedAsync(s);

        job.Warnings.Should().NotContainKey(TenantImportFiles.Infected);
        (await RecordsAsync(s.Handle)).Should().ContainSingle().Which.Id.Should().Be(down.Id);
    }

    /// <summary>Clean for any bytes, infected for the infected marker, and unavailable for the down marker while <see cref="Down"/> is set.</summary>
    private sealed class ContentScanner : IFileScanner
    {
        public bool Configured => true;

        public volatile bool Down = true;

        public int Asked;

        public async Task<ScanResult> ScanAsync(Stream content, CancellationToken ct = default)
        {
            Interlocked.Increment(ref Asked);
            using var copy = new MemoryStream();
            await content.CopyToAsync(copy, ct);
            var text = Encoding.ASCII.GetString(copy.ToArray());
            if (text.Contains(InfectedMarker, StringComparison.Ordinal))
            {
                return ScanResult.Infected("Test.Signature");
            }

            return Down && text.Contains(DownMarker, StringComparison.Ordinal) ? ScanResult.Unavailable("down") : ScanResult.Clean;
        }
    }

    // ---------------------------------------------------------------- the plan, and a host that cannot import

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

    private string WriteArchive(string handle, string source, IEnumerable<string> lines, IEnumerable<(Guid Id, byte[] Data)>? files = null)
    {
        var file = $"{handle}.tenant-export.zip";
        var type = source == CoreTenantImportPolicies.StoredFileSource ? typeof(StoredFile) : typeof(UrlRedirect);
        TenantImportTestArchive.Write(Walker.Inventory(), ImportDir, handle, [ArchiveSource.Of(type, [.. lines])], file, files: files);
        return file;
    }

    [Fact]
    public async Task The_check_route_plans_the_files_as_the_start_does()
    {
        var spec = File();
        var checkHandle = NewHandle();
        var checkFile = WriteArchive(checkHandle, CoreTenantImportPolicies.StoredFileSource, [FileLine(spec)], [(spec.Id, spec.Bytes)]);
        var client = await PlatformAsync();

        var check = await PostAsync(client, string.Format(CheckRoute, checkHandle), new { file = checkFile });

        check.Status.Should().Be(HttpStatusCode.OK, check.Body.ToString());
        var imported = Names(check.Body.GetProperty("willImport"), "source");
        imported.Should().Contain(CoreTenantImportPolicies.StoredFileSource, "this host's file store imports files");
        Names(check.Body.GetProperty("willSkip"), "source").Should().NotContain(CoreTenantImportPolicies.StoredFileSource);

        var handle = NewHandle();
        var file = WriteArchive(handle, CoreTenantImportPolicies.StoredFileSource, [FileLine(spec)], [(spec.Id, spec.Bytes)]);
        var started = await PostAsync(client, string.Format(StartRoute, handle), new { file });
        started.Status.Should().Be(HttpStatusCode.Accepted, started.Body.ToString());
        started.Body.GetProperty("sources").EnumerateArray().Select(e => e.GetProperty("name").GetString())
            .Should().Contain(CoreTenantImportPolicies.StoredFileSource, "the start plans the files as the check did");
        (await client.DeleteAsync($"/api/tenants/{handle}/imports/{started.Body.GetProperty("id").GetGuid()}", Ct)).StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task A_host_whose_file_store_cannot_import_skips_StoredFile_with_a_reason_and_imports_the_rest()
    {
        UseHost(services =>
        {
            services.RemoveAll<IFileStore>();
            services.AddScoped<IFileStore, ErasingStoreThatCannotImport>();
        });
        Host.Services.GetRequiredService<TenantImportFileHost>().CanImport(NewHandle()).Should().BeFalse();
        var spec = File();
        var client = await PlatformAsync();
        var checkHandle = NewHandle();
        var checkFile = WriteArchive(checkHandle, CoreTenantImportPolicies.StoredFileSource, [FileLine(spec)], [(spec.Id, spec.Bytes)]);

        var check = await PostAsync(client, string.Format(CheckRoute, checkHandle), new { file = checkFile });

        check.Status.Should().Be(HttpStatusCode.OK, check.Body.ToString());
        Names(check.Body.GetProperty("willImport"), "source").Should().NotContain(CoreTenantImportPolicies.StoredFileSource);
        check.Body.GetProperty("willSkip").EnumerateArray().Single(e => e.GetProperty("source").GetString() == CoreTenantImportPolicies.StoredFileSource)
            .GetProperty("reason").GetString().Should().Be(CoreTenantImportPolicies.FilesCannotImport);

        var startHandle = NewHandle();
        var startFile = WriteArchive(startHandle, CoreTenantImportPolicies.StoredFileSource, [FileLine(spec)], [(spec.Id, spec.Bytes)]);
        var started = await PostAsync(client, string.Format(StartRoute, startHandle), new { file = startFile });
        started.Status.Should().Be(HttpStatusCode.Accepted, started.Body.ToString());
        started.Body.GetProperty("sources").EnumerateArray().Select(e => e.GetProperty("name").GetString()).Should().NotContain(CoreTenantImportPolicies.StoredFileSource);
        (await client.DeleteAsync($"/api/tenants/{startHandle}/imports/{started.Body.GetProperty("id").GetGuid()}", Ct)).StatusCode.Should().Be(HttpStatusCode.OK);

        // The rest of the archive goes in, and the files do not fail the job.
        var redirect = new UrlRedirect { Id = Guid.NewGuid(), FromPath = $"/{_tag}/from", ToPath = "/to" };
        var s = await NewAsync([spec], other: ArchiveSource.Of(typeof(UrlRedirect), [Json(redirect)]));
        var created = await JobAsync(s);
        created.WillSkip.Should().ContainSingle(w => w.Source == CoreTenantImportPolicies.StoredFileSource).Which.Reason.Should().Be(CoreTenantImportPolicies.FilesCannotImport);
        created.Sources.Select(p => p.Name).Should().NotContain(CoreTenantImportPolicies.StoredFileSource);

        var job = await CompletedAsync(s);

        job.Warnings.Keys.Where(k => k.StartsWith("files", StringComparison.Ordinal)).Should().BeEmpty();
        await using var read = Store.QuerySession(s.Handle);
        (await read.Query<UrlRedirect>().CountAsync(Ct)).Should().Be(1);
        (await read.Query<StoredFile>().CountAsync(Ct)).Should().Be(0, "no record and no bytes for a file this host cannot store");
    }

    /// <summary>A file store that erases and cannot import, as a host that registers its own store would have.</summary>
    private sealed class ErasingStoreThatCannotImport : IFileStore
    {
        public bool CanEraseAll => true;

        public Task<StoredFileInfo?> FindPublicAsync(Guid id, CancellationToken cancellationToken = default) => Task.FromResult<StoredFileInfo?>(null);

        public Task<Stream?> OpenPublicAsync(Guid id, CancellationToken cancellationToken = default) => Task.FromResult<Stream?>(null);

        public Task<FileEraseResult> EraseAllAsync(int batchSize, IReadOnlyCollection<Guid> skip, CancellationToken cancellationToken = default) =>
            Task.FromResult(new FileEraseResult(0, []));
    }

    // ---------------------------------------------------------------- the entry, and what the docs say

    [Fact]
    public void The_entry_opener_never_gives_more_than_one_byte_past_the_size_the_manifest_states()
    {
        var big = new byte[100_000];
        using var memory = new MemoryStream();
        using (var zip = new ZipArchive(memory, ZipArchiveMode.Create, leaveOpen: true))
        {
            using var entry = zip.CreateEntry("files/x").Open();
            entry.Write(big);
        }

        using var read = new ZipArchive(new MemoryStream(memory.ToArray()), ZipArchiveMode.Read);

        using (var bounded = TenantImportEntryOpener.Open(read, "files/x", 10))
        {
            using var taken = new MemoryStream();
            bounded.CopyTo(taken);
            taken.Length.Should().Be(11, "the declared size and one more, so a longer entry is seen as longer");
        }

        using var exact = TenantImportEntryOpener.Open(read, "files/x", big.Length);
        using var all = new MemoryStream();
        exact.CopyTo(all);
        all.Length.Should().Be(big.Length);
        var missing = () => TenantImportEntryOpener.Open(read, "files/none", 1);
        missing.Should().Throw<TenantImportPartException>();
    }

    [Fact]
    public void The_import_docs_name_the_10_MB_rule_the_owner_rule_and_the_erase()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !System.IO.File.Exists(Path.Combine(dir.FullName, "barakoCMS.sln")))
        {
            dir = dir.Parent;
        }

        dir.Should().NotBeNull();
        var docs = Regex.Replace(System.IO.File.ReadAllText(Path.Combine(dir!.FullName, "docs", "tenant-export-import.md")), @"\s+", " ");
        var files = docs[docs.IndexOf("## Files", StringComparison.Ordinal)..];

        files.Should().Contain("over 10 MB").And.Contain(TenantImportFiles.TooLarge);
        files.Should().Contain("membership for that account").And.Contain(TenantImportFiles.OwnerDropped);
        files.Should().Contain("The erase of the handle").And.Contain("removes the objects first");
        foreach (var name in new[]
        {
            TenantImportFiles.VariantsSkipped, TenantImportFiles.WithoutBytes, TenantImportFiles.Unreferenced, TenantImportFiles.Empty,
            TenantImportFiles.Infected, TenantImportFiles.TypeReset,
        })
        {
            files.Should().Contain(name, "every count the job carries is named in the docs");
        }

        files.Should().Contain(CoreTenantImportPolicies.FilesCannotImport);
    }
}
