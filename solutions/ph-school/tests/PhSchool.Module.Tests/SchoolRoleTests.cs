using System.Net;
using System.Net.Http.Json;
using FluentAssertions;
using barakoCMS.Models;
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
    // R reads, W reads, creates and updates, P reads and creates, U reads and updates, H creates and updates
    // and cannot read, N creates and cannot read, a dash is nothing.
    private static readonly (string Type, string Registrar, string Cashier, string Teacher, string Principal, string Auditor, string Health)[] Matrix =
    [
        ("school-profile",    "R", "R", "R", "W", "R", "R"),
        ("school-year",       "W", "R", "R", "W", "R", "R"),
        ("school-term",       "W", "R", "R", "W", "R", "R"),
        ("section",           "W", "R", "R", "W", "R", "R"),
        ("subject",           "W", "R", "R", "W", "R", "R"),
        ("document-requirement", "W", "R", "R", "W", "R", "R"),
        ("class",             "W", "-", "R", "W", "R", "-"),
        ("learner",           "W", "R", "-", "R", "R", "R"),
        ("guardian",          "W", "R", "-", "R", "-", "-"),
        ("learner-document",  "W", "-", "-", "R", "R", "-"),
        ("enrolment",         "W", "R", "-", "R", "R", "R"),
        ("class-record-item", "R", "-", "W", "R", "R", "-"),
        ("score",             "R", "-", "W", "R", "R", "-"),
        ("grading-policy",    "R", "-", "R", "W", "R", "-"),
        ("approved-weights",  "R", "-", "R", "W", "R", "-"),
        ("score-excuse",      "R", "-", "R", "W", "R", "-"),
        ("learning-rating",   "R", "-", "W", "R", "R", "-"),
        ("year-end-rating",   "R", "-", "W", "R", "R", "-"),
        ("outside-grade",     "W", "-", "R", "R", "R", "-"),
        ("term-lock",         "P", "-", "P", "P", "R", "-"),
        ("term-reopening",    "R", "-", "R", "P", "R", "-"),
        ("moved-term-decision", "R", "-", "R", "W", "R", "-"),
        ("head-decision",     "R", "-", "-", "W", "R", "-"),
        ("remedial-mark",     "W", "-", "-", "R", "R", "-"),
        ("award-clearance",   "R", "-", "-", "W", "-", "-"),
        ("report-card-issue", "N", "-", "-", "-", "-", "-"),
        ("attendance-day",    "R", "-", "W", "R", "R", "-"),
        ("health-record",     "H", "-", "-", "-", "-", "H"),
        ("fee-schedule-line", "R", "R", "-", "W", "R", "-"),
        ("subsidy-grant",     "W", "R", "-", "R", "R", "-"),
        ("billing-statement", "W", "U", "-", "R", "R", "-"),
        ("billing-line",      "W", "U", "-", "R", "R", "-"),
        ("voucher-programme", "W", "R", "-", "W", "R", "-"),
        ("programme-term",    "W", "R", "-", "W", "R", "-"),
        ("slot-allotment",    "W", "R", "-", "W", "R", "-"),
        ("payment-plan",      "-", "R", "-", "W", "R", "-"),
        ("payment-plan-date", "-", "R", "-", "W", "R", "-"),
        ("instalment",        "-", "W", "-", "R", "R", "-"),
        ("ledger-entry",      "-", "P", "-", "R", "R", "-"),
        ("billing-summary-line", "W", "-", "-", "R", "R", "-"),
        ("transfer-record",   "W", "-", "-", "R", "R", "-"),
        ("tuition-increase",  "-", "R", "-", "W", "R", "-"),
        ("tuition-increase-use", "-", "R", "-", "W", "R", "-"),
    ];

    [Fact]
    public async Task Every_role_reads_creates_and_updates_only_what_it_should()
    {
        var school = await OpenAsync(host);
        var entries = await OneOfEach.AddAsync(school);
        entries.Keys.Should().BeEquivalentTo(Matrix.Select(m => m.Type)).And.HaveCount(TypeCount);

        var wrong = new List<string>();
        foreach (var row in Matrix)
        {
            foreach (var (role, caller, may) in new[]
            {
                ("registrar", school.Registrar, row.Registrar), ("cashier", school.Cashier, row.Cashier),
                ("teacher", school.Teacher, row.Teacher), ("principal", school.Principal, row.Principal),
                ("auditor", school.Auditor, row.Auditor), ("health officer", school.HealthOfficer, row.Health),
            })
            {
                var (id, data, _) = entries[row.Type];
                await NoteAsync(wrong, $"{role} reading {row.Type}", may is not ("-" or "H" or "N"), await caller.GetAsync($"/api/contents/{id}", Ct), HttpStatusCode.Forbidden);
                // The same entry again: allowed means core got past the role and answered on the content.
                await NoteAsync(wrong, $"{role} creating {row.Type}", may is "W" or "P" or "H" or "N", await CreateAsync(caller, row.Type, data), HttpStatusCode.Forbidden);
                await NoteAsync(wrong, $"{role} updating {row.Type}", may is "W" or "U" or "H",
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

        foreach (var caller in new[] { school.Cashier, school.Teacher, school.Principal, school.Auditor, school.HealthOfficer })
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
    [InlineData("health officer", false, false, false, false)]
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

    [Fact]
    public async Task A_teacher_reads_no_learner_enrolment_or_guardian_of_the_school_but_those_of_their_classes_and_section()
    {
        var school = await OpenAsync(host);
        var colleague = await school.SignInAsync(SchoolRoles.Teacher);
        var (mine, theirs) = (await school.AddLearnerAsync("Akin"), await school.AddLearnerAsync("Kanila"));
        var (enrolment, other) = (await school.EnrolAsync(mine), await school.EnrolAsync(theirs, await school.AddSectionAsync("Sample Molave", colleague)));
        var guardian = await school.AddAsync(school.Registrar, SchoolTypes.Guardian, new { Learner = mine, Name = "Sample Guardian" });

        foreach (var type in new[] { SchoolTypes.Learner, SchoolTypes.Enrolment, SchoolTypes.Guardian })
        {
            var response = await school.Teacher.GetAsync($"/api/contents?contentType={type}&pageSize=100", Ct);
            var body = await response.Content.ReadAsStringAsync(Ct);
            foreach (var hidden in new[] { "Akin", "Kanila", "Sample Guardian", mine.ToString(), theirs.ToString(), other.ToString() })
            {
                body.Should().NotContain(hidden, type);
            }
        }

        foreach (var id in new[] { mine, theirs, enrolment, other, guardian })
        {
            foreach (var path in new[] { $"/api/contents/{id}", $"/api/contents/{id}/history", $"/api/contents/{id}/runs", $"/api/contents/{id}/lines" })
            {
                (await school.Teacher.GetAsync(path, Ct)).StatusCode.Should().BeOneOf([HttpStatusCode.Forbidden, HttpStatusCode.NotFound], path);
            }
        }

        foreach (var path in new[] { $"/api/schools/classes/{school.Class}/learners", $"/api/schools/sections/{school.Section}/learners" })
        {
            (await ReadAsync(school.Teacher, path)).GetProperty("items").EnumerateArray().Select(l => l.GetProperty("learnerId").GetGuid()).Should().Equal([mine], path);
            await ShouldBeAsync(await colleague.GetAsync(path, Ct), HttpStatusCode.NotFound);
        }

        // They still mark and score them.
        var item = await school.AddItemAsync();
        await school.AddAsync(school.Teacher, SchoolTypes.Score, new { Item = item, school.Class, Enrolment = enrolment, Points = 15 });
        await school.AddAsync(school.Teacher, SchoolTypes.AttendanceDay, new { Enrolment = enrolment, school.Section, Day = "2027-06-15", Mark = "present" });
    }

    [Fact]
    public async Task A_start_of_this_version_takes_the_open_read_of_an_earlier_one_from_the_teacher_and_keeps_what_the_school_wrote()
    {
        await using var session = host.OpenSession();
        var role = (await session.LoadAsync<Role>(SchoolRoles.Teacher.Id, Ct))!;
        var now = role.Permissions.Select(p => p.ContentTypeSlug).ToList();
        now.Should().HaveCountGreaterThan(10);
        // As an earlier version stored it, with the fields it knew, and one the school narrowed itself.
        role.Permissions.Add(new() { ContentTypeSlug = SchoolTypes.Learner, Read = { Enabled = true, ReadableFields = ["LastName"] } });
        role.Permissions.Add(new() { ContentTypeSlug = SchoolTypes.Enrolment, Read = { Enabled = true, Conditions = new() { ["GradeLevel"] = new Dictionary<string, object> { ["_eq"] = 7 } } } });
        session.Store(role);
        await session.SaveChangesAsync(Ct);
        try
        {
            await SchoolRoleSeeder.SeedAsync(session, Ct);
            await session.SaveChangesAsync(Ct);

            await using var fresh = host.OpenSession();
            var after = (await fresh.LoadAsync<Role>(SchoolRoles.Teacher.Id, Ct))!;
            after.Permissions.Select(p => p.ContentTypeSlug).Should().BeEquivalentTo([.. now, SchoolTypes.Enrolment]);
        }
        finally
        {
            // The role is every school's in this host.
            role.Permissions.RemoveAll(p => p.ContentTypeSlug is SchoolTypes.Learner or SchoolTypes.Enrolment);
            session.Store(role);
            await session.SaveChangesAsync(Ct);
        }
    }

    private static HttpClient Caller(TestSchool school, string role) => role switch
    {
        "registrar" => school.Registrar,
        "cashier" => school.Cashier,
        "teacher" => school.Teacher,
        "principal" => school.Principal,
        "health officer" => school.HealthOfficer,
        _ => school.Auditor,
    };

    private static async Task NoteAsync(List<string> wrong, string what, bool allowed, HttpResponseMessage response, HttpStatusCode refusal)
    {
        if (allowed == (response.StatusCode == refusal) || response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.InternalServerError)
        {
            wrong.Add($"{what} answered {(int)response.StatusCode}: {await response.Content.ReadAsStringAsync(Ct)}");
        }
    }
}
