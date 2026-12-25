using System.Net;
using System.Text.Json;
using barakoCMS.Models;
using FluentAssertions;
using PhSchool.Module.ContentTypes;
using PhSchool.Module.Forms;
using PhSchool.Module.Grading;
using PhSchool.Rules.Forms;
using PhSchool.Rules.Forms.Workbooks;
using PhSchool.Rules.Grading;
using PhSchool.Rules.Model;
using Xunit;
using static PhSchool.Module.Tests.FormCalls;
using static PhSchool.Module.Tests.TestSchool;

namespace PhSchool.Module.Tests;

/// <summary>
/// The forms of senior high school at the end of a year. They were drawn for two semesters and the school has three
/// terms, so each test also looks at what has to stay empty.
/// </summary>
[Collection(nameof(SchoolCollection))]
public class SeniorHighFormsTests(SchoolHost host)
{
    private const string Track = "Academic, sample strand";

    private static readonly string[] OfASemester =
        ["R15", "S15", "T15", "R16", "S16", "T16", "R17", "S17", "T17", "R21", "S21", "T21", "R22", "S22", "T22", "R23", "S23", "T23", "E5", "N13", "N14", "N45"];

    [Fact]
    public async Task SF5A_says_who_is_regular_and_which_subjects_are_not_passed()
    {
        var year = await YearSchool.StartAsync(host, 11, "Sample Core One", "Sample Core Two", "Sample Core Three");
        await NameAsync(year, year.Section, Track);
        foreach (var (name, sex, grades) in new[]
        {
            ("Alpa", "male", new[] { 90, 85, 80 }), ("Bagsak", "male", [70, 71, 72]), ("Beta", "female", [80, 80, 80]), ("Delta", "female", [72, 85, 80]),
        })
        {
            await GradedAsync(year, name, sex, grades);
        }

        await year.LockAsync();

        var (sheets, check) = await DrawAsync(year.School, "sf5a-shs", $"sectionId={year.Section}", MadeUpBlank.Of("sf5a-shs"));

        // More than two failed subjects is Retained. One failed subject waits for the Summer Remedial Class.
        var at = sheets["SHSF-5A"];
        at.Should().Contain(new Dictionary<string, string>
        {
            ["F3"] = "Sample School of Kathang-isip", ["L5"] = "2027-2028", ["O5"] = "11", ["R5"] = "Sample Kamagong 11", ["E7"] = Track, ["Q59"] = "Sample Head",
            ["D13"] = "Alpa, Subok", ["O13"] = "Regular", ["D14"] = "Bagsak, Subok", ["O14"] = "Irregular", ["J14"] = "Sample Core One, Sample Core Three, Sample Core Two",
            ["D45"] = "Beta, Subok", ["O45"] = "Regular", ["D46"] = "Delta, Subok", ["J46"] = "Sample Core One",
            ["R27"] = "1", ["S27"] = "1", ["T27"] = "2", ["R28"] = "1", ["S28"] = "0", ["T28"] = "1", ["R29"] = "2", ["S29"] = "1", ["T29"] = "3",
        });
        at.Should().NotContainKeys(OfASemester).And.NotContainKeys("J13", "O46");
        Reasons(check).Should().Contain(r => r.StartsWith("summary.firstSemester: ") && r.Contains("three terms")).And.Contain(r => r.StartsWith("boys.semesterStatus: ") && r.Contains("three terms"));
        Notes(check).Should().Contain(n => n.Contains("Summer Remedial Class comes first: 1 learner."));
    }

