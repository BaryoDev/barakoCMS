using PhSchool.Module.Loading;
using PhSchool.Rules.Ledger;
using PhSchool.Rules.Vouchers;

namespace PhSchool.Module.Features.Learners.ReleaseCheck;

/// <summary>What the rules say about withholding a learner's records over an unpaid amount.</summary>
internal sealed class ReleaseAdvice(SchoolEntries entries)
{
    /// <returns>The advice, or why the account cannot be read.</returns>
    public async Task<(Response? Advice, IReadOnlyList<string> Problems)> ForAsync(Guid learner, CancellationToken ct)
    {
        List<LedgerEntry> ledger = [.. (await entries.LedgerOfAsync(learner, ct)).Select(p => p.Entry)];
        var unpaid = default(AccountBalance);
        if (ledger.Count > 0)
        {
            // What stands on the account over every year.
            var built = Statements.Build(ledger, learner.ToString(), ledger.MaxBy(e => e.SchoolYear.StartYear)!.SchoolYear, DateOnly.MaxValue);
            List<string> problems = [.. built.Problems.Where(p => p.Blocks).Select(p => $"Ledger entry {p.EntryId}: {p.Message}")];
            if (problems.Count > 0)
            {
                return (null, problems);
            }

            unpaid = built.Value!.Closing + built.Value.EarlierYears;
        }

        var decision = RecordRelease.MayWithhold(unpaid.Family, unpaid.Subsidy);
        return (new Response(learner, decision.Answer.ToString(), decision.Reason, RuleReference.From(decision.Rule)!), []);
    }
}
