using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using BarakoCMS.Import;
using barakoCMS.Models;
using FluentAssertions;
using Marten;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace BarakoCMS.Tests.Features.Import;

/// <summary>
/// Analyze keeps the file for 24 hours under an id, and <c>POST /api/import/spreadsheet</c> takes
/// that id in place of the file.
/// </summary>
/// <remarks>
/// The kept sheet is the caller's data: an id answers only for the user who analyzed it, in the
/// tenant it was analyzed in, before it expires. Anything else answers as an id that never existed.
/// </remarks>
[Collection("Integration1")]
public class ImportBySheetIdTests
{
    private readonly IntegrationTestFixture _fixture;

    public ImportBySheetIdTests(IntegrationTestFixture fixture) => _fixture = fixture;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private IDocumentStore Store => _fixture.Services.GetRequiredService<IDocumentStore>();

    // ---- the id analyze returns -------------------------------------------------------------

    [Fact]
    public async Task Analyze_keeps_the_file_under_an_id_for_24_hours_and_says_when_it_expires()
    {
        var user = await UserAsync(SystemRoles.SuperAdminRoleId);
        var csv = Csv(5);

        var first = await AnalyzeOkAsync(ClientFor(user), csv);
        var second = await AnalyzeOkAsync(ClientFor(user), csv);

        var id = first.GetProperty("sheetId").GetGuid();
        id.Should().NotBe(Guid.Empty);
        id.Should().NotBe(second.GetProperty("sheetId").GetGuid(), "each analyze keeps its own copy under its own id");

        var stored = await StoredAsync(id);
        stored.Should().NotBeNull();
        stored!.OwnerUserId.Should().Be(user);
        stored.Content.Should().Equal(Encoding.UTF8.GetBytes(csv));
        (stored.ExpiresAt - stored.CreatedAt).Should().Be(TimeSpan.FromHours(24));
        first.GetProperty("sheetExpiresAt").GetDateTimeOffset().Should().BeCloseTo(stored.ExpiresAt, TimeSpan.FromSeconds(1));
        first.GetProperty("rowCount").GetInt32().Should().Be(6, "the preview itself is what it was before the file was kept");
    }

    [Fact]
    public async Task A_file_over_the_upload_limit_is_previewed_as_before_and_gets_no_id()
    {
        var host = _fixture.WithSettings(new Dictionary<string, string?> { [ImportLimits.MaxUploadBytesKey] = "400" });
        var client = ClientFor(await UserAsync(SystemRoles.SuperAdminRoleId), host: host);

        var small = await AnalyzeOkAsync(client, Csv(5));
        var large = await AnalyzeOkAsync(client, Csv(60));

        small.GetProperty("sheetId").ValueKind.Should().Be(JsonValueKind.String, "a file the import would take is kept");
        large.GetProperty("rowCount").GetInt32().Should().Be(61);
        IsNullOrAbsent(large, "sheetId").Should().BeTrue("the import would refuse it, so nothing is kept");
        IsNullOrAbsent(large, "sheetExpiresAt").Should().BeTrue();
    }

    [Fact]
    public async Task A_user_keeps_at_most_ten_sheets_and_the_oldest_go_first()
    {
        var user = await UserAsync(SystemRoles.SuperAdminRoleId);
        var client = ClientFor(user);

        var ids = new List<Guid>();
        for (var i = 0; i < ImportLimits.DefaultMaxStoredSheets + 1; i++)
            ids.Add((await AnalyzeOkAsync(client, Csv(2))).GetProperty("sheetId").GetGuid());

        await using var session = Store.QuerySession();
        var kept = await session.Query<StoredSheet>().Where(s => s.OwnerUserId == user).Select(s => s.Id).ToListAsync(Ct);

        kept.Should().HaveCount(ImportLimits.DefaultMaxStoredSheets);
        kept.Should().NotContain(ids[0], "the oldest made room for the newest");
        kept.Should().Contain(ids[^1]);
    }

    [Fact]
    public void The_number_of_kept_sheets_is_configurable_and_a_missing_or_bad_value_gives_the_default()
    {
        IConfiguration With(string? value) => new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { [ImportLimits.MaxStoredSheetsKey] = value })
            .Build();

