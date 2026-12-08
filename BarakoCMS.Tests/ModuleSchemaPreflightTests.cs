// Aliased: Microsoft.Extensions.DependencyInjection also ships a ServiceCollectionExtensions.
using Host = barakoCMS.Extensions.ServiceCollectionExtensions;
using System.Collections.Concurrent;
using barakoCMS.Extensions;
using barakoCMS.Models;
using barakoCMS.Modules;
using FluentAssertions;
using JasperFx;
using Marten;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Serilog;
using Serilog.Context;
using Serilog.Core;
using Serilog.Events;
using Weasel.Core;
using Xunit;

namespace BarakoCMS.Tests;

/// <summary>
/// The schema preflight from issue #519: before anything is applied, the host works out what each
/// module wants from the database and refuses by name when a CreateOnly store would refuse it.
/// </summary>
/// <remarks>
/// Each case builds its own container through <c>AddBarakoCMS</c> with discovery off and one
/// probe module, against the shared fixture database, and calls the preflight directly. Nothing
/// here applies schema, so the shared database is read and never changed. The probes are private
/// nested types, which discovery ignores, so no other host in the suite picks them up.
/// </remarks>
[Collection("IntegrationSerial")]
public class ModuleSchemaPreflightTests
{
    private readonly IntegrationTestFixture _factory;

    public ModuleSchemaPreflightTests(IntegrationTestFixture factory) => _factory = factory;

    private sealed class OwnDocumentsProbe : IBarakoModule
    {
        public const string ModuleName = "Own Documents Probe";
        public const string TableAlias = "preflight_probe_documents";
        public string Name => ModuleName;

        public void ConfigureSchema(IModuleSchema schema) =>
            schema.For<PreflightProbeDocument>().DocumentAlias(TableAlias).Index(x => x.Label);
    }

    public sealed class PreflightProbeDocument
    {
        public Guid Id { get; set; }
        public string Label { get; set; } = string.Empty;
    }

    /// <summary>
    /// A module's own table whose declaration changes between boots: first without the index, then
    /// with it, which is what a module upgrade that adds an index looks like to the database.
    /// </summary>
    private sealed class OwnExistingTableProbe(bool withIndex) : IBarakoModule
    {
        public const string ModuleName = "Own Existing Table Probe";
        public const string TableAlias = ExistingTableAlias;
        public string Name => ModuleName;

        public void ConfigureSchema(IModuleSchema schema)
        {
            var mapping = schema.For<PreflightExistingDocument>().DocumentAlias(TableAlias);
            if (withIndex)
                mapping.Index(x => x.Label);
        }
    }

    public sealed class PreflightExistingDocument
    {
        public Guid Id { get; set; }
        public string Label { get; set; } = string.Empty;
    }

    private ServiceProvider Build(IBarakoModule module, AutoCreate autoCreate, string? preflight = null) =>
        Build(m =>
        {
            m.Discover = false;
            m.Add(module);
        }, autoCreate, preflight);

    private ServiceProvider Build(
        Action<BarakoModuleBuilder> modules, AutoCreate autoCreate, string? preflight = null, string? enabled = null)
    {
        var pairs = new Dictionary<string, string?>
        {
            ["ConnectionStrings:DefaultConnection"] = _factory.ConnectionString,
            ["JWT:Key"] = "test-super-secret-key-that-is-at-least-32-chars-long",
        };
        if (preflight is not null)
            pairs[ModuleSchemaPreflight.EnabledKey] = preflight;
        if (enabled is not null)
            pairs[ModuleEnablement.EnabledKey] = enabled;

        var config = new ConfigurationBuilder().AddInMemoryCollection(pairs).Build();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IConfiguration>(config);
        Host.AddBarakoCMS(services.AsDevelopmentHost(), config, modules);

        // The fixture sets ASPNETCORE_ENVIRONMENT=Development for the process, which picks
        // CreateOrUpdate inside AddBarakoCMS; IConfigureMarten runs after that and wins.
        services.ConfigureMarten(opts => opts.AutoCreateSchemaObjects = autoCreate);
        return services.BuildServiceProvider();
    }

    public const string ExistingTableAlias = "preflight_probe_existing";

    private static string ExistingTable => "public.mt_doc_" + OwnExistingTableProbe.TableAlias;

