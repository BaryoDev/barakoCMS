using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;
using PhSchool.Module.ContentTypes;
using PhSchool.Module.Roles;
using PhSchool.Rules.Model;
using Xunit;
using static PhSchool.Module.Tests.TestSchool;

namespace PhSchool.Module.Tests;

[Collection(nameof(SchoolCollection))]
public class LearnerSearchTests(SchoolHost host)
{
    private const string Lrn = "999900000021";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_learner_is_found_by_any_part_of_the_name_with_the_enrolment_of_the_year()
    {
        var school = await OpenAsync(host);
        var one = await school.AddLearnerAsync("Ni\u00f1ohan", Lrn);
        var enrolment = await school.EnrolAsync(one);
        var waiting = await school.AddLearnerAsync("Ninong");
        await school.AddLearnerAsync("Walangtugma");

        foreach (var text in new[] { "ninoh", "NI\u00d1OHAN subok", "subok, \u00f1ohan" })
        {
            var row = (await FoundAsync(school.Registrar, text)).Should().ContainSingle(text).Subject;
            row.GetProperty("learnerId").GetGuid().Should().Be(one);
            row.GetProperty("displayName").GetString().Should().Be("Ni\u00f1ohan, Subok");
            row.GetProperty("lrn").GetString().Should().Be(Lrn);
            row.GetProperty("enrolmentId").GetGuid().Should().Be(enrolment);
            row.GetProperty("gradeLevel").GetInt32().Should().Be(7);
            row.GetProperty("section").GetString().Should().Be("Sample Narra");
            row.GetProperty("status").GetString().Should().Be("Enrolled");
        }

        var both = await FoundAsync(school.Registrar, "nino");
        both.Select(r => r.GetProperty("learnerId").GetGuid()).Should().Equal(waiting, one);
        both[0].GetProperty("enrolmentId").ValueKind.Should().Be(JsonValueKind.Null);
        (await FoundAsync(school.Registrar, "%%")).Should().BeEmpty();
        (await FoundAsync(school.Registrar, "nino", 2026)).Select(r => r.GetProperty("enrolmentId").ValueKind).Should().Equal(JsonValueKind.Null, JsonValueKind.Null);
    }

    [Fact]
    public async Task Names_come_in_the_order_of_a_class_list_in_the_search_and_in_the_section()
    {
        var school = await OpenAsync(host);
        foreach (var lastName in new[] { "Peralta", "Pe\u00f1a", "Penal", "PE\u00d1ALOSA", "Dela Cruz", "De la Cruz", "D\u00e9la Rosa", "Nu\u00f1ez", "Nunez", "Nuo", "\u00d1ora", "Obra" })
        {
            await school.EnrolAsync(await school.AddLearnerAsync(lastName));
        }

        var found = (await FoundAsync(school.Registrar, "subok")).Select(r => r.GetProperty("displayName").GetString()!).ToList();
        var listed = (await ReadAsync(school.Principal, $"/api/schools/sections/{school.Section}/learners")).GetProperty("items").EnumerateArray()
            .Select(r => r.GetProperty("displayName").GetString()!).ToList();

        found.Should().Equal(new[] { "De la Cruz", "Dela Cruz", "D\u00e9la Rosa", "Nunez", "Nu\u00f1ez", "Nuo", "\u00d1ora", "Obra", "Penal", "Pe\u00f1a", "PE\u00d1ALOSA", "Peralta" }.Select(n => $"{n}, Subok"));
        found.Should().BeInAscendingOrder(FilipinoNameOrder.Instance);
        listed.Should().Equal(found);
    }

    [Fact]
    public async Task An_lrn_finds_its_learner_only_for_those_who_may_see_it_and_the_rest_learn_nothing()
    {
        var school = await OpenAsync(host);
        await school.EnrolAsync(await school.AddLearnerAsync("Halimbawa", Lrn));

        foreach (var by in new[] { school.Registrar, school.Principal, school.Auditor })
        {
            (await FoundAsync(by, Lrn)).Should().ContainSingle().Which.GetProperty("lrn").GetString().Should().Be(Lrn);
        }

        foreach (var by in new[] { school.Cashier, school.Teacher, school.HealthOfficer })
        {
            var exists = await BodyAsync(by, Lrn);
            exists.Should().Be(await BodyAsync(by, "999900000099"), "nobody has that one").And.Contain("\"totalItems\":0");
            (await FoundAsync(by, "halimbawa")).Should().ContainSingle().Which.GetProperty("lrn").ValueKind.Should().Be(JsonValueKind.Null);
        }
    }

