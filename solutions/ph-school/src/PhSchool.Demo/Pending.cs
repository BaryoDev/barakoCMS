using System.Globalization;
using PhSchool.Rules;
using PhSchool.Rules.Model;

namespace PhSchool.Demo;

/// <summary>
/// Stand-ins for the ledger, enrolment, forms and voucher rules until <c>PhSchool.Rules</c> has them.
/// No grading here: <see cref="TermGrade"/> says "not decided" and nothing else may guess.
/// </summary>
internal static class Pending
{
    private const int LrnLength = 12;

    public static ClassSheet ClassSheet(DemoState state)
    {
        List<ClassRow> rows = [.. ClassList(state).Select(x => Row(state, x.Learner, x.Enrolment))];
        ClassDay? today = state.Days.FirstOrDefault(d => d.Date == state.Today);
        Centavos total = rows.Aggregate(Centavos.Zero, (sum, r) => sum + Balance(state, r.LearnerId));
        List<Applicant> applicants =
        [
            .. state.Enrolments.Where(e => e.Status == EnrolmentStatus.Applied)
                .Select(e => new Applicant(e.LearnerId, FullName(Find(state, e.LearnerId)))),
        ];
        return new ClassSheet(
            rows,
            rows.Count,
            total.ToString(),
            rows.Count(r => r.Overdue is not null),
            today is not null && (today.NoClassReason is not null || rows.All(r => today.Marks.ContainsKey(r.LearnerId))),
            applicants);
    }

    public static Change Enrol(DemoState state, EnrolmentDraft draft)
    {
        string lrn = draft.Lrn?.Trim() ?? "";
        Learner? applicant = state.Learners.FirstOrDefault(l => lrn.Length > 0 && l.Lrn == lrn && IsApplicant(state, l.Id));
        List<FieldError> errors = CheckEnrolment(state, draft, lrn, applicant?.Id, out DateOnly born);
        if (errors.Count > 0)
        {
            return Change.Refused([.. errors]);
        }

        string id = applicant?.Id ?? $"learner-{state.Learners.Count + 1}";
        Learner learner = new(id, lrn.Length > 0 ? lrn : null, draft.LastName!.Trim(), draft.FirstName!.Trim(), Blank(draft.MiddleName), null, draft.Sex!.Value, born);
        Enrolment enrolment = new($"enrolment-{id}", id, state.Section.SchoolYear, state.Section.GradeLevel, state.Section.Id, EnrolmentStatus.Enrolled, state.Today, null);
        List<LedgerEntry> entries =
        [
            .. state.Fees.Items.Select((fee, n) => new LedgerEntry($"charge-{id}-{n + 1}", id, state.Today, EntryKind.Charge, fee.Name, fee.Amount)),
        ];
        List<VoucherRecord> vouchers = [.. state.Vouchers];
        if (draft.HasVoucher)
        {
            entries.Add(new LedgerEntry($"credit-{id}", id, state.Today, EntryKind.Credit, "Voucher", state.Fees.VoucherAmount));
            vouchers.Add(new VoucherRecord($"voucher-{id}", id, "", state.Fees.VoucherAmount));
        }

        DemoState next = state with
        {
            Learners = [.. state.Learners.Where(l => l.Id != id), learner],
            Enrolments = [.. state.Enrolments.Where(e => e.LearnerId != id), enrolment],
            Plans = [.. state.Plans.Where(p => p.LearnerId != id), new PlanChoice(id, draft.Plan)],
            Ledger = [.. state.Ledger, .. entries],
            Vouchers = vouchers,
        };
        return Change.Done(next, $"Enrolled {FullName(learner)} in {state.Section.GradeLevel} {state.Section.Name}. Fees charged: {Sum(entries, EntryKind.Charge)}.", id);
    }

    public static Change SetLrn(DemoState state, string learnerId, string lrn)
    {
        string value = lrn.Trim();
        if (LrnProblem(state, value, learnerId) is { } problem)
        {
            return Change.Refused(new FieldError("lrn", problem));
        }

        Learner learner = Find(state, learnerId) with { Lrn = value.Length > 0 ? value : null };
        return Change.Done(
            state with { Learners = [.. state.Learners.Select(l => l.Id == learnerId ? learner : l)] },
            value.Length > 0 ? $"Saved the LRN of {FullName(learner)}." : $"Cleared the LRN of {FullName(learner)}.",
            learnerId);
    }

