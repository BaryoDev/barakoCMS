using System.Text;
using barakoCMS.Models;
using Marten;
using Marten.Linq.MatchesSql;
using PhSchool.Module.ContentTypes;
using PhSchool.Module.Loading;
using PhSchool.Module.Mapping;
using PhSchool.Rules.Ledger;

namespace PhSchool.Module.Hooks;

/// <param name="Payments">The payments of the school that already have a receipt number and still count.</param>
/// <param name="IsOneRemittance">They are one remittance for many learners.</param>
/// <param name="IsOwnSeriesButNotGiven">The number looks like one of this system, and it never gave it.</param>
internal sealed record ReceiptUse(IReadOnlyList<Content> Payments, bool IsOneRemittance, bool IsOwnSeriesButNotGiven);

/// <summary>Whether a payment uses the number of another payment. The rules see only the account it is added to.</summary>
/// <remarks>
/// Our reading, until a school says otherwise: a number is used once, one receipt may cover siblings
/// when the person at the counter says so, and one remittance of a programme covers each learner once.
/// Two numbers are one when they look the same: in any width, with any dash, and without what does not print.
/// </remarks>
internal static class ReceiptNumbers
{
    public const string Used = "ledger.receipt.used";
    public const string Accept = "AcceptUsedReceipt";
    public const string UsedMessage = "Another payment of this school already has this receipt number. If one receipt covers both, say so on the payment and save it again.";

    /// <summary>How the numbers begin that this system gives a payment without a receipt number.</summary>
    public const string OwnSeries = "PAY-";

    public const string NotGiven = $"Numbers that begin with {OwnSeries} are given by this system, and it did not give this one. Leave the receipt number empty, and the payment gets the next one.";
    public const string NothingTyped = "The receipt number has nothing in it that prints.";

    private const int MostOfOneNumber = 2000;

    /// <summary>First and last of what does not print: blanks, control characters, joiners, marks of direction and of variation, tags.</summary>
    private static readonly (int First, int Last)[] Unseen =
    [
        (0x01, 0x20), (0x7F, 0xA0), (0xAD, 0xAD), (0x34F, 0x34F), (0x61C, 0x61C), (0x115F, 0x1160), (0x1680, 0x1680), (0x17B4, 0x17B5), (0x180B, 0x180F),
        (0x2000, 0x200F), (0x2028, 0x202F), (0x205F, 0x206F), (0x2800, 0x2800), (0x3000, 0x3000), (0x3164, 0x3164), (0xFE00, 0xFE0F), (0xFEFF, 0xFEFF), (0xFFA0, 0xFFA0),
        (0xFFF9, 0xFFFB), (0xE0000, 0xE0FFF),
    ];

    private static readonly (int First, int Last)[] Dashes =
    [
        (0x2D, 0x2D), (0x2D7, 0x2D7), (0x58A, 0x58A), (0x5BE, 0x5BE), (0x1400, 0x1400), (0x1806, 0x1806), (0x2010, 0x2015), (0x2043, 0x2043), (0x207B, 0x207B),
        (0x208B, 0x208B), (0x2212, 0x2212), (0x2796, 0x2796), (0x2E17, 0x2E17), (0x2E1A, 0x2E1A), (0x2E3A, 0x2E3B), (0x2E40, 0x2E40), (0x301C, 0x301C), (0x3030, 0x3030),
        (0x30A0, 0x30A0),
    ];

    public const string IsPaymentSql = "d.data -> 'Data' ->> 'Kind' = 'payment'";

    /// <summary>The number of a payment as <see cref="Plain"/> compares it. The index on it is made from this same text.</summary>
    /// <remarks>An index keeps the text it was made with, so a change here needs another name for the index.</remarks>
    public static string NumberSql { get; } =
        "upper(regexp_replace(regexp_replace(normalize(coalesce(d.data -> 'Data' ->> 'ReferenceNumber', d.data -> 'Data' ->> 'Number'), NFKC), "
        + $"'{ClassOf(Unseen)}', '', 'g'), '{ClassOf(Dashes)}', '-', 'g'))";

    public static LedgerProblem Shared { get; } = new(
        LedgerCodes.ReferenceSharedBySubsidy, false, "This subsidy reference is used for more than one learner. That is normal for one remittance that covers many.");

    public static LedgerProblem Accepted { get; } = new(
        LedgerCodes.ReferenceDuplicate, false, "Another payment of this school already has this receipt number, and it was accepted.");

    /// <summary>Holds the number until the write commits, so the second of two at once sees the first.</summary>
    /// <param name="session">The session of the write.</param>
    /// <param name="payment">The payment about to be posted.</param>
    /// <param name="own">The entries of this learner.</param>
    /// <param name="ct">Stops the reads.</param>
    public static async Task<ReceiptUse> FindAsync(IDocumentSession session, LedgerEntry payment, IReadOnlySet<string> own, CancellationToken ct)
    {
        var number = Plain(payment.Reference);
        await SchoolLock.HoldAsync(session, SchoolLock.ReceiptKey(number), ct);
        var used = await session.Query<Content>()
            .Where(c => c.ContentType == SchoolTypes.LedgerEntry && c.MatchesSql($"{IsPaymentSql} and {NumberSql} = upper(?)", number))
            .OrderBy(c => c.Id)
            .Take(MostOfOneNumber)
            .ToListAsync(ct);
        var voided = (await new SchoolEntries(session).PointingAtAnyAsync(SchoolTypes.LedgerEntry, "Voids", [.. used.Select(e => e.Id)], MostOfOneNumber, ct))
            .Select(v => new EntryReader(v, SchoolTypes.LedgerEntry).Reference("Voids"))
            .ToHashSet();
        List<Content> counting = [.. used.Where(e => !voided.Contains(e.Id))];
        return new ReceiptUse(
            counting,
            payment.SubsidyCode is not null && counting.TrueForAll(e =>
                !own.Contains(e.Id.ToString()) && new EntryReader(e, SchoolTypes.LedgerEntry).Text("Program") is not null),
            number.StartsWith(OwnSeries, StringComparison.Ordinal)
                && !used.Any(e => new EntryReader(e, SchoolTypes.LedgerEntry).Text("Number") is { } given && Plain(given) == number));
    }

    /// <summary>A number as it is compared.</summary>
    public static string Plain(string number) => string.Concat(
        number.Normalize(NormalizationForm.FormKC).EnumerateRunes().Where(r => !IsIn(Unseen, r)).Select(r => IsIn(Dashes, r) ? "-" : r.ToString())).ToUpperInvariant();

    private static bool IsIn((int First, int Last)[] ranges, Rune rune) => ranges.Any(r => rune.Value >= r.First && rune.Value <= r.Last);

    /// <summary>The same characters for the database, which has the numbers as they were typed.</summary>
    private static string ClassOf((int First, int Last)[] ranges) =>
        $"[{string.Concat(ranges.Select(r => $"\\U{r.First:X8}-\\U{r.Last:X8}"))}]";
}
