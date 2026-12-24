using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using barakoCMS.Models;
using FluentAssertions;
using Marten;
using PhSchool.Module.ContentTypes;
using PhSchool.Module.Roles;
using PhSchool.Rules.Forms.Workbooks;
using Xunit;
using static PhSchool.Module.Tests.TestSchool;
using static PhSchool.Module.Tests.YearSchool;

namespace PhSchool.Module.Tests;

[Collection(nameof(SchoolCollection))]
public class ReportCardTests(SchoolHost host)
{
    private const string Reading = "Sample Reading";
    private const string Numbers = "Sample Numbers";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task An_issued_card_stays_as_it_was_given_and_shows_what_differs_after_a_correction()
    {
        var year = await StartAsync(host, 7, Reading);
        var school = year.School;
        var learner = await year.EnrolAsync();
        var record = await ClassRecord.StartAsync(school, taught: year.Classes[Reading]);
        await record.FillAsync(learner);
        await ShouldBeAsync(await record.LockAsync(school.Teacher), HttpStatusCode.OK);

        var issued = await AnswerAsync(await IssueAsync(school.Registrar, learner, 1, "Sample comment"));
        issued.GetProperty("version").GetInt32().Should().Be(1);
        issued.GetProperty("by").GetGuid().Should().Be(UserIdOf(school.Registrar));
        Texts(RowOf(issued.GetProperty("card"), Reading), "terms").Should().Equal("85", "", "");
        issued.GetProperty("card").GetProperty("comment").GetString().Should().Be("Sample comment");

        await ShouldBeAsync(await record.ReopenAsync(school.Principal), HttpStatusCode.OK);
        await ShouldBeAsync(await record.SaveAsync(school.Teacher, ClassRecord.Row(record.Items[2], learner, 50m, 45m)), HttpStatusCode.OK);
        await ShouldBeAsync(await record.LockAsync(school.Teacher), HttpStatusCode.OK);
        var after = (await ReadAsync(school.Auditor, $"/api/schools/enrolments/{learner}/report-cards")).GetProperty("issued").EnumerateArray().Should().ContainSingle().Subject;
        Texts(RowOf(after.GetProperty("card"), Reading), "terms").Should().Equal("85", "", "");
        after.GetProperty("differences").EnumerateArray().Select(d => string.Join('|', d.GetProperty("where"), d.GetProperty("was"), d.GetProperty("now")))
            .Should().Equal("Sample Reading, term 1|85|90", "Sample Reading, descriptor|Benchmarking|Advancing");

        (await FileAsync(school.Registrar, issued)).Should().Contain("85").And.Contain(c => c.Contains("Sample comment")).And.NotContain("90");
        var second = await AnswerAsync(await IssueAsync(school.Registrar, learner, 1));
        second.GetProperty("version").GetInt32().Should().Be(2);
        (await FileAsync(school.Registrar, second)).Should().Contain("90");
        (await FileAsync(school.Registrar, issued)).Should().NotContain("90");
    }

    [Fact]
    public async Task An_unpaid_account_is_told_and_never_stops_a_card()
    {
        var year = await StartAsync(host, 7, Reading);
        var learner = await year.EnrolAsync();
        await year.GradeAsync(learner, Reading, 88);

        var statement = await ReadAsync(year.School.Registrar, $"/api/schools/learners/{(await year.School.StoredAsync(learner))!.Data["Learner"]}/release");
        var issued = await AnswerAsync(await IssueAsync(year.School.Registrar, learner, 1));

        issued.GetProperty("release").GetProperty("mayWithhold").GetString().Should().Be(statement.GetProperty("mayWithhold").GetString()).And.NotBe("Yes");
        issued.GetProperty("release").GetProperty("reason").GetString().Should().NotBeEmpty();
    }

