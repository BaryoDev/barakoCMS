using barakoCMS.Infrastructure.Auth;
using barakoCMS.Models;
using FastEndpoints;
using PhSchool.Module.ContentTypes;
using PhSchool.Module.Loading;
using PhSchool.Module.Mapping;

namespace PhSchool.Module.Features.Ledger.Posted;

/// <summary>
/// GET /api/schools/ledger/posted with the Idempotency-Key of an earlier request of the same person. Says what
/// that request posted, for a screen that never got its answer.
/// </summary>
/// <remarks>
/// Core answers the same request sent again with the first answer, but only while it keeps the key. This
/// looks at the entries, so it never forgets. A request still running has posted nothing yet: send it
/// again under the same key, and core refuses it while the first one runs.
/// </remarks>
internal sealed class Endpoint(SchoolCaller caller, SchoolEntries entries) : EndpointWithoutRequest<Response>
{
    private const int MostOfOneRequest = 20000;

    public override void Configure()
    {
        Get("/api/schools/ledger/posted");
        Definition.RequireCapability(SchoolCapabilities.PostToLedger);
    }

    public override async Task HandleAsync(CancellationToken ct)
    {
        if (RequestMarks.Of(HttpContext) is not { } mark)
        {
            ThrowError($"Send the key of the request to ask about in the {RequestMarks.Header} header.", 400);
            return;
        }

        if (!await caller.MayAsync(User, "read", new Content { ContentType = SchoolTypes.LedgerEntry }, ct))
        {
            await Send.ForbiddenAsync(ct);
            return;
        }

        try
        {
            var posted = await entries.HoldingAsync(SchoolTypes.LedgerEntry, RequestMarks.Field, mark, MostOfOneRequest, ct);
            await Send.OkAsync(new Response(posted.Count > 0, [.. posted.Select(PostedLine.From)]), ct);
        }
        catch (UnreadableRecordException e)
        {
            ThrowError(e.Message, 409);
        }
    }
}

/// <param name="Posted">False when the request posted nothing, was refused, or is still running.</param>
/// <param name="Entries">In the order they were posted.</param>
internal sealed record Response(bool Posted, IReadOnlyList<PostedLine> Entries);

internal sealed record PostedLine(Guid Id, string? Number, string Kind, decimal Amount, DateOnly Date, string? ReceiptNumber, Guid EnrolmentId, Guid? Voids)
{
    public static PostedLine From(Content entry)
    {
        var read = new EntryReader(entry, SchoolTypes.LedgerEntry);
        return new PostedLine(
            entry.Id, read.Text("Number"), read.RequiredText("Kind"), read.RequiredPesos("Amount").Pesos, read.RequiredDate("EntryDate"),
            read.Text("ReferenceNumber"), read.RequiredReference("Enrolment"), read.Reference("Voids"));
    }
}
