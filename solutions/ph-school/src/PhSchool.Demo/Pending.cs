using PhSchool.Rules;
using PhSchool.Rules.Ledger;
using PhSchool.Rules.Model;

namespace PhSchool.Demo;

/// <summary>
/// Stand-ins for the voucher, form and grade rules until <c>PhSchool.Rules</c> has them.
/// No grading here: <see cref="TermGrade"/> says "not decided" and nothing else may guess.
/// </summary>
internal static class Pending
{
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
                .. state.Vouchers.Select(v => new VoucherRow(v.Id, v.LearnerId, Say.FullName(Find(state, v.LearnerId)), v.ReferenceNo, v.Amount.ToString(), Credited(state, v.LearnerId).ToString(), flagged.Contains(v.LearnerId)))
                    .OrderBy(v => v.Name, StringComparer.Ordinal),
            ],
            [.. findings.OrderBy(f => f.Level)],
            state.Vouchers.Aggregate(Centavos.Zero, (sum, v) => sum + v.Amount).ToString());
    }

    public static Change SetVoucher(DemoState state, string voucherId, string referenceNo, string amountText)
    {
        if (Say.Pesos(amountText, out Centavos amount) is { } problem)
        {
            return Change.Refused(new FieldError("amount", problem));
        }

        VoucherRecord voucher = state.Vouchers.First(v => v.Id == voucherId) with { ReferenceNo = referenceNo.Trim(), Amount = amount };
        return Change.Done(
            state with { Vouchers = [.. state.Vouchers.Select(v => v.Id == voucherId ? voucher : v)] },
            $"{Say.FullName(Find(state, voucher.LearnerId))}: voucher record saved. The list was checked again.",
            voucher.LearnerId);
    }

    public static FormSlot[] Forms(DemoState state)
    {
        ClassRow[] rows = [.. ClassSheets.Build(state).Rows];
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

    private static Centavos Credited(DemoState state, string learnerId) => Accounts.Statement(state, learnerId).Totals.SubsidyCredits;

    private static Learner Find(DemoState state, string learnerId) => state.Learners.First(l => l.Id == learnerId);
}
