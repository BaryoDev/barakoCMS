using System.Net;
using System.Net.Http.Json;
using barakoCMS.Models;
using FluentAssertions;
using Marten;
using PhSchool.Module.ContentTypes;
using PhSchool.Module.Guards;
using Xunit;
using static PhSchool.Module.Tests.TestSchool;

namespace PhSchool.Module.Tests;

/// <summary>What two people do at the same moment ends as if one had been first.</summary>
[Collection(nameof(SchoolCollection))]
public class SameMomentTests(SchoolHost host)
{
    private const int Rounds = 25;

    /// <summary>The test host has 20 connections, and core takes two for one entry.</summary>
    private const int AtOnce = 10;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData("payment of an enrolment")]
    [InlineData("class of a section")]
    [InlineData("guardian of a learner")]
    [InlineData("guardian of a learner, in a batch")]
    [InlineData("score of an assessment")]
    public async Task A_record_is_erased_or_named_and_never_both(string what)
    {
        var school = await OpenAsync(host);
        var super = await school.SuperAdminAsync();
        var (kept, erased) = (0, 0);

        for (var round = 0; round < Rounds; round++)
        {
            var (target, save) = await PairAsync(school, what);
            // By turns each has a little head start, so that both ends are seen.
            async Task<HttpResponseMessage> LaterAsync(bool waits, Func<Task<HttpResponseMessage>> send)
            {
                await Task.Delay(waits ? round / 2 : 0, Ct);
                return await send();
            }

            var ends = await Task.WhenAll(
                LaterAsync(round % 2 == 0, () => super.DeleteAsync($"/api/contents/{target}/erase", Ct)), LaterAsync(round % 2 == 1, save));

            var (erase, saved) = (ends[0], ends[1]);
            ((int)erase.StatusCode).Should().BeOneOf([204, 400], await erase.Content.ReadAsStringAsync(Ct));
            ((int)saved.StatusCode).Should().BeOneOf([200, 400, 404], await saved.Content.ReadAsStringAsync(Ct));
            (erase.IsSuccessStatusCode && saved.IsSuccessStatusCode).Should().BeFalse($"round {round} did both");
            (erase.IsSuccessStatusCode || saved.IsSuccessStatusCode).Should().BeTrue($"round {round} did neither: {await saved.Content.ReadAsStringAsync(Ct)}");
            (await school.StoredAsync(target) is null).Should().Be(erase.IsSuccessStatusCode);
            _ = erase.IsSuccessStatusCode ? erased++ : kept++;
        }

        (kept + erased).Should().Be(Rounds);
    }

    [Fact]
    public async Task A_save_waits_for_an_erase_that_has_begun_and_is_refused_and_two_saves_do_not_wait()
    {
        var school = await OpenAsync(host);
        var learner = await school.AddLearnerAsync();
        var named = new Content { Id = Guid.NewGuid(), ContentType = SchoolTypes.Guardian, Data = new() { ["Learner"] = learner.ToString(), ["Name"] = "Sample Guardian" } };
        await using var one = host.OpenSession(school.Slug);
        await using var two = host.OpenSession(school.Slug);
        await using (var three = host.OpenSession(school.Slug))
        {
            await RecordLocks.HoldAsync(three, [], [named], Ct);
            await using var four = host.OpenSession(school.Slug);
            await RecordLocks.HoldAsync(four, [], [named], Ct).WaitAsync(TimeSpan.FromSeconds(5), Ct);
        }

        await RecordLocks.HoldAsync(one, [learner], [], Ct);

        var waiting = RecordLocks.HoldAsync(two, [], [named], Ct);
        await Task.Delay(500, Ct);
        waiting.IsCompleted.Should().BeFalse("the erase has not finished");
        one.Delete<Content>(learner);
        await one.SaveChangesAsync(Ct);

        (await FluentActions.Awaiting(() => waiting).Should().ThrowAsync<SchoolRecordRefusedException>()).WithMessage(RecordLocks.Gone);
    }

    [Fact]
    public async Task A_name_of_nothing_is_refused_also_in_a_type_the_school_made_and_one_that_was_there_before_stays()
    {
        var school = await OpenAsync(host);
        var member = new Content { Id = Guid.NewGuid(), ContentType = "sample-club", Data = new() { ["Members"] = new[] { Guid.NewGuid().ToString() }, ["Note"] = Guid.NewGuid().ToString() } };
        await using (var session = host.OpenSession(school.Slug))
        {
            session.Store(member);
            await session.SaveChangesAsync(Ct);
            var reference = new FieldDefinition { Name = "Members", DisplayName = "Members", Type = "reference", ReferenceType = SchoolTypes.Learner, Multiple = true };
            session.Store(new ContentTypeDefinition { Id = Guid.NewGuid(), Name = "sample-club", DisplayName = "Sample club", Fields = [reference] });
            await session.SaveChangesAsync(Ct);
        }

        async Task SaveAsync(string field, object value)
        {
            await using var session = host.OpenSession(school.Slug);
            var entry = (await session.LoadAsync<Content>(member.Id, Ct))!;
            entry.Data[field] = value;
            session.Store(entry);
            await session.SaveChangesAsync(Ct);
        }

        await FluentActions.Awaiting(() => SaveAsync("Note", Guid.NewGuid().ToString())).Should().NotThrowAsync("its member was nobody before as well, and a note names nobody");
        await FluentActions.Awaiting(() => SaveAsync("Members", new[] { Guid.NewGuid().ToString() })).Should().ThrowAsync<SchoolRecordRefusedException>();
        var learner = await school.AddLearnerAsync();
        await FluentActions.Awaiting(() => SaveAsync("Members", new[] { learner.ToString() })).Should().NotThrowAsync();
    }

    [Fact]
    public async Task Of_many_decisions_and_remedial_marks_sent_at_once_one_of_each_is_kept()
    {
        const string area = "Sample Numbers";
        var year = await YearSchool.StartAsync(host, 7, area);
        var school = year.School;
        var learner = await year.EnrolAsync();
        await year.GradeAsync(learner, area, 70, 70, 70);
        await year.AttendAsync(learner, absent: 2);
        await year.LockAsync();
        var subject = (await school.StoredAsync(year.Classes[area]))!.Data["Subject"];
        using var later = year.Clock.On("2028-06-01");

        foreach (var (type, by, data) in new (string, HttpClient, object)[]
        {
            (SchoolTypes.HeadDecision, school.Principal, new { Enrolment = learner, About = "absences", DecidedOn = "2028-04-05", Reason = "Sample reason", Exempted = false }),
            (SchoolTypes.RemedialMark, school.Registrar, new { Enrolment = learner, Subject = subject, Mark = 80, CompletedOn = "2028-05-30" }),
        })
        {
            var sent = await Task.WhenAll(Enumerable.Range(0, AtOnce).Select(_ => CreateAsync(by, type, data)));

            sent.Count(r => r.StatusCode == HttpStatusCode.OK).Should().Be(1, await sent[0].Content.ReadAsStringAsync(Ct));
            sent.Count(r => r.StatusCode is HttpStatusCode.Conflict or HttpStatusCode.BadRequest).Should().Be(AtOnce - 1);
            (await ListIdsAsync(school.Principal, type)).Should().ContainSingle();
        }
    }

    /// <summary>A record nothing stands on, and a save that names it.</summary>
    private static async Task<(Guid Target, Func<Task<HttpResponseMessage>> Save)> PairAsync(TestSchool school, string what)
    {
        object Guardian(Guid of) => new { Learner = of, Name = "Sample Guardian" };
        switch (what)
        {
            case "payment of an enrolment":
                var enrolment = await school.ApplyAsync(await school.AddLearnerAsync());
                return (enrolment, () => CreateAsync(school.Cashier, SchoolTypes.LedgerEntry, Entry(enrolment, "payment", 100m)));
            case "class of a section":
                var section = await school.AddSectionAsync($"Sample {Guid.NewGuid():N}", school.Teacher);
                var subject = (await school.StoredAsync(school.Class))!.Data["Subject"];
                return (section, () => CreateAsync(school.Registrar, SchoolTypes.Class, new { Subject = subject, Section = section, Teacher = UserIdOf(school.Teacher) }));
            case "guardian of a learner":
                var learner = await school.AddLearnerAsync();
                return (learner, () => CreateAsync(school.Registrar, SchoolTypes.Guardian, Guardian(learner)));
            case "guardian of a learner, in a batch":
                var (first, second) = (await school.AddLearnerAsync(), await school.AddLearnerAsync());
                return (second, () => school.Registrar.PostAsJsonAsync(
                    "/api/contents/batch",
                    new { steps = new[] { first, second, first }.Select(l => new { op = "create", id = Guid.NewGuid(), contentType = SchoolTypes.Guardian, data = Named(Guardian(l)) }) }, Ct));
            default:
                var (item, scored) = (await school.AddItemAsync(), await school.EnrolAsync(await school.AddLearnerAsync()));
                return (item, () => school.Teacher.PutAsJsonAsync($"/api/schools/classes/{school.Class}/scores", new { scores = new[] { ClassRecord.Row(item, scored, 5m) } }, Ct));
        }
    }
}