    public static Statement Statement(DemoState state, string learnerId)
    {
        LedgerEntry[] entries = [.. state.Ledger.Where(e => e.LearnerId == learnerId).OrderBy(e => e.Date)];
        PaymentPlan plan = state.Plans.First(p => p.LearnerId == learnerId).Plan;
        Centavos running = Centavos.Zero;
        List<StatementLine> lines = [];
        foreach (LedgerEntry entry in entries)
        {
            running += Signed(entry);
            lines.Add(new StatementLine(entry.Id, entry.Date, entry.Kind, entry.Detail, entry.Amount.ToString(), running.ToString(), entry.VoidReason));
        }

        List<(DateOnly Due, Centavos Amount, Centavos Paid)> instalments = Instalments(state, learnerId, plan);
        Centavos overdue = Overdue(state, instalments);
        var next = instalments.FirstOrDefault(i => i.Paid < i.Amount);
        Centavos suggested = overdue > Centavos.Zero ? overdue : next.Amount - next.Paid;
        return new Statement(
            FullName(Find(state, learnerId)),
            plan,
            lines,
            [.. instalments.Select(i => new InstalmentLine(i.Due, i.Amount.ToString(), i.Paid.ToString(), (i.Amount - i.Paid).ToString(), Status(state, i.Due, i.Amount, i.Paid)))],
            Sum(entries, EntryKind.Charge).ToString(),
            Sum(entries, EntryKind.Credit).ToString(),
            Sum(entries, EntryKind.Payment).ToString(),
            running.ToString(),
            overdue > Centavos.Zero ? overdue.ToString() : null,
            suggested > Centavos.Zero ? suggested.ToString() : null,
            Describe(state.Fees.Source),
            entries.Any(e => e.Kind == EntryKind.Credit) ? Describe(state.Fees.VoucherSource) : null);
    }

    public static Change Pay(DemoState state, PaymentDraft draft)
    {
        if (Pesos(draft.Amount, out Centavos amount) is { } problem)
        {
            return Change.Refused(new FieldError("amount", problem));
        }

        Centavos balance = Balance(state, draft.LearnerId);
        if (amount > balance)
        {
            return Change.Refused(new FieldError("amount", $"That is more than the balance of {balance}. Enter {balance} or less."));
        }

        LedgerEntry payment = new($"payment-{state.Ledger.Count + 1}", draft.LearnerId, state.Today, EntryKind.Payment, Blank(draft.Method) ?? "Cash", amount);
        DemoState next = state with { Ledger = [.. state.Ledger, payment] };
        return Change.Done(next, $"Posted {amount} from {FullName(Find(state, draft.LearnerId))}. Balance is now {balance - amount}.", draft.LearnerId);
    }

    public static Change VoidPayment(DemoState state, string entryId, string reason)
    {
        if (string.IsNullOrWhiteSpace(reason))
        {
            return Change.Refused(new FieldError("reason", "Write why this payment is being voided."));
        }

        LedgerEntry entry = state.Ledger.First(e => e.Id == entryId && e.Kind == EntryKind.Payment);
        DemoState next = state with { Ledger = [.. state.Ledger.Select(e => e.Id == entryId ? e with { VoidReason = reason.Trim() } : e)] };
        return Change.Done(next, $"Voided the payment of {entry.Amount}. It stays on the statement with your reason.", entry.LearnerId);
    }

