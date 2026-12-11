using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using BarakoCMS.Import;
using barakoCMS.Models;
using FluentAssertions;
using Marten;
using barakoCMS.Core.Interfaces;
using barakoCMS.Infrastructure.Services;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Logging.Abstractions;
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

    private static readonly IConfiguration Defaults = new ConfigurationBuilder().Build();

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
    public async Task Two_runs_of_one_job_overlapping_in_a_batch_write_each_row_once()
    {
        var owner = await UserAsync(SystemRoles.SuperAdminRoleId);
        var csv = new StringBuilder("Name,Text\ngate,body 0\n");
        for (var i = 1; i < 800; i++)
            csv.Append($"title {i},body {i}\n");
        var job = await SeedJobAsync(owner, rows: 800, csv: csv.ToString());
        var gate = FaultGate.Arm();
        var host = FaultHost().Services;

        // Run A claims the job, then waits inside its first row, holding the job's lock with the
        // cursor still at the start. Run B reads that same cursor and queues behind the lock. A is
        // released once B has had a second to reach it, so B's batch is stale when it gets the lock.
        var first = RunAsync(job.Id, host: host);
        await gate.Inside.Task.WaitAsync(TimeSpan.FromSeconds(30), Ct);
        var second = RunAsync(job.Id, host: host);
        await Task.Delay(1_000, Ct);
        gate.Release.SetResult();
        await Task.WhenAll(first, second);

        var titles = await TitlesAsync(job.ContentType);
        titles.Should().HaveCount(800);
        titles.Should().OnlyHaveUniqueItems("a batch that lost the lock found the cursor moved and wrote nothing");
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
        var held = (await SheetKeeper.KeepAsync(Store, tenant, owner, "held.csv", [1], 1, 100, SheetBudget.From(Defaults), now, Ct))!.Id;
        await using (var session = Store.LightweightSession(tenant))
        {
            var jobId = Guid.NewGuid();
            session.Store(new ImportJob { Id = jobId, OwnerUserId = owner, SheetId = held });
            (await SheetKeeper.AttachAsync(session, held, jobId, Ct)).Should().BeTrue();
            await session.SaveChangesAsync(Ct);
        }

        var second = (await SheetKeeper.KeepAsync(Store, tenant, owner, "b.csv", [1], 1, 100, SheetBudget.From(Defaults), now.AddMinutes(1), Ct))!.Id;
        var third = (await SheetKeeper.KeepAsync(Store, tenant, owner, "c.csv", [1], 1, 100, SheetBudget.From(Defaults), now.AddMinutes(2), Ct))!.Id;

        (await StoredAsync(held, tenant)).Should().NotBeNull("the job still reads it, though it is the oldest");
        (await StoredAsync(second, tenant)).Should().BeNull("the oldest sheet nobody holds goes instead");
        (await StoredAsync(third, tenant)).Should().NotBeNull();
        await using var read = Store.QuerySession(tenant);
        (await SheetKeeper.FindAsync(read, held.ToString(), owner, now, Ct)).Should().BeNull("a sheet with a job answers no other import");
    }

    // ---- the branch, the cache and the sessions ---------------------------------------------

    [Fact]
    public async Task A_branch_scoped_type_over_the_inline_limit_is_written_for_the_branch_the_request_named()
    {
        var host = _fixture.WithSettings(new Dictionary<string, string?> { [ImportLimits.InlineRowsKey] = "2" });
        var branch = Guid.NewGuid();
        var user = await BranchUserAsync(branch);
        var client = ClientFor(user, host: host);
        client.DefaultRequestHeaders.Add("X-Branch-Id", branch.ToString());
        var type = await ContentTypeAsync(branchScoped: true);
        var sheetId = (await AnalyzeOkAsync(client, Csv(5))).GetProperty("sheetId").GetGuid();

        var response = await ImportByIdAsync(client, type, sheetId.ToString());

        response.StatusCode.Should().Be(HttpStatusCode.Accepted, await response.Content.ReadAsStringAsync(Ct));
        var jobId = (await JsonAsync(response)).GetProperty("jobId").GetGuid();
        var done = await UntilFinishedAsync(client, jobId);
        done.GetProperty("created").GetInt32().Should().Be(5, done.ToString());
        done.GetProperty("failed").GetInt32().Should().Be(0, "a branch scoped type refuses a row written with no branch");
        (await LoadJobAsync(jobId)).BranchId.Should().Be(branch, "the request's branch is kept on the job");
        (await BranchesOfAsync(type)).Should().OnlyContain(b => b == branch).And.HaveCount(5);
    }

    [Fact]
    public async Task A_starter_who_leaves_the_branch_midway_stops_the_job_and_the_rows_keep_the_branch()
    {
        var branch = Guid.NewGuid();
        var owner = await BranchUserAsync(branch);
        var job = await SeedJobAsync(owner, rows: 600, branch: branch);

        await RunAsync(job.Id, after: async batches =>
        {
            if (batches != 1)
            {
                return;
            }

            await using var session = Store.LightweightSession();
            var membership = await session.Query<Membership>().FirstAsync(m => m.UserId == owner, Ct);
            membership.Profile = new Dictionary<string, string>();
            session.Store(membership);
            await session.SaveChangesAsync(Ct);
        });

        var stopped = await LoadJobAsync(job.Id);
        stopped.State.Should().Be(ImportJobState.Stopped);
        stopped.Message.Should().Contain("branch");
        stopped.Created.Should().Be(ImportLimits.BackgroundBatchRows);
        (await BranchesOfAsync(job.ContentType)).Should().OnlyContain(b => b == branch);
    }

    [Fact]
    public async Task A_permission_rule_revoked_in_the_store_stops_the_job_though_the_cache_still_grants_it()
    {
        var roleId = Guid.NewGuid();
        var owner = await UserAsync(roleId);
        var job = await SeedJobAsync(owner, rows: 600);
        await StoreRoleAsync(roleId, job.ContentType, createEnabled: true);

        await RunAsync(job.Id, after: async batches =>
        {
            if (batches != 1)
            {
                return;
            }

            // The edit another node made: the role in the store, with this node's cache untouched.
            (await CachedCanCreateAsync(owner, job.ContentType)).Should().BeTrue("this fills the cache");
            await StoreRoleAsync(roleId, job.ContentType, createEnabled: false);
            (await CachedCanCreateAsync(owner, job.ContentType)).Should().BeTrue("the cached answer is still the old one");
        });

        var stopped = await LoadJobAsync(job.Id);
        stopped.State.Should().Be(ImportJobState.Stopped);
        stopped.Message.Should().Contain("no longer has permission");
        stopped.Created.Should().Be(ImportLimits.BackgroundBatchRows, "no batch after the revoke wrote anything");
    }

    [Fact]
    public async Task A_starter_whose_sessions_were_ended_after_the_job_began_stops_it_and_an_older_end_does_not()
    {
        var owner = await UserAsync(SystemRoles.SuperAdminRoleId);
        await SetTokensValidFromAsync(owner, DateTime.UtcNow.AddHours(-1));
        var before = await SeedJobAsync(owner, rows: 3);
        var during = await SeedJobAsync(owner, rows: 600);

        await RunAsync(before.Id);
        await RunAsync(during.Id, after: async batches =>
        {
            if (batches == 1)
            {
                await SetTokensValidFromAsync(owner, DateTime.UtcNow.AddSeconds(1));
            }
        });

        (await LoadJobAsync(before.Id)).State.Should().Be(ImportJobState.Completed, "the epoch is older than the job");
        var stopped = await LoadJobAsync(during.Id);
        stopped.State.Should().Be(ImportJobState.Stopped);
        stopped.Message.Should().Contain("sessions");
        stopped.Created.Should().Be(ImportLimits.BackgroundBatchRows);
    }

    [Fact]
    public async Task A_tenant_that_is_switched_off_midway_stops_the_job()
    {
        var tenant = await TenantAsync();
        var owner = await UserAsync(SystemRoles.SuperAdminRoleId);
        var job = await SeedJobAsync(owner, rows: 600, tenant: tenant);

        await RunAsync(job.Id, tenant: tenant, after: async batches =>
        {
            if (batches != 1)
            {
                return;
            }

            await using var session = Store.LightweightSession();
            var row = await session.Query<Tenant>().FirstAsync(t => t.Slug == tenant, Ct);
            row.Status = TenantStatus.Suspended;
            session.Store(row);
            await session.SaveChangesAsync(Ct);
        });

        var stopped = await LoadJobAsync(job.Id, tenant);
        stopped.State.Should().Be(ImportJobState.Stopped);
        stopped.Message.Should().Contain("not active");
        stopped.Created.Should().Be(ImportLimits.BackgroundBatchRows);
        (await StoredAsync(job.SheetId, tenant)).Should().BeNull();
    }

    [Fact]
    public async Task A_big_import_in_a_named_tenant_is_run_by_the_worker_end_to_end()
    {
        var tenant = await TenantAsync();
        var host = _fixture.WithSettings(new Dictionary<string, string?> { [ImportLimits.InlineRowsKey] = "2" });
        var client = ClientFor(await UserAsync(SystemRoles.SuperAdminRoleId), tenant: tenant, host: host);
        var type = await ContentTypeAsync(tenant);
        var sheetId = (await AnalyzeOkAsync(client, Csv(450))).GetProperty("sheetId").GetGuid();

        var response = await ImportByIdAsync(client, type, sheetId.ToString());

        response.StatusCode.Should().Be(HttpStatusCode.Accepted, await response.Content.ReadAsStringAsync(Ct));
        var done = await UntilFinishedAsync(client, (await JsonAsync(response)).GetProperty("jobId").GetGuid());
        done.GetProperty("state").GetString().Should().Be("Completed", done.ToString());
        done.GetProperty("created").GetInt32().Should().Be(450);
        (await CountAsync(type, tenant)).Should().Be(450);
        (await CountAsync(type)).Should().Be(0, "nothing went into the default tenant");
        (await StoredAsync(sheetId, tenant)).Should().BeNull();
    }

    // ---- rows that throw, runs that fail ----------------------------------------------------

    [Fact]
    public async Task A_row_whose_hook_throws_is_reported_by_type_alone_and_the_rest_are_written()
    {
        var owner = await UserAsync(SystemRoles.SuperAdminRoleId);
        var job = await SeedJobAsync(owner, rows: 5, csv: "Name,Text\ntitle 1,a\nboom,b\ntitle 3,c\ntitle 4,d\ntitle 5,e\n");

        await RunAsync(job.Id, host: FaultHost().Services);

        var done = await LoadJobAsync(job.Id);
        done.State.Should().Be(ImportJobState.Completed, "one row's exception does not fail the batch");
        done.Created.Should().Be(4);
        done.Failed.Should().Be(1);
        done.Errors.Should().ContainSingle().Which.Row.Should().Be(2);
        var messages = done.Errors[0].Messages;
        messages.Should().Equal("This row could not be written (InvalidOperationException).");
        string.Join(' ', messages).Should().NotContain("secret", "an exception's text can quote the row");
        (await TitlesAsync(job.ContentType)).Should().HaveCount(4).And.NotContain("boom");
    }

    [Fact]
    public async Task A_run_that_fails_is_noted_and_the_last_attempt_finishes_the_job_with_a_true_message()
    {
        var owner = await UserAsync(SystemRoles.SuperAdminRoleId);
        var job = await SeedJobAsync(owner, rows: 5);

        (await ImportRunner.NoteFailureAsync(Store, DefaultTenant, job.Id, timedOut: false, maxAttempts: 3, Ct)).Should().BeFalse();
        var first = await LoadJobAsync(job.Id);
        first.Message.Should().Be(ImportRunner.RetryMessage);
        first.FailedRuns.Should().Be(1);

        (await ImportRunner.NoteFailureAsync(Store, DefaultTenant, job.Id, timedOut: true, maxAttempts: 3, Ct)).Should().BeFalse();
        (await LoadJobAsync(job.Id)).Message.Should().Be(ImportRunner.TimeoutMessage);

        (await ImportRunner.NoteFailureAsync(Store, DefaultTenant, job.Id, timedOut: false, maxAttempts: 3, Ct)).Should().BeTrue();
        var failed = await LoadJobAsync(job.Id);
        failed.State.Should().Be(ImportJobState.Failed);
        failed.Message.Should().Contain("3 tries").And.NotContain("tried again");
        failed.FinishedAt.Should().NotBeNull();
        (await StoredAsync(job.SheetId)).Should().BeNull("a failed job takes its sheet with it");
    }

    [Fact]
    public async Task The_handler_notes_each_failed_run_and_gives_the_job_up_when_the_attempts_run_out()
    {
        var owner = await UserAsync(SystemRoles.SuperAdminRoleId);
        var job = await SeedJobAsync(owner, rows: 5);
        var config = new ConfigurationBuilder()
            .AddConfiguration(_fixture.Services.GetRequiredService<IConfiguration>())
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Jobs:MaxAttempts"] = "2" })
            .Build();
        var handler = new ImportJobCommandHandler(new BrokenScopes(), Store, config, NullLogger<ImportJobCommandHandler>.Instance);
        var command = new ImportJobCommand { TenantId = DefaultTenant, JobId = job.Id };

        var first = async () => await handler.ExecuteAsync(command, Ct);
        await first.Should().ThrowAsync<InvalidOperationException>();
        (await LoadJobAsync(job.Id)).Message.Should().Be(ImportRunner.RetryMessage);

        await first.Should().ThrowAsync<InvalidOperationException>("the queue still gets the exception");
        var failed = await LoadJobAsync(job.Id);
        failed.State.Should().Be(ImportJobState.Failed);
        failed.Message.Should().Contain("2 tries");
        (await StoredAsync(job.SheetId)).Should().BeNull();
    }

    [Fact]
    public async Task A_job_whose_runs_each_commit_a_batch_and_then_fail_is_failed_when_the_queue_gives_up()
    {
        const int attempts = 5;
        var batch = ImportLimits.BackgroundBatchRows;
        var owner = await UserAsync(SystemRoles.SuperAdminRoleId);
        var csv = new StringBuilder("Name,Text\n");
        for (var i = 1; i <= (attempts + 1) * batch; i++)
        {
            csv.Append($"flaky {i},body {i}\n");
        }

        var job = await SeedJobAsync(owner, rows: (attempts + 1) * batch, csv: csv.ToString());

        // Run n commits batch n and fails on the first row of batch n + 1, the way the queue sees a run that
        // gets somewhere and then breaks: one record, retried in place, with its attempt count going up.
        var handler = HandlerFor(FaultHost().Services, ("Jobs:MaxAttempts", attempts.ToString()));
        var command = new ImportJobCommand { TenantId = DefaultTenant, JobId = job.Id };

        try
        {
            ArmFlaky(Enumerable.Range(1, attempts).Select(n => $"flaky {n * batch + 1}"));
            for (var attempt = 1; attempt <= attempts; attempt++)
            {
                var run = async () => await handler.ExecuteAsync(command, Ct);
                await run.Should().ThrowAsync<System.Data.Common.DbException>();

                var current = await LoadJobAsync(job.Id);
                current.Created.Should().Be(attempt * batch, "each run committed one batch before it failed");
                if (attempt < attempts)
                {
                    current.FailedRuns.Should().Be(attempt, "a committed batch does not clear the count the queue is also keeping");
                }

                current.State.Should().Be(
                    attempt < attempts ? ImportJobState.Running : ImportJobState.Failed, "the queue gives up on the last failure");
            }
        }
        finally
        {
            ArmFlaky([]);
        }

        var failed = await LoadJobAsync(job.Id);
        failed.Message.Should().Contain($"{attempts} tries").And.NotContain("tried again");
        failed.FinishedAt.Should().NotBeNull();
        failed.Created.Should().Be(attempts * batch, "rows already written stay");
        (await StoredAsync(job.SheetId)).Should().BeNull("a failed job takes its sheet with it");
        var titles = await TitlesAsync(job.ContentType);
        titles.Should().HaveCount(attempts * batch);
        titles.Should().OnlyHaveUniqueItems();
    }

    [Fact]
    public async Task The_count_of_failed_runs_is_cleared_when_a_run_queues_its_successor_and_not_when_a_batch_commits()
    {
        var owner = await UserAsync(SystemRoles.SuperAdminRoleId);
        var job = await SeedJobAsync(owner, rows: 600);
        (await ImportRunner.NoteFailureAsync(Store, DefaultTenant, job.Id, timedOut: false, maxAttempts: 5, Ct)).Should().BeFalse();
        (await LoadJobAsync(job.Id)).FailedRuns.Should().Be(1);

        var more = await RunAsync(job.Id, maxBatches: 1);

        more.Should().BeTrue("rows are left, so the run would queue its successor");
        var committed = await LoadJobAsync(job.Id);
        committed.Created.Should().Be(ImportLimits.BackgroundBatchRows);
        committed.FailedRuns.Should().Be(1, "the record the queue is counting for is the same one after a committed batch");

        try
        {
            // Far enough ahead that no worker of this host picks the queued run up.
            await ImportRunner.QueueAsync(Store, DefaultTenant, job.Id, delay: TimeSpan.FromHours(1), Ct);

            var queued = await LoadJobAsync(job.Id);
            queued.FailedRuns.Should().Be(0, "the successor is a new queue record with a count of its own");
            queued.NextRow.Should().Be(committed.NextRow);
            queued.Created.Should().Be(committed.Created);
            queued.State.Should().Be(ImportJobState.Running);
        }
        finally
        {
            await using var session = Store.LightweightSession();
            session.DeleteWhere<JobRecord>(r => r.CommandType.Contains("ImportJobCommand") && r.CommandJson.Contains(job.Id.ToString()));
            await session.SaveChangesAsync(Ct);
        }
    }

    [Fact]
    public async Task A_job_whose_runs_fail_before_any_batch_commits_is_failed_on_the_last_attempt()
    {
        const int attempts = 5;
        var owner = await UserAsync(SystemRoles.SuperAdminRoleId);
        var job = await SeedJobAsync(owner, rows: 5);
        var handler = HandlerFor(new BrokenScopes(), ("Jobs:MaxAttempts", attempts.ToString()));
        var command = new ImportJobCommand { TenantId = DefaultTenant, JobId = job.Id };

        for (var attempt = 1; attempt < attempts; attempt++)
        {
            var run = async () => await handler.ExecuteAsync(command, Ct);
            await run.Should().ThrowAsync<InvalidOperationException>();

            var current = await LoadJobAsync(job.Id);
            current.FailedRuns.Should().Be(attempt);
            current.State.Should().Be(ImportJobState.Queued, "no batch has committed");
            current.Message.Should().Be(ImportRunner.RetryMessage);
        }

        var last = async () => await handler.ExecuteAsync(command, Ct);
        await last.Should().ThrowAsync<InvalidOperationException>("the queue still gets the exception");

        var failed = await LoadJobAsync(job.Id);
        failed.State.Should().Be(ImportJobState.Failed);
        failed.Message.Should().Contain($"{attempts} tries").And.NotContain("tried again");
        failed.Created.Should().Be(0);
        (await StoredAsync(job.SheetId)).Should().BeNull();
    }

    [Fact]
    public async Task A_run_cancelled_at_the_lease_is_noted_on_the_job_and_the_cancellation_goes_on_to_the_queue()
    {
        var owner = await UserAsync(SystemRoles.SuperAdminRoleId);
        var job = await SeedJobAsync(owner, rows: 3, csv: "Name,Text\nlease,a\ntitle 2,b\ntitle 3,c\n");
        using var lease = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var handler = HandlerFor(FaultHost().Services);

        try
        {
            ArmLease(lease);
            var run = async () => await handler.ExecuteAsync(
                new ImportJobCommand { TenantId = DefaultTenant, JobId = job.Id }, lease.Token);

            await run.Should().ThrowAsync<OperationCanceledException>("the queue counts a cancelled run as a failed attempt");
        }
        finally
        {
            ArmLease(null);
        }

        var noted = await LoadJobAsync(job.Id);
        noted.FailedRuns.Should().Be(1, "the job counts the attempt the queue counted");
        noted.Message.Should().Be(ImportRunner.TimeoutMessage);
        noted.State.Should().NotBe(ImportJobState.Failed, "the queue has attempts left");
        noted.Created.Should().Be(0);
    }

    [Fact]
    public async Task A_run_that_fails_with_another_exception_after_the_lease_ran_out_is_still_noted_with_the_retry_message()
    {
        var owner = await UserAsync(SystemRoles.SuperAdminRoleId);
        var job = await SeedJobAsync(owner, rows: 3, csv: "Name,Text\nleasefault,a\ntitle 2,b\ntitle 3,c\n");
        using var lease = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var handler = HandlerFor(FaultHost().Services);

        try
        {
            ArmLease(lease);
            var run = async () => await handler.ExecuteAsync(
                new ImportJobCommand { TenantId = DefaultTenant, JobId = job.Id }, lease.Token);

            await run.Should().ThrowAsync<System.Data.Common.DbException>("the queue gets the run's own exception");
        }
        finally
        {
            ArmLease(null);
        }

        lease.IsCancellationRequested.Should().BeTrue("the lease ran out before the fault");
        var noted = await LoadJobAsync(job.Id);
        noted.FailedRuns.Should().Be(1, "the queue counts every failure, whatever the exception, so the job does too");
        noted.Message.Should().Be(ImportRunner.RetryMessage, "this was not a run past its time limit");
        noted.State.Should().NotBe(ImportJobState.Failed);
    }

    [Fact]
    public async Task A_run_that_uses_up_its_slice_queues_the_job_again_and_the_worker_finishes_it()
    {
        var owner = await UserAsync(SystemRoles.SuperAdminRoleId);
        var csv = new StringBuilder("Name,Text\n");
        for (var i = 1; i <= 250; i++)
            csv.Append($"slow {i},body {i}\n");
        var job = await SeedJobAsync(owner, rows: 250, csv: csv.ToString());
        var host = FaultHost().Services;
        var config = new ConfigurationBuilder()
            .AddConfiguration(host.GetRequiredService<IConfiguration>())
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Jobs:LeaseSeconds"] = "1" })
            .Build();
        var handler = new ImportJobCommandHandler(
            host.GetRequiredService<IServiceScopeFactory>(), Store, config, NullLogger<ImportJobCommandHandler>.Instance);

        // 200 slow rows take longer than the one second slice, so the run ends after its first batch
        // and has to queue the job again for the rest.
        await handler.ExecuteAsync(new ImportJobCommand { TenantId = DefaultTenant, JobId = job.Id }, Ct);

        var deadline = DateTime.UtcNow.AddMinutes(2);
        ImportJob current;
        do
        {
            await Task.Delay(250, Ct);
            current = await LoadJobAsync(job.Id);
        }
        while (!current.IsFinal() && DateTime.UtcNow < deadline);

        current.State.Should().Be(ImportJobState.Completed, "only the queued run can have written the last rows");
        current.Created.Should().Be(250);
        (await TitlesAsync(job.ContentType)).Should().HaveCount(250).And.OnlyHaveUniqueItems();
    }

    // ---- the sweep and the sheet's own claim ------------------------------------------------

    [Fact]
    public async Task The_sweep_waits_for_a_batch_that_holds_the_job_and_keeps_what_the_batch_wrote()
    {
        var clock = new FakeTimeProvider(DateTimeOffset.UtcNow);
        var tenant = await TenantAsync();
        var job = await SeedJobAsync(await UserAsync(SystemRoles.SuperAdminRoleId), rows: 600, tenant: tenant, now: clock.GetUtcNow());
        clock.Advance(SheetKeeper.Lifetime + TimeSpan.FromMinutes(1));

        await using var batch = Store.LightweightSession(tenant);
        await ImportRunner.LockAsync(batch, job.Id, Ct);
        var sweep = SweepAsync(tenant, clock);
        await Task.Delay(750, Ct);

        sweep.IsCompleted.Should().BeFalse("the sweep takes the job's lock like a batch does");
        var held = (await batch.LoadAsync<ImportJob>(job.Id, Ct))!;
        held.NextRow = 401;
        held.Created = 400;
        held.State = ImportJobState.Running;
        batch.Store(held);
        await batch.SaveChangesAsync(Ct);
        await sweep;

        var failed = await LoadJobAsync(job.Id, tenant);
        failed.State.Should().Be(ImportJobState.Failed);
        failed.Message.Should().Be(StoredSheetSweepService.ExpiredMessage);
        failed.NextRow.Should().Be(401, "the batch's cursor is not overwritten by a stale copy");
        failed.Created.Should().Be(400);
    }

    [Fact]
    public async Task Claiming_a_sheet_for_an_inline_import_never_deletes_one_a_job_holds()
    {
        var tenant = await TenantAsync();
        var owner = Guid.NewGuid();
        var now = DateTimeOffset.UtcNow;
        var held = (await SheetKeeper.KeepAsync(Store, tenant, owner, "held.csv", [1], 5, 100, SheetBudget.From(Defaults), now, Ct))!.Id;
        var free = (await SheetKeeper.KeepAsync(Store, tenant, owner, "free.csv", [1], 5, 100, SheetBudget.From(Defaults), now, Ct))!.Id;
        await using (var session = Store.LightweightSession(tenant))
        {
            var jobId = Guid.NewGuid();
            session.Store(new ImportJob { Id = jobId, OwnerUserId = owner, SheetId = held });
            (await SheetKeeper.AttachAsync(session, held, jobId, Ct)).Should().BeTrue();
            await session.SaveChangesAsync(Ct);
        }

        // The way the import batch runs it: the session joins a transaction the runner owns and the
        // runner commits it. A session's own SaveChangesAsync with nothing staged commits nothing.
        await using var connection = Store.Storage.Database.CreateConnection();
        await connection.OpenAsync(Ct);
        await using var transaction = await connection.BeginTransactionAsync(Ct);
        var options = Marten.Services.SessionOptions.ForTransaction(transaction);
        options.TenantId = tenant;
        await using var claim = Store.LightweightSession(options);
        (await SheetKeeper.ClaimAsync(claim, held, Ct)).Should().BeFalse("the job's sheet is the job's to delete");
        (await SheetKeeper.ClaimAsync(claim, free, Ct)).Should().BeTrue();
        await claim.SaveChangesAsync(Ct);
        await transaction.CommitAsync(Ct);

        (await StoredAsync(held, tenant)).Should().NotBeNull();
        (await StoredAsync(free, tenant)).Should().BeNull();
    }

    // ---- helpers ----------------------------------------------------------------------------

    private Task<bool> RunAsync(
        Guid jobId, int? maxBatches = null, Func<int, Task>? after = null, IConfiguration? config = null,
        string tenant = DefaultTenant, IServiceProvider? host = null)
    {
        var services = host ?? _fixture.Services;
        return ImportRunner.RunAsync(
            services.GetRequiredService<IServiceScopeFactory>(), Store, config ?? services.GetRequiredService<IConfiguration>(),
            tenant, jobId, maxBatches, TimeSpan.FromMinutes(5), Ct, after);
    }

    private async Task SweepAsync(string tenant, FakeTimeProvider clock)
    {
        await using var session = Store.LightweightSession(tenant);
        await StoredSheetSweepService.SweepTenantAsync(session, clock.GetUtcNow(), Ct);
    }

    /// <summary>Puts a job and the sheet it holds straight in the tables, without queueing anything.</summary>
    private async Task<ImportJob> SeedJobAsync(
        Guid owner, int rows, string? tenant = null, string? csv = null, string mapping = Mapping, DateTimeOffset? now = null,
        Guid? branch = null)
    {
        var at = now ?? DateTimeOffset.UtcNow;
        var type = await ContentTypeAsync(tenant, branchScoped: branch is not null);
        var job = new ImportJob
        {
            Id = Guid.NewGuid(), OwnerUserId = owner, ContentType = type, SheetId = Guid.NewGuid(), HeaderRow = 0,
            Mapping = mapping, Status = ContentStatus.Published, State = ImportJobState.Queued, DataRows = rows,
            NextRow = 1, CreatedAt = at, UpdatedAt = at, BranchId = branch,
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

    private async Task<string> ContentTypeAsync(string? tenant = null, bool branchScoped = false)
    {
        var name = $"bg{Guid.NewGuid():n}"[..12];
        await using var session = tenant is null ? Store.LightweightSession() : Store.LightweightSession(tenant);
        session.Store(new ContentTypeDefinition
        {
            Id = Guid.NewGuid(),
            Name = name,
            DisplayName = name,
            BranchScoped = branchScoped,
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

    // ---- fault host and branch helpers ------------------------------------------------------

    private static readonly Lock HostGate = new();
    private static WebApplicationFactory<Program>? _faultHost;

    /// <summary>A host that also carries <see cref="FaultHook"/>, built once for the class.</summary>
    private WebApplicationFactory<Program> FaultHost()
    {
        lock (HostGate)
        {
            return _faultHost ??= _fixture.WithWebHostBuilder(builder =>
                builder.ConfigureServices(services => services.AddScoped<IContentLifecycleHook, FaultHook>()));
        }
    }

    /// <summary>One synchronisation point for the hook: the first row titled "gate" announces itself and waits.</summary>
    private sealed class FaultGate
    {
        private static FaultGate _current = new();
        private int _entered;

        public TaskCompletionSource Inside { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public static FaultGate Arm() => _current = new FaultGate();

        public static async Task PassAsync(CancellationToken ct)
        {
            var gate = _current;
            if (Interlocked.Exchange(ref gate._entered, 1) == 0)
            {
                gate.Inside.TrySetResult();
                await gate.Release.Task.WaitAsync(TimeSpan.FromSeconds(60), ct);
            }
        }
    }

    /// <summary>
    /// Throws for a row titled "boom", takes a few milliseconds for rows titled "slow ...", and holds
    /// the first row titled "gate" until the test lets it go. Every other row passes.
    /// </summary>
    private sealed class FaultHook : IContentLifecycleHook
    {
        public string ContentType => IContentLifecycleHook.AnyType;

        public async Task<IReadOnlyList<string>> BeforeSaveAsync(IContentHookContext context, CancellationToken ct)
        {
            var title = context.Data.TryGetValue("Title", out var value) ? value?.ToString() ?? string.Empty : string.Empty;
            if (title == "boom")
            {
                throw new InvalidOperationException("secret detail of the boom row");
            }

            if (title.StartsWith("flaky", StringComparison.Ordinal) && TakeFlakyFault(title))
            {
                throw new BatchFault();
            }

            if (title == "lease")
            {
                await CancelLeaseAsync(ct);
            }

            if (title == "leasefault")
            {
                await CancelLeaseAsync(CancellationToken.None, then: new BatchFault());
            }

            if (title.StartsWith("slow", StringComparison.Ordinal))
            {
                await Task.Delay(8, ct);
            }
            else if (title == "gate")
            {
                await FaultGate.PassAsync(ct);
            }

            return [];
        }
    }

    /// <summary>A fault of the database, which the batch does not isolate to its row, so it fails the run.</summary>
    private sealed class BatchFault() : System.Data.Common.DbException("the database went away");

    private static readonly Lock FlakyGate = new();
    private static HashSet<string> _flaky = [];
    private static CancellationTokenSource? _lease;

    /// <summary>The titles that throw <see cref="BatchFault"/> the first time a hook sees them.</summary>
    private static void ArmFlaky(IEnumerable<string> titles)
    {
        lock (FlakyGate)
        {
            _flaky = titles.ToHashSet();
        }
    }

    private static bool TakeFlakyFault(string title)
    {
        lock (FlakyGate)
        {
            return _flaky.Remove(title);
        }
    }

    /// <summary>
    /// The row titled "lease" cancels this token and then waits on its own, as a run past its lease does. The row
    /// titled "leasefault" cancels it and then throws <see cref="BatchFault"/>, as a database that fails at the lease does.
    /// </summary>
    private static void ArmLease(CancellationTokenSource? lease)
    {
        lock (FlakyGate)
        {
            _lease = lease;
        }
    }

    private static async Task CancelLeaseAsync(CancellationToken ct, Exception? then = null)
    {
        CancellationTokenSource? lease;
        lock (FlakyGate)
        {
            lease = _lease;
        }

        if (lease is not null)
        {
            await lease.CancelAsync();
        }

        if (then is not null)
        {
            throw then;
        }

        await Task.Delay(Timeout.Infinite, ct);
    }

    private ImportJobCommandHandler HandlerFor(IServiceProvider host, params (string Key, string Value)[] settings) =>
        HandlerFor(host.GetRequiredService<IServiceScopeFactory>(), host.GetRequiredService<IConfiguration>(), settings);

    private ImportJobCommandHandler HandlerFor(IServiceScopeFactory scopes, params (string Key, string Value)[] settings) =>
        HandlerFor(scopes, _fixture.Services.GetRequiredService<IConfiguration>(), settings);

    private ImportJobCommandHandler HandlerFor(
        IServiceScopeFactory scopes, IConfiguration host, (string Key, string Value)[] settings)
    {
        // The test host's lease is five seconds, so a slice is two and a slow batch would end a run early and queue its
        // successor. The handler is called directly here, so the lease it reads only sets the slice.
        var values = new Dictionary<string, string?> { ["Jobs:LeaseSeconds"] = "600" };
        foreach (var (key, value) in settings)
        {
            values[key] = value;
        }

        var config = new ConfigurationBuilder().AddConfiguration(host).AddInMemoryCollection(values).Build();
        return new ImportJobCommandHandler(scopes, Store, config, NullLogger<ImportJobCommandHandler>.Instance);
    }

    /// <summary>A scope factory that fails, standing in for a run that throws before any batch commits.</summary>
    private sealed class BrokenScopes : IServiceScopeFactory
    {
        public IServiceScope CreateScope() => throw new InvalidOperationException("the host is gone");
    }

    private async Task<Guid> BranchUserAsync(Guid branch)
    {
        var id = Guid.NewGuid();
        await using var session = Store.LightweightSession();
        session.Store(new User
        {
            Id = id, Username = $"bgb-{id:n}", Email = $"bgb-{id:n}@example.com", RoleIds = [SystemRoles.SuperAdminRoleId],
        });
        session.Store(new Membership
        {
            Id = Guid.NewGuid(), UserId = id, TenantSlug = Tenant.DefaultSlug, Status = MembershipStatus.Active,
            RoleIds = [SystemRoles.SuperAdminRoleId],
            Profile = new Dictionary<string, string> { ["branches"] = branch.ToString() },
        });
        await session.SaveChangesAsync(Ct);
        return id;
    }

    private async Task<List<Guid?>> BranchesOfAsync(string type)
    {
        await using var session = Store.QuerySession();
        var entries = await session.Query<Content>().Where(c => c.ContentType == type).ToListAsync(Ct);
        return entries.Select(c => c.BranchId).ToList();
    }

    private async Task StoreRoleAsync(Guid roleId, string type, bool createEnabled)
    {
        await using var session = Store.LightweightSession();
        session.Store(new Role
        {
            Id = roleId, Name = $"bg-editor-{roleId:n}",
            Permissions = [new ContentTypePermission { ContentTypeSlug = type, Create = new PermissionRule { Enabled = createEnabled } }],
        });
        await session.SaveChangesAsync(Ct);
    }

    /// <summary>The answer the cached resolver of this host gives, which an edit in another process does not touch.</summary>
    private async Task<bool> CachedCanCreateAsync(Guid userId, string type)
    {
        using var scope = _fixture.Services.CreateScope();
        var user = (await scope.ServiceProvider.GetRequiredService<IQuerySession>().LoadAsync<User>(userId, Ct))!;
        return await scope.ServiceProvider.GetRequiredService<IPermissionResolver>()
            .CanPerformActionAsync(user, type, "create", null, Ct);
    }

    private async Task SetTokensValidFromAsync(Guid userId, DateTime at)
    {
        await using var session = Store.LightweightSession();
        var user = (await session.LoadAsync<User>(userId, Ct))!;
        user.TokensValidFrom = at;
        session.Store(user);
        await session.SaveChangesAsync(Ct);
    }
}
