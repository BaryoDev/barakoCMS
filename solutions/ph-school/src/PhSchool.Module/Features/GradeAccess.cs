using System.Security.Claims;
using barakoCMS.Models;
using barakoCMS.Modules;
using Marten;
using PhSchool.Module.ContentTypes;
using PhSchool.Module.Mapping;

namespace PhSchool.Module.Features;

/// <summary>
/// Whose grades a caller may read. A teacher reads the classes they teach, an adviser every class of the
/// section they advise, and who may read all grades reads all of them.
/// </summary>
internal sealed class GradeAccess(SchoolCaller caller, IQuerySession session)
{
    /// <summary>The class, or null when there is none here or its grades are not the caller's to read.</summary>
    public async Task<Content?> FindClassAsync(ClaimsPrincipal user, Guid id, CancellationToken ct)
    {
        if (await caller.FindReadableAsync(user, SchoolTypes.Class, id, ct) is { } own)
        {
            return own;
        }

        return await session.LoadAsync<Content>(id, ct) is { ContentType: SchoolTypes.Class } taught
            && await FindSectionAsync(user, new EntryReader(taught, SchoolTypes.Class).RequiredReference("Section"), ct) is not null
                ? taught
                : null;
    }

    /// <summary>The section, or null when there is none here or not all of its grades are the caller's to read.</summary>
    public async Task<Content?> FindSectionAsync(ClaimsPrincipal user, Guid id, CancellationToken ct)
    {
        if (await caller.FindReadableAsync(user, SchoolTypes.Section, id, ct) is not { } section || !user.TryGetUserId(out var userId))
        {
            return null;
        }

        return new EntryReader(section, SchoolTypes.Section).Reference("Adviser") == userId || await caller.HoldsAsync(userId, SchoolCapabilities.ReadAllGrades, ct)
            ? section
            : null;
    }

    /// <summary>The enrolment, or null when there is none here or not all grades of the learner are the caller's to read.</summary>
    public async Task<Content?> FindEnrolmentAsync(ClaimsPrincipal user, Guid id, CancellationToken ct)
    {
        if (await session.LoadAsync<Content>(id, ct) is not { ContentType: SchoolTypes.Enrolment } enrolment || !user.TryGetUserId(out var userId))
        {
            return null;
        }

        // An adviser has no rule for enrolments, so the section says it for them.
        var may = await caller.HoldsAsync(userId, SchoolCapabilities.ReadAllGrades, ct)
            ? await caller.MayAsync(user, "read", enrolment, ct)
            : new EntryReader(enrolment, SchoolTypes.Enrolment).Reference("Section") is { } section && await FindSectionAsync(user, section, ct) is not null;
        return may ? enrolment : null;
    }
}
