namespace PhSchool.Rules.Vouchers;

/// <summary>Says out loud what was not checked, so a short list of findings is not mistaken for a clean school.</summary>
internal sealed class ReadinessChecks(VoucherIndex index, FindingLog log)
{
    public void InputsNotSupplied()
    {
        VoucherRecords records = index.Records;
        (object? Input, string Name, string Effect)[] inputs =
        [
            (records.Attendance is { Count: > 0 } ? records.Attendance : null, "Attendance", "Whether billed learners attended was not checked."),
            (records.Charges, "Tuition charges", "Whether the subsidy is more than the learner was charged was not checked."),
            (records.SubsidyCredits, "Subsidy credits", "Whether the subsidy reached the learners' accounts was not checked."),
            (records.Documents, "The list of documents on file", "Missing papers were not checked."),
            (records.BillingSummary, "The billing summary by grade", "The lines were not compared with the summary."),
            (records.Slots, "The slot allotment", "Whether there are more grantees than slots was not checked."),
            (records.TransferRecords, "Transfer records from other schools", "Whether another school billed the same learner was not checked."),
            (records.Receivables, "Unpaid billings", "How long the school has waited for payment was not checked."),
        ];
        foreach ((_, string name, string effect) in inputs.Where(i => i.Input is null))
        {
            log.Add(VoucherCodes.InputMissing, FindingSeverity.Info, [], $"{name} for {index.Year} has not been supplied.", effect, "Add it and check again.");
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

    public void WaitingForPayment()
    {
        foreach (BillingReceivable billing in (index.Records.Receivables ?? []).Where(r => r.PaidOn is null).OrderBy(r => r.BillingId, StringComparer.Ordinal))
        {
            PolicyValue<int>? days = index.Programmes.GetValueOrDefault(billing.ProgrammeId)?.DaysToPay;
            if (billing.DocumentsCompleteOn is not { } complete || index.Records.AsOf is not { } today)
            {
                log.Add(
                    VoucherCodes.AwaitingPayment,
                    FindingSeverity.Info,
                    [Ref.Billing(billing.BillingId)],
                    $"Billing {billing.BillingId} is unpaid and its age cannot be told.",
                    billing.DocumentsCompleteOn is null ? "The day its documents were complete is not recorded." : "The day of this check was not given.",
                    "Enter the date. The government's time to pay runs from complete documents.",
                    days?.Source);
                continue;
            }

            int age = today.DayNumber - complete.DayNumber;
            string evidence = (age < 0
                    ? $"Its documents are recorded as complete on {Text.Day(complete)}, which is after the day of this check, {Text.Day(today)}. "
                    : $"Its documents were complete on {Text.Day(complete)}, {age} day(s) ago. ")
                + (days is { IsKnown: true } ? Due(complete, age, days.Value) : "How long the government has to pay is not known.");
            log.Add(
                VoucherCodes.AwaitingPayment,
                FindingSeverity.Info,
                [Ref.Billing(billing.BillingId)],
                $"Billing {billing.BillingId} under {billing.ProgrammeId} is not paid yet.",
                evidence,
                "Follow it up with the programme office. The wait never blocks a learner's enrolment, exams or records.",
                days?.Source);
        }
    }

    private static string Due(DateOnly complete, int age, int days) =>
        age > days
            ? $"Payment was due by {Text.Day(complete.AddDays(days))} and is {age - days} day(s) late."
            : $"Payment is due by {Text.Day(complete.AddDays(days))}.";
}
