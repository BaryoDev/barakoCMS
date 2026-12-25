using barakoCMS.Infrastructure.Schema;
using FluentAssertions;
using Npgsql;
using Xunit;
using Lists = BarakoCMS.Tests.PublicListColumnsTests;
using Search = BarakoCMS.Tests.SearchSignaturesSchemaTests;

namespace BarakoCMS.Tests;

/// <summary>
/// The lock the search signature install takes on the content table with the tenant wall off, on a
/// first install and on one that finds its triggers.
/// </summary>
[Collection("Integration2")]
public class SearchSignaturesInstallLockTests
{
    private const string ContentLocks =
        "select coalesce(string_agg(mode || ' ' || granted::text, ',' order by mode), '') from pg_locks "
        + "where relation = 'public.mt_doc_contents'::regclass and pid = ";

    private readonly IntegrationTestFixture _factory;

    public SearchSignaturesInstallLockTests(IntegrationTestFixture factory) => _factory = factory;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static string Install => SearchSignatures.InstallSql("public");

    /// <summary>Revert to see it red: take the trigger check out of the lock the install takes first.</summary>
    [Fact]
    public async Task An_install_that_finds_its_triggers_takes_the_strongest_lock_first()
    {
        await using var host = await Lists.HostAsync(_factory, walled: false);
        var admin = Search.AdminOf(_factory, host);
        await Search.SeedAsync(host.Store);
        await Search.ExecuteAsync(admin, $"begin; {Install}; commit");

        await using var reader = await OpenAsync(admin);
        await RunAsync(reader, "begin; select count(*) from public.mt_doc_contents");
        await using var installer = await OpenAsync(admin);
        var install = RunAsync(installer, $"begin; {Install}; commit");

        var locks = await WaitingLocksAsync(admin, installer.ProcessID, install);
        await RunAsync(reader, "rollback");
        await install;

        locks.Should().Be("AccessExclusiveLock false",
            "a weaker lock held while it waits for this one can deadlock with a reader that then writes");
    }

    [Fact]
    public async Task A_first_install_with_the_wall_off_lets_reads_go_on()
    {
        await using var host = await Lists.HostAsync(_factory, walled: false);
        var admin = Search.AdminOf(_factory, host);
        await Search.SeedAsync(host.Store);
        await using var installer = await OpenAsync(admin);
        await RunAsync(installer, $"begin; {Install}");

        // NOWAIT fails at once where a read would have queued behind the install.
        await Search.ExecuteAsync(admin,
            "begin; lock table public.mt_doc_contents in access share mode nowait; "
            + "select count(*) from public.mt_doc_contents; commit");

        await RunAsync(installer, "rollback");
    }

    private static async Task<NpgsqlConnection> OpenAsync(string connectionString)
    {
        var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(Ct);
        return connection;
    }

    private static async Task RunAsync(NpgsqlConnection connection, string sql)
    {
        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync(Ct);
    }

    /// <summary>The content table locks of a session, held and asked for, once one of them is waiting.</summary>
    private static async Task<string> WaitingLocksAsync(string admin, int pid, Task running)
    {
        for (var attempt = 0; attempt < 200; attempt++)
        {
            var locks = await Search.ScalarAsync(admin, ContentLocks + pid);
            if (locks.Contains("false", StringComparison.Ordinal))
            {
                return locks;
            }

            if (running.IsCompleted)
            {
                await running;
                break;
            }

            await Task.Delay(TimeSpan.FromMilliseconds(100), Ct);
        }

        throw new Xunit.Sdk.XunitException("The install never waited for the content table.");
    }
}
