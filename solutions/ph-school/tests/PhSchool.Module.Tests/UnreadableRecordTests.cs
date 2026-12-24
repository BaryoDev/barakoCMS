using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using barakoCMS.Features.Workflows;
using barakoCMS.Models;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using PhSchool.Module.ContentTypes;
using Xunit;
using static PhSchool.Module.Tests.TestSchool;

namespace PhSchool.Module.Tests;

/// <summary>A value of the wrong kind is refused when it is written, and one stored before that hides only itself.</summary>
[Collection(nameof(SchoolCollection))]
public class UnreadableRecordTests(SchoolHost host)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_value_of_another_kind_than_its_field_is_refused_on_every_route()
    {
        var school = await OpenAsync(host);
        var enrolment = await school.EnrolAsync(await school.AddLearnerAsync());
        var record = await school.AddAsync(school.HealthOfficer, SchoolTypes.HealthRecord, Weighed(enrolment, "2027-07-01"));
        var asText = Weighed(enrolment, "2027-07-02", ("WeightKg", "30"));

        var sent = new Dictionary<string, HttpResponseMessage>
        {
            ["create"] = await CreateAsync(school.HealthOfficer, SchoolTypes.HealthRecord, asText),
            ["update"] = await school.UpdateAsync(school.HealthOfficer, record, ("WeightKg", "30")),
            ["batch"] = await school.HealthOfficer.PostAsJsonAsync("/api/contents/batch",
                new { steps = new[] { new { op = "create", id = Guid.NewGuid(), contentType = SchoolTypes.HealthRecord, data = Named(asText) } } }, Ct),
        };

        sent.Should().HaveCount(3);
        foreach (var (route, response) in sent)
        {
            (await ShouldBeAsync(response, HttpStatusCode.BadRequest, route)).Should().Contain("WeightKg").And.Contain("number");
        }

        await using var scope = host.Services.CreateAsyncScope();
        scope.ServiceProvider.GetRequiredService<barakoCMS.Infrastructure.Multitenancy.TenantContext>().Slug = school.Slug;
        var outcome = await scope.ServiceProvider.GetServices<IWorkflowAction>().Single(a => a.Type == "UpdateField")
            .RunAsync(new() { ["Field"] = "data.WeightKg", ["Value"] = "30" }, (await school.StoredAsync(record))!, Ct);
        outcome.Succeeded.Should().BeFalse();
        (await school.StoredAsync(record))!.Data["WeightKg"].Should().Be(41.5m);
    }

    /// <summary>Every field of every type, so a type added later is held to it as well.</summary>
    [Fact]
    public async Task Every_field_of_every_type_refuses_a_value_of_another_kind()
    {
        var school = await OpenAsync(host);
        var super = await host.CreateClientAsync(["SuperAdmin"], school.Slug, Ct);
        var types = SchoolTypeDefinitions.All();
        types.Should().HaveCountGreaterThan(30);

        foreach (var type in types)
        {
            var wrong = type.Fields.ToDictionary(f => f.Name, f => f.Type is "int" or "decimal" or "money" or "bool" ? (object)"1" : 1);
            await using var scope = host.Services.CreateAsyncScope();
            scope.ServiceProvider.GetRequiredService<barakoCMS.Infrastructure.Multitenancy.TenantContext>().Slug = school.Slug;
            var runner = scope.ServiceProvider.GetRequiredService<barakoCMS.Infrastructure.Services.IContentLifecycleRunner>();

            var refused = string.Join(" ", await runner.RunBeforeSaveAsync(type.Name, null, wrong, null, Guid.NewGuid(), Ct));

            foreach (var field in type.Fields)
            {
                refused.Should().Contain($"'{field.Name}' takes", $"{type.Name} has it");
            }
        }
    }

    [Fact]
    public async Task One_measuring_that_cannot_be_read_does_not_hide_the_others()
    {
        var school = await OpenAsync(host);
        var learner = await school.AddLearnerAsync();
        var enrolment = await school.EnrolAsync(learner);
        await school.AddAsync(school.HealthOfficer, SchoolTypes.HealthRecord, Weighed(enrolment, "2027-07-01"));
        var broken = await school.AddAsync(school.HealthOfficer, SchoolTypes.HealthRecord, Weighed(enrolment, "2027-07-02"));
        await BreakAsync(school, broken, "WeightKg", "30");

        var health = await ReadAsync(school.HealthOfficer, $"/api/schools/learners/{learner}/health");

        health.GetProperty("measurings").EnumerateArray().Should().ContainSingle().Which.GetProperty("measuredOn").GetString().Should().Be("2027-07-01");
        var told = health.GetProperty("notReadable").EnumerateArray().Should().ContainSingle().Subject;
        told.GetProperty("id").GetGuid().Should().Be(broken);
        told.GetProperty("type").GetString().Should().Be(SchoolTypes.HealthRecord);
        told.GetProperty("message").GetString()!.Replace($"{broken}", string.Empty).Should().Contain("WeightKg").And.NotContain("30");
    }

    [Fact]
    public async Task A_learner_with_a_broken_field_and_a_broken_enrolment_still_shows_the_rest()
    {
        var school = await OpenAsync(host);
        var learner = await school.AddLearnerAsync("Sira");
        var good = await school.EnrolAsync(learner);
        var lastYear = await school.AddAsync(school.Registrar, SchoolTypes.SchoolYear, new { StartYear = 2026, AgeCutOff = "2026-10-31" });
        var application = school.ApplicationData(learner, await SectionOfAsync(school, lastYear), 6);
        application["SchoolYear"] = lastYear;
        var broken = await school.AddAsync(school.Registrar, SchoolTypes.Enrolment, application);
        await BreakAsync(school, broken, "GradeLevel", "6");
        await BreakAsync(school, learner, "BirthDate", "3 Pebrero");

        var record = await ReadAsync(school.Registrar, $"/api/schools/learners/{learner}/record");

        record.GetProperty("lastName").GetString().Should().Be("Sira");
        record.GetProperty("birthDate").ValueKind.Should().Be(JsonValueKind.Null);
        record.GetProperty("enrolments").EnumerateArray().Should().ContainSingle().Which.GetProperty("id").GetGuid().Should().Be(good);
        var told = record.GetProperty("notReadable").EnumerateArray().ToList();
        told.Select(t => t.GetProperty("id").GetGuid()).Should().BeEquivalentTo([learner, broken]);
        told.Select(t => t.GetProperty("message").GetString()).Should().NotContain(m => m!.Contains("Pebrero"));

        // A field the caller may not see is not told as broken either.
        var clerk = await StaffRoles.SignInWithAsync(host, school, SchoolTypes.Guardian, [SchoolCapabilities.ReadLearnerRecord], SchoolTypes.Learner, SchoolTypes.Enrolment);
        (await ReadAsync(clerk, $"/api/schools/learners/{learner}/record")).GetProperty("notReadable").EnumerateArray().Should().ContainSingle().Which.GetProperty("id").GetGuid().Should().Be(broken);
    }

    [Fact]
    public async Task A_balance_is_never_told_without_an_entry_that_cannot_be_read()
    {
        var school = await OpenAsync(host);
        var learner = await school.AddLearnerAsync();
        var enrolment = await school.ApplyAsync(learner);
        var charge = await school.AddAsync(school.Cashier, SchoolTypes.LedgerEntry, Entry(enrolment, "charge", 100m));
        await using (var session = host.OpenSession(school.Slug))
        {
            var entry = (await session.LoadAsync<Content>(charge, Ct))!;
            var copy = new Content { Id = Guid.NewGuid(), ContentType = entry.ContentType, Status = entry.Status, LifecycleState = entry.LifecycleState, Data = new(entry.Data) { ["Amount"] = "100", ["Sequence"] = 2 } };
            session.Store(copy);
            await session.SaveChangesAsync(Ct);
        }

        var answer = await school.Cashier.GetAsync($"/api/schools/learners/{learner}/statement?schoolYear=2027&asOf=2027-12-31", Ct);

        (await ShouldBeAsync(answer, HttpStatusCode.Conflict)).Should().Contain("Amount");
    }

    private static Task<Guid> SectionOfAsync(TestSchool school, Guid year) =>
        school.AddAsync(school.Registrar, SchoolTypes.Section, new { Name = "Sample Molave", GradeLevel = 6, SchoolYear = year });

    private static Dictionary<string, object> Weighed(Guid enrolment, string on, params (string Field, object Value)[] instead)
    {
        var data = new Dictionary<string, object> { ["Enrolment"] = enrolment, ["MeasuredOn"] = on, ["WeightKg"] = 41.5m, ["HeightCm"] = 145 };
        foreach (var (field, value) in instead)
        {
            data[field] = value;
        }

        return data;
    }

    /// <summary>Writes a value past every check, as an entry stored before them holds it.</summary>
    private async Task BreakAsync(TestSchool school, Guid id, string field, object value)
    {
        await using var session = host.OpenSession(school.Slug);
        var entry = (await session.LoadAsync<Content>(id, Ct))!;
        entry.Data[field] = value;
        session.Store(entry);
        await session.SaveChangesAsync(Ct);
    }
}
