using barakoCMS.Infrastructure.Auth;
using barakoCMS.Infrastructure.Services;
using FastEndpoints;
using FluentValidation.Results;

namespace MyBarakoModule.Features.Notes.Create;

/// <summary>
/// POST /api/modulename/notes: store a note as ordinary content, answering as <c>POST /api/contents</c>
/// does (200 with the new id). Two gates apply: the capability this route requires, and the caller's
/// own right to create the note type, with the type's create rules. <c>CreateAuthorizedAsync</c>
/// runs the second one, and the commit, in one call, so this route cannot become a way round the
/// permissions an admin set on the type, and a refusal comes back as a status instead of an error.
/// </summary>
internal sealed class Endpoint(IPermissionResolver permissions, IContentCreator creator) : Endpoint<Request, Response>
{
    public override void Configure()
    {
        Post("/api/modulename/notes");
        Definition.RequireCapability(ModuleNameCapabilities.WriteNotes);
    }

    public override async Task HandleAsync(Request req, CancellationToken ct)
    {
        var data = new Dictionary<string, object> { ["Title"] = req.Title };
        var result = await creator.CreateAuthorizedAsync(permissions, ModuleNameContentTypes.Note, data, HttpContext, ct);

        // Every status is handled here, and the entry is already committed when the status is Created.
        switch (result.Status)
        {
            case AuthorizedCreateStatus.Created:
                await Send.OkAsync(new Response(result.Entry!.Id), ct);
                return;
            case AuthorizedCreateStatus.Unauthorized:
                await Send.UnauthorizedAsync(ct);
                return;
            case AuthorizedCreateStatus.Forbidden:
                await Send.ForbiddenAsync(ct);
                return;
            case AuthorizedCreateStatus.RuleRefused:
                AddError(new ValidationFailure("rules", result.Errors[0]));
                ThrowIfAnyErrors(422);
                return;
            case AuthorizedCreateStatus.Conflict:
                AddError(new ValidationFailure("numbering", result.Errors[0]));
                ThrowIfAnyErrors(409);
                return;
            case AuthorizedCreateStatus.Invalid:
                foreach (var error in result.Errors)
                    AddError(error);
                ThrowIfAnyErrors();
                return;
            default:
                throw new InvalidOperationException($"Unhandled create status {result.Status}.");
        }
    }
}
