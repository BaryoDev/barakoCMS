using System.Collections;
using barakoCMS.Core.Search;
using barakoCMS.Extensions;
using barakoCMS.Infrastructure.Schema;
using barakoCMS.Infrastructure.Search;
using FluentAssertions;
using JasperFx;
using Marten;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Xunit;
using Lists = BarakoCMS.Tests.PublicListColumnsTests;
using Search = BarakoCMS.Tests.SearchSignaturesSchemaTests;

namespace BarakoCMS.Tests;

/// <summary>
/// The search-signatures command: it signs every entry, carries on after a stop, changes nothing
/// when run again, and reports what is there.
/// </summary>
[Collection("Integration2")]
public class SearchSignaturesCommandTests
{
    private const string Other = "acme";
    private const string Home = StorageConstants.DefaultTenantId;

    /// <summary>Changes when any row is written again.</summary>
    private const string Versions =
        "select string_agg(id::text || ' ' || xmin::text, ',' order by id) from public.barako_search_sigs";

    private const string Signed = "select count(*)::text from public.barako_search_sigs where sig is not null";

    private readonly IntegrationTestFixture _factory;

    public SearchSignaturesCommandTests(IntegrationTestFixture factory) => _factory = factory;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Every_entry_of_every_tenant_gets_the_signature_of_its_words(bool walled)
    {
        await using var host = await Lists.HostAsync(_factory, walled);
        var admin = Search.AdminOf(_factory, host);
        await Search.SeedAsync(host.Store);
        var odd = new[] { Search.Entry(""), Search.Entry("Ünïcode İstanbul café"), Search.Entry("no key") };
        await Search.SaveAsync(host.Store, Home, odd);
        // A row stored by 5.x may have no SearchText key at all.
        await Search.ExecuteAsync(admin,
            $"update public.mt_doc_contents set data = data - 'SearchText' where id = '{odd[2].Id}'");

        var (code, output) = await Search.CommandAsync(host);

        code.Should().Be(0, output);
        output.Should().Contain("signed     7").And.Contain($"tenant     {Other}: 1 entries, 0 unsigned, 0 stale");
        var rows = await RowsAsync(admin);
        rows.Should().HaveCount(7);
        rows.Count(r => r.Tenant == Other).Should().Be(1);
        foreach (var row in rows)
        {
            row.Version.Should().Be(SearchSignature.Version, row.Words);
            row.Md5.Should().Be(row.Words is null ? null : SearchSignature.TextMd5(row.Words));
            row.Sig.Cast<bool>().Should().Equal(SearchSignature.Sign(row.Words).Cast<bool>(), row.Words);
        }
    }

    [Fact]
    public async Task Running_it_again_writes_no_row()
    {
        await using var host = await Lists.HostAsync(_factory, walled: true);
        var admin = Search.AdminOf(_factory, host);
        await Search.SeedAsync(host.Store);
        (await Search.CommandAsync(host)).Code.Should().Be(0);
        var before = await Search.ScalarAsync(admin, Versions);

        var (code, output) = await Search.CommandAsync(host);

        code.Should().Be(0);
        output.Should().Contain("signed     0").And.NotContain("installed  tables");
        (await Search.ScalarAsync(admin, Versions)).Should().Be(before);
    }

    [Fact]
    public async Task A_stopped_fill_carries_on_where_it_left()
    {
        await using var host = await Lists.HostAsync(_factory, walled: false);
        var admin = Search.AdminOf(_factory, host);
        await Lists.SeedTypeAsync(host.Store, Home);
        var entries = Enumerable.Range(0, 6).Select(i => Search.Entry($"entry number {i}")).ToArray();
        await Search.SaveAsync(host.Store, Home, entries);
        await Search.ExecuteAsync(admin, $"begin; {SearchSignatures.InstallSql("public")}; commit");
        var middle = entries.Select(e => e.Id).OrderBy(id => id.ToString(), StringComparer.Ordinal).ElementAt(3);

        await using var holder = new NpgsqlConnection(admin);
        await holder.OpenAsync(Ct);
        await using var held = await holder.BeginTransactionAsync(Ct);
        await using (var hold = new NpgsqlCommand(
            $"select 1 from public.barako_search_sigs where id = '{middle}' for update", holder))
        {
            await hold.ExecuteNonQueryAsync(Ct);
        }

        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var output = new StringWriter();
        var run = SearchSignaturesCommand.RunAsync(
            host.Store, host.App.Services.GetRequiredService<IConfiguration>(), [], output, stop.Token);
        await WaitForBlockedAsync(admin);
        await stop.CancelAsync();

        (await run).Should().Be(1);
        output.ToString().Should().Contain("stopped");
        await held.RollbackAsync(Ct);
        (await Search.ScalarAsync(admin, Signed)).Should().Be("3", "each row is its own transaction");
        (await Search.ScalarAsync(admin, "select count(*)::text from public.barako_search_state")).Should().Be("0");

        var again = await Search.CommandAsync(host);

        again.Code.Should().Be(0, again.Output);
        again.Output.Should().Contain("signed     3");
        (await Search.ScalarAsync(admin, Signed)).Should().Be("6");
        (await Search.ScalarAsync(admin, "select count(*)::text from public.barako_search_sigs")).Should().Be("6");
    }

