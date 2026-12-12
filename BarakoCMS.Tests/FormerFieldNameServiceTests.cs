using System.Security.Claims;
using barakoCMS.Core.Interfaces;
using barakoCMS.Infrastructure.Multitenancy;
using barakoCMS.Infrastructure.Services;
using barakoCMS.Models;
using FluentAssertions;
using Marten;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace BarakoCMS.Tests;

/// <summary>
/// The names a field had before, read from the type's stored renames, and what the scrub does with
/// a value kept under one of them in an earlier version.
/// </summary>
[Collection("Integration1")]
public sealed class FormerFieldNameServiceTests : IDisposable
{
    private readonly IServiceScope _scope;

    public FormerFieldNameServiceTests(IntegrationTestFixture fixture) => _scope = fixture.Services.CreateScope();

    public void Dispose() => _scope.Dispose();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private IQuerySession Query => _scope.ServiceProvider.GetRequiredService<IQuerySession>();

    private ISensitivityService Service() => new SensitivityService(
        Query, new ConfigurationBuilder().Build(), new TenantContext());

    private async Task<ClaimsPrincipal> PlainCallerAsync()
    {
        var role = new Role { Id = Guid.NewGuid(), Name = $"former_{Guid.NewGuid():N}" };
        var user = new User
        {
            Id = Guid.NewGuid(),
            Username = $"former-{Guid.NewGuid():N}",
            Email = $"former-{Guid.NewGuid():N}@example.com",
            RoleIds = [role.Id],
        };
        var session = _scope.ServiceProvider.GetRequiredService<IDocumentSession>();
        session.Store(role);
        session.Store(user);
        await session.SaveChangesAsync(Ct);
        return new ClaimsPrincipal(new ClaimsIdentity([new Claim("UserId", user.Id.ToString())], authenticationType: "test"));
    }

    private async Task StoreChangeAsync(
        string type, string from, string to, FieldChangeKind kind = FieldChangeKind.Rename, string? typeAs = null,
        FieldChangeState state = FieldChangeState.Completed)
    {
        var session = _scope.ServiceProvider.GetRequiredService<IDocumentSession>();
        session.Store(new FieldChange
        {
            Id = Guid.NewGuid(), ContentType = typeAs ?? type, Field = from, NewName = to, Kind = kind, State = state,
        });
        await session.SaveChangesAsync(Ct);
    }

    private static string NewType() => "formerlineage" + Guid.NewGuid().ToString("n")[..10];

    [Fact]
    public async Task A_name_is_followed_through_every_rename_that_left_it()
    {
        var type = NewType();
        await StoreChangeAsync(type, "Doctor", "Practitioner");
        await StoreChangeAsync(type, "Practitioner", "Physician");

        var lineage = await FieldLineage.LoadAsync(Query, type, Ct);

        lineage.FormerNamesOf("Physician").Should().BeEquivalentTo(["Practitioner", "Doctor"]);
        lineage.FormerNamesOf("Practitioner").Should().BeEquivalentTo(["Doctor"]);
        lineage.FormerNamesOf("Doctor").Should().BeEmpty();
    }

    [Fact]
    public async Task A_field_renamed_away_and_back_does_not_list_itself()
    {
        var type = NewType();
        await StoreChangeAsync(type, "Doctor", "Practitioner");
        await StoreChangeAsync(type, "Practitioner", "Doctor");

        var lineage = await FieldLineage.LoadAsync(Query, type, Ct);

        lineage.FormerNamesOf("Doctor").Should().BeEquivalentTo(["Practitioner"]);
        lineage.FormerNamesOf("Practitioner").Should().BeEquivalentTo(["Doctor"]);
    }

    [Fact]
    public async Task Two_fields_that_held_a_name_in_turn_both_list_it()
    {
        var type = NewType();
        await StoreChangeAsync(type, "Doctor", "Practitioner");
        await StoreChangeAsync(type, "Practitioner", "Physician");
        await StoreChangeAsync(type, "Nurse", "Practitioner");

        var lineage = await FieldLineage.LoadAsync(Query, type, Ct);

        lineage.FormerNamesOf("Practitioner").Should().BeEquivalentTo(["Doctor", "Nurse"], "the name was reached from both");
        lineage.FormerNamesOf("Physician").Should().BeEquivalentTo(["Practitioner", "Doctor", "Nurse"]);
    }

