using System.Text.RegularExpressions;
using barakoCMS.Infrastructure.Auth;
using barakoCMS.Infrastructure.Multitenancy;
using barakoCMS.Models;
using FastEndpoints;
using Marten;

namespace PhSchool.Module.Features.Staff.List;

/// <summary>
/// GET /api/schools/staff. The people of this school by name, for choosing a teacher or an adviser. No address is
/// ever told. With <c>ids</c> it names those people, also who has left, since an old section still says who advised it.
/// </summary>
internal sealed partial class Endpoint(IQuerySession session, TenantContext tenant) : Endpoint<Request, PaginatedResponse<StaffMember>>
{
    private const string NoName = "No name set";

    public override void Configure()
    {
        Get("/api/schools/staff");
        Definition.RequireCapability(SchoolCapabilities.ReadStaffList);
    }

    public override async Task HandleAsync(Request req, CancellationToken ct)
    {
        var slug = tenant.Slug;
        Guid[] asked = [.. req.Ids.Distinct()];
        // A membership belongs to no tenant in the store, so the school has to be named here.
        var here = session.Query<Membership>().Where(m => m.TenantSlug == slug);
        var members = await (asked.Length > 0 ? here.Where(m => m.UserId.IsOneOf(asked)) : here.Where(m => m.Status == MembershipStatus.Active))
            .OrderBy(m => m.JoinedAt).ThenBy(m => m.Id)
            .ToPagedResponseAsync(req, ct);
        var users = (await session.LoadManyAsync<User>(ct, members.Items.Select(m => m.UserId).ToArray())).ToDictionary(u => u.Id);
        var held = new Dictionary<Guid, List<Guid>>();
        foreach (var user in users.Values)
        {
            held[user.Id] = await MembershipRoles.EffectiveRoleIdsAsync(session, user, slug, ct);
        }

        var ids = held.Values.SelectMany(r => r).Distinct().ToArray();
        var names = (await session.Query<Role>().Where(r => r.DeletedAt == null && ids.Contains(r.Id)).ToListAsync(ct)).ToDictionary(r => r.Id, r => r.Name);
        await Send.OkAsync(new PaginatedResponse<StaffMember>
        {
            Items = [.. members.Items.Select(m => new StaffMember(
                m.UserId, NameOf(users.GetValueOrDefault(m.UserId)),
                [.. held.GetValueOrDefault(m.UserId, []).Where(names.ContainsKey).Select(r => names[r]).Order(StringComparer.Ordinal)],
                m.Status == MembershipStatus.Active))],
            Page = members.Page,
            PageSize = members.PageSize,
            TotalItems = members.TotalItems,
        }, ct);
    }

    /// <summary>A name that is an address is told without the part that makes it one.</summary>
    internal static string NameOf(User? user) =>
        new[] { user?.DisplayName, user?.Username }
            .Select(n => Address().Replace(n ?? string.Empty, string.Empty).Trim())
            .FirstOrDefault(n => n.Length > 0) ?? NoName;

    [GeneratedRegex(@"@\S*")]
    private static partial Regex Address();
}
