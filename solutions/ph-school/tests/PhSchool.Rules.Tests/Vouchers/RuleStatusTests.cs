using FluentAssertions;
using PhSchool.Rules.Model;
using PhSchool.Rules.Vouchers;
using Xunit;

namespace PhSchool.Rules.Tests.Vouchers;

/// <summary>How far each finding may go depends on how well its rule is known.</summary>
public class RuleStatusTests
{
    private static readonly RuleStatus[] NotOfficial = [RuleStatus.Assumption, RuleStatus.SecondarySource];

    [Fact]
    public void A_rule_that_is_not_official_never_gives_an_error_and_says_so()
    {
        List<string> capped = [];
        foreach (RuleStatus status in NotOfficial)
        {
            foreach (PlantedMistake mistake in PlantedMistakes.All)
            {
                TestSchool school = TestSchool.Clean();
                for (int i = 0; i < school.Programmes.Count; i++)
                {
                    school.Programmes[i] = WithStatus(school.Programmes[i], status);
                }

                mistake.Plant(school, new Random(3));
                VoucherFinding finding = school.Problems().Should().ContainSingle("{0} with {1}", mistake.Name, status).Subject;

                finding.Code.Should().Be(mistake.Code);
                if (finding.Rule?.Status == status)
                {
                    finding.Severity.Should().Be(FindingSeverity.Warning, mistake.Name);
                    finding.Evidence.Should().ContainAny("is an assumption that nobody has confirmed", "comes from a secondary source");
                    capped.Add(finding.Code);
                }
                else
                {
                    finding.Severity.Should().Be(mistake.Severity, mistake.Name);
                }
            }
        }

        capped.Distinct().Should().Contain(
        [
            VoucherCodes.EnrolledLate, VoucherCodes.LeftEarly, VoucherCodes.AttendanceStops, VoucherCodes.GrantEnded, VoucherCodes.GradeNotCovered,
            VoucherCodes.TwoProgrammes, VoucherCodes.Repeater, VoucherCodes.AmountNotPublished, VoucherCodes.LrnMissing,
        ]);
    }

    [Fact]
    public void With_the_starting_table_every_error_rests_on_the_law_or_on_the_schools_own_records()
    {
        List<VoucherFinding> errors = [];
        foreach (PlantedMistake mistake in PlantedMistakes.All)
        {
            TestSchool school = StartingTable();
            mistake.Plant(school, new Random(4));
            errors.AddRange(VoucherCheck.Run(school.ToRecords()).Where(f => f.Severity == FindingSeverity.Error));
        }

        errors.Should().HaveCountGreaterThan(10);
        errors.Should().OnlyContain(f => f.Rule == null || f.Rule.Status == RuleStatus.OfficialText);
        errors.Select(f => f.Rule).Should().Contain(Ra12327.FalseClaims).And.Contain(Ra12327.StartAndContinuing);
    }

    [Fact]
    public void An_unknown_cut_off_is_said_once_per_programme_and_names_the_bills_it_matters_for()
    {
        TestSchool school = StartingTable();
        string left = school.PlainBilled(TestSchool.Esc)[3];
        school.EditEnrolment(left, e => e with { Status = EnrolmentStatus.Dropped, LeftOn = new DateOnly(2027, 8, 2) });
        TestSchool.Remove(school.Attendance, a => a.LearnerId == left && a.Month.Month > 8);

        school.Problems().Should().BeEmpty();
        VoucherFinding info = VoucherCheck.Run(school.ToRecords())
            .Should().ContainSingle(f => f.Code == VoucherCodes.RuleUnknown && f.Problem.Contains("billing cut-off of programme esc")).Subject;
        info.Records.Should().Contain(new RecordRef(RecordKind.BillingLine, "line-esc-" + left));
        info.Records.Should().NotContain(new RecordRef(RecordKind.BillingLine, "line-esc-" + school.PlainBilled(TestSchool.Esc)[4]));
    }

    [Fact]
    public void A_repeater_under_an_unread_rule_is_listed_and_not_judged()
    {
        TestSchool school = StartingTable();
        PlantedMistakes.All.Single(m => m.Code == VoucherCodes.Repeater).Plant(school, new Random(1));

        school.Problems().Should().BeEmpty();
        VoucherCheck.Run(school.ToRecords()).Should().ContainSingle(f => f.Code == VoucherCodes.RuleUnknown && f.Problem.Contains("repeat a grade"));
    }

