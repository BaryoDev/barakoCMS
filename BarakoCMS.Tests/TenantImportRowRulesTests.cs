using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using barakoCMS.Features.Config.Packages;
using barakoCMS.Features.Config.TestCases;
using barakoCMS.Features.Screens;
using barakoCMS.Features.Settings.TenantSettingsSections;
using barakoCMS.Features.Tenants.Imports;
using barakoCMS.Features.Tenants.TenantDocuments;
using barakoCMS.Features.Users;
using barakoCMS.Features.Workflows;
using barakoCMS.Infrastructure.Caching.Purge;
using barakoCMS.Infrastructure.Filters;
using barakoCMS.Infrastructure.Links;
using barakoCMS.Infrastructure.Multitenancy;
using barakoCMS.Infrastructure.Numbering;
using barakoCMS.Models;
using barakoCMS.Modules;
using FluentAssertions;
using Xunit;

namespace BarakoCMS.Tests;

/// <summary>
/// The rules of the row writer of a tenant import (#897) that need no database: whose row a line is, where a source is written,
/// which stored number means finished, what shape a line may have, and what the tenant row gives. Built from the same scan of
/// the host's documents that <c>TenantDocumentInventoryTests</c> reads.
/// </summary>
public class TenantImportRowRulesTests
{
    private const string HandleA = "rules-a";
    private const string HandleB = "rules-b";

    private static TenantDocumentInventory Inventory => TenantDocumentInventoryTests.ScannedInventory();

    private static bool Writes(TenantDocumentInventory inventory, TenantRowSource source) =>
        CoreTenantImportPolicies.Decide(source, inventory.ExportPolicyOf(source)).WritesRows;

    // ---------------------------------------------------------------- whose row a line is

    private static object NewRow(Type type) =>
        type.GetConstructor(Type.EmptyTypes) is not null ? Activator.CreateInstance(type)! : RuntimeHelpers.GetUninitializedObject(type);

    /// <summary>Sets a string member the row's type declares, through its setter or, for a read only one, its backing field.</summary>
    private static void Set(object row, Type type, string name, string value)
    {
        const BindingFlags all = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;
        if (type.GetProperty(name, all) is not { PropertyType: var t } property || t != typeof(string))
        {
            return;
        }

        if (property.SetMethod is not null)
        {
            property.SetValue(row, value);
        }
        else
        {
            type.GetField($"<{name}>k__BackingField", all)?.SetValue(row, value);
        }
    }

    /// <summary>A row of <paramref name="slug"/> for a source keyed by a slug: the members the source's filter reads set to a value of the handle.</summary>
    private static object? RowOf(TenantRowSource source, string slug)
    {
        var members = source.KeyedBy.Split(", ", StringSplitOptions.RemoveEmptyEntries);
        string[] candidates = [slug, TenantScopes.TenantIdFor(slug), IdempotencyKeyScope.TenantPrefix(slug) + "key"];
        foreach (var candidate in candidates)
        {
            var row = NewRow(source.DocumentType!);
            foreach (var name in members)
            {
                Set(row, source.DocumentType!, name, candidate);
            }

            if (source.DerivedIdOf(slug) is { } derived)
            {
                source.DocumentType!.GetProperty("Id")!.SetValue(row, derived);
            }

            if (source.IsRowOf(row, slug))
            {
                return row;
            }
        }

        return null;
    }

    [Fact]
    public void IsRowOf_is_true_only_for_the_handle_of_the_row_for_every_slug_source()
    {
        var slugSources = Inventory.Sources.Where(s => s.Key == TenantKey.Slug && s.DocumentType is not null).ToList();

        slugSources.Should().NotBeEmpty();
        slugSources.Select(s => s.DocumentType).Should().Contain([typeof(Role), typeof(Tenant), typeof(TenantSettings), typeof(EmailSettings), typeof(CdnPurgeSettings)]);
        foreach (var source in slugSources)
        {
            var ofA = RowOf(source, HandleA);
            var ofB = RowOf(source, HandleB);

            ofA.Should().NotBeNull($"{source.Name} has to be evaluable: a row of a handle that its own filter does not accept is a source an import cannot check");
            ofB.Should().NotBeNull(source.Name);
            source.IsRowOf(ofA!, HandleA).Should().BeTrue(source.Name);
            source.IsRowOf(ofA!, HandleB).Should().BeFalse($"{source.Name}: a row of handle A is not a row of handle B");
            source.IsRowOf(ofB!, HandleA).Should().BeFalse(source.Name);
        }
    }

