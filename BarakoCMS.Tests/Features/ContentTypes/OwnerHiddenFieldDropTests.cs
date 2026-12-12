using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;
using Marten;
using Microsoft.Extensions.DependencyInjection;
using Xunit;
using barakoCMS.Models;

namespace BarakoCMS.Tests.Features.ContentTypes;

/// <summary>
/// A field with <c>ShownWhenListedIn</c> is Public by level, and what its owner left unlisted is
/// hidden only while the type declares it. Dropping it would serve what an entry's history holds
/// under its name to callers who could not read it a moment before, so a config apply and the
/// remove route refuse the drop as they refuse a field above Public.
/// </summary>
[Collection("IntegrationSerial")]
public class OwnerHiddenFieldDropTests : IAsyncLifetime
{
    private readonly IntegrationTestFixture _fixture;
    private readonly HttpClient _client;

    public OwnerHiddenFieldDropTests(IntegrationTestFixture fixture)
    {
        _fixture = fixture;
        _client = fixture.CreateClient();

        // The job a remove queues runs on a process-wide queue that every host start overwrites.
        FastEndpointsResolver.ClaimJobQueues(fixture.Services);
    }

    public async ValueTask InitializeAsync() =>
        _client.DefaultRequestHeaders.Authorization =
            new AuthenticationHeaderValue("Bearer", await _fixture.StoredUserTokenAsync("Admin", "SuperAdmin"));

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly object Title = new { name = "Title", type = "string" };
    private static readonly object Shown = new { name = "ShownFields", type = "array" };
    private static readonly object Notes = new { name = "Notes", type = "string" };

    private static object Phone(string? listedIn) => listedIn is null
        ? new { name = "Phone", type = "string" }
        : (object)new { name = "Phone", type = "string", shownWhenListedIn = listedIn };

    private async Task<string> TypeAsync(params object[] fields)
    {
        var name = "ownerdrop" + Guid.NewGuid().ToString("n")[..10];
        var res = await _client.PostAsJsonAsync("/api/content-types", new { name, displayName = name, fields }, Ct);
        res.StatusCode.Should().Be(HttpStatusCode.OK, await res.Content.ReadAsStringAsync(Ct));
        return name;
    }

    private Task<HttpResponseMessage> ApplyAsync(string type, params object[] fields) =>
        _client.PostAsJsonAsync("/api/config/apply", new
        {
            document = new
            {
                version = 1,
                contentTypes = new Dictionary<string, object> { [type] = new { name = type, displayName = type, fields } },
            },
            allowDestructive = true,
        }, Ct);

    private async Task<List<string>> FieldNamesAsync(string type)
    {
        using var scope = _fixture.Services.CreateScope();
        var session = scope.ServiceProvider.GetRequiredService<IQuerySession>();
        var stored = await session.Query<ContentTypeDefinition>().SingleAsync(d => d.Name == type, Ct);
        return stored.Fields.Select(f => f.Name).ToList();
    }

    private async Task<string> RefusedAsync(HttpResponseMessage res)
    {
        var body = await res.Content.ReadAsStringAsync(Ct);
        res.StatusCode.Should().Be(HttpStatusCode.BadRequest, body);
        return body;
    }

    [Fact]
    public async Task A_config_apply_that_leaves_out_a_field_its_owner_can_hide_is_refused()
    {
        var type = await TypeAsync(Title, Shown, Phone("ShownFields"));

        var body = await RefusedAsync(await ApplyAsync(type, Title, Shown));

        body.Should().Contain("Phone").And.Contain("ShownWhenListedIn").And.Contain("leaves it out");
        (await FieldNamesAsync(type)).Should().Contain("Phone", "a refused apply stores nothing");
    }

    [Fact]
    public async Task A_config_apply_that_keeps_a_field_its_owner_can_hide_is_not_refused_for_it()
    {
        var type = await TypeAsync(Title, Shown, Phone("ShownFields"));

        var res = await ApplyAsync(type, Title, Shown, Phone("ShownFields"));

        res.StatusCode.Should().Be(HttpStatusCode.OK, await res.Content.ReadAsStringAsync(Ct));
        (await FieldNamesAsync(type)).Should().Contain("Phone");
    }

    [Fact]
    public async Task A_config_apply_clears_the_setting_first_and_then_drops_the_field()
    {
        var type = await TypeAsync(Title, Shown, Phone("ShownFields"));

        var cleared = await ApplyAsync(type, Title, Shown, Phone(null));
        cleared.StatusCode.Should().Be(HttpStatusCode.OK, await cleared.Content.ReadAsStringAsync(Ct));
        (await FieldNamesAsync(type)).Should().Contain("Phone");

        var dropped = await ApplyAsync(type, Title, Shown);
        dropped.StatusCode.Should().Be(HttpStatusCode.OK, await dropped.Content.ReadAsStringAsync(Ct));
        (await FieldNamesAsync(type)).Should().NotContain("Phone");
    }

    [Fact]
    public async Task A_config_apply_still_drops_a_plain_public_field()
    {
        var type = await TypeAsync(Title, Shown, Phone("ShownFields"), Notes);

        var res = await ApplyAsync(type, Title, Shown, Phone("ShownFields"));

        res.StatusCode.Should().Be(HttpStatusCode.OK, await res.Content.ReadAsStringAsync(Ct));
        (await FieldNamesAsync(type)).Should().NotContain("Notes").And.Contain("Phone");
    }

    [Fact]
    public async Task The_remove_route_refuses_a_field_its_owner_can_hide()
    {
        var type = await TypeAsync(Title, Shown, Phone("ShownFields"));

        var res = await _client.PostAsJsonAsync(
            $"/api/content-types/{type}/fields/Phone/change", new { remove = true, allowDestructive = true }, Ct);

        (await RefusedAsync(res)).Should().Contain("Phone").And.Contain("ShownWhenListedIn").And.Contain("Removing it");
        (await FieldNamesAsync(type)).Should().Contain("Phone");
    }

    [Fact]
    public async Task The_remove_route_removes_the_field_once_the_setting_is_cleared_and_a_plain_public_field_at_once()
    {
        var type = await TypeAsync(Title, Shown, Phone("ShownFields"), Notes);

        var plain = await _client.PostAsJsonAsync(
            $"/api/content-types/{type}/fields/Notes/change", new { remove = true, allowDestructive = true }, Ct);
        plain.StatusCode.Should().Be(HttpStatusCode.Accepted, await plain.Content.ReadAsStringAsync(Ct));
        await CompletedAsync(plain);

        (await ApplyAsync(type, Title, Shown, Phone(null))).StatusCode.Should().Be(HttpStatusCode.OK);
        var cleared = await _client.PostAsJsonAsync(
            $"/api/content-types/{type}/fields/Phone/change", new { remove = true, allowDestructive = true }, Ct);
        cleared.StatusCode.Should().Be(HttpStatusCode.Accepted, await cleared.Content.ReadAsStringAsync(Ct));
        await CompletedAsync(cleared);

        (await FieldNamesAsync(type)).Should().Equal("Title", "ShownFields");
    }

    private async Task CompletedAsync(HttpResponseMessage accepted)
    {
        var id = (await accepted.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("change").GetProperty("id").GetGuid();
        for (var i = 0; i < 600; i++)
        {
            var status = await (await _client.GetAsync($"/api/content-types/field-changes/{id}", Ct))
                .Content.ReadFromJsonAsync<JsonElement>(Ct);
            if (status.GetProperty("state").GetString() == "completed")
            {
                return;
            }

            await Task.Delay(50, Ct);
        }

        throw new Xunit.Sdk.XunitException($"Field change {id} did not complete.");
    }
}
