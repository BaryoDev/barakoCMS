using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using PhSchool.Module.ContentTypes;
using PhSchool.Module.Roles;
using Xunit;
using static PhSchool.Module.Tests.TestSchool;

namespace PhSchool.Module.Tests;

/// <summary>
/// The school year 2027-28 of a made-up school with two sections of Grade 7, one step at a time and each on its own day.
/// What the learners do is in <see cref="MadeUpYearTests"/>, with everything that must come out worked out by hand.
/// </summary>
internal sealed class MadeUpYear : IDisposable
{
    public const string English = "English";
    public const string Mathematics = "Mathematics";
    public const string Molave = "Sample Molave";
    public const string Yakal = "Sample Yakal";

    private static readonly (string Component, int Highest)[] Work =
    [
        ("written-work", 20), ("written-work", 30), ("performance-task", 50), ("summative-test-1", 30), ("summative-test-2", 30), ("term-examination", 50),
    ];

    private readonly TestClock _clock;
    private readonly Dictionary<(string Section, string Area), Guid> _classes = [];
    private readonly Dictionary<(string Section, string Area, int Term), IReadOnlyList<Guid>> _work = [];
    private IDisposable? _day;

    private MadeUpYear(TestSchool school, TestClock clock) => (School, _clock, Vouchers) = (school, clock, new VoucherSchool(school));

    public TestSchool School { get; }

    public VoucherSchool Vouchers { get; }

    /// <summary>The teacher and adviser of the second section. <see cref="TestSchool.Teacher"/> has the first.</summary>
    public HttpClient Colleague { get; private set; } = null!;

    public Dictionary<string, Guid> Sections { get; } = [];

    public List<Guid> Terms { get; } = [];

    /// <summary>The enrolment of each learner by family name.</summary>
    public Dictionary<string, Guid> Enrolments { get; } = [];

    public Dictionary<string, Guid> Learners { get; } = [];

    public AccountBook Book { get; } = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public static async Task<MadeUpYear> OpenAsync(SchoolHost host)
    {
        var clock = host.Services.GetRequiredService<TestClock>();
        var first = clock.On("2027-05-31");
        var year = new MadeUpYear(await TestSchool.OpenAsync(host), clock) { _day = first };
        await year.SetUpAsync();
        return year;
    }

    public void Dispose() => _day?.Dispose();

    /// <summary>From here it is this day for the whole host.</summary>
    public void It_is(string day)
    {
        _day?.Dispose();
        _day = _clock.On(day);
    }

    public HttpClient TeacherOf(string section) => section == Molave ? School.Teacher : Colleague;

    public Guid ClassOf(string section, string area) => _classes[(section, area)];

    private async Task SetUpAsync()
    {
        var s = School;
        await s.AddAsync(s.Principal, SchoolTypes.Profile, new
        {
            Name = "Sample School of Kathang-isip", SchoolId = "SAMPLE-1", Region = "Sample Region", Division = "Sample Division", District = "Sample District", SchoolHead = "Punong Halimbawa",
        });
        await s.AddAsync(s.Principal, SchoolTypes.GradingPolicy, new { SchoolYear = s.Year, Adoption = "as-written" });
        await ShouldBeAsync(await s.UpdateAsync(s.Registrar, s.Year, ("StartsOn", "2027-06-14"), ("EndsOn", "2028-03-31")), HttpStatusCode.OK);
        Terms.AddRange([s.Term, await s.AddTermAsync(2, "2027-09-13", "2027-12-17"), await s.AddTermAsync(3, "2028-01-04", "2028-03-31")]);
        foreach (var term in Terms)
        {
            await ShouldBeAsync(await s.UpdateAsync(s.Registrar, term, ("ClassDays", 4)), HttpStatusCode.OK);
        }

        Colleague = await s.SignInAsync(SchoolRoles.Teacher);
        var subjects = new Dictionary<string, Guid>();
        foreach (var area in new[] { English, Mathematics })
        {
            subjects[area] = await s.AddAsync(s.Registrar, SchoolTypes.Subject, new { Code = area.ToUpperInvariant(), Name = area });
        }

        foreach (var section in new[] { Molave, Yakal })
        {
            Sections[section] = await s.AddSectionAsync(section, TeacherOf(section), 30);
            await ShouldBeAsync(await s.UpdateAsync(s.Registrar, Sections[section], ("AdviserName", $"Guro {section}")), HttpStatusCode.OK);
            foreach (var (area, subject) in subjects)
            {
                _classes[(section, area)] = await s.AddAsync(s.Registrar, SchoolTypes.Class, new
                {
                    Subject = subject, Section = Sections[section], Teacher = UserIdOf(TeacherOf(section)), TeacherName = $"Guro {section}", WeightGroup = "academic",
                });
            }
        }

        await Vouchers.EnterProgrammeAsync(5);
        await Vouchers.EnterFeesAsync();
    }

