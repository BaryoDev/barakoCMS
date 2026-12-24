using barakoCMS.Core.Interfaces;
using Marten;
using PhSchool.Module.ContentTypes;
using PhSchool.Module.Loading;
using PhSchool.Module.Mapping;
using PhSchool.Rules.Ledger;
using PhSchool.Rules.Model;

namespace PhSchool.Module.Hooks;

/// <summary>
/// Gives a new ledger entry its place and number and checks it against the learner's ledger. One per
/// request, so a posting endpoint can tell what was flagged.
/// </summary>
internal sealed class LedgerPosting(IDocumentSession session, INumberStrategies numbers)
{
    // Not core's numbering rule: that numbers every entry of a type, and a charge between two
    // payments would then look like a missing payment.
    private static readonly NumberSeries Payments = new("phschool.payment", "PAY-", Padding: 6);

    public IReadOnlyList<LedgerProblem> Flags { get; private set; } = [];

    /// <summary>
    /// The caller holds the learner's lock, so the ledger read here is the one the entry is added to.
    /// </summary>
    public async Task<IReadOnlyList<string>> PlaceAsync(IContentHookContext context, EntryReader entry, Enrolment enrolment, CancellationToken ct)
    {
        // Never the caller's to say.
        context.Data.Remove("Number");
        context.Data.Remove("Sequence");

        var posted = await new SchoolEntries(session).LedgerOfAsync(Guid.Parse(enrolment.LearnerId), ct);
        var candidate = SchoolMapper.ToLedgerEntry(entry, enrolment, "this entry");
        var isPayment = candidate.Kind == LedgerEntryKind.Payment;
        if (isPayment && candidate.Reference.Length == 0)
        {
            // Its own number is its reference, and that is given last, once nothing can refuse it.
            candidate = candidate with { Reference = "own number" };
        }

        var problems = LedgerCheck.CheckAppend(posted.Select(p => p.Entry), candidate);
        Flags = [.. problems.Where(p => !p.Blocks)];
        var errors = problems.Where(p => p.Blocks).Select(p => p.Message).ToList();
        if (errors.Count > 0)
        {
            return errors;
        }

        if (isPayment && entry.Text("ReferenceNumber") is not null
            && await ReceiptNumbers.OnAnotherAccountAsync(session, candidate, posted.Select(p => p.Entry.Id).ToHashSet(StringComparer.OrdinalIgnoreCase), ct) is { } elsewhere)
        {
            Flags = [.. Flags, elsewhere];
        }

        context.Data["Sequence"] = posted.Count == 0 ? 1 : posted[^1].Sequence + 1;
        if (isPayment)
        {
            context.Data["Number"] = (await numbers.For(NumberStrategy.Gapless).NextAsync(session, Payments, ct)).Formatted;
        }

        return [];
    }
}
