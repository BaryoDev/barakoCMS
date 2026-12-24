using System.Reflection;
using FluentAssertions;
using PhSchool.Rules.Grading;
using PhSchool.Rules.Model;
using Xunit;
using static PhSchool.Rules.Tests.Grading.GradingSamples;

namespace PhSchool.Rules.Tests.Grading;

public class GradingPolicyTableTests
{
    [Theory]
    [InlineData(2026, 1)]
    [InlineData(2027, 2)]
    [InlineData(2028, 3)]
    public void One_more_grade_becomes_descriptive_each_year(int year, int lastDescriptiveGrade)
    {
        for (int grade = 0; grade <= 12; grade++)
        {
            GradingPolicy policy = Policy(grade, year);
            bool descriptive = grade <= lastDescriptiveGrade;

            policy.System.Value.Should().Be(descriptive ? GradingSystem.Descriptive : GradingSystem.Numerical);
            (policy.Descriptive is not null).Should().Be(descriptive);
            (policy.Numerical is not null).Should().Be(!descriptive);
        }
    }

    [Theory]
    [InlineData(2025)]
    [InlineData(2029)]
    public void A_school_year_without_rules_gets_no_answer(int year)
    {
        Answer<GradingPolicy> answer = GradingPolicyTable.For(new SchoolYear(year), new GradeLevel(7));

        answer.State.Should().Be(AnswerState.Refused);
        answer.Reasons.Should().ContainSingle().Which.Should().Contain($"{year}-{year + 1}");
    }

    [Theory]
    [InlineData(3, LearningAreaGroup.Academic, 20, 50, 30)]
    [InlineData(3, LearningAreaGroup.Makabansa, 20, 50, 30)]
    [InlineData(4, LearningAreaGroup.Academic, 20, 50, 30)]
    [InlineData(10, LearningAreaGroup.EppTle, 20, 60, 20)]
    [InlineData(10, LearningAreaGroup.Mapeh, 20, 60, 20)]
    [InlineData(11, LearningAreaGroup.ShsCore, 20, 50, 30)]
    [InlineData(11, LearningAreaGroup.ShsAcademicElective, 20, 50, 30)]
    [InlineData(12, LearningAreaGroup.ShsArtsSportsHealth, 20, 60, 20)]
    [InlineData(12, LearningAreaGroup.ShsFieldArtsCreative, 15, 70, 15)]
    [InlineData(12, LearningAreaGroup.ShsTechPro, 15, 65, 20)]
    [InlineData(12, LearningAreaGroup.ShsResearchDesign, 40, 60, 0)]
    [InlineData(12, LearningAreaGroup.ShsWorkImmersion, 20, 80, 0)]
    public void Each_group_has_its_own_weights(int grade, LearningAreaGroup group, int written, int performance, int exams)
    {
        SubjectWeights row = Policy(grade).Numerical!.Weights[group];

        row.Weights.Value.Should().Be(new ComponentWeights(written, performance, exams));
        (row.ExamSplit is null).Should().Be(exams == 0);
    }

    [Theory]
    [InlineData(7, LearningAreaGroup.ShsCore)]
    [InlineData(4, LearningAreaGroup.Makabansa)]
    [InlineData(11, LearningAreaGroup.Academic)]
    public void A_group_of_another_grade_level_is_refused(int grade, LearningAreaGroup group) =>
        TermGrading.FromPercentages(Policy(grade), group, new TermPercentages(80, 80, 80)).State.Should().Be(AnswerState.Refused);

    [Fact]
    public void Only_the_term_examination_counts_in_the_field_and_creative_group()
    {
        IReadOnlyDictionary<LearningAreaGroup, SubjectWeights> rows = Policy(12).Numerical!.Weights;

        rows[LearningAreaGroup.ShsFieldArtsCreative].ExamSplit!.Value.Should().Be(new ExamSplit(0, 0, 100));
        rows[LearningAreaGroup.ShsCore].ExamSplit!.Value.Should().Be(new ExamSplit(30, 30, 40));
    }

    [Fact]
    public void The_older_weights_of_grade_12_in_the_first_year_are_not_guessed()
    {
        TermGradeResult result = TermGrading.FromPercentages(Policy(12, 2026), LearningAreaGroup.ShsCore, new TermPercentages(80, 80, 80));

        result.State.Should().Be(AnswerState.Refused);
        result.Reasons.Should().ContainSingle().Which.Should().Contain("DepEd Order 8");
        TermGrading.FromPercentages(Policy(11, 2026), LearningAreaGroup.ShsCore, new TermPercentages(80, 80, 80)).State.Should().Be(AnswerState.Given);
    }

