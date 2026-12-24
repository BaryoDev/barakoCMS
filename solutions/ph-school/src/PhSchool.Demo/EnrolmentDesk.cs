using PhSchool.Rules;
using PhSchool.Rules.Enrolments;
using PhSchool.Rules.Ledger;
using PhSchool.Rules.Model;

namespace PhSchool.Demo;

/// <summary>One press of the button takes the enrolment through every step the rules ask for.</summary>
internal static class EnrolmentDesk
{
    public static Change Enrol(DemoState state, EnrolmentDraft draft)
    {
        string? lrn = Say.Blank(draft.Lrn);
        Enrolment? waiting = state.Enrolments.FirstOrDefault(e =>
            e.Status == EnrolmentStatus.Applied && lrn is not null && state.Learners.Any(l => l.Id == e.LearnerId && l.Lrn == lrn));
        CleanName lastName = PersonNames.Clean(draft.LastName), firstName = PersonNames.Clean(draft.FirstName), middleName = PersonNames.Clean(draft.MiddleName);
        List<FieldError> errors = CheckForm(state, draft, lrn, waiting?.LearnerId, out DateOnly born);
        errors.InsertRange(0, [.. NameErrors("lastName", lastName, "Type the last name."), .. NameErrors("firstName", firstName, "Type the first name."), .. NameErrors("middleName", middleName, null)]);
        if (errors.Count > 0)
        {
            return Change.Refused([.. errors]);
        }

        string id = waiting?.LearnerId ?? $"learner-{state.Learners.Count + 1}";
        Learner learner = new(id, lrn, lastName.Value!, firstName.Value!, middleName.Value, null, draft.Sex!.Value, born);
        Enrolment application = waiting ?? new Enrolment($"enrolment-{state.Enrolments.Count + 1}", id, state.Section.SchoolYear, state.Section.GradeLevel, null, EnrolmentStatus.Applied, null, null);
        var context = new EnrolmentContext(learner, LearnerOrigin.New, state.Policy.Enrolment)
        {
            DocumentsReceived = [.. draft.Documents],
            OtherEnrolments = [.. state.Enrolments],
            Section = state.Section,
            SectionCapacity = state.SectionCapacity,
        };

        LedgerResult<Assessment> assessment = Assessments.Assess(application, state.Policy.Fees, Discounts(state.Policy, draft.HasSibling), state.Policy.Assessment);
        EnrolmentDecision applied = EnrolmentRules.CheckApplication(application, context);
        EnrolmentContext assessedContext = context with { HasAssessment = assessment.Value is not null };
        EnrolmentDecision assessed = Next(applied, EnrolmentStatus.Assessed, state.Today, assessedContext);
        EnrolmentDecision enrolled = Next(assessed, EnrolmentStatus.Enrolled, state.Today, assessedContext);
        if (enrolled.Enrolment is null || assessment.Value is null)
        {
            return Change.Refused([.. enrolled.Problems.Where(p => p.Blocks).Select(p => new FieldError(FieldOf(p.Code), p.Message)),
                .. assessment.Problems.Select(p => new FieldError("enrol", p.Message))]);
        }

        IEnumerable<string> flags = new[] { lastName, firstName, middleName }.SelectMany(n => n.Problems).Select(p => p.Message)
            .Concat(enrolled.Problems.Select(p => p.Message)).Distinct();
        return Save(state, draft, learner, enrolled.Enrolment, assessment.Value, string.Concat(flags.Select(flag => $" {flag}")));
    }

    public static Change SetLrn(DemoState state, string learnerId, string lrn)
    {
        string? value = Say.Blank(lrn);
        if (LrnProblem(state, value, learnerId) is { } problem)
        {
            return Change.Refused(new FieldError("lrn", problem));
        }

        Learner learner = state.Learners.First(l => l.Id == learnerId) with { Lrn = value };
        return Change.Done(
            state with
            {
                Learners = [.. state.Learners.Select(l => l.Id == learnerId ? learner : l)],
                VoucherBook = state.VoucherBook with { Lines = [.. state.VoucherBook.Lines.Select(l => l.LearnerId == learnerId ? l with { Lrn = value } : l)] },
            },
            value is null ? $"{PersonNames.Display(learner)} still has no LRN." : $"{PersonNames.Display(learner)}: LRN saved.",
            learnerId);
    }

