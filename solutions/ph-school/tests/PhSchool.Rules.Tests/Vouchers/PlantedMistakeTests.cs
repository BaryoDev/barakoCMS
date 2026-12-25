using System.Globalization;
using FluentAssertions;
using PhSchool.Rules.Vouchers;
using Xunit;

namespace PhSchool.Rules.Tests.Vouchers;

/// <summary>
/// Puts known mistakes in the clean school. These find bugs in the check. They are not a measure of how many
/// real mistakes it finds.
/// </summary>
public class PlantedMistakeTests
{
    public static TheoryData<string> Names => [.. PlantedMistakes.All.Select(m => m.Name)];

    public static TheoryData<string> NamesOutsideTheSummary => [.. PlantedMistakes.All.Where(m => m.Code != VoucherCodes.SummaryDiffers).Select(m => m.Name)];

    [Theory]
    [MemberData(nameof(Names))]
    public void A_planted_mistake_is_found_once_and_nothing_else_is(string name)
    {
        PlantedMistake mistake = PlantedMistakes.All.Single(m => m.Name == name);
        for (int seed = 0; seed < 12; seed++)
        {
            TestSchool school = TestSchool.Clean();
            string id = mistake.Plant(school, new Random(seed));

            List<VoucherFinding> problems = school.Problems();

            problems.Select(f => $"{f.Code} {f.Severity}").Should().Equal([$"{mistake.Code} {mistake.Severity}"], "seed {0}, record {1}: {2}", seed, id, Messages(problems));
            problems[0].Records.Select(r => r.Id).Should().Contain(id);
        }
    }

    [Theory]
    [MemberData(nameof(NamesOutsideTheSummary))]
    public void A_summary_made_after_the_mistake_adds_no_second_finding(string name)
    {
        PlantedMistake mistake = PlantedMistakes.All.Single(m => m.Name == name);

        for (int seed = 0; seed < 4; seed++)
        {
            TestSchool school = TestSchool.Clean();
            mistake.Plant(school, new Random(seed));
            school.Summarise();

            List<VoucherFinding> problems = school.Problems();

            problems.Select(f => f.Code).Should().Equal([mistake.Code], "seed {0}: {1}", seed, Messages(problems));
        }
    }

    [Fact]
    public void Making_a_wrong_summary_again_from_the_lines_settles_it()
    {
        List<PlantedMistake> wrongSummaries = [.. PlantedMistakes.All.Where(m => m.Code == VoucherCodes.SummaryDiffers)];

        wrongSummaries.Should().HaveCount(2);
        foreach (PlantedMistake mistake in wrongSummaries)
        {
            TestSchool school = TestSchool.Clean();
            mistake.Plant(school, new Random(1));
            school.Problems().Should().ContainSingle();

            school.Summarise();
            school.Problems().Should().BeEmpty();
        }
    }

    [Fact]
    public void Several_mistakes_on_different_learners_are_each_found_once()
    {
        for (int seed = 0; seed < 100; seed++)
        {
            Random random = new(seed);
            TestSchool school = TestSchool.Clean();
            List<PlantedMistake> planted = [.. PlantedMistakes.All.OrderBy(_ => random.Next()).DistinctBy(m => m.Code).Take(8)];
            List<string> ids = [.. planted.Select(m => m.Plant(school, random))];

            List<VoucherFinding> problems = school.Problems();

            problems.Select(f => f.Code).Should().BeEquivalentTo(planted.Select(m => m.Code), "seed {0}, planted {1}: {2}", seed, string.Join(", ", planted.Zip(ids).Select(p => $"{p.First.Name} ({p.Second})")), Messages(problems));
            foreach ((PlantedMistake mistake, string id) in planted.Zip(ids))
            {
                problems.Single(f => f.Code == mistake.Code).Records.Select(r => r.Id).Should().Contain(id);
            }
        }
    }

