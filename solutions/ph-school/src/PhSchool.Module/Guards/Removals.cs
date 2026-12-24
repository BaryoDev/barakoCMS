using barakoCMS.Models;
using Marten;
using Marten.Linq.MatchesSql;
using PhSchool.Module.ContentTypes;
using PhSchool.Module.Grading;
using PhSchool.Module.Hooks;
using PhSchool.Module.Loading;
using PhSchool.Module.Mapping;

namespace PhSchool.Module.Guards;

/// <summary>Why school records cannot be erased. A statement, a check or a grade that reads a record which is gone has no answer.</summary>
/// <param name="committed">A session that reads what is stored now.</param>
internal sealed class Removals(IQuerySession committed)
{
    public const string Locked = "It is in a term that was locked.";

    private readonly SchoolEntries _entries = new(committed);

    public async Task<string?> ProblemAsync(IReadOnlyCollection<Content> going, CancellationToken ct)
    {
        foreach (var entry in going)
        {
            if (await OwnProblemAsync(new EntryReader(entry, entry.ContentType), ct) is { } own)
            {
                return own;
            }
        }

        return await GradeRecords.RemovalProblemAsync(committed, going, ct) ?? await PointedAtAsync(going, ct);
    }

    /// <summary>Records that stay whatever points at them, because somebody outside or an account goes by them.</summary>
    private async Task<string?> OwnProblemAsync(EntryReader entry, CancellationToken ct) => entry.ContentType switch
    {
        SchoolTypes.LedgerEntry => LedgerEntryHook.Posted,
        SchoolTypes.BillingLine when entry.Text("Status") != "draft" => "This line was sent to the programme, so it stays. Cancel it and bill the learner again.",
        SchoolTypes.SubsidyGrant when entry.Text("Status") != "pending" => "This grant was active, so it stays. Set its status to ended.",
        SchoolTypes.Instalment when entry.Reference("Enrolment") is { } payer && await _entries.AnyPointsAtAsync(SchoolTypes.LedgerEntry, "Enrolment", payer, ct) =>
            "The account of this learner has entries, so its due dates stay. Change the amount or the date instead.",
        SchoolTypes.AttendanceDay when await IsClosedAsync(entry, ct) => AttendanceHook.TermIsClosed,
        SchoolTypes.GradingPolicy when await IsGradedInAsync(entry, ct) => LockedGrades.Fixed,
        SchoolTypes.ApprovedWeights when await FindAsync(entry.Reference("Policy"), ct) is { } policy && await IsGradedInAsync(new EntryReader(policy, SchoolTypes.GradingPolicy), ct) =>
            LockedGrades.Fixed,
        SchoolTypes.Enrolment when await IsKeptAsync(entry.EntryId, ct) => $"This enrolment cannot be erased. {Locked}",
        SchoolTypes.VoucherProgramme when await IsUsedAsync(entry, ct) => "This voucher programme cannot be erased, because a grant or a bill of its school year names it.",
        _ => null,
    };

    private async Task<Content?> FindAsync(Guid? id, CancellationToken ct) => id is { } one ? await committed.LoadAsync<Content>(one, ct) : null;

    private async Task<bool> IsClosedAsync(EntryReader attendance, CancellationToken ct) =>
        await FindAsync(attendance.Reference("Section"), ct) is { } section
        && await TermStates.IsClosedAsync(_entries, new EntryReader(section, SchoolTypes.Section), attendance.RequiredDate("Day"), ct);

    private async Task<bool> IsGradedInAsync(EntryReader policy, CancellationToken ct) =>
        policy.Reference("SchoolYear") is { } year && await LockedGrades.AnyInYearAsync(_entries, year, ct);

    private Task<bool> IsKeptAsync(Guid enrolment, CancellationToken ct) =>
        committed.Query<LockedTerm>().Where(l => l.MatchesSql("strpos(d.data ->> 'Grades', ?) > 0", enrolment.ToString())).AnyAsync(ct);

    /// <summary>Grants and bills name a programme by its code and not by its id.</summary>
    private async Task<bool> IsUsedAsync(EntryReader programme, CancellationToken ct)
    {
        var (code, year) = (programme.RequiredText("Code"), programme.RequiredReference("SchoolYear"));
        var bills = await _entries.HoldingAsync(SchoolTypes.BillingStatement, "Program", code, SchoolEntries.MostInASchool, ct);
        if (bills.Any(b => new EntryReader(b, SchoolTypes.BillingStatement).Reference("SchoolYear") == year))
        {
            return true;
        }

        var grants = await _entries.HoldingAsync(SchoolTypes.SubsidyGrant, "Program", code, SchoolEntries.MostInASchool, ct);
        return (await _entries.TargetsAsync(grants, "Enrolment", ct)).Values.Any(e => new EntryReader(e, SchoolTypes.Enrolment).Reference("SchoolYear") == year);
    }

    /// <summary>
    /// What still points at one of these records. The fields are read from the content types, the ones of this version
    /// and the ones this school has, so a type or field added later is looked at without a change here.
    /// </summary>
    private async Task<string?> PointedAtAsync(IReadOnlyCollection<Content> going, CancellationToken ct)
    {
        Guid[] all = [.. going.Select(e => e.Id)];
        IReadOnlyList<ContentTypeDefinition> types = [.. await committed.Query<ContentTypeDefinition>().ToListAsync(ct), .. SchoolTypeDefinitions.All()];
        foreach (var entry in going)
        {
            var fields = types
                .SelectMany(t => t.Fields.Where(f => IsSame(f.Type, "reference") && IsSame(f.ReferenceType, entry.ContentType)).Select(f => (Type: t, Field: f.Name)))
                .Concat(entry.ContentType == SchoolTypes.Section ? [(types.First(t => t.Name == SchoolTypes.Enrolment), SectionMoves.Before)] : [])
                .DistinctBy(f => (f.Type.Name.ToUpperInvariant(), f.Field));
            var found = new List<string>();
            foreach (var (type, field) in fields)
            {
                if (!found.Contains(type.DisplayName) && await AnyHoldsAsync(type.Name, field, entry.Id, all, ct))
                {
                    found.Add(type.DisplayName);
                }
            }

            if (found.Count > 0)
            {
                var name = types.First(t => IsSame(t.Name, entry.ContentType)).DisplayName.ToLowerInvariant();
                return $"This {name} cannot be erased, because other records stand on it: {string.Join(", ", found.Select(f => f.ToLowerInvariant()))}.";
            }
        }

        return null;
    }

    /// <summary>Whether an entry that stays has this id in a field, alone or among several.</summary>
    private Task<bool> AnyHoldsAsync(string type, string field, Guid id, Guid[] going, CancellationToken ct) =>
        committed.Query<Content>()
            .Where(c => c.ContentType.ToLower() == type.ToLower() && !c.Id.IsOneOf(going) && c.MatchesSql("strpos(lower(d.data -> 'Data' ->> ?), ?) > 0", field, id.ToString()))
            .AnyAsync(ct);

    private static bool IsSame(string? one, string? other) => string.Equals(one, other, StringComparison.OrdinalIgnoreCase);
}