    /// <summary>A learner with everything the LIS asks for, applied to a section.</summary>
    public async Task ApplyAsync(string lastName, string sex, string section, string origin = "new")
    {
        var number = Learners.Count + 1;
        var learner = await School.AddAsync(School.Registrar, SchoolTypes.Learner, new
        {
            LastName = lastName, FirstName = "Subok", MiddleName = "Katha", Sex = sex, BirthDate = $"2014-0{number}-15", Lrn = $"99990000{number:0000}",
            Address = $"{number} Kathang-isip Street, Sample Town", MothersMaidenName = $"Ina {lastName}", MotherTongue = "Sample tongue",
        });
        await School.AddAsync(School.Registrar, SchoolTypes.Guardian, new { Learner = learner, Name = $"Ama {lastName}", Relationship = "Father", Phone = "0999 000 0000" });
        await School.AddAsync(School.Registrar, SchoolTypes.LearnerDocument, new { Learner = learner, Kind = "sample-form", Status = "received", SchoolYear = School.Year });
        Learners[lastName] = learner;
        Enrolments[lastName] = await School.AddAsync(School.Registrar, SchoolTypes.Enrolment, new
        {
            Learner = learner, SchoolYear = School.Year, GradeLevel = 7, Section = Sections[section], Origin = origin,
        });
    }

    public async Task StepAsync(string lastName, string to, string on, string? reason = null) =>
        await ShouldBeAsync(await TestSchool.StepAsync(School.Registrar, Enrolments[lastName], to, on, reason), HttpStatusCode.OK, $"{lastName} to {to}");

    public async Task ComeInAsync(string lastName, string on, string firstDay)
    {
        await StepAsync(lastName, "Enrolled", on);
        await ShouldBeAsync(await School.UpdateAsync(School.Registrar, Enrolments[lastName], ("FirstAttendance", firstDay)), HttpStatusCode.OK);
    }

    /// <summary>One class day of a section. Everybody named was there, but for those who were absent.</summary>
    public async Task AttendAsync(string section, string day, string[] learners, params string[] absent)
    {
        It_is(day);
        foreach (var learner in learners)
        {
            await School.AddAsync(TeacherOf(section), SchoolTypes.AttendanceDay, new
            {
                Enrolment = Enrolments[learner], Section = Sections[section], Day = day, Mark = absent.Contains(learner) ? "absent" : "present",
            });
        }
    }

    /// <summary>The assessments of one term in both learning areas of a section.</summary>
    public async Task GiveWorkAsync(string section, int term, string on)
    {
        foreach (var area in new[] { English, Mathematics })
        {
            var items = new List<Guid>();
            foreach (var (component, highest) in Work)
            {
                items.Add(await School.AddAsync(TeacherOf(section), SchoolTypes.ClassRecordItem, new
                {
                    Class = ClassOf(section, area), Term = Terms[term - 1], Component = component, Title = $"Sample {component}", HighestPossibleScore = highest, GivenOn = on,
                }));
            }

            _work[(section, area, term)] = items;
        }
    }

    public async Task ScoreAsync(string section, string area, int term, string lastName, params int[] points)
    {
        points.Should().HaveCount(Work.Length);
        var rows = _work[(section, area, term)].Zip(points, (item, p) => ClassRecord.Row(item, Enrolments[lastName], p));
        await ShouldBeAsync(await TeacherOf(section).PutAsJsonAsync($"/api/schools/classes/{ClassOf(section, area)}/scores", new { scores = rows }, Ct), HttpStatusCode.OK, $"{lastName}, {area} {term}");
    }

    public async Task CorrectAsync(string section, string area, int term, string lastName, int item, int was, int now) =>
        await ShouldBeAsync(
            await TeacherOf(section).PutAsJsonAsync(
                $"/api/schools/classes/{ClassOf(section, area)}/scores",
                new { scores = new[] { ClassRecord.Row(_work[(section, area, term)][item], Enrolments[lastName], now, was) } }, Ct),
            HttpStatusCode.OK);

