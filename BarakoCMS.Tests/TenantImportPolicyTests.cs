using barakoCMS.Features.Tenants.TenantDocuments;
using barakoCMS.Features.Workflows;
using barakoCMS.Infrastructure.Multitenancy;
using barakoCMS.Models;
using barakoCMS.Modules;
using FluentAssertions;
using Xunit;

namespace BarakoCMS.Tests;

/// <summary>
/// What an import does with each source the export writes (#897). A source added later is a decision: a core one
/// fails here until it has a line in <c>CoreTenantImportPolicies</c>, and a module's is imported as stored only
/// while it is on the list pinned below. The scan is the one <c>TenantDocumentInventoryTests</c> builds.
/// </summary>
public class TenantImportPolicyTests
{
    private static readonly string[] SkippedForTheirSecrets =
    [
        typeof(ApiKey).FullName!, typeof(ServicePrincipal).FullName!, typeof(Station).FullName!,
    ];

    /// <summary>The module sources an import writes as stored, because the table has no line for them. A new one is a decision.</summary>
    private static readonly string[] ModuleSourcesImportedAsStored =
    [
        "BarakoCMS.ExternalAuth.ExternalProviderSettings",
        "BarakoCMS.ExternalAuth.ExternalRoleMap",
        "BarakoCMS.Files.Storage.StorageSettings",
        "BarakoCMS.Pages.PagesSettings",
    ];

    private static bool Writes(TenantDocumentInventory inventory, TenantRowSource source) =>
        inventory.ExportPolicyOf(source) is { Mode: not TenantExportMode.Exclude };

    [Fact]
    public void A_document_of_the_abstractions_assembly_is_core_and_a_module_document_is_not()
    {
        var inventory = TenantDocumentInventoryTests.ScannedInventory();

        var core = inventory.Sources.Where(s => s.DocumentType?.Assembly == typeof(Content).Assembly).ToList();
        var modules = inventory.Sources.Where(s => s.DocumentType is { } t && t.Namespace!.StartsWith("BarakoCMS.", StringComparison.Ordinal)).ToList();

        core.Should().Contain(s => s.DocumentType == typeof(Content));
        core.Should().OnlyContain(s => CoreTenantImportPolicies.IsCore(s));
        modules.Should().NotBeEmpty();
        modules.Should().OnlyContain(s => !CoreTenantImportPolicies.IsCore(s));
    }

    [Fact]
    public void Every_core_source_the_export_writes_has_an_import_decision_and_every_decision_names_a_source()
    {
        var inventory = TenantDocumentInventoryTests.ScannedInventory();

        inventory.Sources.Should().NotBeEmpty();
        CoreTenantImportPolicies.Decisions.Should().NotBeEmpty();
        CoreTenantImportPolicies.WithoutDecision(inventory, CoreTenantImportPolicies.Decisions).Should().BeEmpty(
            "the export writes these and nobody said what an import does with them. Add a line to CoreTenantImportPolicies: "
            + "Import, Skip with the reason, OnlyWhenFinished or Apply");
        CoreTenantImportPolicies.Decisions.Keys.Except(inventory.Sources.Select(s => s.Name)).Should().BeEmpty(
            "a decision for a name the walker does not count is a typo, and would leave the real source with none");
    }

    [Fact]
    public void A_source_with_no_import_decision_is_listed_so_the_test_above_would_fail()
    {
        var inventory = TenantDocumentInventoryTests.ScannedInventory();
        var first = inventory.Sources.First(s => CoreTenantImportPolicies.IsCore(s) && Writes(inventory, s));
        var without = CoreTenantImportPolicies.Decisions.Where(d => d.Key != first.Name).ToDictionary(d => d.Key, d => d.Value);

        CoreTenantImportPolicies.Decisions.Should().ContainKey(first.Name);
        CoreTenantImportPolicies.WithoutDecision(inventory, CoreTenantImportPolicies.Decisions).Should().BeEmpty();
        CoreTenantImportPolicies.WithoutDecision(inventory, without).Should().ContainSingle(
            "a source whose line is missing is what the first test fails on").Which.Should().Be(first.Name);
    }

    [Fact]
    public void A_skip_has_a_reason_and_the_sources_that_describe_running_work_are_only_when_finished()
    {
        var table = CoreTenantImportPolicies.Decisions;

        var skips = table.Where(d => d.Value.Kind == TenantImportKind.Skip).ToList();
        skips.Should().NotBeEmpty();
        skips.Should().OnlyContain(d => !string.IsNullOrWhiteSpace(d.Value.Note), "a skip says why");
        skips.Select(d => d.Key).Should().Contain(SkippedForTheirSecrets)
            .And.Contain([typeof(TenantDomain).FullName!, typeof(AuditEvent).FullName!, typeof(Membership).FullName!]);
        table[typeof(Membership).FullName!].Note.Should().Be(CoreTenantImportPolicies.MembersNotAsked).And.Contain("importMembers");
        table[typeof(Tenant).FullName!].Kind.Should().Be(TenantImportKind.Apply);

        foreach (var running in new[] { typeof(WorkflowRun).FullName!, typeof(FieldChange).FullName!, CoreTenantImportPolicies.ImportJobSource })
        {
            table[running].Kind.Should().Be(TenantImportKind.OnlyWhenFinished, $"{running} describes work that may still be running");
        }

        CoreTenantImportPolicies.ImportJobSource.Should().Be(typeof(BarakoCMS.Import.ImportJob).FullName, "the core names the import module's job without referencing it");
    }

