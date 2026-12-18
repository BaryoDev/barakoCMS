using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using barakoCMS.Features.Tenants.Erase;
using barakoCMS.Features.Tenants.Exports;
using barakoCMS.Features.Tenants.Imports;
using barakoCMS.Features.Tenants.TenantDocuments;
using barakoCMS.Infrastructure.Auth;
using barakoCMS.Models;
using FluentAssertions;
using Marten;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Serilog.Core;
using Serilog.Events;
using Xunit;

namespace BarakoCMS.Tests.Features.Tenants;

/// <summary>
/// The check of a tenant export archive (#897). Archives come from the real export of a seeded tenant, and the hostile
/// ones are the same archive taken apart and put back together wrong. The route is read only: it answers a plan and
/// writes one audit row.
/// </summary>
[Collection("Integration1")]
public class TenantImportCheckTests : IAsyncLifetime
{
    private const string Own = "import-sentinel-5521";
    private const string Route = "/api/tenants/{0}/imports/check";

    private static readonly string[] FixedSentences = typeof(TenantImportSentences).GetFields()
        .Where(f => f.IsLiteral && f.FieldType == typeof(string)).Select(f => (string)f.GetRawConstantValue()!)
        .Concat(typeof(TenantImportArchive).GetFields().Where(f => f.IsLiteral && f.FieldType == typeof(string)).Select(f => (string)f.GetRawConstantValue()!))
        .ToArray();

