using barakoCMS.Infrastructure.Auth;
using FastEndpoints;
using PhSchool.Module.ContentTypes;
using PhSchool.Module.Loading;
using PhSchool.Module.Mapping;
using PhSchool.Rules.Ledger;
using PhSchool.Rules.Vouchers;

namespace PhSchool.Module.Features.Learners.ReleaseCheck;

/// <summary>
/// GET /api/schools/learners/{id}/release. Whether an unpaid amount is a reason to withhold this learner's
/// report card or transfer papers. It is advice for the person at the counter: nothing in this module
/// holds a record back.
/// </summary>
internal sealed class Endpoint(SchoolCaller caller, SchoolEntries entries) : Endpoint<Request, Response>
{
    public override void Configure()
    {
        Get("/api/schools/learners/{id}/release");
        Definition.RequireCapability(SchoolCapabilities.ReadLearnerRecord);
    }

    public override async Task HandleAsync(Request req, CancellationToken ct)
    {
        if (await caller.FindReadableAsync(User, SchoolTypes.Learner, req.Id, ct) is null)
        {
            await Send.NotFoundAsync(ct);
            return;
        }

        try
        {
            var unpaid = Unpaid(req.Id, [.. (await entries.LedgerOfAsync(req.Id, ct)).Select(p => p.Entry)]);
            var decision = RecordRelease.MayWithhold(unpaid.Family, unpaid.Subsidy);
            await Send.OkAsync(new Response(req.Id, decision.Answer.ToString(), decision.Reason, RuleReference.From(decision.Rule)!), ct);
        }
        catch (UnreadableRecordException e)
        {
            ThrowError(e.Message, 409);
        }
    }

    /// <summary>What stands on the account over every year.</summary>
    private AccountBalance Unpaid(Guid learner, List<LedgerEntry> ledger)
    {
        if (ledger.Count == 0)
        {
            return default;
        }

        var built = Statements.Build(ledger, learner.ToString(), ledger.MaxBy(e => e.SchoolYear.StartYear)!.SchoolYear, DateOnly.MaxValue);
        foreach (var problem in built.Problems.Where(p => p.Blocks))
        {
            AddError($"Ledger entry {problem.EntryId}: {problem.Message}");
        }

        ThrowIfAnyErrors(409);
        return built.Value!.Closing + built.Value.EarlierYears;
    }
}
