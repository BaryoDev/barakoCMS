using System.Globalization;
using barakoCMS.Core.Interfaces;
using barakoCMS.Models;
using barakoCMS.Modules;
using Marten;
using Microsoft.AspNetCore.Http;
using PhSchool.Module.ContentTypes;
using PhSchool.Module.Features.Ledger;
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
    IReadOnlyList<string> Problems, bool Forbidden);

/// <summary>
/// Assesses a grade level inside the batch it is resolved in. It goes on past a learner it cannot assess,
/// so the answer names every one of them, and the endpoint then stores nothing.
/// </summary>
internal sealed class GradeLevelAssessment(
    IDocumentSession session, SchoolEntries entries, LedgerPoster poster, IContentTransitioner transitioner)
{
    // No discount is given here, so neither choice is ever used.
    private static readonly AssessmentPolicy NoDiscounts = new(CentavoRounding.HalfUp, PercentageBase.FullAmount);

    private const string CameBack =
        "This learner was charged on an earlier enrolment of this school year and came back. How much of that still counts is for the school to decide, " +
        "so nothing was charged. Post the charge on this enrolment by hand, then charge the fees again.";

    private readonly List<string> _problems = [];
    private readonly List<EnrolmentNotDone> _notDone = [];
    private bool _forbidden;

    public async Task<AssessmentOutcome> RunAsync(HttpContext http, Request req, CancellationToken ct)
    {
        await session.BeginTransactionAsync(ct);
        await session.QueryAsync<int>(
            "select 1 from pg_advisory_xact_lock(hashtextextended(?, 0))", ct, $"phschool:assess:{session.TenantId}:{req.SchoolYear}:{req.GradeLevel}");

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
            .Where(e => e.GradeLevel.Value == req.GradeLevel && e.Status is EnrolmentStatus.Applied or EnrolmentStatus.Assessed or EnrolmentStatus.Enrolled)
            // Every run takes the learners' locks in this order, so two runs never wait on each other.
            .OrderBy(e => e.LearnerId, StringComparer.Ordinal)
            .ThenBy(e => e.Id, StringComparer.Ordinal)
            .ToLookup(e => req.LeaveOut.Contains(Guid.Parse(e.Id)));
        var assessed = new List<AssessedEnrolment>();
        foreach (var enrolment in wanted[false])
        {
            if (await AssessAsync(http, enrolment, fees, plan, req.On, ct) is { } done)
            {
                assessed.Add(done);
            }
        }

        var touched = assessed.ToLookup(a => a.Moved || a.Instalments > 0 || a.Charged > 0 || a.Subsidised > 0);
        return new AssessmentOutcome(
            [.. touched[true]], [.. touched[false].Select(a => a.EnrolmentId)], [.. wanted[true].Select(e => Guid.Parse(e.Id))], _notDone,
            _problems, _forbidden);
    }

    private async Task<AssessedEnrolment?> AssessAsync(
        HttpContext http, Enrolment enrolment, List<Content> fees, PaymentPlan? plan, DateOnly on, CancellationToken ct)
    {
        var id = Guid.Parse(enrolment.Id);
        var already = _problems.Count;
        var ledger = (await entries.LedgerOfAsync(Guid.Parse(enrolment.LearnerId), ct)).Where(p => p.Entry.SchoolYear == enrolment.SchoolYear).ToList();
        if (ChargedOnlyBefore(id, ledger))
        {
            _notDone.Add(new EnrolmentNotDone(id, Guid.Parse(enrolment.LearnerId), CameBack));
            return null;
        }

        var charged = await ChargeAsync(http, enrolment, fees, ledger, on, ct);
        var subsidised = await CreditGrantsAsync(http, enrolment, ledger, on, ct);
        var instalments = plan is null || _problems.Count > already ? 0 : await SetDueDatesAsync(http, enrolment, plan, ct);
        var moves = enrolment.Status == EnrolmentStatus.Applied && _problems.Count == already;
        if (moves)
        {
            await MoveAsync(http, id, on, ct);
        }

        return new AssessedEnrolment(id, Guid.Parse(enrolment.LearnerId), charged.Pesos, subsidised.Pesos, instalments, moves);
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
        HttpContext http, Enrolment enrolment, List<Content> fees, List<PostedEntry> ledger, DateOnly on, CancellationToken ct)
    {
        var feeByCode = fees.ToDictionary(f => new EntryReader(f, SchoolTypes.FeeScheduleLine).RequiredText("Code"));
        var schedule = new FeeSchedule("schedule", enrolment.SchoolYear, enrolment.GradeLevel, [.. fees.Select(ToLine)]);
        var assessment = Assessments.Assess(enrolment, schedule, [], NoDiscounts);
        if (assessment.Value is null)
        {
            _problems.AddRange(assessment.Problems.Select(p => About(enrolment, p.Message)));
            return Centavos.Zero;
        }

        var reference = $"SY{enrolment.SchoolYear.StartYear}-G{enrolment.GradeLevel.Value}";
        var feeOf = feeByCode.ToDictionary(f => $"{reference}/{f.Key}", f => f.Value.Id);
        var total = Centavos.Zero;
        foreach (var charge in assessment.Value.ToEntries(reference, on).Where(e => ledger.All(p => p.Fee != feeOf[e.Reference])))
        {
            var data = Entry(enrolment, "charge", charge.Amount, on, charge.Reference, charge.Description);
            data["Fee"] = feeOf[charge.Reference].ToString();
            total += await TakeAsync(enrolment, poster.PostAsync(http, data, ct)) ? charge.Amount : Centavos.Zero;
        }

        return total;
    }

    /// <summary>Puts each active grant on the account once, so the family is not asked to pay what a programme will.</summary>
    private async Task<Centavos> CreditGrantsAsync(HttpContext http, Enrolment enrolment, List<PostedEntry> ledger, DateOnly on, CancellationToken ct)
    {
        var total = Centavos.Zero;
        var held = await entries.PointingAtAsync(SchoolTypes.SubsidyGrant, "Enrolment", Guid.Parse(enrolment.Id), SchoolEntries.MostPerLearner, ct);
        foreach (var grant in held.Select(g => VoucherMapper.ToGrant(g, enrolment)).Where(g => g.Status == GrantStatus.Active && g.Amount > Centavos.Zero))
        {
            if (ledger.Any(p => p.Entry.Kind == LedgerEntryKind.SubsidyCredit && VoucherMapper.ProgrammeId(p.Entry.SubsidyCode!) == grant.ProgrammeId))
            {
                continue;
            }

            var data = Entry(enrolment, "subsidy", grant.Amount, on, $"SY{enrolment.SchoolYear.StartYear}-GRANT-{grant.Id[..8]}", $"Subsidy {grant.ProgrammeId}");
            data["Program"] = grant.ProgrammeId;
            data["Grant"] = grant.Id;
            total += await TakeAsync(enrolment, poster.PostAsync(http, data, ct)) ? grant.Amount : Centavos.Zero;
        }

        return total;
    }

    /// <summary>
    /// Splits what the family owes for the year, unless it has due dates already. A fee added later falls
    /// due on its own date, and the instalments a family was told stay as they were.
    /// </summary>
    private async Task<int> SetDueDatesAsync(HttpContext http, Enrolment enrolment, PaymentPlan plan, CancellationToken ct)
    {
        var learner = Guid.Parse(enrolment.LearnerId);
        var ofYear = (await entries.EnrolmentsOfAsync(learner, ct)).Where(e => e.SchoolYear == enrolment.SchoolYear).ToList();
        if (await entries.InstalmentPlanAsync(ofYear, ct) is not null)
        {
            return 0;
        }

        var ledger = await entries.LedgerOfAsync(learner, ct);
        var built = Statements.Build(ledger.Select(p => p.Entry), enrolment.LearnerId, enrolment.SchoolYear, DateOnly.MaxValue);
        if (built.Value is not { } statement)
        {
            _problems.AddRange(built.Problems.Where(p => p.Blocks).Select(p => About(enrolment, p.Message)));
            return 0;
        }

        var owed = statement.Totals.Charges - statement.Totals.Discounts - statement.Totals.SubsidyCredits;
        if (owed < Centavos.Zero)
        {
            _problems.Add(About(enrolment, "The subsidy and discounts come to more than the fees."));
            return 0;
        }

        var made = 0;
        foreach (var instalment in plan.For(owed))
        {
            var data = new Dictionary<string, object>
            {
                ["Enrolment"] = enrolment.Id, ["Number"] = instalment.Number, ["DueOn"] = Day(instalment.DueDate), ["Amount"] = instalment.Amount.Pesos,
            };
            made += await TakeAsync(enrolment, poster.PlanAsync(http, data, ct)) ? 1 : 0;
        }

        return made;
    }

    /// <summary>The capability to assess a grade level is the leave to take this one step. A cashier takes no other.</summary>
    private async Task MoveAsync(HttpContext http, Guid id, DateOnly on, CancellationToken ct)
    {
        http.User.TryGetUserId(out var userId);
        var entry = (await session.LoadAsync<Content>(id, ct))!;
        var move = EnrolmentMoves.Find(EnrolmentStatus.Applied, EnrolmentStatus.Assessed)!;
        var options = new ContentTransitionOptions { Data = new Dictionary<string, object> { [move.DateField!] = Day(on) }, SkipPermissionChecks = true };
        var result = await transitioner.TransitionAsync(entry, move.Name, ContentTransitionActor.ForUser(userId), options, ct);
        if (!result.Succeeded)
        {
            _problems.AddRange(result.Errors.Select(e => $"Enrolment {id}: {e}"));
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

    private async Task<bool> TakeAsync(Enrolment enrolment, Task<PostResult> posting)
    {
        var result = await posting;
        _forbidden |= result.Status == 403;
        _problems.AddRange(result.Errors.Select(e => About(enrolment, e)));
        return result.Entry is not null;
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

    private static AssessmentOutcome Refused(string problem) => new([], [], [], [], [problem], false);

    private static string About(Enrolment enrolment, string problem) => $"Enrolment {enrolment.Id}: {problem}";

    private static string Day(DateOnly day) => day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
}
