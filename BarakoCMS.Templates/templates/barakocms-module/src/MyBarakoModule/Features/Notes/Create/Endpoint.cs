using barakoCMS.Infrastructure.Auth;
using barakoCMS.Infrastructure.Services;
using barakoCMS.Modules;
using FastEndpoints;
using Marten;

namespace MyBarakoModule.Features.Notes.Create;

/// <summary>POST /api/modulename/notes: store a note as ordinary content, through the path every content create takes.</summary>
internal sealed class Endpoint(IDocumentSession session, IContentCreator creator) : Endpoint<Request, Response>
{
    public override void Configure()
    {
        Post("/api/modulename/notes");
        Definition.RequireCapability(ModuleNameCapabilities.WriteNotes);
    }

    public override async Task HandleAsync(Request req, CancellationToken ct)
    {
        if (!User.TryGetUserId(out var userId))
        {
            await Send.UnauthorizedAsync(ct);
            return;
        }

        var create = new ContentCreateRequest
        {
            ContentType = ModuleNameContentTypes.Note,
            Data = new Dictionary<string, object> { ["Title"] = req.Title },
        };

        // Schema validation and the type's lifecycle hooks, then the write, as POST /api/contents does.
        foreach (var error in await creator.CheckAsync(create, userId, HttpContext, batch: null, ct))
            AddError(error);
        ThrowIfAnyErrors();

        var note = await creator.StageAsync(create, userId, batch: null, ct);
        await session.SaveChangesAsync(ct);

        await Send.OkAsync(new Response(note.Id), ct);
    }
}