    public async Task LockAsync(string section, int term, params string[] areas)
    {
        foreach (var area in areas.Length == 0 ? [English, Mathematics] : areas)
        {
            var url = $"/api/schools/classes/{ClassOf(section, area)}/terms/{Terms[term - 1]}/lock";
            await ShouldBeAsync(await TeacherOf(section).PostAsync(url, null, Ct), HttpStatusCode.OK, $"{section}, {area} {term}");
        }
    }

    public async Task ReopenAsync(string section, int term, string area) => await ShouldBeAsync(
        await School.Principal.PostAsJsonAsync($"/api/schools/classes/{ClassOf(section, area)}/terms/{Terms[term - 1]}/reopening", new { reason = "Sample correction" }, Ct), HttpStatusCode.OK);

    /// <summary>The fees of everybody of Grade 7 who only applied. Every one of them is entered in the book as well.</summary>
    public async Task ChargeAsync(string on, Guid? plan, string[] expected)
    {
        var answer = await ShouldBeAsync(
            await School.Cashier.PostAsJsonAsync("/api/schools/assessments", new { schoolYear = 2027, gradeLevel = 7, on, planId = plan }, Ct), HttpStatusCode.OK);
        JsonDocument.Parse(answer).RootElement.GetProperty("assessed").EnumerateArray().Select(a => a.GetProperty("displayName").GetString()!.Split(',')[0]).Should().BeEquivalentTo(expected);
        foreach (var lastName in expected)
        {
            Book.Charge(Learners[lastName], on, 20_000_10);
            Book.Charge(Learners[lastName], on, 1_500_05);
        }
    }

    public async Task<Guid> PayAsync(string lastName, string on, long centavos, string? programme = null)
    {
        It_is(on);
        var response = await School.Cashier.PostAsJsonAsync(
            $"/api/schools/enrolments/{Enrolments[lastName]}/payments", new { amount = AccountBook.Pesos(centavos), paidOn = on, program = programme }, Ct);
        var id = JsonDocument.Parse(await ShouldBeAsync(response, HttpStatusCode.OK)).RootElement.GetProperty("id").GetGuid();
        if (programme is null)
        {
            Book.Paid(Learners[lastName], on, centavos);
        }
        else
        {
            Book.PaidByProgramme(Learners[lastName], on, centavos);
        }

        return id;
    }

    public async Task VoidAsync(string lastName, Guid payment, string on, long centavos)
    {
        It_is(on);
        await ShouldBeAsync(await School.Cashier.PostAsJsonAsync($"/api/schools/ledger/{payment}/void", new { voidedOn = on, reason = "Sample wrong amount" }, Ct), HttpStatusCode.OK);
        Book.TakenBack(Learners[lastName], on, centavos);
    }

    public async Task RefundAsync(string lastName, string on, long centavos)
    {
        It_is(on);
        await ShouldBeAsync(await School.Cashier.PostAsJsonAsync(
            $"/api/schools/enrolments/{Enrolments[lastName]}/refunds", new { amount = AccountBook.Pesos(centavos), refundedOn = on, reason = "Sample overpayment" }, Ct), HttpStatusCode.OK);
        Book.TakenBack(Learners[lastName], on, centavos);
    }

    public async Task DiscountAsync(string lastName, string on, long centavos)
    {
        It_is(on);
        await School.AddAsync(School.Cashier, SchoolTypes.LedgerEntry, Entry(Enrolments[lastName], "discount", AccountBook.Pesos(centavos), reason: "Sample reason", on: on));
        Book.Discount(Learners[lastName], on, centavos);
    }

    public async Task<JsonElement> IssueCardAsync(string lastName, int throughTerm) =>
        JsonDocument.Parse(await ShouldBeAsync(await YearSchool.IssueAsync(School.Registrar, Enrolments[lastName], throughTerm), HttpStatusCode.OK, lastName)).RootElement;

    /// <summary>A decision about a term in which a learner has scores in two sections.</summary>
    public async Task DecideMoveAsync(string lastName, string section, string area, int term, string choice) =>
        await School.AddAsync(School.Principal, SchoolTypes.MovedTermDecision, new
        {
            Class = ClassOf(section, area), Term = Terms[term - 1], Enrolment = Enrolments[lastName], Choice = choice, Reason = "Sample reason",
        });
}
