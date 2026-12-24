using barakoCMS.Infrastructure.Migrations;
using barakoCMS.Infrastructure.Partitioning;
using barakoCMS.Infrastructure.Schema;
using barakoCMS.Infrastructure.Search;
using barakoCMS.Modules;
using Marten;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Serilog;
using System.Runtime.InteropServices;

namespace barakoCMS.Extensions;

public static class BarakoCommandExtensions
{
    /// <summary>
    /// The last line of a host's <c>Program.cs</c>: runs <c>db-migrate</c> when that is the first
    /// argument, serves when the first argument is a flag, and otherwise hands over to JasperFx, which runs <c>db-assert</c>, <c>db-patch</c>
    /// and <c>db-apply</c>, or serves when no command was named.
    /// </summary>
    /// <returns>The process exit code. A failed command is a return value, not an exception.</returns>
    public static async Task<int> RunBarakoCommandsAsync(this IHost host, string[] args)
    {
        ArgumentNullException.ThrowIfNull(host);
        ArgumentNullException.ThrowIfNull(args);

        // Flags with no command mean serve. JasperFx reads them as arguments to a command and exits
        // on one it does not know, such as the --HTTP_PORTS= WebApplicationFactory passes when the
        // environment sets ASPNETCORE_HTTP_PORTS. The host reads its flags through configuration.
        if (args.Length > 0 && args[0].StartsWith('-'))
        {
            await host.RunAsync();
            return 0;
        }

        if (PartitionCommand.IsNamed(args))
        {
            var partitionStore = host.Services.GetRequiredService<IDocumentStore>();
            var partitionConfiguration = host.Services.GetRequiredService<IConfiguration>();
            return await RunInterruptibleAsync(token => PartitionCommand.RunAsync(
                partitionStore, partitionConfiguration, args[1..], Console.Out, token));
        }

        if (SearchSignaturesCommand.IsNamed(args))
        {
            var searchStore = host.Services.GetRequiredService<IDocumentStore>();
            var searchConfiguration = host.Services.GetRequiredService<IConfiguration>();
            return await RunInterruptibleAsync(token => SearchSignaturesCommand.RunAsync(
                searchStore, searchConfiguration, args[1..], Console.Out, token));
        }

        if (!MigrationCommand.IsNamed(args))
        {
            // db-apply creates the schema on an empty database just as a start does, so it owes that
            // database the same ledger rows, and for the same reason: written first.
            if (args.Length > 0 && args[0] == "db-apply")
            {
                await host.Services.ReconcileMigrationLedgerAsync(
                    host.Services.GetRequiredService<IDocumentStore>());
            }

            if (args.Length > 0 && args[0] == "db-assert" && await HasOtherExtrasAsync(host))
                return 1;

            return await RunJasperFxAsync(host, args);
        }

        var store = host.Services.GetRequiredService<IDocumentStore>();
        var shipped = ShippedMigrations.Discover(EnabledModules(host.Services));
        var configuration = host.Services.GetService<IConfiguration>();
        return await RunInterruptibleAsync(token => MigrationCommand.RunAsync(
            LedgerFor(store, configuration), shipped, args[1..], Console.Out, token, store, configuration));
    }

    // Asked before JasperFx runs db-assert, which does not see them and disposes the host.
    private static async Task<bool> HasOtherExtrasAsync(IHost host)
    {
        try
        {
            var store = host.Services.GetRequiredService<IDocumentStore>();
            var extras = await SlugKey.OtherExtrasAsync(store, CancellationToken.None);
            if (extras.Count == 0)
                return false;

            Console.Error.WriteLine(
                $"{SlugKey.TableName(store.Options.DatabaseSchemaName)} holds what this build does not declare: "
                + $"{string.Join(", ", extras)}. Drop each one, or declare it, then run db-assert again.");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Console.Error.WriteLine($"db-assert could not read the content table: {ex.Message}");
        }

        return true;
    }

    /// <summary>
    /// Runs a command with a token that Ctrl+C and the SIGTERM that <c>docker stop</c> sends cancel.
    /// </summary>
    /// <remarks>
    /// The host is never started for a command, so nothing else is listening for these. Without a
    /// token, Ctrl+C or <c>docker stop</c> ends this process and leaves the server working through
    /// the statement it was already sent, holding its locks.
    /// </remarks>
    private static async Task<int> RunInterruptibleAsync(Func<CancellationToken, Task<int>> run)
    {
        using var stop = new CancellationTokenSource();
        void Stop()
        {
            try
            {
                stop.Cancel();
            }
            catch (ObjectDisposedException)
            {
                // The command had already finished.
            }
        }

        ConsoleCancelEventHandler onInterrupt = (_, e) =>
        {
            e.Cancel = true;
            Stop();
        };
        Console.CancelKeyPress += onInterrupt;
        using var onTerminate = PosixSignalRegistration.Create(PosixSignal.SIGTERM, context =>
        {
            context.Cancel = true;
            Stop();
        });

        try
        {
            return await run(stop.Token);
        }
        finally
        {
            Console.CancelKeyPress -= onInterrupt;
        }
    }