    public static ScoreCheck CheckScore(string text, string highestText)
    {
        string value = text.Trim();
        decimal highest = decimal.Parse(highestText, CultureInfo.InvariantCulture);
        if (value.Length == 0)
        {
            return new ScoreCheck(true, null, null);
        }

        if (!decimal.TryParse(value, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out decimal score))
        {
            return new ScoreCheck(false, null, "Type a number, or leave it blank if there is no score yet.");
        }

        return score > highest
            ? new ScoreCheck(false, null, $"The highest possible score is {highest.ToString("0.##", CultureInfo.InvariantCulture)}.")
            : new ScoreCheck(true, score, null);
    }

    public static NotDecided TermGrade() => new(
        "Not computed yet",
        "The grade rules are added last, so they can be tested against official examples nobody here has seen.");

    public static VoucherReport CheckVouchers(DemoState state)
    {
        List<Finding> findings = [];
        foreach (var same in state.Vouchers.Where(v => v.ReferenceNo.Length > 0).GroupBy(v => v.ReferenceNo).Where(g => g.Count() > 1))
        {
            findings.Add(new Finding(FindingLevel.MustFix, $"Reference number {same.Key} is on {same.Count()} learners.", "Check the paper certificates. Correct the one that was typed wrong.", [.. same.Select(v => v.LearnerId)]));
        }

        foreach (VoucherRecord voucher in state.Vouchers)
        {
            Learner learner = Find(state, voucher.LearnerId);
            Centavos credited = Credited(state, voucher.LearnerId);
            if (credited != voucher.Amount)
            {
                findings.Add(new Finding(FindingLevel.MustFix, $"The voucher record says {voucher.Amount}, but the statement of account shows {credited}.", "Make the two amounts the same.", [learner.Id]));
            }

            if (voucher.ReferenceNo.Length == 0)
            {
                findings.Add(new Finding(FindingLevel.MustFix, "No reference number yet.", "Type the number from the certificate.", [learner.Id]));
            }

            if (learner.Lrn is null)
            {
                findings.Add(new Finding(FindingLevel.Check, "No LRN yet.", "Add it on the Learners page once it is issued.", [learner.Id]));
            }
        }

        HashSet<string> flagged = [.. findings.SelectMany(f => f.LearnerIds)];
        return new VoucherReport(
            [
                .. state.Vouchers.Select(v => new VoucherRow(v.Id, v.LearnerId, FullName(Find(state, v.LearnerId)), v.ReferenceNo, v.Amount.ToString(), Credited(state, v.LearnerId).ToString(), flagged.Contains(v.LearnerId)))
                    .OrderBy(v => v.Name, StringComparer.Ordinal),
            ],
            [.. findings.OrderBy(f => f.Level)],
            state.Vouchers.Aggregate(Centavos.Zero, (sum, v) => sum + v.Amount).ToString());
    }

    public static Change SetVoucher(DemoState state, string voucherId, string referenceNo, string amountText)
    {
        if (Pesos(amountText, out Centavos amount) is { } problem)
        {
            return Change.Refused(new FieldError("amount", problem));
        }

        VoucherRecord voucher = state.Vouchers.First(v => v.Id == voucherId) with { ReferenceNo = referenceNo.Trim(), Amount = amount };
        return Change.Done(
            state with { Vouchers = [.. state.Vouchers.Select(v => v.Id == voucherId ? voucher : v)] },
            $"Saved the voucher record of {FullName(Find(state, voucher.LearnerId))}, and checked the list again.",
            voucher.LearnerId);
    }

    public static FormSlot[] Forms(DemoState state)
    {
        ClassRow[] rows = [.. ClassSheet(state).Rows];
        int noLrn = rows.Count(r => r.Lrn is null);
        string[] classList = [$"{rows.Length} learners with name, sex and birth date"];
        string[] lrnGap = noLrn > 0 ? [$"LRN of {noLrn} learner{(noLrn == 1 ? "" : "s")}"] : [];
        int daysTaken = state.Days.Count(d => d.Marks.Count > 0);
        string[] days = [$"{daysTaken} days of attendance"];
        string grades = "Grades, until the grade rules are in";
        return
        [
            new("SF1", "School register", classList, [.. lrnGap, "Address, parents and guardian"]),
            new("SF2", "Daily attendance report", [.. classList, .. days], lrnGap),
            new("SF3", "Books issued and returned", classList, [.. lrnGap, "List of books given out"]),
            new("SF4", "Monthly learner movement and attendance", days, ["The other sections of the school"]),
            new("SF5", "Report on promotion", classList, [.. lrnGap, grades]),
            new("SF6", "Summary of the report on promotion", [], [grades, "The other sections of the school"]),
            new("SF7", "School personnel list", [], ["Teachers and their loads"]),
            new("SF8", "Health and nutrition report", classList, [.. lrnGap, "Height and weight"]),
            new("SF9", "Report card", [.. classList, .. days], [.. lrnGap, grades]),
            new("SF10", "Permanent academic record", classList, [.. lrnGap, grades, "Records from earlier schools"]),
        ];
    }

    /// <summary>Moves the practice date and opens an untaken attendance day for each weekday passed.</summary>
    public static Change MoveToday(DemoState state, string date)
    {
        DateOnly first = state.Days[0].Date;
        DateOnly last = state.Fees.MonthlyDueDates[^1].AddDays(31);
        if (!DateOnly.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out DateOnly today) || today < first || today > last)
        {
            return Change.Refused(new FieldError("today", $"Choose a day from {Day(first)} to {Day(last)}."));
        }

        List<ClassDay> days = [.. state.Days];
        for (DateOnly day = days[^1].Date.AddDays(1); day <= today; day = day.AddDays(1))
        {
            if (day.DayOfWeek is not (DayOfWeek.Saturday or DayOfWeek.Sunday))
            {
                days.Add(new ClassDay(day, new Dictionary<string, Mark>()));
            }
        }

        return Change.Done(state with { Today = today, Days = days }, $"The practice date is now {Day(today)}.");
    }