    [Fact]
    public void Members_are_skipped_unless_the_job_asks_and_the_job_decides_no_other_source()
    {
        var inventory = TenantDocumentInventoryTests.ScannedInventory();
        var members = inventory.Sources.Single(s => s.DocumentType == typeof(Membership));
        var export = inventory.ExportPolicyOf(members);

        CoreTenantImportPolicies.Decide(members, export).Kind.Should().Be(TenantImportKind.Skip);
        CoreTenantImportPolicies.Decide(members, export, importMembers: false).Note.Should().Contain("importMembers");
        CoreTenantImportPolicies.Decide(members, export, importMembers: true).Kind.Should().Be(TenantImportKind.Import);

        // The option reaches the members and nothing else: an API key is skipped whatever the job asks, and so is a source the export leaves out.
        var keys = inventory.Sources.Single(s => s.DocumentType == typeof(ApiKey));
        CoreTenantImportPolicies.Decide(keys, inventory.ExportPolicyOf(keys), importMembers: true).Kind.Should().Be(TenantImportKind.Skip);
        var audit = inventory.Sources.Single(s => s.DocumentType == typeof(AuditEvent));
        CoreTenantImportPolicies.Decide(audit, inventory.ExportPolicyOf(audit), importMembers: true).Kind.Should().Be(TenantImportKind.Skip);
    }

    [Fact]
    public void Files_are_skipped_with_a_reason_unless_the_host_says_its_file_store_imports_and_the_flag_reaches_nothing_else()
    {
        var inventory = TenantDocumentInventoryTests.ScannedInventory();
        var files = inventory.Sources.Single(s => s.Name == CoreTenantImportPolicies.StoredFileSource);
        var export = inventory.ExportPolicyOf(files);

        CoreTenantImportPolicies.Decide(files, export).Kind.Should().Be(TenantImportKind.Skip);
        CoreTenantImportPolicies.Decide(files, export, importFiles: false).Note.Should().Be(CoreTenantImportPolicies.FilesCannotImport);
        CoreTenantImportPolicies.Decide(files, export, importMembers: true).Kind.Should().Be(TenantImportKind.Skip, "the members option does not reach the files");
        CoreTenantImportPolicies.Decide(files, export, importFiles: true).Kind.Should().Be(TenantImportKind.Import);

        // The flag reaches the files and nothing else: a skipped source stays skipped, and so does one the export leaves out.
        var keys = inventory.Sources.Single(s => s.DocumentType == typeof(ApiKey));
        CoreTenantImportPolicies.Decide(keys, inventory.ExportPolicyOf(keys), importFiles: true).Kind.Should().Be(TenantImportKind.Skip);
        CoreTenantImportPolicies.Decide(files, null, importFiles: true).Kind.Should().Be(TenantImportKind.Skip, "a source the export leaves out is skipped whatever the host says");
        CoreTenantImportPolicies.Decisions[CoreTenantImportPolicies.StoredFileSource].Note.Should().Be(CoreTenantImportPolicies.FilesCannotImport);
    }

    [Fact]
    public void The_record_of_an_import_is_never_imported_and_the_export_leaves_it_out()
    {
        var inventory = TenantDocumentInventoryTests.ScannedInventory();

        var source = inventory.Sources.Should().ContainSingle(s => s.DocumentType == typeof(barakoCMS.Features.Tenants.Imports.TenantImportJob)).Which;
        inventory.ExportPolicyOf(source)!.Mode.Should().Be(TenantExportMode.Exclude);
        CoreTenantImportPolicies.Decisions[source.Name].Kind.Should().Be(TenantImportKind.Skip, "the table says so for itself, whatever the export does");
        CoreTenantImportPolicies.Decide(source, inventory.ExportPolicyOf(source)).Kind.Should().Be(TenantImportKind.Skip);
    }

    [Fact]
    public void The_modules_whose_sources_are_imported_as_stored_are_the_ones_pinned_here()
    {
        var inventory = TenantDocumentInventoryTests.ScannedInventory();

        var asStored = inventory.Sources
            .Where(s => !CoreTenantImportPolicies.IsCore(s) && Writes(inventory, s)
                        && CoreTenantImportPolicies.Decide(s, inventory.ExportPolicyOf(s)).Kind == TenantImportKind.Import)
            .Select(s => s.Name).Order(StringComparer.Ordinal).ToList();

        asStored.Should().NotBeEmpty();
        asStored.Should().Equal(ModuleSourcesImportedAsStored,
            "a module source an import writes as stored is a decision. Add it here, or give it a line in CoreTenantImportPolicies");
    }
}