    /// <summary>
    /// Brings the ledger and a starting host into agreement, and says which migrations have not run.
    /// </summary>
    /// <remarks>
    /// On a database nothing has started against, every shipped migration is recorded as baselined
    /// before the schema is created. On any other database this only reads, and logs one warning
    /// when the ledger does not match the build. It never runs a migration and never stops a start:
    /// a ledger that cannot be read is a warning, because a host that booted yesterday has to boot
    /// today.
    /// </remarks>
    /// <returns>Pending migration ids by owner, for the schema preflight's refusal.</returns>
    internal static async Task<IReadOnlyDictionary<string, IReadOnlyList<string>>> ReconcileMigrationLedgerAsync(
        this IServiceProvider services, IDocumentStore store, CancellationToken ct = default)
    {
        var none = new Dictionary<string, IReadOnlyList<string>>();
        try
        {
            var shipped = ShippedMigrations.Discover(EnabledModules(services));
            if (shipped.Count == 0)
                return none;

            var ledger = LedgerFor(store, services.GetService<IConfiguration>());
            if (!ledger.SchemaSupported)
            {
                Log.Warning(
                    "This store keeps its tables in schema {Schema}. The migration ledger and the shipped migrations name public, so this start neither reads nor writes the ledger.",
                    ledger.SchemaName);
                return none;
            }
            var baselined = await ledger.BaselineIfFreshAsync(shipped, ct);
            if (baselined is null)
            {
                Log.Warning("A db-migrate run holds the migration lock, so this start did not read the migration ledger.");
                return none;
            }

            if (baselined.Count > 0)
            {
                Log.Information(
                    "New database: recorded {Count} shipped migration(s) as baselined. This start creates the schema they would have changed.",
                    baselined.Count);
                return none;
            }

            var status = await ledger.StatusAsync(shipped, ct);
            if (status.Current)
                return none;

            var pending = status.In(MigrationState.Pending);
            Log.Warning(
                "The migration ledger does not match this build. Pending: [{Pending}]. Not needed and not yet recorded: [{NotNeeded}]. "
                + "Changed since they were recorded: [{Changed}]. Run this image with db-migrate in place of a normal start. See docs/migrations.md.",
                string.Join(", ", pending.Select(l => l.Migration.Key)),
                string.Join(", ", status.In(MigrationState.NotNeeded).Select(l => l.Migration.Key)),
                string.Join(", ", status.In(MigrationState.Changed).Select(l => l.Migration.Key)));

            return pending
                .GroupBy(l => l.Migration.Owner, StringComparer.Ordinal)
                .ToDictionary(g => g.Key, g => (IReadOnlyList<string>)g.Select(l => l.Migration.Id).ToList(), StringComparer.Ordinal);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Log.Warning(ex, "The migration ledger could not be read, so this start does not know which migrations are pending. Run db-migrate --status to see why.");
            return none;
        }
    }

    private static List<IBarakoModule> EnabledModules(IServiceProvider services)
    {
        using var scope = services.CreateScope();
        return scope.ServiceProvider.GetServices<IBarakoModule>().ToList();
    }

    // The store's own connection object, not one rebuilt from its ConnectionString: Npgsql takes the
    // password out of that string unless Persist Security Info is set.
    private static MigrationLedger LedgerFor(IDocumentStore store, IConfiguration? configuration) =>
        new(() => store.Storage.Database.CreateConnection(),
            $"barakoCMS {typeof(MigrationLedger).Assembly.GetName().Version}",
            store.Options.DatabaseSchemaName,
            configuration);

    /// <summary>
    /// JasperFx opens every dll next to the host to look for its extension attribute. A dll the
    /// host's deps.json does not list, such as the xunit assemblies in a test output, can name an
    /// assembly that is not there, and reading its attributes throws out of the scan. JasperFx has
    /// no option to skip the scan (CommandFactory.RegisterCommandsFromExtensionAssemblies, called
    /// from ApplyFactoryDefaults), so that one failure is reported here. Any other exception passes.
    /// </summary>
    private static async Task<int> RunJasperFxAsync(IHost host, string[] args)
    {
        try
        {
            return await JasperFx.CommandLineHostingExtensions.RunJasperFxCommands(host, args);
        }
        catch (Exception ex) when (IsExtensionScanFailure(ex))
        {
            var missing = ex switch
            {
                FileNotFoundException file => file.FileName,
                FileLoadException file => file.FileName,
                BadImageFormatException image => image.FileName,
                _ => null,
            };
            var reason = $"JasperFx could not read an assembly in {AppContext.BaseDirectory} while looking for " +
                         $"command extensions: {missing ?? ex.Message}";
            const string advice =
                "The folder holds an assembly the host's deps.json does not list. Run the command from a publish output.";
            Console.Error.WriteLine(reason);
            Console.Error.WriteLine(advice);
            // The console lines above skip the file and remote sinks, so log it too. The exception goes
            // in by type only: its stack trace is the dump this handler exists to replace.
            Log.Fatal("{Reason} {Advice} ({ExceptionType})", reason, advice, ex.GetType().Name);
            return 1;
        }
    }

    private static bool IsExtensionScanFailure(Exception ex) =>
        ex is FileNotFoundException or FileLoadException or BadImageFormatException
        && ex.StackTrace?.Contains("RegisterCommandsFromExtensionAssemblies", StringComparison.Ordinal) == true;
}