    [Fact]
    public void A_row_with_the_right_slug_and_another_handles_derived_id_is_not_a_row_of_the_handle()
    {
        var derived = Inventory.Sources.Where(s => s.Key == TenantKey.Slug && s.DerivedIdOf(HandleA) is not null).ToList();

        derived.Select(s => s.DocumentType).Should().BeEquivalentTo([typeof(TenantSettings), typeof(EmailSettings), typeof(CdnPurgeSettings)]);
        foreach (var source in derived)
        {
            var row = RowOf(source, HandleA)!;
            source.IsRowOf(row, HandleA).Should().BeTrue(source.Name);

            source.DocumentType!.GetProperty("Id")!.SetValue(row, source.DerivedIdOf(HandleB));

            source.IsRowOf(row, HandleA).Should().BeFalse($"{source.Name}: the slug is right and the id is the one of handle B");
        }
    }

    [Fact]
    public void A_role_with_no_tenant_slug_is_not_a_row_of_any_handle()
    {
        var roles = Inventory.Sources.Single(s => s.DocumentType == typeof(Role));

        roles.IsRowOf(new Role { Id = Guid.NewGuid(), Name = "platform", TenantSlug = null }, HandleA).Should().BeFalse("a platform role has no tenant");
        roles.IsRowOf(new Role { Id = Guid.NewGuid(), Name = "own", TenantSlug = HandleA }, HandleA).Should().BeTrue();
        roles.IsRowOf(new UrlRedirect(), HandleA).Should().BeFalse("a row of another type is no row of the source");
    }

    [Fact]
    public void A_conjoined_source_takes_a_row_of_its_type_and_a_table_that_is_no_document_cannot_be_asked()
    {
        var inventory = Inventory;
        var redirects = inventory.Sources.Single(s => s.DocumentType == typeof(UrlRedirect));
        var counters = inventory.Sources.Single(s => s.Name == NumberCounterTable.Name);

        redirects.IsRowOf(new UrlRedirect(), HandleA).Should().BeTrue("the partition of the session is the tenant");
        redirects.IsRowOf(new Role(), HandleA).Should().BeFalse();
        var asked = () => counters.IsRowOf(new object(), HandleA);
        asked.Should().Throw<NotSupportedException>();
    }

    // ---------------------------------------------------------------- the order

    private static readonly Type[] Middle =
    [
        typeof(Content), typeof(FieldChange), typeof(UrlRedirect), typeof(ExternalNumberUse), typeof(ModuleSeededType), typeof(BlockBinding),
        typeof(BlockPreset), typeof(BlockSchema), typeof(ScreenDefinition), typeof(CollectionSync), typeof(QueryDefinition),
        typeof(RequestDefinition), typeof(TenantPackage), typeof(TenantPackageFile), typeof(ConfigTestCase), typeof(WorkflowDefinition),
        typeof(WorkflowRun), typeof(WorkflowExecutionLog), typeof(Connector),
    ];

    private static readonly Type[] First =
    [
        typeof(ContentTypeDefinition), typeof(ContentTypeSourcingPolicy), typeof(LocaleSettings), typeof(Role), typeof(UserGroup), typeof(TenantSettings),
    ];

