using System.Net;
using System.Net.Http.Json;
using barakoCMS.Models;
using FluentAssertions;
using PhSchool.Module.ContentTypes;
using Xunit;
using static PhSchool.Module.Tests.TestSchool;

namespace PhSchool.Module.Tests;

[Collection(nameof(SchoolCollection))]
public class SchoolRecordTests(SchoolHost host)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_class_list_is_sorted_by_name_paged_and_holds_only_that_section()
    {
        var school = await OpenAsync(host);
        var other = await school.AddSectionAsync("Sample Molave", school.Teacher);
        foreach (var name in new[] { "Tatlo", "Dalawa", "apat" })
        {
            await school.EnrolAsync(await school.AddLearnerAsync(name));
        }

        await school.EnrolAsync(await school.AddLearnerAsync("Ibang seksyon"), other);
        await school.ApplyAsync(await school.AddLearnerAsync("Hindi pa enrolado"));

        var all = await ReadAsync(school.Teacher, $"/api/schools/classes/{school.Class}/learners");
        var second = await ReadAsync(school.Teacher, $"/api/schools/classes/{school.Class}/learners?page=2&pageSize=2");

        all.GetProperty("items").EnumerateArray().Select(i => i.GetProperty("lastName").GetString()).Should().Equal("apat", "Dalawa", "Tatlo");
        second.GetProperty("totalItems").GetInt32().Should().Be(3);
        second.GetProperty("items").EnumerateArray().Select(i => i.GetProperty("lastName").GetString()).Should().Equal("Tatlo");
    }

    [Fact]
    public async Task A_learner_record_lists_enrolments_and_hides_what_the_caller_may_not_see()
    {
        const string lrn = "999900000021";
        var school = await OpenAsync(host);
        var learner = await school.AddLearnerAsync("Halimbawa", lrn);
        var enrolment = await school.EnrolAsync(learner);

        var record = await ReadAsync(school.Registrar, $"/api/schools/learners/{learner}/record");

        record.GetProperty("lrn").GetString().Should().Be(lrn);
        record.GetProperty("birthDate").GetString().Should().Be("2014-02-03");
        var row = record.GetProperty("enrolments").EnumerateArray().Should().ContainSingle().Subject;
        row.GetProperty("id").GetGuid().Should().Be(enrolment);
        row.GetProperty("schoolYear").GetString().Should().Be("2027-2028");
        row.GetProperty("section").GetString().Should().Be("Sample Narra");
        row.GetProperty("status").GetString().Should().Be("Enrolled");
        foreach (var caller in new[] { school.Cashier, school.Teacher, school.Auditor })
        {
            await ShouldBeAsync(await caller.GetAsync($"/api/schools/learners/{learner}/record", Ct), HttpStatusCode.Forbidden);
        }
    }

    [Fact]
    public async Task An_entry_that_cannot_be_read_is_named_and_not_left_out_of_the_list()
    {
        var school = await OpenAsync(host);
        await school.EnrolAsync(await school.AddLearnerAsync("Maayos"));
        var broken = await school.AddLearnerAsync("Sira");
        await school.EnrolAsync(broken);
        await using (var session = host.OpenSession(school.Slug))
        {
            var entry = (await session.LoadAsync<Content>(broken, Ct))!;
            entry.Data["BirthDate"] = "3 Pebrero";
            session.Store(entry);
            await session.SaveChangesAsync(Ct);
        }

        var body = await ShouldBeAsync(await school.Teacher.GetAsync($"/api/schools/classes/{school.Class}/learners", Ct), HttpStatusCode.Conflict);

        body.Should().Contain(broken.ToString()).And.Contain("BirthDate").And.NotContain("Pebrero");
    }

    [Fact]
    public async Task Field_names_in_another_case_are_stored_as_declared_and_an_unknown_field_is_refused()
    {
        var school = await OpenAsync(host);
        var response = await school.Registrar.PostAsJsonAsync("/api/contents", new
        {
            contentType = SchoolTypes.Learner,
            data = new Dictionary<string, object>
            {
                ["lastname"] = "Halimbawa", ["FIRSTNAME"] = "Subok", ["sex"] = "male", ["birthDate"] = "2014-02-03", ["lrn"] = "999900000022",
            },
        }, Ct);
        await ShouldBeAsync(response, HttpStatusCode.OK);
        var id = (await ListIdsAsync(school.Registrar, SchoolTypes.Learner)).Should().ContainSingle().Subject;
        (await school.StoredAsync(id))!.Data.Keys.Should().BeEquivalentTo("LastName", "FirstName", "Sex", "BirthDate", "Lrn");

        var data = LearnerData();
        data["Religion"] = "Sample";
        await ShouldBeAsync(await CreateAsync(school.Registrar, SchoolTypes.Learner, data), HttpStatusCode.BadRequest);
        await ShouldBeAsync(await CreateAsync(school.Registrar, "Learner", LearnerData()), HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task A_learner_has_one_enrolment_a_year_that_stays_theirs()
    {
        var school = await OpenAsync(host);
        var learner = await school.AddLearnerAsync("Una");
        var enrolment = await school.ApplyAsync(learner);

        var second = await CreateAsync(school.Registrar, SchoolTypes.Enrolment, new { Learner = learner, SchoolYear = school.Year, GradeLevel = 8 });
        second.IsSuccessStatusCode.Should().BeFalse();
        await ShouldBeAsync(await school.UpdateAsync(school.Registrar, enrolment, ("Learner", await school.AddLearnerAsync("Pangalawa"))), HttpStatusCode.BadRequest);
        await ShouldBeAsync(await school.UpdateAsync(school.Registrar, enrolment, ("GradeLevel", 8)), HttpStatusCode.BadRequest);
        (await ListIdsAsync(school.Registrar, SchoolTypes.Enrolment)).Should().Equal(enrolment);
    }

    [Fact]
    public async Task A_score_fits_its_item_and_its_class()
    {
        var school = await OpenAsync(host);
        var section = await school.AddSectionAsync("Sample Molave", school.Teacher);
        var inside = await school.EnrolAsync(await school.AddLearnerAsync("Loob"));
        var outside = await school.EnrolAsync(await school.AddLearnerAsync("Labas"), section);
        var item = await school.AddItemAsync(highest: 20);
        object Score(Guid enrolment, decimal points) => new { Item = item, school.Class, Enrolment = enrolment, Points = points };

        await ShouldBeAsync(await CreateAsync(school.Teacher, SchoolTypes.Score, Score(inside, 20.5m)), HttpStatusCode.BadRequest);
        await ShouldBeAsync(await CreateAsync(school.Teacher, SchoolTypes.Score, Score(outside, 10m)), HttpStatusCode.BadRequest);
        await school.AddAsync(school.Teacher, SchoolTypes.Score, Score(inside, 18.5m));
        (await CreateAsync(school.Teacher, SchoolTypes.Score, Score(inside, 19m))).IsSuccessStatusCode.Should().BeFalse();

        await ShouldBeAsync(await school.UpdateAsync(school.Teacher, item, ("HighestPossibleScore", 18)), HttpStatusCode.BadRequest);
        await ShouldBeAsync(await school.UpdateAsync(school.Teacher, item, ("HighestPossibleScore", 19)), HttpStatusCode.OK);
    }
}
