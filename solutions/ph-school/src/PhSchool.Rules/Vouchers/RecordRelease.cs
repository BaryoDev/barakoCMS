namespace PhSchool.Rules.Vouchers;

public enum WithholdingAnswer
{
    No,

    /// <summary>No rule for this has been read, so the system neither allows nor refuses it.</summary>
    NotDecided,
}

public sealed record WithholdingDecision(WithholdingAnswer Answer, string Reason, RuleSource Rule);

/// <summary>May a school record, such as a report card or a transfer credential, be withheld for an unpaid amount?</summary>
public static class RecordRelease
{
    public static WithholdingDecision MayWithhold(Centavos unpaidByFamily, Centavos unpaidByGovernment)
    {
        if (unpaidByFamily > Centavos.Zero)
        {
            return new WithholdingDecision(
                WithholdingAnswer.NotDecided,
                "The family owes part of this account. The rule for a family's unpaid balance has not been read. "
                + "An unpaid government subsidy is never a reason to withhold.",
                new RuleSource("No official text read yet", null, null, RuleStatus.Assumption));
        }

        return new WithholdingDecision(
            WithholdingAnswer.No,
            unpaidByGovernment > Centavos.Zero
                ? "Only a government subsidy is unpaid. A late or partial government payment never blocks a learner's record."
                : "Nothing is unpaid.",
            Ra12327.NoWithholding);
    }
}
