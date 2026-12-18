using System.Net;
using System.Reflection;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using Amazon.Runtime;
using Amazon.S3;
using Amazon.S3.Model;
using barakoCMS.Core.Interfaces;
using barakoCMS.Infrastructure.Capture;
using barakoCMS.Infrastructure.Multitenancy;
using barakoCMS.Infrastructure.Security;
using barakoCMS.Infrastructure.Services;
using barakoCMS.Models;
using BarakoCMS.Files;
using BarakoCMS.Files.S3;
using BarakoCMS.Files.Storage;
using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Containers;
using FluentAssertions;
using Marten;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;

namespace BarakoCMS.Tests;

/// <summary>
/// <c>IFileStore.ImportAsync</c>, which a tenant import uses to put the bytes of one archived file
/// into a tenant: the record before the bytes, a key the store picks, and every check an upload has.
/// Against Postgres and against a real SeaweedFS.
/// </summary>
[Collection("Integration1")]
public class FileStoreImportTests(IntegrationTestFixture factory)
{
    private const string AccessKey = "barako-test";
    private const string SecretKey = "barako-test-secret"; // allow-secret
    private const string Bucket = "import-897";
    private const string PublicBase = "https://cdn.example.com";
    private const ushort S3Port = 8333;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly Regex PrivateKey = new(@"^private/[0-9a-f]{32}\.[a-z]+$");

    /// <summary>One server for the class, started by the first test that needs it. Testcontainers removes it when the run ends.</summary>
    private static readonly Lazy<Task<(IContainer Server, string Endpoint)>> Server = new(StartServerAsync);

    private static async Task<(IContainer, string)> StartServerAsync()
    {
        var server = new ContainerBuilder(
                "chrislusf/seaweedfs:4.46@sha256:08d516132314207d10c8e37cbffc1f32b147d870169688734cc61c6231625b62")
            .WithCommand("mini")
            .WithEnvironment("AWS_ACCESS_KEY_ID", AccessKey)
            .WithEnvironment("AWS_SECRET_ACCESS_KEY", SecretKey)
            .WithPortBinding(S3Port, assignRandomHostPort: true)
            .WithWaitStrategy(Wait.ForUnixContainer()
                .UntilHttpRequestIsSucceeded(r => r.ForPort(S3Port).ForPath("/healthz")))
            .Build();
        await server.StartAsync();
        var endpoint = $"http://{server.Hostname}:{server.GetMappedPublicPort(S3Port)}";

        using var admin = Client(endpoint);
        await admin.PutBucketAsync(Bucket);
        return (server, endpoint);
    }

    private static AmazonS3Client Client(string endpoint) =>
        new(new BasicAWSCredentials(AccessKey, SecretKey), new AmazonS3Config { ServiceURL = endpoint, ForcePathStyle = true });

    /// <summary>Wraps a storage: counts and orders what reaches it, and fails the puts a test asks it to.</summary>
    private sealed class WatchedStorage(IFileStorage inner, Func<string, Task>? beforePut = null) : IFileStorage
    {
        public string Provider => inner.Provider;

        public int FailPuts { get; set; }

        /// <summary>The public address the put answers with, when a test wants one other than the storage's own.</summary>
        public Func<string, string?>? PutUrl { get; set; }

        public List<string> Puts { get; } = [];

        public async Task<StoredObjectRef> PutAsync(Stream content, string key, string contentType, bool isPublic, CancellationToken ct = default)
        {
            Puts.Add(key);
            if (beforePut is not null)
            {
                await beforePut(key);
            }

            if (FailPuts > 0)
            {
                FailPuts--;
                throw new IOException("storage is down");
            }

            var stored = await inner.PutAsync(content, key, contentType, isPublic, ct);
            return PutUrl is null ? stored : stored with { PublicUrl = PutUrl(stored.Key) };
        }

        public Task<byte[]?> GetAsync(string key, CancellationToken ct = default) => inner.GetAsync(key, ct);

        public string? PublicUrl(string key, bool isPublic) => inner.PublicUrl(key, isPublic);

        public Task DeleteAsync(string key, CancellationToken ct = default) => inner.DeleteAsync(key, ct);
    }

    private sealed class Rig(IServiceScope scope, FileStore store, WatchedStorage storage, string slug) : IDisposable
    {
        public FileStore Store => store;

        public WatchedStorage Storage => storage;

        public string Slug => slug;

        public IServiceProvider Services => scope.ServiceProvider;

        public void Dispose() => scope.Dispose();
    }

    private async Task<Rig> RigAsync(
        bool s3 = false, string? slug = null, IFileScanner? scanner = null, Func<string, Task>? beforePut = null)
    {
        slug ??= $"fi-{Guid.NewGuid():N}"[..16];
        var scope = factory.Services.CreateScopeForTenant(slug);
        var session = scope.ServiceProvider.GetRequiredService<IDocumentSession>();
        var tenant = scope.ServiceProvider.GetRequiredService<TenantContext>();

        IFileStorage inner;
        if (s3)
        {
            var (_, endpoint) = await Server.Value;
            inner = new S3FileStorage(Client(endpoint), Options.Create(new S3StorageOptions
            {
                Bucket = Bucket,
                ServiceUrl = endpoint,
                AccessKey = AccessKey,
                SecretKey = SecretKey,
                ForcePathStyle = true,
                PublicBaseUrl = PublicBase,
            }));
        }
        else
        {
            inner = new PostgresFileStorage(session);
        }

        var watched = new WatchedStorage(inner, beforePut);
        var environment = Substitute.For<IStorageEnvironment>();
        environment.Keys.Returns([]);
        var resolver = new FileStorageResolver(
            watched,
            new PostgresFileStorage(session),
            [],
            environment,
            scope.ServiceProvider.GetRequiredService<IQuerySession>(),
            new MemoryCache(new MemoryCacheOptions()),
            Substitute.For<ISecretProtector>(),
            tenant,
            NullLogger<FileStorageResolver>.Instance);

        var store = new FileStore(
            session, resolver, scanner ?? new ScriptedScanner(ScanResult.Clean, configured: false),
            Substitute.For<IPermissionResolver>(), Substitute.For<ISensitivityService>(),
            new ConfigurationBuilder().Build(), tenant);

        return new Rig(scope, store, watched, slug);
    }