    private static string Day(DateOnly date) => date.ToString("d MMMM yyyy", CultureInfo.InvariantCulture);

    private static List<FieldError> CheckEnrolment(DemoState state, EnrolmentDraft draft, string lrn, string? applicantId, out DateOnly born)
    {
        List<FieldError> errors = [];
        if (string.IsNullOrWhiteSpace(draft.LastName))
        {
            errors.Add(new FieldError("lastName", "Type the last name."));
        }

        if (string.IsNullOrWhiteSpace(draft.FirstName))
        {
            errors.Add(new FieldError("firstName", "Type the first name."));
        }

        if (draft.Sex is null)
        {
            errors.Add(new FieldError("sex", "Choose male or female."));
        }

        if (!DateOnly.TryParseExact(draft.BirthDate, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out born))
        {
            errors.Add(new FieldError("birthDate", "Choose the birth date."));
        }
        else if (born >= state.Today)
        {
            errors.Add(new FieldError("birthDate", "The birth date must be in the past."));
        }

        if (LrnProblem(state, lrn, applicantId) is { } problem)
        {
            errors.Add(new FieldError("lrn", problem));
        }

        return errors;
    }

    private static string? LrnProblem(DemoState state, string lrn, string? ownerId)
    {
        if (lrn.Length == 0)
        {
            return null;
        }

        if (lrn.Length != LrnLength || !lrn.All(char.IsAsciiDigit))
        {
            return "An LRN has 12 digits. Leave it blank if there is none yet.";
        }

        Learner? owner = state.Learners.FirstOrDefault(l => l.Lrn == lrn && l.Id != ownerId);
        return owner is null ? null : $"This LRN already belongs to {FullName(owner)}.";
    }

    private static ClassRow Row(DemoState state, Learner learner, Enrolment enrolment)
    {
        PaymentPlan plan = state.Plans.First(p => p.LearnerId == learner.Id).Plan;
        Centavos overdue = Overdue(state, Instalments(state, learner.Id, plan));
        Mark[] marks = [.. state.Days.Where(d => d.Marks.ContainsKey(learner.Id)).Select(d => d.Marks[learner.Id])];
        int missing = state.Records.Sum(r => Enumerable.Range(0, r.Items.Count).Count(i => IsGiven(r, i) && !HasScore(r, learner.Id, i)));
        return new ClassRow(
            learner.Id,
            FullName(learner),
            learner.Lrn,
            learner.Sex,
            enrolment.Status,
            Balance(state, learner.Id).ToString(),
            overdue > Centavos.Zero ? overdue.ToString() : null,
            marks.Count(m => m == Mark.Absent),
            marks.Count(m => m == Mark.Late),
            missing);
    }

    private static bool IsGiven(ClassRecord record, int item) => record.Scores.Values.Any(s => s[item] is not null);

    private static bool HasScore(ClassRecord record, string learnerId, int item) =>
        record.Scores.TryGetValue(learnerId, out decimal?[]? scores) && scores[item] is not null;

    private static IEnumerable<(Learner Learner, Enrolment Enrolment)> ClassList(DemoState state) =>
        state.Enrolments.Where(e => e.Status == EnrolmentStatus.Enrolled && e.SectionId == state.Section.Id)
            .Select(e => (Learner: Find(state, e.LearnerId), Enrolment: e))
            .OrderBy(x => x.Learner.Sex)
            .ThenBy(x => FullName(x.Learner), StringComparer.OrdinalIgnoreCase);

