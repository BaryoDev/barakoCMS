using barakoCMS.Infrastructure.Auth;
using barakoCMS.Infrastructure.Services;
using barakoCMS.Modules;
using FastEndpoints;
using FluentValidation.Results;
using Marten;

namespace MyBarakoModule.Features.Notes.Create;

/// <summary>
/// POST /api/modulename/notes: store a note as ordinary content. Two gates apply: the capability
/// this route requires, and the caller's own right to create the note type, with the type's create
/// rules. <c>CreateAuthorizedAsync</c> runs the second one the way <c>POST /api/contents</c> does, in
/// one call, so this route cannot become a way round the permissions an admin set on the type.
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
        var data = new Dictionary<string, object> { ["Title"] = req.Title };
        var result = await creator.CreateAuthorizedAsync(
            permissions, session, ModuleNameContentTypes.Note, data, HttpContext, ct);

        switch (result.Status)
        {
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
            case AuthorizedCreateStatus.Invalid:
                foreach (var error in result.Errors)
                    AddError(error);
                ThrowIfAnyErrors();
                return;
        }

        // Staged: this route owns the transaction, so it commits.
        await session.SaveChangesAsync(ct);
        await Send.OkAsync(new Response(result.Entry!.Id), ct);
    }
}
