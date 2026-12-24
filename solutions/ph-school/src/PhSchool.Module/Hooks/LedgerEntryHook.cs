using barakoCMS.Core.Interfaces;
using Marten;
using PhSchool.Module.ContentTypes;
using PhSchool.Module.Mapping;

namespace PhSchool.Module.Hooks;

/// <summary>
/// Posts a ledger entry once. An update is refused, a void has to match what it voids, and a payment
/// takes the next number inside the transaction that stores it, so a refused payment uses none.
/// </summary>
internal sealed class LedgerEntryHook(IDocumentSession session, INumberStrategies numbers) : SchoolHook
{
    internal const string Posted = "A posted ledger entry cannot be changed or removed. Void it and post the right one.";

    // Not core's numbering rule: that numbers every entry of a type, and a charge between two
    // payments would then look like a missing payment.
    private static readonly NumberSeries Payments = new("phschool.payment", "PAY-", Padding: 6);

    public override string ContentType => SchoolTypes.LedgerEntry;

    protected override async Task<IReadOnlyList<string>> CheckAsync(IContentHookContext context, EntryReader entry, CancellationToken ct)
    {
        if (!context.IsCreate)
        {
            return [Posted];
        }

        var kind = entry.RequiredOneOf("Kind", LedgerKinds.All);
        var errors = new List<string>();
        if (LedgerKinds.NeedReason.Contains(kind) && entry.Text("Reason") is null)
        {
            errors.Add($"A {kind} needs a reason.");
        }

        entry.RequiredPesos("Amount");
        if (kind == LedgerKinds.Void)
        {
            errors.AddRange(await VoidErrorsAsync(context, entry, ct));
        }
        else if (entry.Reference("Voids") is not null)
        {
            errors.Add("Only a void names an entry it voids.");
        }

        if (errors.Count == 0)
        {
            await NumberAsync(context, kind, ct);
        }

        return errors;
    }

    private static async Task<IEnumerable<string>> VoidErrorsAsync(IContentHookContext context, EntryReader entry, CancellationToken ct)
    {
        var voided = await FollowAsync(context, entry, "Voids", SchoolTypes.LedgerEntry, ct);
        var errors = new List<string>();
        if (voided.RequiredOneOf("Kind", LedgerKinds.All) == LedgerKinds.Void)
        {
            errors.Add("A void cannot be voided. Post the entry again.");
        }

        if (voided.RequiredReference("Enrolment") != entry.RequiredReference("Enrolment"))
        {
            errors.Add("A void belongs to the same enrolment as the entry it voids.");
        }

        if (voided.RequiredPesos("Amount") != entry.RequiredPesos("Amount"))
        {
            errors.Add("A void has the same amount as the entry it voids.");
        }

        return errors;
    }

    private async Task NumberAsync(IContentHookContext context, string kind, CancellationToken ct)
    {
        context.Data.Remove("Number");
        if (kind == LedgerKinds.Payment)
        {
            context.Data["Number"] = (await numbers.For(NumberStrategy.Gapless).NextAsync(session, Payments, ct)).Formatted;
        }
    }
}
