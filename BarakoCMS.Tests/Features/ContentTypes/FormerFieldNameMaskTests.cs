using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;
using Marten;
using Microsoft.Extensions.DependencyInjection;
using Xunit;
using barakoCMS.Models;
using BarakoCMS.Tests.Features.Audit;

namespace BarakoCMS.Tests.Features.ContentTypes;

/// <summary>
/// An entry's history keeps each field under the name it had when the version was written. After
/// a field is renamed and the new name is raised above Public, a value recorded under the old name
/// is masked as the field is now.
/// </summary>
/// <remarks>
/// Every read here is by a stored user who may read the type and holds no sensitivity capability,
/// and each carries its control: the same history read by a SuperAdmin still shows the value, so a
/// pass is not an empty history.
/// </remarks>
[Collection("IntegrationSerial")]
public class FormerFieldNameMaskTests : IAsyncLifetime
{
    private const string Marker = "zephyrium-old-value";
    private const string Later = "cobaltine-new-value";

    private readonly IntegrationTestFixture _fixture;
    private readonly HttpClient _client;

    public FormerFieldNameMaskTests(IntegrationTestFixture fixture)
    {
        _fixture = fixture;
        _client = fixture.CreateClient();

        // The job a rename queues runs on a process-wide queue that every host start overwrites.
        FastEndpointsResolver.ClaimJobQueues(fixture.Services);
    }

    public async ValueTask InitializeAsync() =>
        _client.DefaultRequestHeaders.Authorization =
            new AuthenticationHeaderValue("Bearer", await _fixture.StoredUserTokenAsync("Admin", "SuperAdmin"));

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private async Task<string> TypeAsync(params object[] extraFields)
    {
        var name = "formername" + Guid.NewGuid().ToString("n")[..10];
        var res = await _client.PostAsJsonAsync("/api/content-types", new
        {
            name, displayName = name,
            fields = new object[] { new { name = "Title", type = "string" }, new { name = "Doctor", type = "string" } }
                .Concat(extraFields).ToArray(),
        }, Ct);
        res.StatusCode.Should().Be(HttpStatusCode.OK, await res.Content.ReadAsStringAsync(Ct));
        return name;
    }

