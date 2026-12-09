using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using BarakoCMS.Import;
using barakoCMS.Models;
using FluentAssertions;
using Marten;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Time.Testing;
using Npgsql;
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
[Collection("Integration2")]
public class ImportBySheetIdTests
{
    private readonly IntegrationTestFixture _fixture;

    public ImportBySheetIdTests(IntegrationTestFixture fixture) => _fixture = fixture;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly IConfiguration Defaults = new ConfigurationBuilder().Build();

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
        // Under the inline row limit, so the id import answers in the request as the file one does.
        var csv = Csv(400);
        var byFile = await ContentTypeAsync();
        var byId = await ContentTypeAsync();

        var viaFile = await ImportByFileAsync(client, byFile, csv);
        viaFile.StatusCode.Should().Be(HttpStatusCode.OK, await viaFile.Content.ReadAsStringAsync(Ct));

        var id = (await AnalyzeOkAsync(client, csv)).GetProperty("sheetId").GetGuid();
        var viaId = await ImportByIdAsync(client, byId, id.ToString());

        viaId.StatusCode.Should().Be(HttpStatusCode.OK, await viaId.Content.ReadAsStringAsync(Ct));
        var body = await JsonAsync(viaId);
        body.GetProperty("created").GetInt32().Should().Be(400);
        body.GetProperty("dataRows").GetInt32().Should().Be(400);
        body.GetProperty("failed").GetInt32().Should().Be(0);

