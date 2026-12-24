using System.Net;
using System.Net.Http.Json;
using FluentAssertions;
using PhSchool.Module.ContentTypes;
using Xunit;
using static PhSchool.Module.Tests.TestSchool;

namespace PhSchool.Module.Tests;

[Collection(nameof(SchoolCollection))]
public class EnrolmentStepTests(SchoolHost host)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Many_people_enrolling_at_once_cannot_oversell_a_section()
    {
        const int seats = 2;
        var school = await OpenAsync(host);
        var section = await school.AddSectionAsync("Sample Molave", school.Teacher, seats);
        var waiting = new List<Guid>();
        for (var i = 0; i < 6; i++)
        {
            waiting.Add(await school.AssessedAsync(await school.AddLearnerAsync($"Bilang {i}"), section));
        }

        // Half by the step endpoint and half by the generic route, which has to hold the same rule.
        var sent = await Task.WhenAll(waiting.Select((id, i) => i % 2 == 0
            ? StepAsync(school.Registrar, id, "Enrolled", "2027-06-14")
            : MoveAsync(school.Registrar, id, "Enrol", new { EnrolledOn = "2027-06-14" })));

        sent.Count(r => r.StatusCode == HttpStatusCode.OK).Should().Be(seats);
        foreach (var refused in sent.Where(r => r.StatusCode != HttpStatusCode.OK))
        {
            (await ShouldBeAsync(refused, HttpStatusCode.BadRequest)).Should().Contain("full");
        }

        var states = new List<string?>();
        foreach (var id in waiting)
        {
            states.Add((await school.StoredAsync(id))!.LifecycleState);
        }

        states.Count(s => s == "Enrolled").Should().Be(seats);
    }

    [Fact]
    public async Task An_enrolled_learner_moves_only_into_a_section_with_a_seat()
    {
        var school = await OpenAsync(host);
        var full = await school.AddSectionAsync("Sample Puno", school.Teacher, capacity: 1);
        var open = await school.AddSectionAsync("Sample Bukas", school.Teacher, capacity: 1);
        await school.EnrolAsync(await school.AddLearnerAsync("Una"), full);
        var mover = await school.EnrolAsync(await school.AddLearnerAsync("Pangalawa"));

        await ShouldBeAsync(await school.UpdateAsync(school.Registrar, mover, ("Section", full)), HttpStatusCode.BadRequest);
        await ShouldBeAsync(await school.UpdateAsync(school.Registrar, mover, ("Section", open)), HttpStatusCode.OK);
        await ShouldBeAsync(await school.UpdateAsync(school.Registrar, mover, ("Section", "")), HttpStatusCode.BadRequest);
        (await school.StoredAsync(mover))!.Data["Section"].Should().Be(open.ToString());
    }

    [Fact]
    public async Task A_step_waits_for_the_assessment_the_papers_and_a_reason()
    {
        var school = await OpenAsync(host);
        await school.AddAsync(school.Principal, SchoolTypes.DocumentRequirement, new
        {
            SchoolYear = school.Year, Code = "sample-form", Name = "Sample form", NeededFor = "enrolment", Blocks = true, FromGrade = 7,
        });
        await school.AddAsync(school.Principal, SchoolTypes.DocumentRequirement, new
        {
            SchoolYear = school.Year, Code = "kinder-form", Name = "Kinder form", NeededFor = "enrolment", Blocks = true, FromGrade = 0, ToGrade = 0,
        });
        var learner = await school.AddLearnerAsync();
        var enrolment = await school.ApplyAsync(learner);

        (await ShouldBeAsync(await StepAsync(school.Registrar, enrolment, "Assessed", "2027-06-10"), HttpStatusCode.BadRequest)).Should().Contain("not assessed");
        await ShouldBeAsync(await StepAsync(school.Registrar, enrolment, "Enrolled", "2027-06-14"), HttpStatusCode.Conflict);
        var charge = await school.AddAsync(school.Cashier, SchoolTypes.LedgerEntry, Entry(enrolment, "charge", 500m));
        var step = await ShouldBeAsync(await StepAsync(school.Registrar, enrolment, "Assessed", "2027-06-10"), HttpStatusCode.OK);
        step.Should().Contain("enrolment.lrn.missing", "a flag is told and does not stop the step");

        var missing = await ShouldBeAsync(await StepAsync(school.Registrar, enrolment, "Enrolled", "2027-06-14"), HttpStatusCode.BadRequest);
        missing.Should().Contain("Missing document: Sample form").And.NotContain("Kinder");
        await school.AddAsync(school.Registrar, SchoolTypes.LearnerDocument, new { Learner = learner, Kind = "sample-form", Status = "received" });

        // A voided charge is no assessment.
        await ShouldBeAsync(await school.Cashier.PostAsJsonAsync($"/api/schools/ledger/{charge}/void", new { voidedOn = "2027-06-20", reason = "Sample" }, Ct), HttpStatusCode.OK);
        await ShouldBeAsync(await StepAsync(school.Registrar, enrolment, "Enrolled", "2027-06-14"), HttpStatusCode.BadRequest);
        await school.AddAsync(school.Cashier, SchoolTypes.LedgerEntry, Entry(enrolment, "charge", 400m));
        await ShouldBeAsync(await StepAsync(school.Registrar, enrolment, "Enrolled", "2027-06-14"), HttpStatusCode.OK);

        await ShouldBeAsync(await StepAsync(school.Registrar, enrolment, "Dropped", "2027-08-02"), HttpStatusCode.BadRequest);
        await ShouldBeAsync(await StepAsync(school.Registrar, enrolment, "Dropped", "2027-06-01", "Sample reason"), HttpStatusCode.BadRequest);
        await ShouldBeAsync(await StepAsync(school.Registrar, enrolment, "Dropped", "2027-08-02", "Sample reason"), HttpStatusCode.OK);
        var stored = (await school.StoredAsync(enrolment))!;
        stored.LifecycleState.Should().Be("Dropped");
        stored.Data["LeftOn"].Should().Be("2027-08-02");
        stored.Data["LeaveReason"].Should().Be("Sample reason");
    }

    [Fact]
    public async Task A_learner_who_left_enrols_again_in_the_same_year_and_one_who_did_not_cannot()
    {
        var school = await OpenAsync(host);
        var learner = await school.AddLearnerAsync();
        var first = await school.EnrolAsync(learner);
        await ShouldBeAsync(await CreateAsync(school.Registrar, SchoolTypes.Enrolment, school.ApplicationData(learner)), HttpStatusCode.BadRequest);

        await ShouldBeAsync(await StepAsync(school.Registrar, first, "TransferredOut", "2027-08-02", "Sample reason"), HttpStatusCode.OK);
        var sent = await Task.WhenAll(Enumerable.Range(0, 4)
            .Select(_ => CreateAsync(school.Registrar, SchoolTypes.Enrolment, school.ApplicationData(learner))));

        sent.Count(r => r.StatusCode == HttpStatusCode.OK).Should().Be(1);
        (await ListIdsAsync(school.Registrar, SchoolTypes.Enrolment)).Should().HaveCount(2);
    }

    [Fact]
    public async Task A_completion_made_by_mistake_is_taken_back_with_a_reason_by_the_registrar_or_the_principal()
    {
        var school = await OpenAsync(host);
        var enrolment = await school.EnrolAsync(await school.AddLearnerAsync());
        await ShouldBeAsync(await UndoAsync(school.Registrar, enrolment, "Sample"), HttpStatusCode.Conflict);

        foreach (var by in new[] { school.Registrar, school.Principal })
        {
            await ShouldBeAsync(await StepAsync(school.Registrar, enrolment, "Completed", "2028-03-31"), HttpStatusCode.OK);
            await ShouldBeAsync(await UndoAsync(by, enrolment, " "), HttpStatusCode.BadRequest);
            foreach (var other in new[] { school.Teacher, school.Cashier, school.Auditor })
            {
                await ShouldBeAsync(await UndoAsync(other, enrolment, "Sample"), HttpStatusCode.Forbidden);
                await ShouldBeAsync(await MoveAsync(other, enrolment, "UndoCompletion", new { UndoReason = "Sample" }), HttpStatusCode.Forbidden);
            }

            var reason = $"Wrong learner, {UserIdOf(by)}";
            (await ShouldBeAsync(await UndoAsync(by, enrolment, reason), HttpStatusCode.OK)).Should().Contain("Enrolled");
            var stored = (await school.StoredAsync(enrolment))!;
            stored.LifecycleState.Should().Be("Enrolled");
            stored.Data["UndoReason"].Should().Be(reason);
            stored.Data.Should().NotContainKey("CompletedOn").And.ContainKey("EnrolledOn");
        }

        // The principal takes no other step.
        await ShouldBeAsync(await MoveAsync(school.Principal, enrolment, "Complete", new { CompletedOn = "2028-03-31" }), HttpStatusCode.Forbidden);
        await ShouldBeAsync(await school.UpdateAsync(school.Registrar, enrolment, ("UndoReason", "Another reason"), ("CompletedOn", "2028-03-31")), HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task A_completion_stays_when_the_next_year_was_built_on_it_or_the_seat_is_taken()
    {
        var school = await OpenAsync(host);
        var learner = await school.AddLearnerAsync();
        var enrolment = await school.EnrolAsync(learner, await school.AddSectionAsync("Sample Yakal", school.Teacher, capacity: 1));
        await ShouldBeAsync(await StepAsync(school.Registrar, enrolment, "Completed", "2028-03-31"), HttpStatusCode.OK);
        var next = await school.AddAsync(school.Registrar, SchoolTypes.SchoolYear, new { StartYear = 2028, AgeCutOff = "2028-10-31" });
        var later = await school.AddAsync(school.Registrar, SchoolTypes.Enrolment, new { Learner = learner, SchoolYear = next, GradeLevel = 8, Origin = "continuing" });

        (await ShouldBeAsync(await UndoAsync(school.Principal, enrolment, "Sample"), HttpStatusCode.BadRequest)).Should().Contain("already has an enrolment for");
        (await ShouldBeAsync(await MoveAsync(school.Registrar, enrolment, "UndoCompletion", new { UndoReason = "Sample" }), HttpStatusCode.BadRequest)).Should().Contain("already has an enrolment for");
        (await school.StoredAsync(enrolment))!.LifecycleState.Should().Be("Completed");

        await ShouldBeAsync(await StepAsync(school.Registrar, later, "Cancelled", null, "Sample"), HttpStatusCode.OK);
        var section = Guid.Parse((await school.StoredAsync(enrolment))!.Data["Section"].ToString()!);
        var other = await school.EnrolAsync(await school.AddLearnerAsync("Pumalit"), section);
        (await ShouldBeAsync(await UndoAsync(school.Principal, enrolment, "Sample"), HttpStatusCode.BadRequest)).Should().Contain("The section is full");
        await ShouldBeAsync(await StepAsync(school.Registrar, other, "Dropped", "2028-03-31", "Sample"), HttpStatusCode.OK);
        await ShouldBeAsync(await UndoAsync(school.Principal, enrolment, "Sample"), HttpStatusCode.OK);
    }

    private static Task<HttpResponseMessage> UndoAsync(HttpClient by, Guid enrolment, string reason) =>
        by.PostAsJsonAsync($"/api/schools/enrolments/{enrolment}/undo-completion", new { reason }, Ct);

    [Fact]
    public async Task The_date_and_reason_of_a_step_are_not_set_by_an_edit()
    {
        var school = await OpenAsync(host);
        var enrolment = await school.ApplyAsync(await school.AddLearnerAsync());
        foreach (var field in new[] { "AssessedOn", "EnrolledOn", "CompletedOn", "LeftOn" })
        {
            await ShouldBeAsync(await school.UpdateAsync(school.Registrar, enrolment, (field, "2027-06-14")), HttpStatusCode.BadRequest);
        }

        var data = school.ApplicationData(await school.AddLearnerAsync("Pangalawa"));
        data["EnrolledOn"] = "2027-06-14";
        await ShouldBeAsync(await CreateAsync(school.Registrar, SchoolTypes.Enrolment, data), HttpStatusCode.BadRequest);
    }
}