    /// <summary>An entry with two versions before any rename: the one it was created as and an edit.</summary>
    private async Task<Guid> EntryAsync(string type, Dictionary<string, object>? extra = null)
    {
        var data = new Dictionary<string, object> { ["Title"] = "first", ["Doctor"] = Marker };
        foreach (var (key, value) in extra ?? [])
        {
            data[key] = value;
        }

        var created = await _client.PostAsJsonAsync("/api/contents", new { contentType = type, data }, Ct);
        created.StatusCode.Should().Be(HttpStatusCode.OK, await created.Content.ReadAsStringAsync(Ct));
        var id = (await created.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("id").GetGuid();

        data["Title"] = "second";
        await WriteAsync(id, data);
        return id;
    }

    private async Task WriteAsync(Guid id, Dictionary<string, object> data)
    {
        var res = await _client.PutAsJsonAsync($"/api/contents/{id}", new { id, data }, Ct);
        res.StatusCode.Should().Be(HttpStatusCode.OK, await res.Content.ReadAsStringAsync(Ct));
    }

    private async Task RenameAsync(string type, string from, string to)
    {
        var res = await _client.PostAsJsonAsync($"/api/content-types/{type}/fields/{from}/change", new { newName = to }, Ct);
        res.StatusCode.Should().Be(HttpStatusCode.Accepted, await res.Content.ReadAsStringAsync(Ct));
        var id = (await res.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("change").GetProperty("id").GetGuid();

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

    private async Task RaiseAsync(string type, string field, string level)
    {
        var res = await _client.PutAsJsonAsync($"/api/content-types/{type}/fields/{field}/sensitivity", new { sensitivity = level }, Ct);
        res.StatusCode.Should().Be(HttpStatusCode.OK, await res.Content.ReadAsStringAsync(Ct));
    }

    private async Task AddFieldAsync(string type, string name)
    {
        var res = await _client.PostAsJsonAsync($"/api/content-types/{type}/fields", new { fieldName = name, displayName = name, type = "string" }, Ct);
        res.StatusCode.Should().Be(HttpStatusCode.OK, await res.Content.ReadAsStringAsync(Ct));
    }

    /// <summary>A stored user who may read the type, holding no sensitivity capability, optionally limited to some fields.</summary>
    private async Task<HttpClient> ReaderAsync(string contentType, params string[] readableFields)
    {
        using var scope = _fixture.Services.CreateScope();
        var store = scope.ServiceProvider.GetRequiredService<IDocumentStore>();
        using var session = store.LightweightSession();

        var role = new Role
        {
            Id = Guid.NewGuid(),
            Name = $"dbrole_{Guid.NewGuid():N}",
            Permissions =
            [
                new()
                {
                    ContentTypeSlug = contentType,
                    Read = new PermissionRule { Enabled = true, ReadableFields = readableFields.Length == 0 ? null : readableFields.ToList() },
                },
            ],
        };
        session.Store(role);

        var user = new User
        {
            Id = Guid.NewGuid(),
            Username = $"reader_{Guid.NewGuid():N}",
            Email = $"{Guid.NewGuid():N}@example.com",
            RoleIds = [role.Id],
        };
        session.Store(user);
        await session.SaveChangesAsync(Ct);

        var client = _fixture.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue(
            "Bearer", _fixture.CreateToken(["Editor"], user.Id.ToString()));
        return client;
    }

    private static async Task<List<JsonElement>> HistoryAsync(HttpClient client, Guid id, string query = "")
    {
        var res = await client.GetAsync($"/api/contents/{id}/history{query}", Ct);
        res.StatusCode.Should().Be(HttpStatusCode.OK, await res.Content.ReadAsStringAsync(Ct));
        var body = await res.Content.ReadFromJsonAsync<JsonElement>(Ct);
        return body.GetProperty("items").EnumerateArray().Select(i => i.Clone()).ToList();
    }

    private static string Raw(IEnumerable<JsonElement> versions) => string.Join('\n', versions.Select(v => v.GetRawText()));

    [Fact]
    public async Task History_masks_a_value_recorded_under_a_name_the_field_had_before()
    {
        var type = await TypeAsync();
        var id = await EntryAsync(type);
        await RenameAsync(type, "Doctor", "Practitioner");
        await RaiseAsync(type, "Practitioner", "Hidden");
        var reader = await ReaderAsync(type);

        var seen = await HistoryAsync(reader, id);

        seen.Should().NotBeEmpty();
        seen.Count(v => v.TryGetProperty("data", out var d) && d.ValueKind == JsonValueKind.Object && d.TryGetProperty("Title", out _))
            .Should().BeGreaterThan(2, "the versions written before the rename are in the history, and so are the ones the rename wrote");
        Raw(seen).Should().NotContain(Marker, "the value sits under Doctor in the older versions and under Practitioner in the rest");

        Raw(await HistoryAsync(_client, id)).Should().Contain(Marker, "the control: a SuperAdmin still reads it");
    }

    [Fact]
    public async Task A_Sensitive_field_is_redacted_under_its_old_name_as_under_its_new_one()
    {
        var type = await TypeAsync();
        var id = await EntryAsync(type);
        await RenameAsync(type, "Doctor", "Practitioner");
        await RaiseAsync(type, "Practitioner", "Sensitive");
        var reader = await ReaderAsync(type);

        var seen = await HistoryAsync(reader, id);

        var oldNamed = seen.Select(v => v.TryGetProperty("data", out var d) && d.ValueKind == JsonValueKind.Object && d.TryGetProperty("Doctor", out var o) ? o.GetString() : null)
            .Where(v => v is not null).ToList();
        oldNamed.Should().NotBeEmpty("the older versions keep the name");
        oldNamed.Should().OnlyContain(v => v == "***");
        Raw(seen).Should().NotContain(Marker);
    }

    [Fact]
    public async Task A_field_renamed_twice_masks_both_earlier_names()
    {
        var type = await TypeAsync();
        var id = await EntryAsync(type);
        await RenameAsync(type, "Doctor", "Practitioner");
        await RenameAsync(type, "Practitioner", "Physician");
        await RaiseAsync(type, "Physician", "Hidden");
        var reader = await ReaderAsync(type);

        var seen = await HistoryAsync(reader, id);

        seen.Should().NotBeEmpty();
        Raw(seen).Should().NotContain(Marker);
        Raw(await HistoryAsync(_client, id)).Should().Contain("\"Doctor\"").And.Contain("\"Practitioner\"",
            "the control: the versions of both earlier names are there for a reader allowed to see them");
    }

    [Fact]
    public async Task A_name_a_later_field_took_over_still_masks_what_was_recorded_under_it()
    {
        var type = await TypeAsync();
        var id = await EntryAsync(type);
        await RenameAsync(type, "Doctor", "Practitioner");
        await RaiseAsync(type, "Practitioner", "Hidden");
        await AddFieldAsync(type, "Doctor");
        await WriteAsync(id, new Dictionary<string, object> { ["Title"] = "third", ["Practitioner"] = Marker, ["Doctor"] = Later });
        var reader = await ReaderAsync(type);

        var seen = await HistoryAsync(reader, id);

        seen.Should().NotBeEmpty();
        Raw(seen).Should().NotContain(Marker);
        Raw(seen).Should().NotContain(Later, "a value under a name two fields have held is masked as the stricter one: when in doubt, mask");

        var current = await (await reader.GetAsync($"/api/contents/{id}", Ct)).Content.ReadFromJsonAsync<JsonElement>(Ct);
        current.GetProperty("data").GetProperty("Doctor").GetString().Should().Be(Later, "a read of the entry as it is now is unchanged");
        current.GetProperty("data").TryGetProperty("Practitioner", out _).Should().BeFalse();
    }

    [Fact]
    public async Task A_read_rule_that_leaves_out_the_renamed_field_leaves_out_its_old_name_even_when_another_field_took_it()
    {
        var type = await TypeAsync();
        var id = await EntryAsync(type);
        await RenameAsync(type, "Doctor", "Practitioner");
        await AddFieldAsync(type, "Doctor");
        await WriteAsync(id, new Dictionary<string, object> { ["Title"] = "third", ["Practitioner"] = Marker, ["Doctor"] = Later });
        var reader = await ReaderAsync(type, "Title", "Doctor");

        var seen = await HistoryAsync(reader, id);

        seen.Should().NotBeEmpty();
        Raw(seen).Should().Contain("\"Title\"", "the control: a field the rule shows is there");
        Raw(seen).Should().NotContain(Marker, "the rule does not show Practitioner, whose value Doctor used to hold");
    }

    [Fact]
    public async Task A_history_page_of_the_older_versions_names_the_renamed_field_in_the_audit_row()
    {
        var type = await TypeAsync();
        var id = await EntryAsync(type);
        await RenameAsync(type, "Doctor", "Practitioner");
        await RaiseAsync(type, "Practitioner", "Hidden");

        var page = await HistoryAsync(_client, id, "?page=1&pageSize=1");

        page.Should().HaveCount(1);
        page[0].GetProperty("data").GetProperty("Doctor").GetString().Should().Be(Marker, "the first version still holds the old name");

        using var scope = _fixture.Services.CreateScope();
        var session = scope.ServiceProvider.GetRequiredService<IQuerySession>();
        var rows = (await session.Query<AuditEvent>()
            .Where(e => e.Action == "content.sensitive.read" && e.TargetId == id.ToString())
            .ToListAsync(Ct)).ToList();
        rows.Should().HaveCount(1);
        rows[0].Strings("fields").Should().Equal("Practitioner");
    }

    [Fact]
    public async Task A_type_that_was_never_renamed_answers_history_as_before()
    {
        var type = await TypeAsync(new { name = "Secret", type = "string", sensitivity = "Hidden" });
        var id = await EntryAsync(type, new Dictionary<string, object> { ["Secret"] = Later });
        var reader = await ReaderAsync(type);

        var seen = await HistoryAsync(reader, id);

        seen.Should().NotBeEmpty();
        Raw(seen).Should().NotContain(Later, "a Hidden field is masked by its own name");
        Raw(seen).Should().Contain(Marker, "Doctor is Public and is not renamed");
        Raw(await HistoryAsync(_client, id)).Should().Contain(Later);
    }

    // Reads of the entry as it is now, while a rename runs: the job copies the value to the new
    // name before the type declares it and drops the old name after, so an entry holds it under both.

    private async Task<(string Type, Guid Id)> RunningRenameAsync(string declared, string other)
    {
        var type = await TypeAsync(
            new { name = "ShownFields", type = "array" },
            new { name = declared, type = "string", shownWhenListedIn = "ShownFields" });
        var id = await EntryAsync(type, new Dictionary<string, object> { [declared] = Later, ["ShownFields"] = new[] { "Title" } });

        using var scope = _fixture.Services.CreateScope();
        var store = scope.ServiceProvider.GetRequiredService<IDocumentStore>();
        using var session = store.LightweightSession();
        var entry = await session.LoadAsync<Content>(id, Ct);
        entry!.Data[other] = Later;
        session.Store(entry);
        session.Store(new FieldChange
        {
            Id = Guid.NewGuid(), ContentType = type, Field = "Phone", NewName = "Phone2",
            Kind = FieldChangeKind.Rename, State = FieldChangeState.Running,
        });
        await session.SaveChangesAsync(Ct);
        return (type, id);
    }

    [Theory]
    [InlineData("Phone", "Phone2")]
    [InlineData("Phone2", "Phone")]
    public async Task Get_hides_both_names_of_an_owner_hidden_field_while_a_rename_runs(string declared, string other)
    {
        var (type, id) = await RunningRenameAsync(declared, other);
        var reader = await ReaderAsync(type);

        var seen = await reader.GetStringAsync($"/api/contents/{id}", Ct);

        seen.Should().Contain("second", "the control: the entry is served").And.NotContain(Later);
        (await _client.GetStringAsync($"/api/contents/{id}", Ct)).Should().Contain(Later, "the control: a SuperAdmin still reads it");
    }

    [Theory]
    [InlineData("Phone", "Phone2")]
    [InlineData("Phone2", "Phone")]
    public async Task List_hides_both_names_of_an_owner_hidden_field_while_a_rename_runs(string declared, string other)
    {
        var (type, _) = await RunningRenameAsync(declared, other);
        var reader = await ReaderAsync(type);

        var seen = await reader.GetStringAsync($"/api/contents?contentType={type}", Ct);

        seen.Should().Contain("second", "the control: the entry is listed").And.NotContain(Later);
        (await _client.GetStringAsync($"/api/contents?contentType={type}", Ct)).Should().Contain(Later, "the control: a SuperAdmin still reads it");
    }

    [Fact]
    public async Task A_finished_rename_masks_the_old_name_an_entry_still_holds()
    {
        var (type, id) = await RunningRenameAsync("Phone2", "Phone");
        using (var scope = _fixture.Services.CreateScope())
        {
            var store = scope.ServiceProvider.GetRequiredService<IDocumentStore>();
            using var session = store.LightweightSession();
            foreach (var change in await session.Query<FieldChange>().Where(c => c.ContentType == type).ToListAsync(Ct))
            {
                change.State = FieldChangeState.Completed;
                session.Store(change);
            }

            await session.SaveChangesAsync(Ct);
        }

        var reader = await ReaderAsync(type);

        var seen = await reader.GetStringAsync($"/api/contents/{id}", Ct);

        seen.Should().Contain("second", "the control: the entry is served");
        seen.Should().NotContain("\"Phone\"", "the type does not declare it and it is what Phone2 was");
        seen.Should().NotContain("\"Phone2\"", "the declared field is hidden by its owner as before");
        var control = await _client.GetStringAsync($"/api/contents/{id}", Ct);
        control.Should().Contain("\"Phone\"").And.Contain("\"Phone2\"", "the control: a SuperAdmin still reads both");
    }
}
