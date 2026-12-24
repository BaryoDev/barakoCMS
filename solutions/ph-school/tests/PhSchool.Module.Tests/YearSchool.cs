using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using PhSchool.Module.ContentTypes;
using Xunit;
using static PhSchool.Module.Tests.TestSchool;

namespace PhSchool.Module.Tests;

/// <summary>A school with three terms of two class days each, and one section with a class for each learning area.</summary>
/// <remarks>Term grades are entered as those of another school, so a test can say the grade it needs.</remarks>
internal sealed class YearSchool
{
    private static readonly string[][] Days = [["2027-07-01", "2027-07-02"], ["2027-10-04", "2027-10-05"], ["2028-01-10", "2028-01-11"]];

    private YearSchool(TestSchool school, Guid section, IReadOnlyList<Guid> terms, IReadOnlyDictionary<string, Guid> classes, int grade)
    {
        School = school;
        Section = section;
        Terms = terms;
        Classes = classes;
        Grade = grade;
    }

    public TestSchool School { get; }

    public Guid Section { get; }

    public IReadOnlyList<Guid> Terms { get; }

    public IReadOnlyDictionary<string, Guid> Classes { get; }

    private int Grade { get; }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public static async Task<YearSchool> StartAsync(SchoolHost host, int grade = 7, params string[] areas)
    {
        var school = await OpenAsync(host);
        await school.AddAsync(school.Principal, SchoolTypes.Profile, new { Name = "Sample School of Kathang-isip", SchoolHead = "Sample Head" });
        await ShouldBeAsync(await school.UpdateAsync(school.Registrar, school.Term, ("ClassDays", 2)), HttpStatusCode.OK);
        Guid[] terms = [school.Term, await school.AddTermAsync(2, "2027-09-13", "2027-12-17"), await school.AddTermAsync(3, "2028-01-04", "2028-04-01")];
        await ShouldBeAsync(await school.UpdateAsync(school.Registrar, terms[1], ("ClassDays", 2)), HttpStatusCode.OK);
        await ShouldBeAsync(await school.UpdateAsync(school.Registrar, terms[2], ("ClassDays", 2)), HttpStatusCode.OK);
        var section = await school.AddSectionAsync($"Sample Kamagong {grade}", school.Teacher, grade: grade);
        var classes = new Dictionary<string, Guid>();
        foreach (var area in areas)
        {
            classes[area] = await school.AddClassAsync(section, school.Teacher, area.ToUpperInvariant().Replace(' ', '-'), area, ("WeightGroup", "academic"));
        }

        return new YearSchool(school, section, terms, classes, grade);
    }

    public async Task<Guid> EnrolAsync(string lastName = "Halimbawa", Guid? section = null) =>
        await School.EnrolAsync(await School.AddLearnerAsync(lastName), section ?? Section, Grade);

    /// <summary>The grades of one learner in one learning area, the first for term 1.</summary>
    public async Task GradeAsync(Guid enrolment, string area, params int[] grades)
    {
        foreach (var (grade, term) in grades.Zip(Terms))
        {
            await School.AddAsync(School.Registrar, SchoolTypes.OutsideGrade, new
            {
                Class = Classes[area], Term = term, Enrolment = enrolment, School = "Sample Other School", Grade = grade, Evidence = "Sample report card",
            });
        }
    }

    /// <summary>Locks the first terms for every class. Nothing of an open term is on a card.</summary>
    public async Task LockAsync(int terms = 3)
    {
        foreach (var taught in Classes.Values)
        {
            foreach (var term in Terms.Take(terms))
            {
                await ShouldBeAsync(await LockAsync(taught, term), HttpStatusCode.OK);
            }
        }
    }

    public Task<HttpResponseMessage> LockAsync(Guid taught, Guid term) => School.Teacher.PostAsync($"/api/schools/classes/{taught}/terms/{term}/lock", null, Ct);

    public Task<HttpResponseMessage> ReopenAsync(Guid taught, Guid term) =>
        School.Principal.PostAsJsonAsync($"/api/schools/classes/{taught}/terms/{term}/reopening", new { reason = "Sample correction" }, Ct);

    /// <summary>Marks both class days of every term, the first ones absent.</summary>
    public async Task AttendAsync(Guid enrolment, int absent = 0)
    {
        foreach (var (day, i) in Days.SelectMany(d => d).Select((d, i) => (d, i)))
        {
            await School.AddAsync(School.Teacher, SchoolTypes.AttendanceDay, new { Enrolment = enrolment, Section, Day = day, Mark = i < absent ? "absent" : "present" });
        }
    }

    public Task<HttpResponseMessage> DecideAsync(Guid enrolment, string about, params (string Field, object Value)[] more) => CreateAsync(
        School.Principal, SchoolTypes.HeadDecision,
        new Dictionary<string, object>(more.Select(m => KeyValuePair.Create(m.Field, m.Value)))
        {
            ["Enrolment"] = enrolment, ["About"] = about, ["DecidedOn"] = "2026-01-05", ["Reason"] = "Sample reason",
        });

    public static Task<HttpResponseMessage> IssueAsync(HttpClient by, Guid enrolment, int throughTerm, string? comment = null) =>
        by.PostAsJsonAsync($"/api/schools/enrolments/{enrolment}/report-cards", new { throughTerm, comment }, Ct);

    public Task<JsonElement> DraftAsync(Guid enrolment, int throughTerm, HttpClient? by = null) =>
        ReadAsync(by ?? School.Teacher, $"/api/schools/enrolments/{enrolment}/report-card?throughTerm={throughTerm}");

    public static JsonElement RowOf(JsonElement card, string area) => card.GetProperty("rows").EnumerateArray().Single(r => r.GetProperty("area").GetString()!.Trim() == area);

    public static IReadOnlyList<string> Texts(JsonElement from, string name) => [.. from.GetProperty(name).EnumerateArray().Select(e => e.GetString()!)];
}
