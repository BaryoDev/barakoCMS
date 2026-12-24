using FluentAssertions;
using PhSchool.Rules.Vouchers;
using Xunit;

namespace PhSchool.Rules.Tests.Vouchers;

public class RecordReleaseTests
{
    private static readonly Centavos Some = Centavos.FromPesos(9_000m);

    [Fact]
    public void An_unpaid_government_subsidy_never_blocks_a_school_record()
    {
        WithholdingDecision decision = RecordRelease.MayWithhold(unpaidByFamily: Centavos.Zero, unpaidByGovernment: Some);

        decision.Answer.Should().Be(WithholdingAnswer.No);
        decision.Rule.Should().Be(Ra12327.NoWithholding);
        decision.Rule.Status.Should().Be(RuleStatus.OfficialText);
    }

    [Fact]
    public void A_family_balance_is_not_decided_because_that_rule_was_not_read()
    {
        RecordRelease.MayWithhold(unpaidByFamily: Some, unpaidByGovernment: Some).Answer.Should().Be(WithholdingAnswer.NotDecided);
        RecordRelease.MayWithhold(unpaidByFamily: Some, unpaidByGovernment: Centavos.Zero).Answer.Should().Be(WithholdingAnswer.NotDecided);
    }

    [Fact]
    public void An_account_with_nothing_unpaid_or_an_advance_blocks_nothing()
    {
        RecordRelease.MayWithhold(Centavos.Zero, Centavos.Zero).Answer.Should().Be(WithholdingAnswer.No);
        RecordRelease.MayWithhold(-Some, Centavos.Zero).Answer.Should().Be(WithholdingAnswer.No);
    }
}
