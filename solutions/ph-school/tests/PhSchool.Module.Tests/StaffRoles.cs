using barakoCMS.Models;
using Xunit;

namespace PhSchool.Module.Tests;

/// <summary>Roles a school makes for itself, which may be wider or narrower than the ones the module brings.</summary>
internal static class StaffRoles
{
    /// <summary>Somebody who may create one type and read some without a condition, holds some capabilities, and nothing else. <c>score/Item,Points</c> reads only those fields.</summary>
    public static async Task<HttpClient> SignInWithAsync(SchoolHost host, TestSchool school, string creates, IReadOnlyList<string> capabilities, params string[] reads)
    {
        var ct = TestContext.Current.CancellationToken;
        var role = new Role
        {
            Id = Guid.NewGuid(), Name = $"Sample role {Guid.NewGuid():N}", IsPlatform = true, SystemCapabilities = [.. capabilities],
            Permissions =
            [
                new ContentTypePermission { ContentTypeSlug = creates, Create = new PermissionRule { Enabled = true } },
                .. reads.Select(r => r.Split('/')).Select(r => new ContentTypePermission
                {
                    ContentTypeSlug = r[0], Read = new PermissionRule { Enabled = true, ReadableFields = r.Length > 1 ? [.. r[1].Split(',')] : null },
                }),
            ],
        };
        await using (var session = host.OpenSession())
        {
            session.Store(role);
            await session.SaveChangesAsync(ct);
        }

        return await host.CreateClientAsync([role.Name], school.Slug, ct);
    }
}