    [Fact]
    public async Task A_rename_of_another_type_is_not_this_types()
    {
        var type = NewType();
        await StoreChangeAsync(type, "Doctor", "Practitioner");
        await StoreChangeAsync(NewType(), "Nurse", "Practitioner");

        var lineage = await FieldLineage.LoadAsync(Query, type, Ct);

        lineage.FormerNamesOf("Practitioner").Should().BeEquivalentTo(["Doctor"]);
    }

    [Fact]
    public async Task A_change_that_is_not_a_rename_is_not_a_former_name()
    {
        var type = NewType();
        await StoreChangeAsync(type, "Doctor", "Practitioner");
        await StoreChangeAsync(type, "Title", "Heading", FieldChangeKind.Convert);

        var lineage = await FieldLineage.LoadAsync(Query, type, Ct);

        lineage.FormerNamesOf("Heading").Should().BeEmpty();
        lineage.FormerNamesOf("Practitioner").Should().BeEquivalentTo(["Doctor"]);
    }

    [Fact]
    public async Task The_type_name_of_a_rename_is_matched_ignoring_case()
    {
        var type = NewType();
        await StoreChangeAsync(type, "Doctor", "Practitioner", typeAs: type.ToUpperInvariant());

        var lineage = await FieldLineage.LoadAsync(Query, type, Ct);

        lineage.FormerNamesOf("Practitioner").Should().BeEquivalentTo(["Doctor"]);
    }

    [Fact]
    public async Task A_type_with_no_rename_has_no_former_names()
    {
        var lineage = await FieldLineage.LoadAsync(Query, NewType(), Ct);

        lineage.FormerNamesOf("Anything").Should().BeEmpty();
    }

    private async Task<string> OwnerHiddenTypeAsync()
    {
        var type = NewType();
        var session = _scope.ServiceProvider.GetRequiredService<IDocumentSession>();
        session.Store(new ContentTypeDefinition
        {
            Id = Guid.NewGuid(),
            Name = type,
            DisplayName = type,
            Fields =
            [
                new FieldDefinition { Name = "Name", DisplayName = "Name", Type = "string" },
                new FieldDefinition { Name = "Phone", DisplayName = "Phone", Type = "string", ShownWhenListedIn = "ShownFields" },
                new FieldDefinition { Name = "ShownFields", DisplayName = "Shown fields", Type = "array" },
            ],
        });
        await session.SaveChangesAsync(Ct);
        await StoreChangeAsync(type, "Cell", "Phone");
        return type;
    }

    [Fact]
    public async Task An_earlier_version_loses_the_old_name_of_a_field_its_owner_has_not_listed()
    {
        var type = await OwnerHiddenTypeAsync();
        var caller = await PlainCallerAsync();
        var entry = new Content
        {
            Id = Guid.NewGuid(), ContentType = type,
            Data = new Dictionary<string, object> { ["Name"] = "Bea", ["Phone"] = "0917", ["ShownFields"] = new List<object>() },
        };
        var older = new Dictionary<string, object> { ["Name"] = "Bea", ["Cell"] = "0917", ["Phone"] = "0918" };

        await Service().ApplyPastAsync(entry, older, new DefaultHttpContext { User = caller }, Ct);

        older.Should().ContainKey("Name");
        older.Should().NotContainKey("Cell", "the owner has not listed Phone, which is what Cell was");
        older.Should().NotContainKey("Phone", "a version written after the rename holds the current name, hidden as before");
    }

    [Fact]
    public async Task An_earlier_version_keeps_the_old_name_of_a_field_its_owner_has_listed()
    {
        var type = await OwnerHiddenTypeAsync();
        var caller = await PlainCallerAsync();
        var entry = new Content
        {
            Id = Guid.NewGuid(), ContentType = type,
            Data = new Dictionary<string, object> { ["Name"] = "Bea", ["Phone"] = "0917", ["ShownFields"] = new List<object> { "Phone" } },
        };
        var older = new Dictionary<string, object> { ["Name"] = "Bea", ["Cell"] = "0917" };

        await Service().ApplyPastAsync(entry, older, new DefaultHttpContext { User = caller }, Ct);

        older.Should().ContainKey("Cell");
    }