    [Fact]
    public void The_order_of_the_input_does_not_change_the_answer()
    {
        for (int seed = 0; seed < 25; seed++)
        {
            Random random = new(seed);
            TestSchool school = TestSchool.Clean();
            foreach (PlantedMistake mistake in PlantedMistakes.All.Concat(PlantedMistakes.All.Where(m => !m.Name.StartsWith("ghost") && m.Name != "billed before the programme began" && m.Name != "credit out of nowhere")).OrderBy(_ => random.Next()).Take(30))
            {
                mistake.Plant(school, random);
            }

            List<string> expected = Lines(school.ToRecords());

            expected.Should().HaveCountGreaterThan(20);
            Lines(Shuffled(school.ToRecords(), random)).Should().Equal(expected);
        }
    }

    [Theory]
    [MemberData(nameof(Names))]
    public void The_order_of_the_input_does_not_change_one_finding(string name)
    {
        TestSchool school = TestSchool.Clean();
        PlantedMistakes.All.Single(m => m.Name == name).Plant(school, new Random(5));
        List<string> expected = Lines(school.ToRecords());

        expected.Should().NotBeEmpty();
        Lines(Shuffled(school.ToRecords(), new Random(6))).Should().Equal(expected);
        Lines(Shuffled(school.ToRecords(), new Random(7))).Should().Equal(expected);
    }

    [Fact]
    public void No_finding_holds_a_name_a_birth_date_or_an_LRN()
    {
        foreach (PlantedMistake mistake in PlantedMistakes.All)
        {
            TestSchool school = TestSchool.Clean();
            string id = mistake.Plant(school, new Random(1));
            IReadOnlyList<VoucherFinding> findings = VoucherCheck.Run(school.ToRecords());
            string text = string.Join('\n', findings.Select(f => f.Message));

            findings.Should().NotBeEmpty();
            text.Should().NotContainAny(school.Learners.SelectMany(l => new[]
            {
                l.LastName, l.BirthDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            }), "{0} on {1}", mistake.Name, id);
            text.Should().NotContainAny("9999", "Halimbawa", "Subok", "Kunwari", "CERT-", "000000000000");
        }
    }

    [Theory]
    [MemberData(nameof(Names))]
    public void A_finding_says_what_what_evidence_and_what_to_do_without_long_dashes(string name)
    {
        TestSchool school = TestSchool.Clean();
        PlantedMistakes.All.Single(m => m.Name == name).Plant(school, new Random(2));

        VoucherFinding finding = school.Problems().Should().ContainSingle().Subject;

        foreach (string part in new[] { finding.Problem, finding.Evidence, finding.Action })
        {
            part.Should().MatchRegex(part == finding.Problem && finding.Code == VoucherCodes.MaybeSameChild ? "[?]$" : "[.]$").And.NotContain("  ").And.NotContainAny("\u2013", "\u2014");
        }
    }

    private static VoucherRecords Shuffled(VoucherRecords records, Random random) =>
        records with
        {
            Programmes = Shuffle(records.Programmes, random),
            Learners = Shuffle(records.Learners, random),
            Enrolments = Shuffle(records.Enrolments, random),
            Grants = Shuffle(records.Grants, random),
            BillingLines = Shuffle(records.BillingLines, random),
            Attendance = Shuffle(records.Attendance!, random),
            Charges = Shuffle(records.Charges!, random),
            SubsidyCredits = Shuffle(records.SubsidyCredits!, random),
            Documents = Shuffle(records.Documents!, random),
            BillingSummary = Shuffle(records.BillingSummary!, random),
            Slots = Shuffle(records.Slots!, random),
            TransferRecords = Shuffle(records.TransferRecords!, random),
            Receivables = Shuffle(records.Receivables!, random),
            SubsidyPayments = Shuffle(records.SubsidyPayments!, random),
        };

    private static List<T> Shuffle<T>(IEnumerable<T> items, Random random) => [.. items.OrderBy(_ => random.Next())];

    private static List<string> Lines(VoucherRecords records) =>
        [.. VoucherCheck.Run(records).Select(f => $"{f.Severity} {f.Code} {string.Join(',', f.Records)} {f.Message}")];

    internal static string Messages(IEnumerable<VoucherFinding> problems) => string.Join(" | ", problems.Select(p => p.Code + ": " + p.Message)).Replace("{", "(").Replace("}", ")");
}
