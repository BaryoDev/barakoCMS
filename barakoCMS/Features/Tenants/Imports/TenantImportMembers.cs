using barakoCMS.Features.Roles;
using barakoCMS.Features.Tenants.TenantDocuments;
using barakoCMS.Features.Users;
using barakoCMS.Infrastructure.Auth;
using barakoCMS.Infrastructure.Services;
using barakoCMS.Models;
using Marten;
using MemberWriter = barakoCMS.Features.Tenants.Members.Members;

namespace barakoCMS.Features.Tenants.Imports;

/// <summary>What the member lines of one chunk share: the roles of the handle by name, and the people the chunk has staged.</summary>
internal sealed class TenantImportMemberChunk
{
    /// <summary>The live roles the handle reaches, by name. A name that more than one role has maps to null, and is dropped.</summary>
    public Dictionary<string, Role?>? Roles { get; set; }

    /// <summary>The addresses the chunk has staged an account or a membership for. A staged row is not visible to a query.</summary>
    public HashSet<string> Emails { get; } = new(StringComparer.Ordinal);

    /// <summary>The ids the chunk has given to new accounts.</summary>
    public HashSet<Guid> Ids { get; } = [];
}

/// <summary>
/// Writes a line of <c>members.ndjson</c> as an account and a membership of the handle. The line is read by
/// <see cref="TenantImportMemberLine"/>, never decoded into a user or a membership, and an account is matched by its email and
/// by nothing else. The only thing a line can give a person is a membership in this handle, with roles that pass the rules below.
/// </summary>
/// <remarks>
/// A matched account is not changed: not its password, name, username, global roles, groups, block, token floor or second factor.
/// A new account has no password, no global roles and no groups, as one that <c>AddMemberEndpoint</c> makes. Nothing the line
/// holds is written to a log, the job or the audit, which hold ids, role names and counts.
/// </remarks>
internal sealed class TenantImportMembers(TimeProvider clock)
{
    public const string NoEmail = "membersNoEmail";
    public const string BadEmail = "membersBadEmail";
    public const string Removed = "membersRemoved";
    public const string Repeated = "membersRepeated";
    public const string RolesDropped = "membersRolesDropped";
    public const string ProfileDropped = "membersProfileDropped";
    public const string IdChanged = "membersIdChanged";
    public const string ExtraFields = "membersExtraFields";
    public const string Admin = "membersAdmin";
    public const string Closed = "membersClosed";
    public const string ErasedPerson = "membersErasedPerson";

    /// <summary>The end of the address an erase leaves on a person's row. The top level domain is reserved, so no one has it.</summary>
    internal const string ErasedEmailSuffix = "@erased.invalid";

    /// <summary>The longest address an account may have, as the standard sets it.</summary>
    internal const int MaxEmail = 254;

    public async ValueTask<TenantImportLineResult> WriteAsync(TenantImportLine line, CancellationToken ct)
    {
        if (line.Policy.Kind != TenantImportKind.Import || line.Actor is null || line.Chunk is null)
        {
            throw new TenantImportStopException(TenantImportMessages.NotAccepted);
        }

        TenantImportRowShape.Check(line.Json.Span);
        var member = TenantImportMemberLine.Read(line.Json.Span);
        Count(line, ExtraFields, member.ExtraNames > 0 ? 1 : 0);
        if (member.Status == MembershipStatus.Removed)
        {
            Count(line, Removed, 1);
            return TenantImportLineResult.Written;
        }

        if (EmailOf(member.Email) is not { } email)
        {
            Count(line, string.IsNullOrWhiteSpace(member.Email) ? NoEmail : BadEmail, 1);
            return TenantImportLineResult.Written;
        }

        if (email.EndsWith(ErasedEmailSuffix, StringComparison.Ordinal))
        {
            Count(line, ErasedPerson, 1);
            return TenantImportLineResult.Written;
        }

        var chunk = line.Chunk.Members;
        if (!chunk.Emails.Add(email))
        {
            Count(line, Repeated, 1);
            return TenantImportLineResult.Written;
        }

        var user = await line.Session.Query<User>().FirstOrDefaultAsync(u => u.NormalizedEmail == email, ct);
        if (user is not null && await line.Session.Query<Membership>().AnyAsync(m => m.UserId == user.Id && m.TenantSlug == line.Handle, ct))
        {
            Count(line, Repeated, 1);
            return TenantImportLineResult.Written;
        }

        var created = user is null;
        if (user is null)
        {
            user = await CreateAsync(line, member, email, ct);
        }

        if (user is null)
        {
            Count(line, Closed, 1);
            return TenantImportLineResult.Written;
        }

        await AddAsync(line, member, user.Id, created, ct);
        return TenantImportLineResult.Written;
    }

