// Aliased: Microsoft.Extensions.DependencyInjection also ships a ServiceCollectionExtensions.
using Host = barakoCMS.Extensions.ServiceCollectionExtensions;
using System.Reflection;
using System.Text.RegularExpressions;
using barakoCMS.Features.Tenants.TenantDocuments;
using barakoCMS.Models;
using barakoCMS.Modules;
using FluentAssertions;
using JasperFx.MultiTenancy;
using Marten;
using Marten.Schema;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace BarakoCMS.Tests;

/// <summary>
/// Every table that holds a tenant's rows is in the one list that export, erase and archive read, or
/// is said, with a reason, not to hold them (#897). A row missed here survives an erase, so a document
/// type added later fails these until someone has decided which it is.
/// </summary>
/// <remarks>
/// The scan builds the store the host builds, with the core and every module project under the
/// repository root, against an address nothing listens on. Building a store opens no connection, so
/// no database is needed and the whole list is read from what the store maps. A per tenant (conjoined)
/// document is listed by the store itself and needs no declaration, so only the documents shared by
/// every tenant can be missing.
/// </remarks>
public class TenantDocumentInventoryTests
{
    private static readonly Regex TenantNamed = new("^(Tenant|Club)(Id|Slug|Slugs|Handle)?$", RegexOptions.CultureInvariant);

    private static readonly Regex ImplementsModule = new(@"\bclass\s+\w+[^{;]*:[^{;]*\bIBarakoModule\b", RegexOptions.CultureInvariant);

    private static readonly Regex RegistersDocuments = new(@"\bschema\s*\.\s*For<", RegexOptions.CultureInvariant);

    /// <summary>
    /// Documents with a member named for a tenant that are still not a tenant's rows, each with why.
    /// The test fails when an entry stops needing its line.
    /// </summary>
    private static readonly Dictionary<Type, string> NamedForATenantButNotOwned = new()
    {
        [typeof(barakoCMS.Models.OtpCode)] =
            "TenantSlug names the tenant a code may be spent in; the code is a ten-minute secret for an email address, so it is neither exported nor kept with a tenant's rows, and an erased tenant's codes expire on their own",
        [typeof(BarakoCMS.FeatureFlags.FeatureFlag)] =
            "TenantSlugs lists the tenants a flag applies to; the flag is one definition for the deployment. An erase takes the slug out of that list (FeatureFlagTenantEraseCleanup)",
    };

    private sealed record Scan(
        ServiceProvider Provider,
        DocumentStore Store,
        TenantDocumentInventory Inventory,
        IReadOnlyList<ModuleProject> Projects);

    private sealed record ModuleProject(string Name, Assembly Assembly, bool RegistersDocuments, IReadOnlyList<IBarakoModule> Modules);

    private static readonly Lazy<Scan> Built = new(() => Build());

    /// <param name="switchedOff">The name of a module to leave out of <c>BarakoCMS:Modules:Enabled</c>, so it is installed and off.</param>
    private static Scan Build(string? switchedOff = null)
    {
        var projects = ModuleProjects();
        var settings = new Dictionary<string, string?>
        {
            ["ConnectionStrings:DefaultConnection"] = "Host=127.0.0.1;Port=1;Database=none;Username=none;Password=none;Timeout=1",
            ["JWT:Key"] = "test-super-secret-key-that-is-at-least-32-chars-long",
        };
        if (switchedOff is not null)
        {
            var on = projects.SelectMany(p => p.Modules).Select(m => m.Name).Where(n => n != switchedOff).ToList();
            on.Should().NotBeEmpty().And.HaveCount(projects.SelectMany(p => p.Modules).Count() - 1, $"{switchedOff} is one of the modules");
            for (var i = 0; i < on.Count; i++)
            {
                settings[$"{ModuleEnablement.EnabledKey}:{i}"] = on[i];
            }
        }

        var config = new ConfigurationBuilder().AddInMemoryCollection(settings).Build();

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IConfiguration>(config);
        Host.AddBarakoCMS(services.AsDevelopmentHost(), config, m =>
        {
            m.Discover = false;
            foreach (var module in projects.SelectMany(p => p.Modules))
            {
                m.Add(module);
            }
        });

        var provider = services.BuildServiceProvider();
        var store = (DocumentStore)provider.GetRequiredService<IDocumentStore>();
        return new Scan(provider, store, provider.GetRequiredService<TenantDocumentWalker>().Inventory(), projects);
    }