    [Fact]
    public async Task SF5A_takes_only_locked_terms_and_a_remedial_class_that_was_passed_makes_the_year_regular()
    {
        var year = await YearSchool.StartAsync(host, 12, "Sample Core One", "Sample Core Two");
        var failed = await GradedAsync(year, "Alpa", "female", [72, 85]);
        await year.LockAsync(terms: 2);
        var blank = MadeUpBlank.Of("sf5a-shs");

        var (open, _) = await DrawAsync(year.School, "sf5a-shs", $"sectionId={year.Section}", blank);
        foreach (var taught in year.Classes.Values)
        {
            await ShouldBeAsync(await year.LockAsync(taught, year.Terms[2]), HttpStatusCode.OK);
        }

        await ShouldBeAsync(await year.RemedyAsync(failed, "Sample Core One"), HttpStatusCode.OK);
        var (settled, _) = await DrawAsync(year.School, "sf5a-shs", $"sectionId={year.Section}", blank);

        open["SHSF-5A"].Should().Contain("D45", "Alpa, Subok").And.NotContainKeys("J45", "O45", "R27", "T29");
        settled["SHSF-5A"].Should().Contain("O45", "Regular").And.Contain("S27", "1").And.NotContainKey("J45");
    }

    /// <summary>The first learner has 90 in what was graded, and the second one also has a subject that was not passed.</summary>
    [Fact]
    public async Task A_year_without_credit_lists_only_the_subjects_with_a_final_grade_that_did_not_pass_and_says_why()
    {
        var year = await YearSchool.StartAsync(host, 11, "Sample Core One", "Sample Core Two", "Sample Core Three");
        foreach (var (name, first) in new[] { ("Alpa", 90), ("Bagsak", 70) })
        {
            var enrolment = await GradedAsync(year, name, "male", [first, 90]);
            await year.GradeAsync(enrolment, "Sample Core Three", 90, 90);
            await year.AttendAsync(enrolment, absent: 2);
            await ShouldBeAsync(await year.DecideAsync(enrolment, "absences", ("Exempted", false)), HttpStatusCode.OK);
        }

        await year.LockAsync(terms: 2);
        var (open, _) = await DrawAsync(year.School, "sf5a-shs", $"sectionId={year.Section}", MadeUpBlank.Of("sf5a-shs"));
        foreach (var taught in year.Classes.Values)
        {
            await ShouldBeAsync(await year.LockAsync(taught, year.Terms[2]), HttpStatusCode.OK);
        }

        var (ended, check) = await DrawAsync(year.School, "sf5a-shs", $"sectionId={year.Section}", MadeUpBlank.Of("sf5a-shs"));
        var (promotion, said) = await DrawAsync(year.School, "sf5", $"sectionId={year.Section}", FormsFromRecordsTests.Blank("sf5", official: false));

        open["SHSF-5A"].Should().Contain("O13", "Irregular").And.Contain("O14", "Irregular").And.NotContainKeys("J13", "J14");
        ended["SHSF-5A"].Should().Contain("O13", "Irregular").And.Contain("J14", "Sample Core One").And.Contain("R28", "2").And.NotContainKey("J13");
        Notes(check).Should().ContainSingle(n => n.StartsWith("Irregular, because the school gave no credit for the year because of absences: 2 learners."));
        promotion.Values.Should().ContainSingle().Which.Should().Contain("G13", "RETAINED").And.Contain("I14", "Sample Core One").And.NotContainKey("I13");
        Notes(said).Should().ContainSingle(n => n.StartsWith("Retained, because the school gave no credit for the year because of absences: 2 learners."));
        Reasons(check).Concat(Reasons(said)).Should().NotContain(r => r.Contains("passed every"), "nobody graded the third subject in the last term");
    }

    [Fact]
    public async Task A_track_typed_with_a_space_at_its_end_is_the_same_track()
    {
        var year = await YearSchool.StartAsync(host, 11, "Sample Core One");
        await NameAsync(year, year.Section, " Academic,  sample strand ");
        await year.EnrolAsync("Alpa");
        var other = await year.School.AddSectionAsync("Sample Yakal", year.School.Teacher, grade: 11);
        await year.EnrolAsync("Beta", other);
        await using (var session = host.OpenSession(year.School.Slug))
        {
            var stored = (await session.LoadAsync<Content>(other, TestContext.Current.CancellationToken))!;
            stored.Data["TrackStrand"] = $"{Track} ";
            session.Store(stored);
            await session.SaveChangesAsync(TestContext.Current.CancellationToken);
        }

        var (sheets, _) = await DrawAsync(year.School, "sf6-shs", "schoolYear=2027", MadeUpBlank.Of("sf6-shs"));

        (await year.School.StoredAsync(year.Section))!.Data["TrackStrand"].Should().Be(Track);
        sheets["SHSF6"].Should().Contain("A13", Track).And.NotContainKey("A14");
        await NameAsync(year, year.Section, "  ");
        (await year.School.StoredAsync(year.Section))!.Data.Should().NotContainKey("TrackStrand");
    }

