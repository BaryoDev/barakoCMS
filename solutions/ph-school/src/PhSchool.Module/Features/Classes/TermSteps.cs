using barakoCMS.Models;
using Marten;
using Microsoft.AspNetCore.Http;
using PhSchool.Module.ContentTypes;
using PhSchool.Module.Grading;
using PhSchool.Module.Mapping;
using PhSchool.Rules.Grading;

namespace PhSchool.Module.Features.Classes;

/// <param name="Answer">Null when the step was refused, and without an error when there is no such class or term.</param>
internal sealed record TermStep(int Status, IReadOnlyList<string> Errors, Lock.Response? Answer);

/// <summary>Locks or reopens a term for a class. The hooks of the two entry types decide whether it may be done.</summary>
internal sealed class TermSteps(SchoolCaller caller, SchoolWriter writer, IDocumentSession session)
{
    public async Task<TermStep> TakeAsync(HttpContext http, string type, Guid classId, Guid termId, string? reason, CancellationToken ct)
    {
        if (await caller.FindReadableAsync(http.User, SchoolTypes.Class, classId, ct) is not { } taught
            || await caller.FindReadableAsync(http.User, SchoolTypes.Term, termId, ct) is null)
        {
            return new TermStep(404, [], null);
        }

        var data = new Dictionary<string, object> { ["Class"] = classId.ToString(), ["Term"] = termId.ToString() };
        if (reason is not null)
        {
            data["Reason"] = reason;
        }

        var result = await writer.CreateAsync(http, type, data, ct);
        if (result.Entry is null)
        {
            return new TermStep(result.Status == 403 ? 403 : 409, result.Errors, null);
        }

        try
        {
            var section = await session.LoadAsync<Content>(new EntryReader(taught, SchoolTypes.Class).RequiredReference("Section"), ct);
            var sheet = await new GradeSheets(session).OfSectionAsync(section!, classId, ct);
            var term = sheet.Terms.Single(t => t.Id == termId);
            return new TermStep(200, [], new Lock.Response(
                classId, TermLockAnswer.From(term, sheet.StateOf(classId, termId)), sheet.Members.Count(m => IsMissing(sheet.TermOf(sheet.Classes[0], Guid.Parse(m.Enrolment.Id), term)))));
        }
        catch (UnreadableRecordException e)
        {
            return new TermStep(409, [$"It was recorded, but the grades cannot be read. {e.Message}"], null);
        }
    }

    private static bool IsMissing(TermOutcome outcome) => outcome.State != AnswerState.Given && outcome.Rating is null;
}
