using FluentAssertions;
using PhSchool.Rules.Enrolments;
using PhSchool.Rules.Model;
using Xunit;

namespace PhSchool.Rules.Tests.Enrolments;

public class EnrolmentRulesTests
{
    private static readonly SchoolYear Year = new(2027);
    private static readonly GradeLevel Grade = new(7);
    private static readonly DateOnly Today = new(2027, 6, 7);
    private static readonly RuleSource School = new("Sample school policy", null, null, RuleStatus.SchoolPolicy);
    private static readonly Section Section = new("sec-1", "Sample Mabolo", Grade, Year, null);

    private static readonly Learner Learner =
        new("learner-a", "999900000001", "Halimbawa", "Uno", null, null, Sex.Female, new DateOnly(2015, 6, 8));

    private static readonly EnrolmentPolicy Policy = new(
        Year,
        [
            new DocumentRequirement("FORM", "Application form", EnrolmentStatus.Applied, true, [], [], School),
            new DocumentRequirement("CARD", "Report card", EnrolmentStatus.Enrolled, true, [], [LearnerOrigin.New, LearnerOrigin.TransferredIn], School),
            new DocumentRequirement("PHOTO", "Photo", EnrolmentStatus.Enrolled, false, [Grade], [], School),
            new DocumentRequirement("KINDER", "Kindergarten paper", EnrolmentStatus.Applied, true, [new GradeLevel(0)], [], School),
        ],
        new AgeCutOff(new DateOnly(2027, 6, 7), new RuleSource("Sample cut-off", null, null, RuleStatus.Assumption)))
    {
        Dates = new SchoolYearDates(new DateOnly(2027, 5, 3), new DateOnly(2028, 3, 31), School),
    };

    private static readonly EnrolmentContext Ready = new(Learner, LearnerOrigin.New, Policy)
    {
        DocumentsReceived = ["form", "CARD", "PHOTO"],
        HasAssessment = true,
        Section = Section,
        SectionCapacity = 2,
    };

    [Fact]
    public void A_learner_moves_from_application_to_completion()
    {
        EnrolmentDecision applied = EnrolmentRules.CheckApplication(With(EnrolmentStatus.Applied), Ready);
        EnrolmentDecision assessed = Take(applied.Enrolment!, EnrolmentStatus.Assessed);
        EnrolmentDecision enrolled = Take(assessed.Enrolment!, EnrolmentStatus.Enrolled);
        EnrolmentDecision completed = Take(enrolled.Enrolment!, EnrolmentStatus.Completed);

        enrolled.Enrolment.Should().Be(With(EnrolmentStatus.Enrolled));
        completed.Enrolment!.Status.Should().Be(EnrolmentStatus.Completed);
        completed.Problems.Should().BeEmpty();
    }

    [Fact]
    public void Only_the_listed_steps_are_allowed()
    {
        (EnrolmentStatus, EnrolmentStatus)[] expected =
        [
            (EnrolmentStatus.Applied, EnrolmentStatus.Assessed),
            (EnrolmentStatus.Applied, EnrolmentStatus.Cancelled),
            (EnrolmentStatus.Assessed, EnrolmentStatus.Enrolled),
            (EnrolmentStatus.Assessed, EnrolmentStatus.Cancelled),
            (EnrolmentStatus.Enrolled, EnrolmentStatus.TransferredOut),
            (EnrolmentStatus.Enrolled, EnrolmentStatus.Dropped),
            (EnrolmentStatus.Enrolled, EnrolmentStatus.Completed),
            (EnrolmentStatus.Enrolled, EnrolmentStatus.Cancelled),
        ];
        EnrolmentStatus[] all = Enum.GetValues<EnrolmentStatus>();

        IEnumerable<(EnrolmentStatus, EnrolmentStatus)> allowed =
            from status in all
            from to in all
            where Take(With(status), to).Allowed
            select (status, to);

        allowed.Should().BeEquivalentTo(expected);
        Codes(Take(With(EnrolmentStatus.Dropped), EnrolmentStatus.Enrolled)).Should().Equal(EnrolmentCodes.StepNotAllowed);
    }

