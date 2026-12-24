using FluentAssertions;
using PhSchool.Rules.Forms.Attendance;
using PhSchool.Rules.Model;
using Xunit;

namespace PhSchool.Rules.Tests.Forms;

public class AttendanceRegisterTests
{
    private static readonly AttendancePolicy Half = new(0.5m, new RuleSource("Invented for tests", null, null, RuleStatus.Assumption));
    private static readonly DateOnly[] SchoolDays = [Day(1), Day(2), Day(5), Day(6)];

    private static DateOnly Day(int day) => new(2027, 7, day);

    private static RegisteredLearner Learner(string id, Sex sex, DateOnly? first = null, DateOnly? last = null, params AttendanceEntry[] marks) =>
        new(id, sex, first ?? new DateOnly(2027, 6, 7), last, marks);

    private static MonthlyAttendance July(params RegisteredLearner[] learners)
    {
        AttendanceResult result = AttendanceRegister.Compute(2027, 7, SchoolDays, learners, Half);
        result.Problems.Should().BeEmpty();
        return result.Month!;
    }

    private static MonthlyAttendance Example() => July(
        Learner("m1", Sex.Male, marks: [new(Day(1), AttendanceMark.Absent), new(Day(2), AttendanceMark.HalfDay)]),
        Learner("m2", Sex.Male, last: Day(2)),
        Learner("f1", Sex.Female, first: Day(5), marks: [new(Day(5), AttendanceMark.Tardy)]),
        Learner("f2", Sex.Female, first: Day(31)));

    [Fact]
    public void Each_day_is_counted_by_sex()
    {
        MonthlyAttendance month = Example();

        month.Days.Should().HaveCount(4);
        month.Days[0].Should().Be(new DayAttendance(Day(1), new(2, 0), new(1, 0), new(0, 0), new(0, 0), new(1m, 0m)));
        month.Days[1].Should().Be(new DayAttendance(Day(2), new(2, 0), new(0, 0), new(1, 0), new(0, 0), new(1.5m, 0m)));
        month.Days[2].Should().Be(new DayAttendance(Day(5), new(1, 1), new(0, 0), new(0, 0), new(0, 1), new(1m, 1m)));
    }

    [Fact]
    public void The_register_at_the_end_of_the_month_counts_the_last_calendar_day()
    {
        MonthlyAttendance month = Example();

        month.RegisteredAtEndOfMonth.Should().Be(new BySex<int>(1, 2));
        month.RegisteredAtEndOfMonth.Total.Should().Be(3);
        month.Joined.Should().Be(new BySex<int>(0, 2));
        month.Left.Should().Be(new BySex<int>(1, 0));
    }

    [Fact]
    public void A_learner_whose_last_day_is_the_last_of_the_month_is_still_registered()
    {
        July(Learner("m1", Sex.Male, last: Day(31))).RegisteredAtEndOfMonth.Male.Should().Be(1);
        July(Learner("m1", Sex.Male, last: Day(30))).RegisteredAtEndOfMonth.Male.Should().Be(0);
    }

    [Fact]
    public void Average_attendance_is_the_total_over_the_school_days_without_rounding()
    {
        MonthlyAttendance month = Example();

        month.TotalAttendance.Should().Be(new BySex<decimal>(4.5m, 2m));
        month.Average.Should().Be(new AverageDailyAttendance(1.125m, 0.5m, 1.625m));
    }

    [Fact]
    public void A_learner_who_joins_late_is_counted_from_the_first_day()
    {
        MonthlyAttendance month = Example();

        month.Learners.Should().Equal(
            new LearnerAttendance("m1", Sex.Male, 4, 1, 1, 0, 2.5m),
            new LearnerAttendance("m2", Sex.Male, 2, 0, 0, 0, 2m),
            new LearnerAttendance("f1", Sex.Female, 2, 0, 0, 1, 2m),
            new LearnerAttendance("f2", Sex.Female, 0, 0, 0, 0, 0m));
    }

    [Theory]
    [InlineData(0, 1)]
    [InlineData(0.5, 1.5)]
    [InlineData(1, 2)]
    public void The_weight_of_a_half_day_comes_from_the_policy(double weight, double present)
    {
        AttendancePolicy policy = Half with { HalfDayCountsAs = (decimal)weight };

        MonthlyAttendance month = AttendanceRegister.Compute(
            2027, 7, [Day(1), Day(2)], [Learner("m1", Sex.Male, marks: [new(Day(1), AttendanceMark.HalfDay)])], policy).Month!;

        month.TotalAttendance.Male.Should().Be((decimal)present);
    }