    [Fact]
    public void Every_core_source_an_import_writes_has_a_place_in_the_order_and_the_order_is_the_one_pinned_here()
    {
        var inventory = Inventory;
        var written = inventory.Sources.Where(s => CoreTenantImportPolicies.IsCore(s) && Writes(inventory, s)).Select(s => s.Name).ToList();
        var expected = First.Select(t => t.FullName!)
            .Concat(Middle.Select(t => t.FullName!).Order(StringComparer.Ordinal))
            .Concat([typeof(EmailSettings).FullName!, typeof(CdnPurgeSettings).FullName!, typeof(Tenant).FullName!, NumberCounterTable.Name])
            .ToList();

        written.Should().NotBeEmpty();
        written.Order(StringComparer.Ordinal).Should().Equal(expected.Order(StringComparer.Ordinal),
            "a core source that is written and has no place here has to be given one: name it in TenantImportOrder or in the pinned list of this test");
        TenantImportOrder.Sort(written.Reverse<string>()).Should().Equal(expected);
        TenantImportOrder.Sort(written).Should().Equal(expected, "the order does not depend on the order the sources are given in");
    }

    [Fact]
    public void Every_name_the_order_places_names_a_source_of_this_host()
    {
        var names = Inventory.Sources.Select(s => s.Name).ToHashSet(StringComparer.Ordinal);

        TenantImportOrder.Named.Should().NotBeEmpty();
        TenantImportOrder.Named.Should().OnlyContain(n => names.Contains(n), "a name that is no source is a typo, and the source it meant is written by name in the middle");
    }

    [Fact]
    public void Members_and_files_come_after_every_other_written_source_and_before_the_tenant_row_and_the_counters()
    {
        var others = TenantImportOrder.Sort(
            [typeof(Role).FullName!, "BarakoCMS.Zed.Doc", typeof(CdnPurgeSettings).FullName!, typeof(Membership).FullName!, CoreTenantImportPolicies.StoredFileSource,
             typeof(Tenant).FullName!, NumberCounterTable.Name]);

        others.Should().Equal(
            typeof(Role).FullName, "BarakoCMS.Zed.Doc", typeof(CdnPurgeSettings).FullName, typeof(Membership).FullName, CoreTenantImportPolicies.StoredFileSource,
            typeof(Tenant).FullName, NumberCounterTable.Name);
        TenantImportOrder.KeyOf(typeof(Membership).FullName!).Rank.Should().Be(1_400);
        TenantImportOrder.KeyOf(CoreTenantImportPolicies.StoredFileSource).Rank.Should().Be(1_500);
    }

    [Fact]
    public void A_module_source_is_written_between_the_definitions_and_the_settings_by_name()
    {
        var order = TenantImportOrder.Sort(
            [NumberCounterTable.Name, typeof(Tenant).FullName!, "BarakoCMS.Zed.Doc", typeof(CdnPurgeSettings).FullName!, "BarakoCMS.Alpha.Doc", typeof(Role).FullName!]);

        order.Should().Equal(typeof(Role).FullName, "BarakoCMS.Alpha.Doc", "BarakoCMS.Zed.Doc", typeof(CdnPurgeSettings).FullName, typeof(Tenant).FullName, NumberCounterTable.Name);
    }

    // ---------------------------------------------------------------- finished

    [Fact]
    public void The_stored_numbers_of_the_finished_states_are_the_numbers_of_their_enums()
    {
        CoreTenantImportPolicies.WorkflowRunFinished.Should().Equal(
            new[] { RunStatus.Succeeded, RunStatus.Failed, RunStatus.PartiallyFailed, RunStatus.Cancelled }.Select(s => (long)s));
        CoreTenantImportPolicies.FieldChangeFinished.Should().Equal(
            Enum.GetValues<FieldChangeState>().Where(s => s != FieldChangeState.Running).Select(s => (long)s));
        CoreTenantImportPolicies.ImportJobFinished.Should().Equal(
            new[] { BarakoCMS.Import.ImportJobState.Completed, BarakoCMS.Import.ImportJobState.Failed, BarakoCMS.Import.ImportJobState.Stopped }.Select(s => (long)s));

        foreach (var (type, name) in new[] { (typeof(WorkflowRun), typeof(WorkflowRun).FullName!), (typeof(FieldChange), typeof(FieldChange).FullName!), (typeof(BarakoCMS.Import.ImportJob), CoreTenantImportPolicies.ImportJobSource) })
        {
            var finished = CoreTenantImportPolicies.Decisions[name].Finished;
            finished.Should().NotBeNull(name);
            type.GetProperty(finished!.Member)!.PropertyType.IsEnum.Should().BeTrue($"{name}.{finished.Member} is stored as the number of an enum");
        }
    }