    [Fact]
    public async Task Status_says_what_is_there_and_changes_nothing()
    {
        await using var host = await Lists.HostAsync(_factory, walled: true);
        var admin = Search.AdminOf(_factory, host);
        var entries = await Search.SeedAsync(host.Store);

        var off = await Search.CommandAsync(host, "--status");

        off.Code.Should().Be(0);
        off.Output.Should().Contain("missing    table barako_search_sigs").And.Contain("off        ");
        (await Search.ScalarAsync(admin, "select (to_regclass('public.barako_search_sigs') is null)::text"))
            .Should().Be("true");

        (await Search.CommandAsync(host)).Code.Should().Be(0);
        await Lists.EditAsync(host.Store, entries[0].Id, c => c.SearchText = "new words");
        await Search.SaveAsync(host.Store, Home, Search.Entry("never signed"));
        var before = await Search.ScalarAsync(admin, Versions);

        var on = await Search.CommandAsync(host, "--status");

        on.Code.Should().Be(0);
        on.Output.Should().Contain("present    table barako_search_sigs")
            .And.Contain("present    trigger barako_search_sigs_ins")
            .And.Contain($"tenant     {Home}: 4 entries, 1 unsigned, 1 stale")
            .And.Contain($"tenant     {Other}: 1 entries, 0 unsigned, 0 stale")
            .And.Contain("ready      ");
        (await Search.ScalarAsync(admin, Versions)).Should().Be(before);
    }

    /// <summary>
    /// A data only restore with --disable-triggers ends in ENABLE TRIGGER ALL, which leaves a trigger on but not
    /// ALWAYS. Revert to see it red: let <c>InventoryAsync</c> count a trigger whose state is 'O' again.
    /// </summary>
    [Theory]
    [InlineData("enable")]
    [InlineData("disable")]
    public async Task Rows_loaded_while_the_triggers_did_not_fire_are_not_ready_until_the_command_runs(string left)
    {
        await using var host = await Lists.HostAsync(_factory, walled: true);
        var admin = Search.AdminOf(_factory, host);
        var entries = await Search.SeedAsync(host.Store);
        (await Search.CommandAsync(host)).Code.Should().Be(0);
        await Search.ExecuteAsync(admin, "alter table public.mt_doc_contents disable trigger all");
        await Search.SaveAsync(host.Store, Home, Search.Entry("a row that is missing"));
        await Lists.EditAsync(host.Store, entries[0].Id, c => c.SearchText = "a row that is stale");
        await Search.ExecuteAsync(admin, $"alter table public.mt_doc_contents {left} trigger all");

        var status = await Search.CommandAsync(host, "--status");

        status.Output.Should().Contain("missing    trigger barako_search_sigs_ins").And.NotContain("ready      ");
        (await SearchSignatures.ProblemsAsync(host.Store, Ct)).Should().NotBeEmpty();

        var (code, output) = await Search.CommandAsync(host);

        code.Should().Be(0, output);
        output.Should().Contain("installed  tables").And.Contain("signed     2").And.Contain("ready      ");
        (await Search.ScalarAsync(admin,
            "select string_agg(tgenabled::text, ',') from pg_trigger where tgname like 'barako\\_search%'"))
            .Should().Be("A,A,A,A");
        var rows = await RowsAsync(admin);
        rows.Should().HaveCount(5);
        foreach (var row in rows)
        {
            row.Md5.Should().Be(row.Words is null ? null : SearchSignature.TextMd5(row.Words), row.Words);
            row.Sig.Cast<bool>().Should().Equal(SearchSignature.Sign(row.Words).Cast<bool>(), row.Words);
        }
    }

