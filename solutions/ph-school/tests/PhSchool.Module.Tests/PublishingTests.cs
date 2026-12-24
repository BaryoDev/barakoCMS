using System.Net;
using System.Net.Http.Json;
using barakoCMS.Models;
using FluentAssertions;
using PhSchool.Module.ContentTypes;
using Xunit;
using static PhSchool.Module.Tests.TestSchool;

namespace PhSchool.Module.Tests;

/// <summary>What core offers for pages of a website and makes no sense for the records of a school.</summary>
[Collection(nameof(SchoolCollection))]
public class PublishingTests(SchoolHost host)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task No_record_of_any_type_is_scheduled_hidden_published_archived_or_shared()
    {
        var school = await OpenAsync(host);
        var entries = await OneOfEach.AddAsync(school);
        entries.Should().HaveCount(TypeCount);
        var tomorrow = DateTime.UtcNow.AddDays(1);

        var wrong = new List<string>();
        foreach (var (type, (id, _, by)) in entries)
        {
            foreach (var caller in new[] { by, school.Admin })
            {
                foreach (var (what, response) in new (string, HttpResponseMessage)[]
                {
                    ("hide", await caller.PutAsJsonAsync($"/api/contents/{id}/schedule", new { scheduledSensitivity = "Hidden", scheduledSensitivityAt = tomorrow }, Ct)),
                    ("publish later", await caller.PutAsJsonAsync($"/api/contents/{id}/schedule", new { scheduledPublishAt = tomorrow }, Ct)),
                    ("archive later", await caller.PutAsJsonAsync($"/api/contents/{id}/schedule", new { scheduledUnpublishAt = tomorrow }, Ct)),
                    ("publish", await caller.PutAsJsonAsync($"/api/contents/{id}/status", new { newStatus = "Published" }, Ct)),
                    ("archive", await caller.PutAsJsonAsync($"/api/contents/{id}/status", new { newStatus = "Archived" }, Ct)),
                    ("share", await caller.PostAsJsonAsync($"/api/contents/{id}/share-links", new { label = "Sample link" }, Ct)),
                    ("preview", await caller.PostAsJsonAsync("/api/preview", new { type, slug = "sample" }, Ct)),
                })
                {
                    if (response.StatusCode is not (HttpStatusCode.BadRequest or HttpStatusCode.Forbidden or HttpStatusCode.NotFound))
                    {
                        wrong.Add($"{what} of {type} answered {(int)response.StatusCode}: {await response.Content.ReadAsStringAsync(Ct)}");
                    }
                }
            }

            var stored = (await school.StoredAsync(id))!;
            if (stored.Status != ContentStatus.Draft || stored.Sensitivity != SensitivityLevel.Public
                || stored.ScheduledPublishAt is not null || stored.ScheduledUnpublishAt is not null || stored.ScheduledSensitivityAt is not null)
            {
                wrong.Add($"{type} was changed");
            }
        }

        wrong.Should().BeEmpty();
    }

    [Fact]
    public async Task A_teacher_cannot_schedule_their_own_score_and_is_told_why()
    {
        var school = await OpenAsync(host);
        var score = await school.AddAsync(school.Teacher, SchoolTypes.Score, new
        {
            Item = await school.AddItemAsync(), school.Class, Enrolment = await school.EnrolAsync(await school.AddLearnerAsync()), Points = 15,
        });

        var hide = new { scheduledSensitivity = "Hidden", scheduledSensitivityAt = DateTime.UtcNow.AddMinutes(1) };
        (await ShouldBeAsync(await school.Teacher.PutAsJsonAsync($"/api/contents/{score}/schedule", hide, Ct), HttpStatusCode.BadRequest))
            .Should().Contain("Nothing about a school record can be scheduled");
        (await ShouldBeAsync(await school.Teacher.PutAsJsonAsync($"/api/contents/{score}/status", new { newStatus = "Archived" }, Ct), HttpStatusCode.BadRequest))
            .Should().Contain("not published or archived");

        // An old schedule can still be taken off.
        await ShouldBeAsync(await school.Teacher.PutAsJsonAsync($"/api/contents/{score}/schedule", new { }, Ct), HttpStatusCode.OK);
        await ShouldBeAsync(await school.UpdateAsync(school.Teacher, score, ("Points", 16)), HttpStatusCode.OK);
    }

    [Fact]
    public async Task A_record_is_not_created_or_saved_as_published_either()
    {
        var school = await OpenAsync(host);
        var learner = await school.AddLearnerAsync();
        var data = LearnerData("Nailathala");

        await ShouldBeAsync(
            await school.Registrar.PostAsJsonAsync("/api/contents", new { contentType = SchoolTypes.Learner, data, status = "Published" }, Ct), HttpStatusCode.BadRequest);
        await ShouldBeAsync(
            await school.Registrar.PutAsJsonAsync($"/api/contents/{learner}", new { data, status = "Archived" }, Ct), HttpStatusCode.BadRequest);
        (await ShouldBeAsync(
            await school.Registrar.PostAsJsonAsync("/api/contents/batch", new { steps = new[] { new { id = Guid.NewGuid(), op = "create", contentType = SchoolTypes.Learner, data, status = "Published" } } }, Ct),
            HttpStatusCode.BadRequest)).Should().Contain("not published or archived");

        (await school.StoredAsync(learner))!.Status.Should().Be(ContentStatus.Draft);
        (await ListIdsAsync(school.Registrar, SchoolTypes.Learner)).Should().Equal(learner);
    }
}
