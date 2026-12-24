using FluentAssertions;
using PhSchool.Rules.Vouchers;
using Xunit;

namespace PhSchool.Rules.Tests.Vouchers;

public class CleanSchoolTests
{
    [Fact]
    public void A_clean_school_of_300_has_no_errors_and_no_warnings()
    {
        TestSchool school = TestSchool.Clean();

        school.Learners.Should().HaveCountGreaterThanOrEqualTo(300);
        school.Lines.Should().HaveCountGreaterThan(200);
        school.Problems().Select(f => f.Code + " " + f.Message).Should().BeEmpty();
    }

    [Fact]
    public void A_clean_school_checked_with_the_starting_table_has_no_errors_and_no_warnings()
    {
        TestSchool school = TestSchool.Clean();
        school.Programmes.Clear();
        school.Programmes.AddRange(VoucherProgrammeTable.For2027());

        school.Problems().Select(f => f.Code + " " + f.Message).Should().BeEmpty();
    }
}
