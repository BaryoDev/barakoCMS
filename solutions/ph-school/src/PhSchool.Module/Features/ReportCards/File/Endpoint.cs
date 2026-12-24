using barakoCMS.Infrastructure.Auth;
using barakoCMS.Models;
using FastEndpoints;
using Marten;
using PhSchool.Module.ContentTypes;
using PhSchool.Module.Features.Forms;
using PhSchool.Module.Grading;
using PhSchool.Module.Mapping;

namespace PhSchool.Module.Features.ReportCards.File;

/// <summary>GET /api/schools/report-cards/{id}/file. The Excel file of an issued card, always from what was kept and never from the records of today.</summary>
internal sealed class Endpoint(SchoolCaller caller, IQuerySession session) : Endpoint<Request>
{
    public override void Configure()
    {
        Get("/api/schools/report-cards/{id}/file");
        Definition.RequireCapability(SchoolCapabilities.ReadIssuedReportCards);
    }

    public override async Task HandleAsync(Request req, CancellationToken ct)
    {
        if (await session.LoadAsync<Content>(req.Id, ct) is not { ContentType: SchoolTypes.ReportCardIssue } entry)
        {
            await Send.NotFoundAsync(ct);
            return;
        }

        var issue = new EntryReader(entry, SchoolTypes.ReportCardIssue);
        if (await caller.FindReadableAsync(User, SchoolTypes.Enrolment, issue.RequiredReference("Enrolment"), ct) is null)
        {
            await Send.NotFoundAsync(ct);
            return;
        }

        var file = IssuedCard.Parse(issue.RequiredText("Card")).ToWorkbook();
        var name = $"report-card-term-{issue.RequiredInt("ThroughTerm")}-version-{issue.RequiredInt("Version")}.xlsx";
        await Send.BytesAsync(file, name, FormEndpoint<object>.Workbook, cancellation: ct);
    }
}
