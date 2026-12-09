using barakoCMS.Infrastructure.Auth;
using barakoCMS.Models;
using Marten;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace barakoCMS.Infrastructure.Services;

/// <summary>How an authorized create ended.</summary>
public enum AuthorizedCreateStatus
{
    /// <summary>The entry is stored. <see cref="AuthorizedCreateResult.Entry"/> holds it. Answer 200 with its id, as <c>POST /api/contents</c> does.</summary>
    Created,

    /// <summary>There is no signed-in caller to write for. Answer 401.</summary>
    Unauthorized,

    /// <summary>The caller's role may not create the type, or a create rule refused the entry. Answer 403, with nothing about why.</summary>
    Forbidden,

    /// <summary>A save rule refused the entry, and the caller's create rule lets them hear it. Answer 422 with the message.</summary>
    RuleRefused,

    /// <summary>The request or entry failed a check: the input, the schema, a lifecycle hook, the line totals or numbering. Answer 400 with the errors.</summary>
    Invalid,

    /// <summary>Another request took the same client-allocated number first. Answer 409 with the message.</summary>
    Conflict,
}

/// <summary>What <see cref="AuthorizedContentCreate.CreateAuthorizedAsync"/> decided.</summary>
/// <param name="Status">How it ended.</param>
/// <param name="Entry">The stored entry, when <paramref name="Status"/> is <see cref="AuthorizedCreateStatus.Created"/>.</param>
/// <param name="Errors">What to show the caller for every status except <see cref="AuthorizedCreateStatus.Created"/>, <see cref="AuthorizedCreateStatus.Unauthorized"/> and <see cref="AuthorizedCreateStatus.Forbidden"/>, which carry none.</param>
public sealed record AuthorizedCreateResult(AuthorizedCreateStatus Status, Content? Entry, IReadOnlyList<string> Errors);

/// <summary>
/// The whole authorized create, for a module that writes content from its own route.
/// </summary>
/// <remarks>
/// <c>POST /api/contents</c> does more than store an entry: it checks the input, asks whether the
/// caller's role may create the type, drops fields the caller may not write, validates, runs the
/// type's hooks, applies the type's create rules to the entry as it will be stored (on the branch it
/// is written to), checks line totals, commits, and answers the right status for each refusal. A
/// module that calls <see cref="IContentCreator"/> directly has to repeat every step, in this order,
/// or its route becomes a way round the permissions an admin set on the type. This runs the sequence
/// in one call so a module cannot skip a step, and so a change to the sequence reaches every module.
/// It also commits, in the request's own session, so a collision on a client-allocated number is
/// answered as <see cref="AuthorizedCreateStatus.Conflict"/> rather than escaping as a 500. A route
/// handles every status and must not save after anything but <see cref="AuthorizedCreateStatus.Created"/>.
/// </remarks>
public static class AuthorizedContentCreate
{
    /// <summary>
    /// Checks the input, the caller's right to create the type, the schema, hooks and create rules,
    /// then stores the entry and commits.
    /// </summary>
    /// <param name="creator">The content create path.</param>
    /// <param name="permissions">The permission resolver.</param>
    /// <param name="contentType">The type to create. Null or blank throws <see cref="ArgumentException"/>.</param>
    /// <param name="data">The field values. Checking may drop fields from it and a hook may add to it.</param>
    /// <param name="httpContext">
    /// The request. Its user is the caller the entry is written for, and its <c>RequestServices</c>
    /// holds the session the creator writes into, which is the one committed.
    /// </param>
    /// <param name="ct">Cancellation.</param>
    /// <param name="status">The entry's starting status.</param>
    /// <param name="sensitivity">The entry's sensitivity.</param>
    public static async Task<AuthorizedCreateResult> CreateAuthorizedAsync(
        this IContentCreator creator,
        IPermissionResolver permissions,
        string contentType,
        Dictionary<string, object> data,
        HttpContext httpContext,
        CancellationToken ct,
        ContentStatus status = ContentStatus.Draft,
        SensitivityLevel sensitivity = SensitivityLevel.Public)
    {
        ArgumentNullException.ThrowIfNull(creator);
        ArgumentNullException.ThrowIfNull(permissions);
        ArgumentException.ThrowIfNullOrWhiteSpace(contentType);
        ArgumentNullException.ThrowIfNull(data);
        ArgumentNullException.ThrowIfNull(httpContext);

        // The creator is scoped to the request, so the session it stages into is the request's.
        var session = httpContext.RequestServices.GetRequiredService<IDocumentSession>();

        if (InputErrors(data, status, sensitivity) is { Count: > 0 } input)
            return new AuthorizedCreateResult(AuthorizedCreateStatus.Invalid, null, input);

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

        if (await RefusalAsync(creator, permissions, session, user, request, httpContext, ct) is { } refusal)
            return refusal;

        return await StoreAsync(creator, session, request, user.Id, ct);
    }

    /// <summary>The first refusal, in the order <c>POST /api/contents</c> gives them, or null when the entry may be stored.</summary>
    private static async Task<AuthorizedCreateResult?> RefusalAsync(
        IContentCreator creator, IPermissionResolver permissions, IDocumentSession session, User user,
        ContentCreateRequest request, HttpContext httpContext, CancellationToken ct)
    {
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

        // A type that declares a total on its lines needs its header to add up with them, and an
        // entry written on its own has none.
        if (await HeaderTotalErrorsAsync(session, request, ct) is { Count: > 0 } totals)
            return new AuthorizedCreateResult(AuthorizedCreateStatus.Invalid, null, totals);

        return null;
    }

    // What the request validator of POST /api/contents refuses before the handler runs.
    private static List<string> InputErrors(Dictionary<string, object> data, ContentStatus status, SensitivityLevel sensitivity)
    {
        var errors = new List<string>();
        if (data.Count == 0)
            errors.Add("Data is required");
        if (!Enum.IsDefined(status))
            errors.Add("Status is not a valid value");
        if (!Enum.IsDefined(sensitivity))
            errors.Add("Sensitivity is not a valid value");
        return errors;
    }

    private static async Task<List<string>> HeaderTotalErrorsAsync(IQuerySession session, ContentCreateRequest request, CancellationToken ct)
    {
        var name = barakoCMS.Core.ContentTypeName.Normalize(request.ContentType);
        var definition = await session.Query<ContentTypeDefinition>().FirstOrDefaultAsync(d => d.Name.ToLower() == name, ct);
        return definition?.Lines is { TotalField: not null } lines
            ? barakoCMS.Features.Content.LineTotals.Mismatches(lines, request.Data, [])
            : [];
    }

    private static async Task<AuthorizedCreateResult> StoreAsync(
        IContentCreator creator, IDocumentSession session, ContentCreateRequest request, Guid userId, CancellationToken ct)
    {
        try
        {
            var entry = await creator.StageAsync(request, userId, batch: null, ct);
            await session.SaveChangesAsync(ct);
            return new AuthorizedCreateResult(AuthorizedCreateStatus.Created, entry, []);
        }
        catch (ContentCreateRefusedException refused)
        {
            return Refused(AuthorizedCreateStatus.Invalid, refused.Message);
        }
        catch (JasperFx.DocumentAlreadyExistsException e) when (e.DocType == typeof(ExternalNumberUse))
        {
            // Two creates took the same client number at once; the ledger let the first one have it.
            return Refused(AuthorizedCreateStatus.Conflict, "That number is already issued.");
        }
    }

    private static AuthorizedCreateResult Refused(AuthorizedCreateStatus status, params string[] errors) =>
        new(status, null, errors);
}
