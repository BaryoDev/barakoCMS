using System.Net;
using System.Text.Json;
using barakoCMS.Models;
using FluentAssertions;
using PhSchool.Module.ContentTypes;
using Xunit;
using static PhSchool.Module.Tests.TestSchool;

namespace PhSchool.Module.Tests;

/// <summary>What a school decides once for a year, and what happens while it has not.</summary>
[Collection(nameof(SchoolCollection))]
public class SchoolYearTests(SchoolHost host)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_step_is_held_to_the_dates_of_the_year_once_both_are_set()
    {
        var school = await OpenAsync(host);
        var first = await school.AssessedAsync(await school.AddLearnerAsync());

        await SetAsync(school, ("EndsOn", "2028-04-07"));
        var flagged = await FlagsAsync(await StepAsync(school.Registrar, first, "Enrolled", "2027-05-31"));

        var second = await school.AssessedAsync(await school.AddLearnerAsync());
        await SetAsync(school, ("EnrolmentOpensOn", "2027-06-01"));
        var early = await StepAsync(school.Registrar, second, "Enrolled", "2027-05-31");
        var late = await StepAsync(school.Registrar, second, "Enrolled", "2028-04-08");
        var clean = await FlagsAsync(await StepAsync(school.Registrar, second, "Enrolled", "2027-06-01"));

        flagged.Should().Contain("enrolment.policy.dates-not-set", "one date alone says nothing");
        (await ShouldBeAsync(early, HttpStatusCode.BadRequest)).Should().Contain("outside the school year");
        (await ShouldBeAsync(late, HttpStatusCode.BadRequest)).Should().Contain("outside the school year");
        clean.Should().NotContain("enrolment.policy.dates-not-set");
    }

    [Fact]
    public async Task What_a_withdrawn_subsidy_puts_back_has_no_date_until_the_school_sets_one()
    {
        var school = await OpenAsync(host);
        var learner = await school.AddLearnerAsync();
        await school.WithdrawSubsidyAsync(await school.EnrolAsync(learner), 400.25m);
        async Task<JsonElement> StatementAsync() => await ReadAsync(school.Cashier, $"/api/schools/learners/{learner}/statement?schoolYear=2027&asOf=2027-10-01");

        var undecided = await StatementAsync();
        await SetAsync(school, ("WithdrawnSubsidyDueDays", 30));
        var afterDays = await StatementAsync();
        await SetAsync(school, ("WithdrawnSubsidyDueDays", null!), ("WithdrawnSubsidyDueOn", "2027-12-01"));
        var onDate = await StatementAsync();

        undecided.GetProperty("dueDateNotDecided").GetProperty("remaining").GetDecimal().Should().Be(400.25m);
        undecided.GetProperty("dueDateNotDecided").GetProperty("message").GetString().Should().StartWith("Due date not decided.");
        undecided.GetProperty("flags").EnumerateArray().Should().ContainSingle();
        undecided.GetProperty("overdue").GetDecimal().Should().Be(600.25m, "the part never subsidised was due in June");

        afterDays.GetProperty("dueDateNotDecided").ValueKind.Should().Be(JsonValueKind.Null);
        afterDays.GetProperty("flags").GetArrayLength().Should().Be(0);
        afterDays.GetProperty("overdue").GetDecimal().Should().Be(1000.50m, "30 days after 5 August is past");
        Dues(afterDays).Should().Contain(("2027-09-04", 400.25m));

        onDate.GetProperty("overdue").GetDecimal().Should().Be(600.25m);
        Dues(onDate).Should().Contain(("2027-12-01", 400.25m));
        new[] { undecided, afterDays, onDate }.Select(s => s.GetProperty("familyOwes").GetDecimal()).Should().Equal(1000.50m, 1000.50m, 1000.50m);
    }

    [Fact]
    public async Task Settings_that_contradict_each_other_are_refused()
    {
        var school = await OpenAsync(host);

        foreach (var (changes, field) in new ((string, object)[] Changes, string Field)[]
        {
            ([("WithdrawnSubsidyDueDays", 30), ("WithdrawnSubsidyDueOn", "2027-12-01")], "'WithdrawnSubsidyDueOn'"),
            ([("EnrolmentOpensOn", "2027-06-01"), ("EndsOn", "2027-05-31")], "'EndsOn'"),
            ([("StartYear", 2028)], "'StartYear'"),
        })
        {
            (await ShouldBeAsync(await school.UpdateAsync(school.Principal, school.Year, changes), HttpStatusCode.BadRequest)).Should().Contain(field);
        }

        await ShouldBeAsync(await school.UpdateAsync(school.Principal, school.Year, ("WithdrawnSubsidyDueDays", 367)), HttpStatusCode.BadRequest);
        (await school.StoredAsync(school.Year))!.Data.Should().NotContainKey("WithdrawnSubsidyDueOn").And.NotContainKey("EndsOn");
    }

    [Fact]
    public async Task Names_are_stored_one_way_and_what_cannot_be_a_name_is_refused()
    {
        var school = await OpenAsync(host);
        var learner = await school.AddLearnerAsync("  Nin\u0303o   Halimbawa ");
        var guardian = await school.AddAsync(school.Registrar, SchoolTypes.Guardian, new { Learner = learner, Name = " Sample  Guardian " });
        await ShouldBeAsync(await school.UpdateAsync(school.Registrar, school.Section, ("AdviserName", " Guro  Halimbawa ")), HttpStatusCode.OK);
        await ShouldBeAsync(await school.UpdateAsync(school.Registrar, school.Class, ("TeacherName", "Guro  Halimbawa")), HttpStatusCode.OK);
        var profile = await school.AddAsync(school.Principal, SchoolTypes.Profile, new { Name = "Sample  School", SchoolHead = " Punong  Halimbawa " });

        (await school.StoredAsync(learner))!.Data["LastName"].Should().Be("Ni\u00f1o Halimbawa");
        (await school.StoredAsync(guardian))!.Data["Name"].Should().Be("Sample Guardian");
        (await school.StoredAsync(school.Section))!.Data["AdviserName"].Should().Be("Guro Halimbawa");
        (await school.StoredAsync(school.Class))!.Data["TeacherName"].Should().Be("Guro Halimbawa");
        (await school.StoredAsync(profile))!.Data["SchoolHead"].Should().Be("Punong Halimbawa");
        (await school.StoredAsync(profile))!.Data["Name"].Should().Be("Sample  School", "a school is not a person");

        foreach (var (field, typed) in new[] { ("LastName", "Hali\u200bmbawa"), ("FirstName", "<b>Subok</b>"), ("LastName", "   "), ("MiddleName", "Ka\u0000tha") })
        {
            var data = LearnerData();
            data[field] = typed;
            var body = await ShouldBeAsync(await CreateAsync(school.Registrar, SchoolTypes.Learner, data), HttpStatusCode.BadRequest);
            body.Should().Contain(field).And.NotContain("Subok").And.NotContain("mbawa");
        }

        (await ListIdsAsync(school.Registrar, SchoolTypes.Learner)).Should().Equal(learner);
    }

    [Fact]
    public async Task A_name_stored_before_names_were_cleaned_is_shown_clean_and_an_odd_one_is_flagged()
    {
        var school = await OpenAsync(host);
        var learner = await school.AddLearnerAsync();
        await school.EnrolAsync(learner);
        await using (var session = host.OpenSession(school.Slug))
        {
            var stored = (await session.LoadAsync<Content>(learner, Ct))!;
            (stored.Data["LastName"], stored.Data["MiddleName"], stored.Data["NameExtension"]) = (" Nin\u0303o ", "katha", "2nd");
            session.Store(stored);
            await session.SaveChangesAsync(Ct);
        }

        var record = await ReadAsync(school.Registrar, $"/api/schools/learners/{learner}/record");
        var row = (await ReadAsync(school.Teacher, $"/api/schools/classes/{school.Class}/learners")).GetProperty("items").EnumerateArray().Should().ContainSingle().Subject;

        foreach (var shown in new[] { record, row })
        {
            shown.GetProperty("lastName").GetString().Should().Be("Ni\u00f1o");
            shown.GetProperty("displayName").GetString().Should().Be("Ni\u00f1o, Subok 2nd K.");
        }

        var flag = record.GetProperty("flags").EnumerateArray().Should().ContainSingle().Subject;
        flag.GetProperty("code").GetString().Should().Be("name.digit");
        flag.GetProperty("message").GetString().Should().StartWith("NameExtension:").And.NotContain("2nd");
    }

    private static async Task SetAsync(TestSchool school, params (string, object)[] changes) =>
        await ShouldBeAsync(await school.UpdateAsync(school.Principal, school.Year, changes), HttpStatusCode.OK);

    private static async Task<IReadOnlyList<string>> FlagsAsync(HttpResponseMessage step) =>
        [.. JsonDocument.Parse(await ShouldBeAsync(step, HttpStatusCode.OK)).RootElement.GetProperty("flags").EnumerateArray().Select(f => f.GetProperty("code").GetString()!)];

    private static IReadOnlyList<(string, decimal)> Dues(JsonElement statement) =>
        [.. statement.GetProperty("dues").EnumerateArray().Select(d => (d.GetProperty("dueOn").GetString()!, d.GetProperty("remaining").GetDecimal()))];
}
