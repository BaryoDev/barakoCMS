using barakoCMS.Infrastructure.Auth;
using barakoCMS.Models;
using Marten;
using Microsoft.AspNetCore.Http;

namespace barakoCMS.Infrastructure.Services;

/// <summary>How an authorized create ended.</summary>
public enum AuthorizedCreateStatus
{
    /// <summary>The entry is staged in the current session. The caller commits it.</summary>
    Staged,

    /// <summary>There is no signed-in caller to write for.</summary>
    Unauthorized,

    /// <summary>The caller's role may not create the type, or a create rule refused the entry. Answer 403.</summary>
    Forbidden,

    /// <summary>A save rule refused the entry, and the caller's create rule lets them hear it. Answer 422.</summary>
    RuleRefused,

    /// <summary>The entry failed the schema, a lifecycle hook or another check. Answer 400 with the errors.</summary>
    Invalid,
}

/// <summary>What <see cref="AuthorizedContentCreate.CreateAuthorizedAsync"/> decided.</summary>
/// <param name="Status">How it ended.</param>
/// <param name="Entry">The staged entry, when <paramref name="Status"/> is <see cref="AuthorizedCreateStatus.Staged"/>.</param>
/// <param name="Errors">What to show the caller for <see cref="AuthorizedCreateStatus.Invalid"/> and <see cref="AuthorizedCreateStatus.RuleRefused"/>.</param>
public sealed record AuthorizedCreateResult(AuthorizedCreateStatus Status, Content? Entry, IReadOnlyList<string> Errors);

/// <summary>
/// The whole authorized create, for a module that writes content from its own route.
/// </summary>
/// <remarks>
/// <c>POST /api/contents</c> does more than store an entry: it asks whether the caller's role may
/// create the type, drops fields the caller may not write, validates, runs the type's hooks, applies
/// the type's create rules to the entry as it will be stored (on the branch it is written to), and
/// refuses with the right status. A module that calls <see cref="IContentCreator"/> directly has to
/// repeat every step, in this order, or its route becomes a way round the permissions an admin set
/// on the type. This runs the sequence in one call so a module cannot skip a step, and so a change to
/// the sequence reaches every module. It stages and does not commit: the caller still owns the
/// transaction, and saves the session after a <see cref="AuthorizedCreateStatus.Staged"/> result.
/// </remarks>
public static class AuthorizedContentCreate
{
    /// <summary>
    /// Runs the permission check, the write-side sensitivity, schema and hook checks and the create
    /// rules for the signed-in caller, then stages the entry.
    /// </summary>
    /// <param name="creator">The content create path.</param>
    /// <param name="permissions">The permission resolver.</param>
    /// <param name="session">The request's session, to load the caller and check line totals.</param>
    /// <param name="contentType">The type to create.</param>
    /// <param name="data">The field values. Checking may drop fields from it and a hook may add to it.</param>
    /// <param name="httpContext">The request, whose user is the caller the entry is written for.</param>
    /// <param name="ct">Cancellation.</param>
    /// <param name="status">The entry's starting status.</param>
    /// <param name="sensitivity">The entry's sensitivity.</param>
    public static async Task<AuthorizedCreateResult> CreateAuthorizedAsync(
        this IContentCreator creator,
        IPermissionResolver permissions,
        IQuerySession session,
        string contentType,
        Dictionary<string, object> data,
        HttpContext httpContext,
        CancellationToken ct,
        ContentStatus status = ContentStatus.Draft,
        SensitivityLevel sensitivity = SensitivityLevel.Public)
    {
        ArgumentNullException.ThrowIfNull(creator);
        ArgumentNullException.ThrowIfNull(permissions);
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(data);
        ArgumentNullException.ThrowIfNull(httpContext);

        var user = await ActingCaller.LoadAsync(session, httpContext.User, ct);
        if (user is null)
            return Refused(AuthorizedCreateStatus.Unauthorized);

        // Does the caller's role let them create this type at all?
        if (!await permissions.CanPerformActionAsync(user, contentType, "create", null, ct))
            return Refused(AuthorizedCreateStatus.Forbidden);

        var request = new ContentCreateRequest
        {
            ContentType = contentType,
            Data = data,
            Status = status,
            Sensitivity = sensitivity,
            // Asked of the data the caller may write, before any save rule runs.
            Permitted = (entry, token) => permissions.AllowsCreatedEntryAsync(user, entry, token),
        };

        // Sensitivity, schema validation and the type's lifecycle hooks.
        IReadOnlyList<string> errors;
        try
        {
            errors = await creator.CheckAsync(request, user.Id, httpContext, batch: null, ct);
        }
        catch (barakoCMS.Core.AmbiguousContentTypeException ambiguous)
        {
            return Refused(AuthorizedCreateStatus.Invalid, ambiguous.Message);
        }

        if (errors.Count == 0)
            errors = await barakoCMS.Features.Content.LineTotals.CheckCreateAsync(session, request.ContentType, request.Data, ct);

        // A refusal is shown only to a caller whose create rule holds for this entry, so a rule that
        // reads other entries cannot be used to probe them. Anyone else gets Forbidden.
        if (request.Forbidden || (errors.Count > 0 && !await permissions.AllowsCreatedEntryAsync(user, request, ct)))
            return Refused(AuthorizedCreateStatus.Forbidden);

        if (request.RuleFailure is { } refused)
            return Refused(AuthorizedCreateStatus.RuleRefused, refused);

        if (errors.Count > 0)
            return new AuthorizedCreateResult(AuthorizedCreateStatus.Invalid, null, errors);

        // The entry as it will be stored, checked against the create rules once more.
        if (!await permissions.AllowsCreatedEntryAsync(user, request, ct))
            return Refused(AuthorizedCreateStatus.Forbidden);

        return await StageAsync(creator, request, user.Id, ct);
    }

    private static async Task<AuthorizedCreateResult> StageAsync(
        IContentCreator creator, ContentCreateRequest request, Guid userId, CancellationToken ct)
    {
        try
        {
            return new AuthorizedCreateResult(AuthorizedCreateStatus.Staged, await creator.StageAsync(request, userId, batch: null, ct), []);
        }
        catch (ContentCreateRefusedException refused)
        {
            return Refused(AuthorizedCreateStatus.Invalid, refused.Message);
        }
    }

    private static AuthorizedCreateResult Refused(AuthorizedCreateStatus status, params string[] errors) =>
        new(status, null, errors);
}