    [Fact]
    public void Learner_days_and_daily_totals_agree()
    {
        Random random = new(20270701);
        for (int round = 0; round < 200; round++)
        {
            RegisteredLearner[] learners = [.. Enumerable.Range(0, 12).Select(i =>
            {
                RegisteredLearner learner = Learner($"r{i}", (Sex)random.Next(2), Day(random.Next(1, 7)), random.Next(2) == 0 ? null : Day(random.Next(7, 32)));
                return learner with
                {
                    Entries = [.. SchoolDays.Where(learner.IsOnRegister).Where(_ => random.Next(3) == 0)
                        .Select(day => new AttendanceEntry(day, (AttendanceMark)random.Next(3)))],
                };
            })];

            MonthlyAttendance month = July(learners);

            month.Learners.Sum(learner => learner.DaysPresent).Should().Be(month.TotalAttendance.Total);
            month.Learners.Sum(learner => learner.DaysRegistered).Should().Be(month.Days.Sum(day => day.Registered.Total));
            month.Learners.Sum(learner => learner.DaysAbsent).Should().Be(month.Days.Sum(day => day.Absent.Total));
        }
    }

    [Fact]
    public void A_learner_who_leaves_and_returns_in_a_month_is_counted_in_both_stays()
    {
        MonthlyAttendance month = July(
            new RegisteredLearner(
                "m1", Sex.Male, [new(Day(6), null), new(new(2027, 6, 7), Day(1))], [new AttendanceEntry(Day(6), AttendanceMark.Absent)]),
            Learner("m2", Sex.Male));

        month.Days.Select(day => day.Registered.Male).Should().Equal(2, 1, 1, 2);
        month.Learners[0].Should().Be(new LearnerAttendance("m1", Sex.Male, 2, 1, 0, 0, 1m));
        month.Joined.Male.Should().Be(1);
        month.Left.Male.Should().Be(1);
        month.RegisteredAtEndOfMonth.Male.Should().Be(2);
    }

    [Fact]
    public void The_day_an_enrolment_says_the_learner_left_still_counts()
    {
        Enrolment enrolment = new(
            "e1", "m1", new SchoolYear(2027), new GradeLevel(7), "s1", EnrolmentStatus.TransferredOut, Day(2), Day(5));

        MonthlyAttendance month = July(new RegisteredLearner(
            enrolment.LearnerId, Sex.Male, [new RegisterStay(enrolment.EnrolledOn!.Value, enrolment.LeftOn)], []));

        month.Days.Select(day => day.Registered.Male).Should().Equal(0, 1, 1, 0);
    }

    [Fact]
    public void A_month_without_school_days_has_no_average()
    {
        AttendanceResult result = AttendanceRegister.Compute(2027, 7, [], [Learner("m1", Sex.Male)], Half);

        result.Month!.Average.Should().BeNull();
        result.Month.RegisteredAtEndOfMonth.Male.Should().Be(1);
    }

    public static TheoryData<string, RegisteredLearner> Contradictions => new()
    {
        { "not a school day", Learner("x", Sex.Male, marks: [new(Day(3), AttendanceMark.Absent)]) },
        { "not on the register", Learner("x", Sex.Male, last: Day(1), marks: [new(Day(5), AttendanceMark.Absent)]) },
        { "twice", Learner("x", Sex.Male, marks: [new(Day(5), AttendanceMark.Absent), new(Day(5), AttendanceMark.Tardy)]) },
        { "before joining", Learner("x", Sex.Male, first: Day(5), last: Day(1)) },
        { "again before leaving", new RegisteredLearner("x", Sex.Male, [new(Day(1), null), new(Day(5), null)], []) },
        { "again before leaving", new RegisteredLearner("x", Sex.Male, [new(Day(1), Day(5)), new(Day(5), null)], []) },
        { "no days on the register", new RegisteredLearner("x", Sex.Male, [], []) },
        { "not known", Learner("x", Sex.Male, marks: [new(Day(5), (AttendanceMark)9)]) },
    };

    [Theory]
    [MemberData(nameof(Contradictions), DisableDiscoveryEnumeration = true)]
    public void A_register_that_contradicts_itself_gives_no_totals(string problem, RegisteredLearner learner)
    {
        AttendanceResult result = AttendanceRegister.Compute(2027, 7, SchoolDays, [learner], Half);

        result.Month.Should().BeNull();
        result.Problems.Should().ContainSingle().Which.Should().Contain(problem);
    }

    [Fact]
    public void Bad_school_days_repeated_learners_and_a_bad_policy_are_named()
    {
        AttendanceResult result = AttendanceRegister.Compute(
            2027,
            7,
            [Day(1), Day(1), new DateOnly(2027, 8, 2)],
            [Learner("m1", Sex.Male), Learner("m1", Sex.Male)],
            Half with { HalfDayCountsAs = 1.5m });

        result.Month.Should().BeNull();
        result.Problems.Should().HaveCount(4);
    }
}