    [Fact]
    public async Task The_scrub_of_the_entry_as_it_is_now_knows_no_former_names()
    {
        var type = await OwnerHiddenTypeAsync();
        var caller = await PlainCallerAsync();
        var entry = new Content
        {
            Id = Guid.NewGuid(), ContentType = type,
            Data = new Dictionary<string, object> { ["Name"] = "Bea", ["Phone"] = "0917", ["ShownFields"] = new List<object>() },
        };
        var data = new Dictionary<string, object> { ["Name"] = "Bea", ["Cell"] = "0917" };

        await Service().ApplyAsync(entry, data, new DefaultHttpContext { User = caller }, Ct);

        data.Should().ContainKey("Cell", "only a read of an earlier version asks for the old names");
    }

    [Fact]
    public async Task A_key_two_fields_held_in_turn_is_masked_for_each_without_failing()
    {
        var type = NewType();
        var session = _scope.ServiceProvider.GetRequiredService<IDocumentSession>();
        session.Store(new ContentTypeDefinition
        {
            Id = Guid.NewGuid(),
            Name = type,
            DisplayName = type,
            Fields =
            [
                new FieldDefinition { Name = "Practitioner", DisplayName = "Practitioner", Type = "string", Sensitivity = SensitivityLevel.Hidden },
                new FieldDefinition { Name = "Physician", DisplayName = "Physician", Type = "string", Sensitivity = SensitivityLevel.Sensitive, Mask = FieldMask.Last4 },
            ],
        });
        await session.SaveChangesAsync(Ct);
        await StoreChangeAsync(type, "Doctor", "Practitioner");
        await StoreChangeAsync(type, "Doctor", "Physician");
        var caller = await PlainCallerAsync();
        var entry = new Content { Id = Guid.NewGuid(), ContentType = type, Data = new Dictionary<string, object>() };
        var older = new Dictionary<string, object>
        {
            ["Doctor"] = "09170001111", ["Practitioner"] = "09170002222", ["Physician"] = "09170003333", ["Other"] = "kept",
        };

        await Service().ApplyPastAsync(entry, older, new DefaultHttpContext { User = caller }, Ct);

        older.Should().ContainKey("Other", "the control: a key no field reaches is left alone");
        older.Should().NotContainKey("Doctor", "the Hidden field took it out and the Last4 one found nothing left to mask");
        older.Should().NotContainKey("Practitioner", "a version written after the rename holds the current name of a Hidden field");
        older["Physician"].Should().Be("*******3333", "and the current name of the Last4 one is masked by its own field");
    }

    private async Task<string> TypeDeclaringAsync(FieldDefinition field)
    {
        var type = NewType();
        var session = _scope.ServiceProvider.GetRequiredService<IDocumentSession>();
        session.Store(new ContentTypeDefinition
        {
            Id = Guid.NewGuid(),
            Name = type,
            DisplayName = type,
            Fields =
            [
                new FieldDefinition { Name = "Name", DisplayName = "Name", Type = "string" },
                field,
                new FieldDefinition { Name = "ShownFields", DisplayName = "Shown fields", Type = "array" },
            ],
        });
        await session.SaveChangesAsync(Ct);
        return type;
    }

    private static FieldDefinition OwnerHidden(string name) =>
        new() { Name = name, DisplayName = name, Type = "string", ShownWhenListedIn = "ShownFields" };

    private static Dictionary<string, object> HeldUnderBothNames() => new()
    {
        ["Name"] = "Bea", ["Phone"] = "0917", ["Phone2"] = "0917", ["ShownFields"] = new List<object>(),
    };

    // A rename copies the value to the new name before the type declares it, and drops the old
    // name after, so for as long as it runs an entry holds the value under both.
    [Theory]
    [InlineData("Phone", "before the type declares the new name")]
    [InlineData("Phone2", "after the type declares the new name")]
    public async Task While_a_rename_runs_a_field_its_owner_has_not_listed_is_hidden_under_both_names(string declared, string window)
    {
        var type = await TypeDeclaringAsync(OwnerHidden(declared));
        await StoreChangeAsync(type, "Phone", "Phone2", state: FieldChangeState.Running);
        var caller = await PlainCallerAsync();
        var entry = new Content { Id = Guid.NewGuid(), ContentType = type, Data = HeldUnderBothNames() };
        var data = new Dictionary<string, object>(entry.Data);

        await Service().ApplyAsync(entry, data, new DefaultHttpContext { User = caller }, Ct);

        data.Should().ContainKey("Name", "the control: a field nobody hides is served");
        data.Should().NotContainKey("Phone", window).And.NotContainKey("Phone2", window);
    }

