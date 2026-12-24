using barakoCMS.Core.Interfaces;
using Marten;
using PhSchool.Module.ContentTypes;
using PhSchool.Module.Features;
using PhSchool.Module.Loading;
using PhSchool.Module.Mapping;
using PhSchool.Module.Vouchers;
using PhSchool.Rules.Vouchers;

namespace PhSchool.Module.Hooks;

/// <summary>Refuses a programme term that lacks what its rule needs, when it is entered and not when an auditor asks.</summary>
internal sealed class ProgrammeTermHook : SchoolHook
{
    public override string ContentType => SchoolTypes.ProgrammeTerm;

    protected override Task<IReadOnlyList<string>> CheckAsync(IContentHookContext context, EntryReader entry, CancellationToken ct)
    {
        ProgrammeTerms.Check(entry);
        return Task.FromResult<IReadOnlyList<string>>([]);
    }
}

/// <summary>
/// Keeps a line as it was billed. Once it was sent, a mistake in it is cancelled and billed again, so
/// what the programme was told stays readable.
/// </summary>
internal sealed class BillingLineHook(TimeProvider clock) : SchoolHook
{
    /// <summary>Sent with a change to what was received for a paid line. It is kept in <see cref="Earlier"/> and nowhere else.</summary>
    public const string Why = "CorrectionReason";

    /// <summary>Written by the server only: what a paid line said was received before it was corrected, oldest first.</summary>
    public const string Earlier = "ReceivedBefore";

    public const int LongestHistory = 4000;

    private static readonly string[] AsBilled = ["Lrn", "CertificateNumber", "GradeLevel", "Amount"];
    private static readonly string[] AsReceived = ["ReceivedAmount", "ReceivedOn"];

    public override string ContentType => SchoolTypes.BillingLine;

    protected override async Task<IReadOnlyList<string>> CheckAsync(IContentHookContext context, EntryReader entry, CancellationToken ct)
    {
        await context.LockAsync(BillingStatementHook.LockOf(entry.RequiredReference("Statement")), ct);
        var status = entry.RequiredChoice("Status", Choices.BillingStatuses);
        var reason = entry.Text(Why);
        context.Data.Remove(Why);
        context.Data.Remove(Earlier);
        if (context.Existing is null)
        {
            return [];
        }

        var before = new EntryReader(entry.EntryId, entry.ContentType, context.Existing);
        var was = before.RequiredChoice("Status", Choices.BillingStatuses);
        var errors = Moved(context, entry, "Statement", "Learner").ToList();
        if (was != BillingLineStatus.Draft)
        {
            errors.AddRange(Changed(before, entry, AsBilled)
                .Select(f => $"Field '{f}' cannot be changed on a line that was sent. Cancel the line and bill the learner again."));
        }

        if (was != status && !MayBecome(was, status))
        {
            errors.Add($"A {before.Text("Status")} line cannot become {entry.Text("Status")}.");
        }

        return [.. errors, .. KeepReceived(context, before, entry, was == BillingLineStatus.Paid, reason)];
    }

    /// <summary>What a programme paid for a line is changed with a reason only, and what it said before stays readable.</summary>
    private IEnumerable<string> KeepReceived(IContentHookContext context, EntryReader before, EntryReader entry, bool wasPaid, string? reason)
    {
        var history = before.Text(Earlier);
        if (wasPaid && Changed(before, entry, AsReceived).Any())
        {
            if (string.IsNullOrWhiteSpace(reason))
            {
                return ["What was received for a paid line is changed only with a reason. Give the reason for the correction."];
            }

            var said = $"{before.Pesos("ReceivedAmount")?.ToString() ?? "no amount"} on {before.Date("ReceivedOn")?.InWords() ?? "no day"} until {clock.Today().InWords()}, changed by {context.UserId}: {reason.Trim()}";
            history = history is null ? said : $"{history}\n{said}";
            if (history.Length > LongestHistory)
            {
                return ["This line was corrected too often to keep every reason. Cancel it and bill the learner again."];
            }
        }

        if (history is not null)
        {
            context.Data[Earlier] = history;
        }

        return [];
    }

    private static bool MayBecome(BillingLineStatus from, BillingLineStatus to) => (from, to) switch
    {
        (BillingLineStatus.Cancelled, _) or (_, BillingLineStatus.Draft) or (BillingLineStatus.Paid, BillingLineStatus.Sent) => false,
        _ => true,
    };
}

/// <summary>Keeps the days of a bill for as long as its lines were sent or paid.</summary>
internal sealed class BillingStatementHook(IDocumentSession session) : SchoolHook
{
    public override string ContentType => SchoolTypes.BillingStatement;

    /// <summary>Taken by every write of a bill and of its lines, so the days are not taken off beside a line that is being paid.</summary>
    public static string LockOf(Guid statement) => $"phschool:bill:{statement}";

    protected override async Task<IReadOnlyList<string>> CheckAsync(IContentHookContext context, EntryReader entry, CancellationToken ct)
    {
        if (context.EntryId is not { } id || context.Existing is not { } held)
        {
            return [];
        }

        await context.LockAsync(LockOf(id), ct);
        var before = new EntryReader(id, ContentType, held);
        var errors = Moved(context, entry, "SchoolYear", "Program").ToList();
        var lines = (await new SchoolEntries(session).PointingAtAsync(SchoolTypes.BillingLine, "Statement", id, SchoolEntries.MostInASchool, ct))
            .Select(l => new EntryReader(l, SchoolTypes.BillingLine).RequiredChoice("Status", Choices.BillingStatuses))
            .ToList();
        if (IsTakenOff("BilledOn") && lines.Exists(s => s is BillingLineStatus.Sent or BillingLineStatus.Paid))
        {
            errors.Add("Lines of this bill were sent, so the day it was billed cannot be emptied. Enter the right day instead.");
        }

        if (IsTakenOff("PaidOn") && lines.Contains(BillingLineStatus.Paid))
        {
            errors.Add("Lines of this bill were paid, so the day it was paid cannot be emptied. Enter the right day instead.");
        }

        return errors;

        bool IsTakenOff(string field) => before.Text(field) is not null && entry.Text(field) is null;
    }
}
