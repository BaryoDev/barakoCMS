using FluentAssertions;
using PhSchool.Rules.Grading;
using Xunit;
using static PhSchool.Rules.Tests.Grading.GradingSamples;

namespace PhSchool.Rules.Tests.Grading;

public class KeyStageOneTests
{
    [Fact]
    public void Kindergarten_and_the_grades_use_their_own_codes()
    {
        Policy(0).Descriptive!.Ratings.Value.Select(rating => rating.Code).Should().Equal("CO", "DV", "BG");
        Policy(1).Descriptive!.Ratings.Value.Select(rating => rating.Code).Should().Equal("A", "B", "C", "D", "E");
        Policy(0).Descriptive!.RatedBy.Value.Should().Be(RatedBy.DevelopmentalDomain);
        KeyStageOne.Problems(Policy(0), new DescriptiveRecord("Invented domain", ["CO", null, "BG"])).Should().BeEmpty();
        KeyStageOne.Problems(Policy(0), new DescriptiveRecord("Invented domain", ["A"])).Should().ContainSingle();
        KeyStageOne.Problems(Policy(1), new DescriptiveRecord("Filipino", ["85"])).Should().ContainSingle();
        KeyStageOne.Problems(Policy(1), new DescriptiveRecord("Filipino", ["A", "A", "A", "A"])).Should().ContainSingle();
    }

    [Fact]
    public void A_numeric_equivalent_is_a_range_and_says_where_it_came_from()
    {
        NumericEquivalent equivalent = KeyStageOne.EquivalentOf(Policy(2), "c").Value;

        equivalent.Range.Should().Be(new GradeRange(75, 79));
        equivalent.MustSay.Should().Contain("original basis").And.Contain("descriptive");
        KeyStageOne.EquivalentOf(Policy(0), "CO").State.Should().Be(AnswerState.Refused);
        KeyStageOne.EquivalentOf(Policy(3), "C").State.Should().Be(AnswerState.Refused, "Grade 3 still has numbers");
    }
}