    [Fact]
    public async Task A_read_of_data_without_an_entry_hides_both_names_of_a_running_rename()
    {
        var type = await TypeDeclaringAsync(OwnerHidden("Phone"));
        await StoreChangeAsync(type, "Phone", "Phone2", state: FieldChangeState.Running);
        var caller = await PlainCallerAsync();
        var data = HeldUnderBothNames();

        await Service().ApplyAsync(type, SensitivityLevel.Public, data, new DefaultHttpContext { User = caller }, Ct);

        data.Should().ContainKey("Name");
        data.Should().NotContainKey("Phone").And.NotContainKey("Phone2");
    }

    [Fact]
    public async Task A_listed_field_keeps_both_names_while_a_rename_runs()
    {
        var type = await TypeDeclaringAsync(OwnerHidden("Phone"));
        await StoreChangeAsync(type, "Phone", "Phone2", state: FieldChangeState.Running);
        var caller = await PlainCallerAsync();
        var entry = new Content { Id = Guid.NewGuid(), ContentType = type, Data = HeldUnderBothNames() };
        entry.Data["ShownFields"] = new List<object> { "Phone" };
        var data = new Dictionary<string, object>(entry.Data);

        await Service().ApplyAsync(entry, data, new DefaultHttpContext { User = caller }, Ct);

        data.Should().ContainKey("Phone").And.ContainKey("Phone2");
    }

    [Theory]
    [InlineData("Practitioner", "Doctor", "Practitioner")]
    [InlineData("Doctor", "Doctor", "Practitioner")]
    public async Task While_a_rename_runs_a_field_above_Public_is_masked_under_both_names(string declared, string from, string to)
    {
        var type = await TypeDeclaringAsync(new FieldDefinition
        {
            Name = declared, DisplayName = declared, Type = "string", Sensitivity = SensitivityLevel.Hidden,
        });
        await StoreChangeAsync(type, from, to, state: FieldChangeState.Running);
        var caller = await PlainCallerAsync();
        var entry = new Content { Id = Guid.NewGuid(), ContentType = type, Data = new Dictionary<string, object>() };
        var data = new Dictionary<string, object> { ["Name"] = "Bea", ["Doctor"] = "09170001111", ["Practitioner"] = "09170001111" };

        await Service().ApplyAsync(entry, data, new DefaultHttpContext { User = caller }, Ct);

        data.Should().ContainKey("Name");
        data.Should().NotContainKey("Doctor").And.NotContainKey("Practitioner");
    }

    [Theory]
    [InlineData(FieldChangeState.Completed)]
    [InlineData(FieldChangeState.Abandoned)]
    public async Task A_rename_that_is_not_running_leaves_a_key_the_type_does_not_declare_alone(FieldChangeState state)
    {
        var type = await TypeDeclaringAsync(OwnerHidden("Phone2"));
        await StoreChangeAsync(type, "Phone", "Phone2", state: state);
        var caller = await PlainCallerAsync();
        var entry = new Content { Id = Guid.NewGuid(), ContentType = type, Data = HeldUnderBothNames() };
        var data = new Dictionary<string, object>(entry.Data);

        await Service().ApplyAsync(entry, data, new DefaultHttpContext { User = caller }, Ct);

        data.Should().NotContainKey("Phone2", "the declared field is hidden as before");
        data.Should().ContainKey("Phone", "the rename is over, so only a read of an earlier version asks for the old name");
    }

    [Fact]
    public async Task A_type_with_no_rename_leaves_a_key_the_type_does_not_declare_alone()
    {
        var type = await TypeDeclaringAsync(OwnerHidden("Phone"));
        var caller = await PlainCallerAsync();
        var entry = new Content { Id = Guid.NewGuid(), ContentType = type, Data = HeldUnderBothNames() };
        var data = new Dictionary<string, object>(entry.Data);

        await Service().ApplyAsync(entry, data, new DefaultHttpContext { User = caller }, Ct);

        data.Should().NotContainKey("Phone");
        data.Should().ContainKey("Phone2");
    }

