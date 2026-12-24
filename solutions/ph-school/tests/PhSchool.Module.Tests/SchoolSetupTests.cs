using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using barakoCMS.Models;
using FluentAssertions;
using Marten;
using PhSchool.Module.ContentTypes;
using PhSchool.Module.Roles;
using Xunit;
using static PhSchool.Module.Tests.TestSchool;

namespace PhSchool.Module.Tests;

[Collection(nameof(SchoolCollection))]
public class SchoolSetupTests(SchoolHost host)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Core_accepts_every_type_when_an_admin_posts_it_by_hand()
    {
        var tenant = await host.CreateTenantAsync(ct: Ct);
        var admin = await host.CreateAdminClientAsync(tenant, Ct);
        var types = SchoolTypeDefinitions.All();
        types.Should().HaveCount(18);

        foreach (var type in types)
        {
            var response = await admin.PostAsJsonAsync("/api/content-types", new
            {
                type.Name, type.DisplayName, type.Description, type.Fields, type.Lifecycle, type.Uniqueness, type.IsSingleton,
            }, Ct);
            var body = await response.Content.ReadAsStringAsync(Ct);
            response.IsSuccessStatusCode.Should().BeTrue($"{type.Name}: {body}");
        }
    }

    [Fact]
    public async Task Setup_creates_every_type_and_a_second_run_creates_none()
    {
        var tenant = await host.CreateTenantAsync(ct: Ct);
        var admin = await host.CreateAdminClientAsync(tenant, Ct);

        var first = JsonDocument.Parse(await ShouldBeAsync(await admin.PostAsync("/api/schools/setup", null, Ct), HttpStatusCode.OK));
        var second = JsonDocument.Parse(await ShouldBeAsync(await admin.PostAsync("/api/schools/setup", null, Ct), HttpStatusCode.OK));

        first.RootElement.GetProperty("created").GetArrayLength().Should().Be(18);
        second.RootElement.GetProperty("created").GetArrayLength().Should().Be(0);
        second.RootElement.GetProperty("alreadyThere").GetArrayLength().Should().Be(18);

        await using var session = host.OpenSession(tenant);
        (await session.Query<ContentTypeDefinition>().CountAsync(Ct)).Should().Be(18);
    }

    [Fact]
    public async Task Setup_refuses_a_tenant_that_already_has_another_type_of_the_same_name()
    {
        var tenant = await host.CreateTenantAsync(ct: Ct);
        var admin = await host.CreateAdminClientAsync(tenant, Ct);
        var made = await admin.PostAsJsonAsync("/api/content-types", new
        {
            name = "class", displayName = "Yoga class", fields = new[] { new { name = "Mat", displayName = "Mat", type = "string" } },
        }, Ct);
        made.IsSuccessStatusCode.Should().BeTrue(await made.Content.ReadAsStringAsync(Ct));

        var body = await ShouldBeAsync(await admin.PostAsync("/api/schools/setup", null, Ct), HttpStatusCode.Conflict);

        body.Should().Contain("'class'");
        await using var session = host.OpenSession(tenant);
        (await session.Query<ContentTypeDefinition>().CountAsync(Ct)).Should().Be(1, "nothing was created");
    }

    [Fact]
    public async Task Setup_is_for_an_admin_and_nobody_on_the_school_staff()
    {
        var tenant = await host.CreateTenantAsync(ct: Ct);
        foreach (var role in SchoolRoleRules.All.Select(r => r.Role))
        {
            var caller = await host.CreateClientAsync([role.Name], tenant, Ct);
            await ShouldBeAsync(await caller.PostAsync("/api/schools/setup", null, Ct), HttpStatusCode.Forbidden);
        }

        await ShouldBeAsync(await host.CreateClient().PostAsync("/api/schools/setup", null, Ct), HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task No_type_is_public_or_event_sourced_in_the_default_tenant_or_a_new_school()
    {
        var school = await OpenAsync(host);
        foreach (var tenant in new[] { null, school.Slug })
        {
            await using var session = host.OpenSession(tenant);
            var types = await session.Query<ContentTypeDefinition>().ToListAsync(Ct);
            var ours = types.Where(t => SchoolTypeDefinitions.FieldNames(t.Name) is not null).ToList();
            ours.Should().HaveCount(18);
            ours.Should().OnlyContain(t => !t.IsPubliclyDeliverable && t.Lookup == null);

            var sourced = await session.Query<ContentTypeSourcingPolicy>().Where(p => p.EventSourced).ToListAsync(Ct);
            sourced.Select(p => p.Name).Should().NotIntersectWith(ours.Select(t => t.Name));
        }
    }

    [Fact]
    public async Task An_admin_cannot_make_a_school_type_public()
    {
        var school = await OpenAsync(host);

        var delivery = await school.Admin.PutAsJsonAsync("/api/content-types/learner/public-delivery", new { enabled = true, acknowledgeExposure = true }, Ct);
        (await ShouldBeAsync(delivery, HttpStatusCode.BadRequest)).Should().Contain("anonymous callers");

        var lookup = await school.Admin.PutAsJsonAsync("/api/content-types/learner/lookup",
            new { lookup = new { keyFields = new[] { "LastName", "FirstName" }, returnFields = new[] { "Sex" } } }, Ct);
        await ShouldBeAsync(lookup, HttpStatusCode.BadRequest);

        await using var session = host.OpenSession(school.Slug);
        var learner = await session.Query<ContentTypeDefinition>().SingleAsync(t => t.Name == "learner", Ct);
        learner.IsPubliclyDeliverable.Should().BeFalse();
        learner.Lookup.Should().BeNull();
    }

    [Fact]
    public async Task A_school_type_cannot_be_event_sourced()
    {
        var tenant = await host.CreateTenantAsync(ct: Ct);
        await using (var session = host.OpenSession(tenant))
        {
            session.Store(new ContentTypeSourcingPolicy { Name = "learner", EventSourced = true });
            var save = () => session.SaveChangesAsync(Ct);
            (await save.Should().ThrowAsync<Exception>()).Which.Message.Should().Contain("cannot be event sourced");
        }

        var admin = await host.CreateAdminClientAsync(tenant, Ct);
        var response = await admin.PostAsJsonAsync("/api/content-types", new
        {
            name = "learner", displayName = "Learner", eventSourced = true,
            fields = new[] { new { name = "LastName", displayName = "Last name", type = "string" } },
        }, Ct);

        await ShouldBeAsync(response, HttpStatusCode.BadRequest);
        await using var after = host.OpenSession(tenant);
        (await after.Query<ContentTypeDefinition>().CountAsync(Ct)).Should().Be(0);
    }
}
