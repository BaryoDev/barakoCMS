using barakoCMS.Core.Interfaces;
using PhSchool.Module.ContentTypes;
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
internal sealed class BillingLineHook : SchoolHook
{
    private static readonly string[] AsBilled = ["Lrn", "CertificateNumber", "GradeLevel", "Amount"];

    public override string ContentType => SchoolTypes.BillingLine;

    protected override Task<IReadOnlyList<string>> CheckAsync(IContentHookContext context, EntryReader entry, CancellationToken ct)
    {
        var status = entry.RequiredChoice("Status", Choices.BillingStatuses);
        if (context.Existing is null)
        {
            return Task.FromResult<IReadOnlyList<string>>([]);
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

        return Task.FromResult<IReadOnlyList<string>>(errors);
    }

    private static bool MayBecome(BillingLineStatus from, BillingLineStatus to) => (from, to) switch
    {
        (BillingLineStatus.Cancelled, _) or (_, BillingLineStatus.Draft) or (BillingLineStatus.Paid, BillingLineStatus.Sent) => false,
        _ => true,
    };
}