    [Fact]
    public void What_the_school_has_not_supplied_is_listed_and_not_guessed()
    {
        TestSchool school = TestSchool.Clean();
        VoucherRecords bare = school.ToRecords() with
        {
            Attendance = null, Charges = null, SubsidyCredits = null, Documents = null, BillingSummary = null, Slots = null, TransferRecords = null, Receivables = null,
        };

        IReadOnlyList<VoucherFinding> findings = VoucherCheck.Run(bare);

        findings.Should().NotContain(f => f.Severity != FindingSeverity.Info);
        findings.Where(f => f.Code == VoucherCodes.InputMissing).Should().HaveCount(8);
    }

    [Fact]
    public void Programme_rules_nobody_confirmed_are_listed_even_when_nothing_is_wrong()
    {
        IReadOnlyList<VoucherFinding> findings = VoucherCheck.Run(StartingTable().ToRecords());

        findings.Where(f => f.Code == VoucherCodes.RulesUnconfirmed).Should().HaveCount(3);
        findings.Should().ContainSingle(f => f.Code == VoucherCodes.FundsToConfirm);
    }

    [Fact]
    public void The_starting_table_has_no_amount_or_cut_off_and_marks_the_rest()
    {
        IReadOnlyList<VoucherProgramme> table = VoucherProgrammeTable.For2027();

        table.Should().HaveCount(3);
        table.Should().OnlyContain(p => !p.CutOffs.IsKnown && !p.PublishedAmounts.IsKnown && !p.InstalmentsPerYear.IsKnown);
        table.Should().OnlyContain(p => p.Grades.Source.Status == RuleStatus.Assumption && p.UsesSlots.Source.Status == RuleStatus.Assumption);
        table.Single(p => p.Id == VoucherProgrammeTable.ElementaryVoucher).FirstSchoolYear.Source.Should().Be(Ra12327.StartAndContinuing);
    }

    [Theory]
    [InlineData("2027-11-05", "Payment is due by 2027-11-05.")]
    [InlineData("2027-11-06", "is 1 day(s) late.")]
    public void An_unpaid_bill_shows_its_age_against_the_60_days_in_the_law(string asOf, string expected)
    {
        TestSchool school = StartingTable();
        VoucherRecords records = school.ToRecords() with
        {
            AsOf = DateOnly.Parse(asOf),
            Receivables =
            [
                new BillingReceivable("bill-esc", TestSchool.Esc, new DateOnly(2027, 9, 6), null),
                new BillingReceivable("bill-paid", TestSchool.Esc, new DateOnly(2027, 6, 6), new DateOnly(2027, 7, 1)),
            ],
        };

        VoucherFinding info = VoucherCheck.Run(records).Should().ContainSingle(f => f.Code == VoucherCodes.AwaitingPayment).Subject;

        info.Severity.Should().Be(FindingSeverity.Info);
        info.Evidence.Should().EndWith(expected);
        info.Rule.Should().Be(Ra12327.PaymentPeriod);
    }

    [Fact]
    public void Claims_the_law_punishes_come_before_other_errors()
    {
        TestSchool school = TestSchool.Clean();
        foreach (string name in new[] { "billed too much", "enrolment missing" })
        {
            PlantedMistakes.All.Single(m => m.Name == name).Plant(school, new Random(1));
        }

        school.Problems().Select(f => f.Code).Should().Equal(VoucherCodes.NoEnrolment, VoucherCodes.AmountDiffers);
    }

    private static TestSchool StartingTable()
    {
        TestSchool school = TestSchool.Clean();
        school.Programmes.Clear();
        school.Programmes.AddRange(VoucherProgrammeTable.For2027());
        return school;
    }

    private static VoucherProgramme WithStatus(VoucherProgramme p, RuleStatus status)
    {
        RuleSource source = new("Something read elsewhere", null, null, status);
        return p with
        {
            Grades = PolicyValue<IReadOnlyList<GradeLevel>>.Known(p.Grades.Value, source),
            CutOffs = PolicyValue<IReadOnlyList<BillingCutOff>>.Known(p.CutOffs.Value, source),
            PublishedAmounts = PolicyValue<IReadOnlyList<PublishedAmount>>.Known(p.PublishedAmounts.Value, source),
            InstalmentsPerYear = PolicyValue<int>.Known(p.InstalmentsPerYear.Value, source),
            MayNotCombineWith = PolicyValue<IReadOnlyList<string>>.Known(p.MayNotCombineWith.Value, source),
            RepeaterMayContinue = PolicyValue<bool>.Known(p.RepeaterMayContinue.Value, source),
            TransfereeMayContinue = PolicyValue<bool>.Known(p.TransfereeMayContinue.Value, source),
            LrnRequired = PolicyValue<bool>.Known(p.LrnRequired.Value, source),
            UsesSlots = PolicyValue<bool>.Known(p.UsesSlots.Value, source),
            Ceiling = PolicyValue<SubsidyCeiling>.Known(p.Ceiling.Value, source),
        };
    }
}
