using System.Net;
using System.Text.Json;
using FluentAssertions;
using PhSchool.Module.ContentTypes;
using PhSchool.Module.Roles;
using Xunit;
using static PhSchool.Module.Tests.TestSchool;

namespace PhSchool.Module.Tests;

[Collection(nameof(SchoolCollection))]
public class SectionListAndMeTests(SchoolHost host)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_section_is_listed_with_the_days_learners_came_and_left_for_its_adviser_and_the_office()
    {
        var school = await OpenAsync(host);
        var stays = await school.EnrolAsync(await school.AddLearnerAsync("Nanatili"));
        var left = await school.EnrolAsync(await school.AddLearnerAsync("Lumipat"));
        await ShouldBeAsync(await StepAsync(school.Registrar, left, "TransferredOut", "2027-07-05", "Sample move"), HttpStatusCode.OK);
        await school.ApplyAsync(await school.AddLearnerAsync("Naghihintay"));
        var path = $"/api/schools/sections/{school.Section}/learners";

        foreach (var by in new[] { school.Teacher, school.Registrar, school.Principal })
        {
            var rows = (await ReadAsync(by, path)).GetProperty("items").EnumerateArray().ToList();
            rows.Select(r => r.GetProperty("enrolmentId").GetGuid()).Should().Equal(left, stays);
            rows[0].GetProperty("leftOn").GetString().Should().Be("2027-07-05");
            rows[0].GetProperty("status").GetString().Should().Be("TransferredOut");
            rows[1].GetProperty("enrolledOn").GetString().Should().Be("2027-06-14");
            rows[1].GetProperty("leftOn").ValueKind.Should().Be(JsonValueKind.Null);
        }

        // Somebody who teaches a class of the section and does not advise it.
        var colleague = await school.SignInAsync(SchoolRoles.Teacher);
        await school.AddClassAsync(school.Section, colleague, "SAMPLE-C");
        await ShouldBeAsync(await colleague.GetAsync(path, Ct), HttpStatusCode.NotFound);
        await ShouldBeAsync(await (await OpenAsync(host)).Principal.GetAsync(path, Ct), HttpStatusCode.NotFound);
        foreach (var by in new[] { school.Cashier, school.Auditor, school.HealthOfficer })
        {
            await ShouldBeAsync(await by.GetAsync(path, Ct), HttpStatusCode.Forbidden);
        }
    }

    [Fact]
    public async Task Everybody_is_told_what_they_may_do_here_and_nothing_more()
    {
        var school = await OpenAsync(host);

        var teacher = await MeAsync(school.Teacher);
        teacher.Capabilities.Should().BeEquivalentTo(
            "read_class_list", "record_grades", "read_grades", "lock_term", "take_attendance", "search_learners");
        teacher.Create.Should().BeEquivalentTo("class-record-item", "score", "learning-rating", "year-end-rating", "attendance-day", "term-lock");
        teacher.Update.Should().BeEquivalentTo("class-record-item", "score", "learning-rating", "year-end-rating", "attendance-day");

        var auditor = await MeAsync(school.Auditor);
        auditor.Capabilities.Should().NotBeEmpty();
        auditor.Create.Should().BeEmpty();
        auditor.Update.Should().BeEmpty();

        var cashier = await MeAsync(school.Cashier);
        cashier.Create.Should().BeEquivalentTo("instalment", "ledger-entry");
        cashier.Update.Should().BeEquivalentTo("instalment", "billing-statement", "billing-line");
        await ShouldBeAsync(await host.CreateClient().GetAsync("/api/schools/me", Ct), HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task A_role_the_school_changed_is_told_as_it_is_now()
    {
        var school = await OpenAsync(host);
        var clerk = await StaffRoles.SignInWithAsync(host, school, SchoolTypes.Guardian, [SchoolCapabilities.ReadStaffList]);

        var me = await MeAsync(clerk);

        me.Capabilities.Should().Equal("read_staff_list");
        me.Create.Should().Equal("guardian");
        me.Update.Should().BeEmpty();
    }

    private static async Task<(IReadOnlyList<string> Capabilities, IReadOnlyList<string> Create, IReadOnlyList<string> Update)> MeAsync(HttpClient by)
    {
        var me = await ReadAsync(by, "/api/schools/me");
        IReadOnlyList<string> List(string name) => [.. me.GetProperty(name).EnumerateArray().Select(t => t.GetString()!)];
        return (List("capabilities"), List("mayCreate"), List("mayUpdate"));
    }
}
