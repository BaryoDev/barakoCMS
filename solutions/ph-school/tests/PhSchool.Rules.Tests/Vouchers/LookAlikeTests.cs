using FluentAssertions;
using PhSchool.Rules.Model;
using PhSchool.Rules.Vouchers;
using Xunit;

namespace PhSchool.Rules.Tests.Vouchers;

public class LookAlikeTests
{
    private static readonly Learner Child = new("x", null, "Halimbawa", "Bituin Tala", "Kunwari", null, Sex.Female, new DateOnly(2014, 3, 9));

    public static TheoryData<string, string, string?> SameChildMaybe => new()
    {
        { "Halimbava", "Bituin Tala", "Kunwari" },
        { "Halimbaw", "Bituin Tala", "Kunwari" },
        { "Hailmbawa", "Bituin Tala", "K." },
        { "Halimbawa", "Bituin", "Kunwari" },
        { "Halimbawa", "Tala", null },
        { "Lipunan", "Bituin Tala", "Kunwari" },
        { "Lipunan", "Bituin Tala", "Halimbawa" },
        { "Kunwari", "Bituin Tala", null },
    };

    public static TheoryData<string, string, string?, string> TwoChildren => new()
    {
        { "Halimbawa", "Ligaya", "Kunwari", "a twin" },
        { "Halimbawa", "Bituin Ligaya", "Kunwari", "a twin with one name in common" },
        { "Lipunan", "Ligaya", "Hulma", "born on the same day" },
        { "Lipunan", "Bituin Tala", "Hulma", "born on the same day with the same first names" },
        { "Lipunan", "Ligaya", "Kunwari", "born on the same day with the same middle name" },
        { "Halimbava", "Bituin Tala", "Hulma", "a close surname and another mother" },
    };

    [Theory]
    [MemberData(nameof(SameChildMaybe))]
    public void Records_that_are_almost_one_child_are_asked_about(string last, string first, string? middle)
    {
        VoucherFinding finding = Findings(last, first, middle).Should().ContainSingle().Subject;

        finding.Code.Should().Be(VoucherCodes.MaybeSameChild);
        finding.Severity.Should().Be(FindingSeverity.Warning);
        finding.Problem.Should().EndWith("the same child?");
        finding.Message.Should().NotContainAny("Halimba", "Bituin", "Tala", "Kunwari", "2014");
    }

    [Theory]
    [MemberData(nameof(TwoChildren))]
    public void Twins_and_children_who_share_a_birthday_are_not(string last, string first, string? middle, string who) =>
        Findings(last, first, middle).Should().BeEmpty(who);

    [Theory]
    [InlineData("Halimbawa", "Bituin Tale", "Kunwari")]
    [InlineData("Lipunan", "Bituin Tala", null)]
    public void What_twins_or_strangers_can_have_too_is_only_a_note(string last, string first, string? middle) =>
        Findings(last, first, middle).Should().ContainSingle().Which.Severity.Should().Be(FindingSeverity.Info);

    [Fact]
    public void Another_birth_date_is_another_child_and_so_is_another_sex_with_another_first_name()
    {
        Findings("Halimbava", "Bituin Tala", "Kunwari", l => l with { BirthDate = l.BirthDate.AddDays(2) }).Should().BeEmpty();
        Findings("Halimbawa", "Bituin Tale", "Kunwari", l => l with { Sex = Sex.Male }).Should().BeEmpty("they may be twins");
    }

    [Theory]
    [InlineData("Jr.", "Sr.")]
    [InlineData("II", "III")]
    public void Another_suffix_is_another_child(string one, string two) =>
        Findings("Halimbava", "Bituin Tala", "Kunwari", l => l with { NameExtension = two }, one).Should().BeEmpty();

    [Fact]
    public void One_surname_and_another_mother_is_another_child() =>
        Findings("Halimbawa", "Bituin", "Hulma").Should().BeEmpty();

    [Fact]
    public void A_question_does_not_hide_that_the_summary_leaves_one_of_them_out()
    {
        TestSchool school = TestSchool.Clean(60);
        string id = school.PlainBilled(TestSchool.Esc)[0];
        List<BillingSummaryLine> before = [.. school.Summary];
        PlantedMistakes.AddLookAlike(school, id, l => l with { LastName = l.LastName + "h" });
        school.Summary.Clear();
        school.Summary.AddRange(before);

        school.Problems().Select(f => f.Code).Should().BeEquivalentTo(VoucherCodes.MaybeSameChild, VoucherCodes.SummaryDiffers);
    }

    private static List<VoucherFinding> Findings(string last, string first, string? middle, Func<Learner, Learner>? change = null, string? suffix = null)
    {
        TestSchool school = TestSchool.Clean(60);
        string id = school.PlainBilled(TestSchool.Esc)[0];
        TestSchool.Edit(school.Learners, l => l.Id == id, l => Child with { Id = id, Lrn = l.Lrn, NameExtension = suffix });
        PlantedMistakes.AddLookAlike(school, id, l => (change ?? (x => x))(l with { LastName = last, FirstName = first, MiddleName = middle }));
        return [.. VoucherCheck.Run(school.ToRecords()).Where(f => f.Severity != FindingSeverity.Info || f.Code == VoucherCodes.MaybeSameChild)];
    }
}
