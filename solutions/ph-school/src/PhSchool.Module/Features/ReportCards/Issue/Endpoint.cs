using barakoCMS.Infrastructure.Auth;
using barakoCMS.Models;
using FastEndpoints;
using PhSchool.Module.ContentTypes;
using PhSchool.Module.Features.Learners.ReleaseCheck;
using PhSchool.Module.Grading;
using PhSchool.Module.Hooks;
using PhSchool.Module.Mapping;

namespace PhSchool.Module.Features.ReportCards.Issue;

/// <summary>
/// POST /api/schools/enrolments/{id}/report-cards. Makes the card from the records, keeps it as it is given out,
/// and gives it the next version. An unpaid account is told and never stops it.
/// </summary>
internal sealed class Endpoint(SchoolCaller caller, SchoolWriter writer, CardIssuing issuing, ReleaseAdvice release) : Endpoint<Request, Response>
{
    public override void Configure()
    {
        Post("/api/schools/enrolments/{id}/report-cards");
        Definition.RequireCapability(SchoolCapabilities.IssueReportCards);
    }

    public override async Task HandleAsync(Request req, CancellationToken ct)
    {
        if (await caller.FindReadableAsync(User, SchoolTypes.Enrolment, req.Id, ct) is not { } enrolment)
        {
            await Send.NotFoundAsync(ct);
            return;
        }

        var data = new Dictionary<string, object> { ["Enrolment"] = req.Id.ToString(), ["ThroughTerm"] = req.ThroughTerm };
        if (!string.IsNullOrWhiteSpace(req.Comment))
        {
            data["Comment"] = req.Comment;
        }

        var result = await writer.CreateAsync(HttpContext, SchoolTypes.ReportCardIssue, data, ct);
        result.Errors.ToList().ForEach(e => AddError(e));
        ThrowIfAnyErrors(result.Status == 400 ? 409 : result.Status);
        await Send.OkAsync(await AnswerAsync(result.Entry!, enrolment, ct), ct);
    }

    private async Task<Response> AnswerAsync(Content entry, Content enrolment, CancellationToken ct)
    {
        var issue = new EntryReader(entry, SchoolTypes.ReportCardIssue);
        return new Response(
            entry.Id, enrolment.Id, issue.RequiredInt("ThroughTerm"), issue.RequiredInt("Version"), issue.RequiredReference("By"), issue.RequiredText("At"),
            $"/api/schools/report-cards/{entry.Id}/file", CardAnswer.From(IssuedCard.Parse(issue.RequiredText("Card"))), issuing.ForStaff,
            await AdviceAsync(new EntryReader(enrolment, SchoolTypes.Enrolment).RequiredReference("Learner"), ct));
    }

    /// <summary>The card is already issued, so an account nobody can read does not turn the answer into an error.</summary>
    private async Task<Learners.ReleaseCheck.Response?> AdviceAsync(Guid learner, CancellationToken ct)
    {
        try
        {
            return (await release.ForAsync(learner, ct)).Advice;
        }
        catch (UnreadableRecordException)
        {
            return null;
        }
    }
}
