using barakoCMS.Infrastructure.Auth;
using barakoCMS.Models;
using FastEndpoints;
using PhSchool.Module.ContentTypes;
using PhSchool.Module.Grading;
using PhSchool.Module.Loading;
using PhSchool.Module.Mapping;

namespace PhSchool.Module.Features.ReportCards.Issued;

/// <summary>GET /api/schools/enrolments/{id}/report-cards. Every card given out for this learner and year, the newest first, each beside the records of today.</summary>
internal sealed class Endpoint(SchoolCaller caller, SchoolEntries entries, CardMaker cards) : Endpoint<Request, Response>
{
    public override void Configure()
    {
        Get("/api/schools/enrolments/{id}/report-cards");
        Definition.RequireCapability(SchoolCapabilities.ReadIssuedReportCards);
    }

    public override async Task HandleAsync(Request req, CancellationToken ct)
    {
        if (await caller.FindReadableAsync(User, SchoolTypes.Enrolment, req.Id, ct) is not { } enrolment)
        {
            await Send.NotFoundAsync(ct);
            return;
        }

        try
        {
            var issued = (await entries.PointingAtAsync(SchoolTypes.ReportCardIssue, "Enrolment", req.Id, SchoolEntries.MostPerLearner * 2, ct))
                .Select(e => new EntryReader(e, SchoolTypes.ReportCardIssue))
                .OrderByDescending(e => e.RequiredText("At"), StringComparer.Ordinal)
                .ThenByDescending(e => e.RequiredInt("Version"))
                .ToList();
            var today = new Dictionary<int, MadeCard>();
            foreach (var term in issued.Select(i => i.RequiredInt("ThroughTerm")).Distinct())
            {
                today[term] = await cards.MakeAsync(enrolment, term, null, ct);
            }

            await Send.OkAsync(new Response(req.Id, [.. issued.Select(i => Answer(i, today[i.RequiredInt("ThroughTerm")]))]), ct);
        }
        catch (UnreadableRecordException e)
        {
            ThrowError(e.Message, 409);
        }
    }

    private static IssueAnswer Answer(EntryReader issue, MadeCard now)
    {
        var card = IssuedCard.Parse(issue.RequiredText("Card"));
        return new IssueAnswer(
            issue.EntryId, card.ThroughTerm, issue.RequiredInt("Version"), issue.RequiredReference("By"), issue.RequiredText("At"),
            $"/api/schools/report-cards/{issue.EntryId}/file", CardAnswer.From(card),
            now.Card.IsGiven ? [.. card.Against(IssuedCard.From(now.Card.Value))] : null, now.Card.Reasons);
    }
}