    [Fact]
    public void Leaving_sets_the_date_and_needs_a_reason()
    {
        Enrolment enrolled = With(EnrolmentStatus.Enrolled);

        Take(enrolled, EnrolmentStatus.Dropped).Enrolment!.LeftOn.Should().Be(Today);
        Codes(EnrolmentRules.Take(enrolled, new EnrolmentStep(EnrolmentStatus.TransferredOut, Today, " "), Ready))
            .Should().Equal(EnrolmentCodes.ReasonMissing);
        Codes(EnrolmentRules.Take(enrolled, new EnrolmentStep(EnrolmentStatus.Dropped, Today.AddDays(-1), "Moved"), Ready))
            .Should().Equal(EnrolmentCodes.LeftBeforeEnrolled);
        Take(With(EnrolmentStatus.Applied), EnrolmentStatus.Cancelled).Enrolment!.LeftOn.Should().BeNull("the learner never entered");
    }

    [Fact]
    public void A_learner_who_left_can_still_leave_when_papers_are_wrong()
    {
        EnrolmentContext poor = Ready with { DocumentsReceived = [], Learner = Learner with { Lrn = "bad" }, HasAssessment = false };

        EnrolmentDecision decision = Take(With(EnrolmentStatus.Enrolled), EnrolmentStatus.Dropped, poor);

        decision.Allowed.Should().BeTrue();
        Codes(decision).Should().Equal(EnrolmentCodes.LrnFormat);
    }

    [Theory]
    [InlineData("99990000001")]
    [InlineData("9999000000011")]
    [InlineData("9999-0000001")]
    [InlineData(" 99990000001")]
    [InlineData("99990000000A")]
    [InlineData("99990000000\u0661")]
    [InlineData("")]
    public void An_lrn_that_is_not_twelve_digits_is_refused(string lrn)
    {
        EnrolmentDecision decision = Take(With(EnrolmentStatus.Applied), EnrolmentStatus.Assessed, Ready with { Learner = Learner with { Lrn = lrn } });

        decision.Allowed.Should().BeFalse();
        Codes(decision).Should().Equal(EnrolmentCodes.LrnFormat);
    }

    [Fact]
    public void A_learner_without_an_lrn_can_enrol_and_is_flagged()
    {
        EnrolmentDecision decision = Take(With(EnrolmentStatus.Assessed), EnrolmentStatus.Enrolled, Ready with { Learner = Learner with { Lrn = null } });

        decision.Allowed.Should().BeTrue();
        Codes(decision).Should().Equal(EnrolmentCodes.LrnMissing);
    }

    [Theory]
    [InlineData(EnrolmentStatus.Applied, false)]
    [InlineData(EnrolmentStatus.Assessed, false)]
    [InlineData(EnrolmentStatus.Enrolled, false)]
    [InlineData(EnrolmentStatus.Completed, false)]
    [InlineData(EnrolmentStatus.TransferredOut, true)]
    [InlineData(EnrolmentStatus.Dropped, true)]
    [InlineData(EnrolmentStatus.Cancelled, true)]
    public void A_learner_has_one_active_enrolment_in_a_school_year(EnrolmentStatus other, bool allowed)
    {
        Enrolment existing = With(other) with { Id = "enr-other", SectionId = null };
        EnrolmentContext context = Ready with { OtherEnrolments = [existing] };

        EnrolmentRules.CheckApplication(With(EnrolmentStatus.Applied), context).Allowed.Should().Be(allowed);

        EnrolmentContext lastYear = Ready with { OtherEnrolments = [existing with { SchoolYear = new SchoolYear(2026) }] };
        EnrolmentRules.CheckApplication(With(EnrolmentStatus.Applied), lastYear).Allowed.Should().BeTrue();
    }

    [Theory]
    [InlineData("0001-01-01", false, false)]
    [InlineData("2020-01-01", false, false)]
    [InlineData("2026-12-31", false, false)]
    [InlineData("2027-05-02", false, true)]
    [InlineData("2027-05-03", true, true)]
    [InlineData("2028-03-31", true, true)]
    [InlineData("2028-04-01", false, true)]
    [InlineData("2029-01-01", false, false)]
    [InlineData("2031-01-01", false, false)]
    public void An_enrolment_date_must_be_in_the_school_year(string date, bool withDates, bool withoutDates)
    {
        var step = new EnrolmentStep(EnrolmentStatus.Enrolled, DateOnly.Parse(date));

        EnrolmentDecision set = EnrolmentRules.Take(With(EnrolmentStatus.Assessed), step, Ready);
        EnrolmentDecision notSet = EnrolmentRules.Take(With(EnrolmentStatus.Assessed), step, Ready with { Policy = Policy with { Dates = null } });

        set.Allowed.Should().Be(withDates);
        notSet.Allowed.Should().Be(withoutDates);
        Codes(set).Should().Equal(withDates ? [] : [EnrolmentCodes.DateOutsideYear]);
        Codes(notSet).Should().Contain(EnrolmentCodes.DatesNotSet);
    }

