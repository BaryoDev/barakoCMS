using barakoCMS.Infrastructure.Auth;
using barakoCMS.Models;
using FastEndpoints;
using PhSchool.Module.ContentTypes;
using PhSchool.Module.Hooks;
using PhSchool.Module.Loading;
using PhSchool.Module.Mapping;
using PhSchool.Rules;
using PhSchool.Rules.Ledger;
using PhSchool.Rules.Model;

namespace PhSchool.Module.Features.Balances.List;

/// <summary>
/// GET /api/schools/balances?schoolYear=2027. What each family owes for a year and for how long, most overdue
/// first, for who may read a statement. Every amount is the one on the statement of that learner.
/// </summary>
internal sealed class Endpoint(SchoolCaller caller, SchoolEntries entries, TimeProvider clock) : Endpoint<Request, Response>
{
    public override void Configure()
    {
        Get("/api/schools/balances");
        Definition.RequireCapability(SchoolCapabilities.ReadStatement);
    }

    public override async Task HandleAsync(Request req, CancellationToken ct)
    {
        if (!await MayAsync(SchoolTypes.LedgerEntry, ct) || !await MayAsync(SchoolTypes.Learner, ct))
        {
            await Send.ForbiddenAsync(ct);
            return;
        }

        try
        {
            if (await entries.YearAsync(req.SchoolYear, ct) is not { } year || !await IsOfYearAsync(req.Section, year.Id, ct))
            {
                await Send.NotFoundAsync(ct);
                return;
            }

            var asOf = req.AsOf ?? clock.Today();
            var accounts = await AccountsAsync(year, asOf, req.Section?.ToString(), ct);
            await Send.OkAsync(new Response
            {
                SchoolYear = new SchoolYear(req.SchoolYear).ToString(),
                AsOf = asOf,
                Totals = Amounts.From(accounts.Aggregate(AgedBalance.Zero, (sum, a) => sum + a.Balance)),
                Items = await PageAsync([.. accounts.Skip(req.Skip).Take(req.Take)], ct),
                Page = req.Page,
                PageSize = req.PageSize,
                TotalItems = accounts.Count,
            }, ct);
        }
        catch (UnreadableRecordException e)
        {
            ThrowError(e.Message, 409);
        }
    }

    private Task<bool> MayAsync(string type, CancellationToken ct) => caller.MayAsync(User, "read", new Content { ContentType = type }, ct);

    private async Task<bool> IsOfYearAsync(Guid? section, Guid year, CancellationToken ct) =>
        section is not { } id
        || (await caller.FindReadableAsync(User, SchoolTypes.Section, id, ct) is { } entry && new EntryReader(entry, SchoolTypes.Section).Reference("SchoolYear") == year);

    /// <summary>
    /// The accounts that have anything on them. A ledger that breaks a rule stops the answer: a total without
    /// that family would be wrong and look right.
    /// </summary>
    private async Task<List<FamilyAccount>> AccountsAsync(Content year, DateOnly asOf, string? section, CancellationToken ct)
    {
        var current = (await entries.EnrolmentsOfYearAsync(year.Id, ct))
            .GroupBy(e => e.LearnerId, StringComparer.Ordinal)
            .Select(g => g.MinBy(Standing)!)
            .Where(e => section is null || e.SectionId == section)
            .ToList();
        var books = await entries.BooksAsync([.. current.Select(e => Guid.Parse(e.LearnerId))], current.Count == 0 ? default : current[0].SchoolYear, ct);
        var restored = SchoolMapper.ToRestoredSubsidy(new EntryReader(year, SchoolTypes.SchoolYear));
        var accounts = new List<FamilyAccount>();
        foreach (var enrolment in current)
        {
            var book = books[enrolment.LearnerId];
            var built = Statements.Build(book.Entries, enrolment.LearnerId, enrolment.SchoolYear, asOf, book.Plan, restored);
            foreach (var problem in built.Problems.Where(p => p.Blocks))
            {
                AddError($"Ledger entry {problem.EntryId}: {problem.Message}");
            }

            if (built.Value is { } statement && (statement.Lines.Count > 0 || statement.EarlierYears.Family != Centavos.Zero))
            {
                accounts.Add(new FamilyAccount(enrolment, AgedBalance.Of(statement), book.Posted));
            }
        }

        ThrowIfAnyErrors(409);
        return [.. accounts
            .OrderByDescending(a => a.Balance.Overdue.Value)
            .ThenByDescending(a => a.Balance.Balance.Value)
            .ThenBy(a => a.Enrolment.LearnerId, StringComparer.Ordinal)];
    }

    /// <summary>A learner who left and came back has two enrolments and one account. The one that counts now says the section.</summary>
    private static (int, int, string) Standing(Enrolment e) => (
        e.Status switch { EnrolmentStatus.Enrolled => 0, EnrolmentStatus.Completed => 1, EnrolmentStatus.Assessed => 2, EnrolmentStatus.Applied => 3, EnrolmentStatus.Cancelled => 5, _ => 4 },
        -(e.EnrolledOn?.DayNumber ?? 0),
        e.Id);

    private async Task<List<Account>> PageAsync(List<FamilyAccount> page, CancellationToken ct)
    {
        var learners = await entries.LoadAsync(page.Select(a => Guid.Parse(a.Enrolment.LearnerId)), ct);
        var sections = await entries.LoadAsync(page.Select(a => a.Enrolment.SectionId).OfType<string>().Select(Guid.Parse), ct);
        var others = await entries.OtherGradesChargedAsync([.. page.Select(a => (a.Enrolment, a.Posted))], ct);
        return [.. page.Select(a => new Account(
            Guid.Parse(a.Enrolment.LearnerId),
            PersonNames.Display(SchoolMapper.ToLearner(learners[Guid.Parse(a.Enrolment.LearnerId)])),
            a.Enrolment.GradeLevel.Value,
            a.Enrolment.SectionId is { } id ? new EntryReader(sections[Guid.Parse(id)], SchoolTypes.Section).RequiredText("Name") : null,
            a.Enrolment.Status.ToString(),
            Amounts.From(a.Balance),
            [.. others[a.Enrolment.Id].Select(g => g.Value)]))];
    }

    private sealed record FamilyAccount(Enrolment Enrolment, AgedBalance Balance, IReadOnlyList<PostedEntry> Posted);
}