    [Fact]
    public void Only_the_sources_named_here_have_an_adjustment_so_a_new_one_is_a_decision()
    {
        var adjusted = CoreTenantImportPolicies.Decisions.Where(d => d.Value.Adjust is not null).Select(d => d.Key).Order(StringComparer.Ordinal);

        adjusted.Should().Equal(new[]
        {
            typeof(WorkflowDefinition).FullName!, typeof(CollectionSync).FullName!, typeof(WorkflowRun).FullName!,
            typeof(Role).FullName!, typeof(UserGroup).FullName!, typeof(TenantSettings).FullName!,
            typeof(WorkflowExecutionLog).FullName!, typeof(ContentTypeDefinition).FullName!,
        }.Order(StringComparer.Ordinal));
    }

    [Fact]
    public void A_token_field_a_file_left_public_is_raised_to_hidden_and_the_other_fields_are_left_as_declared()
    {
        var definition = new ContentTypeDefinition
        {
            Name = "t",
            Fields =
            [
                new FieldDefinition { Name = "claim", Type = "token", Sensitivity = SensitivityLevel.Public },
                new FieldDefinition { Name = "open", Type = "text", Sensitivity = SensitivityLevel.Public },
                new FieldDefinition { Name = "kept", Type = "token", Sensitivity = SensitivityLevel.Sensitive },
            ],
        };

        CoreTenantImportPolicies.Decisions[typeof(ContentTypeDefinition).FullName!].Adjust!(definition, new TenantImportAdjust(DateTimeOffset.UtcNow, true));

        definition.Fields.Select(f => f.Sensitivity).Should().Equal(SensitivityLevel.Hidden, SensitivityLevel.Public, SensitivityLevel.Sensitive);
    }

    [Fact]
    public void A_workflow_run_is_adjusted_to_act_as_nobody()
    {
        var run = new WorkflowRun { RunAsUserId = Guid.NewGuid(), RunAsContentTypes = ["page"], StartedBy = Guid.NewGuid() };

        CoreTenantImportPolicies.Decisions[typeof(WorkflowRun).FullName!].Adjust!(run, new TenantImportAdjust(DateTimeOffset.UtcNow, true));

        run.RunAsUserId.Should().BeNull();
        run.RunAsContentTypes.Should().BeNull();
        run.Imported.Should().BeTrue("no user reads as nobody, which judges no rights");
        run.StartedBy.Should().NotBeNull("who started a run is shown and judges nothing");
    }

    [Fact]
    public void The_adjustment_switches_off_unless_the_request_keeps_enabled_and_always_arms_the_schedule_at_the_time_of_the_write()
    {
        var now = new DateTimeOffset(2026, 12, 14, 10, 0, 0, TimeSpan.Zero);
        var definition = CoreTenantImportPolicies.Decisions[typeof(WorkflowDefinition).FullName!].Adjust!;
        var sync = CoreTenantImportPolicies.Decisions[typeof(CollectionSync).FullName!].Adjust!;

        var off = new WorkflowDefinition
        {
            Enabled = true, ScheduleArmedAt = new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc), LastSavedBy = Guid.NewGuid(), LastSavedInTenant = "somewhere",
        };
        definition(off, new TenantImportAdjust(now, false));
        var kept = new WorkflowDefinition { Enabled = true };
        definition(kept, new TenantImportAdjust(now, true));
        var keptOff = new WorkflowDefinition { Enabled = false };
        definition(keptOff, new TenantImportAdjust(now, true));
        var syncOff = new CollectionSync { Enabled = true };
        sync(syncOff, new TenantImportAdjust(now, false));
        var syncKept = new CollectionSync { Enabled = true };
        sync(syncKept, new TenantImportAdjust(now, true));

