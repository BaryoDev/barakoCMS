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
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace BarakoCMS.Tests;

/// <summary>
/// An import by sheet id above the inline row limit runs in the background, in batches that each
/// commit on their own, and the job reports how far it got.
/// </summary>
/// <remarks>
/// The tests that need the queue go through HTTP and wait for the job a worker picks up. The ones
/// about resuming, the lock and the starter's rights call the runner directly and queue nothing, so
/// no worker runs beside them.
/// </remarks>
[Collection("IntegrationSerial")]
public class ImportBackgroundTests
{
    private const string DefaultTenant = "*DEFAULT*";
    private const string Mapping = "{\"Title\":0,\"Body\":1}";

    private readonly IntegrationTestFixture _fixture;

    public ImportBackgroundTests(IntegrationTestFixture fixture) => _fixture = fixture;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private IDocumentStore Store => _fixture.Services.GetRequiredService<IDocumentStore>();

    // ---- starting a job ---------------------------------------------------------------------

    [Fact]
    public async Task A_sheet_over_the_inline_limit_answers_202_and_every_row_is_created_by_the_job()
    {
        var user = await UserAsync(SystemRoles.SuperAdminRoleId);
        var client = ClientFor(user);
        var type = await ContentTypeAsync();
        var sheetId = (await AnalyzeOkAsync(client, Csv(1_200))).GetProperty("sheetId").GetGuid();

        var response = await ImportByIdAsync(client, type, sheetId.ToString());

        response.StatusCode.Should().Be(HttpStatusCode.Accepted, await response.Content.ReadAsStringAsync(Ct));
        var accepted = await JsonAsync(response);
        var jobId = accepted.GetProperty("jobId").GetGuid();
        jobId.Should().NotBe(Guid.Empty).And.NotBe(sheetId);
        accepted.GetProperty("dataRows").GetInt32().Should().Be(1_200);
        accepted.GetProperty("created").GetInt32().Should().Be(0, "nothing is written inside the request");
        response.Headers.Location!.OriginalString.Should().Be($"/api/import/jobs/{jobId}");
        accepted.GetProperty("statusUrl").GetString().Should().Be($"/api/import/jobs/{jobId}");

        var done = await UntilFinishedAsync(client, jobId);

        done.GetProperty("state").GetString().Should().Be("Completed");
        done.GetProperty("created").GetInt32().Should().Be(1_200);
        done.GetProperty("failed").GetInt32().Should().Be(0);
        done.GetProperty("rowsDone").GetInt32().Should().Be(1_200);
        done.GetProperty("dataRows").GetInt32().Should().Be(1_200);
        done.GetProperty("errors").GetArrayLength().Should().Be(0);
        done.GetProperty("finishedAt").GetDateTimeOffset().Should().BeAfter(done.GetProperty("startedAt").GetDateTimeOffset());
        var titles = await TitlesAsync(type);
        titles.Should().HaveCount(1_200);
        titles.Should().OnlyHaveUniqueItems();
        (await StoredAsync(sheetId)).Should().BeNull("the sheet is deleted when the job finishes");
    }

    [Fact]
    public async Task The_inline_row_limit_is_a_setting_and_a_dry_run_never_goes_to_the_background()
    {
        var host = _fixture.WithSettings(new Dictionary<string, string?> { [ImportLimits.InlineRowsKey] = "2" });
        var user = await UserAsync(SystemRoles.SuperAdminRoleId);
        var client = ClientFor(user, host: host);
        var type = await ContentTypeAsync();
        var sheetId = (await AnalyzeOkAsync(client, Csv(5))).GetProperty("sheetId").GetGuid();

        var dry = await ImportByIdAsync(client, type, sheetId.ToString(), dryRun: true);
        var real = await ImportByIdAsync(client, type, sheetId.ToString());

        dry.StatusCode.Should().Be(HttpStatusCode.OK, "a dry run answers with the counts, and needs no job");
        (await JsonAsync(dry)).GetProperty("created").GetInt32().Should().Be(5);
        real.StatusCode.Should().Be(HttpStatusCode.Accepted, "five rows are over the limit of two");
        await UntilFinishedAsync(client, (await JsonAsync(real)).GetProperty("jobId").GetGuid());
        (await CountAsync(type)).Should().Be(5);
    }