    [Fact]
    public async Task Nobody_says_what_a_card_holds_and_nobody_changes_or_removes_one()
    {
        var year = await StartAsync(host, 7, Reading);
        var school = year.School;
        var learner = await year.EnrolAsync();
        await year.GradeAsync(learner, Reading, 88);

        var id = await school.AddAsync(school.Registrar, SchoolTypes.ReportCardIssue, new
        {
            Enrolment = learner, ThroughTerm = 1, Version = 7, By = Guid.NewGuid(), At = "2020-01-01", Card = "Sample forged card",
        });
        var stored = (await school.StoredAsync(id))!.Data;
        stored["Version"].Should().Be(1L);
        stored["By"].ToString().Should().Be(UserIdOf(school.Registrar).ToString());
        stored["Card"].ToString().Should().StartWith("{").And.NotContain("forged");
        stored["At"].ToString().Should().NotStartWith("2020");

        // Core drops a hidden field a registrar sends. An administrator may send one, and the server still writes its own.
        var byAdmin = await school.AddAsync(school.Admin, SchoolTypes.ReportCardIssue, new { Enrolment = learner, ThroughTerm = 1, Card = "Sample forged card" });
        (await school.StoredAsync(byAdmin))!.Data["Card"].ToString().Should().StartWith("{").And.NotContain("forged");

        await ShouldBeAsync(await school.UpdateAsync(school.Registrar, id, ("Comment", "Sample")), HttpStatusCode.Forbidden);
        (await school.UpdateAsync(school.Admin, id, ("Comment", "Sample"))).IsSuccessStatusCode.Should().BeFalse();
        (await school.Admin.DeleteAsync($"/api/contents/{id}/erase", Ct)).IsSuccessStatusCode.Should().BeFalse();
        (await school.StoredAsync(id))!.Data["Card"].Should().Be(stored["Card"]);
        await ShouldBeAsync(await school.Principal.GetAsync($"/api/contents/{id}", Ct), HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task Only_the_registrar_issues_and_only_the_adviser_and_the_office_look_at_a_draft()
    {
        var year = await StartAsync(host, 7, Reading);
        var school = year.School;
        var learner = await year.EnrolAsync();
        await year.GradeAsync(learner, Reading, 88);

        foreach (var by in new[] { school.Teacher, school.Principal, school.Auditor, school.Cashier, school.HealthOfficer })
        {
            await ShouldBeAsync(await IssueAsync(by, learner, 1), HttpStatusCode.Forbidden);
        }

        var issued = await AnswerAsync(await IssueAsync(school.Registrar, learner, 1));
        foreach (var by in new[] { school.Teacher, school.Principal, school.Auditor, school.Registrar })
        {
            (await year.DraftAsync(learner, 1, by)).GetProperty("card").GetProperty("displayName").GetString().Should().Be("Halimbawa, Subok");
        }

        await ShouldBeAsync(await (await school.SignInAsync(SchoolRoles.Teacher)).GetAsync($"/api/schools/enrolments/{learner}/report-card?throughTerm=1", Ct), HttpStatusCode.NotFound);
        await ShouldBeAsync(await school.Cashier.GetAsync($"/api/schools/enrolments/{learner}/report-card?throughTerm=1", Ct), HttpStatusCode.Forbidden);
        foreach (var by in new[] { school.Teacher, school.Cashier, school.HealthOfficer })
        {
            await ShouldBeAsync(await by.GetAsync($"/api/schools/enrolments/{learner}/report-cards", Ct), HttpStatusCode.Forbidden);
            await ShouldBeAsync(await by.GetAsync(issued.GetProperty("file").GetString(), Ct), HttpStatusCode.Forbidden);
        }
    }

    [Fact]
    public async Task Cards_issued_at_the_same_moment_get_a_version_each()
    {
        var year = await StartAsync(host, 7, Reading);
        var learner = await year.EnrolAsync();
        await year.GradeAsync(learner, Reading, 88);

        var answers = await Task.WhenAll(Enumerable.Range(0, 6).Select(_ => IssueAsync(year.School.Registrar, learner, 1)));

        var versions = new List<int>();
        foreach (var answer in answers)
        {
            versions.Add((await AnswerAsync(answer)).GetProperty("version").GetInt32());
        }

        versions.Should().BeEquivalentTo([1, 2, 3, 4, 5, 6]);
    }

    [Fact]
    public async Task The_card_of_the_last_term_has_final_grades_the_average_the_attendance_and_the_promotion()
    {
        var year = await StartAsync(host, 7, Reading, Numbers);
        var learner = await year.EnrolAsync();
        // By hand: 263 / 3 = 87.67, which is 88. 246 / 3 = 82. (88 + 82) / 2 = 85.
        await year.GradeAsync(learner, Reading, 85, 90, 88);
        await year.GradeAsync(learner, Numbers, 80, 82, 84);
        await year.AttendAsync(learner, absent: 1);
        await year.LockAsync();

        var card = (await year.DraftAsync(learner, 3)).GetProperty("card");

        RowOf(card, Reading).GetProperty("final").GetString().Should().Be("88");
        RowOf(card, Numbers).GetProperty("final").GetString().Should().Be("82");
        Texts(RowOf(card, Reading), "terms").Should().Equal("85*", "90*", "88*");
        card.GetProperty("generalAverage").GetString().Should().Be("85");
        card.GetProperty("remark").GetString().Should().Be("Promoted");
        card.GetProperty("attendance").EnumerateArray().Select(t => (t.GetProperty("present").GetDecimal(), t.GetProperty("absent").GetDecimal())).Should().Equal((1m, 1m), (2m, 0m), (2m, 0m));
    }

    [Fact]
    public async Task Nothing_of_a_term_that_is_not_locked_is_on_a_card_and_no_average_or_promotion_comes_from_it()
    {
        var year = await StartAsync(host, 7, Reading, Numbers);
        var learner = await year.EnrolAsync();
        await year.GradeAsync(learner, Reading, 85, 90, 88);
        await year.GradeAsync(learner, Numbers, 80, 82, 84);
        await year.LockAsync(2);
        await ShouldBeAsync(await year.LockAsync(year.Classes[Reading], year.Terms[2]), HttpStatusCode.OK);

        var issued = await AnswerAsync(await IssueAsync(year.School.Registrar, learner, 3));

        var card = issued.GetProperty("card");
        Texts(RowOf(card, Numbers), "terms").Should().Equal("80*", "82*", "");
        RowOf(card, Numbers).GetProperty("final").GetString().Should().BeEmpty();
        RowOf(card, Reading).GetProperty("final").GetString().Should().Be("88");
        card.GetProperty("generalAverage").GetString().Should().BeEmpty();
        card.GetProperty("remark").GetString().Should().BeEmpty();
        Texts(issued, "forStaff").Should().Contain("Term 3 is not locked for Sample Numbers, so no grade of it is on this card.");
        var end = (await ReadAsync(year.School.Teacher, $"/api/schools/sections/{year.Section}/grades")).GetProperty("learners")[0].GetProperty("yearEnd");
        end.GetProperty("generalAverage").ValueKind.Should().Be(JsonValueKind.Null);

        await ShouldBeAsync(await year.LockAsync(year.Classes[Numbers], year.Terms[2]), HttpStatusCode.OK);
        (await year.DraftAsync(learner, 3)).GetProperty("card").GetProperty("generalAverage").GetString().Should().Be("85");
        await ShouldBeAsync(await year.ReopenAsync(year.Classes[Reading], year.Terms[0]), HttpStatusCode.OK);
        (await year.DraftAsync(learner, 3)).GetProperty("card").GetProperty("generalAverage").GetString().Should().BeEmpty("one term is open again");
    }

    [Fact]
    public async Task The_remark_is_blank_while_a_decision_is_not_used_or_the_absences_are_already_too_many()
    {
        var year = await StartAsync(host, 7, Reading);
        var school = year.School;
        var (decided, absent, fine) = (await year.EnrolAsync("Pasya"), await year.EnrolAsync("Liban"), await year.EnrolAsync("Ayos"));
        foreach (var learner in new[] { decided, absent, fine })
        {
            await year.GradeAsync(learner, Reading, 85, 85, 85);
        }

        async Task MarkAsync(Guid learner, string day, string mark) => await school.AddAsync(school.Teacher, SchoolTypes.AttendanceDay, new { Enrolment = learner, year.Section, Day = day, Mark = mark });
        await MarkAsync(decided, "2027-07-01", "present");
        await MarkAsync(absent, "2027-07-01", "absent");
        await MarkAsync(absent, "2027-07-02", "absent");
        await MarkAsync(fine, "2027-07-01", "absent");
        await year.LockAsync();
        var decision = JsonDocument.Parse(await ShouldBeAsync(await year.DecideAsync(decided, "absences", ("Exempted", false)), HttpStatusCode.OK)).RootElement.GetProperty("id").GetGuid();
        async Task<(string? Remark, string Staff)> OfAsync(Guid learner)
        {
            var draft = await year.DraftAsync(learner, 3);
            return (draft.GetProperty("card").GetProperty("remark").GetString(), string.Join('\n', Texts(draft, "forStaff")));
        }

        // No credit was decided, and only one of six class days is marked.
        var one = await OfAsync(decided);
        one.Remark.Should().BeEmpty();
        one.Staff.Should().Contain("decision of 5 Apr 2028 about absences is not used until the attendance of every term is complete");
        // Two of six are over a fifth, whatever the four days without a mark are.
        var two = await OfAsync(absent);
        two.Remark.Should().BeEmpty();
        two.Staff.Should().Contain("absent on 2 of 6 class days");
        // One of six is not.
        (await OfAsync(fine)).Remark.Should().Be("Promoted");

        await ShouldBeAsync(await school.UpdateAsync(school.Principal, decision, ("Cancelled", true)), HttpStatusCode.OK);
        (await OfAsync(decided)).Remark.Should().Be("Promoted");
    }

    [Fact]
    public async Task A_decision_the_attendance_does_not_need_leaves_the_remark_blank_and_says_why()
    {
        var year = await StartAsync(host, 7, Reading);
        var learner = await year.EnrolAsync();
        await year.GradeAsync(learner, Reading, 85, 85, 85);
        var other = await year.EnrolAsync("Iba");
        await year.AttendAsync(learner, absent: 2);
        await year.AttendAsync(other);
        var decision = JsonDocument.Parse(await ShouldBeAsync(await year.DecideAsync(learner, "absences", ("Exempted", false)), HttpStatusCode.OK)).RootElement.GetProperty("id").GetGuid();
        (await ShouldBeAsync(await year.DecideAsync(other, "absences", ("Exempted", false)), HttpStatusCode.BadRequest)).Should().Contain("nothing to decide");
        // One of the two days was marked by mistake.
        await using (var session = host.OpenSession(year.School.Slug))
        {
            var wrong = (await session.Query<Content>().Where(c => c.ContentType == SchoolTypes.AttendanceDay).ToListAsync(Ct))
                .First(c => c.Data["Mark"].ToString() == "absent" && c.Data["Enrolment"].ToString() == learner.ToString());
            await ShouldBeAsync(await year.School.UpdateAsync(year.School.Teacher, wrong.Id, ("Mark", "present")), HttpStatusCode.OK);
        }

        await year.LockAsync();
        var draft = await year.DraftAsync(learner, 3);

        draft.GetProperty("card").GetProperty("remark").GetString().Should().BeEmpty();
        Texts(draft, "forStaff").Should().Contain(n => n.Contains("decision of 5 Apr 2028") && n.Contains("not over the limit") && n.Contains("can cancel it"));
        await ShouldBeAsync(await year.School.UpdateAsync(year.School.Principal, decision, ("Cancelled", true)), HttpStatusCode.OK);
        (await year.DraftAsync(learner, 3)).GetProperty("card").GetProperty("remark").GetString().Should().Be("Promoted");
    }

    [Fact]
    public async Task A_mark_or_a_decision_that_would_stop_a_card_later_is_refused_and_one_that_lost_its_use_stops_nothing()
    {
        const string third = "Sample Values";
        var year = await StartAsync(host, 7, Reading, Numbers, third);
        var (many, two, passed) = (await year.EnrolAsync("Tatlo"), await year.EnrolAsync("Dalawa"), await year.EnrolAsync("Pasado"));
        foreach (var (learner, failed) in new[] { (many, 3), (two, 2), (passed, 0) })
        {
            foreach (var (area, i) in new[] { Reading, Numbers, third }.Select((a, i) => (a, i)))
            {
                await year.GradeAsync(learner, area, i < failed ? [70, 70, 70] : [85, 85, 85]);
            }
        }

        await year.LockAsync();
        (await ShouldBeAsync(await year.RemedyAsync(many, Reading), HttpStatusCode.BadRequest)).Should().Contain("3 learning areas failed").And.Contain("at most 2");
        (await ShouldBeAsync(await year.DecideAsync(passed, "promotion", ("Outcome", "retained")), HttpStatusCode.BadRequest)).Should().Contain("already settle");
        foreach (var (day, why) in new[] { ("2026-12-31", "from 1 Jan 2027 to 31 Aug 2028"), ("2028-06-02", "a day to come") })
        {
            (await ShouldBeAsync(await year.RemedyAsync(two, Reading, completedOn: day), HttpStatusCode.BadRequest)).Should().Contain(why);
            (await ShouldBeAsync(await year.DecideAsync(two, "absences", ("Exempted", false), ("DecidedOn", day)), HttpStatusCode.BadRequest)).Should().Contain(why);
        }

        var mark = JsonDocument.Parse(await ShouldBeAsync(await year.RemedyAsync(two, Reading), HttpStatusCode.OK)).RootElement.GetProperty("id").GetGuid();
        var draft = await year.DraftAsync(two, 3);
        const string waits = "Remark: blank until Sample Numbers has a mark of the Summer Remedial Class too.";
        draft.GetProperty("card").GetProperty("remark").GetString().Should().BeEmpty();
        Texts(draft.GetProperty("card"), "notes").Should().Contain(waits);
        Texts(draft, "forStaff").Should().Contain(waits);

        // The grades behind the mark are corrected, and it has nothing to remedy any more.
        foreach (var term in year.Terms)
        {
            await ShouldBeAsync(await year.ReopenAsync(year.Classes[Reading], term), HttpStatusCode.OK);
        }

        await using (var session = host.OpenSession(year.School.Slug))
        {
            var outside = (await session.Query<Content>().Where(c => c.ContentType == SchoolTypes.OutsideGrade).ToListAsync(Ct))
                .Where(c => c.Data["Enrolment"].ToString() == two.ToString() && c.Data["Class"].ToString() == year.Classes[Reading].ToString()).ToList();
            outside.Should().HaveCount(3);
            foreach (var grade in outside)
            {
                await ShouldBeAsync(await year.School.UpdateAsync(year.School.Registrar, grade.Id, ("Grade", 85)), HttpStatusCode.OK);
            }
        }

        foreach (var term in year.Terms)
        {
            await ShouldBeAsync(await year.LockAsync(year.Classes[Reading], term), HttpStatusCode.OK);
        }

        var after = await AnswerAsync(await IssueAsync(year.School.Registrar, two, 3));
        after.GetProperty("card").GetProperty("remark").GetString().Should().BeEmpty();
        Texts(after, "forStaff").Should().Contain(n => n.StartsWith("The Summer Remedial Class mark 80 of 30 May 2028 for Sample Reading is not used.") && n.Contains("The registrar can cancel it."));
        await ShouldBeAsync(await year.School.UpdateAsync(year.School.Registrar, mark, ("Cancelled", true)), HttpStatusCode.OK);
        (await year.DraftAsync(two, 3)).GetProperty("card").GetProperty("remark").GetString().Should().Be("For the Summer Remedial Class: Sample Numbers");
    }

    [Fact]
    public async Task A_card_prints_its_version_and_day_and_shows_every_printed_thing_that_changed()
    {
        var year = await StartAsync(host, 7, Reading);
        var school = year.School;
        var learner = await year.EnrolAsync();
        await year.GradeAsync(learner, Reading, 70, 70, 70);
        await year.LockAsync();
        async Task<JsonElement> OnAsync(string day)
        {
            using var then = year.Clock.On(day);
            return await AnswerAsync(await IssueAsync(school.Registrar, learner, 3));
        }

        var first = await OnAsync("2028-04-07");
        first.GetProperty("card").GetProperty("edition").GetString().Should().Be("version 1, issued on 7 Apr 2028");
        first.GetProperty("card").GetProperty("replaces").ValueKind.Should().Be(JsonValueKind.Null);
        (await FileAsync(school.Registrar, first)).Should().Contain(c => c.Contains("version 1, issued on 7 Apr 2028")).And.NotContain(c => c.Contains("Replaces"));
        (await year.DraftAsync(learner, 3)).GetProperty("card").GetProperty("edition").ValueKind.Should().Be(JsonValueKind.Null);

        await ShouldBeAsync(await year.RemedyAsync(learner, Reading), HttpStatusCode.OK);
        await using (var session = host.OpenSession(school.Slug))
        {
            var profile = await session.Query<Content>().Where(c => c.ContentType == SchoolTypes.Profile).SingleAsync(Ct);
            await ShouldBeAsync(await school.UpdateAsync(school.Principal, profile.Id, ("Name", "Sample School of Bagong Isip"), ("SchoolHead", "Another Sample Head")), HttpStatusCode.OK);
        }

        await ShouldBeAsync(await school.UpdateAsync(school.Registrar, year.Section, ("AdviserName", "Sample New Adviser")), HttpStatusCode.OK);

        var issued = (await ReadAsync(school.Registrar, $"/api/schools/enrolments/{learner}/report-cards")).GetProperty("issued")[0];
        var changed = issued.GetProperty("differences").EnumerateArray().ToDictionary(d => d.GetProperty("where").GetString()!, d => d.GetProperty("now").GetString()!);
        changed.Keys.Should().BeEquivalentTo("School", "School head", "Adviser", "Notes", "Remark");
        changed["School"].Should().Be("Sample School of Bagong Isip");
        changed["School head"].Should().Be("Another Sample Head");
        changed["Notes"].Should().Contain("Summer Remedial Class 80");

        var second = await OnAsync("2028-06-02");
        second.GetProperty("card").GetProperty("replaces").GetString().Should().Be("Replaces version 1 of 7 Apr 2028.");
        (await FileAsync(school.Registrar, second)).Should().Contain(c => c.Contains("version 2, issued on 2 Jun 2028")).And.Contain(c => c.Contains("Replaces version 1 of 7 Apr 2028."));
    }

    [Fact]
    public async Task A_day_nobody_marked_leaves_the_attendance_blank_and_says_so()
    {
        var year = await StartAsync(host, 7, Reading);
        var learner = await year.EnrolAsync();
        await year.GradeAsync(learner, Reading, 85);
        await year.School.AddAsync(year.School.Teacher, SchoolTypes.AttendanceDay, new { Enrolment = learner, year.Section, Day = "2027-07-01", Mark = "present" });

        var draft = await year.DraftAsync(learner, 1);

        draft.GetProperty("card").GetProperty("attendance")[0].GetProperty("present").ValueKind.Should().Be(JsonValueKind.Null);
        Texts(draft, "forStaff").Should().Contain(n => n.StartsWith("Term 1: 1 day is marked and it has 2 class days"))
            .And.NotContain(n => n.StartsWith("Term 2") || n.StartsWith("Term 3"), "those terms are not on this card");
        Texts(await year.DraftAsync(learner, 2), "forStaff").Should().Contain(n => n.StartsWith("Term 2: no day is marked")).And.NotContain(n => n.StartsWith("Term 3"));
    }

    [Fact]
    public async Task What_staff_read_about_an_open_rule_says_the_other_answer_and_not_the_name_of_the_rule()
    {
        var year = await StartAsync(host, 7, Reading, Numbers);
        var learner = await year.EnrolAsync();
        await year.GradeAsync(learner, Reading, 85, 85, 85);
        await year.GradeAsync(learner, Numbers, 84, 84, 84);
        await year.LockAsync();

        // The average is 84.5, and whether a half goes up is open.
        var said = Texts(await year.DraftAsync(learner, 3), "forStaff");

        said.Should().ContainSingle(n => n.StartsWith("The general average 85 would be 84 with this answer: ")).Which.Should().EndWith(".").And.NotContain("(");
    }

    [Fact]
    public async Task Too_many_absences_wait_for_the_school_head_whose_decision_settles_the_year()
    {
        var year = await StartAsync(host, 7, Reading);
        var learner = await year.EnrolAsync();
        await year.GradeAsync(learner, Reading, 85, 85, 85);
        // Two of six class days are a third, and the limit is a fifth.
        await year.AttendAsync(learner, absent: 2);
        await year.LockAsync();
        async Task<string?> RemarkAsync() => (await year.DraftAsync(learner, 3)).GetProperty("card").GetProperty("remark").GetString();
        (await RemarkAsync()).Should().Be("For the school head to decide");

        (await ShouldBeAsync(await year.DecideAsync(learner, "absences", ("Exempted", true)), HttpStatusCode.BadRequest)).Should().Contain("document");
        await ShouldBeAsync(await year.DecideAsync(learner, "absences"), HttpStatusCode.BadRequest);
        var decided = JsonDocument.Parse(await ShouldBeAsync(await year.DecideAsync(learner, "absences", ("Exempted", false)), HttpStatusCode.OK)).RootElement.GetProperty("id").GetGuid();
        (await RemarkAsync()).Should().Be("Retained");
        var retained = await year.DraftAsync(learner, 3);
        RowOf(retained.GetProperty("card"), Reading).GetProperty("remark").GetString().Should().Be("Passed");
        Texts(retained.GetProperty("card"), "notes").Should().Contain(n => n.Contains("gave no credit for this year because of absences"));
        Texts(retained, "forStaff").Should().Contain(n => n.Contains("decided on 2028-04-05") && n.Contains("no credit"));
        await year.ChangeAsync(year.School.Principal, decided, ("Exempted", true), ("Document", "Sample medical certificate"));
        (await RemarkAsync()).Should().Be("Promoted");
        await ShouldBeAsync(await year.School.UpdateAsync(year.School.Principal, decided, ("Cancelled", true)), HttpStatusCode.OK);
        (await RemarkAsync()).Should().Be("For the school head to decide");
    }

    [Fact]
    public async Task A_failed_area_goes_to_the_remedial_class_and_its_mark_settles_the_year()
    {
        var year = await StartAsync(host, 7, Reading, Numbers);
        var school = year.School;
        var learner = await year.EnrolAsync();
        await year.GradeAsync(learner, Reading, 85, 85, 85);
        await year.GradeAsync(learner, Numbers, 70, 72);
        await year.LockAsync(2);
        Task<HttpResponseMessage> MarkAsync(string area) => year.RemedyAsync(learner, area);
        (await ShouldBeAsync(await MarkAsync(Numbers), HttpStatusCode.BadRequest)).Should().Contain("no final grade yet");
        await school.AddAsync(school.Registrar, SchoolTypes.OutsideGrade, new
        {
            Class = year.Classes[Numbers], Term = year.Terms[2], Enrolment = learner, School = "Sample Other School", Grade = 74, Evidence = "Sample report card",
        });
        (await ShouldBeAsync(await MarkAsync(Numbers), HttpStatusCode.BadRequest)).Should().Contain("not locked yet");
        await ShouldBeAsync(await year.LockAsync(year.Classes[Numbers], year.Terms[2]), HttpStatusCode.OK);
        await ShouldBeAsync(await year.LockAsync(year.Classes[Reading], year.Terms[2]), HttpStatusCode.OK);
        (await year.DraftAsync(learner, 3)).GetProperty("card").GetProperty("remark").GetString().Should().Be("For the Summer Remedial Class: Sample Numbers");
        (await ShouldBeAsync(await MarkAsync(Reading), HttpStatusCode.BadRequest)).Should().Contain("passed Sample Reading");

        await ShouldBeAsync(await MarkAsync(Numbers), HttpStatusCode.OK);

        // By hand: the final grade is 72, and (72 + 80) / 2 = 76, which passes.
        var card = (await year.DraftAsync(learner, 3)).GetProperty("card");
        card.GetProperty("remark").GetString().Should().Be("Promoted");
        Texts(card, "notes").Should().Contain(n => n.Contains("Sample Numbers: final grade 72, Summer Remedial Class 80, new final grade 76"));
    }

    [Fact]
    public async Task Grade_one_has_ratings_and_the_school_head_says_who_stays()
    {
        var year = await StartAsync(host, 1, Reading);
        var school = year.School;
        var learner = await year.EnrolAsync();
        foreach (var (term, code) in year.Terms.Zip(new[] { "B", "D", "A" }))
        {
            await school.AddAsync(school.Teacher, SchoolTypes.LearningRating, new { Class = year.Classes[Reading], Term = term, Enrolment = learner, Code = code, Narrative = $"Sample narrative {code}." });
        }

        await school.AddAsync(school.Teacher, SchoolTypes.YearEndRating, new { Class = year.Classes[Reading], Enrolment = learner, Code = "A" });
        await year.LockAsync(2);
        var open = RowOf((await year.DraftAsync(learner, 3)).GetProperty("card"), Reading);
        Texts(open, "terms").Should().Equal("B", "D", "");
        open.GetProperty("final").GetString().Should().BeEmpty("the last term is open");
        await ShouldBeAsync(await year.LockAsync(year.Classes[Reading], year.Terms[2]), HttpStatusCode.OK);
        var draft = await year.DraftAsync(learner, 3);
        var row = RowOf(draft.GetProperty("card"), Reading);
        Texts(row, "terms").Should().Equal("B", "D", "A");
        row.GetProperty("final").GetString().Should().Be("A");
        row.GetProperty("remark").GetString().Should().Be("Sample narrative A.");
        Texts(draft, "forStaff").Should().Contain(n => n.Contains("has not recorded whether this learner stays"));

        (await ShouldBeAsync(await year.DecideAsync(learner, "retention", ("Retain", true)), HttpStatusCode.BadRequest)).Should().Contain("interventions").And.Contain("parents");
        await ShouldBeAsync(await year.DecideAsync(learner, "promotion", ("Outcome", "promoted")), HttpStatusCode.BadRequest);
        await ShouldBeAsync(await year.DecideAsync(learner, "retention", ("Retain", true), ("Interventions", "Sample tutoring"), ("ParentsConsultedOn", "2028-03-04")), HttpStatusCode.OK);
        Texts(await year.DraftAsync(learner, 3), "forStaff").Should().NotContain(n => n.Contains("has not recorded whether this learner stays"));
    }

    [Fact]
    public async Task A_decision_that_a_grade_one_learner_stays_is_on_the_card_and_staff_see_when_it_is_not_used()
    {
        var year = await StartAsync(host, 1, Reading);
        var learner = await year.EnrolAsync();
        await ShouldBeAsync(
            await year.DecideAsync(learner, "retention", ("Retain", true), ("Interventions", "Sample tutoring"), ("ParentsConsultedOn", "2028-03-04")), HttpStatusCode.OK);
        const string stays = "After it met the parents, the school recommends that the learner stays in Grade 1 for another year.";
        Texts((await year.DraftAsync(learner, 3)).GetProperty("card"), "notes").Should().Contain(stays);

        // Two of six class days are over the limit, and nobody has decided what that means.
        await year.AttendAsync(learner, absent: 2);

        var draft = await year.DraftAsync(learner, 3);
        Texts(draft.GetProperty("card"), "notes").Should().NotBeEmpty().And.NotContain(stays);
        Texts(draft, "forStaff").Should().Contain(n => n.StartsWith("The school head's decision about staying in the grade level is not used.") && n.Contains("over the limit of absences"));
    }

    [Fact]
    public async Task Nothing_is_recorded_for_a_term_a_learning_area_is_not_taught_in()
    {
        var year = await StartAsync(host, 7, Reading);
        var school = year.School;
        var learner = await year.EnrolAsync();
        var part = await school.AddClassAsync(year.Section, school.Teacher, "SAMPLE-PART", "Sample Part of the Year", ("WeightGroup", "academic"), ("TermsTaught", "1,3"));
        object Brought(int term) => new { Class = part, Term = year.Terms[term - 1], Enrolment = learner, School = "Sample Other School", Grade = 88, Evidence = "Sample report card" };

        await ShouldBeAsync(await CreateAsync(school.Registrar, SchoolTypes.OutsideGrade, Brought(1)), HttpStatusCode.OK);
        (await ShouldBeAsync(await CreateAsync(school.Registrar, SchoolTypes.OutsideGrade, Brought(2)), HttpStatusCode.BadRequest)).Should().Contain("not taught in term 2");
        (await ShouldBeAsync(await CreateAsync(school.Teacher, SchoolTypes.ClassRecordItem, new
        {
            Class = part, Term = year.Terms[1], Component = "written-work", Title = "Sample quiz", HighestPossibleScore = 20, GivenOn = "2027-10-01",
        }), HttpStatusCode.BadRequest)).Should().Contain("not taught in term 2");
    }

    [Fact]
    public async Task A_rating_typed_for_the_wrong_learner_is_taken_back_by_the_teacher_with_a_reason_while_the_term_is_open()
    {
        var year = await StartAsync(host, 1, Reading);
        var (school, taught) = (year.School, year.Classes[Reading]);
        var learner = await year.EnrolAsync();
        object Term(string code) => new { Class = taught, Term = year.Terms[2], Enrolment = learner, Code = code, Narrative = "Sample narrative." };
        var term = await school.AddAsync(school.Teacher, SchoolTypes.LearningRating, Term("B"));
        var whole = await school.AddAsync(school.Teacher, SchoolTypes.YearEndRating, new { Class = taught, Enrolment = learner, Code = "A" });
        async Task<JsonElement> ReadClassAsync() => await ReadAsync(school.Teacher, $"/api/schools/classes/{taught}/grades?termId={year.Terms[2]}");
        Task<HttpResponseMessage> Clear(HttpClient by, string what, Guid id, string reason = "Sample wrong learner") => by.PostAsJsonAsync($"/api/schools/{what}/{id}/clear", new { reason }, Ct);

        var before = await ReadClassAsync();
        before.GetProperty("ratings").EnumerateArray().Select(r => r.GetProperty("code").GetString()).Should().Contain(["A", "B", "D"]).And.OnlyHaveUniqueItems();
        before.GetProperty("ratings").EnumerateArray().Should().OnlyContain(r => r.GetProperty("words").GetString()!.Length > 3);
        var row = before.GetProperty("learners")[0];
        row.GetProperty("yearEndRating").GetString().Should().Be("A");
        row.GetProperty("yearEndRatingId").GetGuid().Should().Be(whole);
        row.GetProperty("grades")[0].GetProperty("ratingId").GetGuid().Should().Be(term);

        foreach (var (what, id) in new[] { ("ratings", term), ("year-end-ratings", whole) })
        {
            await ShouldBeAsync(await Clear(await school.SignInAsync(SchoolRoles.Teacher), what, id), HttpStatusCode.NotFound);
            await ShouldBeAsync(await Clear(school.Principal, what, id), HttpStatusCode.Forbidden);
            await ShouldBeAsync(await Clear(school.Teacher, what, id, " "), HttpStatusCode.BadRequest);
            var cleared = await AnswerAsync(await Clear(school.Teacher, what, id));
            cleared.GetProperty("by").GetGuid().Should().Be(UserIdOf(school.Teacher));
            await ShouldBeAsync(await Clear(school.Teacher, what, id), HttpStatusCode.Conflict);
        }

        var after = (await ReadClassAsync()).GetProperty("learners")[0];
        after.GetProperty("yearEndRating").ValueKind.Should().Be(JsonValueKind.Null);
        after.GetProperty("yearEndRatingId").GetGuid().Should().Be(whole);
        after.GetProperty("grades")[0].GetProperty("rating").ValueKind.Should().Be(JsonValueKind.Null);
        (await school.StoredAsync(term))!.Data["Code"].Should().Be("B", "what was taken back stays readable");

        await ShouldBeAsync(await school.Teacher.PutAsJsonAsync($"/api/contents/{term}", new { data = Named(Term("D")) }, Ct), HttpStatusCode.OK);
        (await ReadClassAsync()).GetProperty("learners")[0].GetProperty("grades")[0].GetProperty("rating").GetProperty("code").GetString().Should().Be("D");
        await ShouldBeAsync(await school.UpdateAsync(school.Teacher, whole, ("Code", "B"), ("Cleared", false)), HttpStatusCode.OK);
        await ShouldBeAsync(await school.Teacher.PostAsync($"/api/schools/classes/{taught}/terms/{year.Terms[2]}/lock", null, Ct), HttpStatusCode.OK);
        (await ShouldBeAsync(await Clear(school.Teacher, "ratings", term), HttpStatusCode.BadRequest)).Should().Contain("locked");
        (await ShouldBeAsync(await Clear(school.Teacher, "year-end-ratings", whole), HttpStatusCode.BadRequest)).Should().Contain("locked");
    }

    [Fact]
    public async Task A_grade_locked_in_another_section_is_on_the_card_and_one_that_waits_is_not()
    {
        var year = await StartAsync(host, 7, Reading);
        var school = year.School;
        var other = await school.AddSectionAsync("Sample Molave", school.Teacher);
        await school.AddAsync(school.Registrar, SchoolTypes.Class, new
        {
            Subject = (await school.StoredAsync(year.Classes[Reading]))!.Data["Subject"], Section = other, Teacher = UserIdOf(school.Teacher), WeightGroup = "academic",
        });
        var learner = await year.EnrolAsync();
        await year.GradeAsync(learner, Reading, 88, 90);
        await ShouldBeAsync(await school.Teacher.PostAsync($"/api/schools/classes/{year.Classes[Reading]}/terms/{year.Terms[0]}/lock", null, Ct), HttpStatusCode.OK);
        await ShouldBeAsync(await school.UpdateAsync(school.Registrar, learner, ("Section", other), ("MovedOn", "2027-10-20")), HttpStatusCode.OK);

        var draft = await year.DraftAsync(learner, 2);

        Texts(RowOf(draft.GetProperty("card"), Reading), "terms").Should().Equal("88*", "", "");
        Texts(draft.GetProperty("card"), "notes").Should().Contain(n => n.StartsWith("Sample Reading, Term 2: no grade yet."));
        Texts(draft, "forStaff").Should().Contain(n => n.StartsWith("Term 2 of Sample Reading waits for the school head")).And.NotContain(n => n.StartsWith("Term 1 is not locked"));
    }

    [Fact]
    public async Task Ratings_of_a_locked_term_go_with_a_learner_to_another_section_also_the_one_for_the_year()
    {
        var year = await StartAsync(host, 1, Reading);
        var school = year.School;
        var learner = await year.EnrolAsync();
        await school.AddAsync(school.Teacher, SchoolTypes.LearningRating, new { Class = year.Classes[Reading], Term = year.Terms[2], Enrolment = learner, Code = "B" });
        await school.AddAsync(school.Teacher, SchoolTypes.YearEndRating, new { Class = year.Classes[Reading], Enrolment = learner, Code = "A" });
        var newTeacher = await school.SignInAsync(SchoolRoles.Teacher);
        var other = await school.AddSectionAsync("Sample Sampaguita", newTeacher, grade: 1);
        var now = await school.AddAsync(school.Registrar, SchoolTypes.Class, new
        {
            Subject = (await school.StoredAsync(year.Classes[Reading]))!.Data["Subject"], Section = other, Teacher = UserIdOf(newTeacher), WeightGroup = "academic",
        });
        await ShouldBeAsync(await school.Teacher.PostAsync($"/api/schools/classes/{year.Classes[Reading]}/terms/{year.Terms[2]}/lock", null, Ct), HttpStatusCode.OK);
        await ShouldBeAsync(await school.UpdateAsync(school.Registrar, learner, ("Section", other), ("MovedOn", "2028-03-01")), HttpStatusCode.OK);

        var row = RowOf((await year.DraftAsync(learner, 3, newTeacher)).GetProperty("card"), Reading);
        Texts(row, "terms").Should().Equal("", "", "B");
        row.GetProperty("final").GetString().Should().Be("A");
        var listed = (await ReadAsync(newTeacher, $"/api/schools/classes/{now}/grades")).GetProperty("learners")[0];
        listed.GetProperty("yearEndRating").GetString().Should().Be("A");
        listed.GetProperty("yearEndRatingId").ValueKind.Should().Be(JsonValueKind.Null, "the entry is in the other class");
        await ShouldBeAsync(await school.Teacher.GetAsync($"/api/schools/enrolments/{learner}/report-card?throughTerm=3", Ct), HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task There_is_no_card_without_a_section_a_school_profile_or_a_term()
    {
        var school = await OpenAsync(host);
        var learner = await school.EnrolAsync(await school.AddLearnerAsync());
        (await ShouldBeAsync(await IssueAsync(school.Registrar, learner, 1), HttpStatusCode.Conflict)).Should().Contain("school profile");
        await school.AddAsync(school.Principal, SchoolTypes.Profile, new { Name = "Sample School of Kathang-isip" });
        (await ShouldBeAsync(await IssueAsync(school.Registrar, learner, 4), HttpStatusCode.Conflict)).Should().Contain("after term 1 to 3");
        await ShouldBeAsync(await IssueAsync(school.Registrar, learner, 0), HttpStatusCode.BadRequest);
        var applied = await school.ApplyAsync(await school.AddLearnerAsync("Naghihintay"));
        (await ShouldBeAsync(await IssueAsync(school.Registrar, applied, 1), HttpStatusCode.Conflict)).Should().Contain("not been enrolled");
    }

    private static async Task<JsonElement> AnswerAsync(HttpResponseMessage response) => JsonDocument.Parse(await ShouldBeAsync(response, HttpStatusCode.OK)).RootElement;

    private static async Task<IReadOnlyList<string>> FileAsync(HttpClient by, JsonElement issued)
    {
        var response = await by.GetAsync(issued.GetProperty("file").GetString(), Ct);
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        return [.. WorkbookContents.Read(await response.Content.ReadAsByteArrayAsync(Ct)).Sheets.SelectMany(s => s.Cells.Select(c => $"{c.Value.Text}{c.Value.Number}"))];
    }
}