        off.Enabled.Should().BeFalse();
        off.LastSavedBy.Should().BeNull("a scheduled run acts as the last saver, and an import is no save by a person");
        off.LastSavedInTenant.Should().BeNull();
        kept.Enabled.Should().BeTrue();
        keptOff.Enabled.Should().BeFalse("a workflow that was off stays off");
        new[] { off, kept, keptOff }.Should().OnlyContain(d => d.ScheduleArmedAt == now.UtcDateTime);
        syncOff.Enabled.Should().BeFalse();
        syncKept.Enabled.Should().BeTrue();
    }

    // ---------------------------------------------------------------- shape

    private static void Check(string json) => TenantImportRowShape.Check(Encoding.UTF8.GetBytes(json));

    [Theory]
    [InlineData("[1,2]")]
    [InlineData("\"text\"")]
    [InlineData("12")]
    [InlineData("null")]
    [InlineData("")]
    [InlineData("{\"a\":1} {\"b\":2}")]
    [InlineData("{\"a\":1")]
    [InlineData("{\"$type\":\"System.Object\"}")]
    [InlineData("{\"\\u0024type\":\"System.Object\"}")]
    [InlineData("{\"$ref\":\"1\"}")]
    public void A_line_that_is_not_one_plain_object_is_refused_with_the_fixed_sentence(string line)
    {
        var refused = () => Check(line);

        refused.Should().Throw<TenantImportStopException>().WithMessage(TenantImportMessages.BadRow);
    }

    [Fact]
    public void A_line_nested_past_the_depth_limit_is_refused_and_one_at_the_limit_is_not()
    {
        string Nested(int depth) => "{\"a\":" + string.Concat(Enumerable.Repeat("[", depth - 1)) + string.Concat(Enumerable.Repeat("]", depth - 1)) + "}";

        var atLimit = () => Check(Nested(TenantImportLimits.MaxRowDepth));
        var past = () => Check(Nested(TenantImportLimits.MaxRowDepth + 1));

        atLimit.Should().NotThrow();
        past.Should().Throw<TenantImportStopException>().WithMessage(TenantImportMessages.BadRow);
    }

    [Fact]
    public void A_dollar_name_below_the_top_level_is_data_and_not_a_type_marker()
    {
        var accepted = () => Check("{\"Data\":{\"$type\":\"a user key\"}}");

        accepted.Should().NotThrow();
    }

    // ---------------------------------------------------------------- the tenant row

#pragma warning disable CS0618 // Branding is obsolete, and an import still carries it
    [Fact]
    public void The_tenant_row_gives_a_cleaned_name_and_at_most_twenty_cleaned_branding_entries()
    {
        var archived = new Tenant { Name = "  Acme\u0007 \u200BClub " + new string('x', 400), Branding = [] };
        for (var i = 0; i < 25; i++)
        {
            archived.Branding[$"key{i:D2}"] = $"value\u0007{i}";
        }

        archived.Branding["  "] = "blank key";
        archived.Branding["k\u0001"] = "control";
        var claimed = new Tenant { Name = "claimed" };
        var warnings = new Dictionary<string, long>();

        TenantImportTenantRow.Apply(archived, claimed, warnings);

        claimed.Name.Should().StartWith("Acme Club xxx");
        claimed.Name.Length.Should().BeLessThanOrEqualTo(TenantImportLimits.MaxText);
        claimed.Name.Should().NotContain("\u0007").And.NotContain("\u200B");
        claimed.Branding.Should().HaveCount(TenantImportLimits.MaxBrandingEntries);
        claimed.Branding.Values.Should().OnlyContain(v => !v.Contains('\u0007'));
        warnings.Should().ContainKey(TenantImportTenantRow.BrandingDropped);
        warnings[TenantImportTenantRow.BrandingDropped].Should().Be(27 - TenantImportLimits.MaxBrandingEntries);
        warnings.Should().NotContainKey(TenantImportTenantRow.NameDropped);
    }

    [Fact]
    public void A_name_that_is_blank_once_cleaned_is_dropped_and_counted_and_the_claimed_name_stays()
    {
        var claimed = new Tenant { Name = "claimed" };
        var warnings = new Dictionary<string, long>();

        TenantImportTenantRow.Apply(new Tenant { Name = " \u0007\u200B  " }, claimed, warnings);

        claimed.Name.Should().Be("claimed");
        warnings.Should().Equal(new Dictionary<string, long> { [TenantImportTenantRow.NameDropped] = 1 });
        claimed.Branding.Should().BeEmpty();
    }
