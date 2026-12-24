using System.Net;
using System.Text.Json;
using FluentAssertions;
using PhSchool.Module.ContentTypes;
using PhSchool.Module.Grading;
using PhSchool.Module.Roles;
using Xunit;
using static PhSchool.Module.Tests.ClassRecord;
using static PhSchool.Module.Tests.TestSchool;

namespace PhSchool.Module.Tests;

[Collection(nameof(SchoolCollection))]
public class GradingSettingTests(SchoolHost host)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task What_the_school_adopted_decides_the_weights_and_a_missing_record_is_told()
    {
        var school = await OpenAsync(host);
        var (record, learner) = (await StartAsync(school), await school.EnrolAsync(await school.AddLearnerAsync()));
        await record.FillAsync(learner);
        var path = $"/api/schools/classes/{record.Id}/grades";
        (await ReadAsync(school.Teacher, path)).GetProperty("notes").EnumerateArray().Select(n => n.GetString()).Should().Contain(GradeSheet.NoAdoption);

        var policy = await school.AddAsync(school.Principal, SchoolTypes.GradingPolicy, new
        {
            SchoolYear = school.Year, Adoption = "modified", ApprovalNumber = "SAMPLE-RO-1", ApprovedOn = "2027-05-03",
        });
        await school.AddAsync(school.Principal, SchoolTypes.ApprovedWeights, new { Policy = policy, WeightGroup = "academic", WrittenWorks = 40, PerformanceTasks = 30, Examinations = 30 });

        // By hand: 80 percent of 40 is 32.0, 90 of 30 is 27.0 and 81 of 30 is 24.3, together 83.3.
        (await record.GradeOfAsync(learner)).GetProperty("grade").GetInt32().Should().Be(83);
        (await ReadAsync(school.Teacher, path)).GetProperty("notes").GetArrayLength().Should().Be(0);
        await ShouldBeAsync(await CreateAsync(school.Teacher, SchoolTypes.GradingPolicy, new { SchoolYear = school.Year, Adoption = "as-written" }), HttpStatusCode.Forbidden);
        (await ShouldBeAsync(
            await CreateAsync(school.Principal, SchoolTypes.ApprovedWeights, new { Policy = policy, WeightGroup = "mapeh", WrittenWorks = 40, PerformanceTasks = 40, Examinations = 30 }),
            HttpStatusCode.BadRequest)).Should().Contain("100");
    }

    [Fact]
    public async Task A_school_that_adopted_nothing_gets_no_grade_and_the_reason()
    {
        var school = await OpenAsync(host);
        var (record, learner) = (await StartAsync(school), await school.EnrolAsync(await school.AddLearnerAsync()));
        await record.FillAsync(learner);
        await school.AddAsync(school.Principal, SchoolTypes.GradingPolicy, new { SchoolYear = school.Year, Adoption = "not-adopted" });

        var grade = await record.GradeOfAsync(learner);

        grade.GetProperty("grade").ValueKind.Should().Be(JsonValueKind.Null);
        grade.GetProperty("reasons").GetArrayLength().Should().BePositive();
    }

    [Fact]
    public async Task A_subject_whose_weights_nobody_named_gets_no_grade_until_the_class_says_it()
    {
        var school = await OpenAsync(host);
        var learner = await school.EnrolAsync(await school.AddLearnerAsync());
        var record = await StartAsync(school, taught: school.Class);
        await record.FillAsync(learner);

        var before = await record.GradeOfAsync(learner);
        before.GetProperty("state").GetString().Should().Be("Refused");
        before.GetProperty("reasons")[0].GetString().Should().Contain("Choose the weights on the class");

        await ShouldBeAsync(await school.UpdateAsync(school.Registrar, school.Class, ("WeightGroup", "academic")), HttpStatusCode.OK);
        (await record.GradeOfAsync(learner)).GetProperty("grade").GetInt32().Should().Be(Grade);
    }

    [Fact]
    public async Task Grade_one_has_a_rating_with_a_narrative_and_never_a_number()
    {
        var school = await OpenAsync(host);
        var section = await school.AddSectionAsync("Sample Sampaguita", school.Teacher, grade: 1);
        var taught = await school.AddClassAsync(section, school.Teacher, "SAMPLE-R", null, ("WeightGroup", "academic"));
        var learner = await school.EnrolAsync(await school.AddLearnerAsync(), section, 1);
        object Rating(string code) => new { Class = taught, school.Term, Enrolment = learner, Code = code, Narrative = "Sample: reads short words." };

        await ShouldBeAsync(await CreateAsync(school.Teacher, SchoolTypes.LearningRating, Rating("DV")), HttpStatusCode.BadRequest);
        await ShouldBeAsync(await CreateAsync(await school.SignInAsync(SchoolRoles.Teacher), SchoolTypes.LearningRating, Rating("B")), HttpStatusCode.BadRequest);
        async Task<JsonElement> AnswerAsync() => (await ReadAsync(school.Teacher, $"/api/schools/classes/{taught}/grades?termId={school.Term}")).GetProperty("learners")[0].GetProperty("grades")[0];
        var none = await AnswerAsync();
        none.GetProperty("state").GetString().Should().Be("Held");
        none.GetProperty("reasons")[0].GetString().Should().Be("No rating is recorded for this term.");
        var id = await school.AddAsync(school.Teacher, SchoolTypes.LearningRating, Rating(" b"));
        (await school.StoredAsync(id))!.Data["Code"].Should().Be("B", "it is kept as the rules write it");

        var answer = await AnswerAsync();
        answer.GetProperty("grade").ValueKind.Should().Be(JsonValueKind.Null);
        answer.GetProperty("state").GetString().Should().Be("Given");
        answer.GetProperty("rating").GetProperty("code").GetString().Should().Be("B");
        answer.GetProperty("rating").GetProperty("narrative").GetString().Should().StartWith("Sample: reads");

        await ShouldBeAsync(await school.Teacher.PostAsync($"/api/schools/classes/{taught}/terms/{school.Term}/lock", null, Ct), HttpStatusCode.OK);
        (await ShouldBeAsync(await school.UpdateAsync(school.Teacher, id, ("Code", "A")), HttpStatusCode.BadRequest)).Should().Contain("locked");
        (await ShouldBeAsync(await CreateAsync(school.Teacher, SchoolTypes.YearEndRating, new { Class = taught, Enrolment = learner, Code = "A" }), HttpStatusCode.BadRequest))
            .Should().Contain("locked", "the only term of the year is the last one");
    }

    [Theory]
    [InlineData(1, "b", "B")]
    [InlineData(0, "co", "CO")]
    public async Task A_rating_from_another_school_is_a_code_of_the_grade_level_and_never_a_number(int grade, string typed, string code)
    {
        var school = await OpenAsync(host);
        var section = await school.AddSectionAsync("Sample Sampaguita", school.Teacher, grade: grade);
        var taught = await school.AddClassAsync(section, school.Teacher, "SAMPLE-R", null, ("WeightGroup", "academic"));
        var learner = await school.EnrolAsync(await school.AddLearnerAsync(), section, grade);
        async Task<HttpResponseMessage> BringAsync(params (string Field, object Value)[] what)
        {
            var data = new Dictionary<string, object> { ["Class"] = taught, ["Term"] = school.Term, ["Enrolment"] = learner, ["School"] = "Sample Other School", ["Evidence"] = "Sample report card" };
            what.ToList().ForEach(w => data[w.Field] = w.Value);
            return await CreateAsync(school.Registrar, SchoolTypes.OutsideGrade, data);
        }

        (await ShouldBeAsync(await BringAsync(("Grade", 88)), HttpStatusCode.BadRequest)).Should().Contain("has ratings and no numbers").And.Contain(code);
        await ShouldBeAsync(await BringAsync(("Grade", 88), ("Code", code)), HttpStatusCode.BadRequest);
        await ShouldBeAsync(await BringAsync(("Code", "Z")), HttpStatusCode.BadRequest);
        await ShouldBeAsync(await BringAsync(("Code", typed)), HttpStatusCode.OK);

        var answer = (await ReadAsync(school.Teacher, $"/api/schools/classes/{taught}/grades?termId={school.Term}")).GetProperty("learners")[0].GetProperty("grades")[0];
        answer.GetProperty("rating").GetProperty("code").GetString().Should().Be(code);
        answer.GetProperty("fromSchool").GetString().Should().Be("Sample Other School");
        (await ShouldBeAsync(await CreateAsync(school.Teacher, SchoolTypes.LearningRating, new { Class = taught, school.Term, Enrolment = learner, Code = code }), HttpStatusCode.BadRequest))
            .Should().Contain("another school");
    }

    [Fact]
    public async Task A_numerical_grade_level_takes_no_descriptive_rating()
    {
        var school = await OpenAsync(host);
        var learner = await school.EnrolAsync(await school.AddLearnerAsync());

        await ShouldBeAsync(await CreateAsync(school.Teacher, SchoolTypes.LearningRating, new { school.Class, school.Term, Enrolment = learner, Code = "A" }), HttpStatusCode.BadRequest);
        (await ShouldBeAsync(await CreateAsync(school.Registrar, SchoolTypes.OutsideGrade, new
        {
            school.Class, school.Term, Enrolment = learner, School = "Sample Other School", Code = "A", Evidence = "Sample report card",
        }), HttpStatusCode.BadRequest)).Should().Contain("graded with numbers");
    }
}