    /// <summary>
    /// Creates the probe's table without its index, so a boot that declares the index sees a change
    /// to a table that exists. Disposing drops the table again.
    /// </summary>
    private async Task<IAsyncDisposable> ArrangeExistingTableAsync(CancellationToken ct)
    {
        await using (var first = Build(new OwnExistingTableProbe(withIndex: false), AutoCreate.All))
        {
            var store = first.GetRequiredService<IDocumentStore>();
            await store.Storage.Database.EnsureStorageExistsAsync(typeof(PreflightExistingDocument), ct);
        }

        return new DropTable(_factory.ConnectionString, ExistingTable);
    }

    private sealed class DropTable(string connectionString, string table) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync()
        {
            await using var connection = new Npgsql.NpgsqlConnection(connectionString);
            await connection.OpenAsync();
            await using var drop = new Npgsql.NpgsqlCommand($"drop table if exists {table}", connection);
            await drop.ExecuteNonQueryAsync();
        }
    }

    /// <summary>
    /// A module nobody added by hand: it is found in the dependency context, the way a package
    /// reference installs a third-party module, and still gets the check at load time (#552).
    /// </summary>
    [Fact]
    public async Task A_discovered_module_that_changes_an_existing_table_of_its_own_is_refused_under_CreateOnly_and_named()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var table = await ArrangeExistingTableAsync(ct);
        using var reach = DiscoverableProbeModule.IndexItsOwnExistingTable();
        await using var provider = Build(m => m.Discover = true, AutoCreate.CreateOnly,
            enabled: DiscoverableProbeModule.ModuleName);
        provider.GetServices<IBarakoModule>().Should().ContainSingle(m => m is DiscoverableProbeModule,
            "nothing added it, so discovery is the only way it got here");

        var act = () => provider.PreflightModuleSchemaAsync(ct);

        var refusal = (await act.Should().ThrowAsync<InvalidOperationException>()).Which.Message;
        refusal.Should().Contain(DiscoverableProbeModule.ModuleName);
        refusal.Should().Contain(ExistingTable);
    }

    [Fact]
    public async Task A_discovered_module_that_changes_nothing_passes_under_CreateOnly()
    {
        await using var provider = Build(m => m.Discover = true, AutoCreate.CreateOnly,
            enabled: DiscoverableProbeModule.ModuleName);
        provider.GetServices<IBarakoModule>().Should().ContainSingle(m => m is DiscoverableProbeModule);

        await provider.Invoking(p => p.PreflightModuleSchemaAsync(TestContext.Current.CancellationToken))
            .Should().NotThrowAsync("the refusal above comes from the module's change, not from discovery itself");

        var finding = provider.GetRequiredService<ModuleSchemaReport>().For(DiscoverableProbeModule.ModuleName);
        finding.Should().NotBeNull("the discovered module was preflighted");
        finding!.Changes.Should().BeEmpty();
    }

    /// <summary>
    /// The table is created by one boot and altered by the next, so the second sees an Update.
    /// </summary>
    [Fact]
    public async Task A_module_that_adds_an_index_to_its_own_existing_table_is_refused_under_CreateOnly_and_named()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var arranged = await ArrangeExistingTableAsync(ct);
        await using var provider = Build(new OwnExistingTableProbe(withIndex: true), AutoCreate.CreateOnly);

        var act = () => provider.PreflightModuleSchemaAsync(ct);

        var refusal = (await act.Should().ThrowAsync<InvalidOperationException>()).Which.Message;
        refusal.Should().Contain(OwnExistingTableProbe.ModuleName, "the operator needs to know which module to look at");
        refusal.Should().Contain(ExistingTable, "and which object it wants to change");
        refusal.Should().Contain("AutoCreate.CreateOnly", "and which policy refused it");
        refusal.Should().Contain("AutoCreate.CreateOrUpdate", "and what would allow it");
        refusal.Should().Contain(ModuleSchemaPreflight.EnabledKey, "and how to switch the check off");
        var finding = provider.GetRequiredService<ModuleSchemaReport>().For(OwnExistingTableProbe.ModuleName);
        finding.Should().NotBeNull();
        finding!.State.Should().Be(ModuleSchemaState.NeedsMigration);
        finding.NewObjects.Should().BeEmpty("the table already exists");
        finding.Changes.Should().ContainSingle()
            .Which.Should().Match<ModuleSchemaChange>(c => c.Name == ExistingTable && c.Difference == SchemaPatchDifference.Update);
        provider.GetRequiredService<ModuleSchemaReport>().For(ModuleSchemaPreflight.CoreName)!.Changes
            .Should().BeEmpty("the change is the module's");
    }

    [Fact]
    public async Task A_module_that_leaves_its_own_existing_table_alone_passes_under_CreateOnly()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var table = new DropTable(_factory.ConnectionString, ExistingTable);
        await using (var first = Build(new OwnExistingTableProbe(withIndex: true), AutoCreate.All))
        {
            var store = first.GetRequiredService<IDocumentStore>();
            await store.Storage.Database.EnsureStorageExistsAsync(typeof(PreflightExistingDocument), ct);
        }

        await using var provider = Build(new OwnExistingTableProbe(withIndex: true), AutoCreate.CreateOnly);

        await provider.Invoking(p => p.PreflightModuleSchemaAsync(ct)).Should().NotThrowAsync();

        var finding = provider.GetRequiredService<ModuleSchemaReport>().For(OwnExistingTableProbe.ModuleName);
        finding.Should().NotBeNull();
        finding!.Changes.Should().BeEmpty("the declaration matches the table");
        finding.NewObjects.Should().BeEmpty();
    }

    /// <summary>
    /// The published image runs BarakoCMS.Suite.dll, so a command naming barakoCMS.dll does not exist
    /// on the artifact an operator has. Handing the command to the image's own entrypoint does (#662).
    /// </summary>
    [Fact]
    public async Task The_refusal_names_a_db_patch_command_that_runs_against_the_published_image()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var table = await ArrangeExistingTableAsync(ct);
        await using var provider = Build(new OwnExistingTableProbe(withIndex: true), AutoCreate.CreateOnly);

        var act = () => provider.PreflightModuleSchemaAsync(ct);

        var refusal = (await act.Should().ThrowAsync<InvalidOperationException>()).Which.Message;
        refusal.Should().Contain("<image> db-patch /out/upgrade.sql", "the command is handed to the image's own entrypoint");
        refusal.Should().NotContain("barakoCMS.dll", "that assembly is not the published image's entrypoint");
    }

    /// <summary>
    /// The ledger knows which shipped migrations a database has not had (#901). A refusal that only
    /// says "needs a migration" leaves the operator to work out which file; this names it, and only
    /// for the module that is refused.
    /// </summary>
    [Fact]
    public void The_refusal_names_the_pending_migrations_of_the_module_it_refuses()
    {
        var findings = new Dictionary<string, ModuleSchemaFinding>
        {
            ["Files"] = new("Files", [], [new ModuleSchemaChange("public.mt_doc_stored_files", SchemaPatchDifference.Update)]),
            ["Forms"] = new("Forms", ["public.mt_doc_public_forms"], []),
        };
        var pending = new Dictionary<string, IReadOnlyList<string>>
        {
            ["Files"] = ["4.2.0/stored-files-parent-index"],
            ["Forms"] = ["4.2.0/forms-public-forms"],
        };

        var withLedger = () => ModuleSchemaPreflight.AssertAllowed(findings, AutoCreate.CreateOnly, pending);
        var withoutLedger = () => ModuleSchemaPreflight.AssertAllowed(findings, AutoCreate.CreateOnly);

        var refusal = withLedger.Should().Throw<InvalidOperationException>().Which.Message;
        refusal.Should().Contain("Files: 4.2.0/stored-files-parent-index", "the operator needs the id, not only the object");
        refusal.Should().Contain("db-migrate", "and the command that applies it");
        refusal.Should().Contain("<image> db-patch /out/upgrade.sql", "the route for a change no shipped file covers stays");
        refusal.Should().NotContain("forms-public-forms", "Forms only wants a new table, so it is not refused and not named");
        withoutLedger.Should().Throw<InvalidOperationException>()
            .Which.Message.Should().NotContain("db-migrate", "with nothing pending there is no file to point at");
    }

    [Fact]
    public async Task The_same_module_passes_under_AutoCreate_All()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var table = await ArrangeExistingTableAsync(ct);
        await using var provider = Build(new OwnExistingTableProbe(withIndex: true), AutoCreate.All);

        await provider.Invoking(p => p.PreflightModuleSchemaAsync(ct))
            .Should().NotThrowAsync("All applies every delta, so nothing is refused");

        // Off by default on a store that would apply the change anyway, so nothing was computed.
        provider.GetRequiredService<ModuleSchemaReport>().Computed.Should().BeFalse();
    }

    /// <summary>
    /// The endpoint's needs-migration state is only ever visible here: a CreateOnly store refuses
    /// to boot instead, so a developer runs the check on a store that applies the change and reads
    /// off what production would have refused.
    /// </summary>
    [Fact]
    public async Task Switched_on_under_All_the_change_is_reported_against_the_module_rather_than_refused()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var table = await ArrangeExistingTableAsync(ct);
        await using var provider = Build(new OwnExistingTableProbe(withIndex: true), AutoCreate.All, preflight: "true");

        await provider.PreflightModuleSchemaAsync(ct);

        var report = provider.GetRequiredService<ModuleSchemaReport>();
        report.Computed.Should().BeTrue();
        var finding = report.For(OwnExistingTableProbe.ModuleName);
        finding.Should().NotBeNull();
        finding!.State.Should().Be(ModuleSchemaState.NeedsMigration);
        finding.Changes.Should().ContainSingle()
            .Which.Should().Match<ModuleSchemaChange>(c => c.Name == ExistingTable);
        report.For(ModuleSchemaPreflight.CoreName)!.Changes.Should().BeEmpty("the change is the module's, not core's");
    }

    [Fact]
    public async Task A_module_with_only_new_documents_passes_under_CreateOnly()
    {
        await using var provider = Build(new OwnDocumentsProbe(), AutoCreate.CreateOnly);

        await provider.Invoking(p => p.PreflightModuleSchemaAsync(TestContext.Current.CancellationToken))
            .Should().NotThrowAsync("CreateOnly creates a missing table with its indexes");

        var finding = provider.GetRequiredService<ModuleSchemaReport>().For(OwnDocumentsProbe.ModuleName);
        finding.Should().NotBeNull();
        finding!.State.Should().Be(ModuleSchemaState.Ready);
        finding.NewObjects.Should().ContainSingle(n => n.EndsWith(OwnDocumentsProbe.TableAlias));
        finding.Changes.Should().BeEmpty();
    }

    [Fact]
    public async Task The_flag_off_lets_the_change_through_to_Marten_regardless()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var table = await ArrangeExistingTableAsync(ct);
        await using var provider = Build(new OwnExistingTableProbe(withIndex: true), AutoCreate.CreateOnly, preflight: "false");

        await provider.Invoking(p => p.PreflightModuleSchemaAsync(ct))
            .Should().NotThrowAsync("false keeps today's behaviour, where Marten refuses on apply");

        provider.GetRequiredService<ModuleSchemaReport>().Computed.Should().BeFalse();
    }

    [Fact]
    public async Task It_logs_one_line_per_module_naming_what_it_wants()
    {
        await using var provider = Build(new OwnDocumentsProbe(), AutoCreate.CreateOnly);
        var sink = new CollectingSink();

        using (sink.Installed())
        {
            await provider.PreflightModuleSchemaAsync(TestContext.Current.CancellationToken);
        }

        var lines = sink.Events.Where(e => e.Level == LogEventLevel.Information).Select(e => e.RenderMessage()).ToList();
        lines.Should().ContainSingle(l => l.Contains(OwnDocumentsProbe.ModuleName))
            .Which.Should().Contain(OwnDocumentsProbe.TableAlias);
        // Serilog quotes string properties when it renders, so match on the pieces.
        lines.Should().ContainSingle(l => l.Contains("\"core\" schema:"), "core gets its own line");
    }

    /// <summary>
    /// Serilog's static logger is process-wide and other collections log through it, so this only
    /// keeps events carrying a marker pushed for the duration of the test.
    /// </summary>
    private sealed class CollectingSink : ILogEventSink
    {
        private const string Marker = "PreflightTest";
        private readonly string _id = Guid.NewGuid().ToString("N");
        private readonly ConcurrentQueue<LogEvent> _events = new();

        public IReadOnlyCollection<LogEvent> Events => _events;

        public void Emit(LogEvent logEvent)
        {
            if (logEvent.Properties.TryGetValue(Marker, out var value)
                && value is ScalarValue { Value: string id } && id == _id)
            {
                _events.Enqueue(logEvent);
            }
        }

        public IDisposable Installed()
        {
            var previous = Log.Logger;
            Log.Logger = new LoggerConfiguration().Enrich.FromLogContext().WriteTo.Sink(this).CreateLogger();
            return new Restore(previous, LogContext.PushProperty(Marker, _id));
        }

        private sealed class Restore(Serilog.ILogger previous, IDisposable scope) : IDisposable
        {
            public void Dispose()
            {
                scope.Dispose();
                Log.Logger = previous;
            }
        }
    }
}
