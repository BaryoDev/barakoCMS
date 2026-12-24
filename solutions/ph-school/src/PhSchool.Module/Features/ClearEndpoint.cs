using FastEndpoints;
using Marten;
using PhSchool.Module.Hooks;
using PhSchool.Module.Mapping;

namespace PhSchool.Module.Features;

/// <summary>Takes back an entry typed for the wrong learner. The hook of the type decides who may and when it is too late.</summary>
internal abstract class ClearEndpoint(string type, SchoolCaller caller, SchoolWriter writer, IDocumentSession session) : Endpoint<ClearRequest, ClearedResponse>
{
    public override async Task HandleAsync(ClearRequest req, CancellationToken ct)
    {
        if (await caller.FindReadableAsync(User, type, req.Id, ct) is not { } entry)
        {
            await Send.NotFoundAsync(ct);
            return;
        }

        if (Clearing.IsCleared(new EntryReader(entry, type)))
        {
            ThrowError(Clearing.AlreadyCleared, 409);
        }

        var result = await writer.StageChangeAsync(HttpContext, entry, new Dictionary<string, object> { [Clearing.Flag] = true, [Clearing.Reason] = req.Reason }, ct);
        result.Errors.ToList().ForEach(e => AddError(e));
        ThrowIfAnyErrors(result.Status);
        await session.SaveChangesAsync(ct);

        var saved = new EntryReader(result.Entry!, type);
        await Send.OkAsync(new ClearedResponse(req.Id, saved.RequiredText(Clearing.Reason), saved.RequiredReference(Clearing.By), saved.RequiredText(Clearing.At)), ct);
    }
}
