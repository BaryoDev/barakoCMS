using System.Security.Claims;
using barakoCMS.Infrastructure.Services;
using barakoCMS.Models;
using FluentAssertions;
using Marten;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace BarakoCMS.Tests.Features.ContentApi;

/// <summary>
/// The seam a module uses to create content from its own route. It must refuse what
/// <c>POST /api/contents</c> refuses: a role that may not create the type, and an entry a create rule
/// does not allow as it will be stored.
/// </summary>
[Collection("Integration2")]
public class AuthorizedContentCreateTests(IntegrationTestFixture fixture)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private async Task<string> StoreTypeAsync()
    {
        var type = $"acc{Guid.NewGuid():N}"[..16];
        using var scope = fixture.Services.CreateScope();
        var session = scope.ServiceProvider.GetRequiredService<IDocumentSession>();
        session.Store(new ContentTypeDefinition
        {
            Id = Guid.NewGuid(),
            Name = type,
            DisplayName = type,
            Fields =
            [
                new FieldDefinition { Name = "Title", DisplayName = "Title", Type = "string", IsRequired = true },
                new FieldDefinition { Name = "Branch", DisplayName = "Branch", Type = "string" },
            ],
        });
        await session.SaveChangesAsync(Ct);
        return type;
    }

    /// <summary>A stored user whose one role holds the given permission on the type, or none at all.</summary>
    private async Task<Guid> UserAsync(string type, PermissionRule? create)
    {
        var role = new Role
        {
            Id = Guid.NewGuid(),
            Name = $"Creator {Guid.NewGuid():N}",
            Permissions = create is null
                ? []
                : [new ContentTypePermission { ContentTypeSlug = type, Read = new PermissionRule { Enabled = true }, Create = create }],
        };
        var userId = Guid.NewGuid();
        using var scope = fixture.Services.CreateScope();
        var session = scope.ServiceProvider.GetRequiredService<IDocumentSession>();
        session.Store(role);
        session.Store(new User { Id = userId, Username = $"acc-{userId:n}", Email = $"acc-{userId:n}@example.com", RoleIds = [role.Id] });
        await session.SaveChangesAsync(Ct);
        return userId;
    }

    private static PermissionRule BranchA() => new()
    {
        Enabled = true,
        Conditions = new Dictionary<string, object> { ["Branch"] = new Dictionary<string, object> { ["_eq"] = "A" } },
    };

    private async Task<(AuthorizedCreateResult Result, int Stored)> CreateAsync(
        Guid? userId, string type, Dictionary<string, object> data)
    {
        using var scope = fixture.Services.CreateScope();
        var services = scope.ServiceProvider;
        var session = services.GetRequiredService<IDocumentSession>();
        var http = new DefaultHttpContext
        {
            User = new ClaimsPrincipal(new ClaimsIdentity(
                userId is { } id ? [new Claim("UserId", id.ToString())] : [], "test")),
        };

        var result = await services.GetRequiredService<IContentCreator>().CreateAuthorizedAsync(
            services.GetRequiredService<IPermissionResolver>(), session, type, data, http, Ct);
        await session.SaveChangesAsync(Ct);

        using var read = fixture.Services.CreateScope();
        var stored = await read.ServiceProvider.GetRequiredService<IQuerySession>()
            .Query<Content>().CountAsync(c => c.ContentType == type, Ct);
        return (result, stored);
    }

    [Fact]
    public async Task A_caller_whose_role_may_not_create_the_type_is_refused_and_nothing_is_stored()
    {
        var type = await StoreTypeAsync();
        var userId = await UserAsync(type, create: null);

        var (result, stored) = await CreateAsync(userId, type, new() { ["Title"] = "t" });

        result.Status.Should().Be(AuthorizedCreateStatus.Forbidden);
        result.Entry.Should().BeNull();
        stored.Should().Be(0);
    }

    [Fact]
    public async Task A_create_rule_that_refuses_the_built_entry_is_honoured_and_one_that_allows_it_stages_it()
    {
        var type = await StoreTypeAsync();
        var userId = await UserAsync(type, BranchA());

        var (outside, storedOutside) = await CreateAsync(userId, type, new() { ["Title"] = "b", ["Branch"] = "B" });
        var (inside, storedInside) = await CreateAsync(userId, type, new() { ["Title"] = "a", ["Branch"] = "A" });

        outside.Status.Should().Be(AuthorizedCreateStatus.Forbidden);
        storedOutside.Should().Be(0, "the refused create stored nothing");
        inside.Status.Should().Be(AuthorizedCreateStatus.Staged);
        inside.Entry.Should().NotBeNull();
        storedInside.Should().Be(1);
    }

    [Fact]
    public async Task A_caller_who_may_create_gets_the_schema_errors_for_a_bad_entry()
    {
        var type = await StoreTypeAsync();
        var userId = await UserAsync(type, new PermissionRule { Enabled = true });

        var (result, stored) = await CreateAsync(userId, type, new());

        result.Status.Should().Be(AuthorizedCreateStatus.Invalid);
        result.Errors.Should().NotBeEmpty();
        stored.Should().Be(0);
    }

    [Fact]
    public async Task A_request_with_no_signed_in_caller_is_unauthorized()
    {
        var type = await StoreTypeAsync();

        var (result, stored) = await CreateAsync(userId: null, type, new() { ["Title"] = "t" });

        result.Status.Should().Be(AuthorizedCreateStatus.Unauthorized);
        stored.Should().Be(0);
    }
}
