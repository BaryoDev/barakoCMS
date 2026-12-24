using barakoCMS.Infrastructure.Auth;
using barakoCMS.Models;
using FastEndpoints;
using PhSchool.Module.ContentTypes;
using PhSchool.Module.Hooks;
using PhSchool.Module.Loading;
using PhSchool.Module.Mapping;
using PhSchool.Rules.Ledger;
using PhSchool.Rules.Model;

namespace PhSchool.Module.Features.Learners.Statement;

/// <summary>GET /api/schools/learners/{id}/statement?schoolYear=2027. One learner's account for a year.</summary>
internal sealed class Endpoint(SchoolCaller caller, SchoolEntries entries, TimeProvider clock) : Endpoint<Request, Response>
{
    public override void Configure()
    {
        Get("/api/schools/learners/{id}/statement");
        Definition.RequireCapability(SchoolCapabilities.ReadStatement);
    }

    public override async Task HandleAsync(Request req, CancellationToken ct)
    {
        // The capability opens the route. The role's own rule on ledger entries still has to grant reading them.
        if (await caller.FindReadableAsync(User, SchoolTypes.Learner, req.Id, ct) is null
            || !await caller.MayAsync(User, "read", new Content { ContentType = SchoolTypes.LedgerEntry }, ct))
        {
            await Send.NotFoundAsync(ct);
            return;
        }

        try
        {
            var ledger = await entries.LedgerOfAsync(req.Id, ct);
            var asOf = req.AsOf ?? clock.Today();
            var year = new SchoolYear(req.SchoolYear);
            var plan = await entries.InstalmentPlanAsync([.. (await entries.EnrolmentsOfAsync(req.Id, ct)).Where(e => e.SchoolYear == year)], ct);
            // Unset leaves the amount a withdrawn subsidy puts back without a date, and the statement says so.
            var ofYear = await entries.YearAsync(req.SchoolYear, ct) is { } entry ? new EntryReader(entry, SchoolTypes.SchoolYear) : null;
            var restored = ofYear is null ? null : SchoolMapper.ToRestoredSubsidy(ofYear);
            var built = Statements.Build(ledger.Select(p => p.Entry), req.Id.ToString(), year, asOf, plan, restored);
            foreach (var problem in built.Problems.Where(p => p.Blocks))
            {
                AddError($"Ledger entry {problem.EntryId}: {problem.Message}");
            }

            ThrowIfAnyErrors(409);
            await Send.OkAsync(Response.From(req.Id, built.Value!, built.Problems, LastEntryOn(ledger, year, ofYear), AcceptedReceipts(ledger)), ct);
        }
        catch (UnreadableRecordException e)
        {
            ThrowError(e.Message, 409);
        }
    }

    /// <summary>An entry dated outside the year's dates was stored before they were checked, and says nothing about the year.</summary>
    private static DateOnly? LastEntryOn(IEnumerable<PostedEntry> ledger, SchoolYear year, EntryReader? ofYear)
    {
        var window = ofYear is null ? PostingWindow.For(year, null, null) : SchoolMapper.ToPostingWindow(ofYear);
        return ledger
            .Where(p => p.Entry.SchoolYear == year && p.Entry.Date >= window.From && p.Entry.Date <= window.Until)
            .Max(p => (DateOnly?)p.Entry.Date);
    }

    private static HashSet<string> AcceptedReceipts(IEnumerable<PostedEntry> ledger) =>
        ledger.Where(p => p.AcceptedUsedReceipt).Select(p => p.Entry.Id).ToHashSet(StringComparer.Ordinal);
}