    /// <summary>Revert to see it red: take the SearchText md5 out of the fill's UPDATE.</summary>
    [Fact]
    public async Task A_save_between_the_fill_reading_and_writing_leaves_the_row_for_the_next_run()
    {
        await using var host = await Lists.HostAsync(_factory, walled: false);
        var admin = Search.AdminOf(_factory, host);
        await Lists.SeedTypeAsync(host.Store, Home);
        var entry = Search.Entry("words read by the fill");
        await Search.SaveAsync(host.Store, Home, entry);
        await Search.ExecuteAsync(admin, $"begin; {SearchSignatures.InstallSql("public")}; commit");

        // The trigger of this save holds the signature row, so the fill reads the old words and then waits.
        await using var saver = new NpgsqlConnection(admin);
        await saver.OpenAsync(Ct);
        await using var save = await saver.BeginTransactionAsync(Ct);
        await using (var edit = new NpgsqlCommand(
            "update public.mt_doc_contents set data = jsonb_set(data, '{SearchText}', "
            + $"to_jsonb('words saved in between'::text)) where id = '{entry.Id}'", saver))
        {
            await edit.ExecuteNonQueryAsync(Ct);
        }

        var run = Search.CommandAsync(host);
        await WaitForBlockedAsync(admin);
        await save.CommitAsync(Ct);
        var first = await run;

        first.Code.Should().Be(0, first.Output);
        first.Output.Should().Contain("signed     0").And.Contain("1 unsigned");
        (await Search.ScalarAsync(admin, Signed)).Should().Be("0");

        var second = await Search.CommandAsync(host);

        second.Output.Should().Contain("signed     1");
        var row = (await RowsAsync(admin)).Single();
        row.Md5.Should().Be(SearchSignature.TextMd5("words saved in between"));
        row.Sig.Cast<bool>().Should().Equal(SearchSignature.Sign("words saved in between").Cast<bool>());
    }

    /// <summary>
    /// The store gives a command one second and a lock holds the read for three. Revert to see it red: take
    /// <c>CommandTimeout = 0</c> off the read named.
    /// </summary>
    [Theory]
    [InlineData("partitions")]
    [InlineData("count")]
    [InlineData("fill")]
    public async Task A_long_read_of_the_command_is_not_cut_off_by_the_driver(string read)
    {
        await using var host = await Lists.HostAsync(_factory, walled: false);
        var admin = Search.AdminOf(_factory, host);
        await Search.SeedAsync(host.Store);
        (await Search.CommandAsync(host)).Code.Should().Be(0);
        await Search.ExecuteAsync(admin, "update public.barako_search_sigs set sig_version = null");
        using var impatient = DocumentStore.For(
            new NpgsqlConnectionStringBuilder(admin) { CommandTimeout = 1 }.ConnectionString);

        await using var holder = new NpgsqlConnection(admin);
        await holder.OpenAsync(Ct);
        await using var held = await holder.BeginTransactionAsync(Ct);
        await using (var hold = new NpgsqlCommand(
            "lock table public.barako_search_sigs in access exclusive mode", holder))
        {
            await hold.ExecuteNonQueryAsync(Ct);
        }

        Task run = read switch
        {
            "partitions" => SearchSignatureFill.PartitionsAsync(impatient, enforced: false, Ct),
            "count" => SearchSignatureFill.CountAsync(impatient, Home, Ct),
            _ => SearchSignatureFill.FillAsync(impatient, Home, Ct),
        };
        await Task.Delay(TimeSpan.FromSeconds(3), Ct);
        await held.RollbackAsync(Ct);

        var finished = () => run;
        await finished.Should().NotThrowAsync();
    }

    [Fact]
    public async Task Repair_picks_up_entries_written_with_a_trigger_off()
    {
        await using var host = await Lists.HostAsync(_factory, walled: true);
        var admin = Search.AdminOf(_factory, host);
        var entries = await Search.SeedAsync(host.Store);
        (await Search.CommandAsync(host)).Code.Should().Be(0);
        await Search.ExecuteAsync(admin,
            "alter table public.mt_doc_contents disable trigger barako_search_sigs_upd");
        await Search.ExecuteAsync(admin,
            "alter table public.mt_doc_contents disable trigger barako_search_sigs_ins");
        await Lists.EditAsync(host.Store, entries[0].Id, c => c.SearchText = "written unseen");
        await Search.SaveAsync(host.Store, Home, Search.Entry("added unseen"));
        await Search.ExecuteAsync(admin,
            "alter table public.mt_doc_contents enable always trigger barako_search_sigs_upd; "
            + "alter table public.mt_doc_contents enable always trigger barako_search_sigs_ins");

        var plain = await Search.CommandAsync(host);
        plain.Output.Should().Contain("signed     0", "the rows never heard of either write")
            .And.Contain("search-signatures --repair", "the plain run cannot find them and says what does");

        var repaired = await Search.CommandAsync(host, "--repair");

        repaired.Code.Should().Be(0, repaired.Output);
        repaired.Output.Should().Contain("repaired").And.Contain("signed     2");
        var row = (await RowsAsync(admin)).Single(r => r.Id == entries[0].Id);
        row.Md5.Should().Be(SearchSignature.TextMd5("written unseen"));
    }

