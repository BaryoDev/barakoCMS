using barakoCMS.Core.Interfaces;
using barakoCMS.Models;
using Marten;
using Microsoft.AspNetCore.Http;
using PhSchool.Module.ContentTypes;
using PhSchool.Module.Features;
using PhSchool.Module.Features.Ledger;
using PhSchool.Module.Loading;
using PhSchool.Module.Mapping;
using PhSchool.Rules.Ledger;
using PhSchool.Rules.Model;

namespace PhSchool.Module.Hooks;

/// <summary>
/// Gives a new ledger entry its place and number and checks it against the learner's ledger. One per
/// request, so a posting endpoint can tell what was flagged.
/// </summary>
internal sealed class LedgerPosting(IDocumentSession session, INumberStrategies numbers, TimeProvider clock, IHttpContextAccessor http)
{
    // Not core's numbering rule: that numbers every entry of a type, and a charge between two
    // payments would then look like a missing payment.
    private static readonly NumberSeries Payments = new("phschool.payment", ReceiptNumbers.OwnSeries, Padding: 6);

    public IReadOnlyList<LedgerProblem> Flags { get; private set; } = [];

    /// <summary>The payments that already have the receipt number, when that is why the entry was refused.</summary>
    public IReadOnlyList<Content> UsedBy { get; private set; } = [];

    /// <summary>
    /// The caller holds the learner's lock, so the ledger read here is the one the entry is added to.
    /// </summary>
    public async Task<IReadOnlyList<string>> PlaceAsync(
        IContentHookContext context, EntryReader entry, Enrolment enrolment, PostingWindow window, CancellationToken ct)
    {
        // Never the caller's to say.
        foreach (var ours in new[] { "Number", "Sequence", RequestMarks.Field })
        {
            context.Data.Remove(ours);
        }

        (Flags, UsedBy) = ([], []);
        var ledger = await new SchoolEntries(session).LedgerOfAsync(Guid.Parse(enrolment.LearnerId), ct);
        List<LedgerEntry> posted = [.. ledger.Select(p => p.Entry)];
        var candidate = SchoolMapper.ToLedgerEntry(entry, enrolment, "this entry");
        var isPayment = candidate.Kind == LedgerEntryKind.Payment;
        if (isPayment && candidate.Reference.Length == 0)
        {
            // Its own number is its reference, and that is given last, once nothing can refuse it.
            candidate = candidate with { Reference = "own number" };
        }

        // Receipt numbers are looked at below, over the whole school.
        var problems = LedgerCheck.CheckAppend(posted, candidate)
            .Where(p => p.Blocks || !isPayment)
            .Concat(PostingRules.OfDate(candidate, posted, window, clock.Today()))
            .Concat(PostingRules.OfAmount(candidate))
            .ToList();
        if (!problems.Exists(p => p.Blocks))
        {
            problems.AddRange(PostingRules.OfRefund(candidate, posted));
        }

        if (problems.Where(p => p.Blocks).Select(p => p.Message).ToList() is { Count: > 0 } errors)
        {
            return errors;
        }

        if (isPayment && await RefuseUsedReceiptAsync(context, entry, candidate, posted, problems, ct) is { } used)
        {
            return [used];
        }

        Flags = problems;
        context.Data["Sequence"] = ledger.Count == 0 ? 1 : ledger[^1].Sequence + 1;
        if (RequestMarks.Of(http.HttpContext) is { } mark)
        {
            context.Data[RequestMarks.Field] = mark;
        }

        if (isPayment)
        {
            context.Data["Number"] = (await numbers.For(NumberStrategy.Gapless).NextAsync(session, Payments, ct)).Formatted;
        }

        return [];
    }

    /// <summary>The reason to refuse a payment whose receipt number is used and was not accepted, or null.</summary>
    private async Task<string?> RefuseUsedReceiptAsync(
        IContentHookContext context, EntryReader entry, LedgerEntry payment, IEnumerable<LedgerEntry> own, List<LedgerProblem> flags, CancellationToken ct)
    {
        var accepted = entry.YesNo(ReceiptNumbers.Accept) ?? false;
        // Kept only where it says something: that a used number was accepted.
        context.Data.Remove(ReceiptNumbers.Accept);
        if (entry.Text("ReferenceNumber") is not { } typed)
        {
            return null;
        }

        if (ReceiptNumbers.Plain(typed).Length == 0)
        {
            return ReceiptNumbers.NothingTyped;
        }

        var use = await ReceiptNumbers.FindAsync(session, payment, own.Select(e => e.Id).ToHashSet(StringComparer.OrdinalIgnoreCase), ct);
        if (use.IsOwnSeriesButNotGiven)
        {
            return ReceiptNumbers.NotGiven;
        }

        if (use.Payments.Count == 0)
        {
            return null;
        }

        if (use.IsOneRemittance)
        {
            flags.Add(ReceiptNumbers.Shared);
            return null;
        }

        if (!accepted)
        {
            UsedBy = use.Payments;
            return ReceiptNumbers.UsedMessage;
        }

        context.Data[ReceiptNumbers.Accept] = true;
        flags.Add(ReceiptNumbers.Accepted);
        return null;
    }
}