    /// <summary>The projects under the repository root that ship a module, read from their source.</summary>
    private static List<ModuleProject> ModuleProjects()
    {
        var projects = new List<ModuleProject>();
        foreach (var dir in Directory.GetDirectories(RepoPaths.Root, "BarakoCMS.*").Order(StringComparer.Ordinal))
        {
            var name = Path.GetFileName(dir);
            if (name == "BarakoCMS.Tests")
            {
                continue;
            }

            // Not build output, and not the template a module author copies, which is source and no assembly.
            var sources = Directory.EnumerateFiles(dir, "*.cs", SearchOption.AllDirectories)
                .Where(f => !Path.GetRelativePath(dir, f).Split(Path.DirectorySeparatorChar).Intersect(["obj", "bin", "templates"]).Any())
                .Select(f => string.Join('\n', File.ReadLines(f).Where(l => !l.TrimStart().StartsWith("//", StringComparison.Ordinal))))
                .ToList();
            if (!sources.Any(s => ImplementsModule.IsMatch(s)))
            {
                continue;
            }

            // Loaded by name, which works for a project the test project references and fails for one it does not.
            var assembly = Assembly.Load(new AssemblyName(name));
            var modules = assembly.GetExportedTypes()
                .Where(t => typeof(IBarakoModule).IsAssignableFrom(t) && t is { IsAbstract: false, IsInterface: false }
                            && t.GetConstructor(Type.EmptyTypes) is not null)
                .Select(t => (IBarakoModule)Activator.CreateInstance(t)!)
                .ToList();
            projects.Add(new ModuleProject(name, assembly, sources.Any(s => RegistersDocuments.IsMatch(s)), modules));
        }

        return projects;
    }

    private static Dictionary<Type, IDocumentType> Mapped() =>
        ((IDocumentStore)Built.Value.Store).Options.AllKnownDocumentTypes().ToDictionary(m => m.DocumentType);

    [Fact]
    public void The_scan_reads_the_core_and_the_modules_and_finds_what_the_host_stores()
    {
        var scan = Built.Value;

        scan.Projects.Select(p => p.Name).Should().Contain(
            ["BarakoCMS.Files", "BarakoCMS.ExternalAuth", "BarakoCMS.Diagnostics", "BarakoCMS.FeatureFlags", "BarakoCMS.Import"],
            "a scan that never reached the module projects would say nothing about their documents");
        scan.Projects.SelectMany(p => p.Modules).Should().NotBeEmpty();
        Mapped().Keys.Should().Contain([typeof(Content), typeof(ApiKey), typeof(AuditEvent), typeof(Role), typeof(Membership)]);
        scan.Inventory.Declarations.Should().Contain(d => d.Owner == "ExternalAuth" && d.DocumentType == typeof(BarakoCMS.ExternalAuth.ExternalRoleMap),
            "a module's declaration has to reach the host's registry");
        scan.Inventory.Sources.Should().HaveCountGreaterThan(30);
        scan.Inventory.Sources.Select(s => s.DocumentType).Should().Contain(
            [typeof(Content), typeof(ApiKey), typeof(AuditEvent), typeof(Role), typeof(BarakoCMS.Files.StoredFile),
             typeof(BarakoCMS.Diagnostics.ClientError), typeof(BarakoCMS.ExternalAuth.ExternalRoleMap)]);
    }

    [Fact]
    public void Every_mapped_document_is_per_tenant_or_declared_tenant_keyed_or_declared_not_tenant_owned()
    {
        var scan = Built.Value;

        scan.Inventory.Sources.Should().NotBeEmpty();
        scan.Inventory.Unregistered.Select(t => t.FullName).Should().BeEmpty(
            "each of these is stored in a table shared by every tenant and nobody said whose rows it holds, so an erase would leave "
            + "them behind. Declare it with TenantKeyed in core's CoreTenantDocuments or, for a module, in its ConfigureSchema, "
            + "or with NotTenantOwned and the reason");
    }

    [Fact]
    public void Every_source_has_an_export_policy_and_every_policy_belongs_to_a_source()
    {
        var inventory = Built.Value.Inventory;

        inventory.Sources.Should().NotBeEmpty();
        inventory.SourcesWithoutExportPolicy.Should().BeEmpty(
            "a tenant export cannot tell a secret from data, so it refuses a source nobody declared a policy for. Declare it in "
            + "CoreTenantExportPolicies or, for a module, with IModuleSchema.TenantExport in its ConfigureSchema: Include, "
            + "Include with the secret fields dropped, or Exclude with the reason");
        inventory.ExportPolicies.Should().NotBeNull();
        inventory.ExportPolicies!.Keys.Except(inventory.Sources.Select(s => s.Name)).Should().BeEmpty(
            "a policy for a name the walker does not count is a typo, and would leave the real source with none");
    }

    [Fact]
    public void The_installed_package_file_is_a_per_tenant_source_and_an_export_writes_it_as_stored()
    {
        var inventory = Built.Value.Inventory;

        var source = inventory.Sources.Should().ContainSingle(s => s.DocumentType == typeof(barakoCMS.Features.Config.Packages.TenantPackageFile),
            "the file a tenant installed is a document the store lists, so an erase counts and removes it").Which;
        source.Key.Should().Be(TenantKey.Conjoined, "one fixed id in a shared table would be one file for every tenant");
        var policy = inventory.ExportPolicyOf(source);
        policy.Should().NotBeNull("an export refuses a source with no policy");
        policy!.Mode.Should().Be(TenantExportMode.Include, "the file travels in a tenant export");
        policy.DropFields.Should().BeEmpty("the file holds no credential, since a package may not carry one");
        inventory.SourcesWithoutExportPolicy.Should().NotContain(source.Name);
    }

