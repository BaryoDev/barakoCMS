using System.Globalization;
using barakoCMS.Infrastructure.Auth;
using barakoCMS.Models;
using FastEndpoints;
using Microsoft.AspNetCore.Http;
using PhSchool.Module.ContentTypes;
using PhSchool.Module.Hooks;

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

        if (req.AcceptUsedReceipt == true)
        {
            data[ReceiptNumbers.Accept] = true;
        }

        var result = await poster.PostAsync(HttpContext, data, ct);
        if (result.UsedBy.Count > 0)
        {
            await RefuseUsedReceiptAsync(result.UsedBy, ct);
            return;
        }

        result.Errors.ToList().ForEach(e => AddError(e));
        ThrowIfAnyErrors(result.Status);
        await Send.OkAsync(result.Entry!, ct);
    }

    private async Task RefuseUsedReceiptAsync(IReadOnlyList<Content> payments, CancellationToken ct)
    {
        var shown = new List<Content>();
        foreach (var payment in payments)
        {
            if (await caller.MayAsync(User, "read", payment, ct))
            {
                shown.Add(payment);
            }
        }

        HttpContext.MarkResponseStart();
        HttpContext.Response.StatusCode = StatusCodes.Status409Conflict;
        await HttpContext.Response.WriteAsJsonAsync(UsedReceipt.From(HttpContext, shown), options: null, contentType: "application/problem+json", ct);
    }
}