    [Fact]
    public async Task The_other_name_of_a_running_rename_is_not_a_name_of_another_type()
    {
        var type = await TypeDeclaringAsync(OwnerHidden("Phone"));
        await StoreChangeAsync(type, "Phone", "Phone2", state: FieldChangeState.Running, typeAs: NewType());
        var caller = await PlainCallerAsync();
        var entry = new Content { Id = Guid.NewGuid(), ContentType = type, Data = HeldUnderBothNames() };
        var data = new Dictionary<string, object>(entry.Data);

        await Service().ApplyAsync(entry, data, new DefaultHttpContext { User = caller }, Ct);

        data.Should().ContainKey("Phone2");
    }

    private SensitivityService Counting() => new(Query, new ConfigurationBuilder().Build(), new TenantContext());

    [Fact]
    public async Task A_read_of_an_entry_holding_only_declared_keys_does_not_read_the_renames()
    {
        var type = await TypeDeclaringAsync(OwnerHidden("Phone"));
        await StoreChangeAsync(type, "Cell", "Phone", state: FieldChangeState.Running);
        var caller = await PlainCallerAsync();
        var service = Counting();
        var entry = new Content { Id = Guid.NewGuid(), ContentType = type, Data = HeldUnderBothNames() };
        var data = new Dictionary<string, object> { ["Name"] = "Bea", ["Phone"] = "0917", ["ShownFields"] = new List<object>() };

        await service.ApplyAsync(entry, data, new DefaultHttpContext { User = caller }, Ct);

        data.Should().ContainKey("Name").And.NotContainKey("Phone", "the control: the field is still hidden");
        service.LineageLoads.Should().Be(0);
    }

    [Fact]
    public async Task A_read_of_an_entry_holding_a_key_the_type_does_not_declare_reads_the_renames_once()
    {
        var type = await TypeDeclaringAsync(OwnerHidden("Phone"));
        await StoreChangeAsync(type, "Cell", "Phone", state: FieldChangeState.Running);
        var caller = await PlainCallerAsync();
        var service = Counting();
        var http = new DefaultHttpContext { User = caller };
        var entry = new Content { Id = Guid.NewGuid(), ContentType = type, Data = HeldUnderBothNames() };
        var declared = new Dictionary<string, object> { ["Name"] = "Bea", ["ShownFields"] = new List<object>() };
        var held = new Dictionary<string, object> { ["Name"] = "Bea", ["Phone"] = "0917", ["Cell"] = "0917", ["ShownFields"] = new List<object>() };

        await service.ApplyAsync(entry, declared, http, Ct);
        service.LineageLoads.Should().Be(0, "the first entry of the page holds only declared keys");
        await service.ApplyAsync(entry, held, http, Ct);
        await service.ApplyAsync(entry, new Dictionary<string, object>(held), http, Ct);

        held.Should().NotContainKey("Cell").And.NotContainKey("Phone");
        service.LineageLoads.Should().Be(1, "the renames of the type are read once for the page");
    }

    [Fact]
    public async Task A_rename_started_between_two_pages_of_one_export_masks_the_later_page()
    {
        var type = await TypeDeclaringAsync(OwnerHidden("Phone"));
        var caller = await PlainCallerAsync();
        var service = Counting();
        var http = new DefaultHttpContext { User = caller };
        var declared = new Dictionary<string, object> { ["Name"] = "Bea", ["ShownFields"] = new List<object>() };
        var stray = new Dictionary<string, object> { ["Name"] = "Bea", ["Legacy"] = "kept", ["ShownFields"] = new List<object>() };

        await service.ApplyAsync(type, SensitivityLevel.Public, declared, http, Ct);
        service.LineageLoads.Should().Be(0, "the first page holds only declared keys");
        await service.ApplyAsync(type, SensitivityLevel.Public, stray, http, Ct);
        service.LineageLoads.Should().Be(1, "a stray key reads the renames, and none runs yet");

        await StoreChangeAsync(type, "Phone", "Phone2", state: FieldChangeState.Running);
        var later = HeldUnderBothNames();
        await service.ApplyAsync(type, SensitivityLevel.Public, later, http, Ct);

        later.Should().ContainKey("Name");
        later.Should().NotContainKey("Phone").And.NotContainKey("Phone2", "the rename started after the first pages were written");
    }
}