    [Fact]
    public void Leaving_is_held_to_the_year_while_completing_may_come_after_its_last_day()
    {
        Enrolment enrolled = With(EnrolmentStatus.Enrolled);
        var after = new DateOnly(2028, 4, 15);

        Codes(EnrolmentRules.Take(enrolled, new EnrolmentStep(EnrolmentStatus.Dropped, after, "Moved"), Ready)).Should().Equal(EnrolmentCodes.DateOutsideYear);
        EnrolmentRules.Take(enrolled, new EnrolmentStep(EnrolmentStatus.Completed, after), Ready).Allowed.Should().BeTrue();
        EnrolmentRules.Take(enrolled, new EnrolmentStep(EnrolmentStatus.Completed, DateOnly.MaxValue), Ready).Allowed.Should().BeFalse();
        EnrolmentRules.Take(With(EnrolmentStatus.Applied), new EnrolmentStep(EnrolmentStatus.Cancelled, DateOnly.MaxValue, "Moved"), Ready)
            .Allowed.Should().BeTrue("a cancelled application has no date");
    }

    [Theory]
    [InlineData(EnrolmentStatus.TransferredOut, -1, false)]
    [InlineData(EnrolmentStatus.TransferredOut, 0, true)]
    [InlineData(EnrolmentStatus.Cancelled, -1, true)]
    public void A_learner_cannot_enrol_before_the_earlier_enrolment_ended(EnrolmentStatus how, int days, bool allowed)
    {
        Enrolment earlier = With(how) with { Id = "enr-0", EnrolledOn = Today.AddDays(-9), LeftOn = Today };
        var step = new EnrolmentStep(EnrolmentStatus.Enrolled, Today.AddDays(days));

        EnrolmentRules.Take(With(EnrolmentStatus.Assessed), step, Ready with { OtherEnrolments = [earlier] }).Allowed.Should().Be(allowed);
    }

    [Fact]
    public void A_full_section_takes_nobody_and_repeats_are_counted_once()
    {
        Enrolment first = With(EnrolmentStatus.Enrolled) with { Id = "o1", LearnerId = "learner-1" };
        Enrolment second = first with { Id = "o2", LearnerId = "learner-2" };
        Enrolment left = first with { Id = "o3", LearnerId = "learner-3", Status = EnrolmentStatus.Dropped };

        Codes(Enrol(Ready with { OtherEnrolments = [first, second] })).Should().Equal(EnrolmentCodes.SectionFull);
        Enrol(Ready with { OtherEnrolments = [first, first, left, With(EnrolmentStatus.Assessed)] }).Allowed.Should().BeTrue();
    }

    [Fact]
    public void A_section_must_fit_the_enrolment_and_an_unknown_limit_is_flagged()
    {
        Codes(Enrol(Ready with { Section = null })).Should().Equal(EnrolmentCodes.SectionMissing);
        Codes(Enrol(Ready with { Section = Section with { GradeLevel = new GradeLevel(8) } })).Should().Equal(EnrolmentCodes.SectionMismatch);
        Codes(Enrol(Ready with { Section = Section with { SchoolYear = new SchoolYear(2026) } })).Should().Equal(EnrolmentCodes.SectionMismatch);

        EnrolmentDecision unknown = Enrol(Ready with { SectionCapacity = null });
        unknown.Allowed.Should().BeTrue();
        Codes(unknown).Should().Equal(EnrolmentCodes.SectionCapacityUnknown);
    }

    [Fact]
    public void Documents_follow_the_school_policy()
    {
        EnrolmentContext onlyForm = Ready with { DocumentsReceived = ["FORM"] };

        Take(With(EnrolmentStatus.Applied), EnrolmentStatus.Assessed, onlyForm).Problems.Should().BeEmpty("the rest is needed later");
        EnrolmentDecision asNew = Enrol(onlyForm);
        EnrolmentDecision asContinuing = Enrol(onlyForm with { Origin = LearnerOrigin.Continuing });

        asNew.Allowed.Should().BeFalse();
        asNew.Problems.Should().Equal(
            new EnrolmentProblem(EnrolmentCodes.DocumentMissing, true, "Missing document: Report card."),
            new EnrolmentProblem(EnrolmentCodes.DocumentMissing, false, "Missing document: Photo."));
        asContinuing.Allowed.Should().BeTrue();
        asContinuing.Problems.Should().ContainSingle().Which.Blocks.Should().BeFalse();
        Codes(EnrolmentRules.CheckApplication(With(EnrolmentStatus.Applied), Ready with { DocumentsReceived = [] }))
            .Should().Equal(EnrolmentCodes.DocumentMissing);
    }