    private static string HashOf(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));

    private static byte[] PdfBytes(int extra = 16) =>
        [.. FileSamples.Pdf(), .. Guid.NewGuid().ToByteArray(), .. new byte[extra]];

    private static FileToImport Import(
        byte[] bytes,
        Guid? id = null,
        string name = "scan.pdf",
        string? type = "application/pdf",
        bool isPublic = false,
        Guid owner = default,
        string? alt = null,
        string? caption = null,
        DateTime? createdAt = null,
        Stream? content = null,
        long? expectedBytes = null,
        string? sha = null) => new()
    {
        Id = id ?? Guid.NewGuid(),
        Content = content ?? new MemoryStream(bytes),
        FileName = name,
        ContentType = type,
        IsPublic = isPublic,
        Alt = alt,
        Caption = caption,
        Owner = owner,
        CreatedAt = createdAt,
        ExpectedBytes = expectedBytes ?? bytes.Length,
        ExpectedSha256 = sha ?? HashOf(bytes),
    };

    private async Task<StoredFile?> RecordAsync(string slug, Guid id)
    {
        // The scope of the tenant, so the default tenant is read as the host reads it.
        using var scope = factory.Services.CreateScopeForTenant(slug);
        var query = scope.ServiceProvider.GetRequiredService<IQuerySession>();
        return await query.LoadAsync<StoredFile>(id, Ct);
    }

    private async Task<List<StoredFile>> RecordsAsync(string slug)
    {
        // The scope of the tenant, so the default tenant is read as the host reads it.
        using var scope = factory.Services.CreateScopeForTenant(slug);
        var query = scope.ServiceProvider.GetRequiredService<IQuerySession>();
        return [.. await query.Query<StoredFile>().ToListAsync(Ct)];
    }

    private async Task<List<string>> BlobsAsync(string slug)
    {
        // The scope of the tenant, so the default tenant is read as the host reads it.
        using var scope = factory.Services.CreateScopeForTenant(slug);
        var query = scope.ServiceProvider.GetRequiredService<IQuerySession>();
        return [.. (await query.Query<FileBlob>().ToListAsync(Ct)).Select(b => b.Id)];
    }

    /// <summary>The keys of every object the backend holds: the tenant's blobs, or the whole bucket, which only this class writes to.</summary>
    private async Task<HashSet<string>> ObjectsAsync(bool s3, string slug)
    {
        if (!s3)
        {
            return [.. await BlobsAsync(slug)];
        }

        var (_, endpoint) = await Server.Value;
        using var client = Client(endpoint);
        var keys = new HashSet<string>();
        var request = new ListObjectsV2Request { BucketName = Bucket };
        ListObjectsV2Response page;
        do
        {
            page = await client.ListObjectsV2Async(request, Ct);
            keys.UnionWith((page.S3Objects ?? []).Select(o => o.Key));
            request.ContinuationToken = page.NextContinuationToken;
        }
        while (page.IsTruncated == true);

        return keys;
    }

    private static async Task<byte[]?> ReadAsync(Stream? stream)
    {
        if (stream is null)
        {
            return null;
        }

        await using (stream)
        {
            using var copy = new MemoryStream();
            await stream.CopyToAsync(copy, Ct);
            return copy.ToArray();
        }
    }

    private static ClaimsPrincipal Caller(Guid userId) => new(new ClaimsIdentity(
        [new Claim("UserId", userId.ToString()), new Claim("Username", $"imp-{userId:N}"), new Claim(ClaimTypes.Role, "User")],
        "Test", "Username", ClaimTypes.Role));

    /// <summary>Reads nothing: a stream that fails the test when it is read, length asked or not.</summary>
    private sealed class UnreadableStream : Stream
    {
        public int Reads { get; private set; }

        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => throw new NotSupportedException();

        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override void Flush()
        {
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            Reads++;
            throw new InvalidOperationException("the stream was read");
        }

        public override int Read(Span<byte> buffer)
        {
            Reads++;
            throw new InvalidOperationException("the stream was read");
        }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            Reads++;
            throw new InvalidOperationException("the stream was read");
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    /// <summary>Gives <paramref name="head"/> and then zeros without end, and says how many bytes it gave. It claims to be seekable and short.</summary>
    private sealed class EndlessStream(byte[] head, long claimedLength) : Stream
    {
        private long _position;

        public long Given => _position;

        public override bool CanRead => true;

        public override bool CanSeek => true;

        public override bool CanWrite => false;

        public override long Length => claimedLength;

        public override long Position { get => _position; set => _position = value; }

        public override void Flush()
        {
        }

        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

        public override int Read(Span<byte> buffer)
        {
            for (var i = 0; i < buffer.Length; i++)
            {
                buffer[i] = _position < head.Length ? head[_position] : (byte)0;
                _position++;
            }

            return buffer.Length;
        }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            ValueTask.FromResult(Read(buffer.Span));

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task An_import_stores_the_record_then_the_bytes_under_a_new_key_and_the_file_downloads_as_an_upload_does(bool s3)
    {
        var owner = Guid.NewGuid();
        var pdf = PdfBytes();
        var png = FileSamples.Image("image/png");
        var recordSeenAtPut = new List<bool>();

        // The default tenant for Postgres, so the host's own download route can read what was imported.
        var slug = s3 ? null : Tenant.DefaultSlug;
        Rig? rig = null;
        rig = await RigAsync(s3, slug, beforePut: async key =>
            recordSeenAtPut.Add((await RecordsAsync(rig!.Slug)).Any(r => r.StorageKey == key)));
        using var disposing = rig;

        var privateId = Guid.NewGuid();
        var publicId = Guid.NewGuid();
        var privateResult = await rig.Store.ImportAsync(Import(pdf, privateId, owner: owner), Ct);
        var publicResult = await rig.Store.ImportAsync(Import(png, publicId, "cover.png", "image/png", isPublic: true), Ct);

        privateResult.Outcome.Should().Be(FileImportOutcome.Stored);
        privateResult.TypeReset.Should().BeFalse();
        publicResult.Outcome.Should().Be(FileImportOutcome.Stored);
        recordSeenAtPut.Should().Equal([true, true], "the record is saved before the bytes are put");

        var record = (await RecordAsync(rig.Slug, privateId))!;
        record.StorageKey.Should().MatchRegex(PrivateKey).And.EndWith(".pdf");
        record.StorageKey.Should().NotContain(privateId.ToString("N")).And.NotContain(privateId.ToString("D"), "the key is a hash and the id is the archive's");
        record.StorageKey.Should().Be(FileKeys.ForImport(false, ".pdf", rig.Slug, privateId));
        record.Provider.Should().Be(s3 ? "s3" : "postgres");
        record.Size.Should().Be(pdf.Length);
        record.UploadedBy.Should().Be(owner);
        record.IsPublic.Should().BeFalse();
        record.PublicUrl.Should().BeNull();
        record.ParentFileId.Should().BeNull();

        (await ReadAsync(await rig.Store.OpenForRunAsync(privateId, Ct))).Should().Equal(pdf);
        (await ReadAsync(await rig.Store.OpenAsync(privateId, Caller(owner), Ct))).Should().Equal(pdf, "the owner downloads it as an upload's owner does");
        (await rig.Store.OpenAsync(privateId, Caller(Guid.NewGuid()), Ct)).Should().BeNull("a private file is not another user's");
        (await rig.Store.FindPublicAsync(privateId, Ct)).Should().BeNull();

        var open = (await RecordAsync(rig.Slug, publicId))!;
        open.StorageKey.Should().StartWith("public/").And.EndWith(".png");
        open.PublicUrl.Should().Be(s3 ? $"{PublicBase}/{open.StorageKey}" : null);
        (await ReadAsync(await rig.Store.OpenPublicAsync(publicId, Ct))).Should().Equal(png);
        (await rig.Store.PublicUrlAsync(publicId, Ct)).Should().Be(s3 ? open.PublicUrl : $"/api/public/files/{publicId}");

        // An upload of the same image is stored the same way but for its key and its id.
        using var upload = new MemoryStream(png);
        var saved = await rig.Store.SaveAsync(new FileToStore { Content = upload, FileName = "cover.png", ContentType = "image/png", IsPublic = true }, Ct);
        saved.File.Should().NotBeNull(saved.Refused ?? string.Empty);
        var uploaded = (await RecordAsync(rig.Slug, saved.File!.Id))!;
        open.Should().BeEquivalentTo(
            uploaded,
            o => o.Excluding(f => f.Id).Excluding(f => f.StorageKey).Excluding(f => f.PublicUrl).Excluding(f => f.CreatedAt));
        open.Width.Should().Be(4);
        open.Height.Should().Be(3);
        open.StorageKey.Should().NotBe(uploaded.StorageKey);

        if (!s3)
        {
            var response = await factory.CreateClient().GetAsync($"/api/public/files/{publicId}", Ct);
            response.StatusCode.Should().Be(HttpStatusCode.OK);
            response.Content.Headers.ContentType!.MediaType.Should().Be("image/png");
            (await response.Content.ReadAsByteArrayAsync(Ct)).Should().Equal(png);
        }
    }

    [Fact]
    public async Task Provider_key_and_public_url_come_from_this_host_and_not_from_the_caller()
    {
        var banned = new[] { "Provider", "StorageKey", "PublicUrl", "Size", "Width", "Height", "ParentFileId", "VariantWidth", "Key", "Url" };
        var members = typeof(FileToImport).GetMembers(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly)
            .Where(m => m.MemberType is MemberTypes.Property or MemberTypes.Field).Select(m => m.Name).ToList();
        members.Should().NotBeEmpty();
        members.Should().NotIntersectWith(banned, "the archive's value for any of these is never read");
        typeof(FileImportResult).GetProperties().Select(p => p.Name).Should().NotContain(["StorageKey", "Provider"]);

        var hostile = new[] { "../../etc/passwd", "..\\..\\private\\x.pdf", "public/../public/x.pdf", "/public/y.pdf", "a/b/c.pdf" };
        foreach (var s3 in new[] { false, true })
        {
            using var rig = await RigAsync(s3);
            foreach (var name in hostile)
            {
                var id = Guid.NewGuid();
                var result = await rig.Store.ImportAsync(Import(PdfBytes(), id, name), Ct);

                result.Outcome.Should().Be(FileImportOutcome.Stored, name);
                var record = (await RecordAsync(rig.Slug, id))!;
                record.StorageKey.Should().MatchRegex(PrivateKey, name).And.Be(FileKeys.ForImport(false, ".pdf", rig.Slug, id));
                record.StorageKey.Should().NotContain("..").And.NotContain("passwd");
                record.FileName.Should().NotContain("/").And.NotContain("\\", name);
                record.PublicUrl.Should().BeNull("a private file has no public address");
                record.Provider.Should().Be(s3 ? "s3" : "postgres");
            }

            rig.Storage.Puts.Should().HaveCount(hostile.Length).And.OnlyContain(k => PrivateKey.IsMatch(k));
        }

        var other = Guid.NewGuid();
        FileKeys.ForImport(false, ".pdf", "acme", other).Should().NotBe(FileKeys.ForImport(false, ".pdf", "globex", other), "two tenants can import one archive into one bucket");
        FileKeys.ForImport(false, ".pdf", "acme", other).Should().Be(FileKeys.ForImport(false, ".pdf", "acme", other), "a rerun lands on the same key");
    }

    [Fact]
    public async Task A_wrong_hash_or_size_stores_no_record_and_no_bytes_and_answers_Changed()
    {
        using var rig = await RigAsync();
        var bytes = PdfBytes(64);
        var longer = new byte[bytes.Length + 10];
        bytes.CopyTo(longer, 0);

        var flipped = HashOf(bytes).ToCharArray();
        flipped[0] = flipped[0] == 'a' ? 'b' : 'a';
        var endless = new EndlessStream(bytes, bytes.Length);

        var cases = new Dictionary<string, FileToImport>
        {
            ["a hash that is not the bytes'"] = Import(bytes, sha: new string(flipped)),
            ["a hash that is not hex"] = Import(bytes, sha: "not a hash"),
            ["a hash that is empty"] = Import(bytes, sha: string.Empty),
            ["fewer bytes than the manifest gives"] = Import(bytes, expectedBytes: bytes.Length + 1),
            ["more bytes than the manifest gives"] = Import(longer, expectedBytes: bytes.Length, sha: HashOf(bytes)),
            ["a stream that never ends and says it is short"] = Import(bytes, content: endless, sha: HashOf(bytes)),
            ["a size below zero"] = Import(bytes, expectedBytes: -1),
            ["a size that would overflow a buffer"] = Import(bytes, expectedBytes: -2),
            ["the smallest size there is"] = Import(bytes, expectedBytes: long.MinValue),
        };

        foreach (var (what, file) in cases)
        {
            (await rig.Store.ImportAsync(file, Ct)).Outcome.Should().Be(FileImportOutcome.Changed, what);
        }

        endless.Given.Should().BeLessThanOrEqualTo(bytes.Length + 1, "no more than one byte past the manifest's size is read");
        rig.Storage.Puts.Should().BeEmpty();
        (await RecordsAsync(rig.Slug)).Should().BeEmpty();
        (await BlobsAsync(rig.Slug)).Should().BeEmpty();

        // The control: the same bytes with their own size and hash are stored, in capital letters too.
        var good = await rig.Store.ImportAsync(Import(bytes, sha: HashOf(bytes).ToUpperInvariant()), Ct);
        good.Outcome.Should().Be(FileImportOutcome.Stored);
        (await RecordsAsync(rig.Slug)).Should().ContainSingle();
    }

    [Fact]
    public async Task A_file_over_the_upload_limit_an_empty_file_and_an_infected_file_are_skipped_and_leave_nothing()
    {
        var scanner = new ScriptedScanner(ScanResult.Infected("Eicar-Test-Signature"));
        using var rig = await RigAsync(scanner: scanner);
        var owner = Guid.NewGuid();

        var tooLarge = new UnreadableStream();
        var empty = new UnreadableStream();
        var large = await rig.Store.ImportAsync(
            Import([], content: tooLarge, expectedBytes: UploadTypes.MaxBytes + 1, sha: new string('a', 64)), Ct);
        var none = await rig.Store.ImportAsync(Import([], content: empty, expectedBytes: 0, sha: HashOf([])), Ct);

        large.Outcome.Should().Be(FileImportOutcome.SkippedTooLarge);
        none.Outcome.Should().Be(FileImportOutcome.SkippedEmpty);
        tooLarge.Reads.Should().Be(0, "the manifest's size decides, so the stream is not read");
        empty.Reads.Should().Be(0);
        scanner.Scans.Should().Be(0);

        var infectedName = $"infected-{Guid.NewGuid():N}.pdf";
        var infected = await rig.Store.ImportAsync(Import(PdfBytes(), name: infectedName, owner: owner), Ct);

        infected.Outcome.Should().Be(FileImportOutcome.SkippedInfected);
        scanner.Scans.Should().Be(1);
        rig.Storage.Puts.Should().BeEmpty();
        (await RecordsAsync(rig.Slug)).Should().BeEmpty();
        (await BlobsAsync(rig.Slug)).Should().BeEmpty();

        await using (var query = factory.Services.GetRequiredService<IDocumentStore>().QuerySession(rig.Slug))
        {
            var audit = await query.Query<AuditEvent>().Where(e => e.TargetId == infectedName).ToListAsync(Ct);
            audit.Should().ContainSingle().Which.Action.Should().Be("file.refused.infected");
            audit[0].ActorUserId.Should().BeNull("nobody sent the file, an archive did");
            audit[0].Metadata!["owner"].ToString().Should().Be(owner.ToString());
            audit[0].Metadata!["reason"].ToString().Should().Contain("Eicar-Test-Signature");
        }

        // The controls: a file of exactly the limit is stored, and so is a small one past no scanner.
        using var clean = await RigAsync();
        var atLimit = new byte[UploadTypes.MaxBytes];
        FileSamples.Pdf().CopyTo(atLimit, 0);
        (await clean.Store.ImportAsync(Import(atLimit), Ct)).Outcome.Should().Be(FileImportOutcome.Stored);
        (await clean.Store.ImportAsync(Import(PdfBytes()), Ct)).Outcome.Should().Be(FileImportOutcome.Stored);
        (await RecordsAsync(clean.Slug)).Should().HaveCount(2);
    }

    [Fact]
    public async Task An_unavailable_scanner_leaves_nothing_and_answers_ScannerUnavailable()
    {
        var scanner = new ScriptedScanner(ScanResult.Unavailable("clamd is not answering."));
        using var rig = await RigAsync(scanner: scanner);
        var name = $"unscanned-{Guid.NewGuid():N}.pdf";
        var bytes = PdfBytes();
        var id = Guid.NewGuid();

        (await rig.Store.ImportAsync(Import(bytes, id, name), Ct)).Outcome.Should().Be(FileImportOutcome.ScannerUnavailable);

        scanner.Scans.Should().Be(1, "the call reached the scanner");
        rig.Storage.Puts.Should().BeEmpty();
        (await RecordsAsync(rig.Slug)).Should().BeEmpty();
        (await BlobsAsync(rig.Slug)).Should().BeEmpty();
        await using (var query = factory.Services.GetRequiredService<IDocumentStore>().QuerySession(rig.Slug))
        {
            (await query.Query<AuditEvent>().Where(e => e.TargetId == name).ToListAsync(Ct)).Should().BeEmpty("the same call is made again, so it is not logged each time");
        }

        // The control: the scanner answers and the same file is stored.
        using var answering = await RigAsync(slug: rig.Slug, scanner: new ScriptedScanner(ScanResult.Clean));
        (await answering.Store.ImportAsync(Import(bytes, id, name), Ct)).Outcome.Should().Be(FileImportOutcome.Stored);
        (await RecordsAsync(rig.Slug)).Should().ContainSingle();
    }

    [Fact]
    public async Task A_type_that_is_not_allowed_or_does_not_match_the_bytes_is_stored_as_octet_stream_and_flagged()
    {
        using var rig = await RigAsync();
        var svg = "<svg xmlns=\"http://www.w3.org/2000/svg\"><script>alert(1)</script></svg>"u8.ToArray();
        var png = FileSamples.Image("image/png");

        var reset = new (string What, byte[] Bytes, string? Declared)[]
        {
            ("a type that is not allowed", svg, "image/svg+xml"),
            ("a type the bytes are not", PdfBytes(), "image/png"),
            ("a type whose bytes are another allowed type", png, "application/pdf"),
            ("a type with nothing declared", png, null),
            ("a type that is not a type", png, "not a media type"),
            ("html", "<html><body>hi</body></html>"u8.ToArray(), "text/html"),
        };

        foreach (var (what, bytes, declared) in reset)
        {
            var id = Guid.NewGuid();
            var result = await rig.Store.ImportAsync(Import(bytes, id, "file.dat", declared), Ct);

            result.Outcome.Should().Be(FileImportOutcome.Stored, what);
            result.TypeReset.Should().BeTrue(what);
            var record = (await RecordAsync(rig.Slug, id))!;
            record.ContentType.Should().Be("application/octet-stream", what);
            record.StorageKey.Should().EndWith(".bin", what);
            record.Width.Should().BeNull(what);
            (await rig.Store.FindForRunAsync(id, Ct))!.ContentType.Should().Be("application/octet-stream", "what is stored is what is served");
        }

        // Declared as what it is, nothing is reset, and nothing is flagged.
        var declaredOctets = await rig.Store.ImportAsync(Import(svg, type: "Application/Octet-Stream"), Ct);
        declaredOctets.Outcome.Should().Be(FileImportOutcome.Stored);
        declaredOctets.TypeReset.Should().BeFalse("the archive's type is the one stored");

        foreach (var declared in new[] { "image/png", "IMAGE/PNG", "image/png; charset=binary" })
        {
            var id = Guid.NewGuid();
            var result = await rig.Store.ImportAsync(Import(png, id, "a.png", declared), Ct);

            result.TypeReset.Should().BeFalse(declared);
            var record = (await RecordAsync(rig.Slug, id))!;
            record.ContentType.Should().Be("image/png");
            record.StorageKey.Should().EndWith(".png");
            record.Width.Should().Be(4, "an image that is kept has its size read from the bytes");
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_call_after_a_crash_between_the_record_and_the_bytes_finishes_the_bytes_under_the_same_key(bool s3)
    {
        var bytes = PdfBytes();
        var id = Guid.NewGuid();
        var slug = $"fi-{Guid.NewGuid():N}"[..16];
        var before = await ObjectsAsync(s3, slug);

        string key;
        using (var crashing = await RigAsync(s3, slug))
        {
            crashing.Storage.FailPuts = 1;
            var first = () => crashing.Store.ImportAsync(Import(bytes, id), Ct);

            await first.Should().ThrowAsync<IOException>();
            var left = await RecordsAsync(slug);
            left.Should().ContainSingle("the record went first");
            key = left[0].StorageKey;
            (await ObjectsAsync(s3, slug)).Should().BeEquivalentTo(before, "no bytes were written");
        }

        using (var again = await RigAsync(s3, slug))
        {
            var second = await again.Store.ImportAsync(Import(bytes, id), Ct);

            second.Outcome.Should().Be(FileImportOutcome.AlreadyStored);
            again.Storage.Puts.Should().Equal(key);
            (await ReadAsync(await again.Store.OpenForRunAsync(id, Ct))).Should().Equal(bytes);
        }

        // A third call, with the record and the bytes both there, changes nothing.
        using (var third = await RigAsync(s3, slug))
        {
            (await third.Store.ImportAsync(Import(bytes, id), Ct)).Outcome.Should().Be(FileImportOutcome.AlreadyStored);
        }

        (await RecordsAsync(slug)).Should().ContainSingle().Which.StorageKey.Should().Be(key);
        (await ObjectsAsync(s3, slug)).Except(before).Should().Equal(key);
    }

    [Fact]
    public async Task An_id_that_exists_with_another_key_answers_Conflict_and_changes_nothing()
    {
        using var rig = await RigAsync();
        var bytes = PdfBytes();
        var taken = Guid.NewGuid();
        var variant = Guid.NewGuid();
        var flipped = Guid.NewGuid();

        await using (var seed = factory.Services.GetRequiredService<IDocumentStore>().LightweightSession(rig.Slug))
        {
            seed.Store(new StoredFile { Id = taken, FileName = "mine.pdf", Size = 7, Provider = "postgres", StorageKey = "private/someone-elses.pdf", UploadedBy = Guid.NewGuid() });
            seed.Store(new StoredFile
            {
                Id = variant, FileName = "resize.png", Provider = "postgres", StorageKey = "private/resize_w200.png", ParentFileId = Guid.NewGuid(), VariantWidth = 200,
            });
            await seed.SaveChangesAsync(Ct);
        }

        var ownKey = FileKeys.ForImport(false, ".pdf", rig.Slug, flipped);
        (await rig.Store.ImportAsync(Import(bytes, flipped), Ct)).Outcome.Should().Be(FileImportOutcome.Stored);
        (await rig.Store.ImportAsync(Import(bytes, flipped, isPublic: true), Ct)).Outcome
            .Should().Be(FileImportOutcome.Conflict, "the same id as a public file is another key, so it is not this import's");
        rig.Storage.Puts.Should().Equal(ownKey);

        foreach (var id in new[] { taken, variant })
        {
            (await rig.Store.ImportAsync(Import(bytes, id), Ct)).Outcome.Should().Be(FileImportOutcome.Conflict, id.ToString());
        }

        rig.Storage.Puts.Should().ContainSingle("a conflict puts nothing").Which.Should().Be(ownKey);
        (await BlobsAsync(rig.Slug)).Should().Equal(ownKey);
        var record = (await RecordAsync(rig.Slug, taken))!;
        record.FileName.Should().Be("mine.pdf");
        record.Size.Should().Be(7);
        record.StorageKey.Should().Be("private/someone-elses.pdf");
        (await RecordAsync(rig.Slug, flipped))!.IsPublic.Should().BeFalse();

        // Another tenant's record of the id is no conflict and is not touched: ids resolve in the scope's tenant.
        using var other = await RigAsync();
        (await other.Store.ImportAsync(Import(bytes, taken), Ct)).Outcome.Should().Be(FileImportOutcome.Stored);
        (await RecordAsync(other.Slug, taken))!.StorageKey.Should().Be(FileKeys.ForImport(false, ".pdf", other.Slug, taken)).And.NotBe(record.StorageKey);
        (await RecordAsync(rig.Slug, taken))!.StorageKey.Should().Be("private/someone-elses.pdf");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task After_a_failed_put_EraseAllAsync_removes_the_record_and_no_object_is_left_that_no_record_names(bool s3)
    {
        var slug = $"fi-{Guid.NewGuid():N}"[..16];
        var before = await ObjectsAsync(s3, slug);
        var stored = Guid.NewGuid();
        var failed = Guid.NewGuid();

        using (var rig = await RigAsync(s3, slug))
        {
            (await rig.Store.ImportAsync(Import(PdfBytes(), stored), Ct)).Outcome.Should().Be(FileImportOutcome.Stored);

            rig.Storage.FailPuts = 1;
            var put = () => rig.Store.ImportAsync(Import(PdfBytes(), failed), Ct);
            await put.Should().ThrowAsync<IOException>();
        }

        var records = await RecordsAsync(slug);
        records.Select(r => r.Id).Should().BeEquivalentTo([stored, failed]);
        var objects = (await ObjectsAsync(s3, slug)).Except(before).ToList();
        objects.Should().ContainSingle("only the file whose put worked has bytes");
        objects.Should().OnlyContain(k => records.Any(r => r.StorageKey == k), "every object is named by a record");

        using (var erasing = await RigAsync(s3, slug))
        {
            var erased = await erasing.Store.EraseAllAsync(10, [], Ct);

            erased.Removed.Should().Be(2);
            erased.Failed.Should().BeEmpty("an object that was never written is not an error to delete");
        }

        (await RecordsAsync(slug)).Should().BeEmpty();
        (await ObjectsAsync(s3, slug)).Except(before).Should().BeEmpty("nothing is left that no record names");
    }

    [Fact]
    public async Task A_repeat_call_writes_the_bytes_where_the_record_says_they_are_and_not_where_new_files_go_now()
    {
        var bytes = PdfBytes();
        var id = Guid.NewGuid();
        var slug = $"fi-{Guid.NewGuid():N}"[..16];

        using (var first = await RigAsync(s3: false, slug))
        {
            (await first.Store.ImportAsync(Import(bytes, id), Ct)).Outcome.Should().Be(FileImportOutcome.Stored);
        }

        var key = (await RecordAsync(slug, id))!.StorageKey;
        await using (var lose = factory.Services.GetRequiredService<IDocumentStore>().LightweightSession(slug))
        {
            lose.Delete<FileBlob>(key);
            await lose.SaveChangesAsync(Ct);
        }

        (await BlobsAsync(slug)).Should().BeEmpty("the bytes are gone, as after a crash");
        var inBucket = await ObjectsAsync(s3: true, slug);

        // The deployment's storage is the bucket now. The record still says Postgres.
        using (var later = await RigAsync(s3: true, slug))
        {
            var again = await later.Store.ImportAsync(Import(bytes, id), Ct);

            again.Outcome.Should().Be(FileImportOutcome.AlreadyStored);
            later.Storage.Puts.Should().BeEmpty("the bucket is not where this file's bytes are");
        }

        (await BlobsAsync(slug)).Should().Equal(key);
        (await ObjectsAsync(s3: true, slug)).Should().BeEquivalentTo(inBucket);
        (await RecordAsync(slug, id))!.Provider.Should().Be("postgres");
    }

    [Fact]
    public async Task Name_alt_caption_and_dimensions_are_cleaned_cut_and_read_from_the_bytes()
    {
        using var rig = await RigAsync();
        var png = FileSamples.Noise(37, 19);
        var id = Guid.NewGuid();
        var surrogateCut = new string('c', BarakoCMS.Files.Features.Update.Validator.MaxCaption - 1) + "\U0001F600" + "tail";

        var result = await rig.Store.ImportAsync(Import(
            png,
            id,
            name: "C:\\Users\\x\\..\\\u202Eme\u0007ow\u0000.png ",
            type: "image/png",
            alt: " \u202E" + new string('a', 600) + " ",
            caption: surrogateCut), Ct);

        result.Outcome.Should().Be(FileImportOutcome.Stored);
        var record = (await RecordAsync(rig.Slug, id))!;
        record.FileName.Should().Be("meow.png");
        record.Alt.Should().HaveLength(BarakoCMS.Files.Features.Update.Validator.MaxAlt).And.MatchRegex("^a+$");
        record.Caption.Should().HaveLength(BarakoCMS.Files.Features.Update.Validator.MaxCaption - 1, "a surrogate pair is not cut in half");
        record.Width.Should().Be(37);
        record.Height.Should().Be(19);
        record.Size.Should().Be(png.Length);

        var plain = Guid.NewGuid();
        await rig.Store.ImportAsync(Import(PdfBytes(), plain, "x/".PadRight(400, 'n') + ".pdf", alt: "   ", caption: "\u0007\u0000"), Ct);
        var cut = (await RecordAsync(rig.Slug, plain))!;
        cut.FileName.Should().HaveLength(255).And.StartWith("nnn");
        cut.Alt.Should().BeNull("an alt that is only white space is none, as the update route stores it");
        cut.Caption.Should().BeNull();
        cut.Width.Should().BeNull("a PDF has no size");

        foreach (var empty in new[] { string.Empty, "/", "..", "a/" })
        {
            var named = Guid.NewGuid();
            await rig.Store.ImportAsync(Import(PdfBytes(), named, empty), Ct);
            (await RecordAsync(rig.Slug, named))!.FileName.Should().Be("file", $"a name of '{empty}' leaves nothing to keep");
        }
    }

    [Fact]
    public async Task The_created_time_is_the_archives_and_never_later_than_now()
    {
        using var rig = await RigAsync();
        var past = new DateTime(2024, 3, 1, 8, 30, 0, DateTimeKind.Utc);
        var local = new DateTime(2024, 3, 1, 8, 30, 0, DateTimeKind.Local);
        var ids = new[] { Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid() };
        var started = DateTime.UtcNow;

        await rig.Store.ImportAsync(Import(PdfBytes(), ids[0], createdAt: past), Ct);
        await rig.Store.ImportAsync(Import(PdfBytes(), ids[1], createdAt: DateTime.UtcNow.AddDays(30)), Ct);
        await rig.Store.ImportAsync(Import(PdfBytes(), ids[2], createdAt: null), Ct);
        await rig.Store.ImportAsync(Import(PdfBytes(), ids[3], createdAt: new DateTime(2024, 3, 1, 8, 30, 0, DateTimeKind.Unspecified)), Ct);

        await rig.Store.ImportAsync(Import(PdfBytes(), ids[4], createdAt: local), Ct);
        (await RecordAsync(rig.Slug, ids[4]))!.CreatedAt.Should().BeCloseTo(local.ToUniversalTime(), TimeSpan.FromSeconds(1), "a local time is turned to UTC");
        (await RecordAsync(rig.Slug, ids[0]))!.CreatedAt.Should().BeCloseTo(past, TimeSpan.FromSeconds(1));
        (await RecordAsync(rig.Slug, ids[1]))!.CreatedAt.Should().BeOnOrBefore(DateTime.UtcNow).And.BeOnOrAfter(started.AddSeconds(-1), "a time in the future is cut to now");
        (await RecordAsync(rig.Slug, ids[2]))!.CreatedAt.Should().BeOnOrAfter(started.AddSeconds(-1));
        (await RecordAsync(rig.Slug, ids[3]))!.CreatedAt.Should().BeCloseTo(past, TimeSpan.FromSeconds(1), "no time zone means UTC");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_private_file_goes_under_private_and_a_public_one_under_public(bool s3)
    {
        using var rig = await RigAsync(s3);
        var privateId = Guid.NewGuid();
        var publicId = Guid.NewGuid();
        var before = await ObjectsAsync(s3, rig.Slug);

        await rig.Store.ImportAsync(Import(PdfBytes(), privateId, isPublic: false), Ct);
        await rig.Store.ImportAsync(Import(PdfBytes(), publicId, isPublic: true), Ct);

        var closed = (await RecordAsync(rig.Slug, privateId))!;
        var open = (await RecordAsync(rig.Slug, publicId))!;
        closed.StorageKey.Should().StartWith("private/").And.Be(FileKeys.ForImport(false, ".pdf", rig.Slug, privateId));
        closed.IsPublic.Should().BeFalse();
        closed.PublicUrl.Should().BeNull("a private object is never given an address");
        open.StorageKey.Should().StartWith("public/").And.Be(FileKeys.ForImport(true, ".pdf", rig.Slug, publicId));
        open.IsPublic.Should().BeTrue();
        open.PublicUrl.Should().Be(s3 ? $"{PublicBase}/{open.StorageKey}" : null);
        (await ObjectsAsync(s3, rig.Slug)).Except(before).Should().BeEquivalentTo([closed.StorageKey, open.StorageKey]);
    }

    [Fact]
    public async Task A_public_address_the_put_answers_with_is_written_to_the_record()
    {
        using var rig = await RigAsync();
        rig.Storage.PutUrl = key => $"https://moved.example.com/{key}";
        var id = Guid.NewGuid();

        (await rig.Store.ImportAsync(Import(PdfBytes(), id, isPublic: true), Ct)).Outcome.Should().Be(FileImportOutcome.Stored);

        var record = (await RecordAsync(rig.Slug, id))!;
        record.PublicUrl.Should().Be($"https://moved.example.com/{record.StorageKey}");
    }

    [Fact]
    public async Task Separators_private_use_and_unassigned_characters_are_dropped_from_a_name_and_a_lone_surrogate_from_any_text()
    {
        using var rig = await RigAsync();
        var named = Guid.NewGuid();
        var texts = Guid.NewGuid();

        await rig.Store.ImportAsync(Import(PdfBytes(), named, "a\u2028b\u2029c\uE000d\u0378e.pdf"), Ct);
        await rig.Store.ImportAsync(Import(PdfBytes(), texts, "n\uD800o\uDC00.pdf", alt: "a\uD800b\uDC00c", caption: "x\U0001F600y\uDBFF"), Ct);

        (await RecordAsync(rig.Slug, named))!.FileName.Should().Be("abcde.pdf");
        var record = (await RecordAsync(rig.Slug, texts))!;
        record.FileName.Should().Be("no.pdf", "an unpaired surrogate cannot be stored as text");
        record.Alt.Should().Be("abc");
        record.Caption.Should().Be("x\U0001F600y", "a pair is one character and is kept");
    }

    [Fact]
    public async Task A_scanner_that_is_not_configured_is_not_asked_and_one_that_is_is_given_every_byte_and_no_more()
    {
        var idle = new ScriptedScanner(ScanResult.Clean, configured: false);
        using var rig = await RigAsync(scanner: idle);
        (await rig.Store.ImportAsync(Import(PdfBytes()), Ct)).Outcome.Should().Be(FileImportOutcome.Stored);
        idle.Scans.Should().Be(0);

        var scanning = new ScriptedScanner(ScanResult.Clean);
        using var configured = await RigAsync(scanner: scanning);
        var bytes = PdfBytes(100);
        (await configured.Store.ImportAsync(Import(bytes), Ct)).Outcome.Should().Be(FileImportOutcome.Stored);
        scanning.Scans.Should().Be(1);
        scanning.BytesRead.Should().Be(bytes.Length, "the bytes of the file and not the buffer's spare byte");
    }

    [Fact]
    public async Task A_repeat_call_for_a_record_whose_storage_cannot_be_built_throws_and_writes_no_bytes_anywhere()
    {
        using var rig = await RigAsync();
        var id = Guid.NewGuid();
        var bytes = PdfBytes();
        await using (var seed = factory.Services.GetRequiredService<IDocumentStore>().LightweightSession(rig.Slug))
        {
            seed.Store(new StoredFile
            {
                Id = id, FileName = "scan.pdf", ContentType = "application/pdf", Size = bytes.Length, Provider = "s3",
                StorageKey = FileKeys.ForImport(false, ".pdf", rig.Slug, id),
            });
            await seed.SaveChangesAsync(Ct);
        }

        var repeat = () => rig.Store.ImportAsync(Import(bytes, id), Ct);

        await repeat.Should().ThrowAsync<InvalidOperationException>("no storage can be built for an s3 record when the tenant has no usable bucket");
        rig.Storage.Puts.Should().BeEmpty();
        (await BlobsAsync(rig.Slug)).Should().BeEmpty("a blob under an s3 key is bytes no read or erase of that record would find");
        (await RecordAsync(rig.Slug, id))!.Provider.Should().Be("s3");
    }

    [Fact]
    public async Task ImportAsync_refuses_to_start_with_work_staged()
    {
        using var rig = await RigAsync();
        var session = rig.Services.GetRequiredService<IDocumentSession>();
        var bystander = new StoredFile { FileName = "bystander.pdf", Provider = "postgres", StorageKey = "private/bystander.pdf" };
        session.Store(bystander);

        var skipped = () => rig.Store.ImportAsync(Import([], expectedBytes: 0, sha: HashOf([])), Ct);
        var stored = () => rig.Store.ImportAsync(Import(PdfBytes()), Ct);

        await skipped.Should().ThrowAsync<InvalidOperationException>("even a call that would only skip commits nothing of the caller's");
        await stored.Should().ThrowAsync<InvalidOperationException>().WithMessage("*ImportAsync*not saved yet*");
        rig.Storage.Puts.Should().BeEmpty();
        (await RecordAsync(rig.Slug, bystander.Id)).Should().BeNull("a refused call commits nothing of the caller's");
    }

    [Fact]
    public async Task An_empty_id_is_refused_and_stores_nothing()
    {
        using var rig = await RigAsync();

        var refused = () => rig.Store.ImportAsync(Import(PdfBytes(), Guid.Empty), Ct);

        await refused.Should().ThrowAsync<ArgumentException>();
        (await RecordsAsync(rig.Slug)).Should().BeEmpty();
        rig.Storage.Puts.Should().BeEmpty();
    }

    [Fact]
    public async Task The_defaults_throw_NotSupported_and_CanImport_is_false()
    {
        var scratch = new ScratchFileStore(new OutboundCapture(new TenantContext { Slug = ScratchTenants.NewSlug() }));
        IFileStore[] stores = [new NoFileStore(), scratch, new FakeFileStore(), new PublicReadsOnly()];

        foreach (var store in stores)
        {
            store.CanImport.Should().BeFalse(store.GetType().Name);
            var import = () => store.ImportAsync(Import(PdfBytes()), Ct);

            (await import.Should().ThrowAsync<NotSupportedException>(store.GetType().Name))
                .Which.Message.Should().Contain(store.GetType().Name);
        }

        using var rig = await RigAsync();
        ((IFileStore)rig.Store).CanImport.Should().BeTrue("the Files module imports");
    }

    private sealed class PublicReadsOnly : IFileStore
    {
        public Task<StoredFileInfo?> FindPublicAsync(Guid id, CancellationToken cancellationToken = default) =>
            Task.FromResult<StoredFileInfo?>(null);

        public Task<Stream?> OpenPublicAsync(Guid id, CancellationToken cancellationToken = default) =>
            Task.FromResult<Stream?>(null);
    }
}