        var fromFile = await TitlesAsync(byFile);
        var fromId = await TitlesAsync(byId);
        fromId.Should().HaveCount(400);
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
    public async Task A_caller_without_create_permission_is_refused_before_the_sheet_is_looked_up()
    {
        var type = await ContentTypeAsync();
        var plain = await UserAsync(SystemRoles.UserRoleId);
        var admin = await UserAsync(SystemRoles.SuperAdminRoleId);
        var someoneElses = (await AnalyzeOkAsync(ClientFor(admin), Csv(3))).GetProperty("sheetId").GetGuid();
        var client = ClientFor(plain, role: "User");

        var known = await ImportByIdAsync(client, type, someoneElses.ToString());
        var unknown = await ImportByIdAsync(client, type, Guid.NewGuid().ToString());
        var malformed = await ImportByIdAsync(client, type, "not-a-guid");

        // One answer for all three, and it is not the 404 that would say whether the id exists.
        known.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        unknown.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        malformed.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await CountAsync(type)).Should().Be(0);
        (await StoredAsync(someoneElses)).Should().NotBeNull("a refusal before the write leaves the file for its owner");
    }

    [Fact]
    public async Task A_service_principal_key_gets_the_preview_and_nothing_is_kept()
    {
        // The one caller that holds the capability and has no user id: a key bound to a service
        // principal carries principal_id and the capabilities of the principal's roles, and no UserId.
        var secret = await PrincipalKeyAsync(ImportCapabilities.AnalyzeSpreadsheets);
        var before = await AllKeptCountAsync();
        var client = _fixture.CreateClient();
        client.Timeout = TimeSpan.FromMinutes(3);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", secret);

        var body = await AnalyzeOkAsync(client, Csv(3));

        body.GetProperty("rowCount").GetInt32().Should().Be(4, "the key reached the handler and got its preview");
        IsNullOrAbsent(body, "sheetId").Should().BeTrue("the import loads a user, so such a caller could not use the id");
        (await AllKeptCountAsync()).Should().Be(before, "nothing is stored on behalf of a caller with no user");
    }

    [Fact]
    public void Only_a_caller_with_a_real_user_id_can_own_a_kept_sheet()
    {
        static System.Security.Claims.ClaimsPrincipal With(params string[] ids) => new(new System.Security.Claims.ClaimsIdentity(
            ids.Select(id => new System.Security.Claims.Claim("UserId", id)), "test"));
        var user = Guid.NewGuid();

        SheetKeeper.TryOwner(With(user.ToString()), out var owner).Should().BeTrue();
        owner.Should().Be(user);
        SheetKeeper.TryOwner(With(), out _).Should().BeFalse("a key bound to a service principal has no UserId claim");
        SheetKeeper.TryOwner(With(Guid.Empty.ToString()), out _).Should().BeFalse("an empty guid parses and still is nobody");
        SheetKeeper.TryOwner(With("not-a-guid"), out _).Should().BeFalse();
    }

    [Fact]
    public async Task A_long_file_name_keeps_its_extension_and_the_sheet_still_imports_by_id()
    {
        var client = ClientFor(await UserAsync(SystemRoles.SuperAdminRoleId));
        var type = await ContentTypeAsync();
        var name = new string('a', 300) + ".csv";

        var id = (await AnalyzeOkAsync(client, Csv(3), name)).GetProperty("sheetId").GetGuid();

        var stored = await StoredAsync(id);
        stored!.FileName.Should().HaveLength(255).And.EndWith(".csv", "the extension is what tells CSV from xlsx");
        var response = await ImportByIdAsync(client, type, id.ToString());
        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync(Ct));
        (await CountAsync(type)).Should().Be(3);
    }

    [Theory]
    [InlineData("a.csv", "a.csv")]
    [InlineData("noextension", "noextension")]
    public void A_short_name_is_kept_as_it_is(string name, string expected) =>
        SheetKeeper.BoundName(name).Should().Be(expected);

    [Fact]
    public void A_name_with_a_very_long_extension_is_cut_at_the_end_so_the_bound_holds()
    {
        var name = "a" + "." + new string('x', 400);

        SheetKeeper.BoundName(name).Should().HaveLength(255);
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
        // Kept under the default limits, imported after an operator lowered them. Past the inline
        // limit the sheet is the background import's, and its limit is Import:MaxSheetRows.
        var host = _fixture.WithSettings(new Dictionary<string, string?>
        {
            [ImportLimits.InlineRowsKey] = "2",
            [ImportLimits.MaxSheetRowsKey] = "3",
        });
        var user = await UserAsync(SystemRoles.SuperAdminRoleId);
        var type = await ContentTypeAsync();
        var id = (await AnalyzeOkAsync(ClientFor(user), Csv(6))).GetProperty("sheetId").GetGuid();

        var response = await ImportByIdAsync(ClientFor(user, host: host), type, id.ToString());

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await response.Content.ReadAsStringAsync(Ct)).Should().Contain(ImportLimits.MaxSheetRowsKey);
        (await CountAsync(type)).Should().Be(0);
        (await StoredAsync(id)).Should().NotBeNull("a refusal before the write leaves the file for the next try");
    }

    [Fact]
    public async Task A_kept_sheet_within_the_inline_limit_is_held_to_the_record_limit_when_it_is_imported()
    {
        var host = _fixture.WithSettings(new Dictionary<string, string?> { [ImportLimits.MaxRecordsKey] = "3" });
        var client = ClientFor(await UserAsync(SystemRoles.SuperAdminRoleId), host: host);
        var type = await ContentTypeAsync();
        var id = (await AnalyzeOkAsync(client, Csv(6))).GetProperty("sheetId").GetGuid();

        var response = await ImportByIdAsync(client, type, id.ToString(), dryRun: true);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest, "a dry run is never a background import, so the record limit holds");
        (await response.Content.ReadAsStringAsync(Ct)).Should().Contain(ImportLimits.MaxRecordsKey);
        (await CountAsync(type)).Should().Be(0);
        (await StoredAsync(id)).Should().NotBeNull();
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
    public async Task A_run_the_rows_refuse_rolls_the_claim_back_and_the_sheet_imports_on_the_next_try()
    {
        var client = ClientFor(await UserAsync(SystemRoles.SuperAdminRoleId));
        var type = await ContentTypeAsync();
        var id = (await AnalyzeOkAsync(client, Csv(10, blankTitleRow: 5))).GetProperty("sheetId").GetGuid();

        var refused = await ImportByIdAsync(client, type, id.ToString());

        refused.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await JsonAsync(refused)).GetProperty("errors").GetArrayLength().Should().Be(1, "the run started and the row was refused");
        (await CountAsync(type)).Should().Be(0);
        (await StoredAsync(id)).Should().NotBeNull("the claim was taken inside the batch, so the rollback gave the file back");

        var retry = await ImportByIdAsync(client, type, id.ToString(), continueOnError: true);

        retry.StatusCode.Should().Be(HttpStatusCode.OK, await retry.Content.ReadAsStringAsync(Ct));
        (await CountAsync(type)).Should().Be(9);
        (await StoredAsync(id)).Should().BeNull("the commit that wrote the rows took the file with it");
    }

    [Fact]
    public async Task Two_runs_at_once_on_the_same_id_import_it_once()
    {
        var client = ClientFor(await UserAsync(SystemRoles.SuperAdminRoleId));
        var type = await ContentTypeAsync();
        var id = (await AnalyzeOkAsync(client, Csv(300))).GetProperty("sheetId").GetGuid();

        var both = await Task.WhenAll(
            ImportByIdAsync(client, type, id.ToString()),
            ImportByIdAsync(client, type, id.ToString()));

        both.Select(r => r.StatusCode).Should().BeEquivalentTo(
            [HttpStatusCode.OK, HttpStatusCode.NotFound], "one run took the file and the other found nothing");
        (await CountAsync(type)).Should().Be(300, "the rows went in once, not twice");
        (await StoredAsync(id)).Should().BeNull();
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
    public async Task Analyze_still_answers_the_preview_when_keeping_the_file_fails()
    {
        // The only call to the clock in analyze's keep step, so the failure lands where the store would fail.
        var host = _fixture.WithWebHostBuilder(b => b.ConfigureServices(
            services => services.AddSingleton<TimeProvider>(new ThrowsInAnalyzeKeep())));
        var user = await UserAsync(SystemRoles.SuperAdminRoleId);
        var before = await KeptCountAsync(user);

        var body = await AnalyzeOkAsync(ClientFor(user, host: host), Csv(3));

        body.GetProperty("rowCount").GetInt32().Should().Be(4, "the preview is what the call is for");
        IsNullOrAbsent(body, "sheetId").Should().BeTrue("there is nothing to import by");
        (await KeptCountAsync(user)).Should().Be(before);
    }

    private sealed class ThrowsInAnalyzeKeep : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() =>
            new System.Diagnostics.StackTrace().ToString().Contains("Features.Analyze.Endpoint")
                ? throw new InvalidOperationException("the store is down")
                : base.GetUtcNow();
    }

    [Fact]
    public async Task With_keeping_switched_off_analyze_answers_the_preview_with_no_id_and_stores_nothing()
    {
        var host = _fixture.WithSettings(new Dictionary<string, string?> { [ImportLimits.KeepSheetsKey] = "false" });
        var user = await UserAsync(SystemRoles.SuperAdminRoleId);

        var body = await AnalyzeOkAsync(ClientFor(user, host: host), Csv(3));

        body.GetProperty("rowCount").GetInt32().Should().Be(4);
        IsNullOrAbsent(body, "sheetId").Should().BeTrue();
        IsNullOrAbsent(body, "sheetExpiresAt").Should().BeTrue();
        (await KeptCountAsync(user)).Should().Be(0);
    }

    [Fact]
    public void Keeping_is_on_unless_the_setting_says_false()
    {
        IConfiguration With(string? value) => new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { [ImportLimits.KeepSheetsKey] = value })
            .Build();

        ImportLimits.KeepSheets(With(null)).Should().BeTrue();
        ImportLimits.KeepSheets(With("true")).Should().BeTrue();
        ImportLimits.KeepSheets(With("false")).Should().BeFalse();
    }

    [Fact]
    public void The_tenant_limit_is_configurable_and_a_missing_or_bad_value_gives_the_default()
    {
        IConfiguration With(string? value) => new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { [ImportLimits.MaxStoredSheetsPerTenantKey] = value })
            .Build();

        ImportLimits.MaxStoredSheetsPerTenant(With(null)).Should().Be(ImportLimits.DefaultMaxStoredSheetsPerTenant);
        ImportLimits.MaxStoredSheetsPerTenant(With("-1")).Should().Be(ImportLimits.DefaultMaxStoredSheetsPerTenant);
        ImportLimits.MaxStoredSheetsPerTenant(With("7")).Should().Be(7);
    }

    [Fact]
    public async Task A_tenant_at_its_limit_gets_the_preview_with_no_id_and_another_tenant_is_not_affected()
    {
        var host = _fixture.WithSettings(new Dictionary<string, string?> { [ImportLimits.MaxStoredSheetsPerTenantKey] = "2" });
        var crowded = await TenantAsync();
        var quiet = await TenantAsync();
        var a = ClientFor(await UserAsync(SystemRoles.SuperAdminRoleId), tenant: crowded, host: host);
        var b = ClientFor(await UserAsync(SystemRoles.SuperAdminRoleId), tenant: crowded, host: host);
        var elsewhere = ClientFor(await UserAsync(SystemRoles.SuperAdminRoleId), tenant: quiet, host: host);

        var first = await AnalyzeOkAsync(a, Csv(2));
        var second = await AnalyzeOkAsync(b, Csv(2));
        var third = await AnalyzeOkAsync(a, Csv(2));
        var other = await AnalyzeOkAsync(elsewhere, Csv(2));

        first.GetProperty("sheetId").ValueKind.Should().Be(JsonValueKind.String);
        second.GetProperty("sheetId").ValueKind.Should().Be(JsonValueKind.String);
        third.GetProperty("rowCount").GetInt32().Should().Be(3, "the preview is still answered");
        IsNullOrAbsent(third, "sheetId").Should().BeTrue("the tenant holds two already");
        other.GetProperty("sheetId").ValueKind.Should().Be(JsonValueKind.String, "the limit is per tenant");
    }

    [Fact]
    public async Task Analyses_at_the_same_moment_cannot_take_a_tenant_past_its_limit()
    {
        var host = _fixture.WithSettings(new Dictionary<string, string?> { [ImportLimits.MaxStoredSheetsPerTenantKey] = "3" });
        var tenant = await TenantAsync();
        var clients = new List<HttpClient>();
        for (var i = 0; i < 4; i++)
            clients.Add(ClientFor(await UserAsync(SystemRoles.SuperAdminRoleId), tenant: tenant, host: host));

        await Task.WhenAll(Enumerable.Range(0, 12).Select(i => AnalyzeOkAsync(clients[i % 4], Csv(2))));

        await using var session = Store.QuerySession(tenant);
        (await session.Query<StoredSheet>().CountAsync(Ct)).Should().Be(3, "counting and storing is one step under the tenant's lock");
    }

    // ---- the byte budgets -------------------------------------------------------------------

    [Fact]
    public void The_byte_budgets_default_to_200_MB_and_1_GB_and_a_bad_value_fails_like_the_other_import_limits()
    {
        IConfiguration With(string key, string? value) => new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { [key] = value })
            .Build();

        ImportLimits.MaxStoredSheetBytesPerTenant(With(ImportLimits.MaxStoredSheetBytesPerTenantKey, null))
            .Should().Be(200L * 1024 * 1024);
        ImportLimits.MaxStoredSheetBytes(With(ImportLimits.MaxStoredSheetBytesKey, null)).Should().Be(1024L * 1024 * 1024);
        foreach (var unset in new[] { "", "0", "-5" })
        {
            ImportLimits.MaxStoredSheetBytesPerTenant(With(ImportLimits.MaxStoredSheetBytesPerTenantKey, unset))
                .Should().Be(ImportLimits.DefaultMaxStoredSheetBytesPerTenant, $"'{unset}' keeps the default");
            ImportLimits.MaxStoredSheetBytes(With(ImportLimits.MaxStoredSheetBytesKey, unset))
                .Should().Be(ImportLimits.DefaultMaxStoredSheetBytes, $"'{unset}' keeps the default");
        }

        ImportLimits.MaxStoredSheetBytesPerTenant(With(ImportLimits.MaxStoredSheetBytesPerTenantKey, "4096")).Should().Be(4096);
        ImportLimits.MaxStoredSheetBytes(With(ImportLimits.MaxStoredSheetBytesKey, "8192")).Should().Be(8192);

        // Malformed throws, as it does for Import:MaxUploadBytes and the count limits.
        var expected = Record.Exception(() => ImportLimits.MaxUploadBytes(With(ImportLimits.MaxUploadBytesKey, "lots")));
        expected.Should().NotBeNull();
        Record.Exception(() => ImportLimits.MaxStoredSheetBytesPerTenant(With(ImportLimits.MaxStoredSheetBytesPerTenantKey, "lots")))
            .Should().BeOfType(expected!.GetType());
        Record.Exception(() => ImportLimits.MaxStoredSheetBytes(With(ImportLimits.MaxStoredSheetBytesKey, "lots")))
            .Should().BeOfType(expected.GetType());
    }

    [Fact]
    public async Task A_malformed_byte_budget_costs_the_id_and_not_the_preview_like_the_count_limits()
    {
        var host = _fixture.WithSettings(new Dictionary<string, string?> { [ImportLimits.MaxStoredSheetBytesKey] = "lots" });
        var client = ClientFor(await UserAsync(SystemRoles.SuperAdminRoleId), host: host);

        var body = await AnalyzeOkAsync(client, Csv(2));

        body.GetProperty("rowCount").GetInt32().Should().Be(3);
        IsNullOrAbsent(body, "sheetId").Should().BeTrue("the setting could not be read, so nothing is kept");
    }

    [Fact]
    public async Task A_kept_sheet_records_its_size_and_a_normal_analyze_still_keeps_it_with_the_default_budgets()
    {
        var tenant = await TenantAsync();
        var client = ClientFor(await UserAsync(SystemRoles.SuperAdminRoleId), tenant: tenant);
        var csv = Csv(3);

        var body = await AnalyzeOkAsync(client, csv);

        var stored = await StoredAsync(body.GetProperty("sheetId").GetGuid(), tenant);
        stored.Should().NotBeNull();
        stored!.SizeBytes.Should().Be(Encoding.UTF8.GetByteCount(csv)).And.Be(stored.Content.Length);
    }

    [Fact]
    public async Task A_tenant_past_its_byte_budget_gets_the_preview_with_no_id_loses_no_sheet_and_another_tenant_is_not_affected()
    {
        var size = Encoding.UTF8.GetByteCount(Csv(2));
        var host = _fixture.WithSettings(new Dictionary<string, string?>
        {
            [ImportLimits.MaxStoredSheetBytesPerTenantKey] = (size * 2 + size / 2).ToString(),
        });
        var crowded = await TenantAsync();
        var quiet = await TenantAsync();
        var a = ClientFor(await UserAsync(SystemRoles.SuperAdminRoleId), tenant: crowded, host: host);
        var b = ClientFor(await UserAsync(SystemRoles.SuperAdminRoleId), tenant: crowded, host: host);
        var elsewhere = ClientFor(await UserAsync(SystemRoles.SuperAdminRoleId), tenant: quiet, host: host);

        var first = await AnalyzeOkAsync(a, Csv(2));
        var second = await AnalyzeOkAsync(b, Csv(2));
        var third = await AnalyzeOkAsync(a, Csv(2));
        var other = await AnalyzeOkAsync(elsewhere, Csv(2));

        first.GetProperty("sheetId").ValueKind.Should().Be(JsonValueKind.String);
        second.GetProperty("sheetId").ValueKind.Should().Be(JsonValueKind.String);
        third.GetProperty("rowCount").GetInt32().Should().Be(3, "the preview is still answered");
        IsNullOrAbsent(third, "sheetId").Should().BeTrue("a third would take the tenant past its bytes");
        other.GetProperty("sheetId").ValueKind.Should().Be(JsonValueKind.String, "the budget is per tenant");
        (await StoredAsync(first.GetProperty("sheetId").GetGuid(), crowded)).Should().NotBeNull("a refusal evicts nothing");
        (await StoredAsync(second.GetProperty("sheetId").GetGuid(), crowded)).Should().NotBeNull();
    }

    [Fact]
    public async Task Analyses_at_the_same_moment_cannot_take_a_tenant_past_its_byte_budget()
    {
        var size = Encoding.UTF8.GetByteCount(Csv(2));
        var host = _fixture.WithSettings(new Dictionary<string, string?>
        {
            [ImportLimits.MaxStoredSheetBytesPerTenantKey] = (size * 3 + size / 2).ToString(),
        });
        var tenant = await TenantAsync();
        var clients = new List<HttpClient>();
        for (var i = 0; i < 4; i++)
            clients.Add(ClientFor(await UserAsync(SystemRoles.SuperAdminRoleId), tenant: tenant, host: host));

        await Task.WhenAll(Enumerable.Range(0, 12).Select(i => AnalyzeOkAsync(clients[i % 4], Csv(2))));

        await using var session = Store.QuerySession(tenant);
        (await session.Query<StoredSheet>().CountAsync(Ct)).Should().Be(3, "the bytes are summed and the sheet stored under the tenant's lock");
    }

    [Fact]
    public async Task A_sheet_that_expired_no_longer_counts_toward_the_budget()
    {
        var tenant = await TenantAsync();
        var owner = Guid.NewGuid();
        var now = DateTimeOffset.UtcNow;
        var budget = new SheetBudget(150, long.MaxValue, Defaults);

        var first = await KeepWithAsync(tenant, owner, new byte[100], budget, now);
        var crowded = await KeepWithAsync(tenant, owner, new byte[100], budget, now);
        var later = await KeepWithAsync(tenant, owner, new byte[100], budget, now + SheetKeeper.Lifetime + TimeSpan.FromHours(1));

        first.Should().NotBeNull();
        crowded.Should().BeNull("100 and 100 pass 150");
        later.Should().NotBeNull("the first expired, so only the new sheet is held");
    }

    [Fact]
    public async Task A_kept_sheet_has_its_size_and_expiry_in_columns_the_budget_reads()
    {
        var tenant = await TenantAsync();
        var owner = Guid.NewGuid();
        var now = DateTimeOffset.UtcNow;

        var kept = await KeepWithAsync(tenant, owner, new byte[123], new SheetBudget(long.MaxValue, long.MaxValue, Defaults), now);

        await using var session = Store.QuerySession(tenant);
        var rows = await session.QueryAsync<long>(
            $"select size_bytes from {Store.Options.DatabaseSchemaName}.mt_doc_import_stored_sheets "
          + "where tenant_id = ? and id = ? and expires_at is not null",
            Ct, tenant, kept!.Id);
        rows.Should().Equal(123L);
    }

    [Fact]
    public async Task A_sheet_with_no_recorded_size_counts_for_nothing_until_it_expires()
    {
        var tenant = await TenantAsync();
        var owner = Guid.NewGuid();
        var budget = new SheetBudget(150, long.MaxValue, Defaults);
        await using (var session = Store.LightweightSession(tenant))
        {
            session.Store(new StoredSheet
            {
                Id = Guid.NewGuid(), OwnerUserId = owner, FileName = "old.csv", Content = new byte[100],
                CreatedAt = DateTimeOffset.UtcNow, ExpiresAt = DateTimeOffset.UtcNow.AddHours(1),
            });
            await session.SaveChangesAsync(Ct);
        }

        (await KeepWithAsync(tenant, owner, new byte[100], budget, DateTimeOffset.UtcNow)).Should().NotBeNull(
            "a sheet kept before sizes were recorded has 0 in its column");
    }

    [Fact]
    public async Task A_sheet_a_job_holds_counts_toward_the_budget_and_is_never_evicted_to_make_room()
    {
        var tenant = await TenantAsync();
        var owner = Guid.NewGuid();
        var now = DateTimeOffset.UtcNow;
        var budget = new SheetBudget(150, long.MaxValue, Defaults);
        var held = (await KeepWithAsync(tenant, owner, new byte[100], budget, now))!.Id;
        await using (var session = Store.LightweightSession(tenant))
        {
            var jobId = Guid.NewGuid();
            session.Store(new ImportJob { Id = jobId, OwnerUserId = owner, SheetId = held });
            (await SheetKeeper.AttachAsync(session, held, jobId, Ct)).Should().BeTrue();
            await session.SaveChangesAsync(Ct);
        }

        var refused = await KeepWithAsync(tenant, owner, new byte[100], budget, now.AddMinutes(1));

        refused.Should().BeNull("the job's sheet still takes its bytes");
        (await StoredAsync(held, tenant)).Should().NotBeNull("the budget refuses and does not evict");
    }

    [Fact]
    public async Task The_deployment_budget_applies_across_tenants()
    {
        var now = DateTimeOffset.UtcNow;
        var budget = new SheetBudget(
            ImportLimits.DefaultMaxStoredSheetBytesPerTenant, await HeldEverywhereAsync(now) + 1_500_000, Defaults);
        var first = await TenantAsync();
        var second = await TenantAsync();

        var kept = await KeepWithAsync(first, Guid.NewGuid(), new byte[1_000_000], budget, now);
        var refused = await KeepWithAsync(second, Guid.NewGuid(), new byte[1_000_000], budget, now);
        var small = await KeepWithAsync(second, Guid.NewGuid(), new byte[10], budget, now);

        kept.Should().NotBeNull();
        refused.Should().BeNull("the other tenant's megabyte counts, though this tenant holds nothing");
        small.Should().NotBeNull("a sheet that fits is still kept, so the refusal was the budget and not the tenant");
    }

    /// <summary>
    /// Against a database that really enforces the tenant filter: a role that is not a superuser owns
    /// it, so a session for one tenant sees no other tenant's rows. The sum of the other tenants has to
    /// cross that on the connection that holds the lock, and put the tenant back for the insert.
    /// </summary>
    [Fact]
    public async Task The_deployment_budget_counts_the_other_tenants_when_the_database_enforces_the_tenant_filter()
    {
        var host = await EnforcedHostAsync(Ct);
        var store = host.Services.GetRequiredService<IDocumentStore>();
        var now = DateTimeOffset.UtcNow;
        var budget = new SheetBudget(long.MaxValue, 2_500, host.Services.GetRequiredService<IConfiguration>());
        var first = await RegisterAsync(store);
        var second = await RegisterAsync(store);
        var third = await RegisterAsync(store);

        var a = await KeepWithAsync(store, first, Guid.NewGuid(), new byte[1_000], budget, now);
        var b = await KeepWithAsync(store, second, Guid.NewGuid(), new byte[1_000], budget, now);
        await using (var own = store.QuerySession(third))
        {
            (await own.Query<StoredSheet>().CountAsync(Ct)).Should().Be(0);
        }

        // The environment guard: the third tenant's session cannot see the other two's sheets, so
        // only a sum that crosses to them can refuse what follows.
        await using (var elsewhere = store.QuerySession(first))
        {
            (await elsewhere.Query<StoredSheet>().CountAsync(Ct)).Should().Be(1, "the policy shows the first tenant its own sheet and nothing more");
        }

        var refused = await KeepWithAsync(store, third, Guid.NewGuid(), new byte[1_000], budget, now);
        var fits = await KeepWithAsync(store, third, Guid.NewGuid(), new byte[400], budget, now);

        a.Should().NotBeNull();
        b.Should().NotBeNull("1000 and 1000 are within 2500");
        refused.Should().BeNull("the other two tenants hold 2000, and 2000 and 1000 pass 2500, though this tenant holds nothing");
        fits.Should().NotBeNull("2000 and 400 are within 2500, so the budget refuses only what passes it");
        await using var check = store.QuerySession(third);
        var owner = await check.QueryAsync<string>(
            $"select tenant_id from {store.Options.DatabaseSchemaName}.mt_doc_import_stored_sheets where id = ?", Ct, fits!.Id);
        owner.Should().Equal(new[] { third }, "the setting was put back for the insert, or the policy would have refused the row");
    }

    [Fact]
    public async Task Evicting_the_owners_oldest_sheet_skips_one_that_is_locked_and_does_not_wait_for_it()
    {
        var tenant = await TenantAsync();
        var owner = Guid.NewGuid();
        var now = DateTimeOffset.UtcNow;
        var budget = new SheetBudget(long.MaxValue, long.MaxValue, Defaults) { LockWait = TimeSpan.FromSeconds(3) };
        var oldest = (await SheetKeeper.KeepAsync(Store, tenant, owner, "old.csv", new byte[10], 1, 100, budget, now, Ct))!.Id;

        // A sheet an inline import is claiming: its row is locked until that transaction ends.
        await using var other = new NpgsqlConnection(_fixture.ConnectionString);
        await other.OpenAsync(Ct);
        await using var claiming = await other.BeginTransactionAsync(Ct);
        await using (var lockRow = new NpgsqlCommand(
            $"select 1 from {Store.Options.DatabaseSchemaName}.mt_doc_import_stored_sheets where tenant_id = @tenant and id = @id for update",
            other, claiming))
        {
            lockRow.Parameters.AddWithValue("tenant", tenant);
            lockRow.Parameters.AddWithValue("id", oldest);
            await lockRow.ExecuteNonQueryAsync(Ct);
        }

        var stopwatch = System.Diagnostics.Stopwatch.StartNew();
        var next = await SheetKeeper.KeepAsync(Store, tenant, owner, "new.csv", new byte[10], 1, 100, budget, now.AddMinutes(1), Ct);

        next.Should().NotBeNull("the busy sheet is skipped and the keep goes on");
        stopwatch.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(3), "the eviction did not wait for the row lock");
        (await StoredAsync(oldest, tenant)).Should().NotBeNull("a sheet that was locked is not evicted");
        await claiming.RollbackAsync(Ct);
    }

    [Fact]
    public async Task The_sweep_removes_a_sheet_whose_expiry_column_is_empty_once_its_document_says_it_expired()
    {
        var tenant = await TenantAsync();
        var owner = Guid.NewGuid();
        var expired = await KeepDirectAsync(owner, new byte[5], "gone.csv", tenant, DateTimeOffset.UtcNow.AddHours(-1));
        var live = await KeepDirectAsync(owner, new byte[5], "stays.csv", tenant, DateTimeOffset.UtcNow.AddHours(5));
        await using (var session = Store.LightweightSession(tenant))
        {
            // A table altered where the migration could not fill the column in.
            await session.QueryAsync<int>(
                $"with cleared as (update {Store.Options.DatabaseSchemaName}.mt_doc_import_stored_sheets set expires_at = null "
              + "where tenant_id = ? returning 1) select count(*)::int from cleared", Ct, tenant);
        }

        await using (var session = Store.LightweightSession(tenant))
        {
            (await StoredSweepAsync(session)).Should().Be(1);
        }

        (await StoredAsync(expired, tenant)).Should().BeNull("the document says it expired, whatever the column says");
        (await StoredAsync(live, tenant)).Should().NotBeNull("its document says it has hours left");
    }

    private static Task<int> StoredSweepAsync(IDocumentSession session) =>
        StoredSheetSweepService.SweepTenantAsync(session, DateTimeOffset.UtcNow, Ct);

    [Fact]
    public async Task A_tenant_with_no_registry_entry_keeps_nothing_when_the_database_enforces_the_tenant_filter()
    {
        var host = await EnforcedHostAsync(Ct);
        var store = host.Services.GetRequiredService<IDocumentStore>();
        var budget = new SheetBudget(long.MaxValue, long.MaxValue, host.Services.GetRequiredService<IConfiguration>());
        var unregistered = TestNames.Slug("nobody");
        var log = new ListLogger();

        var refused = await SheetKeeper.KeepAsync(
            store, unregistered, Guid.NewGuid(), "rows.csv", new byte[10], 10, 100, budget, DateTimeOffset.UtcNow, Ct, log);
        var registered = await SheetKeeper.KeepAsync(
            store, await RegisterAsync(store), Guid.NewGuid(), "rows.csv", new byte[10], 10, 100, budget, DateTimeOffset.UtcNow, Ct, log);
        var defaultTenant = await SheetKeeper.KeepAsync(
            store, JasperFx.StorageConstants.DefaultTenantId, Guid.NewGuid(), "rows.csv", new byte[10], 10, 100, budget, DateTimeOffset.UtcNow, Ct, log);

        refused.Should().BeNull("the deployment total could never count its sheets");
        registered.Should().NotBeNull();
        defaultTenant.Should().NotBeNull("the default partition counts as registered");
        log.Entries.Should().ContainSingle().Which.Level.Should().Be(Microsoft.Extensions.Logging.LogLevel.Information);
        await using var read = store.QuerySession(unregistered);
        (await read.Query<StoredSheet>().CountAsync(Ct)).Should().Be(0);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_keep_that_waits_too_long_for_a_lock_gives_up_with_no_sheet_and_logs_at_information(bool deploymentLock)
    {
        var tenant = await TenantAsync();
        var owner = Guid.NewGuid();
        var now = DateTimeOffset.UtcNow;
        var budget = new SheetBudget(ImportLimits.DefaultMaxStoredSheetBytesPerTenant, long.MaxValue, Defaults)
        {
            LockWait = TimeSpan.FromMilliseconds(300),
        };
        var log = new ListLogger();

        // Another transaction holds the lock the way a slow keep would.
        await using var holder = new NpgsqlConnection(_fixture.ConnectionString);
        await holder.OpenAsync(Ct);
        await using var held = await holder.BeginTransactionAsync(Ct);
        await using (var hold = new NpgsqlCommand("select pg_advisory_xact_lock(hashtextextended(@key, 0))", holder, held))
        {
            hold.Parameters.AddWithValue("key", deploymentLock ? SheetKeeper.DeploymentLockKey : $"import-sheets:{tenant}");
            await hold.ExecuteNonQueryAsync(Ct);
        }

        // The holder lets go on its own after a bound, so a keep that waits without the timeout comes
        // back as a failed assertion in seconds and not as a hung test.
        using var release = new CancellationTokenSource();
        var releaser = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(10), release.Token);
            }
            catch (OperationCanceledException)
            {
                // Released by the test.
            }

            await held.CommitAsync(CancellationToken.None);
        }, CancellationToken.None);

        var stopwatch = System.Diagnostics.Stopwatch.StartNew();
        var refused = await SheetKeeper.KeepAsync(
            Store, tenant, owner, "rows.csv", new byte[10], 10, 100, budget, now, Ct, log);

        stopwatch.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(8), "the keep gave up at its own timeout and did not wait for the holder");
        refused.Should().BeNull();
        log.Entries.Should().ContainSingle().Which.Level.Should().Be(Microsoft.Extensions.Logging.LogLevel.Information);
        await using (var read = Store.QuerySession(tenant))
            (await read.Query<StoredSheet>().CountAsync(Ct)).Should().Be(0, "nothing was stored");

        release.Cancel();
        await releaser;
        var kept = await SheetKeeper.KeepAsync(Store, tenant, owner, "rows.csv", new byte[10], 10, 100, budget, now, Ct, log);
        kept.Should().NotBeNull("it was the lock and nothing else that refused it");
    }

    private sealed class ListLogger : Microsoft.Extensions.Logging.ILogger
    {
        public List<(Microsoft.Extensions.Logging.LogLevel Level, string Message)> Entries { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(Microsoft.Extensions.Logging.LogLevel logLevel) => true;

        public void Log<TState>(
            Microsoft.Extensions.Logging.LogLevel logLevel, Microsoft.Extensions.Logging.EventId eventId,
            TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            Entries.Add((logLevel, formatter(state, exception)));
    }

    [Fact]
    public async Task Keeps_at_the_same_moment_in_different_tenants_cannot_take_the_deployment_past_its_budget()
    {
        var now = DateTimeOffset.UtcNow;
        var budget = new SheetBudget(
            ImportLimits.DefaultMaxStoredSheetBytesPerTenant, await HeldEverywhereAsync(now) + 2_500_000, Defaults);
        var tenants = new[] { await TenantAsync(), await TenantAsync(), await TenantAsync() };

        var results = await Task.WhenAll(Enumerable.Range(0, 6).Select(i =>
            KeepWithAsync(tenants[i % 3], Guid.NewGuid(), new byte[1_000_000], budget, now)));

        results.Count(r => r is not null).Should().Be(2, "the sum and the insert are one step under the deployment's lock");
    }

    [Fact]
    public async Task Analyses_at_the_same_moment_leave_a_user_with_no_more_than_their_limit()
    {
        var tenant = await TenantAsync();
        var user = await UserAsync(SystemRoles.SuperAdminRoleId);
        var client = ClientFor(user, tenant: tenant);

        await Task.WhenAll(Enumerable.Range(0, ImportLimits.DefaultMaxStoredSheets + 5).Select(_ => AnalyzeOkAsync(client, Csv(2))));

        await using var session = Store.QuerySession(tenant);
        (await session.Query<StoredSheet>().CountAsync(s => s.OwnerUserId == user, Ct))
            .Should().Be(ImportLimits.DefaultMaxStoredSheets);
    }

    [Fact]
    public async Task The_sweep_removes_more_than_one_batch_of_expired_sheets_and_leaves_the_live_ones()
    {
        var tenant = await TenantAsync();
        var owner = Guid.NewGuid();
        var clock = new FakeTimeProvider(DateTimeOffset.UtcNow);
        await using (var session = Store.LightweightSession(tenant))
        {
            for (var i = 0; i < 450; i++)
                session.Store(new StoredSheet
                {
                    Id = Guid.NewGuid(), OwnerUserId = owner, FileName = "a.csv", Content = [1],
                    CreatedAt = clock.GetUtcNow().AddHours(-30), ExpiresAt = clock.GetUtcNow().AddHours(-6),
                });
            session.Store(new StoredSheet
            {
                Id = Guid.NewGuid(), OwnerUserId = owner, FileName = "b.csv", Content = [1],
                CreatedAt = clock.GetUtcNow(), ExpiresAt = clock.GetUtcNow().AddHours(1),
            });
            await session.SaveChangesAsync(Ct);
        }

        var removed = await StoredSheetSweepService.SweepAllTenantsAsync(
            Store, _fixture.Services.GetRequiredService<IConfiguration>(), clock.GetUtcNow(), Ct);

        removed.Should().BeGreaterThanOrEqualTo(450);
        await using var check = Store.QuerySession(tenant);
        (await check.Query<StoredSheet>().CountAsync(Ct)).Should().Be(1, "only the one that has not expired is left");
    }

    [Fact]
    public async Task A_tenant_that_fails_to_sweep_does_not_stop_the_tenants_after_it()
    {
        var clock = new FakeTimeProvider(DateTimeOffset.UtcNow);
        var owner = Guid.NewGuid();
        var broken = await TenantAsync();
        var fine = await TenantAsync();
        var bytes = Encoding.UTF8.GetBytes(Csv(2));
        await KeepAtAsync(broken, owner, bytes, clock.GetUtcNow());
        var kept = await KeepAtAsync(fine, owner, bytes, clock.GetUtcNow());
        clock.Advance(SheetKeeper.Lifetime + TimeSpan.FromMinutes(1));
        var errors = new List<string>();

        var removed = await StoredSheetSweepService.SweepAllTenantsAsync(
            Store, _fixture.Services.GetRequiredService<IConfiguration>(), clock.GetUtcNow(), Ct,
            new CollectingLogger(errors),
            async tenantId =>
            {
                if (tenantId == broken)
                    throw new InvalidOperationException("this tenant cannot be swept");

                await using var session = Store.LightweightSession(tenantId);
                return await StoredSheetSweepService.SweepTenantAsync(session, clock.GetUtcNow(), Ct);
            });

        removed.Should().BeGreaterThanOrEqualTo(1);
        (await StoredAsync(kept, fine)).Should().BeNull("the tenant after the failing one was still swept");
        errors.Should().ContainSingle(e => e.Contains(broken));
    }

    private sealed class CollectingLogger(List<string> errors) : Microsoft.Extensions.Logging.ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(Microsoft.Extensions.Logging.LogLevel logLevel) => true;

        public void Log<TState>(
            Microsoft.Extensions.Logging.LogLevel logLevel, Microsoft.Extensions.Logging.EventId eventId,
            TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (logLevel == Microsoft.Extensions.Logging.LogLevel.Error)
                errors.Add(formatter(state, exception));
        }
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

    private static async Task<JsonElement> AnalyzeOkAsync(HttpClient client, string csv, string fileName = "rows.csv")
    {
        using var form = new MultipartFormDataContent();
        var file = new ByteArrayContent(Encoding.UTF8.GetBytes(csv));
        file.Headers.ContentType = new MediaTypeHeaderValue("text/csv");
        form.Add(file, "file", fileName);

        var response = await client.PostAsync("/api/import/analyze", form, Ct);

        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync(Ct));
        return await JsonAsync(response);
    }

    private static Task<HttpResponseMessage> ImportByIdAsync(
        HttpClient client, string type, string sheetId, bool dryRun = false, string mapping = "{\"Title\":0,\"Body\":1}",
        bool continueOnError = false)
    {
        var form = new MultipartFormDataContent
        {
            { new StringContent(type), "contentType" },
            { new StringContent(sheetId), "sheetId" },
            { new StringContent("0"), "headerRow" },
            { new StringContent(mapping), "mapping" },
            { new StringContent(dryRun ? "true" : "false"), "dryRun" },
            { new StringContent(continueOnError ? "true" : "false"), "continueOnError" },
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

    private async Task<int> AllKeptCountAsync()
    {
        await using var session = Store.QuerySession();
        return await session.Query<StoredSheet>().CountAsync(Ct);
    }

    /// <summary>A full key bound to a service principal whose role carries <paramref name="capability"/>, as production makes one.</summary>
    private async Task<string> PrincipalKeyAsync(string capability)
    {
        var secret = "bcms_" + Guid.NewGuid().ToString("N");
        await using var session = Store.LightweightSession();
        var role = new Role
        {
            Id = Guid.NewGuid(), Name = $"sheetkey_{Guid.NewGuid():N}", SystemCapabilities = [capability],
        };
        var principal = new ServicePrincipal { Name = "p" + Guid.NewGuid().ToString("n")[..8], RoleIds = [role.Id] };
        session.Store(role);
        session.Store(principal);
        session.Store(new ApiKey
        {
            Id = Guid.NewGuid(),
            Name = "sheets",
            KeyHash = barakoCMS.Infrastructure.Auth.ApiKeyService.Hash(secret),
            Prefix = secret[..12],
            UserId = Guid.NewGuid(),
            ServicePrincipalId = principal.Id,
            TenantSlug = Tenant.DefaultSlug,
            // The scope that lets a key reach a capability gated route. The role still decides.
            Scopes = [$"cap:{capability}"],
        });
        await session.SaveChangesAsync(Ct);
        return secret;
    }

    private async Task<int> KeptCountAsync(Guid owner)
    {
        await using var session = Store.QuerySession();
        return await session.Query<StoredSheet>().CountAsync(s => s.OwnerUserId == owner, Ct);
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
            SizeBytes = content.Length,
            CreatedAt = DateTimeOffset.UtcNow,
            ExpiresAt = expiresAt ?? DateTimeOffset.UtcNow.AddHours(24),
        });
        await session.SaveChangesAsync(Ct);
        return id;
    }

    private static readonly SemaphoreSlim EnforcedGate = new(1, 1);

    /// <summary>One host on an enforcing database for the class, built on first use.</summary>
    private static WebApplication? _enforcedHost;

    private async Task<WebApplication> EnforcedHostAsync(CancellationToken ct)
    {
        await EnforcedGate.WaitAsync(ct);
        try
        {
            return _enforcedHost ??= await EnforcedDatabaseHost.BuildAsync(
                _fixture.ConnectionString, ct, modules =>
                {
                    modules.Discover = false;
                    modules.Add(new ImportModule());
                });
        }
        finally
        {
            EnforcedGate.Release();
        }
    }

    private static async Task<string> RegisterAsync(IDocumentStore store)
    {
        var slug = TestNames.Slug("budget");
        await using var session = store.LightweightSession();
        session.Store(new Tenant { Id = Guid.NewGuid(), Slug = slug, Name = slug });
        await session.SaveChangesAsync(Ct);
        return slug;
    }

    private static Task<StoredSheet?> KeepWithAsync(
        IDocumentStore store, string tenant, Guid owner, byte[] content, SheetBudget budget, DateTimeOffset now) =>
        SheetKeeper.KeepAsync(
            store, tenant, owner, "rows.csv", content, ImportLimits.DefaultMaxStoredSheets,
            ImportLimits.DefaultMaxStoredSheetsPerTenant, budget, now, Ct);

    private Task<StoredSheet?> KeepWithAsync(string tenant, Guid owner, byte[] content, SheetBudget budget, DateTimeOffset now) =>
        KeepWithAsync(Store, tenant, owner, content, budget, now);

    /// <summary>
    /// What every tenant holds now, as the budget measures it. The deployment tests set their limit a
    /// little above this, because other classes keep sheets in the same database while they run, and
    /// what they keep is a few bytes against the megabytes the tests use.
    /// </summary>
    private async Task<long> HeldEverywhereAsync(DateTimeOffset now)
    {
        await using var session = Store.QuerySession();
        var total = await session.QueryAsync<long>(
            "select coalesce(sum(size_bytes), 0)::bigint "
          + $"from {Store.Options.DatabaseSchemaName}.mt_doc_import_stored_sheets where expires_at > ?",
            Ct, now);
        return total.Single();
    }

    private async Task<Guid> KeepAtAsync(string? tenant, Guid owner, byte[] content, DateTimeOffset now)
    {
        return (await SheetKeeper.KeepAsync(
            Store, tenant ?? JasperFx.StorageConstants.DefaultTenantId, owner, "rows.csv", content,
            ImportLimits.DefaultMaxStoredSheets, ImportLimits.DefaultMaxStoredSheetsPerTenant,
            SheetBudget.From(Defaults), now, Ct))!.Id;
    }
}
