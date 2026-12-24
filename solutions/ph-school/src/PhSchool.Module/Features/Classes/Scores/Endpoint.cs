using barakoCMS.Infrastructure.Auth;
using barakoCMS.Models;
using FastEndpoints;
using FluentValidation.Results;
using Marten;
using PhSchool.Module.ContentTypes;
using PhSchool.Module.Grading;
using PhSchool.Module.Hooks;
using PhSchool.Module.Loading;
using PhSchool.Module.Mapping;

namespace PhSchool.Module.Features.Classes.Scores;

/// <summary>
/// PUT /api/schools/classes/{id}/scores. Saves scores of one class together: all of them, or none when one is
/// refused. A cell somebody changed since the caller read it is told and not written over.
/// </summary>
internal sealed class Endpoint(SchoolCaller caller, SchoolWriter writer, IDocumentSession session) : Endpoint<Request, Response>
{
    public override void Configure()
    {
        Put("/api/schools/classes/{id}/scores");
        Definition.RequireCapability(SchoolCapabilities.RecordGrades);
    }

    public override async Task HandleAsync(Request req, CancellationToken ct)
    {
        if (await caller.FindReadableAsync(User, SchoolTypes.Class, req.Id, ct) is not { } taught)
        {
            await Send.NotFoundAsync(ct);
            return;
        }

        try
        {
            await SaveAsync(req, new EntryReader(taught, SchoolTypes.Class), ct);
        }
        catch (UnreadableRecordException e)
        {
            ThrowError(e.Message, 409);
        }
    }

    private async Task SaveAsync(Request req, EntryReader taught, CancellationToken ct)
    {
        var enrolments = (await new SchoolEntries(session).LoadAsync(req.Scores.Select(s => s.EnrolmentId), ct)).Values.Where(e => e.ContentType == SchoolTypes.Enrolment);
        await new MovedLearners(session).HoldForAsync(taught, enrolments.Select(e => new EntryReader(e, SchoolTypes.Enrolment)), ct);
        // Before the read, so nothing changes between what is compared and what is written.
        await TermStates.HoldClassAsync(session, req.Id, ct);
        var held = (await new SchoolEntries(session).PointingAtAnyAsync(
                SchoolTypes.Score, "Item", [.. req.Scores.Select(s => s.ItemId).Distinct()], SchoolEntries.MostInASchool, ct))
            .Select(e => (Entry: e, Read: new EntryReader(e, SchoolTypes.Score)))
            // An assessment of another class is refused below, and nothing of its scores is told here.
            .Where(e => e.Read.RequiredReference("Class") == req.Id)
            .ToDictionary(e => (e.Read.RequiredReference("Item"), e.Read.RequiredReference("Enrolment")));
        decimal? Now(ScoreRow row) => held.TryGetValue((row.ItemId, row.EnrolmentId), out var one) && !Clearing.IsCleared(one.Read) ? one.Read.RequiredDecimal("Points") : null;

        var changed = req.Scores.Where(row => Now(row) != row.Points).ToList();
        var conflicts = changed.Where(row => Now(row) != row.Was).Select(row => new Conflict(row.ItemId, row.EnrolmentId, Now(row), row.Was)).ToList();
        if (conflicts.Count > 0)
        {
            await Send.ResponseAsync(new Response(0, 0, "Somebody changed these scores since you read them. Nothing was saved.", conflicts), 409, ct);
            return;
        }

        foreach (var row in changed)
        {
            var result = held.TryGetValue((row.ItemId, row.EnrolmentId), out var one)
                ? await writer.StageChangeAsync(HttpContext, one.Entry, new Dictionary<string, object> { ["Points"] = row.Points!, [Clearing.Flag] = false }, ct)
                : await writer.StageAsync(HttpContext, SchoolTypes.Score, New(req.Id, row), ct);
            foreach (var error in result.Errors)
            {
                AddError(new ValidationFailure($"scores[{req.Scores.IndexOf(row)}]", error));
            }

            ThrowIfAnyErrors(result.Status);
        }

        await session.SaveChangesAsync(ct);
        await Send.OkAsync(new Response(changed.Count, req.Scores.Count - changed.Count, null, []), ct);
    }

    private static Dictionary<string, object> New(Guid taught, ScoreRow row) => new()
    {
        ["Item"] = row.ItemId.ToString(), ["Class"] = taught.ToString(), ["Enrolment"] = row.EnrolmentId.ToString(), ["Points"] = row.Points!,
    };
}