    [Fact]
    public async Task SF6_for_senior_high_has_a_line_for_each_track()
    {
        var year = await YearSchool.StartAsync(host, 11, "Sample Core One", "Sample Core Two", "Sample Core Three");
        await NameAsync(year, year.Section, Track);
        await GradedAsync(year, "Alpa", "male", [90, 85, 80]);
        await GradedAsync(year, "Bagsak", "female", [70, 71, 72]);
        await year.LockAsync();
        var other = await year.School.AddSectionAsync("Sample Yakal", year.School.Teacher, grade: 11);
        await year.EnrolAsync("Kulang", other);

        var (sheets, check) = await DrawAsync(year.School, "sf6-shs", "schoolYear=2027", MadeUpBlank.Of("sf6-shs"));

        var at = sheets["SHSF6"];
        at.Should().Contain(new Dictionary<string, string>
        {
            ["D3"] = "Sample School of Kathang-isip", ["I5"] = "2027-2028", ["D36"] = "Sample Head", ["A13"] = Track,
            ["M13"] = "1", ["N13"] = "0", ["O13"] = "1", ["P13"] = "0", ["Q13"] = "1", ["R13"] = "1", ["S13"] = "1", ["T13"] = "1", ["U13"] = "2",
            ["O21"] = "1", ["R21"] = "1", ["U21"] = "2", ["U33"] = "0", ["O34"] = "1", ["R34"] = "1", ["U34"] = "2",
        });
        at.Keys.Where(k => k[0] is >= 'D' and <= 'L' && int.Parse(k[1..]) is >= 13 and <= 34).Should().BeEmpty("those columns count a semester");
        at.Should().NotContainKeys("D5", "A14", "U14", "A24");
        Reasons(check).Should().Contain(r => r.StartsWith("grade11.track: ")).And.Contain(r => r.StartsWith("totals.grade11.semester: ") && r.Contains("three terms"));
        var clerk = await StaffRoles.SignInWithAsync(host, year.School, SchoolTypes.Guardian, [SchoolCapabilities.FillOfficialForms], SchoolTypes.SchoolYear);
        var less = JsonDocument.Parse(await ShouldBeAsync(await SendAsync(clerk, "sf6-shs/check?schoolYear=2027", MadeUpBlank.Of("sf6-shs")), HttpStatusCode.OK)).RootElement;
        Reasons(less).Should().Contain(r => r.EndsWith(YearGrades.NotRead));
    }

    [Fact]
    public async Task SF5B_lists_only_who_passed_both_years_of_senior_high_here()
    {
        var year = await YearSchool.StartAsync(host, 12, "Sample Core One", "Sample Core Two");
        await NameAsync(year, year.Section, Track);
        var both = await LearnerAsync(year, "Alpa", "male");
        var once = await LearnerAsync(year, "Bagsak", "male");
        var elsewhere = await LearnerAsync(year, "Dayo", "female");
        await GradeElevenAsync(year, (both, 80), (once, 70));
        foreach (var learner in new[] { both, once, elsewhere })
        {
            await GradedAsync(year, await year.School.EnrolAsync(learner, year.Section, 12), [85, 90]);
        }

        await year.LockAsync();
        await ShouldBeAsync(await StepAsync(year.School.Registrar, await year.EnrolAsync("Lumipat"), "TransferredOut", "2027-08-01", "Sample reason"), HttpStatusCode.OK);

        var (sheets, check) = await DrawAsync(year.School, "sf5b-shs", $"sectionId={year.Section}", MadeUpBlank.Of("sf5b-shs"));

        var at = sheets["SHSF-5B"];
        at.Should().Contain(new Dictionary<string, string>
        {
            ["E3"] = "Sample School of Kathang-isip", ["Q5"] = "2027-2028", ["T5"] = "Sample Kamagong 12", ["E7"] = Track, ["C15"] = "Alpa, Subok", ["S15"] = "Y",
            ["X17"] = "1", ["Y17"] = "0", ["Z17"] = "1", ["X21"] = "0", ["Z25"] = "1",
        }).And.NotContainKeys("C16", "C45", "E5", "T15", "X31", "Z34");
        Notes(check).Should().Contain(n => n.StartsWith("Passed Grade 12 and not listed: 2 learners.")).And.NotContain(n => n.Contains("Dayo"))
            .And.ContainSingle(n => n.StartsWith("1 learner who left is not listed."));
        Reasons(check).Should().Contain(r => r.StartsWith("summary.certificates: "));
    }