    [Fact]
    public void The_record_of_an_import_is_a_per_tenant_source_the_erase_counts_and_an_export_leaves_out()
    {
        var inventory = Built.Value.Inventory;

        var source = inventory.Sources.Should().ContainSingle(s => s.DocumentType == typeof(barakoCMS.Features.Tenants.Imports.TenantImportJob),
            "a job is a document the store lists, so an erase counts and removes it").Which;
        source.Key.Should().Be(TenantKey.Conjoined, "a job lives in the partition of the handle it imports into");
        var policy = inventory.ExportPolicyOf(source);
        policy.Should().NotBeNull("an export refuses a source with no policy");
        policy!.Mode.Should().Be(TenantExportMode.Exclude, "the record describes the import and holds nothing of the tenant");
        inventory.SourcesWithoutExportPolicy.Should().NotContain(source.Name);
    }

    [Fact]
    public void A_source_with_no_export_policy_is_listed_so_the_test_above_would_fail()
    {
        var inventory = Built.Value.Inventory;
        var first = inventory.Sources.First(s => inventory.ExportPolicyOf(s) is not null);
        var without = inventory with
        {
            ExportPolicies = inventory.ExportPolicies!.Where(p => p.Key != first.Name).ToDictionary(p => p.Key, p => p.Value),
        };

        inventory.SourcesWithoutExportPolicy.Should().NotContain(first.Name);
        without.SourcesWithoutExportPolicy.Should().ContainSingle(
            "a source whose policy is missing is what the export refuses on").Which.Should().Be(first.Name);
    }

    /// <summary>The inventory this scan built, for the tests that read what the import does with each source.</summary>
    internal static TenantDocumentInventory ScannedInventory() => Built.Value.Inventory;

    [Fact]
    public void A_source_the_export_leaves_out_is_never_imported()
    {
        var inventory = Built.Value.Inventory;
        var left = inventory.Sources.Where(s => inventory.ExportPolicyOf(s) is { Mode: TenantExportMode.Exclude }).ToList();

        left.Should().NotBeEmpty("the export leaves some sources out, and the import has to agree");
        foreach (var source in left)
        {
            var policy = inventory.ExportPolicyOf(source);
            CoreTenantImportPolicies.Decide(source, policy).Kind.Should().Be(TenantImportKind.Skip, $"{source.Name} is not in an archive");

            // Even a table that said Import for it would not be believed.
            var table = new Dictionary<string, TenantImportPolicy> { [source.Name] = TenantImportPolicy.Import() };
            CoreTenantImportPolicies.Decide(source, policy, table).Kind.Should().Be(TenantImportKind.Skip, $"{source.Name} is excluded by the export");
        }

        CoreTenantImportPolicies.Decisions.Where(d => d.Value.Kind != TenantImportKind.Skip).Select(d => d.Key)
            .Should().NotContain(left.Select(s => s.Name), "no decision of the import table writes a source the export leaves out");
    }

