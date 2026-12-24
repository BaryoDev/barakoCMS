using System.Net;
using System.Net.Http.Json;
using FluentAssertions;
using PhSchool.Module.ContentTypes;
using PhSchool.Module.Roles;
using Xunit;
using static PhSchool.Module.Tests.TestSchool;

namespace PhSchool.Module.Tests;

[Collection(nameof(SchoolCollection))]
public class SchoolRoleTests(SchoolHost host)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    // Written out by hand and not read from SchoolRoleRules, so a slip there shows up here.
    // R reads, W reads, creates and updates, P reads and creates, U reads and updates, a dash is nothing.
    private static readonly (string Type, string Registrar, string Cashier, string Teacher, string Principal, string Auditor)[] Matrix =
    [
        ("school-profile",    "R", "R", "R", "W", "R"),
        ("school-year",       "W", "R", "R", "W", "R"),
        ("school-term",       "W", "R", "R", "W", "R"),
        ("section",           "W", "R", "R", "W", "R"),
        ("subject",           "W", "R", "R", "W", "R"),
        ("document-requirement", "W", "R", "R", "W", "R"),
        ("class",             "W", "-", "R", "W", "R"),
        ("learner",           "W", "R", "R", "R", "R"),
        ("guardian",          "W", "R", "-", "R", "-"),
        ("learner-document",  "W", "-", "-", "R", "R"),
        ("enrolment",         "W", "R", "R", "R", "R"),
        ("class-record-item", "R", "-", "W", "R", "R"),
        ("score",             "R", "-", "W", "R", "R"),
        ("attendance-day",    "R", "-", "W", "R", "R"),
        ("fee-schedule-line", "R", "R", "-", "W", "R"),
        ("subsidy-grant",     "W", "R", "-", "R", "R"),
        ("billing-statement", "W", "U", "-", "R", "R"),
        ("billing-line",      "W", "U", "-", "R", "R"),
        ("voucher-programme", "W", "R", "-", "W", "R"),
        ("programme-term",    "W", "R", "-", "W", "R"),
        ("slot-allotment",    "W", "R", "-", "W", "R"),
        ("payment-plan",      "-", "R", "-", "W", "R"),
        ("payment-plan-date", "-", "R", "-", "W", "R"),
        ("instalment",        "-", "W", "-", "R", "R"),
        ("ledger-entry",      "-", "P", "-", "R", "R"),
        ("billing-summary-line", "W", "-", "-", "R", "R"),
        ("transfer-record",   "W", "-", "-", "R", "R"),
        ("tuition-increase",  "-", "R", "-", "W", "R"),
        ("tuition-increase-use", "-", "R", "-", "W", "R"),
    ];

    [Fact]
    public async Task Every_role_reads_creates_and_updates_only_what_it_should()
    {
        var school = await OpenAsync(host);
        var entries = await OneOfEachAsync(school);
        entries.Keys.Should().BeEquivalentTo(Matrix.Select(m => m.Type)).And.HaveCount(29);

        var wrong = new List<string>();
        foreach (var row in Matrix)
        {
            foreach (var (role, caller, may) in new[]
            {
                ("registrar", school.Registrar, row.Registrar), ("cashier", school.Cashier, row.Cashier),
                ("teacher", school.Teacher, row.Teacher), ("principal", school.Principal, row.Principal),
                ("auditor", school.Auditor, row.Auditor),
            })
            {
                var (id, data) = entries[row.Type];
                await NoteAsync(wrong, $"{role} reading {row.Type}", may != "-", await caller.GetAsync($"/api/contents/{id}", Ct), HttpStatusCode.Forbidden);
                // The same entry again: allowed means core got past the role and answered on the content.
                await NoteAsync(wrong, $"{role} creating {row.Type}", may is "W" or "P", await CreateAsync(caller, row.Type, data), HttpStatusCode.Forbidden);
                await NoteAsync(wrong, $"{role} updating {row.Type}", may is "W" or "U",
                    await caller.PutAsJsonAsync($"/api/contents/{id}", new { data = Named(data) }, Ct), HttpStatusCode.Forbidden);
                await NoteAsync(wrong, $"{role} erasing {row.Type}", false, await caller.DeleteAsync($"/api/contents/{id}/erase", Ct), HttpStatusCode.Forbidden);
            }
        }

        wrong.Should().BeEmpty();
    }

    [Fact]
    public async Task An_anonymous_caller_is_refused_everywhere()
    {
        var school = await OpenAsync(host);
        var learner = await school.AddLearnerAsync();
        var nobody = host.CreateClient();
        nobody.DefaultRequestHeaders.Add("X-Tenant", school.Slug);

        foreach (var path in new[]
        {
            "/api/contents?contentType=learner", $"/api/contents/{learner}", $"/api/contents/{learner}/history",
            $"/api/schools/learners/{learner}/record", $"/api/schools/classes/{school.Class}/learners",
        })
        {
            await ShouldBeAsync(await nobody.GetAsync(path, Ct), HttpStatusCode.Unauthorized);
        }

        await ShouldBeAsync(await CreateAsync(nobody, SchoolTypes.Learner, LearnerData()), HttpStatusCode.Unauthorized);
        foreach (var path in new[] { "/api/public/content/learner", $"/api/public/content/learner/{learner}", "/api/public/learner" })
        {
            var response = await nobody.GetAsync(path, Ct);
            response.IsSuccessStatusCode.Should().BeFalse(path);
            (await response.Content.ReadAsStringAsync(Ct)).Should().NotContain("Halimbawa");
        }
    }

    [Fact]
    public async Task Only_a_registrar_moves_an_enrolment()
    {
        var school = await OpenAsync(host);
        var enrolment = await school.ApplyAsync(await school.AddLearnerAsync());
        await school.AddAsync(school.Cashier, SchoolTypes.LedgerEntry, Entry(enrolment, "charge", 100m));

        foreach (var caller in new[] { school.Cashier, school.Teacher, school.Principal, school.Auditor })
        {
            await ShouldBeAsync(await MoveAsync(caller, enrolment, "Assess", new { AssessedOn = "2027-06-10" }), HttpStatusCode.Forbidden);
            await ShouldBeAsync(await StepAsync(caller, enrolment, "Assessed", "2027-06-10"), HttpStatusCode.Forbidden);
        }

        (await school.StoredAsync(enrolment))!.LifecycleState.Should().NotBe("Assessed");
        await ShouldBeAsync(await MoveAsync(school.Registrar, enrolment, "Assess", new { AssessedOn = "2027-06-10" }), HttpStatusCode.OK);
        (await school.StoredAsync(enrolment))!.LifecycleState.Should().Be("Assessed");
    }

    [Theory]
    [InlineData("registrar", true, true, true, true)]
    [InlineData("principal", true, true, false, false)]
    [InlineData("auditor", true, false, false, false)]
    [InlineData("cashier", false, false, false, false)]
    [InlineData("teacher", false, false, false, false)]
    public async Task A_role_sees_only_its_own_sensitive_fields_of_a_learner(string role, bool lrn, bool birthDate, bool address, bool health)
    {
        const string number = "999900000011";
        var school = await OpenAsync(host);
        var learner = await school.AddLearnerAsync("Lihim", number);
        var caller = Caller(school, role);

        var data = (await ReadAsync(caller, $"/api/contents/{learner}")).GetProperty("data");
        var list = (await ReadAsync(caller, "/api/contents?contentType=learner")).GetProperty("items");

        data.TryGetProperty("LastName", out _).Should().BeTrue();
        data.TryGetProperty("Lrn", out _).Should().Be(lrn);
        data.TryGetProperty("BirthDate", out _).Should().Be(birthDate);
        data.TryGetProperty("Address", out _).Should().Be(address);
        data.TryGetProperty("HealthNotes", out _).Should().Be(health);

        list.GetArrayLength().Should().Be(1);
        list.GetRawText().Contains(number).Should().Be(lrn);
        list.GetRawText().Contains("Kathang-isip").Should().Be(address);
        list.GetRawText().Contains("2014-02-03").Should().Be(birthDate);
        (await ListIdsAsync(caller, SchoolTypes.Learner, $"&search={number}")).Should().HaveCount(lrn ? 1 : 0, "a hidden value cannot be searched for");
        var history = await caller.GetAsync($"/api/contents/{learner}/history", Ct);
        (await history.Content.ReadAsStringAsync(Ct)).Contains(number).Should().Be(history.IsSuccessStatusCode && lrn);
    }

    [Theory]
    [InlineData("registrar", true, true)]
    [InlineData("cashier", true, false)]
    [InlineData("principal", true, false)]
    public async Task A_guardians_contacts_are_shown_by_role(string role, bool phone, bool address)
    {
        var school = await OpenAsync(host);
        var guardian = await school.AddAsync(school.Registrar, SchoolTypes.Guardian, new
        {
            Learner = await school.AddLearnerAsync(), Name = "Sample Guardian", Phone = "000-0000", Address = "1 Kathang-isip Street",
        });

        var data = (await ReadAsync(Caller(school, role), $"/api/contents/{guardian}")).GetProperty("data");

        data.TryGetProperty("Phone", out _).Should().Be(phone);
        data.TryGetProperty("Address", out _).Should().Be(address);
    }

    [Fact]
    public async Task A_role_that_cannot_see_a_field_does_not_learn_a_duplicate_lrn_from_a_filter()
    {
        var school = await OpenAsync(host);
        await school.AddLearnerAsync("Lihim", "999900000012");

        const string filter = "/api/contents?contentType=learner&filter[Lrn][eq]=999900000012";
        (await ReadAsync(school.Registrar, filter)).GetProperty("items").GetArrayLength().Should().Be(1, "the filter works for one who sees the field");
        var response = await school.Teacher.GetAsync(filter, Ct);

        var body = await response.Content.ReadAsStringAsync(Ct);
        body.Should().NotContain("999900000012").And.NotContain("Lihim");
    }

    [Fact]
    public async Task A_teacher_sees_and_marks_only_their_own_classes()
    {
        var school = await OpenAsync(host);
        var colleague = await school.SignInAsync(SchoolRoles.Teacher);
        var otherSection = await school.AddSectionAsync("Sample Molave", colleague);
        var otherClass = await school.AddClassAsync(otherSection, colleague, "SAMPLE-2");
        var learner = await school.EnrolAsync(await school.AddLearnerAsync());
        var item = await school.AddItemAsync();
        var score = await school.AddAsync(school.Teacher, SchoolTypes.Score, new { Item = item, school.Class, Enrolment = learner, Points = 15 });

        (await ListIdsAsync(school.Teacher, SchoolTypes.Class)).Should().Equal(school.Class);
        (await ListIdsAsync(colleague, SchoolTypes.Class)).Should().Equal(otherClass);
        (await ListIdsAsync(colleague, SchoolTypes.Score)).Should().BeEmpty();
        await ShouldBeAsync(await colleague.GetAsync($"/api/contents/{score}", Ct), HttpStatusCode.Forbidden);
        await ShouldBeAsync(await school.UpdateAsync(colleague, score, ("Points", 20)), HttpStatusCode.Forbidden);
        await ShouldBeAsync(await CreateAsync(colleague, SchoolTypes.ClassRecordItem, school.ItemData(school.Class)), HttpStatusCode.BadRequest);
        await ShouldBeAsync(await CreateAsync(colleague, SchoolTypes.AttendanceDay, new
        {
            Enrolment = learner, school.Section, Day = "2027-06-15", Mark = "absent",
        }), HttpStatusCode.BadRequest);
        await ShouldBeAsync(await colleague.GetAsync($"/api/schools/classes/{school.Class}/learners", Ct), HttpStatusCode.NotFound);

        // Moving the score to their own class is not a way in either.
        await ShouldBeAsync(await school.UpdateAsync(school.Teacher, score, ("Class", otherClass)), HttpStatusCode.Forbidden);
        (await school.StoredAsync(score))!.Data["Points"].Should().Be(15L);
    }

    private static HttpClient Caller(TestSchool school, string role) => role switch
    {
        "registrar" => school.Registrar,
        "cashier" => school.Cashier,
        "teacher" => school.Teacher,
        "principal" => school.Principal,
        _ => school.Auditor,
    };

    private static async Task NoteAsync(List<string> wrong, string what, bool allowed, HttpResponseMessage response, HttpStatusCode refusal)
    {
        if (allowed == (response.StatusCode == refusal) || response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.InternalServerError)
        {
            wrong.Add($"{what} answered {(int)response.StatusCode}: {await response.Content.ReadAsStringAsync(Ct)}");
        }
    }

    private static async Task<Dictionary<string, (Guid Id, object Data)>> OneOfEachAsync(TestSchool school)
    {
        var made = new Dictionary<string, (Guid Id, object Data)>();
        async Task<Guid> Add(HttpClient by, string type, object data)
        {
            var id = await school.AddAsync(by, type, data);
            made[type] = (id, data);
            return id;
        }

        async Task Existing(string type, Guid id) => made[type] = (id, (await school.StoredAsync(id))!.Data);

        await Existing("school-year", school.Year);
        await Existing("school-term", school.Term);
        await Existing("section", school.Section);
        await Existing("class", school.Class);
        await Add(school.Principal, "school-profile", new { Name = "Sample School of Kathang-isip" });
        await Add(school.Registrar, "subject", new { Code = "SAMPLE-9", Name = "Sample subject" });
        await Add(school.Principal, "document-requirement", new
        {
            SchoolYear = school.Year, Code = "sample-form", Name = "Sample form", NeededFor = "enrolment", Blocks = false,
        });
        var learner = await Add(school.Registrar, "learner", LearnerData());
        await Add(school.Registrar, "guardian", new { Learner = learner, Name = "Sample Guardian", Phone = "000-0000" });
        await Add(school.Registrar, "learner-document", new { Learner = learner, Kind = "sample-form", Status = "pending" });
        var enrolment = await school.EnrolAsync(learner);
        await Existing("enrolment", enrolment);
        var item = await Add(school.Teacher, "class-record-item", school.ItemData(school.Class));
        await Add(school.Teacher, "score", new { Item = item, school.Class, Enrolment = enrolment, Points = 12.5 });
        await Add(school.Teacher, "attendance-day", new { Enrolment = enrolment, school.Section, Day = "2027-06-15", Mark = "present" });
        await Add(school.Principal, "fee-schedule-line", new { SchoolYear = school.Year, GradeLevel = 7, Code = "TUITION", Name = "Sample tuition", Amount = 1000.50, Category = "tuition" });
        var programme = await Add(school.Principal, "voucher-programme", new { SchoolYear = school.Year, Code = "sample-voucher", Name = "Sample voucher" });
        await Add(school.Principal, "programme-term", new
        {
            Programme = programme, Term = "lrn-required", Yes = true, SourceStatus = "school-policy", SourceTitle = "Sample rule",
        });
        await Add(school.Principal, "slot-allotment", new { Programme = programme, GradeLevel = 7, Slots = 5 });
        await Add(school.Registrar, "subsidy-grant", new { Enrolment = enrolment, Program = "sample-voucher", Amount = 500, Status = "active" });
        var bill = await Add(school.Registrar, "billing-statement", new { SchoolYear = school.Year, Program = "sample-voucher", Number = "SAMPLE-BATCH-1" });
        await Add(school.Registrar, "billing-line", new { Statement = bill, Learner = learner, GradeLevel = 7, Amount = 500, Status = "draft" });
        await Add(school.Registrar, "billing-summary-line", new { Statement = bill, GradeLevel = 7, Learners = 1, Total = 500 });
        await Add(school.Registrar, "transfer-record", new { Learner = learner, OtherSchoolId = "SAMPLE-9", LastSchoolYear = 2026, GradeLevel = 6 });
        var increase = await Add(school.Principal, "tuition-increase", new { SchoolYear = school.Year });
        await Add(school.Principal, "tuition-increase-use", new { Increase = increase, Use = "other", Amount = 10, Description = "Sample use" });
        var plan = await Add(school.Principal, "payment-plan", new { SchoolYear = school.Year, Code = "SAMPLE", Name = "Sample plan", Remainder = "last-instalment" });
        await Add(school.Principal, "payment-plan-date", new { Plan = plan, Number = 1, DueOn = "2027-08-15" });
        await Add(school.Cashier, "instalment", new { Enrolment = enrolment, Number = 1, DueOn = "2027-08-15", Amount = 20 });
        await Add(school.Cashier, "ledger-entry", Entry(enrolment, "charge", 20m));
        return made;
    }
}
