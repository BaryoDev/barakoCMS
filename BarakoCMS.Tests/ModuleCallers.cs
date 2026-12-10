using System.Net.Http.Headers;
using barakoCMS.Models;
using Marten;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;

namespace BarakoCMS.Tests;

/// <summary>
/// Signed-in callers for the tests of the module routes. A caller is a stored user, because a token
/// alone is not enough anywhere else in this suite.
/// </summary>
internal sealed class ModuleCallers(IntegrationTestFixture factory)
{
    /// <summary>A caller whose only role carries exactly these capabilities, and no role name the gate honours.</summary>
    public async Task<HttpClient> WithCapabilitiesAsync(WebApplicationFactory<Program> host, params string[] capabilities)
    {
        var (userId, roleName) = await UserWithCapabilitiesAsync(capabilities);
        return ClientOf(host, userId, roleName);
    }

    /// <summary>A stored user holding one new role with exactly these capabilities, and the name of that role.</summary>
    public async Task<(Guid UserId, string RoleName)> UserWithCapabilitiesAsync(params string[] capabilities)
    {
        using var scope = factory.Services.CreateScope();
        var session = scope.ServiceProvider.GetRequiredService<IDocumentSession>();

        var roleName = $"Modules Probe {Guid.NewGuid():N}";
        var role = new Role { Id = Guid.NewGuid(), Name = roleName, SystemCapabilities = [.. capabilities] };
        var userId = Guid.NewGuid();
        session.Store(role);
        session.Store(new User
        {
            Id = userId,
            Username = $"modules-{userId:n}",
            Email = $"modules-{userId:n}@example.com",
            RoleIds = [role.Id],
        });
        await session.SaveChangesAsync();
        return (userId, roleName);
    }

    public HttpClient ClientOf(WebApplicationFactory<Program> host, Guid userId, string roleName)
    {
        var client = host.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue(
            "Bearer", factory.CreateToken(roles: [roleName], userId: userId.ToString()));
        return client;
    }

    /// <summary>
    /// A caller holding the roles of these names, made if they are not stored yet, exactly as
    /// <see cref="RoleGateTests"/> does.
    /// </summary>
    public async Task<HttpClient> WithRolesAsync(WebApplicationFactory<Program> host, params string[] roleNames)
    {
        using var scope = factory.Services.CreateScope();
        var session = scope.ServiceProvider.GetRequiredService<IDocumentSession>();

        var roleIds = new List<Guid>();
        foreach (var roleName in roleNames)
        {
            var role = await session.Query<Role>().FirstOrDefaultAsync(r => r.Name == roleName);
            if (role is null)
            {
                role = new Role { Id = Guid.NewGuid(), Name = roleName };
                session.Store(role);
            }

            roleIds.Add(role.Id);
        }

        var userId = Guid.NewGuid();
        session.Store(new User
        {
            Id = userId,
            Username = $"modules-{userId:n}",
            Email = $"modules-{userId:n}@example.com",
            RoleIds = roleIds,
        });
        await session.SaveChangesAsync();

        var client = host.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue(
            "Bearer", factory.CreateToken(roles: roleNames, userId: userId.ToString()));
        return client;
    }
}