    [Fact]
    public async Task A_teacher_finds_only_learners_they_teach_or_advise()
    {
        var school = await OpenAsync(host);
        var (colleague, stranger) = (await school.SignInAsync(SchoolRoles.Teacher), await school.SignInAsync(SchoolRoles.Teacher));
        var theirs = await school.AddSectionAsync("Sample Molave", colleague);
        await school.AddClassAsync(school.Section, colleague, "SAMPLE-C");
        await school.EnrolAsync(await school.AddLearnerAsync("Halimbawa"));
        await school.EnrolAsync(await school.AddLearnerAsync("Halimbawang"), theirs);
        await school.AddLearnerAsync("Halimbawapa");

        (await NamesAsync(school.Teacher)).Should().Equal("Halimbawa, Subok");
        (await NamesAsync(colleague)).Should().Equal("Halimbawa, Subok", "Halimbawang, Subok");
        (await NamesAsync(stranger)).Should().BeEmpty();
        (await NamesAsync(school.Cashier)).Should().HaveCount(3);
        (await ShouldBeAsync(await SearchAsync(stranger, "halimbawa", 2027), HttpStatusCode.OK)).Should().Contain("\"totalItems\":0", "the count would tell of them");
    }

    [Fact]
    public async Task Two_children_of_one_name_are_told_apart_by_what_the_caller_may_see()
    {
        var school = await OpenAsync(host);
        var (one, two) = (await school.AddLearnerAsync("Kambal"), await school.AddLearnerAsync("Kambal"));
        await ShouldBeAsync(await school.UpdateAsync(school.Registrar, two, ("BirthDate", "2015-02-03")), HttpStatusCode.OK);
        await school.EnrolAsync(one);
        async Task<IReadOnlyDictionary<Guid, JsonElement>> SeenByAsync(HttpClient by) => (await FoundAsync(by, "kambal")).ToDictionary(r => r.GetProperty("learnerId").GetGuid());

        var registrar = await SeenByAsync(school.Registrar);
        var cashier = await SeenByAsync(school.Cashier);

        registrar[two].GetProperty("tellApart").GetString().Should().Be("Born 3 Feb 2015");
        registrar[two].GetProperty("birthDate").GetString().Should().Be("2015-02-03");
        registrar[one].GetProperty("tellApart").GetString().Should().StartWith("Born ").And.NotBe("Born 3 Feb 2015");
        cashier[one].GetProperty("tellApart").GetString().Should().Be("Grade 7, Sample Narra");
        cashier[one].GetProperty("birthDate").ValueKind.Should().Be(JsonValueKind.Null);
        cashier[two].GetProperty("tellApart").ValueKind.Should().Be(JsonValueKind.Null, "there is nothing they may be told");
    }

    [Fact]
    public async Task Another_school_and_somebody_with_no_part_in_this_one_find_nothing()
    {
        var (school, other) = (await OpenAsync(host), await OpenAsync(host));
        await school.EnrolAsync(await school.AddLearnerAsync("Halimbawa", Lrn));

        (await FoundAsync(other.Registrar, "halimbawa")).Should().BeEmpty();
        (await FoundAsync(other.Registrar, Lrn)).Should().BeEmpty();
        await ShouldBeAsync(await SearchAsync(await StaffRoles.SignInWithAsync(host, school, SchoolTypes.Guardian, []), "halimbawa", 2027), HttpStatusCode.Forbidden);
        await ShouldBeAsync(await SearchAsync(school.Registrar, "h", 2027), HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task Pages_are_bounded_and_counted()
    {
        var school = await OpenAsync(host);
        foreach (var last in new[] { "Halimbawaa", "Halimbawab", "Halimbawac" })
        {
            await school.AddLearnerAsync(last);
        }

        var second = JsonDocument.Parse(await ShouldBeAsync(
            await school.Registrar.PostAsJsonAsync("/api/schools/learners/search", new { text = "halimbawa", schoolYear = 2027, page = 2, pageSize = 2 }, Ct), HttpStatusCode.OK)).RootElement;

        second.GetProperty("items").EnumerateArray().Select(i => i.GetProperty("displayName").GetString()).Should().Equal("Halimbawac, Subok");
        second.GetProperty("totalItems").GetInt32().Should().Be(3);
    }

    private static Task<HttpResponseMessage> SearchAsync(HttpClient by, string text, int schoolYear) =>
        by.PostAsJsonAsync("/api/schools/learners/search", new { text, schoolYear }, Ct);

    private static async Task<string> BodyAsync(HttpClient by, string text) => await ShouldBeAsync(await SearchAsync(by, text, 2027), HttpStatusCode.OK, text);

    private static async Task<IReadOnlyList<JsonElement>> FoundAsync(HttpClient by, string text, int schoolYear = 2027) =>
        [.. JsonDocument.Parse(await ShouldBeAsync(await SearchAsync(by, text, schoolYear), HttpStatusCode.OK, text)).RootElement.GetProperty("items").EnumerateArray()];

    private static async Task<IReadOnlyList<string?>> NamesAsync(HttpClient by) => [.. (await FoundAsync(by, "halimbawa")).Select(r => r.GetProperty("displayName").GetString())];
}
