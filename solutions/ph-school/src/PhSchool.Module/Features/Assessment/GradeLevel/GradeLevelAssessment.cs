using System.Globalization;
using barakoCMS.Core.Interfaces;
using barakoCMS.Models;
using barakoCMS.Modules;
using Marten;
using Microsoft.AspNetCore.Http;
using PhSchool.Module.ContentTypes;
using PhSchool.Module.Hooks;
using PhSchool.Module.Loading;
using PhSchool.Module.Mapping;
using PhSchool.Module.Vouchers;
using PhSchool.Rules;
using PhSchool.Rules.Ledger;
using PhSchool.Rules.Model;
using PhSchool.Rules.Vouchers;

namespace PhSchool.Module.Features.Assessment.GradeLevel;

internal sealed record AssessmentOutcome(
    IReadOnlyList<AssessedEnrolment> Assessed, IReadOnlyList<Guid> AlreadyDone, IReadOnlyList<Guid> LeftOut, IReadOnlyList<EnrolmentNotDone> NotDone,
    IReadOnlyList<EnrolmentToLookAt> ChargedForAnotherGrade, IReadOnlyList<string> Problems, bool Forbidden);

/// <summary>
/// Assesses a grade level inside the batch it is resolved in. It goes on past a learner it cannot assess,
/// so the answer names every one of them, and the endpoint then stores nothing.
/// </summary>
internal sealed class GradeLevelAssessment(
    IDocumentSession session, SchoolEntries entries, ManyEntries many, LedgerPosting posting, IContentTransitioner transitioner)
{
    // No discount is given here, so neither choice is ever used.
    private static readonly AssessmentPolicy NoDiscounts = new(CentavoRounding.HalfUp, PercentageBase.FullAmount);

    private const string CameBack =
        "This learner was charged on an earlier enrolment of this school year and came back. How much of that still counts is for the school to decide, " +
        "so nothing was charged. Post the charge on this enrolment by hand, then charge the fees again.";

    private readonly List<EnrolmentNotDone> _notDone = [];
    private bool _forbidden;
    private string? _losesAField;

    /// <summary>What a learner has on all enrolments, with what this run adds to it.</summary>
    private sealed record Book(List<PostedEntry> Ledger)
    {
        public bool HasDueDates { get; set; }
    }

    /// <summary>An enrolment to be charged and what stops it.</summary>
    private sealed record Account(Enrolment Enrolment, PostingWindow Window, Book Book, IReadOnlyList<Content> Grants)
    {
        public List<string> Problems { get; } = [];

        public void Refuse(IEnumerable<string> why) => Problems.AddRange(why.Select(w => $"Enrolment {Enrolment.Id}: {w}"));
    }

    public async Task<AssessmentOutcome> RunAsync(HttpContext http, Request req, CancellationToken ct)
    {
        await SchoolLock.HoldAsync(session, SchoolLock.ChargingKey(req.SchoolYear, req.GradeLevel), ct);

        if (await entries.YearAsync(req.SchoolYear, ct) is not { } year)
        {
            return Refused($"This school has no school year that starts in {req.SchoolYear}.");
        }

        var fees = (await entries.PointingAtAsync(SchoolTypes.FeeScheduleLine, "SchoolYear", year.Id, SchoolEntries.MostInASection, ct))
            .Where(f => new EntryReader(f, SchoolTypes.FeeScheduleLine).RequiredInt("GradeLevel") == req.GradeLevel)
            .ToList();
        if (fees.Count == 0)
        {
            return Refused($"No fees are entered for grade level {req.GradeLevel} in this school year.");
        }

        var plan = await PlanAsync(req.PlanId, year.Id, ct);
        if (plan?.Problem() is { } problem)
        {
            return Refused(problem);
        }

        var wanted = (await entries.EnrolmentsOfYearAsync(year.Id, ct))
            .Where(e => IsCharged(e, req.GradeLevel))
            .OrderBy(e => e.LearnerId, StringComparer.Ordinal)
            .ThenBy(e => e.Id, StringComparer.Ordinal)
            .ToLookup(e => req.LeaveOut.Contains(Guid.Parse(e.Id)));
        var accounts = await AccountsAsync([.. wanted[false]], year, ct);
        var assessed = new List<AssessedEnrolment>();
        foreach (var account in accounts)
        {
            if (await AssessAsync(http, account, fees, plan, req.On, ct) is { } done)
            {
                assessed.Add(done);
            }

            if (_losesAField is { } why)
            {
                // It is the same for everybody, so it is said once.
                return Refused(why) with { Forbidden = true };
            }
        }

        await many.SaveAsync(ct);
        var moved = assessed.Where(a => a.Moved).Select(a => a.EnrolmentId.ToString()).ToHashSet();
        foreach (var account in accounts.Where(a => moved.Contains(a.Enrolment.Id)))
        {
            await MoveAsync(http, account, req.On, ct);
        }

        var touched = assessed.ToLookup(a => a.Moved || a.Instalments > 0 || a.Charged > 0 || a.Subsidised > 0);
        return new AssessmentOutcome(
            [.. touched[true]], [.. touched[false].Select(a => a.EnrolmentId)], [.. wanted[true].Select(e => Guid.Parse(e.Id))], _notDone,
            await OfAnotherGradeAsync(accounts, ct), [.. accounts.SelectMany(a => a.Problems)], _forbidden);
    }

    /// <summary>Who moved to this grade level after being charged for another one. What of that still applies is for the school to decide.</summary>
    private async Task<IReadOnlyList<EnrolmentToLookAt>> OfAnotherGradeAsync(IReadOnlyList<Account> accounts, CancellationToken ct)
    {
        var passedOver = _notDone.Select(n => n.EnrolmentId.ToString()).ToHashSet();
        List<Account> charged = [.. accounts.Where(a => !passedOver.Contains(a.Enrolment.Id))];
        var others = await entries.OtherGradesChargedAsync([.. charged.Select(a => (a.Enrolment, (IReadOnlyList<PostedEntry>)a.Book.Ledger))], ct);
        return [.. charged.Where(a => others[a.Enrolment.Id].Any()).Select(a => new EnrolmentToLookAt(
            Guid.Parse(a.Enrolment.Id), Guid.Parse(a.Enrolment.LearnerId),
            $"This learner was charged for {string.Join(" and ", others[a.Enrolment.Id])} before in this school year. Void what no longer applies, on the account."))];
    }

    private static bool IsCharged(Enrolment enrolment, int gradeLevel) =>
        enrolment.GradeLevel.Value == gradeLevel && enrolment.Status is EnrolmentStatus.Applied or EnrolmentStatus.Assessed or EnrolmentStatus.Enrolled;

    /// <summary>
    /// Takes the lock of every learner and then reads the accounts, all at once. What is read here is what is stored
    /// until the batch ends.
    /// </summary>
    private async Task<IReadOnlyList<Account>> AccountsAsync(IReadOnlyList<Enrolment> wanted, Content year, CancellationToken ct)
    {
        if (wanted.Count == 0)
        {
            return [];
        }

        var (schoolYear, grade) = (wanted[0].SchoolYear, wanted[0].GradeLevel.Value);
        Guid[] learners = [.. wanted.Select(e => Guid.Parse(e.LearnerId)).Distinct()];
        await SchoolLock.HoldAsync(session, SchoolLock.InOrder(learners.Select(SchoolLock.LearnerKey)), ct);

        var enrolments = await entries.EnrolmentsAsync(await PointingAtAsync(SchoolTypes.Enrolment, "Learner", learners, ct), ct);
        var byId = enrolments.ToDictionary(e => e.Id);
        var ledger = (await entries.LedgerAsync(enrolments, SchoolEntries.MostInALedgerYear, ct)).ToLookup(p => p.Entry.LearnerId);
        var dueDates = await PointingAtAsync(SchoolTypes.Instalment, "Enrolment", enrolments.Where(e => e.SchoolYear == schoolYear).Select(e => Guid.Parse(e.Id)), ct);
        var withDueDates = dueDates.Select(i => byId[EnrolmentOf(i)].LearnerId).ToHashSet();
        var books = learners.Select(l => l.ToString()).ToDictionary(l => l, l => new Book([.. ledger[l]]) { HasDueDates = withDueDates.Contains(l) });

        // Between the list and the lock an enrolment may have been cancelled or moved to another grade.
        var still = wanted.Select(w => byId.GetValueOrDefault(w.Id)).OfType<Enrolment>().Where(e => e.SchoolYear == schoolYear && IsCharged(e, grade)).ToList();
        var grants = (await PointingAtAsync(SchoolTypes.SubsidyGrant, "Enrolment", still.Select(e => Guid.Parse(e.Id)), ct)).ToLookup(EnrolmentOf);
        var window = SchoolMapper.ToPostingWindow(new EntryReader(year, SchoolTypes.SchoolYear));
        return [.. still.Select(e => new Account(e, window, books[e.LearnerId], [.. grants[e.Id]]))];
    }

    private Task<IReadOnlyList<Content>> PointingAtAsync(string type, string field, IEnumerable<Guid> ids, CancellationToken ct) =>
        entries.PointingAtAnyAsync(type, field, [.. ids], SchoolEntries.MostInALedgerYear, ct);

    private static string EnrolmentOf(Content entry) => new EntryReader(entry, entry.ContentType).RequiredReference("Enrolment").ToString();

    private async Task<AssessedEnrolment?> AssessAsync(HttpContext http, Account account, List<Content> fees, PaymentPlan? plan, DateOnly on, CancellationToken ct)
    {
        var enrolment = account.Enrolment;
        var (id, learner) = (Guid.Parse(enrolment.Id), Guid.Parse(enrolment.LearnerId));
        var ledger = account.Book.Ledger.Where(p => p.Entry.SchoolYear == enrolment.SchoolYear).ToList();
        if (ChargedOnlyBefore(id, ledger))
        {
            _notDone.Add(new EnrolmentNotDone(id, learner, CameBack));
            return null;
        }

        var charged = await ChargeAsync(http, account, fees, ledger, on, ct);
        var subsidised = await CreditGrantsAsync(http, account, ledger, on, ct);
        var instalments = plan is null || account.Problems.Count > 0 ? 0 : await SetDueDatesAsync(http, account, plan, ct);
        return new AssessedEnrolment(
            id, learner, charged.Pesos, subsidised.Pesos, instalments, enrolment.Status == EnrolmentStatus.Applied && account.Problems.Count == 0);
    }

    /// <summary>
    /// Whether another enrolment of the year was charged and nothing stands on this one. A charge that was voided
    /// counts as well, since a fee is never charged again by itself.
    /// </summary>
    private static bool ChargedOnlyBefore(Guid enrolment, List<PostedEntry> ledger)
    {
        var standing = Statements.LiveEntries(ledger.Select(p => p.Entry)).Select(e => e.Id).ToHashSet(StringComparer.Ordinal);
        var charges = ledger.Where(p => p.Entry.Kind == LedgerEntryKind.Charge).ToLookup(p => p.Enrolment == enrolment);
        return charges[false].Any() && !charges[true].Any(p => standing.Contains(p.Entry.Id));
    }

    /// <summary>
    /// Charges each fee the learner was never charged this year. A fee that was charged and voided stays
    /// voided: somebody decided that.
    /// </summary>
    private async Task<Centavos> ChargeAsync(
        HttpContext http, Account account, List<Content> fees, List<PostedEntry> ledger, DateOnly on, CancellationToken ct)
    {
        var enrolment = account.Enrolment;
        var feeByCode = fees.ToDictionary(f => new EntryReader(f, SchoolTypes.FeeScheduleLine).RequiredText("Code"));
        var schedule = new FeeSchedule("schedule", enrolment.SchoolYear, enrolment.GradeLevel, [.. fees.Select(ToLine)]);
        var assessment = Assessments.Assess(enrolment, schedule, [], NoDiscounts);
        if (assessment.Value is null)
        {
            account.Refuse(assessment.Problems.Select(p => p.Message));
            return Centavos.Zero;
        }

        var reference = $"SY{enrolment.SchoolYear.StartYear}-G{enrolment.GradeLevel.Value}";
        var feeOf = feeByCode.ToDictionary(f => $"{reference}/{f.Key}", f => f.Value.Id);
        var total = Centavos.Zero;
        foreach (var charge in assessment.Value.ToEntries(reference, on).Where(e => ledger.All(p => p.Fee != feeOf[e.Reference])))
        {
            var data = Entry(enrolment, "charge", charge.Amount, on, charge.Reference, charge.Description);
            data["Fee"] = feeOf[charge.Reference].ToString();
            total += await PostAsync(http, account, data, ct) ? charge.Amount : Centavos.Zero;
        }

        return total;
    }

    /// <summary>Puts each active grant on the account once, so the family is not asked to pay what a programme will.</summary>
    private async Task<Centavos> CreditGrantsAsync(HttpContext http, Account account, List<PostedEntry> ledger, DateOnly on, CancellationToken ct)
    {
        var (enrolment, total) = (account.Enrolment, Centavos.Zero);
        foreach (var grant in account.Grants.Select(g => VoucherMapper.ToGrant(g, enrolment)).Where(g => g.Status == GrantStatus.Active && g.Amount > Centavos.Zero))
        {
            if (ledger.Any(p => p.Entry.Kind == LedgerEntryKind.SubsidyCredit && VoucherMapper.ProgrammeId(p.Entry.SubsidyCode!) == grant.ProgrammeId))
            {
                continue;
            }

            var data = Entry(enrolment, "subsidy", grant.Amount, on, $"SY{enrolment.SchoolYear.StartYear}-GRANT-{grant.Id[..8]}", $"Subsidy {grant.ProgrammeId}");
            data["Program"] = grant.ProgrammeId;
            data["Grant"] = grant.Id;
            total += await PostAsync(http, account, data, ct) ? grant.Amount : Centavos.Zero;
        }

        return total;
    }

    /// <summary>
    /// Splits what the family owes for the year, unless it has due dates already. A fee added later falls
    /// due on its own date, and the instalments a family was told stay as they were.
    /// </summary>
    private async Task<int> SetDueDatesAsync(HttpContext http, Account account, PaymentPlan plan, CancellationToken ct)
    {
        if (account.Book.HasDueDates)
        {
            return 0;
        }

        var enrolment = account.Enrolment;
        var built = Statements.Build(account.Book.Ledger.Select(p => p.Entry), enrolment.LearnerId, enrolment.SchoolYear, DateOnly.MaxValue);
        if (built.Value is not { } statement)
        {
            account.Refuse(built.Problems.Where(p => p.Blocks).Select(p => p.Message));
            return 0;
        }

        var owed = statement.Totals.Charges - statement.Totals.Discounts - statement.Totals.SubsidyCredits;
        if (owed < Centavos.Zero)
        {
            account.Refuse(["The subsidy and discounts come to more than the fees."]);
            return 0;
        }

        var made = 0;
        foreach (var instalment in plan.For(owed))
        {
            var data = new Dictionary<string, object>
            {
                ["Enrolment"] = enrolment.Id, ["Number"] = instalment.Number, ["DueOn"] = Day(instalment.DueDate), ["Amount"] = instalment.Amount.Pesos,
            };
            made += Take(account, await many.CreateAsync(http, SchoolTypes.Instalment, data, null, ct)) is null ? 0 : 1;
            account.Book.HasDueDates |= made > 0;
        }

        return made;
    }

    /// <summary>The capability to assess a grade level is the leave to take this one step. A cashier takes no other.</summary>
    private async Task MoveAsync(HttpContext http, Account account, DateOnly on, CancellationToken ct)
    {
        http.User.TryGetUserId(out var userId);
        var entry = (await session.LoadAsync<Content>(Guid.Parse(account.Enrolment.Id), ct))!;
        var move = EnrolmentMoves.Find(EnrolmentStatus.Applied, EnrolmentStatus.Assessed)!;
        var options = new ContentTransitionOptions { Data = new Dictionary<string, object> { [move.DateField!] = Day(on) }, SkipPermissionChecks = true };
        var result = await transitioner.TransitionAsync(entry, move.Name, ContentTransitionActor.ForUser(userId), options, ct);
        if (!result.Succeeded)
        {
            account.Refuse(result.Errors);
        }
    }

    private async Task<PaymentPlan?> PlanAsync(Guid? id, Guid year, CancellationToken ct)
    {
        if (id is not { } planId)
        {
            return null;
        }

        var entry = await session.LoadAsync<Content>(planId, ct);
        if (entry?.ContentType != SchoolTypes.PaymentPlan || new EntryReader(entry, SchoolTypes.PaymentPlan).RequiredReference("SchoolYear") != year)
        {
            throw new UnreadableRecordException("The payment plan is not one of this school year.");
        }

        var read = new EntryReader(entry, SchoolTypes.PaymentPlan);
        var dates = (await entries.PointingAtAsync(SchoolTypes.PaymentPlanDate, "Plan", planId, SchoolEntries.MostPerLearner, ct))
            .Select(d => new EntryReader(d, SchoolTypes.PaymentPlanDate))
            .OrderBy(d => d.RequiredInt("Number"))
            .Select(d => d.RequiredDate("DueOn"));
        return new PaymentPlan(
            [.. dates],
            read.RequiredChoice("Remainder", Choices.Remainders),
            read.Pesos("DownPayment") is { } down && down > Centavos.Zero ? new DownPayment(read.RequiredDate("DownPaymentOn"), down) : null);
    }

    /// <summary>Posts an entry to the account, where the next one finds it.</summary>
    private async Task<bool> PostAsync(HttpContext http, Account account, Dictionary<string, object> data, CancellationToken ct)
    {
        var result = await many.CreateAsync(
            http, SchoolTypes.LedgerEntry, data,
            fields => posting.PlaceAsync(fields, new EntryReader(Guid.Empty, SchoolTypes.LedgerEntry, fields), account.Enrolment, account.Window, account.Book.Ledger, ct), ct);
        if (Take(account, result) is not { } entry)
        {
            return false;
        }

        account.Book.Ledger.Add(SchoolEntries.ToPosted(entry, account.Enrolment));
        return true;
    }

    private Content? Take(Account account, WriteResult result)
    {
        _forbidden |= result.Status == 403;
        _losesAField ??= result.LosesAField ? result.Errors[0] : null;
        account.Refuse(result.Errors);
        return result.Entry;
    }

    private static Dictionary<string, object> Entry(Enrolment enrolment, string kind, Centavos amount, DateOnly on, string reference, string description) => new()
    {
        ["Enrolment"] = enrolment.Id,
        ["Kind"] = kind,
        ["Amount"] = amount.Pesos,
        ["EntryDate"] = Day(on),
        ["ReferenceNumber"] = reference,
        ["Description"] = description,
    };

    private static FeeLine ToLine(Content fee)
    {
        var read = new EntryReader(fee, SchoolTypes.FeeScheduleLine);
        return new FeeLine(read.RequiredText("Code"), read.RequiredText("Name"), read.RequiredPesos("Amount"));
    }

    private static AssessmentOutcome Refused(string problem) => new([], [], [], [], [], [problem], false);

    private static string Day(DateOnly day) => day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
}
