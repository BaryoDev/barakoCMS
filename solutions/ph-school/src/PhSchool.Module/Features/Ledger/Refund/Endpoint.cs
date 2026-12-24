using System.Globalization;
using barakoCMS.Infrastructure.Auth;
using FastEndpoints;
using PhSchool.Module.ContentTypes;

namespace PhSchool.Module.Features.Ledger.Refund;

/// <summary>POST /api/schools/enrolments/{id}/refunds. Posts money given back, never more than that payer has paid.</summary>
internal sealed class Endpoint(SchoolCaller caller, LedgerPoster poster) : Endpoint<Request, PostedLedgerEntry>
{
    public override void Configure()
    {
        Post("/api/schools/enrolments/{id}/refunds");
        Definition.RequireCapability(SchoolCapabilities.PostToLedger);
    }

    public override async Task HandleAsync(Request req, CancellationToken ct)
    {
        if (await caller.FindReadableAsync(User, SchoolTypes.Enrolment, req.Id, ct) is null)
        {
            await Send.NotFoundAsync(ct);
            return;
        }

        var on = req.RefundedOn.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        var data = new Dictionary<string, object>
        {
            ["Enrolment"] = req.Id.ToString(),
            ["Kind"] = "refund",
            ["Amount"] = req.Amount,
            ["EntryDate"] = on,
            ["Reason"] = req.Reason,
            ["ReferenceNumber"] = string.IsNullOrWhiteSpace(req.ReferenceNumber) ? $"REFUND {on}" : req.ReferenceNumber,
        };
        foreach (var (field, value) in new[] { ("Method", req.Method), ("Program", req.Program) }.Where(f => !string.IsNullOrWhiteSpace(f.Item2)))
        {
            data[field] = value!;
        }

        var result = await poster.PostAsync(HttpContext, data, ct);
        result.Errors.ToList().ForEach(e => AddError(e));
        ThrowIfAnyErrors(result.Status);
        await Send.OkAsync(result.Entry!, ct);
    }
}