    public static IReadOnlyList<string> ToFollow(DemoState state, Enrolment enrolment)
    {
        IReadOnlyList<string> received = state.Files.First(f => f.LearnerId == enrolment.LearnerId).Documents;
        return [.. state.Policy.Enrolment.Documents
            .Where(d => d.AppliesTo(enrolment.GradeLevel, LearnerOrigin.New) && !received.Contains(d.Code))
            .Select(d => d.Name)];
    }

    private static EnrolmentDecision Next(EnrolmentDecision before, EnrolmentStatus to, DateOnly on, EnrolmentContext context) =>
        before.Enrolment is null ? before : EnrolmentRules.Take(before.Enrolment, new EnrolmentStep(to, on), context);

    private static Change Save(DemoState state, EnrolmentDraft draft, Learner learner, Enrolment enrolment, Assessment assessment, string flags)
    {
        List<LedgerEntry> entries = [.. assessment.ToEntries($"SOA-{learner.Id}", state.Today)];
        VoucherBook vouchers = state.VoucherBook;
        if (draft.HasVoucher)
        {
            entries.Add(VoucherCredit(learner.Id, state.Section.SchoolYear, state.Today, state.Policy.VoucherAmount));
            vouchers = VoucherDesk.AddGrantee(vouchers, learner, state.Section, state.Policy.VoucherAmount);
        }

        DemoState next = state with
        {
            Learners = [.. state.Learners.Where(l => l.Id != learner.Id), learner],
            Enrolments = [.. state.Enrolments.Where(e => e.LearnerId != learner.Id), enrolment],
            Files = [.. state.Files.Where(f => f.LearnerId != learner.Id), new LearnerFile(learner.Id, draft.Plan, draft.Documents)],
            Ledger = [.. state.Ledger, .. entries],
            VoucherBook = vouchers,
        };
        return Change.Done(next, $"{PersonNames.Display(learner)} is enrolled. Fees after discount: {assessment.Net}.{(draft.HasVoucher ? " The voucher is on the draft bill." : "")}{flags}", learner.Id);
    }

    public static LedgerEntry VoucherCredit(string learnerId, SchoolYear year, DateOnly date, Centavos amount) =>
        new($"VCH-{learnerId}", learnerId, year, date, $"VCH-{learnerId}", LedgerEntryKind.SubsidyCredit, amount, "Voucher") { SubsidyCode = Accounts.VoucherCode };

    public static IReadOnlyList<DiscountRule> Discounts(SchoolPolicy policy, bool hasSibling) =>
        hasSibling ? [DiscountRule.Percentage("SIBLING", "Sibling discount", policy.SiblingDiscountPercent, "TUITION")] : [];

    private static string FieldOf(string code) => code switch
    {
        EnrolmentCodes.LrnFormat => "lrn",
        EnrolmentCodes.BirthDateAfterCutOff => "birthDate",
        _ => "enrol",
    };

    private static IEnumerable<FieldError> NameErrors(string field, CleanName name, string? whenBlank)
    {
        string? problem = name.Problems.FirstOrDefault(p => p.Blocks)?.Message ?? (name.Value is null ? whenBlank : null);
        return problem is null ? [] : [new FieldError(field, problem)];
    }

    private static List<FieldError> CheckForm(DemoState state, EnrolmentDraft draft, string? lrn, string? waitingId, out DateOnly born)
    {
        List<FieldError> errors = [];
        if (!Say.TryDate(draft.BirthDate, out born))
        {
            errors.Add(new FieldError("birthDate", "Choose the birth date."));
        }

        if (draft.Sex is null)
        {
            errors.Add(new FieldError("sex", "Choose male or female."));
        }

        if (LrnProblem(state, lrn, waitingId) is { } problem)
        {
            errors.Add(new FieldError("lrn", problem));
        }

        return errors;
    }

    private static string? LrnProblem(DemoState state, string? lrn, string? ownerId)
    {
        if (lrn is null)
        {
            return null;
        }

        if (!Lrn.HasValidFormat(lrn))
        {
            return $"An LRN is exactly {Lrn.Length} digits. Leave it blank if there is none yet.";
        }

        Learner? owner = state.Learners.FirstOrDefault(l => l.Lrn == lrn && l.Id != ownerId);
        return owner is null ? null : $"This LRN already belongs to {PersonNames.Display(owner)}.";
    }
}
