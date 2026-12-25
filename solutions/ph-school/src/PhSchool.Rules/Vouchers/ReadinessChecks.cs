namespace PhSchool.Rules.Vouchers;

/// <summary>Says out loud what was not checked, so a short list of findings is not mistaken for a clean school.</summary>
internal sealed class ReadinessChecks(VoucherIndex index, FindingLog log)
{
    public void OtherSchools()
    {
        if (index.LiveLines.Count > 0)
        {
            log.Add(
                VoucherCodes.OtherSchoolsNotCompared,
                FindingSeverity.Info,
                [],
                "The records of other schools were not compared with these.",
                "A child whom another school also billed shows here only when a transfer record says so.",
                "Ask the school a learner came from, and write the answer on the transfer record.");
        }
    }

    public void InputsNotSupplied()
    {
        VoucherRecords records = index.Records;
        bool hasPaidLines = index.LiveLines.Any(l => l.Status == BillingLineStatus.Paid);
        (object? Input, string Name, string Effect, bool IsMany)[] inputs =
        [
            (records.Attendance is { Count: > 0 } ? records.Attendance : null, "Attendance", "Whether billed learners attended was not checked.", IsMany: false),
            (records.Charges, "Tuition charges", "Whether the subsidy is more than the learner was charged was not checked.", IsMany: true),
            (records.SubsidyCredits, "Subsidy credits", "Whether the subsidy reached the learners' accounts was not checked.", IsMany: true),
            (records.Documents, "The list of documents on file", "Missing papers were not checked.", IsMany: false),
            (records.BillingSummary, "The billing summary by grade", "The lines were not compared with the summary.", IsMany: false),
            (records.Slots, "The slot allotment", "Whether there are more grantees than slots was not checked.", IsMany: false),
            (records.TransferRecords, "Transfer records from other schools", "Whether another school billed the same learner was not checked.", IsMany: true),
            (records.SubsidyPayments is null && hasPaidLines ? null : true, "Payments of the programmes on the accounts", "What the accounts show was not compared with what was billed.", IsMany: true),
            (records.Receivables, "Unpaid billings", "How long the school has waited for payment was not checked.", IsMany: true),
        ];
        foreach ((_, string name, string effect, bool isMany) in inputs.Where(i => i.Input is null))
        {
            log.Add(VoucherCodes.InputMissing, FindingSeverity.Info, [], $"{name} for {index.Year} {(isMany ? "have" : "has")} not been supplied.", effect, $"Add {(isMany ? "them" : "it")} and check again.");
        }
    }