    private readonly IntegrationTestFixture _fixture;
    private readonly List<string> _seeded = [];
    private readonly List<string> _rows = [];
    private readonly ConcurrentQueue<string> _logs = new();
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"barako-import-{Guid.NewGuid():N}");
    private WebApplicationFactory<Program>? _host;

    public TenantImportCheckTests(IntegrationTestFixture fixture) => _fixture = fixture;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private string ExportDir => Path.Combine(_root, "export");

    private string ImportDir => Directory.CreateDirectory(Path.Combine(_root, "import")).FullName;

    private WebApplicationFactory<Program> Host => _host ??= BuildHost();

    private IDocumentStore Store => Host.Services.GetRequiredService<IDocumentStore>();

    private IConfiguration Config => Host.Services.GetRequiredService<IConfiguration>();

    private WebApplicationFactory<Program> BuildHost()
    {
        var settings = new Dictionary<string, string?>
        {
            ["Tenants:Export:Directory"] = ExportDir,
            ["Tenants:Export:BatchSize"] = "2",
            ["Tenants:Export:PartMaxRows"] = "3",
            ["Tenants:Import:Directory"] = ImportDir,
        };
        return _fixture.WithWebHostBuilder(builder =>
        {
            builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(settings));
            // Serilog owns logging in the host and reads sinks from the container, so a plain ILoggerProvider never sees a line.
            builder.ConfigureServices(services => services.AddSingleton<ILogEventSink>(new CapturingSink(_logs)));
        });
    }

    public ValueTask InitializeAsync() => ValueTask.CompletedTask;

    public async ValueTask DisposeAsync()
    {
        var refused = new List<string>();
        if (_host is not null)
        {
            await using (var rows = Store.LightweightSession())
            {
                foreach (var slug in _rows)
                {
                    rows.DeleteWhere<Tenant>(t => t.Slug == slug);
                }

                await rows.SaveChangesAsync();
            }

            var eraser = ActivatorUtilities.CreateInstance<TenantEraser>(Host.Services);
            foreach (var slug in _seeded)
            {
                await using var shared = Store.LightweightSession();
                var tenant = await shared.Query<Tenant>().FirstOrDefaultAsync(t => t.Slug == slug);
                if (tenant is null || tenant.Status == TenantStatus.Erased)
                {
                    continue;
                }

                tenant.Status = TenantStatus.Suspended;
                shared.Store(tenant);
                await shared.SaveChangesAsync();
                var outcome = await eraser.EraseAsync(slug, Guid.NewGuid(), "import-test", new TenantEraseLimits(50, 100_000), CancellationToken.None);
                if (outcome.Kind == TenantEraseKind.Refused)
                {
                    refused.Add($"{slug}: {outcome.Message}");
                }
            }
        }

        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }

        refused.Should().BeEmpty("a test must end with no export queued or running");
    }

    private static string NewHandle() => $"im-{Guid.NewGuid():N}"[..16];

    // ---------------------------------------------------------------- archives

    private sealed record Template(string Handle, string File, string Path);

    /// <summary>Seeds a tenant, exports it for real and copies the archive into the import folder under a bare name.</summary>
    private async Task<Template> TemplateAsync(bool includeAudit = false)
    {
        var slug = NewHandle();
        _seeded.Add(slug);
        await TenantExportSeed.SeedAsync(Store, slug, 2, Own, TenantStatus.Suspended, secrets: false, Ct);
        var exports = Host.Services.GetRequiredService<TenantExportService>();
        exports.EnqueueRuns = false;
        var runner = Host.Services.GetRequiredService<TenantExportRunner>();
        var started = await exports.StartAsync(slug, includeAudit, Guid.NewGuid(), "import-test", Ct);
        started.Kind.Should().Be(TenantExportKind.Ok, started.Message);
        for (var slice = 0; slice < 50; slice++)
        {
            if (!await runner.RunAsync(slug, started.Job!.Id, TimeSpan.FromMinutes(5), Ct))
            {
                break;
            }
        }

        var job = (await exports.FindAsync(slug, started.Job!.Id, Ct))!;
        job.State.Should().Be(TenantExportState.Completed, job.Message);
        var file = $"{slug}.tenant-export.zip";
        var path = Path.Combine(ImportDir, file);
        File.Copy(new TenantExportPaths(ExportDir).Archive(slug, job.Id), path);
        return new Template(slug, file, path);
    }

    private static List<(string Name, byte[] Data)> ReadZip(string path)
    {
        using var zip = ZipFile.OpenRead(path);
        var entries = new List<(string, byte[])>();
        foreach (var entry in zip.Entries)
        {
            using var stream = entry.Open();
            using var buffer = new MemoryStream();
            stream.CopyTo(buffer);
            entries.Add((entry.FullName, buffer.ToArray()));
        }

        return entries;
    }

    private static void WriteZip(string path, IEnumerable<(string Name, byte[] Data)> entries)
    {
        using var stream = File.Create(path);
        using var zip = new ZipArchive(stream, ZipArchiveMode.Create);
        foreach (var (name, data) in entries)
        {
            using var target = zip.CreateEntry(name).Open();
            target.Write(data);
        }
    }

    private static JsonObject ManifestOf(Template t) =>
        JsonNode.Parse(ReadZip(t.Path).Single(e => e.Name == "manifest.json").Data)!.AsObject();

    /// <summary>
    /// The template taken apart: the manifest says it is the archive of <paramref name="handle"/> (a fresh free one by default),
    /// then the caller edits the manifest and the entries, and the result is written as a new file in the import folder.
    /// </summary>
    private (string Handle, string File) Variant(
        Template t, string? handle = null, Action<JsonObject>? manifest = null, Action<List<(string Name, byte[] Data)>>? entries = null)
    {
        var target = handle ?? NewHandle();
        var list = ReadZip(t.Path);
        var m = JsonNode.Parse(list.Single(e => e.Name == "manifest.json").Data)!.AsObject();
        m["tenant"]!["handle"] = target;
        m["tenant"]!["partitionId"] = target;
        manifest?.Invoke(m);
        list.RemoveAll(e => e.Name == "manifest.json");
        entries?.Invoke(list);
        list.Add(("manifest.json", Encoding.UTF8.GetBytes(m.ToJsonString())));
        var file = $"{target}-{Guid.NewGuid():N}.zip";
        WriteZip(Path.Combine(ImportDir, file), list);
        return (target, file);
    }

    private static JsonObject SourceOf(JsonObject manifest, string name) =>
        manifest["sources"]!.AsArray().Select(s => s!.AsObject()).Single(s => s["name"]!.GetValue<string>() == name);

    // ---------------------------------------------------------------- routes

    private async Task<HttpClient> PlatformAsync()
    {
        var client = Host.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", await _fixture.StoredUserTokenAsync("SuperAdmin"));
        return client;
    }

    private async Task<HttpClient> MemberOnlySuperAdminAsync(string slug)
    {
        var userId = Guid.NewGuid();
        await using (var session = Store.LightweightSession())
        {
            session.Store(new User { Id = userId, Username = $"im-{userId:n}"[..14], Email = $"im-{userId:n}@example.com", RoleIds = [] });
            session.Store(new Membership
            {
                Id = Guid.NewGuid(), UserId = userId, TenantSlug = slug, Status = MembershipStatus.Active, RoleIds = [SystemRoles.SuperAdminRoleId],
            });
            await session.SaveChangesAsync(Ct);
        }

        var client = Host.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue(
            "Bearer", _fixture.CreateToken(["SuperAdmin"], userId.ToString(), new Dictionary<string, string> { ["tenant"] = slug }));
        client.DefaultRequestHeaders.Add("X-Tenant", slug);
        return client;
    }

    private static async Task<(HttpStatusCode Status, JsonElement Body, string Text)> CheckAsync(
        HttpClient client, string handle, string file, string? idempotencyKey = null)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, string.Format(Route, handle)) { Content = JsonContent.Create(new { file }) };
        if (idempotencyKey is not null)
        {
            request.Headers.Add("Idempotency-Key", idempotencyKey);
        }

        var response = await client.SendAsync(request, Ct);
        var text = await response.Content.ReadAsStringAsync(Ct);
        var body = text.StartsWith('{') ? JsonDocument.Parse(text).RootElement.Clone() : default;
        return (response.StatusCode, body, text);
    }

    private async Task<JsonElement> PlanAsync(string handle, string file)
    {
        var (status, body, text) = await CheckAsync(await PlatformAsync(), handle, file);
        status.Should().Be(HttpStatusCode.OK, text);
        return body;
    }

    private static List<string> Refusals(JsonElement plan) =>
        [.. plan.GetProperty("refusals").EnumerateArray().Select(r => r.GetString()!)];

    private static Dictionary<string, long> Rows(JsonElement list, string name = "source") =>
        list.EnumerateArray().ToDictionary(e => e.GetProperty(name).GetString()!, e => e.GetProperty("rows").GetInt64());

    private static string HostMajorMinor()
    {
        var version = barakoCMS.Features.Monitoring.Meta.Endpoint.ReadVersion().Split('.');
        return $"{version[0]}.{version[1]}";
    }

    // ---------------------------------------------------------------- the plan

    [Fact]
    public async Task An_archive_the_export_wrote_is_checked_and_the_plan_counts_what_it_would_import_and_skip()
    {
        var t = await TemplateAsync();
        var manifest = ManifestOf(t);

        // The handle is taken by the tenant that was exported, so the plan is whole and says no.
        var taken = await PlanAsync(t.Handle, t.File);
        Refusals(taken).Should().BeEmpty("an archive the export wrote is one this host accepts");
        taken.GetProperty("handle").GetProperty("state").GetString().Should().Be("Taken");
        taken.GetProperty("canImport").GetBoolean().Should().BeFalse("the handle is taken");

        var imported = Rows(taken.GetProperty("willImport"));
        var skipped = Rows(taken.GetProperty("willSkip"), "source");
        imported.Should().NotBeEmpty();
        skipped.Should().NotBeEmpty();
        var sources = manifest["sources"]!.AsArray().ToDictionary(s => s!["name"]!.GetValue<string>(), s => s!["rows"]!.GetValue<long>());
        var left = manifest["notExported"]!.AsArray().ToDictionary(s => s!["source"]!.GetValue<string>(), s => s!["rows"]!.GetValue<long>());
        sources.Should().NotBeEmpty();
        left.Should().NotBeEmpty();
        (imported.Values.Sum() + skipped.Values.Sum()).Should().Be(sources.Values.Sum() + left.Values.Sum());
        foreach (var (name, rows) in imported)
        {
            sources[name].Should().Be(rows, $"{name} is imported with the rows the manifest states");
        }

        skipped.Keys.Should().Contain(typeof(ApiKey).FullName!, "this host skips API keys whatever the file says")
            .And.Contain(typeof(Membership).FullName!).And.Contain(typeof(AuditEvent).FullName!);
        imported.Keys.Should().NotContain(typeof(ApiKey).FullName!).And.Contain(typeof(Content).FullName!).And.Contain(typeof(Tenant).FullName!);
        taken.GetProperty("members").GetProperty("rows").GetInt64().Should().Be(sources[typeof(Membership).FullName!]);
        taken.GetProperty("members").GetProperty("imported").GetBoolean().Should().BeFalse();
        taken.GetProperty("willSkip").EnumerateArray().Single(s => s.GetProperty("source").GetString() == typeof(Membership).FullName)
            .GetProperty("reason").GetString().Should().Contain("importMembers", "the members are listed and skipped unless the request asks");
        taken.GetProperty("files").GetProperty("count").GetInt64().Should().Be(manifest["files"]!["count"]!.GetValue<long>());
        imported.Keys.Should().Contain(barakoCMS.Features.Tenants.TenantDocuments.CoreTenantImportPolicies.StoredFileSource, "this host's file store imports files, and the check plans them as the start does");
        skipped.Keys.Should().NotContain(barakoCMS.Features.Tenants.TenantDocuments.CoreTenantImportPolicies.StoredFileSource);
        taken.GetProperty("tenant").GetProperty("handle").GetString().Should().Be(t.Handle);

        // The same archive for a free handle is one this host would import.
        var free = Variant(t);
        var plan = await PlanAsync(free.Handle, free.File);
        Refusals(plan).Should().BeEmpty();
        plan.GetProperty("handle").GetProperty("state").GetString().Should().Be("Free");
        plan.GetProperty("handle").GetProperty("matchesPath").GetBoolean().Should().BeTrue();
        plan.GetProperty("canImport").GetBoolean().Should().BeTrue();
        plan.GetProperty("hostCoreVersion").GetString().Should().NotBeNullOrEmpty();
    }

    /// <summary>
    /// The plan moved out of the route into <c>TenantImportPlans</c>, which a start and every run of a job use too. The same
    /// archive gives the same plan through both, and the plan carries the SHA-256 of the manifest and the length of the file
    /// that a job keeps to know it is the same file later.
    /// </summary>
    [Fact]
    public async Task TenantImportPlans_gives_the_same_plan_as_check_did()
    {
        var t = await TemplateAsync();
        var free = Variant(t);
        var path = Path.Combine(ImportDir, free.File);
        var routed = JsonNode.Parse((await PlanAsync(free.Handle, free.File)).GetRawText())!;

        var planned = await TenantImportPlans.PlanAsync(
            path, free.Handle, TenantImportHandleState.Free, TenantExportOptions.From(Config), Host.Services.GetRequiredService<TenantDocumentWalker>(), Ct,
            importFiles: Host.Services.GetRequiredService<TenantImportFileHost>().CanImport(free.Handle));

        routed["willImport"]!.AsArray().Should().NotBeEmpty("a plan with nothing in it would equal any other");
        JsonNode.DeepEquals(JsonSerializer.SerializeToNode(planned.Plan, new JsonSerializerOptions(JsonSerializerDefaults.Web)), routed)
            .Should().BeTrue("the route answers the plan the shared type builds");
        planned.Accepted.Should().BeTrue();
        var manifest = ReadZip(path).Single(e => e.Name == "manifest.json").Data;
        planned.ManifestSha256.Should().Be(Convert.ToHexStringLower(SHA256.HashData(manifest)), "the hash is of the manifest's bytes as they are in the archive");
        planned.ArchiveBytes.Should().Be(new FileInfo(path).Length).And.BeGreaterThan(0);
    }

    [Fact]
    public async Task The_check_plans_the_files_by_what_the_file_store_can_import_and_gives_the_plan_the_start_builds()
    {
        const string files = barakoCMS.Features.Tenants.TenantDocuments.CoreTenantImportPolicies.StoredFileSource;
        var t = await TemplateAsync();
        var free = Variant(t);
        var path = Path.Combine(ImportDir, free.File);
        await using var noImport = _fixture.WithWebHostBuilder(builder =>
        {
            builder.UseSetting("Tenants:Export:Directory", ExportDir);
            builder.UseSetting("Tenants:Import:Directory", ImportDir);
            builder.ConfigureServices(services =>
            {
                services.RemoveAll<barakoCMS.Core.Interfaces.IFileStore>();
                services.AddScoped<barakoCMS.Core.Interfaces.IFileStore, StoreThatCannotImport>();
            });
        });
        var cannot = noImport.CreateClient();
        cannot.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", await _fixture.StoredUserTokenAsync("SuperAdmin"));

        var imports = await PlanAsync(free.Handle, free.File);
        var (status, skips, text) = await CheckAsync(cannot, free.Handle, free.File);

        status.Should().Be(HttpStatusCode.OK, text);
        Rows(imports.GetProperty("willImport")).Keys.Should().Contain(files, "a store that can import is planned as imported");
        Rows(imports.GetProperty("willSkip")).Keys.Should().NotContain(files);
        Rows(skips.GetProperty("willImport")).Keys.Should().NotContain(files, "a store that cannot import is planned as skipped");
        skips.GetProperty("willSkip").EnumerateArray().Single(e => e.GetProperty("source").GetString() == files)
            .GetProperty("reason").GetString().Should().Be(barakoCMS.Features.Tenants.TenantDocuments.CoreTenantImportPolicies.FilesCannotImport);

        // What the start builds, with each host's own answer, is what each check answered.
        foreach (var (host, routed) in new[] { (Host, imports), (noImport, skips) })
        {
            var canImport = host.Services.GetRequiredService<TenantImportFileHost>().CanImport(free.Handle);
            var planned = await TenantImportPlans.PlanAsync(
                path, free.Handle, TenantImportHandleState.Free, TenantExportOptions.From(host.Services.GetRequiredService<IConfiguration>()),
                host.Services.GetRequiredService<TenantDocumentWalker>(), Ct, importFiles: canImport);
            JsonNode.DeepEquals(JsonSerializer.SerializeToNode(planned.Plan, new JsonSerializerOptions(JsonSerializerDefaults.Web)), JsonNode.Parse(routed.GetRawText()))
                .Should().BeTrue($"the check and the start plan the files the same way (store can import: {canImport})");
        }
    }

    /// <summary>A file store that erases and reports it cannot import.</summary>
    private sealed class StoreThatCannotImport : barakoCMS.Core.Interfaces.IFileStore
    {
        public bool CanEraseAll => true;

        public Task<barakoCMS.Core.Interfaces.StoredFileInfo?> FindPublicAsync(Guid id, CancellationToken cancellationToken = default) =>
            Task.FromResult<barakoCMS.Core.Interfaces.StoredFileInfo?>(null);

        public Task<Stream?> OpenPublicAsync(Guid id, CancellationToken cancellationToken = default) => Task.FromResult<Stream?>(null);

        public Task<barakoCMS.Core.Interfaces.FileEraseResult> EraseAllAsync(int batchSize, IReadOnlyCollection<Guid> skip, CancellationToken cancellationToken = default) =>
            Task.FromResult(new barakoCMS.Core.Interfaces.FileEraseResult(0, []));
    }

    [Fact]
    public async Task A_plan_of_a_file_that_is_no_archive_is_refused_and_carries_no_manifest_hash()
    {
        var file = $"junk-{Guid.NewGuid():N}.zip";
        var path = Path.Combine(ImportDir, file);
        await File.WriteAllBytesAsync(path, "this is not a zip"u8.ToArray(), Ct);

        var planned = await TenantImportPlans.PlanAsync(
            path, NewHandle(), TenantImportHandleState.Free, TenantExportOptions.From(Config), Host.Services.GetRequiredService<TenantDocumentWalker>(), Ct);

        planned.Plan.Refusals.Should().Equal(TenantImportArchive.NotAZip);
        planned.Accepted.Should().BeFalse();
        planned.ManifestSha256.Should().BeNull();
    }

    [Fact]
    public async Task A_check_writes_nothing()
    {
        var t = await TemplateAsync();
        var free = Variant(t);
        var walker = Host.Services.GetRequiredService<TenantDocumentWalker>();
        var hash = Convert.ToHexStringLower(SHA256.HashData(await File.ReadAllBytesAsync(Path.Combine(ImportDir, free.File), Ct)));

        var before = await CountsAsync(walker, t.Handle);
        var plan = await PlanAsync(t.Handle, free.File);
        var after = await CountsAsync(walker, t.Handle);

        plan.GetProperty("willImport").GetArrayLength().Should().BeGreaterThan(0);
        before.Walker.Should().NotBeEmpty();
        after.Walker.Should().Equal(before.Walker);
        var auditTable = Store.Options.AllKnownDocumentTypes().Single(m => m.DocumentType == typeof(AuditEvent)).TableName.QualifiedName;
        before.Tables.Keys.Should().Contain(auditTable);
        // Other classes in the database make tables of their own while this runs, so only a table that was there before is compared.
        // Retention services prune shared tables (revoked tokens) at any time, so a table that shrank says nothing about the check.
        var changed = after.Tables.Where(a => before.Tables.TryGetValue(a.Key, out var was) && a.Value > was)
            .ToDictionary(a => a.Key, a => a.Value - before.Tables[a.Key]);
        changed.Should().ContainSingle().Which.Should().Be(new KeyValuePair<string, long>(auditTable, 1));
        Convert.ToHexStringLower(SHA256.HashData(await File.ReadAllBytesAsync(Path.Combine(ImportDir, free.File), Ct))).Should().Be(hash);
    }

    private async Task<(List<string> Walker, Dictionary<string, long> Tables)> CountsAsync(TenantDocumentWalker walker, string handle)
    {
        var counts = await walker.CountAsync(handle, Ct);
        var tables = new Dictionary<string, long>();
        await using var connection = new Npgsql.NpgsqlConnection(_fixture.ConnectionString);
        await connection.OpenAsync(Ct);
        var schema = Store.Options.DatabaseSchemaName;
        var names = new List<string>();
        await using (var list = new Npgsql.NpgsqlCommand("select table_name from information_schema.tables where table_schema = @s and table_name like 'mt\\_doc\\_%'", connection))
        {
            list.Parameters.AddWithValue("s", schema);
            await using var reader = await list.ExecuteReaderAsync(Ct);
            while (await reader.ReadAsync(Ct))
            {
                names.Add(reader.GetString(0));
            }
        }

        foreach (var name in names)
        {
            await using var count = new Npgsql.NpgsqlCommand($"select count(*) from {schema}.{name}", connection);
            tables[$"{schema}.{name}"] = (long)(await count.ExecuteScalarAsync(Ct))!;
        }

        return ([.. counts.Counts.Select(c => $"{c.Name}={c.Rows}")], tables);
    }

    [Theory]
    [InlineData("Free", true)]
    [InlineData("Erased", true)]
    [InlineData("BeingErased", false)]
    [InlineData("Taken", false)]
    public async Task The_handle_state_is_free_erased_being_erased_or_taken(string state, bool canImport)
    {
        var t = await TemplateAsync();
        var handle = NewHandle();
        _rows.Add(handle);
        await using (var write = Store.LightweightSession())
        {
            Tenant? row = state switch
            {
                "Erased" => new Tenant { Id = Guid.NewGuid(), Slug = handle, Name = "gone", Status = TenantStatus.Erased, Erasure = new TenantErasure { CompletedAt = DateTime.UtcNow } },
                "BeingErased" => new Tenant { Id = Guid.NewGuid(), Slug = handle, Name = "going", Status = TenantStatus.Suspended, Erasure = new TenantErasure() },
                "Taken" => new Tenant { Id = Guid.NewGuid(), Slug = handle, Name = "here", Status = TenantStatus.Active },
                _ => null,
            };
            if (row is not null)
            {
                write.Store(row);
                await write.SaveChangesAsync(Ct);
            }
        }

        var archive = Variant(t, handle);
        var plan = await PlanAsync(handle, archive.File);

        Refusals(plan).Should().BeEmpty();
        plan.GetProperty("handle").GetProperty("state").GetString().Should().Be(state);
        plan.GetProperty("canImport").GetBoolean().Should().Be(canImport);
    }

    [Fact]
    public async Task An_archive_of_another_handle_is_refused_in_the_plan()
    {
        var t = await TemplateAsync();
        var route = NewHandle();
        var other = Variant(t, manifest: m =>
        {
            var elsewhere = NewHandle();
            m["tenant"]!["handle"] = elsewhere;
            m["tenant"]!["partitionId"] = elsewhere;
        });
        var plan = await PlanAsync(route, other.File);

        plan.GetProperty("handle").GetProperty("matchesPath").GetBoolean().Should().BeFalse();
        plan.GetProperty("canImport").GetBoolean().Should().BeFalse();
        Refusals(plan).Should().ContainSingle().Which.Should().Be(TenantImportSentences.OtherHandle);

        var partition = Variant(t, manifest: m => m["tenant"]!["partitionId"] = "someone-else");
        var wrongPartition = await PlanAsync(partition.Handle, partition.File);
        Refusals(wrongPartition).Should().ContainSingle().Which.Should().Be(TenantImportSentences.PartitionMismatch);
        wrongPartition.GetProperty("canImport").GetBoolean().Should().BeFalse();

        var invalid = Variant(t, manifest: m => m["tenant"]!["handle"] = "Not A Handle");
        Refusals(await PlanAsync(invalid.Handle, invalid.File)).Should().Contain(TenantImportSentences.NoHandle);
    }

    [Fact]
    public async Task A_newer_format_version_a_newer_core_version_and_another_major_are_refused()
    {
        var t = await TemplateAsync();
        var parts = HostMajorMinor().Split('.').Select(int.Parse).ToArray();

        var format = Variant(t, manifest: m => m["formatVersion"] = 2);
        var newerFormat = await PlanAsync(format.Handle, format.File);
        Refusals(newerFormat).Should().ContainSingle().Which.Should().Be(TenantImportSentences.FormatNewer);
        newerFormat.GetProperty("canImport").GetBoolean().Should().BeFalse();

        var core = Variant(t, manifest: m => m["coreVersion"] = $"{parts[0]}.{parts[1] + 1}.0");
        var newerCore = await PlanAsync(core.Handle, core.File);
        Refusals(newerCore).Should().ContainSingle().Which.Should().Be(TenantImportSentences.CoreNewer);
        newerCore.GetProperty("canImport").GetBoolean().Should().BeFalse();

        var major = Variant(t, manifest: m => m["coreVersion"] = $"{parts[0] + 1}.0.0");
        var otherMajor = await PlanAsync(major.Handle, major.File);
        Refusals(otherMajor).Should().ContainSingle().Which.Should().Be(TenantImportSentences.OtherMajor);
    }

    [Fact]
    public async Task An_older_minor_of_the_same_major_is_accepted()
    {
        var t = await TemplateAsync();
        var parts = HostMajorMinor().Split('.').Select(int.Parse).ToArray();
        if (parts[1] == 0)
        {
            Assert.Skip("This host is at minor 0, so no older minor of its major exists. An older major is refused instead.");
        }

        var older = Variant(t, manifest: m => m["coreVersion"] = $"{parts[0]}.{parts[1] - 1}.7-preview");

        var plan = await PlanAsync(older.Handle, older.File);

        Refusals(plan).Should().BeEmpty();
        plan.GetProperty("canImport").GetBoolean().Should().BeTrue();
        plan.GetProperty("archiveCoreVersion").GetString().Should().EndWith(".7-preview");
    }

    // ---------------------------------------------------------------- the file

    [Fact]
    public async Task A_zip_that_is_not_an_export_a_truncated_zip_and_a_zip_with_no_manifest_are_refused_with_a_fixed_sentence()
    {
        var t = await TemplateAsync();
        var handle = NewHandle();
        File.WriteAllText(Path.Combine(ImportDir, "text.zip"), "this is not a zip file at all");
        var bytes = await File.ReadAllBytesAsync(t.Path, Ct);
        File.WriteAllBytes(Path.Combine(ImportDir, "cut.zip"), bytes[..(bytes.Length / 2)]);
        File.WriteAllBytes(Path.Combine(ImportDir, "empty.zip"), []);
        WriteZip(Path.Combine(ImportDir, "nomanifest.zip"), [("members.ndjson", Encoding.UTF8.GetBytes("{}"))]);
        WriteZip(Path.Combine(ImportDir, "other.zip"), [("manifest.json", Encoding.UTF8.GetBytes("""{"format":"something.else"}"""))]);
        WriteZip(Path.Combine(ImportDir, "badjson.zip"), [("manifest.json", Encoding.UTF8.GetBytes("{ not json"))]);
        WriteZip(Path.Combine(ImportDir, "deep.zip"), [("manifest.json", Encoding.UTF8.GetBytes(new string('[', 40) + new string(']', 40)))]);
        var client = await PlatformAsync();

        var cases = new (string File, string Expected)[]
        {
            ("text.zip", TenantImportArchive.NotAZip),
            ("cut.zip", TenantImportArchive.NotAZip),
            ("empty.zip", TenantImportArchive.NotAZip),
            ("nomanifest.zip", TenantImportArchive.NoManifest),
            ("badjson.zip", TenantImportArchive.ManifestNotJson),
            ("deep.zip", TenantImportArchive.ManifestNotJson),
        };
        foreach (var (file, expected) in cases)
        {
            var (status, body, text) = await CheckAsync(client, handle, file);
            status.Should().Be(HttpStatusCode.OK, file);
            Refusals(body).Should().ContainSingle().Which.Should().Be(expected, file);
            body.GetProperty("canImport").GetBoolean().Should().BeFalse();
            text.Should().NotContain(ImportDir).And.NotContain("Exception", "the answer never holds an exception message or a path");
        }

        var (_, other, _) = await CheckAsync(client, handle, "other.zip");
        Refusals(other).Should().Contain(TenantImportSentences.NotAnExport).And.Contain(TenantImportSentences.Malformed);
        Refusals(other).Should().OnlyContain(r => FixedSentences.Contains(r));
    }

    [Theory]
    [InlineData("../x", null)]
    [InlineData("/etc/passwd", null)]
    [InlineData("a\\b", null)]
    [InlineData("C:x", null)]
    [InlineData("files/a\u0001b", null)]
    [InlineData("data/Foo/part-0001.ndjson.exe", null)]
    [InlineData("files/..", null)]
    [InlineData("files/.", null)]
    [InlineData("data/../part-0001.ndjson", null)]
    [InlineData("data/./part-0001.ndjson", null)]
    [InlineData("files/dup", "files/dup")]
    [InlineData("files/Same", "files/same")]
    public async Task A_hostile_entry_name_is_refused_before_any_entry_is_read(string first, string? second)
    {
        var name = Path.Combine(ImportDir, $"hostile-{Guid.NewGuid():N}.zip");
        var entries = new List<(string, byte[])>
        {
            // Neither is valid JSON, so a read of either would show: the manifest as its own sentence, the part by throwing.
            ("manifest.json", Encoding.UTF8.GetBytes("{ not json")),
            ("data/barakoCMS.Models.Content/part-0001.ndjson", Encoding.UTF8.GetBytes("{ not json")),
            (first, [1, 2, 3]),
        };
        if (second is not null)
        {
            entries.Add((second, [4]));
        }

        WriteZip(name, entries);

        var plan = await PlanAsync(NewHandle(), Path.GetFileName(name));

        var expected = second is null ? TenantImportArchive.BadName : TenantImportArchive.DuplicateName;
        Refusals(plan).Should().ContainSingle().Which.Should().Be(expected);
        plan.GetProperty("canImport").GetBoolean().Should().BeFalse();
    }

    [Fact]
    public async Task A_hostile_entry_name_of_201_characters_is_refused()
    {
        var name = Path.Combine(ImportDir, $"long-{Guid.NewGuid():N}.zip");
        WriteZip(name, [("manifest.json", Encoding.UTF8.GetBytes("{ not json")), ("files/" + new string('a', 195), [1])]);

        var plan = await PlanAsync(NewHandle(), Path.GetFileName(name));

        Refusals(plan).Should().ContainSingle().Which.Should().Be(TenantImportArchive.BadName);
    }

    [Fact]
    public async Task A_zip_whose_directory_differs_from_the_manifest_is_refused()
    {
        var t = await TemplateAsync();
        var partName = ReadZip(t.Path).Select(e => e.Name).First(n => n.StartsWith($"data/{TenantExportPaths.SourceFolder(typeof(Content).FullName!)}/"));

        async Task<List<string>> RefusalsOfAsync((string Handle, string File) variant)
        {
            var plan = await PlanAsync(variant.Handle, variant.File);
            plan.GetProperty("canImport").GetBoolean().Should().BeFalse();
            return Refusals(plan);
        }

        (await RefusalsOfAsync(Make(t, entries: e => e.Add(("files/extra-entry", [1, 2]))))).Should().ContainSingle().Which.Should().Be(TenantImportSentences.ExtraInZip);
        (await RefusalsOfAsync(Make(t, entries: e => e.RemoveAll(x => x.Name == partName)))).Should().Contain(TenantImportSentences.MissingFromZip);
        (await RefusalsOfAsync(Make(t, entries: e =>
        {
            var at = e.FindIndex(x => x.Name == partName);
            e[at] = (partName, [.. e[at].Data, 32]);
        }))).Should().Contain(TenantImportSentences.SizeDiffers);
        (await RefusalsOfAsync(Make(t, manifest: m => SourceOf(m, typeof(Content).FullName!)["parts"]![0]!["path"] = "data/Other.Folder/part-0001.ndjson")))
            .Should().Contain(TenantImportSentences.BadPart);
        (await RefusalsOfAsync(Make(t, manifest: m => SourceOf(m, typeof(Content).FullName!)["rows"] = 999)))
            .Should().Contain(TenantImportSentences.RowsDiffer);
        (await RefusalsOfAsync(Make(t, manifest: m => m["entries"]!.AsArray().Add(JsonNode.Parse("""{"path":"../up","bytes":1,"sha256":"x"}"""))))).Should().Contain(TenantImportSentences.BadEntryRecord);
    }

    private (string Handle, string File) Make(Template t, Action<JsonObject>? manifest = null, Action<List<(string Name, byte[] Data)>>? entries = null)
        => Variant(t, null, manifest, entries);

    [Fact]
    public async Task An_entry_count_over_the_cap_is_refused_before_the_directory_is_loaded()
    {
        // A ZIP64 end of central directory record that states two million entries, with no directory behind it.
        using var memory = new MemoryStream();
        using (var w = new BinaryWriter(memory, Encoding.UTF8, leaveOpen: true))
        {
            w.Write(0x06064b50u);
            w.Write(44UL);
            w.Write((ushort)45);
            w.Write((ushort)45);
            w.Write(0u);
            w.Write(0u);
            w.Write(2_000_000UL);
            w.Write(2_000_000UL);
            w.Write(0UL);
            w.Write(0UL);
            w.Write(0x07064b50u);
            w.Write(0u);
            w.Write(0UL);
            w.Write(1u);
            w.Write(0x06054b50u);
            w.Write((ushort)0);
            w.Write((ushort)0);
            w.Write(ushort.MaxValue);
            w.Write(ushort.MaxValue);
            w.Write(uint.MaxValue);
            w.Write(uint.MaxValue);
            w.Write((ushort)0);
        }

        var file = $"crafted-{Guid.NewGuid():N}.zip";
        await File.WriteAllBytesAsync(Path.Combine(ImportDir, file), memory.ToArray(), Ct);
        var handle = NewHandle();
        await PlanAsync(handle, file);

        var watch = Stopwatch.StartNew();
        var plan = await PlanAsync(handle, file);
        watch.Stop();
        Refusals(plan).Should().ContainSingle().Which.Should().Be(TenantImportArchive.TooManyEntries);
        watch.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(1));

        // The read itself, on this thread, so its allocations are the ones counted.
        await using var stream = new FileStream(Path.Combine(ImportDir, file), FileMode.Open, FileAccess.Read, FileShare.Read);
        var allocated = GC.GetAllocatedBytesForCurrentThread();
        var read = TenantImportArchive.Read(stream, 50 * 1024 * 1024, Ct);
        allocated = GC.GetAllocatedBytesForCurrentThread() - allocated;
        read.Refusals.Should().ContainSingle().Which.Should().Be(TenantImportArchive.TooManyEntries);
        allocated.Should().BeLessThan(50L * 1024 * 1024);
    }

    /// <summary>A memory stream that counts seeks and runs a hook after each read.</summary>
    private sealed class WatchedStream(byte[] bytes, Action<MemoryStream>? afterRead = null) : MemoryStream(bytes)
    {
        public int Seeks { get; private set; }

        public override long Seek(long offset, SeekOrigin origin)
        {
            Seeks++;
            return base.Seek(offset, origin);
        }

        public override int Read(Span<byte> buffer)
        {
            var read = base.Read(buffer);
            afterRead?.Invoke(this);
            return read;
        }
    }

    [Fact]
    public void A_cancelled_token_stops_the_directory_walk_before_the_last_header()
    {
        const int headers = 20_000;
        using var stream = new WatchedStream(RawZip(headers));
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();

        var act = () => TenantImportArchive.Read(stream, 50 * 1024 * 1024, cancelled.Token);

        act.Should().Throw<OperationCanceledException>();
        stream.Seeks.Should().BeGreaterThan(0).And.BeLessThan(headers / 2, "the walk looks at the token every few thousand headers");
    }

    [Fact]
    public void A_token_cancelled_after_the_directory_walk_stops_the_name_loop()
    {
        const int entries = 10_000;
        using var built = new MemoryStream();
        using (var zip = new ZipArchive(built, ZipArchiveMode.Create, leaveOpen: true))
        {
            for (var i = 0; i < entries; i++)
            {
                zip.CreateEntry($"files/{i:D5}");
            }
        }

        var bytes = built.ToArray();
        using var cancel = new CancellationTokenSource();

        // The walk makes one read per header. The first read after it that ends at the end of the file is ZipArchive
        // reading its own end record, so only the name loop is left to look at the token.
        var reads = 0;
        using var stream = new WatchedStream(bytes, s =>
        {
            if (++reads > 1_000 && s.Position == s.Length)
            {
                cancel.Cancel();
            }
        });

        var act = () => TenantImportArchive.Read(stream, 50 * 1024 * 1024, cancel.Token);

        act.Should().Throw<OperationCanceledException>();
    }

    [Fact]
    public async Task An_archive_the_export_writes_with_65536_entries_has_ZIP64_end_records_the_check_accepts()
    {
        // ZipArchive in Create mode over a FileStream, as TenantExportArchive writes, adds a ZIP64 record from 65,535 entries.
        var file = $"zip64-{Guid.NewGuid():N}.zip";
        await using (var stream = new FileStream(Path.Combine(ImportDir, file), FileMode.CreateNew, FileAccess.Write, FileShare.None))
        using (var zip = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: false))
        {
            for (var i = 0; i < 65_536; i++)
            {
                zip.CreateEntry($"files/{i:D5}");
            }
        }

        var written = await File.ReadAllBytesAsync(Path.Combine(ImportDir, file), Ct);
        var locator = new byte[] { 0x50, 0x4B, 0x06, 0x07 };
        ((ReadOnlySpan<byte>)written.AsSpan(written.Length - 60)).IndexOf((ReadOnlySpan<byte>)locator).Should().BeGreaterThanOrEqualTo(0, "this .NET writes a ZIP64 locator from 65,535 entries");

        var plan = await PlanAsync(NewHandle(), file);

        var refusals = Refusals(plan);
        refusals.Should().NotBeEmpty("an archive with no manifest is refused, for that reason");
        refusals.Should().Contain(TenantImportArchive.NoManifest);
        refusals.Should().NotContain(new[]
        {
            TenantImportArchive.NotAZip, TenantImportArchive.Unreadable, TenantImportArchive.AmbiguousEnd,
            TenantImportArchive.DirectoryMismatch, TenantImportArchive.TooManyEntries, TenantImportArchive.DirectoryTooLarge,
        });
    }

    [Fact]
    public async Task An_entry_count_the_end_record_understates_is_refused_before_the_directory_is_loaded()
    {
        // Two hundred thousand real central directory headers and an end record that says there are sixty thousand.
        const int real = 200_000;
        const int declared = 60_000;
        var name = Encoding.ASCII.GetBytes("files/x");
        using var memory = new MemoryStream();
        using (var w = new BinaryWriter(memory, Encoding.UTF8, leaveOpen: true))
        {
            for (var i = 0; i < real; i++)
            {
                w.Write(0x02014b50u);
                w.Write(new byte[24]);
                w.Write((ushort)name.Length);
                w.Write(new byte[16]);
                w.Write(name);
            }

            w.Write(0x06054b50u);
            w.Write((ushort)0);
            w.Write((ushort)0);
            w.Write((ushort)declared);
            w.Write((ushort)declared);
            w.Write((uint)(real * (46 + name.Length)));
            w.Write(0u);
            w.Write((ushort)0);
        }

        var file = $"understated-{Guid.NewGuid():N}.zip";
        await File.WriteAllBytesAsync(Path.Combine(ImportDir, file), memory.ToArray(), Ct);
        var handle = NewHandle();
        await PlanAsync(handle, file);

        var watch = Stopwatch.StartNew();
        var plan = await PlanAsync(handle, file);
        watch.Stop();
        Refusals(plan).Should().ContainSingle().Which.Should().Be(TenantImportArchive.DirectoryMismatch);
        watch.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(1));

        await using var stream = new FileStream(Path.Combine(ImportDir, file), FileMode.Open, FileAccess.Read, FileShare.Read);
        var allocated = GC.GetAllocatedBytesForCurrentThread();
        var read = TenantImportArchive.Read(stream, 50 * 1024 * 1024, Ct);
        allocated = GC.GetAllocatedBytesForCurrentThread() - allocated;
        read.Refusals.Should().ContainSingle().Which.Should().Be(TenantImportArchive.DirectoryMismatch);
        allocated.Should().BeLessThan(50L * 1024 * 1024);
    }

    [Fact]
    public async Task A_directory_size_over_the_bound_is_refused_before_the_directory_is_loaded()
    {
        using var memory = new MemoryStream();
        using (var w = new BinaryWriter(memory, Encoding.UTF8, leaveOpen: true))
        {
            w.Write(0x06054b50u);
            w.Write((ushort)0);
            w.Write((ushort)0);
            w.Write((ushort)1);
            w.Write((ushort)1);
            w.Write(4_000_000_000u);
            w.Write(0u);
            w.Write((ushort)0);
        }

        var file = $"bigdirectory-{Guid.NewGuid():N}.zip";
        await File.WriteAllBytesAsync(Path.Combine(ImportDir, file), memory.ToArray(), Ct);

        var plan = await PlanAsync(NewHandle(), file);

        Refusals(plan).Should().ContainSingle().Which.Should().Be(TenantImportArchive.DirectoryTooLarge);
    }

    /// <summary>A zip made of central directory headers and the records after them, with every field of the end record overridable.</summary>
    private static byte[] RawZip(
        int headers, ushort disk = 0, ushort? onDisk = null, ushort? total = null, uint? size = null, bool zip64 = false,
        bool markers = false, ulong? zip64Size = null)
    {
        var name = Encoding.ASCII.GetBytes("files/x");
        var directory = (uint)(headers * (46 + name.Length));
        using var memory = new MemoryStream();
        using var w = new BinaryWriter(memory, Encoding.UTF8, leaveOpen: true);
        for (var i = 0; i < headers; i++)
        {
            w.Write(0x02014b50u);
            w.Write(new byte[24]);
            w.Write((ushort)name.Length);
            w.Write(new byte[16]);
            w.Write(name);
        }

        if (zip64)
        {
            w.Write(0x06064b50u);
            w.Write(44UL);
            w.Write((ushort)45);
            w.Write((ushort)45);
            w.Write(0u);
            w.Write(0u);
            w.Write((ulong)headers);
            w.Write((ulong)headers);
            w.Write(zip64Size ?? directory);
            w.Write(0UL);
            w.Write(0x07064b50u);
            w.Write(0u);
            w.Write((ulong)directory);
            w.Write(1u);
        }

        w.Write(0x06054b50u);
        w.Write(disk);
        w.Write(disk);
        w.Write(onDisk ?? (markers ? ushort.MaxValue : (ushort)headers));
        w.Write(total ?? (markers ? ushort.MaxValue : (ushort)headers));
        w.Write(size ?? (markers ? uint.MaxValue : directory));
        w.Write(markers ? uint.MaxValue : 0u);
        w.Write((ushort)0);
        w.Flush();
        return memory.ToArray();
    }

    private async Task<List<string>> RefusalsOfRawAsync(byte[] bytes)
    {
        var file = $"raw-{Guid.NewGuid():N}.zip";
        await File.WriteAllBytesAsync(Path.Combine(ImportDir, file), bytes, Ct);
        var plan = await PlanAsync(NewHandle(), file);
        plan.GetProperty("canImport").GetBoolean().Should().BeFalse();
        return Refusals(plan);
    }

    [Fact]
    public async Task A_directory_that_does_not_end_at_the_end_record_is_refused_even_when_its_size_and_count_are_both_understated()
    {
        // Two hundred real headers, an end record that says three of them, and the end record after all two hundred.
        var bytes = RawZip(200, onDisk: 3, total: 3, size: 3 * 53);

        (await RefusalsOfRawAsync(bytes)).Should().ContainSingle().Which.Should().Be(TenantImportArchive.DirectoryMismatch);
    }

    [Fact]
    public async Task An_end_record_with_a_disk_number_or_entries_missing_from_its_disk_is_refused()
    {
        (await RefusalsOfRawAsync(RawZip(3, disk: 1))).Should().ContainSingle().Which.Should().Be(TenantImportArchive.AmbiguousEnd);
        (await RefusalsOfRawAsync(RawZip(3, onDisk: 2))).Should().ContainSingle().Which.Should().Be(TenantImportArchive.AmbiguousEnd);
    }

    [Fact]
    public async Task An_end_record_with_a_ZIP64_locator_it_does_not_use_is_refused()
    {
        (await RefusalsOfRawAsync(RawZip(3, zip64: true))).Should().ContainSingle().Which.Should().Be(TenantImportArchive.AmbiguousEnd);
    }

    [Fact]
    public async Task An_end_record_that_disagrees_with_its_ZIP64_record_is_refused()
    {
        // The count and the offset are markers, the size is stated twice and differs.
        var bytes = RawZip(3, size: 3 * 53, zip64: true, markers: true, zip64Size: 3 * 53 + 1);

        (await RefusalsOfRawAsync(bytes)).Should().ContainSingle().Which.Should().Be(TenantImportArchive.AmbiguousEnd);
    }

    [Fact]
    public async Task An_end_record_that_agrees_with_its_ZIP64_record_is_read_on_to_the_manifest()
    {
        var bytes = RawZip(3, zip64: true, markers: true);

        (await RefusalsOfRawAsync(bytes)).Should().NotContain(TenantImportArchive.AmbiguousEnd).And.NotContain(TenantImportArchive.DirectoryMismatch);
    }

    private void RewriteManifestBytes(string file, Func<string, string> edit)
    {
        var path = Path.Combine(ImportDir, file);
        var entries = ReadZip(path);
        var at = entries.FindIndex(e => e.Name == "manifest.json");
        // Latin1 maps every byte to one character, so the edit can put any byte into the text.
        entries[at] = ("manifest.json", Encoding.Latin1.GetBytes(edit(Encoding.Latin1.GetString(entries[at].Data))));
        WriteZip(path, entries);
    }

    [Theory]
    [InlineData("\u00FF")]
    [InlineData("\u00C0\u0080")]
    [InlineData("\u00E2\u0082")]
    [InlineData("\\ud800")]
    [InlineData("\\udc00")]
    public async Task A_manifest_text_that_is_not_valid_UTF_8_or_holds_a_lone_surrogate_is_refused_with_a_plan(string bad)
    {
        var t = await TemplateAsync();
        var crafted = Variant(t, manifest: m => m["tenant"]!["name"] = "NAMEMARK");
        RewriteManifestBytes(crafted.File, text => text.Replace("NAMEMARK", $"a{bad}b"));

        var (status, plan, text) = await CheckAsync(await PlatformAsync(), crafted.Handle, crafted.File);

        status.Should().Be(HttpStatusCode.OK, text);
        Refusals(plan).Should().Contain(TenantImportSentences.Malformed);
        plan.GetProperty("canImport").GetBoolean().Should().BeFalse();
        (await AuditRowsAsync(crafted.Handle)).Should().ContainSingle("a crafted file is audited like any other check");
    }

    [Fact]
    public async Task Row_counts_that_would_overflow_a_sum_are_refused_and_never_a_500()
    {
        var t = await TemplateAsync();
        var crafted = Variant(t, manifest: m =>
        {
            foreach (var n in new[] { "One", "Two" })
            {
                m["notExported"]!.AsArray().Add(JsonNode.Parse($$"""{"source":"Some.{{n}}","rows":9223372036854775807,"reason":"r"}"""));
            }
        });

        var (status, plan, text) = await CheckAsync(await PlatformAsync(), crafted.Handle, crafted.File);

        status.Should().Be(HttpStatusCode.OK, text);
        Refusals(plan).Should().Contain(TenantImportSentences.RowsTooLarge);
        plan.GetProperty("canImport").GetBoolean().Should().BeFalse();
        Rows(plan.GetProperty("willSkip")).Where(s => s.Key.StartsWith("Some.")).Should().HaveCount(2)
            .And.OnlyContain(s => s.Value == 1_000_000_000_000);
        (await AuditRowsAsync(crafted.Handle)).Should().ContainSingle();
    }

    [Fact]
    public async Task An_entry_record_with_a_dot_segment_is_refused()
    {
        var t = await TemplateAsync();
        var crafted = Variant(t, manifest: m => m["entries"]!.AsArray().Add(
            JsonNode.Parse($$"""{"path":"files/..","bytes":1,"sha256":"{{new string('a', 64)}}"}""")));

        Refusals(await PlanAsync(crafted.Handle, crafted.File)).Should().Contain(TenantImportSentences.BadEntryRecord);
    }

    [Fact]
    public async Task A_named_pipe_in_the_folder_is_answered_and_never_waited_on()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "mkfifo is a Unix tool");
        var path = Path.Combine(ImportDir, "pipe.zip");
        var start = new ProcessStartInfo("mkfifo") { UseShellExecute = false };
        start.ArgumentList.Add(path);
        using (var process = Process.Start(start)!)
        {
            await process.WaitForExitAsync(Ct);
            process.ExitCode.Should().Be(0);
        }

        var client = await PlatformAsync();
        var call = client.PostAsJsonAsync(string.Format(Route, NewHandle()), new { file = "pipe.zip" }, Ct);
        try
        {
            // WaitAsync gives up on its own after 10 seconds, whether or not the request ever finishes.
            var response = await call.WaitAsync(TimeSpan.FromSeconds(10), Ct);
            var body = await response.Content.ReadAsStringAsync(Ct);
            response.StatusCode.Should().Be(HttpStatusCode.OK, body);
            body.Should().Contain(TenantImportArchive.NotAZip);
        }
        catch (TimeoutException)
        {
            // Release the reader that is waiting for a writer, so the request ends, then fail.
            await using var writer = new FileStream(path, FileMode.Open, FileAccess.Write, FileShare.ReadWrite);
            Assert.Fail("The route waited on a named pipe for more than 10 seconds.");
        }
    }

    [Theory]
    [InlineData("{0}junk")]
    [InlineData("v{0}.0")]
    [InlineData("{1}.0000009")]
    [InlineData("banana")]
    public async Task A_core_version_that_is_not_major_dot_minor_then_a_separator_or_the_end_is_refused(string pattern)
    {
        var t = await TemplateAsync();
        var parts = HostMajorMinor().Split('.');
        var crafted = Variant(t, manifest: m => m["coreVersion"] = string.Format(pattern, HostMajorMinor(), parts[0]));

        var plan = await PlanAsync(crafted.Handle, crafted.File);

        Refusals(plan).Should().ContainSingle().Which.Should().Be(TenantImportSentences.VersionUnreadable);
        plan.GetProperty("canImport").GetBoolean().Should().BeFalse();
    }

    [Fact]
    public async Task A_core_version_of_an_older_major_is_refused()
    {
        var t = await TemplateAsync();
        var major = int.Parse(HostMajorMinor().Split('.')[0]);
        var crafted = Variant(t, manifest: m => m["coreVersion"] = $"{major - 1}.0.0");

        Refusals(await PlanAsync(crafted.Handle, crafted.File)).Should().ContainSingle().Which.Should().Be(TenantImportSentences.OtherMajor);
    }

    [Fact]
    public async Task A_manifest_that_breaks_a_rule_of_its_own_is_refused_with_the_fixed_sentence()
    {
        var t = await TemplateAsync();
        var hex = (char c) => new string(c, 64);
        var content = typeof(Content).FullName!;
        var partPath = $"data/{TenantExportPaths.SourceFolder(content)}/part-0001.ndjson";

        async Task<List<string>> RefusalsOfAsync(Action<JsonObject>? manifest = null, Action<List<(string Name, byte[] Data)>>? entries = null)
        {
            var crafted = Variant(t, manifest: manifest, entries: entries);
            var plan = await PlanAsync(crafted.Handle, crafted.File);
            plan.GetProperty("canImport").GetBoolean().Should().BeFalse();
            return Refusals(plan);
        }

        (await RefusalsOfAsync(m =>
        {
            for (var i = 0; i < 1001; i++)
            {
                m["sources"]!.AsArray().Add(JsonNode.Parse($$"""{"name":"Extra.Source{{i}}","documentType":null,"keyKind":"Conjoined","mode":"Include","rows":0,"parts":[]}"""));
            }
        })).Should().Contain(TenantImportSentences.TooManySources);
        (await RefusalsOfAsync(m => m["sources"]!.AsArray().Add(JsonNode.Parse(SourceOf(m, content).ToJsonString()))))
            .Should().Contain(TenantImportSentences.SourceTwice);
        (await RefusalsOfAsync(m => m["entries"]!.AsArray().Select(e => e!.AsObject()).Single(e => e["path"]!.GetValue<string>() == partPath)["sha256"] = hex('b')))
            .Should().Contain(TenantImportSentences.PartNotListed);
        (await RefusalsOfAsync(
            m => m["entries"]!.AsArray().Add(JsonNode.Parse($$"""{"path":"data/Unnamed.Folder/part-0001.ndjson","bytes":1,"sha256":"{{hex('c')}}"}""")),
            e => e.Add(("data/Unnamed.Folder/part-0001.ndjson", [1])))).Should().Contain(TenantImportSentences.UnnamedEntry);
        (await RefusalsOfAsync(m => m["entries"]!.AsArray().Add(JsonNode.Parse($$"""{"path":"files/neg","bytes":-1,"sha256":"{{hex('d')}}"}"""))))
            .Should().Contain(TenantImportSentences.BadEntryNumbers);
        (await RefusalsOfAsync(m => m["entries"]!.AsArray().Add(JsonNode.Parse($$"""{"path":"files/upper","bytes":1,"sha256":"{{hex('E')}}"}"""))))
            .Should().Contain(TenantImportSentences.BadEntryNumbers);
        (await RefusalsOfAsync(m => m["formatVersion"] = 0)).Should().Contain(TenantImportSentences.FormatInvalid);
        (await RefusalsOfAsync(m => m["formatVersion"] = "one")).Should().Contain(TenantImportSentences.Malformed);
    }

    [Fact]
    public async Task Declared_sizes_over_the_cap_and_a_manifest_over_the_part_size_are_refused()
    {
        var t = await TemplateAsync();
        var free = Variant(t);

        Config["Tenants:Export:MaxBytes"] = "10";
        try
        {
            var plan = await PlanAsync(free.Handle, free.File);
            Refusals(plan).Should().ContainSingle().Which.Should().Be(TenantImportSentences.OverCap);
            plan.GetProperty("canImport").GetBoolean().Should().BeFalse();
        }
        finally
        {
            Config["Tenants:Export:MaxBytes"] = null;
        }

        Config["Tenants:Export:PartMaxBytes"] = "50";
        try
        {
            var plan = await PlanAsync(free.Handle, free.File);
            Refusals(plan).Should().ContainSingle().Which.Should().Be(TenantImportArchive.ManifestTooLarge);
        }
        finally
        {
            Config["Tenants:Export:PartMaxBytes"] = null;
        }

        Refusals(await PlanAsync(free.Handle, free.File)).Should().BeEmpty("the limits are read on every call");
    }

    [Fact]
    public async Task A_source_this_host_does_not_map_is_refused_and_named_from_the_inventory()
    {
        var t = await TemplateAsync();
        var unmapped = Variant(t, manifest: m => m["sources"]!.AsArray().Add(JsonNode.Parse(
            """{"name":"Some.Other.Module.Thing","documentType":"System.IO.File","keyKind":"Conjoined","mode":"Include","rows":0,"parts":[]}""")));
        var plan = await PlanAsync(unmapped.Handle, unmapped.File);

        Refusals(plan).Should().ContainSingle().Which.Should().Be(TenantImportSentences.UnknownSource);
        plan.GetProperty("unknownSources").EnumerateArray().Select(e => e.GetString()).Should().Equal("Some.Other.Module.Thing");
        plan.GetProperty("canImport").GetBoolean().Should().BeFalse();

        // A name this host maps, with a type name that is not the one it maps, is a source it does not know.
        var retyped = Variant(t, manifest: m => SourceOf(m, typeof(Content).FullName!)["documentType"] = "Evil.Type");
        var other = await PlanAsync(retyped.Handle, retyped.File);
        other.GetProperty("unknownSources").GetArrayLength().Should().Be(1);
        Refusals(other).Should().Contain(TenantImportSentences.UnknownSource);
    }

    [Fact]
    public async Task A_source_the_file_marks_projected_that_this_host_stores_is_refused()
    {
        var t = await TemplateAsync();
        var projected = Variant(t, manifest: m => SourceOf(m, typeof(Content).FullName!)["mode"] = "IncludeProjected");
        var plan = await PlanAsync(projected.Handle, projected.File);

        Refusals(plan).Should().ContainSingle().Which.Should().Be($"{TenantImportSentences.ModeDiffers} {typeof(Content).FullName}.");
        plan.GetProperty("canImport").GetBoolean().Should().BeFalse();
        plan.GetProperty("willImport").EnumerateArray().Should().NotBeEmpty();
        plan.GetProperty("willImport").EnumerateArray().Should().NotContain(s => s.GetProperty("source").GetString() == typeof(Content).FullName);

        // The reverse: this host projects the members, so a file that says they are stored is refused, though the members are skipped either way.
        var stored = Variant(t, manifest: m => SourceOf(m, typeof(Membership).FullName!)["mode"] = "Include");
        var members = await PlanAsync(stored.Handle, stored.File);
        Refusals(members).Should().ContainSingle().Which.Should().Be($"{TenantImportSentences.ModeDiffers} {typeof(Membership).FullName}.");
        members.GetProperty("canImport").GetBoolean().Should().BeFalse();
        members.GetProperty("members").GetProperty("rows").GetInt64().Should().BeGreaterThan(0);
    }

    [Fact]
    public async Task A_file_name_that_is_not_a_bare_zip_name_is_400_a_missing_file_404_and_a_link_out_of_the_directory_is_refused()
    {
        var t = await TemplateAsync();
        var client = await PlatformAsync();
        foreach (var bad in new[] { "../x.zip", "a/b.zip", "a\\b.zip", "x.txt", "x.zip.exe", "", " .zip", new string('a', 197) + ".zip", ".zip" })
        {
            (await CheckAsync(client, t.Handle, bad)).Status.Should().Be(HttpStatusCode.BadRequest, $"'{bad}' is not a bare .zip name");
        }

        (await CheckAsync(client, t.Handle, "missing.zip")).Status.Should().Be(HttpStatusCode.NotFound);

        var outside = Path.Combine(_root, "outside.zip");
        File.Copy(t.Path, outside);
        File.CreateSymbolicLink(Path.Combine(ImportDir, "link.zip"), outside);
        var (status, _, text) = await CheckAsync(client, t.Handle, "link.zip");
        status.Should().Be(HttpStatusCode.BadRequest);
        text.Should().NotContain(_root);

        (await CheckAsync(client, t.Handle, t.File)).Status.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task With_no_directory_set_the_route_answers_409_not_configured()
    {
        var t = await TemplateAsync();
        var client = await PlatformAsync();
        Config["Tenants:Import:Directory"] = "";
        try
        {
            var (status, _, text) = await CheckAsync(client, t.Handle, t.File);
            status.Should().Be(HttpStatusCode.Conflict);
            text.Should().Contain("not configured");
        }
        finally
        {
            Config["Tenants:Import:Directory"] = ImportDir;
        }

        (await CheckAsync(client, t.Handle, t.File)).Status.Should().Be(HttpStatusCode.OK);
    }

    // ---------------------------------------------------------------- who, replay, audit, logs

    [Fact]
    public async Task Auth_is_401_anonymous_403_for_a_tenant_admin_and_for_a_superadmin_member_of_the_tenant_only_and_200_for_manage_tenants()
    {
        var t = await TemplateAsync();
        var route = string.Format(Route, t.Handle);
        var body = new { file = t.File };

        (await Host.CreateClient().PostAsJsonAsync(route, body, Ct)).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        var admin = Host.CreateClient();
        admin.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", await _fixture.StoredUserTokenAsync("Admin"));
        (await admin.PostAsJsonAsync(route, body, Ct)).StatusCode.Should().Be(HttpStatusCode.Forbidden, "a tenant's own admin does not hold manage_tenants");
        // The member's own tenant is an active one: a suspended tenant is refused by another gate before this route is reached.
        var home = NewHandle();
        _rows.Add(home);
        await using (var write = Store.LightweightSession())
        {
            write.Store(new Tenant { Id = Guid.NewGuid(), Slug = home, Name = "home", Status = TenantStatus.Active });
            await write.SaveChangesAsync(Ct);
        }

        var member = await MemberOnlySuperAdminAsync(home);
        var refused = await member.PostAsJsonAsync(route, body, Ct);
        refused.StatusCode.Should().Be(HttpStatusCode.Forbidden, "a SuperAdmin membership inside a tenant is not a platform role");
        (await refused.Content.ReadAsStringAsync(Ct)).Should().Contain(PlatformScope.DeploymentWideMessage);

        var platform = await PlatformAsync();
        (await platform.PostAsJsonAsync(string.Format(Route, "default"), body, Ct)).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await platform.PostAsJsonAsync(string.Format(Route, "Not_A_Handle"), body, Ct)).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await platform.PostAsJsonAsync(route, body, Ct)).StatusCode.Should().Be(HttpStatusCode.OK);
        (await platform.PostAsJsonAsync(string.Format(Route, NewHandle()), body, Ct)).StatusCode.Should().Be(HttpStatusCode.OK, "the handle does not have to exist");
    }

    [Fact]
    public async Task A_second_check_with_the_same_idempotency_key_reads_the_file_again()
    {
        var t = await TemplateAsync();
        var free = Variant(t);
        var client = await PlatformAsync();
        var key = Guid.NewGuid().ToString("N");

        var first = await CheckAsync(client, free.Handle, free.File, key);
        first.Status.Should().Be(HttpStatusCode.OK);
        first.Body.GetProperty("canImport").GetBoolean().Should().BeTrue();

        // The route keeps no copy of an answer: a retry with a used key is a 409 and never the first plan again.
        File.WriteAllText(Path.Combine(ImportDir, free.File), "now it is something else");
        var second = await CheckAsync(client, free.Handle, free.File, key);
        second.Status.Should().Be(HttpStatusCode.Conflict, "a used key is answered 409 and not with a stored copy of the first plan");
        second.Text.Should().NotContain("canImport");

        // And the file is read as it is now by every call that is allowed to run.
        var fresh = await CheckAsync(client, free.Handle, free.File, Guid.NewGuid().ToString("N"));
        fresh.Status.Should().Be(HttpStatusCode.OK);
        fresh.Body.GetProperty("canImport").GetBoolean().Should().BeFalse();
        Refusals(fresh.Body).Should().ContainSingle().Which.Should().Be(TenantImportArchive.NotAZip);
    }

    [Fact]
    public async Task A_tenant_name_with_control_characters_is_cleaned_in_the_response_and_the_audit_and_no_log_line_holds_it()
    {
        var t = await TemplateAsync();
        var raw = "Acme\u0001Corp\nForged line\u001b[31m";
        var named = Variant(t, manifest: m => m["tenant"]!["name"] = raw);
        var tooLong = Variant(t, manifest: m => m["tenant"]!["name"] = new string('n', 300));
        _logs.Clear();

        var plan = await PlanAsync(named.Handle, named.File);
        var long300 = await PlanAsync(tooLong.Handle, tooLong.File);

        plan.GetProperty("tenant").GetProperty("name").GetString().Should().Be("AcmeCorpForged line[31m");
        long300.GetProperty("tenant").GetProperty("name").GetString()!.Length.Should().Be(200);
        Refusals(plan).Should().BeEmpty();

        var audit = await AuditRowsAsync(named.Handle);
        audit.Should().ContainSingle();
        JsonSerializer.Serialize(audit.Single().Metadata).Should().NotContain("Acme").And.NotContain("Forged");

        _logs.Should().NotBeEmpty("the check logs one line");
        _logs.Should().Contain(l => l.Contains("Tenant import check of") && l.Contains(named.Handle));
        _logs.Should().NotContain(l => l.Contains("Acme") || l.Contains("Forged") || l.Contains('\u0001') || l.Contains('\u001b'));
    }

    [Fact]
    public async Task The_audit_row_holds_the_handle_the_file_name_and_counts_and_nothing_from_inside_the_archive()
    {
        var t = await TemplateAsync();
        var free = Variant(t);
        var plan = await PlanAsync(free.Handle, free.File);

        var rows = await AuditRowsAsync(free.Handle);

        var row = rows.Should().ContainSingle().Which;
        row.TenantSlug.Should().Be(Tenant.DefaultSlug);
        row.TargetId.Should().Be(free.Handle);
        row.ActorUserId.Should().NotBeNull();
        row.ActorUsername.Should().NotBeNullOrEmpty();
        row.Metadata.Should().NotBeNull();
        var metadata = JsonSerializer.SerializeToElement(row.Metadata);
        metadata.EnumerateObject().Select(p => p.Name).Should().BeEquivalentTo(
            "file", "canImport", "handleState", "willImportSources", "willImportRows", "willSkipSources", "willSkipRows", "unknownSources", "refusals");
        metadata.GetProperty("file").GetString().Should().Be(free.File);
        metadata.GetProperty("canImport").GetBoolean().Should().BeTrue();
        metadata.GetProperty("willImportSources").GetInt32().Should().Be(plan.GetProperty("willImport").GetArrayLength());
        metadata.GetProperty("willImportRows").GetInt64().Should().Be(Rows(plan.GetProperty("willImport")).Values.Sum());
        metadata.GetProperty("willSkipRows").GetInt64().Should().Be(Rows(plan.GetProperty("willSkip")).Values.Sum());
        var text = JsonSerializer.Serialize(row);
        text.Should().NotContain(Own).And.NotContain(typeof(Content).FullName!, "no name from inside the archive is in the row");
    }

    private async Task<List<AuditEvent>> AuditRowsAsync(string handle)
    {
        await using var query = Store.QuerySession();
        return [.. await query.Query<AuditEvent>().Where(a => a.Action == "tenant.import.checked" && a.TargetId == handle).ToListAsync(Ct)];
    }

    private sealed class CapturingSink(ConcurrentQueue<string> lines) : ILogEventSink
    {
        public void Emit(LogEvent logEvent) => lines.Enqueue($"{logEvent.RenderMessage()} {logEvent.Exception}");
    }
}