        ImportLimits.MaxStoredSheets(With(null)).Should().Be(ImportLimits.DefaultMaxStoredSheets);
        ImportLimits.MaxStoredSheets(With("0")).Should().Be(ImportLimits.DefaultMaxStoredSheets);
        ImportLimits.MaxStoredSheets(With("3")).Should().Be(3);
    }

    // ---- importing by id --------------------------------------------------------------------

    [Fact]
    public async Task Import_by_id_creates_the_same_rows_as_import_by_file_for_the_same_sheet()
    {
        var client = ClientFor(await UserAsync(SystemRoles.SuperAdminRoleId));
        var csv = Csv(1_200);
        var byFile = await ContentTypeAsync();
        var byId = await ContentTypeAsync();

        var viaFile = await ImportByFileAsync(client, byFile, csv);
        viaFile.StatusCode.Should().Be(HttpStatusCode.OK, await viaFile.Content.ReadAsStringAsync(Ct));

        var id = (await AnalyzeOkAsync(client, csv)).GetProperty("sheetId").GetGuid();
        var viaId = await ImportByIdAsync(client, byId, id.ToString());

        viaId.StatusCode.Should().Be(HttpStatusCode.OK, await viaId.Content.ReadAsStringAsync(Ct));
        var body = await JsonAsync(viaId);
        body.GetProperty("created").GetInt32().Should().Be(1_200);
        body.GetProperty("dataRows").GetInt32().Should().Be(1_200);
        body.GetProperty("failed").GetInt32().Should().Be(0);

        var fromFile = await TitlesAsync(byFile);
        var fromId = await TitlesAsync(byId);
        fromId.Should().HaveCount(1_200);
        fromId.Should().BeEquivalentTo(fromFile);
    }

    [Fact]
    public async Task A_file_sent_with_the_request_is_still_used_and_a_sheet_id_beside_it_is_ignored()
    {
        var client = ClientFor(await UserAsync(SystemRoles.SuperAdminRoleId));
        var type = await ContentTypeAsync();

        var response = await ImportByFileAsync(client, type, Csv(3), sheetId: Guid.NewGuid().ToString());

        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync(Ct));
        (await CountAsync(type)).Should().Be(3);
    }

    [Fact]
    public async Task A_caller_without_create_permission_on_the_type_is_refused_even_with_their_own_sheet()
    {
        var type = await ContentTypeAsync();
        var plain = await UserAsync(SystemRoles.UserRoleId);
        var sheet = await KeepDirectAsync(plain, Csv(3));

        var response = await ImportByIdAsync(ClientFor(plain, role: "User"), type, sheet.ToString());

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden, "the sheet is theirs, and the type is still not");
        (await CountAsync(type)).Should().Be(0);
        (await StoredAsync(sheet)).Should().NotBeNull("a refusal before the write leaves the file for the next try");
    }

    // ---- an id that does not answer ---------------------------------------------------------

    [Theory]
    [InlineData("unknown")]
    [InlineData("malformed")]
    [InlineData("expired")]
    [InlineData("another user's")]
    [InlineData("another tenant's")]
    public async Task An_id_the_caller_cannot_use_answers_exactly_like_one_that_never_existed(string which)
    {
        var owner = await UserAsync(SystemRoles.SuperAdminRoleId);
        var tenantA = await TenantAsync();
        var tenantB = await TenantAsync();
        var type = await ContentTypeAsync(tenant: tenantA);
        await ContentTypeAsync(tenant: tenantB, name: type);
        var inA = ClientFor(owner, tenant: tenantA);
        var inB = ClientFor(owner, tenant: tenantB);

        var (client, tenant, id) = which switch
        {
            "unknown" => (inA, tenantA, Guid.NewGuid().ToString()),
            "malformed" => (inA, tenantA, "not-a-guid"),
            "expired" => (inA, tenantA, (await KeepDirectAsync(
                owner, Csv(3), tenant: tenantA, expiresAt: DateTimeOffset.UtcNow.AddSeconds(-1))).ToString()),
            "another user's" => (
                ClientFor(await UserAsync(SystemRoles.SuperAdminRoleId), tenant: tenantA),
                tenantA,
                (await AnalyzeOkAsync(inA, Csv(3))).GetProperty("sheetId").GetGuid().ToString()),
            _ => (inB, tenantB, (await AnalyzeOkAsync(inA, Csv(3))).GetProperty("sheetId").GetGuid().ToString()),
        };

        var baseline = await ImportByIdAsync(client, type, Guid.NewGuid().ToString());
        var answer = await ImportByIdAsync(client, type, id);

        baseline.StatusCode.Should().Be(HttpStatusCode.NotFound);
        answer.StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await answer.Content.ReadAsStringAsync(Ct)).Should().Be(await baseline.Content.ReadAsStringAsync(Ct));
        (await CountAsync(type, tenant)).Should().Be(0, "nothing was written");

        // The pairing: the same sheet imports for the user and the tenant it belongs to, so the 404 above
        // is about who is asking and not about a route that refuses every id.
        if (which is "another user's" or "another tenant's")
        {
            var own = await ImportByIdAsync(inA, type, id);
            own.StatusCode.Should().Be(HttpStatusCode.OK, await own.Content.ReadAsStringAsync(Ct));
            (await CountAsync(type, tenantA)).Should().Be(3);
        }
    }

    // ---- limits at import time --------------------------------------------------------------

    [Fact]
    public async Task A_kept_sheet_is_held_to_the_row_limit_when_it_is_imported()
    {
        var host = _fixture.WithSettings(new Dictionary<string, string?> { [ImportLimits.MaxRecordsKey] = "3" });
        var client = ClientFor(await UserAsync(SystemRoles.SuperAdminRoleId), host: host);
        var type = await ContentTypeAsync();
        var id = (await AnalyzeOkAsync(client, Csv(6))).GetProperty("sheetId").GetGuid();

        var response = await ImportByIdAsync(client, type, id.ToString());

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await response.Content.ReadAsStringAsync(Ct)).Should().Contain(ImportLimits.MaxRecordsKey);
        (await CountAsync(type)).Should().Be(0);
        (await StoredAsync(id)).Should().NotBeNull("a refusal before the write leaves the file for the next try");
    }

    [Fact]
    public async Task A_kept_sheet_is_held_to_the_upload_limit_as_it_stands_when_it_is_imported()
    {
        // Kept under the default limit, imported after an operator lowered it.
        var host = _fixture.WithSettings(new Dictionary<string, string?> { [ImportLimits.MaxUploadBytesKey] = "400" });
        var user = await UserAsync(SystemRoles.SuperAdminRoleId);
        var type = await ContentTypeAsync();
        var id = await KeepDirectAsync(user, Csv(60));

        var response = await ImportByIdAsync(ClientFor(user, host: host), type, id.ToString());

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await response.Content.ReadAsStringAsync(Ct)).Should().Contain(ImportLimits.MaxUploadBytesKey);
        (await CountAsync(type)).Should().Be(0);
    }

    [Fact]
    public async Task A_kept_sheet_with_a_cell_in_a_far_column_is_refused_before_it_is_read()
    {
        var user = await UserAsync(SystemRoles.SuperAdminRoleId);
        var type = await ContentTypeAsync();
        var id = await KeepDirectAsync(
            user, SpreadsheetImportTests.Xlsx(["A1", "B1", "A2", "ZZZZZZ2"]), fileName: "sheet.xlsx");

        var response = await ImportByIdAsync(ClientFor(user), type, id.ToString());

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await response.Content.ReadAsStringAsync(Ct)).Should().ContainAny("Import:MaxColumns", "rows this instance will read");
        (await CountAsync(type)).Should().Be(0);
    }

    // ---- when the kept file goes ------------------------------------------------------------

    [Fact]
    public async Task A_real_import_removes_the_kept_sheet_and_the_id_does_not_import_twice()
    {
        var client = ClientFor(await UserAsync(SystemRoles.SuperAdminRoleId));
        var type = await ContentTypeAsync();
        var id = (await AnalyzeOkAsync(client, Csv(4))).GetProperty("sheetId").GetGuid();

        var first = await ImportByIdAsync(client, type, id.ToString());
        var second = await ImportByIdAsync(client, type, id.ToString());

        first.StatusCode.Should().Be(HttpStatusCode.OK, await first.Content.ReadAsStringAsync(Ct));
        (await StoredAsync(id)).Should().BeNull("the file is gone once the import has run");
        second.StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await CountAsync(type)).Should().Be(4);
    }

    [Fact]
    public async Task A_real_import_that_the_rows_refuse_removes_the_kept_sheet_too()
    {
        var client = ClientFor(await UserAsync(SystemRoles.SuperAdminRoleId));
        var type = await ContentTypeAsync();
        var id = (await AnalyzeOkAsync(client, Csv(10, blankTitleRow: 5))).GetProperty("sheetId").GetGuid();

        var response = await ImportByIdAsync(client, type, id.ToString());

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await JsonAsync(response)).GetProperty("errors").GetArrayLength().Should().Be(1, "the run happened and the row was refused");
        (await CountAsync(type)).Should().Be(0);
        (await StoredAsync(id)).Should().BeNull("success or failure, a run that started is the end of the file");
    }

    [Fact]
    public async Task A_dry_run_and_a_refusal_before_the_write_leave_the_sheet_for_the_next_try()
    {
        var client = ClientFor(await UserAsync(SystemRoles.SuperAdminRoleId));
        var type = await ContentTypeAsync();
        var id = (await AnalyzeOkAsync(client, Csv(4))).GetProperty("sheetId").GetGuid();

        var dry = await ImportByIdAsync(client, type, id.ToString(), dryRun: true);
        var badMapping = await ImportByIdAsync(client, type, id.ToString(), mapping: "{\"Nope\":0}");

        dry.StatusCode.Should().Be(HttpStatusCode.OK, await dry.Content.ReadAsStringAsync(Ct));
        (await JsonAsync(dry)).GetProperty("created").GetInt32().Should().Be(4);
        badMapping.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await CountAsync(type)).Should().Be(0);
        (await StoredAsync(id)).Should().NotBeNull();

        var real = await ImportByIdAsync(client, type, id.ToString());
        real.StatusCode.Should().Be(HttpStatusCode.OK, "the same id still imports after the dry run and the bad mapping");
        (await CountAsync(type)).Should().Be(4);
    }

    [Fact]
    public async Task The_sweep_removes_a_sheet_in_every_tenant_when_its_24_hours_are_up_and_not_before()
    {
        var clock = new FakeTimeProvider(DateTimeOffset.UtcNow);
        var owner = Guid.NewGuid();
        var slug = await TenantAsync();
        var bytes = Encoding.UTF8.GetBytes(Csv(2));
        var sweepAt = () => StoredSheetSweepService.SweepAllTenantsAsync(
            Store, _fixture.Services.GetRequiredService<IConfiguration>(), clock.GetUtcNow(), Ct);

        var inDefault = await KeepAtAsync(null, owner, bytes, clock.GetUtcNow());
        var inTenant = await KeepAtAsync(slug, owner, bytes, clock.GetUtcNow());

        clock.Advance(SheetKeeper.Lifetime - TimeSpan.FromMinutes(1));
        await sweepAt();
        (await StoredAsync(inDefault)).Should().NotBeNull("23 hours and 59 minutes in, it is still good");
        (await StoredAsync(inTenant, slug)).Should().NotBeNull();

        var later = await KeepAtAsync(null, owner, bytes, clock.GetUtcNow());
        clock.Advance(TimeSpan.FromMinutes(2));
        var removed = await sweepAt();

        removed.Should().BeGreaterThanOrEqualTo(2);
        (await StoredAsync(inDefault)).Should().BeNull("24 hours are up");
        (await StoredAsync(inTenant, slug)).Should().BeNull("every tenant is swept, not only the default one");
        (await StoredAsync(later)).Should().NotBeNull("a sheet kept later has its own 24 hours");
    }

    [Fact]
    public async Task An_expired_sheet_answers_404_before_the_sweep_has_reached_it_and_the_sweep_deletes_it_later()
    {
        var user = await UserAsync(SystemRoles.SuperAdminRoleId);
        var type = await ContentTypeAsync();
        var id = await KeepDirectAsync(user, Csv(3), expiresAt: DateTimeOffset.UtcNow.AddMinutes(-5));

        var response = await ImportByIdAsync(ClientFor(user), type, id.ToString());

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await StoredAsync(id)).Should().NotBeNull("only the sweep deletes, the lookup just refuses to answer");
        await StoredSheetSweepService.SweepAllTenantsAsync(
            Store, _fixture.Services.GetRequiredService<IConfiguration>(), DateTimeOffset.UtcNow, Ct);
        (await StoredAsync(id)).Should().BeNull();
    }

    [Fact]
    public void The_module_registers_the_sweep_as_a_hosted_service()
    {
        var services = new ServiceCollection();

        new ImportModule().ConfigureServices(services, new ConfigurationBuilder().Build());

        services.Should().Contain(d =>
            d.ServiceType == typeof(IHostedService) && d.ImplementationType == typeof(StoredSheetSweepService));
    }

    // ---- helpers ----------------------------------------------------------------------------

    private async Task<Guid> UserAsync(Guid roleId)
    {
        var id = Guid.NewGuid();
        await using var session = Store.LightweightSession();
        session.Store(new User
        {
            Id = id,
            Username = $"kept-{id:n}",
            Email = $"kept-{id:n}@example.com",
            RoleIds = [roleId],
        });
        await session.SaveChangesAsync(Ct);
        return id;
    }

    private async Task<string> TenantAsync()
    {
        var slug = TestNames.Slug("kept");
        await using var session = Store.LightweightSession();
        session.Store(new Tenant { Id = Guid.NewGuid(), Slug = slug, Name = slug });
        await session.SaveChangesAsync(Ct);
        return slug;
    }

    private async Task<string> ContentTypeAsync(string? tenant = null, string? name = null)
    {
        name ??= $"sheet{Guid.NewGuid():n}"[..12];
        await using var session = tenant is null ? Store.LightweightSession() : Store.LightweightSession(tenant);
        session.Store(new ContentTypeDefinition
        {
            Id = Guid.NewGuid(),
            Name = name,
            DisplayName = name,
            Fields =
            [
                new FieldDefinition { Name = "Title", DisplayName = "Title", Type = "string", IsRequired = true },
                new FieldDefinition { Name = "Body", DisplayName = "Body", Type = "string" },
            ],
        });
        await session.SaveChangesAsync(Ct);
        return name;
    }

    private HttpClient ClientFor(
        Guid userId, string role = "SuperAdmin", string? tenant = null, WebApplicationFactory<Program>? host = null)
    {
        var client = (host ?? _fixture).CreateClient();
        client.Timeout = TimeSpan.FromMinutes(3);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue(
            "Bearer", _fixture.CreateToken([role], userId.ToString()));
        if (tenant is not null)
            client.DefaultRequestHeaders.Add("X-Tenant", tenant);

        return client;
    }

    /// <summary>A CSV with a header row and <paramref name="rows"/> data rows. One row has no title when asked.</summary>
    private static string Csv(int rows, int? blankTitleRow = null)
    {
        var csv = new StringBuilder("Name,Text\n");
        for (var i = 1; i <= rows; i++)
            csv.Append(i == blankTitleRow ? $",body {i}\n" : $"title {i},body {i}\n");

        return csv.ToString();
    }

    private static async Task<JsonElement> JsonAsync(HttpResponseMessage response) =>
        JsonDocument.Parse(await response.Content.ReadAsStringAsync(Ct)).RootElement;

    private static bool IsNullOrAbsent(JsonElement body, string name) =>
        !body.TryGetProperty(name, out var value) || value.ValueKind == JsonValueKind.Null;

    private static async Task<JsonElement> AnalyzeOkAsync(HttpClient client, string csv)
    {
        using var form = new MultipartFormDataContent();
        var file = new ByteArrayContent(Encoding.UTF8.GetBytes(csv));
        file.Headers.ContentType = new MediaTypeHeaderValue("text/csv");
        form.Add(file, "file", "rows.csv");

        var response = await client.PostAsync("/api/import/analyze", form, Ct);

        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync(Ct));
        return await JsonAsync(response);
    }

    private static Task<HttpResponseMessage> ImportByIdAsync(
        HttpClient client, string type, string sheetId, bool dryRun = false, string mapping = "{\"Title\":0,\"Body\":1}")
    {
        var form = new MultipartFormDataContent
        {
            { new StringContent(type), "contentType" },
            { new StringContent(sheetId), "sheetId" },
            { new StringContent("0"), "headerRow" },
            { new StringContent(mapping), "mapping" },
            { new StringContent(dryRun ? "true" : "false"), "dryRun" },
        };
        return client.PostAsync("/api/import/spreadsheet", form, Ct);
    }

    private static Task<HttpResponseMessage> ImportByFileAsync(
        HttpClient client, string type, string csv, string? sheetId = null)
    {
        var form = new MultipartFormDataContent
        {
            { new StringContent(type), "contentType" },
            { new StringContent("0"), "headerRow" },
            { new StringContent("{\"Title\":0,\"Body\":1}"), "mapping" },
        };
        if (sheetId is not null)
            form.Add(new StringContent(sheetId), "sheetId");

        var file = new ByteArrayContent(Encoding.UTF8.GetBytes(csv));
        file.Headers.ContentType = new MediaTypeHeaderValue("text/csv");
        form.Add(file, "file", "rows.csv");
        return client.PostAsync("/api/import/spreadsheet", form, Ct);
    }

    private async Task<int> CountAsync(string type, string? tenant = null)
    {
        await using var session = tenant is null ? Store.QuerySession() : Store.QuerySession(tenant);
        return await session.Query<Content>().CountAsync(c => c.ContentType == type, Ct);
    }

    private async Task<List<string?>> TitlesAsync(string type)
    {
        await using var session = Store.QuerySession();
        var entries = await session.Query<Content>().Where(c => c.ContentType == type).ToListAsync(Ct);
        return entries.Select(c => c.Data["Title"]?.ToString()).ToList();
    }

    private async Task<StoredSheet?> StoredAsync(Guid id, string? tenant = null)
    {
        await using var session = tenant is null ? Store.QuerySession() : Store.QuerySession(tenant);
        return await session.LoadAsync<StoredSheet>(id, Ct);
    }

    /// <summary>Puts a kept sheet straight in the table, for a case analyze cannot produce.</summary>
    private async Task<Guid> KeepDirectAsync(
        Guid owner, string csv, string? tenant = null, DateTimeOffset? expiresAt = null) =>
        await KeepDirectAsync(owner, Encoding.UTF8.GetBytes(csv), "rows.csv", tenant, expiresAt);

    private async Task<Guid> KeepDirectAsync(
        Guid owner, byte[] content, string fileName, string? tenant = null, DateTimeOffset? expiresAt = null)
    {
        var id = Guid.NewGuid();
        await using var session = tenant is null ? Store.LightweightSession() : Store.LightweightSession(tenant);
        session.Store(new StoredSheet
        {
            Id = id,
            OwnerUserId = owner,
            FileName = fileName,
            Content = content,
            CreatedAt = DateTimeOffset.UtcNow,
            ExpiresAt = expiresAt ?? DateTimeOffset.UtcNow.AddHours(24),
        });
        await session.SaveChangesAsync(Ct);
        return id;
    }

    private async Task<Guid> KeepAtAsync(string? tenant, Guid owner, byte[] content, DateTimeOffset now)
    {
        await using var session = tenant is null ? Store.LightweightSession() : Store.LightweightSession(tenant);
        return (await SheetKeeper.KeepAsync(
            session, owner, "rows.csv", content, ImportLimits.DefaultMaxStoredSheets, now, Ct)).Id;
    }
}