    [Fact]
    public void Fees_must_be_assessed_before_the_step_that_needs_them()
    {
        EnrolmentContext noFees = Ready with { HasAssessment = false };

        Codes(Take(With(EnrolmentStatus.Applied), EnrolmentStatus.Assessed, noFees)).Should().Equal(EnrolmentCodes.AssessmentMissing);
        Codes(Enrol(noFees)).Should().Equal(EnrolmentCodes.AssessmentMissing);
    }

    [Fact]
    public void Records_that_do_not_belong_together_are_refused()
    {
        Enrolment application = With(EnrolmentStatus.Applied);

        Codes(EnrolmentRules.CheckApplication(application with { LearnerId = "other" }, Ready)).Should().Equal(EnrolmentCodes.LearnerMismatch);
        Codes(EnrolmentRules.CheckApplication(application with { SchoolYear = new SchoolYear(2028) }, Ready)).Should().Equal(EnrolmentCodes.PolicyMismatch);
        Codes(EnrolmentRules.CheckApplication(With(EnrolmentStatus.Enrolled), Ready)).Should().Equal(EnrolmentCodes.NotAnApplication);
    }

    [Fact]
    public void The_age_is_reported_and_never_judged()
    {
        EnrolmentRules.CheckApplication(With(EnrolmentStatus.Applied), Ready).AgeOnCutOff.Should().Be(new Age(11, 11));

        EnrolmentContext baby = Ready with { Learner = Learner with { BirthDate = Policy.AgeCutOff.Date } };
        EnrolmentRules.CheckApplication(With(EnrolmentStatus.Applied), baby).Problems.Should().BeEmpty();

        EnrolmentContext unborn = Ready with { Learner = Learner with { BirthDate = Policy.AgeCutOff.Date.AddDays(1) } };
        EnrolmentDecision decision = EnrolmentRules.CheckApplication(With(EnrolmentStatus.Applied), unborn);
        decision.AgeOnCutOff.Should().BeNull();
        Codes(decision).Should().Equal(EnrolmentCodes.BirthDateAfterCutOff);
    }

    [Theory]
    [InlineData("2015-06-07", "2027-06-07", 12, 0)]
    [InlineData("2015-06-08", "2027-06-07", 11, 11)]
    [InlineData("2015-01-31", "2027-02-28", 12, 0)]
    [InlineData("2016-02-29", "2027-02-28", 10, 11)]
    [InlineData("2016-02-29", "2027-03-01", 11, 0)]
    public void An_age_counts_completed_years_and_months(string birth, string date, int years, int months)
    {
        Age.On(DateOnly.Parse(birth), DateOnly.Parse(date)).Should().Be(new Age(years, months));
    }

    [Fact]
    public void A_message_never_holds_learner_data()
    {
        Learner secret = new("SECRET-ID", "SECRET-LRN", "SECRET-LAST", "SECRET-FIRST", null, null, Sex.Male, new DateOnly(2027, 12, 31));
        EnrolmentContext context = new(secret, LearnerOrigin.New, Policy) { OtherEnrolments = [With(EnrolmentStatus.Enrolled) with { Id = "o" }] };

        EnrolmentDecision decision = Take(With(EnrolmentStatus.Assessed), EnrolmentStatus.Enrolled, context);

        decision.Problems.Should().HaveCount(9);
        decision.Problems.Should().OnlyContain(problem => !problem.Message.Contains("SECRET") && !problem.Message.Contains("2027-12"));
    }

    private static Enrolment With(EnrolmentStatus status)
    {
        bool entered = status is not (EnrolmentStatus.Applied or EnrolmentStatus.Assessed);
        return new Enrolment("enr-1", Learner.Id, Year, Grade, entered ? Section.Id : null, status, entered ? Today : null, null);
    }

    private static EnrolmentDecision Enrol(EnrolmentContext context) => Take(With(EnrolmentStatus.Assessed), EnrolmentStatus.Enrolled, context);

    private static EnrolmentDecision Take(Enrolment enrolment, EnrolmentStatus to, EnrolmentContext? context = null) =>
        EnrolmentRules.Take(enrolment, new EnrolmentStep(to, Today, "Family moved"), context ?? Ready);

    private static IEnumerable<string> Codes(EnrolmentDecision decision) => decision.Problems.Select(problem => problem.Code);
}