    [Fact]
    public async Task A_caller_without_create_permission_gets_403_and_the_sheet_and_the_job_table_are_untouched()
    {
        var owner = await UserAsync(SystemRoles.UserRoleId);
        var type = await ContentTypeAsync();
        var sheetId = await KeepDirectAsync(owner, Csv(1_200));

        var response = await ImportByIdAsync(ClientFor(owner, role: "User"), type, sheetId.ToString());

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await StoredAsync(sheetId))!.JobId.Should().BeNull("a refused request takes nothing");
        (await JobsOfAsync(owner)).Should().BeEmpty();
        (await CountAsync(type)).Should().Be(0);
    }

    [Fact]
    public async Task Two_requests_on_the_same_sheet_start_one_job_and_the_rows_go_in_once()
    {
        var client = ClientFor(await UserAsync(SystemRoles.SuperAdminRoleId));
        var type = await ContentTypeAsync();
        var sheetId = (await AnalyzeOkAsync(client, Csv(1_200))).GetProperty("sheetId").GetGuid();

        var both = await Task.WhenAll(
            ImportByIdAsync(client, type, sheetId.ToString()),
            ImportByIdAsync(client, type, sheetId.ToString()));

        both.Select(r => r.StatusCode).Should().BeEquivalentTo(
            [HttpStatusCode.Accepted, HttpStatusCode.NotFound], "one request took the sheet and the other found it taken");
        var started = both.Single(r => r.StatusCode == HttpStatusCode.Accepted);
        await UntilFinishedAsync(client, (await JsonAsync(started)).GetProperty("jobId").GetGuid());
        (await CountAsync(type)).Should().Be(1_200, "the rows went in once, not twice");
    }

    // ---- the row limit at analyze -----------------------------------------------------------

    [Fact]
    public async Task A_sheet_of_50001_rows_is_refused_at_analyze_naming_the_limit_and_one_of_50000_is_kept()
    {
        var user = await UserAsync(SystemRoles.SuperAdminRoleId);
        var client = ClientFor(user);
        var before = await KeptCountAsync(user);

        var refused = await AnalyzeAsync(client, Csv(50_000));
        var accepted = await AnalyzeAsync(client, Csv(49_999));

        refused.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        var message = await refused.Content.ReadAsStringAsync(Ct);
        message.Should().Contain("50000").And.Contain(ImportLimits.MaxSheetRowsKey);
        accepted.StatusCode.Should().Be(HttpStatusCode.OK, await accepted.Content.ReadAsStringAsync(Ct));
        (await JsonAsync(accepted)).GetProperty("rowCount").GetInt32().Should().Be(50_000);
        (await KeptCountAsync(user)).Should().Be(before + 1, "only the sheet that was accepted is kept");
    }

    [Fact]
    public async Task The_analyze_row_limit_is_a_setting_and_blank_rows_under_the_data_do_not_count()
    {
        var host = _fixture.WithSettings(new Dictionary<string, string?> { [ImportLimits.MaxSheetRowsKey] = "10" });
        var client = ClientFor(await UserAsync(SystemRoles.SuperAdminRoleId), host: host);

        var refused = await AnalyzeAsync(client, Csv(10));
        var padded = await AnalyzeAsync(client, Csv(8) + string.Concat(Enumerable.Repeat(",\n", 30)));

        refused.StatusCode.Should().Be(HttpStatusCode.BadRequest, "11 rows with the header is over 10");
        padded.StatusCode.Should().Be(HttpStatusCode.OK, "9 rows hold a value, the rest is blank");
    }

    [Fact]
    public void The_row_and_inline_limits_are_settings_and_a_missing_or_bad_value_gives_the_default()
    {
        IConfiguration With(string key, string? value) => new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { [key] = value }).Build();

        ImportLimits.MaxSheetRows(With(ImportLimits.MaxSheetRowsKey, null)).Should().Be(50_000);
        ImportLimits.MaxSheetRows(With(ImportLimits.MaxSheetRowsKey, "0")).Should().Be(50_000);
        ImportLimits.MaxSheetRows(With(ImportLimits.MaxSheetRowsKey, "7")).Should().Be(7);
        ImportLimits.InlineRows(With(ImportLimits.InlineRowsKey, null)).Should().Be(500);
        ImportLimits.InlineRows(With(ImportLimits.InlineRowsKey, "-1")).Should().Be(500);
        ImportLimits.InlineRows(With(ImportLimits.InlineRowsKey, "3")).Should().Be(3);
    }

    // ---- reading a job ----------------------------------------------------------------------

    [Fact]
    public async Task Another_users_and_another_tenants_job_id_answers_404_exactly_like_one_that_never_existed()
    {
        var owner = await UserAsync(SystemRoles.SuperAdminRoleId);
        var other = await UserAsync(SystemRoles.SuperAdminRoleId);
        var tenantA = await TenantAsync();
        var tenantB = await TenantAsync();
        var job = await SeedJobAsync(owner, rows: 3, tenant: tenantA);

        var own = await StatusAsync(ClientFor(owner, tenant: tenantA), job.Id.ToString());
        var baseline = await StatusAsync(ClientFor(owner, tenant: tenantA), Guid.NewGuid().ToString());
        var anotherUser = await StatusAsync(ClientFor(other, tenant: tenantA), job.Id.ToString());
        var anotherTenant = await StatusAsync(ClientFor(owner, tenant: tenantB), job.Id.ToString());
        var malformed = await StatusAsync(ClientFor(owner, tenant: tenantA), "not-a-guid");

        own.StatusCode.Should().Be(HttpStatusCode.OK, "the starter reads the job in its own tenant");
        baseline.StatusCode.Should().Be(HttpStatusCode.NotFound);
        foreach (var answer in new[] { anotherUser, anotherTenant, malformed })
        {
            answer.StatusCode.Should().Be(HttpStatusCode.NotFound);
            (await answer.Content.ReadAsStringAsync(Ct)).Should().Be(await baseline.Content.ReadAsStringAsync(Ct));
        }
    }

    [Fact]
    public async Task The_status_lists_refused_rows_with_their_sheet_row_and_the_list_is_bounded_while_the_count_is_not()
    {
        var owner = await UserAsync(SystemRoles.SuperAdminRoleId);
        var csv = new StringBuilder("Name,Text\n");
        for (var row = 1; row <= 10; row++)
            csv.Append(row % 2 == 0 ? $",body {row}\n" : $"title {row},body {row}\n");
        var job = await SeedJobAsync(owner, rows: 10, csv: csv.ToString());
        var config = new ConfigurationBuilder()
            .AddConfiguration(_fixture.Services.GetRequiredService<IConfiguration>())
            .AddInMemoryCollection(new Dictionary<string, string?> { [ImportLimits.MaxReportedErrorsKey] = "3" })
            .Build();

        await RunAsync(job.Id, config: config);

        var body = await JsonAsync(await StatusAsync(ClientFor(owner), job.Id.ToString()));
        body.GetProperty("state").GetString().Should().Be("Completed");
        body.GetProperty("created").GetInt32().Should().Be(5);
        body.GetProperty("failed").GetInt32().Should().Be(5, "every refused row is counted");
        body.GetProperty("rowsDone").GetInt32().Should().Be(10);
        var errors = body.GetProperty("errors");
        errors.GetArrayLength().Should().Be(3, "only the first rows are listed");
        errors.EnumerateArray().Select(e => e.GetProperty("row").GetInt32()).Should().Equal([2, 4, 6],
            "each row is the zero-based sheet row, the numbering analyze uses");
        errors[0].GetProperty("messages").GetArrayLength().Should().BeGreaterThan(0);
        body.GetProperty("errorsTruncated").GetBoolean().Should().BeTrue();
    }

    // ---- resuming ---------------------------------------------------------------------------

    [Fact]
    public async Task A_job_that_stopped_mid_way_goes_on_from_its_cursor_and_creates_each_row_once()
    {
        var owner = await UserAsync(SystemRoles.SuperAdminRoleId);
        var job = await SeedJobAsync(owner, rows: 1_000);

        var died = async () => await RunAsync(job.Id, after: batches =>
            batches == 2 ? throw new IOException("the node died after the second batch") : Task.CompletedTask);
        await died.Should().ThrowAsync<IOException>();

        var midway = await LoadJobAsync(job.Id);
        midway.State.Should().Be(ImportJobState.Running);
        midway.Created.Should().Be(2 * ImportLimits.BackgroundBatchRows);
        midway.NextRow.Should().Be(1 + 2 * ImportLimits.BackgroundBatchRows, "the cursor moved with the rows, in one commit");
        (await CountAsync(job.ContentType)).Should().Be(2 * ImportLimits.BackgroundBatchRows);
        (await StoredAsync(job.SheetId)).Should().NotBeNull("the job has not finished, so it still needs the sheet");

        await RunAsync(job.Id);

        var done = await LoadJobAsync(job.Id);
        done.State.Should().Be(ImportJobState.Completed);
        done.Created.Should().Be(1_000);
        done.Failed.Should().Be(0);
        var titles = await TitlesAsync(job.ContentType);
        titles.Should().HaveCount(1_000);
        titles.Should().OnlyHaveUniqueItems("a resumed job writes each row once");
        (await StoredAsync(job.SheetId)).Should().BeNull();
    }

    [Fact]
    public async Task A_cursor_that_is_behind_the_rows_does_not_write_a_row_twice()
    {
        var owner = await UserAsync(SystemRoles.SuperAdminRoleId);
        var job = await SeedJobAsync(owner, rows: 600);
        await RunAsync(job.Id, maxBatches: 2);

        // The cursor is lost while the rows are kept, which one commit makes unlikely and a restore
        // from a backup of one table could still make.
        await using (var session = Store.LightweightSession())
        {
            var behind = (await session.LoadAsync<ImportJob>(job.Id, Ct))!;
            behind.NextRow = 1;
            behind.Created = 0;
            session.Store(behind);
            await session.SaveChangesAsync(Ct);
        }

        await RunAsync(job.Id);

        var titles = await TitlesAsync(job.ContentType);
        titles.Should().HaveCount(600);
        titles.Should().OnlyHaveUniqueItems("each row has the id its job and row give it, so a second pass finds it");
        (await LoadJobAsync(job.Id)).Created.Should().Be(600, "the rows an earlier pass wrote are counted, not written again");
    }

    [Fact]
    public async Task Two_runs_of_one_job_at_the_same_moment_write_each_row_once()
    {
        var owner = await UserAsync(SystemRoles.SuperAdminRoleId);
        var job = await SeedJobAsync(owner, rows: 800);

        await Task.WhenAll(RunAsync(job.Id), RunAsync(job.Id));

        var titles = await TitlesAsync(job.ContentType);
        titles.Should().HaveCount(800);
        titles.Should().OnlyHaveUniqueItems();
        var done = await LoadJobAsync(job.Id);
        done.State.Should().Be(ImportJobState.Completed);
        done.Created.Should().Be(800);
    }

    // ---- the starter's rights ---------------------------------------------------------------

    [Fact]
    public async Task A_starter_who_loses_create_midway_stops_the_job_and_it_says_so()
    {
        var owner = await UserAsync(SystemRoles.SuperAdminRoleId);
        var job = await SeedJobAsync(owner, rows: 1_000);

        await RunAsync(job.Id, after: async batches =>
        {
            if (batches != 1)
                return;

            await using var session = Store.LightweightSession();
            var user = (await session.LoadAsync<User>(owner, Ct))!;
            user.RoleIds = [SystemRoles.UserRoleId];
            session.Store(user);
            await session.SaveChangesAsync(Ct);
        });

        var stopped = await LoadJobAsync(job.Id);
        stopped.State.Should().Be(ImportJobState.Stopped);
        stopped.Message.Should().Contain("no longer has permission").And.Contain(job.ContentType);
        stopped.Created.Should().Be(ImportLimits.BackgroundBatchRows, "the batch before the change was written and none after it");
        stopped.FinishedAt.Should().NotBeNull();
        (await CountAsync(job.ContentType)).Should().Be(ImportLimits.BackgroundBatchRows);
        (await StoredAsync(job.SheetId)).Should().BeNull("a stopped job is finished, so its sheet goes");
    }

    [Fact]
    public async Task A_blocked_starter_stops_the_job_before_it_writes()
    {
        var owner = await UserAsync(SystemRoles.SuperAdminRoleId);
        var job = await SeedJobAsync(owner, rows: 300);
        await using (var session = Store.LightweightSession())
        {
            var user = (await session.LoadAsync<User>(owner, Ct))!;
            user.BlockedAt = DateTime.UtcNow;
            session.Store(user);
            await session.SaveChangesAsync(Ct);
        }

        await RunAsync(job.Id);

        (await LoadJobAsync(job.Id)).State.Should().Be(ImportJobState.Stopped);
        (await CountAsync(job.ContentType)).Should().Be(0);
    }

    // ---- the sheet goes ---------------------------------------------------------------------

    [Fact]
    public async Task A_job_that_cannot_go_on_fails_and_takes_its_sheet_with_it()
    {
        var owner = await UserAsync(SystemRoles.SuperAdminRoleId);
        var job = await SeedJobAsync(owner, rows: 5, mapping: "{\"Title\":9}");

        await RunAsync(job.Id);

        var failed = await LoadJobAsync(job.Id);
        failed.State.Should().Be(ImportJobState.Failed);
        failed.Message.Should().Contain("mapping");
        failed.FinishedAt.Should().NotBeNull();
        (await StoredAsync(job.SheetId)).Should().BeNull("the sheet is deleted on failure as on success");
    }

    [Fact]
    public async Task A_job_whose_sheet_is_gone_fails_with_a_plain_message()
    {
        var owner = await UserAsync(SystemRoles.SuperAdminRoleId);
        var job = await SeedJobAsync(owner, rows: 5);
        await using (var session = Store.LightweightSession())
        {
            session.Delete<StoredSheet>(job.SheetId);
            await session.SaveChangesAsync(Ct);
        }

        await RunAsync(job.Id);

        var failed = await LoadJobAsync(job.Id);
        failed.State.Should().Be(ImportJobState.Failed);
        failed.Message.Should().Be(ImportRunner.GoneMessage);
    }

    [Fact]
    public async Task A_sheet_a_job_never_ran_on_is_deleted_after_24_hours_and_the_job_is_failed()
    {
        var clock = new FakeTimeProvider(DateTimeOffset.UtcNow);
        var tenant = await TenantAsync();
        var job = await SeedJobAsync(await UserAsync(SystemRoles.SuperAdminRoleId), rows: 3, tenant: tenant, now: clock.GetUtcNow());

        clock.Advance(SheetKeeper.Lifetime - TimeSpan.FromMinutes(1));
        await SweepAsync(tenant, clock);
        (await StoredAsync(job.SheetId, tenant)).Should().NotBeNull("23 hours and 59 minutes in, it is still good");
        (await LoadJobAsync(job.Id, tenant)).State.Should().Be(ImportJobState.Queued);

        clock.Advance(TimeSpan.FromMinutes(2));
        await SweepAsync(tenant, clock);

        (await StoredAsync(job.SheetId, tenant)).Should().BeNull("24 hours are up");
        var failed = await LoadJobAsync(job.Id, tenant);
        failed.State.Should().Be(ImportJobState.Failed);
        failed.Message.Should().Be(StoredSheetSweepService.ExpiredMessage);
        failed.FinishedAt.Should().BeCloseTo(clock.GetUtcNow(), TimeSpan.FromSeconds(1));
    }

    [Fact]
    public async Task A_finished_job_is_kept_for_its_retention_and_then_removed()
    {
        var clock = new FakeTimeProvider(DateTimeOffset.UtcNow);
        var tenant = await TenantAsync();
        var owner = await UserAsync(SystemRoles.SuperAdminRoleId);
        var recent = await SeedJobAsync(owner, rows: 1, tenant: tenant, now: clock.GetUtcNow());
        var old = await SeedJobAsync(owner, rows: 1, tenant: tenant, now: clock.GetUtcNow());
        await FinishAtAsync(recent.Id, tenant, clock.GetUtcNow().AddDays(-1));
        await FinishAtAsync(old.Id, tenant, clock.GetUtcNow().AddDays(-ImportLimits.DefaultJobRetentionDays - 1));

        await SweepAsync(tenant, clock);

        (await LoadJobAsync(recent.Id, tenant, allowMissing: true)).Should().NotBeNull("a day after it finished, the status is still readable");
        (await LoadJobAsync(old.Id, tenant, allowMissing: true)).Should().BeNull("past the retention, the status goes");
    }

    [Fact]
    public async Task A_sheet_a_job_holds_is_not_evicted_to_make_room_for_new_analyses()
    {
        var owner = Guid.NewGuid();
        var now = DateTimeOffset.UtcNow;
        var tenant = await TenantAsync();
        var held = (await SheetKeeper.KeepAsync(Store, tenant, owner, "held.csv", [1], 1, 100, now, Ct))!.Id;
        await using (var session = Store.LightweightSession(tenant))
        {
            var jobId = Guid.NewGuid();
            session.Store(new ImportJob { Id = jobId, OwnerUserId = owner, SheetId = held });
            (await SheetKeeper.AttachAsync(session, held, jobId, Ct)).Should().BeTrue();
            await session.SaveChangesAsync(Ct);
        }

        var second = (await SheetKeeper.KeepAsync(Store, tenant, owner, "b.csv", [1], 1, 100, now.AddMinutes(1), Ct))!.Id;
        var third = (await SheetKeeper.KeepAsync(Store, tenant, owner, "c.csv", [1], 1, 100, now.AddMinutes(2), Ct))!.Id;

        (await StoredAsync(held, tenant)).Should().NotBeNull("the job still reads it, though it is the oldest");
        (await StoredAsync(second, tenant)).Should().BeNull("the oldest sheet nobody holds goes instead");
        (await StoredAsync(third, tenant)).Should().NotBeNull();
        await using var read = Store.QuerySession(tenant);
        (await SheetKeeper.FindAsync(read, held.ToString(), owner, now, Ct)).Should().BeNull("a sheet with a job answers no other import");
    }

    // ---- helpers ----------------------------------------------------------------------------

    private Task<bool> RunAsync(
        Guid jobId, int? maxBatches = null, Func<int, Task>? after = null, IConfiguration? config = null,
        string tenant = DefaultTenant) =>
        ImportRunner.RunAsync(
            _fixture.Services.GetRequiredService<IServiceScopeFactory>(), Store,
            config ?? _fixture.Services.GetRequiredService<IConfiguration>(), tenant, jobId, maxBatches,
            TimeSpan.FromMinutes(5), Ct, after);

    private async Task SweepAsync(string tenant, FakeTimeProvider clock)
    {
        await using var session = Store.LightweightSession(tenant);
        await StoredSheetSweepService.SweepTenantAsync(session, clock.GetUtcNow(), Ct);
    }

    /// <summary>Puts a job and the sheet it holds straight in the tables, without queueing anything.</summary>
    private async Task<ImportJob> SeedJobAsync(
        Guid owner, int rows, string? tenant = null, string? csv = null, string mapping = Mapping, DateTimeOffset? now = null)
    {
        var at = now ?? DateTimeOffset.UtcNow;
        var type = await ContentTypeAsync(tenant);
        var job = new ImportJob
        {
            Id = Guid.NewGuid(), OwnerUserId = owner, ContentType = type, SheetId = Guid.NewGuid(), HeaderRow = 0,
            Mapping = mapping, Status = ContentStatus.Published, State = ImportJobState.Queued, DataRows = rows,
            NextRow = 1, CreatedAt = at, UpdatedAt = at,
        };
        await using var session = tenant is null ? Store.LightweightSession() : Store.LightweightSession(tenant);
        session.Store(new StoredSheet
        {
            Id = job.SheetId, OwnerUserId = owner, FileName = "rows.csv", Content = Encoding.UTF8.GetBytes(csv ?? Csv(rows)),
            CreatedAt = at, ExpiresAt = at + SheetKeeper.Lifetime, JobId = job.Id,
        });
        session.Store(job);
        await session.SaveChangesAsync(Ct);
        return job;
    }

    private async Task FinishAtAsync(Guid jobId, string tenant, DateTimeOffset at)
    {
        await using var session = Store.LightweightSession(tenant);
        var job = (await session.LoadAsync<ImportJob>(jobId, Ct))!;
        job.State = ImportJobState.Completed;
        job.FinishedAt = at;
        session.Store(job);
        await session.SaveChangesAsync(Ct);
    }

    private async Task<ImportJob> LoadJobAsync(Guid id, string? tenant = null) =>
        (await LoadJobAsync(id, tenant, allowMissing: true))!;

    private async Task<ImportJob?> LoadJobAsync(Guid id, string? tenant, bool allowMissing)
    {
        await using var session = tenant is null ? Store.QuerySession() : Store.QuerySession(tenant);
        var job = await session.LoadAsync<ImportJob>(id, Ct);
        if (!allowMissing)
            job.Should().NotBeNull();
        return job;
    }

    private async Task<List<ImportJob>> JobsOfAsync(Guid owner)
    {
        await using var session = Store.QuerySession();
        return (await session.Query<ImportJob>().Where(j => j.OwnerUserId == owner).ToListAsync(Ct)).ToList();
    }

    private async Task<Guid> UserAsync(Guid roleId)
    {
        var id = Guid.NewGuid();
        await using var session = Store.LightweightSession();
        session.Store(new User
        {
            Id = id,
            Username = $"bg-{id:n}",
            Email = $"bg-{id:n}@example.com",
            RoleIds = [roleId],
        });
        await session.SaveChangesAsync(Ct);
        return id;
    }

    private async Task<string> TenantAsync()
    {
        var slug = TestNames.Slug("bgjob");
        await using var session = Store.LightweightSession();
        session.Store(new Tenant { Id = Guid.NewGuid(), Slug = slug, Name = slug });
        await session.SaveChangesAsync(Ct);
        return slug;
    }

    private async Task<string> ContentTypeAsync(string? tenant = null)
    {
        var name = $"bg{Guid.NewGuid():n}"[..12];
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

    /// <summary>A CSV with a header row and <paramref name="rows"/> data rows.</summary>
    private static string Csv(int rows)
    {
        var csv = new StringBuilder("Name,Text\n");
        for (var i = 1; i <= rows; i++)
            csv.Append($"title {i},body {i}\n");

        return csv.ToString();
    }

    private static async Task<JsonElement> JsonAsync(HttpResponseMessage response) =>
        JsonDocument.Parse(await response.Content.ReadAsStringAsync(Ct)).RootElement;

    private static Task<HttpResponseMessage> AnalyzeAsync(HttpClient client, string csv)
    {
        var form = new MultipartFormDataContent();
        var file = new ByteArrayContent(Encoding.UTF8.GetBytes(csv));
        file.Headers.ContentType = new MediaTypeHeaderValue("text/csv");
        form.Add(file, "file", "rows.csv");
        return client.PostAsync("/api/import/analyze", form, Ct);
    }

    private static async Task<JsonElement> AnalyzeOkAsync(HttpClient client, string csv)
    {
        var response = await AnalyzeAsync(client, csv);
        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync(Ct));
        return await JsonAsync(response);
    }

    private static Task<HttpResponseMessage> ImportByIdAsync(HttpClient client, string type, string sheetId, bool dryRun = false)
    {
        var form = new MultipartFormDataContent
        {
            { new StringContent(type), "contentType" },
            { new StringContent(sheetId), "sheetId" },
            { new StringContent("0"), "headerRow" },
            { new StringContent(Mapping), "mapping" },
            { new StringContent(dryRun ? "true" : "false"), "dryRun" },
        };
        return client.PostAsync("/api/import/spreadsheet", form, Ct);
    }

    private static Task<HttpResponseMessage> StatusAsync(HttpClient client, string id) =>
        client.GetAsync($"/api/import/jobs/{id}", Ct);

    /// <summary>Reads the job until it has a finish time, which the worker sets when it completes, fails or stops.</summary>
    private static async Task<JsonElement> UntilFinishedAsync(HttpClient client, Guid jobId)
    {
        var deadline = DateTime.UtcNow.AddMinutes(3);
        while (true)
        {
            var response = await StatusAsync(client, jobId.ToString());
            response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync(Ct));
            var body = await JsonAsync(response);
            if (body.GetProperty("finishedAt").ValueKind != JsonValueKind.Null)
                return body;

            DateTime.UtcNow.Should().BeBefore(deadline, $"the job should have finished: {body}");
            await Task.Delay(200, Ct);
        }
    }

    private async Task<int> CountAsync(string type)
    {
        await using var session = Store.QuerySession();
        return await session.Query<Content>().CountAsync(c => c.ContentType == type, Ct);
    }

    private async Task<List<string?>> TitlesAsync(string type)
    {
        await using var session = Store.QuerySession();
        var entries = await session.Query<Content>().Where(c => c.ContentType == type).ToListAsync(Ct);
        return entries.Select(c => c.Data["Title"]?.ToString()).ToList();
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

    private async Task<Guid> KeepDirectAsync(Guid owner, string csv)
    {
        var id = Guid.NewGuid();
        await using var session = Store.LightweightSession();
        session.Store(new StoredSheet
        {
            Id = id, OwnerUserId = owner, FileName = "rows.csv", Content = Encoding.UTF8.GetBytes(csv),
            CreatedAt = DateTimeOffset.UtcNow, ExpiresAt = DateTimeOffset.UtcNow.AddHours(24),
        });
        await session.SaveChangesAsync(Ct);
        return id;
    }
}
