using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using barakoCMS.Models;
using BarakoCMS.Testing;
using Xunit;

namespace MyBarakoModule.Tests;

/// <summary>A barakoCMS running this module, over a PostgreSQL that Testcontainers starts. One per test class.</summary>
public sealed class ModuleNameHost : BarakoTestHost
{
    public ModuleNameHost() : base(o =>
    {
        o.Modules.Add(new ModuleNameModule());
        o.Settings["Modules:ModuleName:Greeting"] = "Hello from the test";
    })
    {
    }
}

public class ModuleNameModuleTests : IClassFixture<ModuleNameHost>
{
    private readonly ModuleNameHost _host;

    public ModuleNameModuleTests(ModuleNameHost host) => _host = host;

    [Fact]
    public async Task The_module_loads_and_its_endpoint_answers()
    {
        var client = await _host.CreateAdminClientAsync(TestContext.Current.CancellationToken);
        var created = await client.PostAsJsonAsync(
            "/api/contents",
            new { contentType = ModuleNameContentTypes.Note, data = new { Title = "first" } },
            TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.OK, created.StatusCode);

        var response = await client.GetAsync("/api/modulename/notes", TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>(TestContext.Current.CancellationToken);
        Assert.Equal("Hello from the test", body.GetProperty("greeting").GetString());
        Assert.Contains(body.GetProperty("items").EnumerateArray(), n => n.GetProperty("title").GetString() == "first");
    }

    [Fact]
    public async Task An_Admin_reaches_it_through_the_capability_the_seeder_granted()
    {
        // Admin alone: the seeded admin is also SuperAdmin, whose wildcard would pass any gate.
        var admin = await _host.CreateClientAsync("Admin", TestContext.Current.CancellationToken);

        var response = await admin.GetAsync("/api/modulename/notes", TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Fact]
    public async Task An_anonymous_caller_is_refused()
    {
        var response = await _host.CreateClient().GetAsync("/api/modulename/notes", TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task The_console_screens_are_listed_and_every_route_they_name_answers()
    {
        var admin = await _host.CreateClientAsync("Admin", TestContext.Current.CancellationToken);

        var modules = await admin.GetFromJsonAsync<JsonElement>("/api/modules", TestContext.Current.CancellationToken);
        var screens = modules.GetProperty("items").EnumerateArray()
            .Single(m => m.GetProperty("name").GetString() == "ModuleName").GetProperty("screens").EnumerateArray().ToList();

        // A screen the catalogue refused would be missing here, and the host would have logged why.
        Assert.Equal(["list", "form"], screens.Select(s => s.GetProperty("kind").GetString()));
        var list = screens.Single(s => s.GetProperty("kind").GetString() == "list");
        var form = screens.Single(s => s.GetProperty("kind").GetString() == "form");

        // The form posts the fields it declares, under the names it declares, to the route its action names.
        var action = form.GetProperty("actions").EnumerateArray().Single();
        var fields = form.GetProperty("fields").EnumerateArray().Select(f => f.GetProperty("name").GetString()!).ToList();
        var body = fields.ToDictionary(name => name, name => (object)"from a screen");
        var saved = await admin.PostAsJsonAsync(action.GetProperty("path").GetString(), body, TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.OK, saved.StatusCode);

        // The list reads the rows from its route and finds each declared field in them.
        var rows = await admin.GetFromJsonAsync<JsonElement>(list.GetProperty("route").GetString(), TestContext.Current.CancellationToken);
        var row = rows.GetProperty("items").EnumerateArray().Single(n => n.GetProperty("title").GetString() == "from a screen");
        foreach (var field in list.GetProperty("fields").EnumerateArray())
            Assert.True(row.TryGetProperty(field.GetProperty("name").GetString()!, out _));
    }

    [Fact]
    public async Task A_caller_with_the_capability_but_no_right_to_create_the_type_is_refused()
    {
        // The capability opens the route. Whether this caller may create a note is still the type's
        // own permission, which only Admin was given, so the route cannot be a way round it.
        await using (var session = _host.OpenSession())
        {
            session.Store(new Role
            {
                Id = Guid.NewGuid(),
                Name = "NoteWriter",
                SystemCapabilities = [ModuleNameCapabilities.WriteNotes],
            });
            await session.SaveChangesAsync(TestContext.Current.CancellationToken);
        }
        var writer = await _host.CreateClientAsync("NoteWriter", TestContext.Current.CancellationToken);

        var response = await writer.PostAsJsonAsync(
            "/api/modulename/notes", new { title = "not allowed" }, TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }
}
