using FluentAssertions;
using PhSchool.Rules.Model;
using PhSchool.Rules.Vouchers;
using Xunit;

namespace PhSchool.Rules.Tests.Vouchers;

/// <summary>
/// The proof anybody can run again: many random correct schools give no Error and no Warning, and each kind of mistake
/// is found when it is put in one of them. It shows what the check does with these schools, not with a real one.
/// </summary>
public class RandomSchoolTests(ITestOutputHelper output)
{
    private const int Schools = 500;
    private const int SchoolsForEachMistake = 10;

    public static TheoryData<string> Names => PlantedMistakeTests.Names;

    [Fact]
    public void Random_correct_schools_give_no_error_and_no_warning()
    {
        List<string> alarms = [];
        int billed = 0;
        for (int seed = 0; seed < Schools; seed++)
        {
            TestSchool school = RandomSchool.Make(seed);
            billed += school.Lines.Select(l => l.LearnerId).Distinct().Count();
            alarms.AddRange(school.Problems().Select(f => $"seed {seed}: {f.Severity} {f.Code} {f.Message}"));
        }

        output.WriteLine($"{Schools} schools, {billed} billed learners, {alarms.Count} false alarms");
        billed.Should().BeGreaterThan(Schools * 20);
        alarms.Take(5).Should().BeEmpty("there were {0} in all", alarms.Count);
    }

    [Fact]
    public void The_random_schools_hold_the_cases_that_look_like_mistakes()
    {
        List<TestSchool> schools = [.. Enumerable.Range(0, 60).Select(seed => RandomSchool.Make(seed))];

        schools.SelectMany(s => s.Enrolments).Count(e => e.Status == EnrolmentStatus.Cancelled && e.LeftOn >= TestSchool.CutOff).Should().BeGreaterThan(20);
        schools.SelectMany(s => s.Enrolments).Count(e => e.Id.StartsWith("back-")).Should().BeGreaterThan(20);
        schools.SelectMany(s => s.Enrolments).Count(e => e.EnrolledOn > TestSchool.CutOff).Should().BeGreaterThan(20);
        schools.SelectMany(s => s.Transfers).Should().HaveCountGreaterThan(20);
        schools.SelectMany(s => s.Learners.GroupBy(l => (l.LastName, l.BirthDate))).Count(g => g.Count() > 1).Should().BeGreaterThan(20);
        schools.SelectMany(s => s.Learners.GroupBy(l => l.BirthDate)).Count(g => g.Count() > 1).Should().BeGreaterThan(100);
        schools.SelectMany(s => s.Lines).Select(l => l.Status).Distinct().Should().HaveCount(4);
        schools.SelectMany(s => s.Payments).Should().Contain(p => p.Amount.IsNegative);
        schools.SelectMany(s => s.CheckedPairs).Should().HaveCountGreaterThan(20);
        List<string> notes = [.. schools.SelectMany(s => VoucherCheck.Run(s.ToRecords())).Select(f => f.Code)];
        notes.Count(c => c == VoucherCodes.PartPaid).Should().BeGreaterThan(5);
        notes.Count(c => c == VoucherCodes.WaitingForPaper).Should().BeGreaterThan(20);
        notes.Count(c => c == VoucherCodes.GrantAfterBill).Should().BeGreaterThan(20);
    }

    [Theory]
    [MemberData(nameof(Names))]
    public void Each_mistake_put_in_a_random_correct_school_is_the_one_thing_found(string name)
    {
        PlantedMistake mistake = PlantedMistakes.All.Single(m => m.Name == name);
        int found = 0;
        for (int seed = 0; seed < SchoolsForEachMistake; seed++)
        {
            TestSchool school = RandomSchool.MakeForAMistake(1_000 + seed);
            string id = mistake.Plant(school, new Random(seed));
            List<VoucherFinding> problems = school.Problems();
            problems.Select(f => $"{f.Code} {f.Severity}").Should().Equal([$"{mistake.Code} {mistake.Severity}"], "seed {0}, record {1}: {2}", seed, id, PlantedMistakeTests.Messages(problems));
            problems[0].Records.Select(r => r.Id).Should().Contain(id);
            found++;
        }

        output.WriteLine($"| {name} | {mistake.Code} | {mistake.Severity} | {found} of {SchoolsForEachMistake} |");
        found.Should().Be(SchoolsForEachMistake);
    }
}