    /// <summary>
    /// Property names that look like a secret, a hash of one or key material. Matched on the declared name only, so the test is a
    /// tripwire for a new property and not a proof: values inside a dictionary, a free text body or a branch kept in a string
    /// are not visible to it, and the redactors and the sentinel tests in <c>TenantExportTests</c> are what cover those.
    /// </summary>
    private static readonly Regex SecretLooking = new(
        "(Secret|Password|Passphrase|Token|Hash|Credential|ApiKey|Protected|PrivateKey|Nonce|Salt|Cipher)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    /// <summary>A secret-looking property of an Included document that is written on purpose, with why. The test fails when an entry stops being needed.</summary>
    private static readonly Dictionary<string, string> NotASecret = new(StringComparer.Ordinal)
    {
        ["barakoCMS.Features.Config.Packages.TenantPackage.Hash"] = "the SHA-256 of the package file the tenant installed, so a reader can tell which package it was. Not a credential",
        ["barakoCMS.Models.AuditEvent.Hash"] = "a link in the audit chain, a digest of the row and not a credential, written only when the request asks for the audit log",
        ["barakoCMS.Models.AuditEvent.PrevHash"] = "the previous link of the same chain",
        ["barakoCMS.Models.Connector.SecretKeys"] = "the names of the secrets a connector needs, never their values (the values are ConnectorSecret rows, which are Excluded)",
        ["barakoCMS.Models.ContentTypeDefinition.TokenLength"] = "a number of characters in a generated reference, not a token",
    };

    /// <summary>
    /// The secret-looking properties of an Included document that nothing deals with: not dropped, not handled by a redactor and not
    /// allowed with a reason. Looks through nested classes and lists of them, to four levels.
    /// </summary>
    private static List<string> UnhandledSecretLooking(Type documentType, TenantExportPolicy policy)
    {
        var found = new List<string>();
        if (policy.Mode == TenantExportMode.Exclude || policy.Redactor is not null)
        {
            // A redactor is reviewed and tested as its own unit, and an excluded document is not written.
            return found;
        }

        var dropped = new HashSet<string>(policy.DropFields, StringComparer.OrdinalIgnoreCase);
        Walk(documentType, "", 0, documentType.FullName!);
        return found;

        void Walk(Type type, string path, int depth, string root)
        {
            foreach (var property in type.GetProperties(BindingFlags.Public | BindingFlags.Instance))
            {
                var name = path + property.Name;
                var top = path.Length == 0 ? property.Name : name.Split('.')[0];
                if (dropped.Contains(top))
                {
                    continue;
                }

                if (SecretLooking.IsMatch(property.Name) && !NotASecret.ContainsKey($"{root}.{property.Name}"))
                {
                    found.Add($"{root}.{name}");
                }

                var inner = property.PropertyType.IsGenericType && property.PropertyType.GetGenericArguments().Length == 1
                    ? property.PropertyType.GetGenericArguments()[0]
                    : property.PropertyType;
                if (depth < 3 && inner.IsClass && inner != typeof(string) && inner.Namespace?.StartsWith("System", StringComparison.Ordinal) != true
                    && !typeof(System.Collections.IDictionary).IsAssignableFrom(inner))
                {
                    Walk(inner, name + ".", depth + 1, root);
                }
            }
        }
    }

    [Fact]
    public void An_included_document_has_no_secret_looking_property_that_is_neither_dropped_nor_allowed_with_a_reason()
    {
        var inventory = Built.Value.Inventory;
        var unhandled = new List<string>();
        var used = new HashSet<string>(StringComparer.Ordinal);

        foreach (var source in inventory.Sources.Where(s => s.DocumentType is not null))
        {
            var policy = inventory.ExportPolicyOf(source)!;
            unhandled.AddRange(UnhandledSecretLooking(source.DocumentType!, policy));
            if (policy.Mode != TenantExportMode.Exclude)
            {
                foreach (var key in NotASecret.Keys.Where(k => k.StartsWith(source.DocumentType!.FullName + ".", StringComparison.Ordinal)))
                {
                    used.Add(key);
                }
            }
        }

        unhandled.Should().BeEmpty(
            "a property named like a secret is written to every archive as stored. Drop it in the document's TenantExport declaration, "
            + "handle it in a redactor, or list it in NotASecret with the reason it is safe");
        NotASecret.Keys.Should().BeSubsetOf(used, "an entry in NotASecret for a property that is dropped, excluded or gone only hides the next real one");
    }

    private sealed class HoldsANestedSecret
    {
        public List<NestedPart> Inner { get; set; } = [];
    }

    private sealed class NestedPart
    {
        public string ApiSecret { get; set; } = string.Empty;
    }

    [Fact]
    public void A_policy_that_writes_a_secret_looking_property_is_caught_and_a_dropped_one_is_not()
    {
        UnhandledSecretLooking(typeof(Station), TenantExportPolicy.Include()).Should().Contain(x => x.EndsWith("Station.KeyHash"));
        UnhandledSecretLooking(typeof(Station), TenantExportPolicy.Include(nameof(Station.KeyHash))).Should().BeEmpty();
        UnhandledSecretLooking(typeof(Station), TenantExportPolicy.Exclude("test")).Should().BeEmpty();
        UnhandledSecretLooking(typeof(HoldsANestedSecret), TenantExportPolicy.Include()).Should().Contain(x => x.EndsWith("Inner.ApiSecret"));
        UnhandledSecretLooking(typeof(HoldsANestedSecret), TenantExportPolicy.Include(nameof(HoldsANestedSecret.Inner))).Should().BeEmpty();
    }

    [Fact]
    public void Every_module_project_is_in_the_scan_and_its_documents_are_in_the_store()
    {
        var scan = Built.Value;
        var mapped = Mapped().Keys;

        scan.Projects.Should().NotBeEmpty();
        foreach (var project in scan.Projects)
        {
            project.Modules.Should().NotBeEmpty($"{project.Name} has a module class, and the scan has to load it");
            if (project.RegistersDocuments)
            {
                mapped.Should().Contain(t => t.Assembly == project.Assembly,
                    $"{project.Name} registers documents, and the store the scan built has none of them");
            }
        }

        scan.Projects.Count(p => p.RegistersDocuments).Should().BeGreaterThan(3,
            "a source scan that matches no module registers nothing and proves nothing");
    }

    [Fact]
    public void A_document_with_a_member_named_for_a_tenant_is_per_tenant_or_keyed_by_it_unless_allowlisted()
    {
        var scan = Built.Value;
        var keyed = scan.Inventory.Declarations.Where(d => d.KeyedBySlug).Select(d => d.DocumentType).ToHashSet();
        var perTenant = scan.Inventory.Sources.Where(s => s is { Key: TenantKey.Conjoined, DocumentType: not null })
            .Select(s => s.DocumentType!).ToHashSet();

        var named = Mapped().Keys.Where(NamedForATenant).ToList();
        named.Should().Contain([typeof(ApiKey), typeof(AuditEvent), typeof(BarakoCMS.Diagnostics.ClientError)],
            "a scan that finds no document named for a tenant is reading the wrong thing");

        var unexplained = named
            .Where(t => !perTenant.Contains(t) && !keyed.Contains(t) && !NamedForATenantButNotOwned.ContainsKey(t))
            .Select(t => t.FullName);
        unexplained.Should().BeEmpty(
            "a member named for a tenant says the rows belong to one. Key the document by it with TenantKeyed, or add the type "
            + "to the allowlist here with why it does not");
    }

    [Fact]
    public void Every_allowlist_entry_names_a_document_that_still_needs_it()
    {
        var scan = Built.Value;
        var notOwned = scan.Inventory.Declarations.Where(d => !d.KeyedBySlug).Select(d => d.DocumentType).ToHashSet();
        var mapped = Mapped().Keys.ToHashSet();

        NamedForATenantButNotOwned.Should().NotBeEmpty();
        foreach (var (type, reason) in NamedForATenantButNotOwned)
        {
            reason.Should().NotBeNullOrWhiteSpace();
            mapped.Should().Contain(type, $"{type.Name} is allowlisted but is not stored");
            NamedForATenant(type).Should().BeTrue($"{type.Name} has no member named for a tenant, so the entry excuses nothing");
            notOwned.Should().Contain(type, $"{type.Name} is allowlisted, so it has to be declared with NotTenantOwned");
        }
    }

    [Fact]
    public void A_declaration_names_a_stored_document_that_is_not_per_tenant()
    {
        var scan = Built.Value;
        var mapped = Mapped();

        scan.Inventory.Declarations.Should().NotBeEmpty();
        foreach (var declaration in scan.Inventory.Declarations)
        {
            mapped.Should().ContainKey(declaration.DocumentType,
                $"{declaration.DocumentType.FullName} is declared by {declaration.Owner} but the store does not map it");
            mapped[declaration.DocumentType].TenancyStyle.Should().NotBe(TenancyStyle.Conjoined,
                $"{declaration.DocumentType.FullName} is stored per tenant, so declaring it would count its rows twice");
            if (!declaration.KeyedBySlug)
            {
                declaration.Reason.Should().NotBeNullOrWhiteSpace();
            }
        }
    }

    [Fact]
    public void The_event_store_and_every_table_with_a_tenant_id_column_are_in_the_list()
    {
        var scan = Built.Value;
        var names = scan.Inventory.Sources.Select(s => s.Name).ToList();

        scan.Store.Options.Events.TenancyStyle.Should().Be(TenancyStyle.Conjoined);
        names.Should().Contain("events", "a conjoined event store holds each tenant's streams");

        var tables = scan.Store.Options.Storage.ExtendedSchemaObjects
            .OfType<Weasel.Postgresql.Tables.Table>()
            .Where(t => t.HasColumn("tenant_id"))
            .ToList();
        tables.Should().NotBeEmpty("the gapless counters are one, and a scan that finds none reads the wrong list");
        names.Should().Contain(tables.Select(t => t.Identifier.Name),
            "a table with a tenant id column holds a tenant's rows and is not a document the store lists");
    }

    [Fact]
    public void The_tables_the_ai_module_makes_at_run_time_are_in_the_list_by_their_name_prefix()
    {
        var source = Built.Value.Inventory.Sources.Single(s => s.Name == CoreTenantDocuments.AiVectorTablePrefix + "*");

        source.Key.Should().Be(TenantKey.Conjoined);
        source.KeyedBy.Should().Be("tenant_id");
        source.DocumentType.Should().BeNull("the tables are not documents, and one per dimension is made when the module starts");
    }

    [Fact]
    public void The_table_the_delivery_move_keeps_is_in_the_list_by_its_name_prefix_and_is_left_out_of_an_export()
    {
        var inventory = Built.Value.Inventory;
        var source = inventory.Sources.Single(s => s.Name == CoreTenantDocuments.KeptDeliveriesTablePrefix + "*");

        source.Key.Should().Be(TenantKey.Conjoined);
        source.KeyedBy.Should().Be("tenant_id");
        source.DocumentType.Should().BeNull("the table is not mapped, and exists only on a database the move has run on");
        var policy = inventory.ExportPolicyOf(source);
        policy.Should().NotBeNull("a source with no export policy makes every tenant export refuse");
        policy!.Mode.Should().Be(TenantExportMode.Exclude, "the live table is the record, and deliveries are not exported either");
        policy.Reason.Should().NotBeNullOrWhiteSpace();
    }

    private static bool NamedForATenant(Type type) =>
        type.GetProperties(BindingFlags.Public | BindingFlags.Instance).Any(p => TenantNamed.IsMatch(p.Name));

    // The same checks against a store the test builds, so each one is shown to fail on a document it should refuse.

    public sealed class Shared
    {
        public Guid Id { get; set; }
        public string TenantSlug { get; set; } = string.Empty;
    }

    public sealed class PerTenant
    {
        public Guid Id { get; set; }
    }

    public sealed class Global
    {
        public Guid Id { get; set; }
    }

    private static DocumentStore ProbeStore() => DocumentStore.For(o =>
    {
        o.Connection("Host=127.0.0.1;Port=1;Database=none;Username=none;Password=none;Timeout=1");
        o.Policies.AllDocumentsAreMultiTenanted();
        o.Schema.For<Shared>().SingleTenanted();
        o.Schema.For<Global>().SingleTenanted();
        o.Schema.For<PerTenant>();
    });

    [Fact]
    public void A_shared_document_nobody_declared_is_reported_and_a_per_tenant_one_is_not()
    {
        using var store = ProbeStore();

        var inventory = new TenantDocumentCatalog().InventoryOf(store.Options, TenantModuleState.None);

        inventory.Unregistered.Should().BeEquivalentTo([typeof(Shared), typeof(Global)]);
        inventory.Sources.Should().ContainSingle(s => s.DocumentType == typeof(PerTenant))
            .Which.Key.Should().Be(TenantKey.Conjoined);
    }

    [Fact]
    public void A_declaration_moves_a_shared_document_from_unregistered_to_the_list_or_to_the_excluded()
    {
        using var store = ProbeStore();
        var catalog = new TenantDocumentCatalog();

        catalog.TenantKeyed<Shared>("probe", slug => x => x.TenantSlug == slug);
        catalog.NotTenantOwned<Global>("probe", "holds nothing of a tenant's");
        var inventory = catalog.InventoryOf(store.Options, TenantModuleState.None);

        inventory.Unregistered.Should().BeEmpty();
        var keyed = inventory.Sources.Should().ContainSingle(s => s.DocumentType == typeof(Shared)).Which;
        keyed.Key.Should().Be(TenantKey.Slug);
        keyed.KeyedBy.Should().Be(nameof(Shared.TenantSlug));
        inventory.Sources.Should().NotContain(s => s.DocumentType == typeof(Global), "a global document is no tenant's rows");
        inventory.Declarations.Should().Contain(d => d.DocumentType == typeof(Global) && d.Reason == "holds nothing of a tenant's");
    }

    private sealed class DeclaringModule : IBarakoModule
    {
        public string Name => "Declaring Probe";

        public void ConfigureSchema(IModuleSchema schema)
        {
            schema.For<Shared>().SingleTenanted();
            schema.TenantKeyed<Shared>(slug => x => x.TenantSlug == slug);
        }
    }

    [Fact]
    public void A_module_declares_through_its_schema_and_the_host_sees_it()
    {
        var catalog = new TenantDocumentCatalog();
        var options = new StoreOptions();
        options.Policies.AllDocumentsAreMultiTenanted();
        var module = new DeclaringModule();

        module.ConfigureSchema(new ModuleSchema(options, module, catalog));

        options.Connection("Host=127.0.0.1;Port=1;Database=none;Username=none;Password=none;Timeout=1");
        using var store = new DocumentStore(options);

        var declaration = catalog.InventoryOf(store.Options, TenantModuleState.None).Declarations.Should().ContainSingle().Which;
        declaration.DocumentType.Should().Be(typeof(Shared));
        declaration.Owner.Should().Be("Declaring Probe");
        declaration.KeyedBySlug.Should().BeTrue();
    }

    [Fact]
    public void A_module_cannot_declare_a_document_core_owns()
    {
        var module = new DeclaringModule();
        var schema = new ModuleSchema(new StoreOptions(), module, new TenantDocumentCatalog());

        var keyed = () => schema.TenantKeyed<ApiKey>(slug => x => x.TenantSlug == slug);
        var global = () => schema.NotTenantOwned<ApiKey>("not mine to say");

        keyed.Should().Throw<InvalidOperationException>().WithMessage("*ApiKey*");
        global.Should().Throw<InvalidOperationException>().WithMessage("*ApiKey*");
    }

    [Fact]
    public void A_schema_with_no_registry_refuses_a_declaration_instead_of_dropping_it()
    {
        var module = new DeclaringModule();
        var schema = new ModuleSchema(new StoreOptions(), module);

        var keyed = () => schema.TenantKeyed<Shared>(slug => x => x.TenantSlug == slug);
        var global = () => schema.NotTenantOwned<Shared>("holds nothing of a tenant's");
        var load = () => module.ConfigureSchema(schema);

        keyed.Should().Throw<InvalidOperationException>().WithMessage("*Declaring Probe*registry*");
        global.Should().Throw<InvalidOperationException>().WithMessage("*Declaring Probe*registry*");
        load.Should().Throw<InvalidOperationException>("a module that declares must not load on a schema that loses it");
    }

    [Fact]
    public void A_schema_cannot_be_built_with_a_null_registry()
    {
        var build = () => new ModuleSchema(new StoreOptions(), new DeclaringModule(), null!);

        build.Should().Throw<ArgumentNullException>();
    }

    [Fact]
    public void Every_place_that_builds_a_module_schema_outside_the_tests_passes_the_registry()
    {
        var sites = new List<string>();
        foreach (var file in Directory.EnumerateFiles(RepoPaths.Root, "*.cs", SearchOption.AllDirectories))
        {
            var relative = Path.GetRelativePath(RepoPaths.Root, file).Split(Path.DirectorySeparatorChar);
            if (relative.Intersect(["obj", "bin", "BarakoCMS.Tests"]).Any())
            {
                continue;
            }

            sites.AddRange(Regex.Matches(File.ReadAllText(file), @"new\s+ModuleSchema\(([^;]*)\);").Select(m => $"{string.Join('/', relative)}: {m.Groups[1].Value}"));
        }

        sites.Should().NotBeEmpty("the host builds each module's schema somewhere, and a scan that finds none reads the wrong files");
        sites.Should().OnlyContain(s => s.Contains("TenantDocumentCatalog"),
            "a module schema built without the host's registry drops what the module declares, and an erase would miss its tables");
    }

    [Fact]
    public void A_global_declaration_needs_a_reason()
    {
        var catalog = new TenantDocumentCatalog();
        var module = new DeclaringModule();
        var schema = new ModuleSchema(new StoreOptions(), module, catalog);

        var viaCatalog = () => catalog.NotTenantOwned<Global>("probe", " ");
        var viaSchema = () => schema.NotTenantOwned<Shared>("");

        viaCatalog.Should().Throw<ArgumentException>();
        viaSchema.Should().Throw<ArgumentException>();
    }

    [Fact]
    public void A_module_that_is_installed_and_switched_off_is_listed_and_its_tables_are_not()
    {
        using var scan = new DisposableScan(Build("Diagnostics"));

        var inventory = scan.Value.Provider.GetRequiredService<TenantDocumentWalker>().Inventory();

        inventory.DisabledModules.Should().Equal(["Diagnostics"],
            "its tables are in no count, so a caller that deletes has to be told they exist");
        inventory.Sources.Select(s => s.DocumentType).Should().NotContain(typeof(BarakoCMS.Diagnostics.ClientError));
        inventory.Unregistered.Should().NotContain(typeof(BarakoCMS.Diagnostics.ClientError),
            "an unregistered document would have been the other way to say this, and a switched-off module is not that");
        Built.Value.Provider.GetRequiredService<TenantDocumentWalker>().Inventory().DisabledModules.Should().BeEmpty();
    }

    [Fact]
    public void NoUnknownTables_is_false_with_an_undeclared_document_or_a_disabled_module_or_a_skipped_library_and_true_otherwise()
    {
        using var probe = ProbeStore();
        using var off = new DisposableScan(Build("Diagnostics"));
        var clean = Built.Value.Provider.GetRequiredService<TenantDocumentWalker>().Inventory();
        var undeclared = new TenantDocumentCatalog().InventoryOf(probe.Options, TenantModuleState.None);
        var disabled = off.Value.Provider.GetRequiredService<TenantDocumentWalker>().Inventory();
        var skipped = clean with { SkippedLibraries = ["Left.Out.Library"] };

        clean.NoUnknownTables.Should().BeTrue();
        clean.NotCounted.Should().NotBeEmpty("the uncounted list is judged on its own and does not turn the flag off");
        undeclared.Unregistered.Should().NotBeEmpty();
        undeclared.NoUnknownTables.Should().BeFalse();
        disabled.NoUnknownTables.Should().BeFalse();
        skipped.NoUnknownTables.Should().BeFalse();
    }

    [Fact]
    public void A_library_discovery_left_out_is_recorded_by_name_and_this_host_has_none()
    {
        Built.Value.Provider.GetRequiredService<SkippedModuleLibraries>().Names.Should().BeEmpty(
            "this host loads every library it finds");

        var services = new ServiceCollection();
        TenantDocumentServices.AddSkipped(services, [], [typeof(TenantDocumentInventoryTests).Assembly]);
        using var provider = services.BuildServiceProvider();

        provider.GetRequiredService<SkippedModuleLibraries>().Names.Should().Equal(["BarakoCMS.Tests"]);
    }

    private sealed class DisposableScan(Scan value) : IDisposable
    {
        public Scan Value => value;

        public void Dispose() => value.Provider.Dispose();
    }

    [Fact]
    public void The_places_the_walker_does_not_count_are_declared_with_a_reason()
    {
        var withWolverine = new TenantDocumentCatalog();
        var without = new TenantDocumentCatalog();
        CoreTenantDocuments.Declare(withWolverine, jobsOnWolverine: true);
        CoreTenantDocuments.Declare(without, jobsOnWolverine: false);
        using var store = ProbeStore();

        var on = withWolverine.InventoryOf(store.Options, TenantModuleState.None).NotCounted;
        var off = without.InventoryOf(store.Options, TenantModuleState.None).NotCounted;

        on.Select(u => u.Name).Should().Contain(["mt_event_projection_floors", "stored file bytes outside Postgres"]);
        on.Should().Contain(u => u.Name.StartsWith("wolverine_incoming_envelopes"));
        off.Should().NotContain(u => u.Name.StartsWith("wolverine_"), "the tables are only there when jobs run on Wolverine");
        off.Select(u => u.Name).Should().Contain("mt_event_projection_floors");
        on.Should().OnlyContain(u => !string.IsNullOrWhiteSpace(u.Reason));
    }

    [Theory]
    [InlineData("Acme")]
    [InlineData("acme ")]
    [InlineData(" acme")]
    [InlineData("")]
    [InlineData("ab")]
    [InlineData("acme_two")]
    [InlineData("*DEFAULT*")]
    public async Task A_slug_that_is_not_a_handle_is_refused_and_not_counted_as_empty(string slug)
    {
        var walker = Built.Value.Provider.GetRequiredService<TenantDocumentWalker>();

        var act = async () => await walker.CountAsync(slug, TestContext.Current.CancellationToken);

        await act.Should().ThrowAsync<ArgumentException>();
    }

    [Fact]
    public void A_key_the_idempotency_filter_builds_opens_with_the_prefix_the_walker_selects_on()
    {
        var http = new Microsoft.AspNetCore.Http.DefaultHttpContext
        {
            RequestServices = new ServiceCollection()
                .AddSingleton(new barakoCMS.Infrastructure.Multitenancy.TenantContext { Slug = "acme-1" })
                .BuildServiceProvider(),
        };

        var key = barakoCMS.Infrastructure.Filters.IdempotencyKeyScope.Build(http, "client-key");

        key.Should().StartWith(barakoCMS.Infrastructure.Filters.IdempotencyKeyScope.TenantPrefix("acme-1"));
        key.Should().NotStartWith(barakoCMS.Infrastructure.Filters.IdempotencyKeyScope.TenantPrefix("acme"),
            "a tenant whose slug is the start of another's must not select the other's keys");
        key.Should().EndWith("client-key");
    }

    /// <summary>
    /// Documents stored with no registration, which the store only learns of when something touches
    /// them. Types an in-memory query reads that are not documents, each with why.
    /// </summary>
    private static readonly Dictionary<string, string> NotDocuments = new()
    {
        ["barakoCMS.Features.Roles.Preview.Entry"] = "a row of an in-memory list that LINQ reads, not a stored document",
    };

    [Fact]
    public void A_type_the_code_reads_or_writes_as_a_document_is_registered_with_the_store()
    {
        var scan = Built.Value;
        var mapped = Mapped().Keys.ToHashSet();
        var assemblies = scan.Projects.Select(p => p.Assembly)
            .Append(typeof(barakoCMS.Data.DataSeeder).Assembly).Append(typeof(Content).Assembly).Distinct().ToList();
        var byName = assemblies.SelectMany(a => a.GetTypes())
            .Where(t => t is { IsClass: true, IsAbstract: false, IsGenericTypeDefinition: false, IsNested: false })
            .GroupBy(t => t.Name)
            .ToDictionary(g => g.Key, g => g.ToList());
        var call = new Regex(@"\b(?:Query|Load|LoadAsync|LoadManyAsync|Store|Insert|Update|DeleteWhere|Delete|Patch)<(\w+)>\(", RegexOptions.CultureInvariant);

        var named = new HashSet<Type>();
        var calls = 0;
        foreach (var file in Directory.EnumerateFiles(RepoPaths.Root, "*.cs", SearchOption.AllDirectories))
        {
            var relative = Path.GetRelativePath(RepoPaths.Root, file).Split(Path.DirectorySeparatorChar);
            if (relative.Intersect(["obj", "bin", "BarakoCMS.Tests", "tests-fixtures", "templates"]).Any())
            {
                continue;
            }

            foreach (Match match in call.Matches(File.ReadAllText(file)))
            {
                calls++;
                if (byName.TryGetValue(match.Groups[1].Value, out var types) && types.Count == 1
                    && types[0].GetProperty("Id") is not null)
                {
                    named.Add(types[0]);
                }
            }
        }

        calls.Should().BeGreaterThan(100, "a scan that finds few calls reads the wrong files");
        named.Should().Contain([typeof(Content), typeof(ApiKey), typeof(WorkflowExecutionLog)]);

        var unregistered = named.Where(t => !mapped.Contains(t) && !NotDocuments.ContainsKey(t.FullName!)).Select(t => t.FullName);
        unregistered.Should().BeEmpty(
            "the store only maps a document it was told about or one something touched, so the list of tables misses it until then. "
            + "Register it with Schema.For. This reads calls of the form Query<T>() and Store<T>(); a call that infers T, as Store(x) does, is not seen");

        NotDocuments.Keys.Should().OnlyContain(n => named.Any(t => t.FullName == n), "an entry that no call names excuses nothing");
    }
}