    /// <summary>
    /// The address as sign in compares it (trimmed and lower cased), or null when it is not one address: more than 254 characters,
    /// not exactly one at sign with something on each side, or a space, control, format or separator character in it.
    /// </summary>
    internal static string? EmailOf(string? raw)
    {
        var email = (raw ?? string.Empty).Trim().ToLowerInvariant();
        var at = email.IndexOf('@');
        if (email.Length > MaxEmail || at < 1 || at == email.Length - 1 || email.IndexOf('@', at + 1) >= 0)
        {
            return null;
        }

        return email.Any(c => char.IsWhiteSpace(c) || TenantImportPlanner.IsHidden(c)) ? null : email;
    }

    /// <summary>
    /// A new account, staged with Insert so an id that is taken by the time of the save fails the chunk and is never written over.
    /// The id of the line is kept when no account has it and the chunk has not given it away. Null when the handle's sign up policy
    /// refuses a new account.
    /// </summary>
    private static async Task<User?> CreateAsync(TenantImportLine line, TenantImportMemberLine member, string email, CancellationToken ct)
    {
        if (await SignUpPolicy.RefusesNewAccountAsync(line.Session, line.Handle, ct))
        {
            return null;
        }

        var ids = line.Chunk!.Members.Ids;
        var keep = member.UserId != Guid.Empty && !ids.Contains(member.UserId) && await line.Session.LoadAsync<User>(member.UserId, ct) is null;
        if (!keep)
        {
            Count(line, IdChanged, 1);
        }

        var name = TenantImportPlanner.Clean(member.DisplayName).Trim();
        var user = await MemberWriter.NewUserAsync(line.Session, email, keep ? member.UserId : null, name.Length == 0 ? null : name, insert: true, ct);
        ids.Add(user.Id);
        return user;
    }

    /// <summary>The membership, with the roles that pass and the profile if it passes, through the only writer of a membership.</summary>
    private async Task AddAsync(TenantImportLine line, TenantImportMemberLine member, Guid userId, bool created, CancellationToken ct)
    {
        var roleIds = await RolesOfAsync(line, member.Roles, ct);
        if (roleIds.Contains(SystemRoles.AdminRoleId))
        {
            Count(line, Admin, 1);
        }

        var profile = member.Profile;
        if (profile is not null && (member.ProfileMalformed || CallerAttributes.ProfileError(profile) is not null))
        {
            Count(line, ProfileDropped, 1);
            profile = null;
        }

        var now = clock.GetUtcNow().UtcDateTime;
        var joined = member.JoinedAt is { } at && at < now ? at : now;
        var details = new Dictionary<string, object> { ["invited"] = created, ["imported"] = true, ["importJobId"] = line.JobId };
        await MemberWriter.AddAsync(line.Session, line.Actor!, userId, line.Handle, roleIds, profile, details, ct, member.Status, joined);
    }

    /// <summary>
    /// The ids of the roles a line names. A name maps to a role only when exactly one live role the handle reaches has it. SuperAdmin,
    /// a role with a platform capability and a role the handle does not reach are dropped, and so is a name no role has. Each name
    /// dropped is counted.
    /// </summary>
    private static async Task<List<Guid>> RolesOfAsync(TenantImportLine line, IReadOnlyList<string> names, CancellationToken ct)
    {
        var chunk = line.Chunk!.Members;
        chunk.Roles ??= (await RoleScope.In(line.Session.Query<Role>(), line.Handle).ToListAsync(ct))
            .GroupBy(r => r.Name, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.Count() == 1 ? g.First() : null, StringComparer.Ordinal);

        var ids = new List<Guid>();
        foreach (var name in names)
        {
            if (chunk.Roles.GetValueOrDefault(name) is { } role && IsGrantable(role, line.Handle))
            {
                ids.Add(role.Id);
            }
            else
            {
                Count(line, RolesDropped, 1);
            }
        }

        return ids;
    }

    private static bool IsGrantable(Role role, string handle) =>
        MemberWriter.IsAssignable(role.Id) && !PlatformRoles.CarriesPlatformCapability(role) && RoleScope.Reaches(role, handle);

    private static void Count(TenantImportLine line, string name, long by)
    {
        if (by > 0)
        {
            line.Warnings[name] = (line.Warnings.TryGetValue(name, out var held) ? held : 0) + by;
        }
    }
}
