using barakoCMS.Infrastructure.Auth;
using barakoCMS.Models;
using FastEndpoints;
using PhSchool.Module.ContentTypes;
using PhSchool.Module.Loading;
using PhSchool.Module.Mapping;
using PhSchool.Module.Vouchers;
using PhSchool.Rules.Model;
using PhSchool.Rules.Vouchers;

namespace PhSchool.Module.Features.Vouchers.Check;

/// <summary>GET /api/schools/vouchers/check?schoolYear=2027. The mistakes in a year's voucher records. It changes nothing.</summary>
internal sealed class Endpoint(SchoolCaller caller, SchoolEntries entries, VoucherLoader loader, RecordLabels labels, TimeProvider clock) : Endpoint<Request, Response>
{
    public override void Configure()
    {
        Get("/api/schools/vouchers/check");
        Definition.RequireCapability(SchoolCapabilities.CheckVouchers);
    }

    public override async Task HandleAsync(Request req, CancellationToken ct)
    {
        // The capability opens the route. The role's own rule on billing lines still has to grant reading them.
        if (!await caller.MayAsync(User, "read", new Content { ContentType = SchoolTypes.BillingLine }, ct)
            || await entries.YearAsync(req.SchoolYear, ct) is not { } year)
        {
            await Send.NotFoundAsync(ct);
            return;
        }

        try
        {
            var loaded = await loader.LoadAsync(year, req.AsOf ?? clock.Today(), ct);
            var read = WhatWasChecked.In(loaded);
            var findings = read.Warn(loaded.Records, VoucherCheck.Run(loaded.Records));
            await labels.ReadAsync(HttpContext, findings, ct);
            await Send.OkAsync(Response.From(loaded.Records, read, findings, labels), ct);
        }
        catch (UnreadableRecordException e)
        {
            ThrowError(e.Message, 409);
        }
    }
}