    [Fact]
    public void Every_setting_names_a_source_and_only_the_two_laws_are_official_text()
    {
        List<Setting> settings = [.. GradingDocsTests.EverySetting()];

        settings.Should().HaveCountGreaterThan(60);
        settings.Should().OnlyContain(setting => setting.Source.Instrument.Length > 0);
        settings.Where(setting => setting.Source.Status == RuleStatus.OfficialText).Select(setting => setting.Key).Distinct()
            .Should().BeEquivalentTo("classDays.max", "sy.start");
        settings.Should().OnlyContain(setting => setting.Source.Status != RuleStatus.Assumption || setting.IsOpen, "an assumption is always an open question");
    }

    [Fact]
    public void A_modified_policy_needs_the_approval_number_and_date()
    {
        ApprovedChanges changes = new(PassMark: 80);
        Answer<GradingPolicy> For(PolicyAdoption adoption) => GradingPolicyTable.For(new SchoolYear(2027), new GradeLevel(7), adoption, changes: changes);

        For(PolicyAdoption.AsWritten).State.Should().Be(AnswerState.Refused);
        For(new PolicyAdoption(AdoptionKind.Modified)).State.Should().Be(AnswerState.Refused);
        For(new PolicyAdoption(AdoptionKind.Modified, "RO-0000-001")).State.Should().Be(AnswerState.Refused);
        GradingPolicy approved = For(PolicyAdoption.ModifiedWith("RO-0000-001", new DateOnly(2027, 5, 3))).Value;
        approved.Numerical!.PassMark.Value.Should().Be(80);
        approved.Numerical.PassMark.Source.Instrument.Should().Contain("RO-0000-001");
    }

    [Fact]
    public void Approved_weights_must_add_up_to_100()
    {
        PolicyAdoption approval = PolicyAdoption.ModifiedWith("RO-0000-001", new DateOnly(2027, 5, 3));
        Answer<GradingPolicy> With(ComponentWeights weights) => GradingPolicyTable.For(
            new SchoolYear(2027),
            new GradeLevel(7),
            approval,
            changes: new(new Dictionary<LearningAreaGroup, ComponentWeights> { [LearningAreaGroup.Academic] = weights }));

        With(new(20, 50, 31)).State.Should().Be(AnswerState.Refused);
        With(new(-10, 80, 30)).State.Should().Be(AnswerState.Refused);
        GradingPolicy changed = With(new(30, 40, 30)).Value;
        TermGrading.FromPercentages(changed, LearningAreaGroup.Academic, new(100, 50, 50)).TermGrade.Should().Be(65);
        TermGrading.FromPercentages(changed, LearningAreaGroup.Mapeh, new(100, 50, 50)).TermGrade.Should().Be(60);
    }

    [Fact]
    public void A_school_that_adopted_nothing_gets_no_grades() =>
        GradingPolicyTable.For(new SchoolYear(2027), new GradeLevel(7), new PolicyAdoption(AdoptionKind.NotAdopted))
            .State.Should().Be(AnswerState.Refused);

    [Fact]
    public void An_open_question_starts_with_the_recommended_answer()
    {
        NumericalGrading rules = Policy().Numerical!;

        rules.CompositeOrder.Value.Should().Be(CompositeOrder.TermsFirst);
        rules.IntermediateRounding.Value.Should().Be(IntermediateRounding.None);
        rules.HalfRounding.Value.Should().Be(HalfRounding.Up);
        rules.FloorPlace.Value.Should().Be(FloorPlace.TermGrade);
        rules.Promotion.RemedialGradeIsRounded.Value.Should().BeTrue();
        rules.Promotion.RemedialGradeEntersGeneralAverage.Value.Should().BeFalse();
        rules.CompositeAreas.Value.Single(area => area.Name == "MAPEH").Parts.Should().Equal("Music and Arts", "PE and Health");
    }

    [Fact]
    public void The_schools_answer_to_an_open_question_leaves_it_open()
    {
        Setting<HalfRounding> half = Policy(choices: new(HalfRounding: HalfRounding.Down)).Numerical!.HalfRounding;

        half.Value.Should().Be(HalfRounding.Down);
        half.Source.Status.Should().Be(RuleStatus.SchoolPolicy);
        half.IsOpen.Should().BeTrue();
    }

    [Fact]
    public void No_grading_type_keeps_a_floating_point_number()
    {
        List<PropertyInfo> properties = [.. typeof(GradingPolicy).Assembly.GetTypes()
            .Where(type => type.Namespace?.StartsWith("PhSchool.Rules.Grading", StringComparison.Ordinal) == true)
            .SelectMany(type => type.GetProperties())];

        properties.Should().HaveCountGreaterThan(100);
        properties.Should().NotContain(property => property.PropertyType == typeof(double) || property.PropertyType == typeof(float));
    }
}