    [Fact]
    public async Task It_refuses_a_database_without_the_list_columns()
    {
        await using var host = await Lists.HostAsync(_factory, walled: false);
        var admin = Search.AdminOf(_factory, host);
        await Search.ExecuteAsync(admin,
            "alter index public.mt_doc_contents_idx_list rename to mt_doc_contents_idx_list_off");

        var (code, output) = await Search.CommandAsync(host);

        code.Should().Be(1);
        output.Should().Contain("refused").And.Contain("db-migrate");
        (await Search.ScalarAsync(admin, "select (to_regclass('public.barako_search_sigs') is null)::text"))
            .Should().Be("true");
    }

    [Fact]
    public async Task A_second_run_at_the_same_time_is_refused()
    {
        await using var host = await Lists.HostAsync(_factory, walled: false);
        var admin = Search.AdminOf(_factory, host);
        await using var first = new NpgsqlConnection(admin);
        await first.OpenAsync(Ct);
        await using (var hold = new NpgsqlCommand(
            $"select pg_advisory_lock({SearchSignaturesCommand.LockKey})", first))
        {
            await hold.ExecuteNonQueryAsync(Ct);
        }

        var (code, output) = await Search.CommandAsync(host);

        code.Should().Be(1);
        output.Should().Contain("refused").And.Contain("another");
        (await Search.ScalarAsync(admin, "select (to_regclass('public.barako_search_sigs') is null)::text"))
            .Should().Be("true");
    }

    [Fact]
    public async Task The_host_dispatches_the_command_and_refuses_an_unknown_argument()
    {
        await using var host = await Lists.HostAsync(_factory, walled: false);

        (await host.App.RunBarakoCommandsAsync(["search-signatures", "--status"])).Should().Be(0);
        (await host.App.RunBarakoCommandsAsync(["search-signatures", "--drop"])).Should().Be(1);
    }

    private static async Task WaitForBlockedAsync(string admin)
    {
        for (var attempt = 0; attempt < 200; attempt++)
        {
            var blocked = await Search.ScalarAsync(admin,
                "select exists (select 1 from pg_stat_activity where datname = current_database() "
                + "and wait_event_type = 'Lock' and query like 'UPDATE public.barako_search_sigs%')::text");
            if (blocked == "true")
            {
                return;
            }

            await Task.Delay(TimeSpan.FromMilliseconds(100), Ct);
        }

        throw new Xunit.Sdk.XunitException("The fill never waited for the held row.");
    }

    private sealed record Row(string Tenant, Guid Id, string? Words, Guid? Md5, short? Version, BitArray Sig);

    private static async Task<List<Row>> RowsAsync(string admin)
    {
        await using var connection = new NpgsqlConnection(admin);
        await connection.OpenAsync(Ct);
        await using var command = new NpgsqlCommand(
            "select s.tenant_id, s.id, c.data ->> 'SearchText', s.sig_md5, s.sig_version, s.sig "
            + "from public.barako_search_sigs s join public.mt_doc_contents c "
            + "on c.tenant_id = s.tenant_id and c.id = s.id", connection);
        var rows = new List<Row>();
        await using var reader = await command.ExecuteReaderAsync(Ct);
        while (await reader.ReadAsync(Ct))
        {
            rows.Add(new Row(
                reader.GetString(0), reader.GetGuid(1),
                await reader.IsDBNullAsync(2, Ct) ? null : reader.GetString(2),
                await reader.IsDBNullAsync(3, Ct) ? null : reader.GetGuid(3),
                await reader.IsDBNullAsync(4, Ct) ? null : reader.GetInt16(4),
                reader.GetFieldValue<BitArray>(5)));
        }

        return rows;
    }
}
