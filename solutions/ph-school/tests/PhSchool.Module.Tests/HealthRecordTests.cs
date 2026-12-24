using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using barakoCMS.Models;
using FluentAssertions;
using PhSchool.Module.ContentTypes;
using PhSchool.Module.Forms;
using Xunit;
using static PhSchool.Module.Tests.TestSchool;

namespace PhSchool.Module.Tests;

/// <summary>A child's weight and height are sensitive personal data, so the tests ask for them in every way there is.</summary>
[Collection(nameof(SchoolCollection))]
public class HealthRecordTests(SchoolHost host)
{
    private const string Remark = "Lihim na tala";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Only_the_registrar_and_the_health_officer_read_a_health_record_and_only_by_its_own_endpoint()
    {
        var school = await OpenAsync(host);
        var learner = await school.AddLearnerAsync();
        var record = await AddAsync(school, await school.EnrolAsync(learner), school.HealthOfficer);
        var admin = await host.CreateClientAsync([SystemRoles.Admin.Name], school.Slug, Ct);

        foreach (var caller in new[] { school.Registrar, school.HealthOfficer })
        {
            var measuring = (await ReadAsync(caller, $"/api/schools/learners/{learner}/health")).GetProperty("measurings").EnumerateArray().Should().ContainSingle().Subject;
            measuring.GetProperty("weightKg").GetDecimal().Should().Be(77.25m);
            measuring.GetProperty("remarks").GetString().Should().Be(Remark);
        }

        foreach (var caller in new[] { school.Cashier, school.Teacher, school.Principal, school.Auditor, admin })
        {
            await ShouldBeAsync(await caller.GetAsync($"/api/schools/learners/{learner}/health", Ct), HttpStatusCode.Forbidden);
        }

        foreach (var caller in new[] { school.Registrar, school.HealthOfficer, school.Cashier, school.Teacher, school.Principal, school.Auditor, admin })
        {
            foreach (var path in new[]
            {
                $"/api/contents?contentType={SchoolTypes.HealthRecord}", $"/api/contents?contentType={SchoolTypes.HealthRecord}&search=Lihim", "/api/contents?search=Lihim",
                "/api/contents", $"/api/contents?contentType={SchoolTypes.HealthRecord}&filter[WeightKg][eq]=77.25", $"/api/contents/{record}", $"/api/contents/{record}/history",
            })
            {
                var body = await (await caller.GetAsync(path, Ct)).Content.ReadAsStringAsync(Ct);
                body.Should().NotContain("77.25").And.NotContain(Remark).And.NotContain("2027-07-01", path);
                if (!ReferenceEquals(caller, admin))
                {
                    body.Should().NotContain(record.ToString(), path);
                }
            }
        }
    }

    [Fact]
    public async Task SF8_needs_the_right_to_read_health_records_as_well()
    {
        var school = await OpenAsync(host);
        await AddAsync(school, await school.EnrolAsync(await school.AddLearnerAsync()), school.Registrar);
        var clerk = await host.CreateClientAsync([Roles.SchoolRoles.Principal.Name, await ClerkAsync()], school.Slug, Ct);

        async Task<HttpResponseMessage> AskAsync(HttpClient caller, string form)
        {
            var blank = new ByteArrayContent(MadeUpBlank.Of(OfficialForms.Find(form)!.Map));
            blank.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
            return await caller.PostAsync($"/api/schools/forms/{form}/fill?sectionId={school.Section}", blank, Ct);
        }

        await ShouldBeAsync(await AskAsync(clerk, "sf5"), HttpStatusCode.OK);
        await ShouldBeAsync(await AskAsync(clerk, "sf8"), HttpStatusCode.Forbidden);
        await ShouldBeAsync(await AskAsync(school.Registrar, "sf8"), HttpStatusCode.OK);
    }

    [Fact]
    public async Task A_health_record_is_corrected_and_never_moved_or_typed_in_the_wrong_unit()
    {
        var school = await OpenAsync(host);
        var enrolment = await school.EnrolAsync(await school.AddLearnerAsync());
        var other = await school.EnrolAsync(await school.AddLearnerAsync("Iba"));
        var record = await AddAsync(school, enrolment, school.HealthOfficer);

        await ShouldBeAsync(await school.UpdateAsync(school.HealthOfficer, record, ("WeightKg", 41.5m)), HttpStatusCode.OK);
        (await school.StoredAsync(record))!.Data["WeightKg"].Should().Be(41.5m);
        await ShouldBeAsync(await school.UpdateAsync(school.HealthOfficer, record, ("Enrolment", other)), HttpStatusCode.BadRequest);
        foreach (var (field, value) in new (string, object)[] { ("HeightCm", 1.42), ("WeightKg", 4200), ("MeasuredOn", "2027-02-30") })
        {
            await ShouldBeAsync(await school.UpdateAsync(school.HealthOfficer, record, (field, value)), HttpStatusCode.BadRequest, field);
        }

        var again = await CreateAsync(school.HealthOfficer, SchoolTypes.HealthRecord, new { Enrolment = enrolment, MeasuredOn = "2027-07-01", WeightKg = 40, HeightCm = 140 });
        await ShouldBeAsync(again, HttpStatusCode.BadRequest);
    }

    [Fact]
    public void The_type_says_that_it_holds_sensitive_personal_data()
    {
        var type = SchoolTypeDefinitions.All().Single(t => t.Name == SchoolTypes.HealthRecord);

        type.Description.Should().Contain("sensitive personal data");
        type.Fields.Where(f => f.Type != "reference").Should().HaveCount(4).And.OnlyContain(f => f.Sensitivity == SensitivityLevel.Sensitive && f.VisibleToRoles.Count == 2);
    }

    /// <summary>Lets somebody who may see every learner fill forms, and nothing about health records.</summary>
    private async Task<string> ClerkAsync()
    {
        await using var session = host.OpenSession();
        var clerk = new Role { Id = Guid.NewGuid(), Name = $"Sample clerk {Guid.NewGuid():N}", IsPlatform = true, SystemCapabilities = [SchoolCapabilities.FillOfficialForms] };
        session.Store(clerk);
        await session.SaveChangesAsync(Ct);
        return clerk.Name;
    }

    private static Task<Guid> AddAsync(TestSchool school, Guid enrolment, HttpClient by) =>
        school.AddAsync(by, SchoolTypes.HealthRecord, new { Enrolment = enrolment, MeasuredOn = "2027-07-01", WeightKg = 77.25, HeightCm = 145, Remarks = Remark });
}
