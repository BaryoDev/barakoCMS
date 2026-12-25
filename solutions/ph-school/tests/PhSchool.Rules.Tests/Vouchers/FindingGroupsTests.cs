using System.Text.RegularExpressions;
using FluentAssertions;
using PhSchool.Rules.Tests.Grading;
using PhSchool.Rules.Vouchers;
using Xunit;

namespace PhSchool.Rules.Tests.Vouchers;

/// <summary>The staff screen and the trial page keep a list each, and a finding in none of its groups ends under "Other".</summary>
public partial class FindingGroupsTests
{
    [Fact]
    public void Every_finding_has_a_group_and_the_trial_page_has_the_groups_of_the_staff_screen()
    {
        List<string> codes = [.. typeof(VoucherCodes).GetFields().Select(f => (string)f.GetRawConstantValue()!)];
        codes.Should().HaveCountGreaterThan(80);

        List<string> staff = Groups("src/PhSchool.Office/wwwroot/js/screens/findings.js");
        List<string> trial = Groups("src/PhSchool.Demo/VoucherGroups.cs");

        staff.Should().HaveCount(8);
        trial.Should().Equal(staff);
        staff.SelectMany(g => g.Split(' ')).Select(c => $"VCH-{c}").Should().OnlyHaveUniqueItems().And.Contain(codes);
    }

    private static List<string> Groups(string file) =>
        [.. ListOfCodes().Matches(File.ReadAllText(Path.Combine(GradingDocsTests.SolutionFolder(), file))).Select(m => m.Groups[1].Value)];

    [GeneratedRegex("""["']([A-Z]+(?:-[A-Z]+)*(?: [A-Z]+(?:-[A-Z]+)*){2,})["']""")]
    private static partial Regex ListOfCodes();
}