#pragma warning restore CS0618

    // ---------------------------------------------------------------- what an import never grants

    private static Role TenantRole(Action<Role>? change = null)
    {
        var role = new Role { Id = Guid.NewGuid(), Name = $"role-{Guid.NewGuid():N}", TenantSlug = HandleA, SystemCapabilities = ["view_content"] };
        change?.Invoke(role);
        return role;
    }

    [Fact]
    public void A_role_of_the_handle_passes_and_every_way_to_reach_past_the_handle_is_refused()
    {
        // The wildcard is itself a platform capability, so the plain capability here is another one: each rule is reached on its own.
        var refused = new Dictionary<string, Role>
        {
            ["platform flag"] = TenantRole(r => r.IsPlatform = true),
            ["built in id"] = TenantRole(r => r.Id = SystemRoles.AdminRoleId),
            ["reserved name"] = TenantRole(r => r.Name = " superadmin "),
            ["platform capability"] = TenantRole(r => r.SystemCapabilities = [SystemCapabilities.ManageRoles.ToUpperInvariant()]),
            ["wildcard with padding"] = TenantRole(r => r.SystemCapabilities = [" * "]),
        };

        TenantImportReachRules.CheckRole(TenantRole(r => r.Invitable = true));
        foreach (var (what, role) in refused)
        {
            var check = () => TenantImportReachRules.CheckRole(role);

            check.Should().Throw<TenantImportStopException>(what).WithMessage(TenantImportMessages.ReachRow);
        }
    }

    [Fact]
    public void A_padded_capability_grants_nothing_so_it_is_not_taken_for_a_platform_capability()
    {
        var padded = TenantRole(r => r.SystemCapabilities = [" manage_roles "]);

        PlatformRoles.CarriesPlatformCapability(padded).Should().BeFalse("a gate compares a capability exactly, so a padded one grants nothing");
        TenantImportReachRules.CheckRole(padded);
    }

    private static TenantImportReachRules.RoleLoader Stored(params Role[] roles) =>
        (ids, _) => ValueTask.FromResult<IReadOnlyList<Role>>([.. roles.Where(r => ids.Contains(r.Id))]);

    [Fact]
    public async Task A_group_that_names_SuperAdmin_is_refused_even_when_the_role_row_cannot_be_read()
    {
        var ct = TestContext.Current.CancellationToken;
        var group = new UserGroup { RoleIds = [Guid.NewGuid(), SystemRoles.SuperAdminRoleId] };

        var nothingStored = async () => await TenantImportReachRules.CheckGroupAsync(group, Stored(), ct);
        var noLoader = async () => await TenantImportReachRules.CheckGroupAsync(group, load: null, ct);

        await nothingStored.Should().ThrowAsync<TenantImportStopException>().WithMessage(TenantImportMessages.ReachRow);
        await noLoader.Should().ThrowAsync<TenantImportStopException>().WithMessage(TenantImportMessages.ReachRow);
    }

    [Fact]
    public async Task A_group_is_refused_for_a_stored_role_with_a_platform_capability_and_passes_for_roles_without_one_or_that_are_not_stored()
    {
        var ct = TestContext.Current.CancellationToken;
        var capable = new Role { Id = Guid.NewGuid(), Name = "capable", SystemCapabilities = [SystemCapabilities.ManageTenants] };
        var plain = new Role { Id = Guid.NewGuid(), Name = "plain", IsPlatform = true, SystemCapabilities = ["view_content"] };

        var refused = async () => await TenantImportReachRules.CheckGroupAsync(new UserGroup { RoleIds = [plain.Id, capable.Id] }, Stored(plain, capable), ct);
        var unread = async () => await TenantImportReachRules.CheckGroupAsync(new UserGroup { RoleIds = [Guid.NewGuid()] }, load: null, ct);

        await refused.Should().ThrowAsync<TenantImportStopException>().WithMessage(TenantImportMessages.ReachRow);
        await unread.Should().ThrowAsync<TenantImportStopException>().WithMessage(TenantImportMessages.ReachRow);
        await TenantImportReachRules.CheckGroupAsync(new UserGroup { RoleIds = [] }, load: null, ct);
        await TenantImportReachRules.CheckGroupAsync(new UserGroup { RoleIds = [plain.Id, Guid.NewGuid()] }, Stored(plain), ct);
    }

    [Fact]
    public void The_tenant_route_and_the_import_share_one_rule_for_a_settings_value()
    {
        TenantSettingsValues.MaxLength.Should().Be(2048);
        TenantSettingsValues.Acceptable(ModuleSettingsKind.Url, "https://a.example/").Should().BeTrue();
        TenantSettingsValues.Acceptable(ModuleSettingsKind.Url, "http://a.example/").Should().BeFalse();
        TenantSettingsValues.Acceptable(ModuleSettingsKind.Mailbox, "a@example.test, b@example.test").Should().BeFalse();
        TenantSettingsValues.Acceptable(ModuleSettingsKind.Text, new string('x', 2049)).Should().BeFalse();
        TenantSettingsValues.Acceptable(ModuleSettingsKind.Text, new string('x', 2048)).Should().BeTrue();
    }

    [Fact]
    public void A_settings_row_with_values_cannot_be_judged_without_the_modules_of_the_host()
    {
        var row = new TenantSettings { Values = new() { ["a:b"] = "c" } };

        var judged = () => TenantImportSettingsRules.Check(row, catalogue: null, new Dictionary<string, long>());
        TenantImportSettingsRules.Check(new TenantSettings(), catalogue: null, new Dictionary<string, long>());

        judged.Should().Throw<TenantImportStopException>().WithMessage(TenantImportMessages.SettingsValue);
    }

    [Fact]
    public void A_declared_url_key_with_an_http_value_fails_and_a_key_of_a_module_that_is_not_enabled_is_left_out()
    {
        var smtp = new BarakoCMS.Email.Smtp.SmtpEmailModule();
        var s3 = new BarakoCMS.Files.S3.S3FilesModule();
        var enabled = ModuleCatalogue.Of([smtp, s3], [smtp, s3]);
        var s3Off = ModuleCatalogue.Of([smtp, s3], [smtp]);
        var url = TenantSettings.ValueKey("Files.S3", "PublicBaseUrl");
        var mail = TenantSettings.ValueKey("Email.Smtp", "From");
        TenantSettings Row(string value) => new() { Values = new() { [mail] = "from@example.test", [url] = value } };

        foreach (var bad in new[] { "http://files.example/", "ftp://files.example/", "javascript:alert(1)", "files.example", "https://x/" + new string('y', 2048) })
        {
            var check = () => TenantImportSettingsRules.Check(Row(bad), enabled, new Dictionary<string, long>());

            check.Should().Throw<TenantImportStopException>(bad).WithMessage(TenantImportMessages.SettingsValue);
        }

        var good = Row("https://files.example/");
        var warnings = new Dictionary<string, long>();
        TenantImportSettingsRules.Check(good, enabled, warnings);
        good.Values.Keys.Should().BeEquivalentTo([mail, url]);
        warnings.Should().BeEmpty();

        var off = Row("http://files.example/");
        var offWarnings = new Dictionary<string, long>();
        TenantImportSettingsRules.Check(off, s3Off, offWarnings);
        off.Values.Keys.Should().BeEquivalentTo([mail], "a module that is not enabled declares nothing, so its value is never read and is left out");
        offWarnings.Should().Equal(new Dictionary<string, long> { [TenantImportSettingsRules.Dropped] = 1 });
    }

    // ---------------------------------------------------------------- redaction on import

    private static string Redacted(string json, TenantExportPolicy? policy, IDictionary<string, long> warnings) =>
        Encoding.UTF8.GetString(TenantImportRedaction.Apply(Encoding.UTF8.GetBytes(json), policy, warnings).Span);

    [Fact]
    public void The_properties_an_export_drops_are_dropped_again_and_counted_and_a_row_without_them_is_returned_as_it_came()
    {
        var policy = TenantExportPolicy.Redacted(TenantExportRedactors.TenantSettings, "ProtectedValues", "protectedtoken");
        var warnings = new Dictionary<string, long>();

        var clean = "{ \"Id\": 1,  \"Values\": { \"a\": \"b\" } }";
        Redacted(clean, policy, warnings).Should().Be(clean, "an export's own file has nothing to drop, so the bytes are the ones it wrote");
        warnings.Should().BeEmpty();

        var dropped = Redacted("{\"Id\":1,\"PROTECTEDVALUES\":{\"k\":\"SECRET\"},\"ProtectedToken\":\"SECRET\",\"Values\":{\"a\":\"b\"}}", policy, warnings);

        dropped.Should().NotContain("SECRET").And.Contain("\"Values\"");
        warnings.Should().Equal(new Dictionary<string, long> { [TenantImportRedaction.Blanked] = 2 });
    }

    [Fact]
    public void The_redactor_of_the_export_is_run_again_so_a_credential_header_in_a_file_is_blanked_and_counted()
    {
        var policy = TenantExportPolicy.Redacted(TenantExportRedactors.RequestDefinition);
        var warnings = new Dictionary<string, long>();

        var blanked = Redacted("{\"Id\":1,\"HeaderTemplates\":{\"Authorization\":\"Bearer SECRETTOKEN\",\"Accept\":\"text/plain\"}}", policy, warnings);

        blanked.Should().NotContain("SECRETTOKEN").And.Contain("text/plain");
        warnings.Should().Equal(new Dictionary<string, long> { [TenantImportRedaction.Blanked] = 1 });
    }

    [Fact]
    public void A_source_with_nothing_to_drop_is_not_parsed_and_a_line_that_is_no_object_is_a_bad_row()
    {
        var warnings = new Dictionary<string, long>();

        Redacted("not json at all", null, warnings).Should().Be("not json at all");
        var broken = () => Redacted("[\"ARCHIVEMARKER\"]", TenantExportPolicy.Redacted(TenantExportRedactors.TenantSettings, "X"), warnings);

        broken.Should().Throw<TenantImportStopException>().WithMessage(TenantImportMessages.BadRow);
    }

    // ---------------------------------------------------------------- counters

    [Fact]
    public void The_counter_statement_is_fixed_text_that_keeps_the_higher_value_with_a_parameter_for_every_value()
    {
        var sql = TenantImportCounters.Sql("public");

        sql.Count(c => c == '?').Should().Be(4, "tenant, series, period and value are parameters, and nothing of the file is in the text");
        sql.Should().Contain("insert into public.barako_number_counters").And.Contain("greatest(c.last_value, excluded.last_value)");
        TenantImportCounters.Sql("public").Should().Be(sql);
    }

    [Fact]
    public void The_limits_an_import_adds_are_the_smallest_values_that_hold_what_a_host_writes()
    {
        TenantImportLimits.MaxRowDepth.Should().Be(64);
        TenantImportLimits.MaxBrandingEntries.Should().Be(20);
        TenantImportLimits.MaxCounterText.Should().Be(200);
    }
}
