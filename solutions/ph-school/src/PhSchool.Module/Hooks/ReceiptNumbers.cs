using barakoCMS.Models;
using Marten;
using Marten.Linq.MatchesSql;
using PhSchool.Module.ContentTypes;
using PhSchool.Module.Loading;
using PhSchool.Module.Mapping;
using PhSchool.Rules.Ledger;

namespace PhSchool.Module.Hooks;

/// <summary>Whether a payment uses the number of another learner's payment. The rules see only the account it is added to.</summary>
internal static class ReceiptNumbers
{
    private const int MostOfOneNumber = 2000;

    /// <summary>A flag without a name in it, or null. Holds the number until the write commits, so the second of two at once sees the first.</summary>
    /// <param name="session">The session of the write.</param>
    /// <param name="payment">The payment about to be posted.</param>
    /// <param name="own">The entries of this learner, which the rules already looked at.</param>
    /// <param name="ct">Stops the reads.</param>
    public static async Task<LedgerProblem?> OnAnotherAccountAsync(IDocumentSession session, LedgerEntry payment, IReadOnlySet<string> own, CancellationToken ct)
    {
        var number = payment.Reference.Trim().ToUpperInvariant();
        await SchoolLock.HoldAsync(session, $"receipt:{number}", ct);
        const string blanks = " \t\r\n";
        var used = await session.Query<Content>()
            .Where(c => c.ContentType == SchoolTypes.LedgerEntry && c.MatchesSql(
                "d.data -> 'Data' ->> 'Kind' = 'payment' and upper(btrim(coalesce(d.data -> 'Data' ->> 'ReferenceNumber', d.data -> 'Data' ->> 'Number'), ?)) = upper(?)",
                blanks, number))
            .OrderBy(c => c.Id)
            .Take(MostOfOneNumber)
            .ToListAsync(ct);
        var others = used.Where(e => !own.Contains(e.Id.ToString())).ToList();
        var voided = (await new SchoolEntries(session).PointingAtAnyAsync(SchoolTypes.LedgerEntry, "Voids", [.. others.Select(e => e.Id)], MostOfOneNumber, ct))
            .Select(v => new EntryReader(v, SchoolTypes.LedgerEntry).Reference("Voids"))
            .ToHashSet();
        others.RemoveAll(e => voided.Contains(e.Id));
        if (others.Count == 0)
        {
            return null;
        }

        return payment.SubsidyCode is not null && others.TrueForAll(e => new EntryReader(e, SchoolTypes.LedgerEntry).Text("Program") is not null)
            ? new LedgerProblem(LedgerCodes.ReferenceSharedBySubsidy, false, "This subsidy reference is used for more than one learner. That is normal for one remittance that covers many.")
            : new LedgerProblem(LedgerCodes.ReferenceDuplicate, false, "A payment on the account of another learner of this school already has this receipt number.");
    }
}
