using FluentAssertions;
using PhSchool.Rules.Model;
using Xunit;

namespace PhSchool.Rules.Tests.Model;

public class PersonNamesTests
{
    [Theory]
    [InlineData("  Bakya  ", "Bakya")]
    [InlineData("dela \u00A0 Kutsara", "dela Kutsara")]
    [InlineData("Pen\u0303a", "Pe\u00F1a")]
    [InlineData("PEN\u0303A", "PE\u00D1A")]
    [InlineData("Jose\u0301", "Jos\u00E9")]
    [InlineData("O'Parol-Banig Jr.", "O'Parol-Banig Jr.")]
    public void A_name_is_trimmed_and_its_marks_are_joined(string typed, string expected)
    {
        CleanName name = PersonNames.Clean(typed);

        name.Problems.Should().BeEmpty();
        string.Equals(name.Value, expected, StringComparison.Ordinal).Should().BeTrue();
    }

    [Theory]
    [InlineData("Ba\tkya", PersonNames.HiddenCharacter)]
    [InlineData("Ba\nkya", PersonNames.HiddenCharacter)]
    [InlineData("Ba\u0000kya", PersonNames.HiddenCharacter)]
    [InlineData("Ba\u200Bkya", PersonNames.HiddenCharacter)]
    [InlineData("Ba\u202Ekya", PersonNames.HiddenCharacter)]
    [InlineData("<b>Bakya", PersonNames.AngleBracket)]
    [InlineData("Bakya>", PersonNames.AngleBracket)]
    public void A_hidden_character_or_an_angle_bracket_is_refused(string typed, string code)
    {
        CleanName name = PersonNames.Clean(typed);

        name.Value.Should().BeNull();
        name.Problems.Should().ContainSingle().Which.Should().Match<NameProblem>(problem => problem.Code == code && problem.Blocks);
        name.Problems[0].Message.Should().NotContain("kya");
    }

    [Fact]
    public void Half_of_a_character_is_refused_and_does_not_break_the_display()
    {
        string broken = "Ba" + (char)0xD800 + "kya";

        PersonNames.Clean(broken).Value.Should().BeNull();
        PersonNames.Display(Named(broken, "Andoy", null)).Should().EndWith(", Andoy");
    }

    [Fact]
    public void A_digit_is_flagged_and_the_name_is_kept()
    {
        CleanName name = PersonNames.Clean("Bakya 3");

        name.Value.Should().Be("Bakya 3");
        name.Problems.Should().ContainSingle().Which.Should().Match<NameProblem>(problem => problem.Code == PersonNames.Digit && !problem.Blocks);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("  ")]
    public void A_blank_is_no_name_and_no_problem(string? typed)
    {
        CleanName name = PersonNames.Clean(typed);

        name.Value.Should().BeNull();
        name.Problems.Should().BeEmpty();
    }

    [Theory]
    [InlineData("Tabo", "T")]
    [InlineData("dela Tabo", "D")]
    [InlineData(" n\u0303ora", "\u00D1")]
    [InlineData("\u00F1ora", "\u00D1")]
    [InlineData("'Tabo", "T")]
    [InlineData("-", null)]
    [InlineData("", null)]
    [InlineData(null, null)]
    public void The_middle_initial_is_the_first_letter(string? middleName, string? expected)
    {
        PersonNames.MiddleInitial(middleName).Should().Be(expected);
    }

    [Theory]
    [InlineData("Tabo", null, "Bakya, Andoy T.")]
    [InlineData(null, null, "Bakya, Andoy")]
    [InlineData("", "", "Bakya, Andoy")]
    [InlineData("Tabo", "Jr.", "Bakya, Andoy Jr. T.")]
    public void A_name_is_shown_last_name_first(string? middleName, string? extension, string expected)
    {
        PersonNames.Display(Named("Bakya", " Andoy ", middleName, extension)).Should().Be(expected);
    }

    private static Learner Named(string last, string first, string? middle, string? extension = null) =>
        new("learner-a", null, last, first, middle, extension, Sex.Male, new DateOnly(2015, 1, 1));
}