    [Theory]
    [InlineData(new[] { 2026 }, "Y")]
    [InlineData(new[] { 2025, 2026 }, "N")]
    [InlineData(new[] { 2025 }, null)]
    public void Two_school_years_are_counted_only_when_they_follow_each_other(int[] before, string? expected)
    {
        var section = new Section(Guid.NewGuid().ToString(), "Sample Narra", new GradeLevel(12), new SchoolYear(2027), null);
        var learner = new Learner("sample-1", null, "Halimbawa", "Subok", null, null, Sex.Male, new DateOnly(2010, 2, 3));
        SeniorYear[] years = [.. before.Select(start => new SeniorYear(11, start, start == before[^1])), new SeniorYear(12, 2027, true)];
        var member = new SectionMember(new Enrolment("sample-2", learner.Id, section.SchoolYear, section.GradeLevel, section.Id, EnrolmentStatus.Enrolled, null, null), learner);

        var form = CompleterForm.Of(null, section, [member], [new Completer(member, years)]);

        form.Values.Find("boys.0.name").Should().NotBeNull();
        (form.Values.Find("boys.0.completedInTwoYears") is FormText { Value: var written } ? written : null).Should().Be(expected);
    }

    [Fact]
    public async Task SF10_for_the_strengthened_senior_high_names_the_school_of_each_year_and_writes_no_grade()
    {
        var year = await YearSchool.StartAsync(host, 12, "Sample Core One", "Sample Core Two");
        await ShouldBeAsync(await year.School.UpdateAsync(year.School.Registrar, year.Section, ("AdviserName", "Guro Halimbawa")), HttpStatusCode.OK);
        var learner = await LearnerAsync(year, "Alpa", "male");
        await GradeElevenAsync(year, (learner, 80));
        await GradedAsync(year, await year.School.EnrolAsync(learner, year.Section, 12), [85, 90]);
        await year.LockAsync();

        var (sheets, check) = await DrawAsync(year.School, "sf10-sshs-2026", $"learnerId={learner}", MadeUpBlank.Of("sf10-sshs-2026"));

        sheets["FRONT"].Should().Contain(new Dictionary<string, string>
        {
            ["C7"] = "Alpa", ["K7"] = "Subok", ["P8"] = "Male", ["C22"] = "Sample School of Kathang-isip", ["W22"] = "Sample Earlier", ["S23"] = "2026-2027",
            ["C61"] = "Sample School of Kathang-isip", ["S62"] = "2026-2027",
        });
        sheets["BACK"].Should().Contain(new Dictionary<string, string> { ["W3"] = "Sample Kamagong 12", ["S4"] = "2027-2028", ["A23"] = "Guro Halimbawa", ["W38"] = "Sample Kamagong 12" });
        sheets.Values.SelectMany(s => s.Values).Should().NotContain(["80", "85", "90", "Sample Core One"], "a term is not a quarter, and a subject is not of one semester");
        Reasons(check).Should().Contain(r => r.StartsWith("semesters.electives: ")).And.Contain(r => r.StartsWith("eligibility: "));
        Notes(check).Should().Contain(n => n.Contains("three terms") && n.Contains("by hand"));
    }

