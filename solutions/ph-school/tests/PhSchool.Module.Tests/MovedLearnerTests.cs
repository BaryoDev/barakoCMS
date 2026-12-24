using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using barakoCMS.Events;
using barakoCMS.Models;
using FluentAssertions;
using PhSchool.Module.ContentTypes;
using PhSchool.Module.Grading;
using PhSchool.Module.Roles;
using Xunit;
using static PhSchool.Module.Tests.ClassRecord;
using static PhSchool.Module.Tests.TestSchool;

namespace PhSchool.Module.Tests;

[Collection(nameof(SchoolCollection))]
public class MovedLearnerTests(SchoolHost host)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_locked_grade_goes_with_the_learner_and_the_old_class_still_lists_them()
    {
        var two = await TwoSectionsAsync();
        await two.Old.FillAsync(two.Learner);
        await ShouldBeAsync(await two.Old.LockAsync(two.Old.Teacher), HttpStatusCode.OK);

        await ShouldBeAsync(await two.School.UpdateAsync(two.School.Registrar, two.Learner, ("Section", two.NewSection)), HttpStatusCode.OK);

        var grade = await two.New.GradeOfAsync(two.Learner);
        grade.GetProperty("grade").GetInt32().Should().Be(Grade);
        grade.GetProperty("state").GetString().Should().Be("Given");
        grade.GetProperty("broughtFrom").GetProperty("section").GetString().Should().Be("Sample Narra");
        grade.GetProperty("needsDecision").GetBoolean().Should().BeFalse();
        (await ShouldBeAsync(await two.New.SaveAsync(two.New.Teacher, Row(two.New.Items[0], two.Learner, 1m)), HttpStatusCode.BadRequest))
            .Should().Contain("came with the learner");

        var before = await RowOfAsync(two.Old, two.Learner);
        before.GetProperty("status").GetString().Should().Be("Moved");
        before.GetProperty("grades")[0].GetProperty("grade").GetInt32().Should().Be(Grade);
        (await ListedAsync(two.Old.Teacher, $"/api/schools/classes/{two.Old.Id}/learners", two.Learner)).GetProperty("status").GetString().Should().Be("Moved");
        (await ListedAsync(two.School.Registrar, $"/api/schools/sections/{two.School.Section}/learners", two.Learner)).GetProperty("status").GetString().Should().Be("Moved");
    }

    [Fact]
    public async Task Scores_of_a_term_that_was_not_locked_hold_the_grade_until_the_head_decides()
    {
        var two = await TwoSectionsAsync();
        await two.Old.FillAsync(two.Learner);
        await MoveAsync(two, "2027-08-02");

        var row = await RowOfAsync(two.New, two.Learner);
        var held = row.GetProperty("grades")[0];
        held.GetProperty("state").GetString().Should().Be("Held");
        held.GetProperty("grade").ValueKind.Should().Be(JsonValueKind.Null);
        held.GetProperty("needsDecision").GetBoolean().Should().BeTrue();
        string.Join(' ', Strings(held, "reasons")).Should().Contain("Sample Narra").And.Contain("2 Aug 2027").And.Contain("school head decides");
        var earlier = row.GetProperty("earlier").EnumerateArray().Should().ContainSingle().Subject;
        earlier.GetProperty("scores").EnumerateArray().Select(s => s.GetProperty("points").GetDecimal()).Should().BeEquivalentTo(Usual);
        earlier.GetProperty("grade").GetInt32().Should().Be(Grade);
        (await RowOfAsync(two.Old, two.Learner)).GetProperty("leftOn").GetString().Should().Be("2027-08-02");

        await ShouldBeAsync(await DecideAsync(two, two.New.Teacher, "earlier-section"), HttpStatusCode.Forbidden);
        await ShouldBeAsync(await DecideAsync(two, two.School.Principal, "not-counted"), HttpStatusCode.BadRequest);
        var decision = Id(await ShouldBeAsync(await DecideAsync(two, two.School.Principal, "earlier-section"), HttpStatusCode.OK));
        var decided = await two.New.GradeOfAsync(two.Learner);
        decided.GetProperty("grade").GetInt32().Should().Be(Grade);
        decided.GetProperty("decision").GetProperty("reason").GetString().Should().Be("Sample reason");

        await ShouldBeAsync(await two.School.UpdateAsync(two.School.Principal, decision, ("Choice", "this-section")), HttpStatusCode.OK);
        (await two.New.GradeOfAsync(two.Learner)).GetProperty("state").GetString().Should().Be("Held", "nothing is scored in the new section yet");
        // By hand: the same as the usual scores, but 50 of 50 in the performance task, which is 16.0 + 50.0 + 24.3 = 90.3.
        await two.New.FillAsync(two.Learner, [18m, 22m, 50m, 24m, 21m, 45m]);
        (await two.New.GradeOfAsync(two.Learner)).GetProperty("grade").GetInt32().Should().Be(90);

        await ShouldBeAsync(await two.New.LockAsync(two.New.Teacher), HttpStatusCode.OK);
        (await ShouldBeAsync(await two.School.UpdateAsync(two.School.Principal, decision, ("Choice", "earlier-section")), HttpStatusCode.BadRequest)).Should().Contain("locked");
        (await two.New.GradeOfAsync(two.Learner)).GetProperty("grade").GetInt32().Should().Be(90);
        (await two.School.StoredAsync(decision))!.Data["By"].ToString().Should().Be(UserIdOf(two.School.Principal).ToString());
    }

    [Fact]
    public async Task Scores_of_both_sections_count_together_when_the_head_says_so()
    {
        var two = await TwoSectionsAsync(withItems: false);
        async Task Scored(ClassRecord record, HttpClient by, string component, decimal highest, string on, decimal? points)
        {
            var item = await two.School.AddAsync(by, SchoolTypes.ClassRecordItem, new { Class = record.Id, record.Term, Component = component, Title = "Sample", HighestPossibleScore = highest, GivenOn = on });
            if (points is { } p)
            {
                await ShouldBeAsync(await record.SaveAsync(by, Row(item, two.Learner, p)), HttpStatusCode.OK);
            }
        }

        var (old, now) = (two.Old, two.New);
        await Scored(old, old.Teacher, "written-work", 20m, "2027-07-01", 18m);
        await Scored(old, old.Teacher, "performance-task", 50m, "2027-07-02", 45m);
        await Scored(old, old.Teacher, "summative-test-1", 30m, "2027-07-20", 24m);
        await Scored(old, old.Teacher, "term-examination", 50m, "2027-09-01", null);
        await MoveAsync(two, "2027-08-02");
        await Scored(now, now.Teacher, "written-work", 40m, "2027-07-05", null);
        await Scored(now, now.Teacher, "written-work", 30m, "2027-08-10", 22m);
        await Scored(now, now.Teacher, "summative-test-2", 30m, "2027-08-20", 21m);
        await Scored(now, now.Teacher, "term-examination", 50m, "2027-09-02", 45m);

        await ShouldBeAsync(await DecideAsync(two, two.School.Principal, "both-sections"), HttpStatusCode.OK);

        // The usual set of scores, given partly here and partly there. The quiz before the learner came and the test after they left are not theirs.
        (await now.GradeOfAsync(two.Learner)).GetProperty("grade").GetInt32().Should().Be(Grade);
    }

    [Fact]
    public async Task Work_given_while_a_learner_was_in_the_other_section_does_not_hold_the_grade_when_they_came_back()
    {
        var two = await TwoSectionsAsync();
        var (old, school) = (two.Old, two.School);
        await old.FillAsync(two.Learner);
        async Task GiveAsync(ClassRecord record, string on) => await school.AddAsync(
            record.Teacher, SchoolTypes.ClassRecordItem, new { Class = record.Id, record.Term, Component = "written-work", Title = "Sample quiz", HighestPossibleScore = 40, GivenOn = on });
        await MoveAsync(two, "2027-08-02");
        await GiveAsync(old, "2027-08-10");
        await ShouldBeAsync(await school.UpdateAsync(school.Registrar, two.Learner, ("Section", school.Section), ("MovedOn", "2027-08-16")), HttpStatusCode.OK);

        (await old.GradeOfAsync(two.Learner)).GetProperty("grade").GetInt32().Should().Be(Grade);
        await GiveAsync(old, "2027-08-16");
        (await old.GradeOfAsync(two.Learner)).GetProperty("grade").ValueKind.Should().Be(JsonValueKind.Null, "they were back that day");
    }

    [Fact]
    public async Task The_work_of_both_stays_and_of_the_section_between_them_counts_together()
    {
        var two = await TwoSectionsAsync(withItems: false);
        var (old, now, school) = (two.Old, two.New, two.School);
        async Task GiveAsync(ClassRecord record, string component, decimal highest, string on, decimal? points)
        {
            var item = await school.AddAsync(record.Teacher, SchoolTypes.ClassRecordItem, new { Class = record.Id, record.Term, Component = component, Title = "Sample", HighestPossibleScore = highest, GivenOn = on });
            if (points is { } p)
            {
                await ShouldBeAsync(await record.SaveAsync(record.Teacher, Row(item, two.Learner, p)), HttpStatusCode.OK);
            }
        }

        await GiveAsync(old, "written-work", 20m, "2027-07-01", 18m);
        await GiveAsync(old, "performance-task", 50m, "2027-07-02", 45m);
        await GiveAsync(old, "summative-test-1", 30m, "2027-07-20", 24m);
        await MoveAsync(two, "2027-08-02");
        await GiveAsync(old, "written-work", 40m, "2027-08-10", null);
        await GiveAsync(now, "written-work", 40m, "2027-07-05", null);
        await GiveAsync(now, "written-work", 30m, "2027-08-10", 22m);
        await GiveAsync(now, "summative-test-2", 30m, "2027-08-12", 21m);
        await ShouldBeAsync(await school.UpdateAsync(school.Registrar, two.Learner, ("Section", school.Section), ("MovedOn", "2027-08-16")), HttpStatusCode.OK);
        await GiveAsync(now, "performance-task", 40m, "2027-08-20", null);
        await GiveAsync(old, "term-examination", 50m, "2027-09-01", 45m);

        await ShouldBeAsync(await DecideAsync(two, school.Principal, "both-sections", old.Id), HttpStatusCode.OK);

        (await old.GradeOfAsync(two.Learner)).GetProperty("grade").GetInt32().Should().Be(Grade);
        // Work of the first stay was theirs to do, so the grade waits for its score.
        await GiveAsync(old, "written-work", 10m, "2027-07-06", null);
        (await old.GradeOfAsync(two.Learner)).GetProperty("grade").ValueKind.Should().Be(JsonValueKind.Null);
    }

    [Fact]
    public async Task A_learner_who_leaves_the_school_keeps_the_grades_and_has_them_again_when_coming_back_that_year()
    {
        var two = await TwoSectionsAsync();
        await two.Old.FillAsync(two.Learner);
        await ShouldBeAsync(await two.Old.LockAsync(two.Old.Teacher), HttpStatusCode.OK);
        await ShouldBeAsync(await StepAsync(two.School.Registrar, two.Learner, "TransferredOut", "2027-09-20", "Sample move"), HttpStatusCode.OK);

        var left = await RowOfAsync(two.Old, two.Learner);
        left.GetProperty("status").GetString().Should().Be("TransferredOut");
        left.GetProperty("leftOn").GetString().Should().Be("2027-09-20");
        left.GetProperty("grades")[0].GetProperty("grade").GetInt32().Should().Be(Grade);
        (await ShouldBeAsync(await two.School.UpdateAsync(two.School.Registrar, two.Learner, ("Section", two.NewSection)), HttpStatusCode.BadRequest))
            .Should().Contain("not enrolled any more");

        var learner = Guid.Parse((await two.School.StoredAsync(two.Learner))!.Data["Learner"].ToString()!);
        var again = await two.School.EnrolAsync(learner, two.NewSection, on: "2027-10-04");

        (await two.New.GradeOfAsync(again)).GetProperty("grade").GetInt32().Should().Be(Grade);
    }

    [Fact]
    public async Task The_old_class_may_still_enter_what_the_learner_did_there_unless_the_term_is_locked_where_they_are()
    {
        var two = await TwoSectionsAsync();
        await two.Old.FillAsync(two.Learner);
        await ShouldBeAsync(await two.Old.LockAsync(two.Old.Teacher), HttpStatusCode.OK);
        await MoveAsync(two, "2027-08-02");
        await ShouldBeAsync(await two.Old.ReopenAsync(two.School.Principal), HttpStatusCode.OK);
        (await two.New.GradeOfAsync(two.Learner)).GetProperty("needsDecision").GetBoolean().Should().BeTrue("the term is open again where the scores are");
        var late = await two.School.AddAsync(two.Old.Teacher, SchoolTypes.ClassRecordItem, new
        {
            Class = two.Old.Id, two.Old.Term, Component = "written-work", Title = "Sample late quiz", HighestPossibleScore = 10, GivenOn = "2027-08-02",
        });

        (await ShouldBeAsync(await two.Old.SaveAsync(two.Old.Teacher, Row(late, two.Learner, 5m)), HttpStatusCode.BadRequest)).Should().Contain("2 Aug 2027");
        await ShouldBeAsync(await two.Old.SaveAsync(two.Old.Teacher, Row(two.Old.Items[2], two.Learner, 50m, 45m)), HttpStatusCode.OK);
        await ShouldBeAsync(await two.Old.LockAsync(two.Old.Teacher), HttpStatusCode.OK);
        (await two.New.GradeOfAsync(two.Learner)).GetProperty("grade").GetInt32().Should().Be(90);

        await ShouldBeAsync(await two.New.LockAsync(two.New.Teacher), HttpStatusCode.OK);
        await ShouldBeAsync(await two.Old.ReopenAsync(two.School.Principal), HttpStatusCode.OK);
        (await ShouldBeAsync(await two.Old.SaveAsync(two.Old.Teacher, Row(two.Old.Items[2], two.Learner, 45m, 50m)), HttpStatusCode.BadRequest))
            .Should().Contain("locked in the section the learner is in now");
    }

    [Fact]
    public async Task A_learning_area_the_new_section_does_not_teach_stays_until_the_head_leaves_it_out()
    {
        var two = await TwoSectionsAsync();
        var only = await ClassRecord.StartAsync(two.School, two.Old.Teacher, "SAMPLE-ONLY-THERE");
        await only.FillAsync(two.Learner);
        await ShouldBeAsync(await only.LockAsync(only.Teacher), HttpStatusCode.OK);
        await MoveAsync(two, "2027-08-02");

        var (sheet, term) = await SheetAsync(two);
        var area = sheet.Areas(two.Learner).Should().HaveCount(2).And.ContainSingle(a => a.Area == "Sample subject SAMPLE-ONLY-THERE").Subject;
        sheet.TermOf(area.Classes[0], two.Learner, term).Mark.Grade.Should().Be(Grade);
        sheet.YearEndOf(two.Learner).Average.Reasons.Should().Contain(r => r.Contains("SAMPLE-ONLY-THERE"), "it is not finished");

        await ShouldBeAsync(await DecideAsync(two, two.School.Principal, "this-section", only.Id), HttpStatusCode.BadRequest);
        await ShouldBeAsync(await DecideAsync(two, two.School.Principal, "not-counted", only.Id), HttpStatusCode.OK);

        (sheet, _) = await SheetAsync(two);
        var end = sheet.YearEndOf(two.Learner);
        end.Average.Reasons.Should().NotBeEmpty().And.NotContain(r => r.Contains("SAMPLE-ONLY-THERE"));
        string.Join(' ', end.Areas.Single(a => a.Area == "Sample subject SAMPLE-ONLY-THERE").Final.Reasons).Should().Contain("does not count");
    }

    [Fact]
    public async Task The_day_of_a_move_can_be_put_right_and_where_the_learner_was_is_the_servers_to_say()
    {
        var two = await TwoSectionsAsync();
        var (school, enrolment) = (two.School, two.Learner);
        (await ShouldBeAsync(await MovedAsync(two, "2027-06-01"), HttpStatusCode.BadRequest)).Should().Contain("14 Jun 2027");
        await ShouldBeAsync(await school.UpdateAsync(school.Registrar, enrolment, ("SectionsBefore", $"{Guid.NewGuid()}|2027-07-01"), ("MovedOn", "2027-07-01")), HttpStatusCode.OK);
        (await school.StoredAsync(enrolment))!.Data.Should().NotContainKeys("SectionsBefore", "MovedOn");

        await MoveAsync(two, "2027-08-02");
        await ShouldBeAsync(await school.UpdateAsync(school.Registrar, enrolment, ("MovedOn", "2027-08-04")), HttpStatusCode.OK);

        (await ListedAsync(two.Old.Teacher, $"/api/schools/classes/{two.Old.Id}/learners", enrolment)).GetProperty("leftOn").GetString().Should().Be("2027-08-04");
        object Mark(string day) => new { Enrolment = enrolment, school.Section, Day = day, Mark = "absent" };
        await ShouldBeAsync(await CreateAsync(school.Teacher, SchoolTypes.AttendanceDay, Mark("2027-08-03")), HttpStatusCode.OK);
        await ShouldBeAsync(await CreateAsync(school.Teacher, SchoolTypes.AttendanceDay, Mark("2027-08-04")), HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task Putting_an_older_version_back_does_not_undo_a_move_and_a_wrong_choice_of_the_same_day_does()
    {
        var two = await TwoSectionsAsync();
        var (school, enrolment) = (two.School, two.Learner);
        Guid asItWas;
        await using (var session = host.OpenSession(school.Slug))
        {
            asItWas = (await session.Events.FetchStreamAsync(enrolment, token: Ct)).Last(e => e.Data is ContentUpdated or ContentCreated).Id;
        }

        await MoveAsync(two, "2027-08-02");
        await ShouldBeAsync(await CreateAsync(two.New.Teacher, SchoolTypes.AttendanceDay, new { Enrolment = enrolment, Section = two.NewSection, Day = "2027-08-03", Mark = "present" }), HttpStatusCode.OK);

        (await ShouldBeAsync(await (await school.SuperAdminAsync()).PostAsync($"/api/contents/{enrolment}/rollback/{asItWas}", null, Ct), HttpStatusCode.BadRequest))
            .Should().Contain("Make a new move: give the section and the first day");
        (await school.StoredAsync(enrolment))!.Data["Section"].Should().Be(two.NewSection.ToString());
        (await ShouldBeAsync(await school.UpdateAsync(school.Registrar, enrolment, ("Section", school.Section)), HttpStatusCode.BadRequest)).Should().Contain("Make a new move");
        await ShouldBeAsync(await school.UpdateAsync(school.Registrar, enrolment, ("Section", school.Section), ("MovedOn", "2027-08-04")), HttpStatusCode.OK);

        var other = await school.EnrolAsync(await school.AddLearnerAsync("Mali"));
        await ShouldBeAsync(await school.UpdateAsync(school.Registrar, other, ("Section", two.NewSection), ("MovedOn", "2027-08-02")), HttpStatusCode.OK);
        await ShouldBeAsync(await school.UpdateAsync(school.Registrar, other, ("Section", school.Section)), HttpStatusCode.OK, "nothing was recorded there, so they never went");
        (await school.StoredAsync(other))!.Data.Should().NotContainKeys("SectionsBefore", "MovedOn");
    }

    [Fact]
    public async Task The_teacher_of_a_section_a_learner_left_can_still_correct_a_rating_and_the_question_to_the_head_says_ratings()
    {
        var school = await TestSchool.OpenAsync(host);
        var later = await school.AddTermAsync(2, "2027-09-13", "2027-12-17");
        var newTeacher = await school.SignInAsync(SchoolRoles.Teacher);
        var (from, to) = (await school.AddSectionAsync("Sample Sampaguita", school.Teacher, grade: 1), await school.AddSectionAsync("Sample Ilang", newTeacher, grade: 1));
        var old = await school.AddClassAsync(from, school.Teacher, "SAMPLE-R", null, ("WeightGroup", "academic"));
        await school.AddAsync(school.Registrar, SchoolTypes.Class, new
        {
            Subject = (await school.StoredAsync(old))!.Data["Subject"], Section = to, Teacher = UserIdOf(newTeacher), WeightGroup = "academic",
        });
        var learner = await school.EnrolAsync(await school.AddLearnerAsync(), from, 1);
        var rating = await school.AddAsync(school.Teacher, SchoolTypes.LearningRating, new { Class = old, school.Term, Enrolment = learner, Code = "B" });
        await ShouldBeAsync(await school.UpdateAsync(school.Registrar, learner, ("Section", to), ("MovedOn", "2027-08-02")), HttpStatusCode.OK);

        await ShouldBeAsync(await school.UpdateAsync(school.Teacher, rating, ("Code", "C")), HttpStatusCode.OK);
        (await ShouldBeAsync(await CreateAsync(school.Teacher, SchoolTypes.LearningRating, new { Class = old, Term = later, Enrolment = learner, Code = "C" }), HttpStatusCode.BadRequest))
            .Should().Contain("before this term began");

        var grade = (await ReadAsync(school.Principal, $"/api/schools/sections/{to}/grades?termId={school.Term}")).GetProperty("learners")[0].GetProperty("grades")[0].GetRawText();
        grade.Should().Contain("ratings for this term in Sample Sampaguita").And.Contain("which ratings count").And.NotContain("scores for this term");
    }

    private sealed record Two(TestSchool School, Guid Learner, ClassRecord Old, ClassRecord New, Guid NewSection);

    /// <summary>Two sections of one grade level that both have the same subject, each with a teacher of its own, and a learner in the first.</summary>
    private async Task<Two> TwoSectionsAsync(bool withItems = true)
    {
        var school = await TestSchool.OpenAsync(host);
        var newTeacher = await school.SignInAsync(SchoolRoles.Teacher);
        var section = await school.AddSectionAsync("Sample Molave", newTeacher);
        var old = await school.AddClassAsync(school.Section, school.Teacher, "SAMPLE-A", null, ("WeightGroup", "academic"));
        var now = await school.AddAsync(school.Registrar, SchoolTypes.Class, new
        {
            Subject = (await school.StoredAsync(old))!.Data["Subject"], Section = section, Teacher = UserIdOf(newTeacher), WeightGroup = "academic",
        });
        var learner = await school.EnrolAsync(await school.AddLearnerAsync());
        return new Two(
            school, learner, await ClassRecord.StartAsync(school, school.Teacher, taught: old, withItems: withItems),
            await ClassRecord.StartAsync(school, newTeacher, taught: now, withItems: withItems), section);
    }

    private static Task<HttpResponseMessage> MovedAsync(Two two, string on) =>
        two.School.UpdateAsync(two.School.Registrar, two.Learner, ("Section", two.NewSection), ("MovedOn", on));

    private static async Task MoveAsync(Two two, string on) => await ShouldBeAsync(await MovedAsync(two, on), HttpStatusCode.OK);

    private static Task<HttpResponseMessage> DecideAsync(Two two, HttpClient by, string choice, Guid? taught = null) => CreateAsync(by, SchoolTypes.MovedTermDecision, new
    {
        Class = taught ?? two.New.Id, two.New.Term, Enrolment = two.Learner, Choice = choice, Reason = "Sample reason",
    });

    private async Task<(GradeSheet Sheet, SheetTerm Term)> SheetAsync(Two two)
    {
        await using var session = host.OpenSession(two.School.Slug);
        var sheet = await new GradeSheets(session).OfSectionAsync((await session.LoadAsync<Content>(two.NewSection, Ct))!, null, Ct);
        return (sheet, sheet.Terms.Single());
    }

    private static async Task<JsonElement> RowOfAsync(ClassRecord record, Guid enrolment) =>
        (await ReadAsync(record.Teacher, $"/api/schools/classes/{record.Id}/grades?termId={record.Term}")).GetProperty("learners").EnumerateArray()
            .Single(l => l.GetProperty("enrolmentId").GetGuid() == enrolment);

    private static async Task<JsonElement> ListedAsync(HttpClient caller, string path, Guid enrolment) =>
        (await ReadAsync(caller, path)).GetProperty("items").EnumerateArray().Single(l => l.GetProperty("enrolmentId").GetGuid() == enrolment);

    private static Guid Id(string body) => JsonDocument.Parse(body).RootElement.GetProperty("id").GetGuid();

    private static IEnumerable<string> Strings(JsonElement from, string name) => from.GetProperty(name).EnumerateArray().Select(e => e.GetString()!);
}
