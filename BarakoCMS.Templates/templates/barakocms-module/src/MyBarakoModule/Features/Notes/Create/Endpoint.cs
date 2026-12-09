using barakoCMS.Infrastructure.Auth;
using barakoCMS.Infrastructure.Services;
using barakoCMS.Models;
using barakoCMS.Modules;
using FastEndpoints;
using FluentValidation.Results;
using Marten;

namespace MyBarakoModule.Features.Notes.Create;

/// <summary>
/// POST /api/modulename/notes: store a note as ordinary content. Two gates apply: the capability
/// this route requires, and the caller's own right to create the note type, with the type's create
/// rules, exactly as <c>POST /api/contents</c> applies them. A module that writes content has to
/// run both, or its route becomes a way round the permissions an admin set on the type.
/// </summary>
internal sealed class Endpoint(IDocumentSession session, IPermissionResolver permissions, IContentCreator creator)
    : Endpoint<Request, Response>
{
    public override void Configure()
    {
        Post("/api/modulename/notes");
        Definition.RequireCapability(ModuleNameCapabilities.WriteNotes);
    }

    public override async Task HandleAsync(Request req, CancellationToken ct)
    {
        if (!User.TryGetUserId(out var userId) || await session.LoadAsync<User>(userId, ct) is not { } user)
        {
            await Send.UnauthorizedAsync(ct);
            return;
        }

        // Does the caller's role let them create this type at all?
        if (!await permissions.CanPerformActionAsync(user, ModuleNameContentTypes.Note, "create", null, ct))
        {
            await Send.ForbiddenAsync(ct);
            return;
        }

        var create = new ContentCreateRequest
        {
            ContentType = ModuleNameContentTypes.Note,
            Data = new Dictionary<string, object> { ["Title"] = req.Title },
            // Asked of the data the caller may write, before any save rule runs.
            Permitted = (entry, token) => AllowsCreatedEntryAsync(user, entry, token),
        };

        // Sensitivity, schema validation and the type's lifecycle hooks.
        var errors = await creator.CheckAsync(create, userId, HttpContext, batch: null, ct);

        // A refusal is shown only to a caller whose create rule holds for this entry, so a rule that
        // reads other entries cannot be used to probe them. Anyone else gets 403.
        if (create.Forbidden || (errors.Count > 0 && !await AllowsCreatedEntryAsync(user, create, ct)))
        {
            await Send.ForbiddenAsync(ct);
            return;
        }

        if (create.RuleFailure is { } refused)
        {
            AddError(new ValidationFailure("rules", refused));
            ThrowIfAnyErrors(422);
        }

        foreach (var error in errors)
            AddError(error);
        ThrowIfAnyErrors();

        // The entry as it will be stored, checked against the create rules once more.
        if (!await AllowsCreatedEntryAsync(user, create, ct))
        {
            await Send.ForbiddenAsync(ct);
            return;
        }

        var note = await creator.StageAsync(create, userId, batch: null, ct);
        await session.SaveChangesAsync(ct);

        await Send.OkAsync(new Response(note.Id), ct);
    }

    /// <summary>
    /// Whether the caller's create rule holds for the entry about to be stored, the caller as its
    /// creator. Core asks the same of every create, so a rule with conditions (a field value,
    /// <c>$CURRENT_USER</c>) judges the data as it will be saved and not only the type.
    /// </summary>
    private Task<bool> AllowsCreatedEntryAsync(User user, ContentCreateRequest request, CancellationToken ct) =>
        permissions.CanPerformActionAsync(user, request.ContentType, "create", new barakoCMS.Models.Content
        {
            Id = request.Id ?? Guid.NewGuid(),
            ContentType = request.ContentType,
            Data = new(request.Data, request.Data.Comparer),
            Status = request.Status,
            Sensitivity = request.Sensitivity,
            CreatedBy = user.Id,
            LastModifiedBy = user.Id,
        }, ct);
}