    [Theory]
    [InlineData(11, 12)]
    [InlineData(12, 11)]
    public async Task SF10_with_one_year_of_two_says_only_that_the_other_grade_level_is_empty(int grade, int missing)
    {
        var year = await YearSchool.StartAsync(host, grade, "Sample Core One");
        await ShouldBeAsync(await year.School.UpdateAsync(year.School.Registrar, year.Section, ("AdviserName", "Guro Halimbawa")), HttpStatusCode.OK);
        var learner = await LearnerAsync(year, "Alpa", "male");
        await year.School.EnrolAsync(learner, year.Section, grade);

        var (_, check) = await DrawAsync(year.School, "sf10-sshs-2026", $"learnerId={learner}", MadeUpBlank.Of("sf10-sshs-2026"));

        Reasons(check).Should().ContainSingle(r => r.StartsWith("semesters: ")).Which.Should().Contain($"no year of Grade {missing} here").And.NotContain($"Grade {grade}");
        Reasons(check).Should().NotContain(r => r.Contains("names no section") || r.Contains("names no adviser"));
        Reasons(check).Should().Contain("semesters.school.id: The school profile has no school ID.");
    }

    [Fact]
    public async Task SF10_for_the_older_curriculum_gets_the_learner_and_no_semester()
    {
        var year = await YearSchool.StartAsync(host, 11, "Sample Core One");
        var enrolment = await GradedAsync(year, "Alpa", "female", [85]);
        await year.LockAsync();
        var learner = (await year.School.StoredAsync(enrolment))!.Data["Learner"];

        var (sheets, check) = await DrawAsync(year.School, "sf10-shs", $"learnerId={learner}", MadeUpBlank.Of("sf10-shs"));

        sheets["FRONT"].Should().Contain("F8", "Alpa").And.Contain("AN9", "Female").And.NotContainKeys("E23", "BA23", "AS25", "I31");
        Reasons(check).Should().Contain(r => r.StartsWith("semesters: ") && r.Contains("three terms"));
        await ShouldBeAsync(await SendAsync(year.School.Teacher, $"sf10-shs/fill?learnerId={learner}", MadeUpBlank.Of("sf10-shs")), HttpStatusCode.Forbidden);
    }

    /// <summary>The official file gets the same values in the same cells as the made-up one, and everything it had is still there.</summary>
    [Fact]
    public async Task The_official_blanks_get_these_values_and_nothing_else_of_them_changes()
    {
        string[] forms = ["sf5a-shs", "sf5b-shs", "sf6-shs", "sf10-shs", "sf10-sshs-2026"];
        var blanks = forms.ToDictionary(f => f, f => FormsFromRecordsTests.Blank(f, official: true));
        var year = await YearSchool.StartAsync(host, 12, "Sample Core One", "Sample Core Two");
        await NameAsync(year, year.Section, Track);
        var learner = await LearnerAsync(year, "Alpa", "male");
        await GradeElevenAsync(year, (learner, 80));
        await GradedAsync(year, await year.School.EnrolAsync(learner, year.Section, 12), [85, 90]);
        await year.LockAsync();
        var query = $"sectionId={year.Section}&learnerId={learner}&schoolYear=2027";

        foreach (var (form, blank) in blanks)
        {
            var (official, _) = await DrawAsync(year.School, form, query, blank);
            var (madeUp, _) = await DrawAsync(year.School, form, query, MadeUpBlank.Of(form));
            var file = await (await SendAsync(year.School.Registrar, $"{form}/fill?{query}", blank)).Content.ReadAsByteArrayAsync(TestContext.Current.CancellationToken);

            madeUp.Values.Sum(s => s.Count).Should().BeGreaterThan(4, form);
            Flat(official).Should().BeEquivalentTo(Flat(madeUp), form);
            // Emptied on every copy, because somebody left something there. The map says where and why.
            var emptied = OfficialForms.Find(form)!.Map!.Clear.Select(c => c.Range);
            WorkbookComparer.Compare(blank, file).Where(d => d.Kind != WorkbookDifferenceKind.Merge && !emptied.Contains(d.At)).Select(d => $"{d.Sheet}!{d.At}").Distinct()
                .Should().BeEquivalentTo(Flat(official).Keys, "only these cells of {0} may change", form);
        }
    }