    public void ProgrammeRules()
    {
        foreach (string id in index.LiveLines.Select(l => l.ProgrammeId).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal))
        {
            if (!index.Programmes.TryGetValue(id, out VoucherProgramme? programme))
            {
                log.Add(
                    VoucherCodes.RuleUnknown,
                    FindingSeverity.Info,
                    [Ref.Programme(id)],
                    $"No rules are entered for programme {id} in {index.Year}.",
                    "Only the checks that compare the school's own records were made.",
                    "Add the programme to the table, or correct the programme on the lines.");
                continue;
            }

            NoteUnknownRules(programme);
            NoteUnconfirmedRules(programme);
            if (programme.FundingCondition is { } condition)
            {
                log.Add(
                    VoucherCodes.FundsToConfirm,
                    FindingSeverity.Info,
                    [Ref.Programme(id)],
                    $"The money for programme {id} depends on a condition nobody here can check.",
                    condition,
                    "Keep the notice that confirms it with the billing.");
            }
        }
    }

    private void NoteUnknownRules(VoucherProgramme programme)
    {
        (PolicyValue Rule, string Label)[] always =
        [
            (programme.Grades, "list of grades"),
            (programme.PublishedAmounts, "list of amounts"),
            (programme.RequiredDocuments, "list of required documents"),
            (programme.LrnRequired, "rule that an LRN is needed"),
        ];
        foreach ((PolicyValue rule, string label) in always.Where(r => !r.Rule.IsKnown))
        {
            log.Undecided(programme.Id, rule, label, []);
        }

        bool hasSlots = index.Records.Slots?.Any(s => s.ProgrammeId == programme.Id && s.SchoolYear == index.Year) ?? true;
        if (!programme.UsesSlots.IsKnown && !hasSlots)
        {
            log.Undecided(programme.Id, programme.UsesSlots, "rule on slots", []);
        }
    }

    private void NoteUnconfirmedRules(VoucherProgramme programme)
    {
        (PolicyValue Rule, string Label)[] rules =
        [
            (programme.FirstSchoolYear, "first school year"),
            (programme.Grades, "grades"),
            (programme.CutOffs, "billing cut-off"),
            (programme.PublishedAmounts, "amounts"),
            (programme.InstalmentsPerYear, "instalments"),
            (programme.RequiredDocuments, "required documents"),
            (programme.MayNotCombineWith, "programmes that exclude each other"),
            (programme.RepeaterMayContinue, "repeaters"),
            (programme.TransfereeMayContinue, "transferees"),
            (programme.LrnRequired, "LRN needed"),
            (programme.UsesSlots, "slots"),
            (programme.Ceiling, "what the subsidy may cover"),
            (programme.DaysToPay, "days to pay"),
            (index.Records.Settings.LrnDigits, "LRN length"),
            (index.Records.Settings.DaysToBill, "days to make a bill"),
            (index.Records.Settings.LearnerAges, "ages a learner can have"),
        ];
        List<string> unconfirmed = [.. rules.Where(r => r.Rule.IsKnown && !r.Rule.MaySupportAnError).Select(r => r.Label)];
        if (unconfirmed.Count > 0)
        {
            log.Add(
                VoucherCodes.RulesUnconfirmed,
                FindingSeverity.Info,
                [Ref.Programme(programme.Id)],
                $"Some rules used for programme {programme.Id} have not been confirmed.",
                $"They are: {string.Join(", ", unconfirmed)}. Whatever rests on them is reported as a Warning at most, and a mistake they would show could be missed.",
                "Replace them with the official values when you have them.");
        }
    }

    /// <summary>How long each bill waited or still waits. The government's delay is no mistake of the school, so it is a note.</summary>
    public void WaitingForPayment()
    {
        ILookup<string, BillingLineStatus> states = index.AllLiveLines.ToLookup(l => l.BillingId, l => l.Status, StringComparer.Ordinal);
        foreach (BillingReceivable bill in (index.Records.Receivables ?? []).OrderBy(r => r.BillingId, StringComparer.Ordinal))
        {
            List<BillingLineStatus> lines = [.. states[bill.BillingId]];
            if (bill.PaidOn is { } paid)
            {
                ReportPaidLate(bill, paid);
                ReportNoBillDay(bill, lines);
            }
            else if (lines.Count > 0 && lines.All(l => l == BillingLineStatus.Paid))
            {
                ReportNoBillDay(bill, lines);
                AddWaiting(
                    bill,
                    $"Every line of bill {bill.BillingId} is marked paid, and the bill has no day of payment.",
                    "Whether it was paid in time cannot be told.",
                    "Enter the day the bill was paid.");
            }
            else if (lines.Count == 0 || lines.Any(l => l != BillingLineStatus.Draft))
            {
                ReportUnpaid(bill);
            }
        }
    }

    private void ReportUnpaid(BillingReceivable bill)
    {
        PolicyValue<int>? days = DaysToPay(bill);
        if (bill.DocumentsCompleteOn is not { } complete || index.Records.AsOf is not { } today)
        {
            AddWaiting(
                bill,
                $"Bill {bill.BillingId} is unpaid and its age cannot be told.",
                bill.DocumentsCompleteOn is null ? "The day its documents were complete is not recorded." : "The day of this check was not given.",
                "Enter the date. The government's time to pay runs from complete documents.");
            return;
        }

        int age = today.DayNumber - complete.DayNumber;
        string evidence = (age < 0
                ? $"Its documents are recorded as complete on {Text.Day(complete)}, which is after the day of this check, {Text.Day(today)}. "
                : $"Its documents were complete on {Text.Day(complete)}, {Text.Count(age, "day")} ago. ")
            + (days is { IsKnown: true } ? Due(complete, age, days.Value) : "How long the government has to pay is not known.");
        AddWaiting(
            bill,
            $"Bill {bill.BillingId} under {bill.ProgrammeId} is not paid yet.",
            evidence,
            "Follow it up with the programme office. The wait never blocks a learner's enrolment, exams or records.");
    }

    private void ReportPaidLate(BillingReceivable bill, DateOnly paid)
    {
        if (DaysToPay(bill) is not { IsKnown: true } days || bill.DocumentsCompleteOn is not { } complete || paid <= complete.AddDays(days.Value))
        {
            return;
        }

        DateOnly due = complete.AddDays(days.Value);
        log.Add(
            VoucherCodes.PaidLate,
            FindingSeverity.Info,
            [Ref.Billing(bill.BillingId)],
            $"Bill {bill.BillingId} was paid late by the programme.",
            $"Its documents were complete on {Text.Day(complete)}, so it was due by {Text.Day(due)}. It was paid on {Text.Day(paid)}, {Text.Count(paid.DayNumber - due.DayNumber, "day")} after that.",
            "The delay is not a mistake of the school. Keep the dates in case the programme office asks, or if the school wants to ask.",
            days.Source);
    }

    private void ReportNoBillDay(BillingReceivable bill, List<BillingLineStatus> lines)
    {
        if (bill.BilledOn is null && lines.Contains(BillingLineStatus.Paid))
        {
            log.Add(
                VoucherCodes.InputMissing,
                FindingSeverity.Info,
                [Ref.Billing(bill.BillingId)],
                $"The day bill {bill.BillingId} was made is not written down.",
                "Whether money came in before the bill was made was not checked.",
                "Enter the date on the bill.");
        }
    }

    private PolicyValue<int>? DaysToPay(BillingReceivable bill) => index.Programmes.GetValueOrDefault(bill.ProgrammeId)?.DaysToPay;

    private void AddWaiting(BillingReceivable bill, string problem, string evidence, string action) =>
        log.Add(VoucherCodes.AwaitingPayment, FindingSeverity.Info, [Ref.Billing(bill.BillingId)], problem, evidence, action, DaysToPay(bill)?.Source);

    private static string Due(DateOnly complete, int age, int days) =>
        age > days
            ? $"Payment was due by {Text.Day(complete.AddDays(days))} and is {Text.Count(age - days, "day")} late."
            : $"Payment is due by {Text.Day(complete.AddDays(days))}.";
}
