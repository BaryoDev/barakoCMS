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

    private async Task<ClaimsPrincipal> PlainCallerAsync(string? capability = null)
    {
        var role = new Role
        {
            Id = Guid.NewGuid(),
            Name = $"former_{Guid.NewGuid():N}",
            SystemCapabilities = capability is null ? [] : [capability],
        };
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
        string type, string from, string to, FieldChangeKind kind = FieldChangeKind.Rename, string? typeAs = null)
    {
        var session = _scope.ServiceProvider.GetRequiredService<IDocumentSession>();
        session.Store(new FieldChange
        {
            Id = Guid.NewGuid(), ContentType = typeAs ?? type, Field = from, NewName = to, Kind = kind, State = FieldChangeState.Completed,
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
        var older = new Dictionary<string, object> { ["Name"] = "Bea", ["Cell"] = "0917" };

        await Service().ApplyPastAsync(entry, older, new DefaultHttpContext { User = caller }, Ct);

        older.Should().ContainKey("Name");
        older.Should().NotContainKey("Cell", "the owner has not listed Phone, which is what Cell was");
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
        var older = new Dictionary<string, object> { ["Doctor"] = "09170001111" };

        await Service().ApplyPastAsync(entry, older, new DefaultHttpContext { User = caller }, Ct);

        older.Should().NotContainKey("Doctor", "the Hidden field took it out and the Last4 one found nothing left to mask");
    }

    private async Task<string> TypeOfAsync(params string[] fields)
    {
        var type = NewType();
        var session = _scope.ServiceProvider.GetRequiredService<IDocumentSession>();
        session.Store(new ContentTypeDefinition
        {
            Id = Guid.NewGuid(),
            Name = type,
            DisplayName = type,
            Fields = fields.Select(f => new FieldDefinition { Name = f, DisplayName = f, Type = "string" }).ToList(),
        });
        await session.SaveChangesAsync(Ct);
        return type;
    }

    private async Task<Dictionary<string, object>> PastAsync(string type, ClaimsPrincipal caller, params string[] keys)
    {
        var entry = new Content { Id = Guid.NewGuid(), ContentType = type, Data = new Dictionary<string, object>() };
        var older = keys.ToDictionary(k => k, k => (object)"value");
        await Service().ApplyPastAsync(entry, older, new DefaultHttpContext { User = caller }, Ct);
        return older;
    }

    [Fact]
    public async Task A_key_nothing_accounts_for_is_removed_for_a_caller_who_does_not_see_every_field()
    {
        var type = await TypeOfAsync("Name");

        var older = await PastAsync(type, await PlainCallerAsync(), "Name", "Dropped");

        older.Should().ContainKey("Name");
        older.Should().NotContainKey("Dropped");
    }

    [Fact]
    public async Task A_key_nothing_accounts_for_is_kept_for_a_caller_who_sees_every_field()
    {
        var type = await TypeOfAsync("Name");

        var older = await PastAsync(type, await PlainCallerAsync(SystemCapabilities.ViewHidden), "Name", "Dropped");

        older.Should().ContainKey("Dropped");
    }

    [Fact]
    public async Task A_key_of_a_field_a_field_change_removed_is_kept()
    {
        var type = await TypeOfAsync("Name");
        await StoreChangeAsync(type, "Doctor", "", FieldChangeKind.Remove);

        var older = await PastAsync(type, await PlainCallerAsync(), "Name", "Doctor");

        older.Should().ContainKey("Doctor", "a field change removes only a Public field");
    }

    [Fact]
    public async Task A_former_name_of_a_field_a_field_change_removed_is_kept()
    {
        var type = await TypeOfAsync("Name");
        await StoreChangeAsync(type, "Doctor", "Practitioner");
        await StoreChangeAsync(type, "Practitioner", "", FieldChangeKind.Remove);

        var older = await PastAsync(type, await PlainCallerAsync(), "Doctor", "Practitioner");

        older.Should().ContainKey("Doctor").And.ContainKey("Practitioner");
    }

    [Fact]
    public async Task A_former_name_of_a_field_since_dropped_without_a_record_is_removed()
    {
        var type = await TypeOfAsync("Name");
        await StoreChangeAsync(type, "Doctor", "Practitioner");

        var older = await PastAsync(type, await PlainCallerAsync(), "Doctor");

        older.Should().NotContainKey("Doctor", "Practitioner is no longer declared and nothing says its level");
    }

    [Fact]
    public async Task A_former_name_of_a_declared_field_is_not_an_unknown_key()
    {
        var type = await TypeOfAsync("Practitioner");
        await StoreChangeAsync(type, "Doctor", "Practitioner");

        var older = await PastAsync(type, await PlainCallerAsync(), "Doctor", "Practitioner");

        older.Should().ContainKey("Doctor").And.ContainKey("Practitioner");
    }

    [Fact]
    public async Task The_scrub_of_the_entry_as_it_is_now_keeps_a_key_nothing_accounts_for()
    {
        var type = await TypeOfAsync("Name");
        var entry = new Content { Id = Guid.NewGuid(), ContentType = type, Data = new Dictionary<string, object>() };
        var data = new Dictionary<string, object> { ["Name"] = "Bea", ["Stray"] = "value" };

        await Service().ApplyAsync(entry, data, new DefaultHttpContext { User = await PlainCallerAsync() }, Ct);

        data.Should().ContainKey("Stray", "only a read of an earlier version asks");
    }
}