    private static Dictionary<string, string> Flat(IReadOnlyDictionary<string, Dictionary<string, string>> sheets) =>
        sheets.SelectMany(s => s.Value.Select(c => (At: $"{s.Key}!{c.Key}", c.Value))).ToDictionary(c => c.At, c => c.Value);

    private static List<string> Notes(JsonElement check) => [.. check.GetProperty("notes").EnumerateArray().Select(n => n.GetString()!)];

    private static async Task NameAsync(YearSchool year, Guid section, string track) =>
        await ShouldBeAsync(await year.School.UpdateAsync(year.School.Registrar, section, ("TrackStrand", track)), HttpStatusCode.OK);

    private static Task<Guid> LearnerAsync(YearSchool year, string lastName, string sex)
    {
        var data = LearnerData(lastName, $"9999{Random.Shared.Next(100_000_000):00000000}");
        data["Sex"] = sex;
        return year.School.AddAsync(year.School.Registrar, SchoolTypes.Learner, data);
    }

    private static async Task<Guid> GradedAsync(YearSchool year, string lastName, string sex, int[] grades)
    {
        var enrolment = await year.School.EnrolAsync(await LearnerAsync(year, lastName, sex), year.Section, year.Grade);
        await GradedAsync(year, enrolment, grades);
        return enrolment;
    }

    /// <summary>One grade for each learning area, the same in all three terms.</summary>
    private static async Task GradedAsync(YearSchool year, Guid enrolment, int[] grades)
    {
        foreach (var (area, grade) in year.Classes.Keys.Zip(grades))
        {
            await year.GradeAsync(enrolment, area, grade, grade, grade);
        }
    }

    /// <summary>Grade 11 of the year before, with one learning area and every term of it locked.</summary>
    private static async Task GradeElevenAsync(YearSchool year, params (Guid Learner, int Grade)[] learners)
    {
        var school = year.School;
        var before = await school.AddAsync(school.Registrar, SchoolTypes.SchoolYear, new { StartYear = 2026, AgeCutOff = "2026-10-31" });
        var section = await school.AddAsync(school.Registrar, SchoolTypes.Section, new { Name = "Sample Earlier", GradeLevel = 11, SchoolYear = before, Adviser = UserIdOf(school.Teacher) });
        var taught = await school.AddClassAsync(section, school.Teacher, "SAMPLE-EARLIER", "Sample Earlier Core", ("WeightGroup", "shs-core"));
        var terms = new List<Guid>();
        foreach (var (number, from, to) in new[] { (1, "2026-06-15", "2026-09-11"), (2, "2026-09-14", "2026-12-18"), (3, "2027-01-04", "2027-04-02") })
        {
            terms.Add(await school.AddAsync(school.Registrar, SchoolTypes.Term, new { SchoolYear = before, Number = number, Name = $"Sample term {number}", StartsOn = from, EndsOn = to }));
        }

        foreach (var (learner, grade) in learners)
        {
            var enrolment = await school.AddAsync(school.Registrar, SchoolTypes.Enrolment, new { Learner = learner, SchoolYear = before, GradeLevel = 11, Section = section, Origin = "new" });
            await school.AddAsync(school.Cashier, SchoolTypes.LedgerEntry, Entry(enrolment, "charge", 1000.50m));
            await ShouldBeAsync(await StepAsync(school.Registrar, enrolment, "Assessed", "2026-06-10"), HttpStatusCode.OK);
            await ShouldBeAsync(await StepAsync(school.Registrar, enrolment, "Enrolled", "2026-06-15"), HttpStatusCode.OK);
            foreach (var term in terms)
            {
                await school.AddAsync(school.Registrar, SchoolTypes.OutsideGrade, new
                {
                    Class = taught, Term = term, Enrolment = enrolment, School = "Sample Other School", Grade = grade, Evidence = "Sample report card",
                });
            }
        }

        foreach (var term in terms)
        {
            await ShouldBeAsync(await year.LockAsync(taught, term), HttpStatusCode.OK);
        }
    }
}
