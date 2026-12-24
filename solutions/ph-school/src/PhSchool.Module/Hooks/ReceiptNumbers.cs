using barakoCMS.Models;
using Marten;
using Marten.Linq.MatchesSql;
using PhSchool.Module.ContentTypes;
using PhSchool.Module.Loading;
using PhSchool.Module.Mapping;
using PhSchool.Rules.Ledger;

namespace PhSchool.Module.Hooks;

/// <summary>The payments of the school that already have a receipt number, and whether that is one remittance for many learners.</summary>
internal sealed record ReceiptUse(IReadOnlyList<Content> Payments, bool IsOneRemittance);

/// <summary>Whether a payment uses the number of another payment. The rules see only the account it is added to.</summary>
/// <remarks>
/// Our reading, until a school says otherwise: a number is used once, one receipt may cover siblings
/// when the person at the counter says so, and one remittance of a programme covers each learner once.
/// </remarks>
internal static class ReceiptNumbers
{
    public const string Used = "ledger.receipt.used";
    public const string Accept = "AcceptUsedReceipt";
    public const string UsedMessage = $"Another payment of this school already has this receipt number. If one receipt covers both, send '{Accept}' as true.";

    private const int MostOfOneNumber = 2000;

    /// <summary>The number of a payment without blanks and in capitals. The index on it is made from this same text.</summary>
    public const string NumberSql =
        "upper(regexp_replace(coalesce(d.data -> 'Data' ->> 'ReferenceNumber', d.data -> 'Data' ->> 'Number'), '[\\s\u00a0\u2007\u202f]', '', 'g'))";

    public const string IsPaymentSql = "d.data -> 'Data' ->> 'Kind' = 'payment'";

    public static LedgerProblem Shared { get; } = new(
        LedgerCodes.ReferenceSharedBySubsidy, false, "This subsidy reference is used for more than one learner. That is normal for one remittance that covers many.");

    public static LedgerProblem Accepted { get; } = new(
        LedgerCodes.ReferenceDuplicate, false, "Another payment of this school already has this receipt number, and it was accepted.");

    /// <summary>Null when no payment that still counts has the number. Holds the number until the write commits, so the second of two at once sees the first.</summary>
    /// <param name="session">The session of the write.</param>
    /// <param name="payment">The payment about to be posted.</param>
    /// <param name="own">The entries of this learner.</param>
    /// <param name="ct">Stops the reads.</param>
    public static async Task<ReceiptUse?> FindAsync(IDocumentSession session, LedgerEntry payment, IReadOnlySet<string> own, CancellationToken ct)
    {
        var number = Plain(payment.Reference);
        await SchoolLock.HoldAsync(session, $"receipt:{number}", ct);
        var used = await session.Query<Content>()
            .Where(c => c.ContentType == SchoolTypes.LedgerEntry && c.MatchesSql($"{IsPaymentSql} and {NumberSql} = upper(?)", number))
            .OrderBy(c => c.Id)
            .Take(MostOfOneNumber)
            .ToListAsync(ct);
        var voided = (await new SchoolEntries(session).PointingAtAnyAsync(SchoolTypes.LedgerEntry, "Voids", [.. used.Select(e => e.Id)], MostOfOneNumber, ct))
            .Select(v => new EntryReader(v, SchoolTypes.LedgerEntry).Reference("Voids"))
            .ToHashSet();
        List<Content> counting = [.. used.Where(e => !voided.Contains(e.Id))];
        return counting.Count == 0
            ? null
            : new ReceiptUse(
                counting,
                payment.SubsidyCode is not null && counting.TrueForAll(e =>
                    !own.Contains(e.Id.ToString()) && new EntryReader(e, SchoolTypes.LedgerEntry).Text("Program") is not null));
    }

    private static string Plain(string number) => string.Concat(number.Where(c => !char.IsWhiteSpace(c))).ToUpperInvariant();
}
