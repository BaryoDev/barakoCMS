using System.Globalization;
using barakoCMS.Infrastructure.Auth;
using FastEndpoints;
using PhSchool.Module.ContentTypes;

namespace PhSchool.Module.Features.Ledger.Void;

/// <summary>POST /api/schools/ledger/{id}/void. Cancels one posted entry with an entry of its own for the whole amount.</summary>
internal sealed class Endpoint(SchoolCaller caller, LedgerPoster poster) : Endpoint<Request, PostedLedgerEntry>
{
    public override void Configure()
    {
        Post("/api/schools/ledger/{id}/void");
        Definition.RequireCapability(SchoolCapabilities.PostToLedger);
    }

    public override async Task HandleAsync(Request req, CancellationToken ct)
    {
        if (await caller.FindReadableAsync(User, SchoolTypes.LedgerEntry, req.Id, ct) is not { } target)
        {
            await Send.NotFoundAsync(ct);
            return;
        }

        var data = new Dictionary<string, object>
        {
            ["Kind"] = "void",
            ["EntryDate"] = req.VoidedOn.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            ["ReferenceNumber"] = $"VOID {target.Data.GetValueOrDefault("ReferenceNumber") ?? target.Data.GetValueOrDefault("Number")}".Trim(),
            ["Voids"] = target.Id.ToString(),
            ["Reason"] = req.Reason,
        };
        foreach (var field in new[] { "Enrolment", "Amount", "Program", "Description" }.Where(target.Data.ContainsKey))
        {
            data[field] = target.Data[field];
        }

        var result = await poster.PostAsync(HttpContext, data, ct);
        result.Errors.ToList().ForEach(e => AddError(e));
        ThrowIfAnyErrors(result.Status);
        await Send.OkAsync(result.Entry!, ct);
    }
}
