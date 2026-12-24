using System.Globalization;
using barakoCMS.Infrastructure.Auth;
using FastEndpoints;
using PhSchool.Module.ContentTypes;

namespace PhSchool.Module.Features.Ledger.Pay;

/// <summary>POST /api/schools/enrolments/{id}/payments. Posts one payment and answers with its number.</summary>
internal sealed class Endpoint(SchoolCaller caller, LedgerPoster poster) : Endpoint<Request, PostedLedgerEntry>
{
    public override void Configure()
    {
        Post("/api/schools/enrolments/{id}/payments");
        Definition.RequireCapability(SchoolCapabilities.PostToLedger);
    }

    public override async Task HandleAsync(Request req, CancellationToken ct)
    {
        if (await caller.FindReadableAsync(User, SchoolTypes.Enrolment, req.Id, ct) is null)
        {
            await Send.NotFoundAsync(ct);
            return;
        }

        var data = new Dictionary<string, object>
        {
            ["Enrolment"] = req.Id.ToString(),
            ["Kind"] = "payment",
            ["Amount"] = req.Amount,
            ["EntryDate"] = req.PaidOn.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
        };
        foreach (var (field, value) in new[]
        {
            ("ReferenceNumber", req.ReceiptNumber), ("Method", req.Method), ("Program", req.Program), ("Description", req.Description),
        })
        {
            if (!string.IsNullOrWhiteSpace(value))
            {
                data[field] = value;
            }
        }

        var result = await poster.PostAsync(HttpContext, data, ct);
        result.Errors.ToList().ForEach(e => AddError(e));
        ThrowIfAnyErrors(result.Status);
        await Send.OkAsync(result.Entry!, ct);
    }
}