    private static List<(DateOnly Due, Centavos Amount, Centavos Paid)> Instalments(DemoState state, string learnerId, PaymentPlan plan)
    {
        LedgerEntry[] entries = [.. state.Ledger.Where(e => e.LearnerId == learnerId)];
        DateOnly enrolledOn = state.Enrolments.First(e => e.LearnerId == learnerId).EnrolledOn!.Value;
        Centavos owed = Sum(entries, EntryKind.Charge) - Sum(entries, EntryKind.Credit);
        List<(DateOnly Due, Centavos Amount)> parts = plan == PaymentPlan.Full
            ? [(enrolledOn, owed)]
            : [(enrolledOn, state.Fees.DownPayment), .. Split(owed - state.Fees.DownPayment, state.Fees.MonthlyDueDates)];

        Centavos left = Sum(entries, EntryKind.Payment);
        List<(DateOnly, Centavos, Centavos)> result = [];
        foreach ((DateOnly due, Centavos amount) in parts)
        {
            Centavos paid = left < amount ? left : amount;
            left -= paid;
            result.Add((due, amount, paid));
        }

        return result;
    }

    /// <summary>Whole centavos only. The leftover centavos go to the first instalments, so the parts always add up.</summary>
    private static IEnumerable<(DateOnly Due, Centavos Amount)> Split(Centavos total, IReadOnlyList<DateOnly> dates)
    {
        (long each, long extra) = Math.DivRem(total.Value, dates.Count);
        return dates.Select((due, i) => (due, new Centavos(each + (i < extra ? 1 : 0))));
    }

    private static Centavos Overdue(DemoState state, IEnumerable<(DateOnly Due, Centavos Amount, Centavos Paid)> instalments) =>
        instalments.Where(i => i.Due < state.Today).Aggregate(Centavos.Zero, (sum, i) => sum + i.Amount - i.Paid);

    private static InstalmentStatus Status(DemoState state, DateOnly due, Centavos amount, Centavos paid) =>
        paid == amount ? InstalmentStatus.Paid
        : due < state.Today ? InstalmentStatus.Overdue
        : paid > Centavos.Zero ? InstalmentStatus.PartlyPaid
        : InstalmentStatus.NotYetDue;

    private static string? Pesos(string? text, out Centavos amount)
    {
        amount = Centavos.Zero;
        string value = text?.Trim().TrimStart('₱').Trim() ?? "";
        if (value.Length == 0 || !decimal.TryParse(value, NumberStyles.AllowDecimalPoint | NumberStyles.AllowThousands, CultureInfo.InvariantCulture, out decimal pesos))
        {
            return "Type an amount in pesos, like 1,500.00.";
        }

        if (pesos <= 0 || pesos > 10_000_000m)
        {
            return "Type an amount above zero that a school would really receive.";
        }

        try
        {
            amount = Centavos.FromPesos(pesos);
            return null;
        }
        catch (ArgumentException)
        {
            return "Use at most two decimals. The system never rounds money for you.";
        }
    }

    private static Centavos Credited(DemoState state, string learnerId) => Sum(state.Ledger.Where(e => e.LearnerId == learnerId), EntryKind.Credit);

    private static Centavos Balance(DemoState state, string learnerId) =>
        state.Ledger.Where(e => e.LearnerId == learnerId).Aggregate(Centavos.Zero, (sum, e) => sum + Signed(e));

    private static Centavos Sum(IEnumerable<LedgerEntry> entries, EntryKind kind) =>
        entries.Where(e => e.Kind == kind && e.VoidReason is null).Aggregate(Centavos.Zero, (sum, e) => sum + e.Amount);

    private static Centavos Signed(LedgerEntry entry) =>
        entry.VoidReason is not null ? Centavos.Zero : entry.Kind == EntryKind.Charge ? entry.Amount : -entry.Amount;

    private static bool IsApplicant(DemoState state, string learnerId) =>
        state.Enrolments.Any(e => e.LearnerId == learnerId && e.Status == EnrolmentStatus.Applied);

    private static Learner Find(DemoState state, string learnerId) => state.Learners.First(l => l.Id == learnerId);

    private static string FullName(Learner learner) =>
        $"{learner.LastName}, {learner.FirstName}{(learner.MiddleName is null ? "" : $" {learner.MiddleName[..1]}.")}";

    private static string Describe(RuleSource source) => source.Status switch
    {
        RuleStatus.OfficialText => $"{source.Instrument}. Read in the order itself.",
        RuleStatus.SecondarySource => $"{source.Instrument}. Not yet checked against the order.",
        RuleStatus.SchoolPolicy => $"{source.Instrument}. The school decides this.",
        _ => $"{source.Instrument}. Nobody has confirmed it.",
    };

    private static string? Blank(string? text) => string.IsNullOrWhiteSpace(text) ? null : text.Trim();
}
