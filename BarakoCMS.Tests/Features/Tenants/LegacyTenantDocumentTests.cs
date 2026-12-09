using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using barakoCMS.Infrastructure.Multitenancy;
using barakoCMS.Infrastructure.Services;
using barakoCMS.Models;
using FluentAssertions;
using Marten;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Xunit;

// The profile members are read back here from documents written by earlier releases.
#pragma warning disable CS0618

namespace BarakoCMS.Tests.Features.Tenants;

/// <summary>
/// A tenant stored by a 4.x or 5.x release loads, keeps what it said about itself, and is served
/// or refused as it was. The rows are written as raw JSON in the shape each release stored, since
/// the current model cannot write them.
/// </summary>
/// <remarks>
/// A document with no <c>Status</c> is read through its <c>IsActive</c> flag, so these tests do not
/// run <see cref="TenantStatusBackfill"/> except where they test it: what a tenant reads as must not
/// depend on the start step having rewritten the row.
/// </remarks>
[Collection("Integration1")]
public class LegacyTenantDocumentTests
{
    private const string Logo = "https://club.example/logo.png";
    private const int Active = (int)TenantStatus.Active;
    private const int Suspended = (int)TenantStatus.Suspended;
    private const int Archived = (int)TenantStatus.Archived;

    private readonly IntegrationTestFixture _fixture;

    public LegacyTenantDocumentTests(IntegrationTestFixture fixture) => _fixture = fixture;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>The shapes releases stored, each with the profile the 4.x model carried.</summary>
    public static TheoryData<string, int> Shapes => new()
    {
        { "4.0 active", Active },
        { "4.0 inactive", Suspended },
        { "4.0 with neither flag nor status", Active },
        { "4.6 active, profile moved", Active },
        { "4.9 inactive, profile moved", Suspended },
        { "5.0 active", Active },
        { "5.0 suspended", Suspended },
        { "5.0 archived", Archived },
        { "5.9 suspended with an account", Suspended },
        { "Suspended with a true flag after it", Suspended },
        { "Archived with a true flag after it", Archived },
    };

    private static string Json(string shape, string slug, Guid id)
    {
        var profile = $$"""
            "LogoUrl": "{{Logo}}", "About": "A club", "Location": "Koronadal",
            "LocationUrl": "https://maps.example/club", "SocialHandle": "@club",
            "Email": "hello@club.example", "ContactUrl": "https://club.example/contact",
            "Branding": {"primary": "#112233"},
            """;
        var moved = """
            "LogoUrl": null, "About": null, "Location": null, "LocationUrl": null, "SocialHandle": null,
            "Email": null, "ContactUrl": null, "Branding": {},
            """;
        var head = $$"""
            "Id": "{{id}}", "Slug": "{{slug}}", "Name": "Club {{slug}}",
            """;
        var tail = $$"""
            "Domains": ["{{slug}}.example.org"], "CreatedAt": "2023-05-01T10:00:00Z"
            """;
        var policy = """
            "SignUp": 3, "SignUpRoleId": "00000000-0000-0000-0000-000000000003",
            "SignIn": {"RequireMfa": true, "MfaRoleIds": [], "Methods": ["password"], "SessionMinutes": 60},
            """;
        var account = $$"""
            "AccountId": "{{Guid.NewGuid()}}",
            """;

        var status = shape switch
        {
            "4.0 active" => profile + "\"IsActive\": true,",
            "4.0 inactive" => profile + "\"IsActive\": false,",
            "4.0 with neither flag nor status" => profile,
            "4.6 active, profile moved" => moved + "\"IsActive\": true,",
            "4.9 inactive, profile moved" => moved + "\"IsActive\": false,",
            "5.0 active" => profile + "\"Status\": 0, \"IsActive\": true," + policy,
            "5.0 suspended" => profile + "\"Status\": 1, \"IsActive\": false," + policy,
            "5.0 archived" => profile + "\"Status\": 2, \"IsActive\": false," + policy,
            "5.9 suspended with an account" => profile + "\"Status\": 1, \"IsActive\": false," + account + policy,
            "Suspended with a true flag after it" => profile + "\"Status\": 1, \"IsActive\": true," + policy,
            "Archived with a true flag after it" => profile + "\"Status\": 2, \"IsActive\": true," + policy,
            _ => throw new ArgumentOutOfRangeException(nameof(shape)),
        };

        return "{" + head + status + tail + "}";
    }

    private static bool HasProfile(string shape) => !shape.Contains("profile moved", StringComparison.Ordinal);

    private async Task<Guid> InsertRawAsync(string shape, string slug)
    {
        var id = Guid.NewGuid();
        var json = Json(shape, slug, id);
        await using var connection = new NpgsqlConnection(_fixture.ConnectionString);
        await connection.OpenAsync(Ct);
        await using var command = new NpgsqlCommand(
            "insert into public.mt_doc_tenants (id, data) values (@id, @data::jsonb)", connection);
        command.Parameters.AddWithValue("id", id);
        command.Parameters.AddWithValue("data", json);
        (await command.ExecuteNonQueryAsync(Ct)).Should().Be(1);
        return id;
    }

    private async Task OverwriteRawAsync(Guid id, string json)
    {
        await using var connection = new NpgsqlConnection(_fixture.ConnectionString);
        await connection.OpenAsync(Ct);
        await using var command = new NpgsqlCommand(
            "update public.mt_doc_tenants set data = @data::jsonb where id = @id", connection);
        command.Parameters.AddWithValue("id", id);
        command.Parameters.AddWithValue("data", json);
        (await command.ExecuteNonQueryAsync(Ct)).Should().Be(1);
    }

    private async Task<JsonElement> StoredJsonAsync(Guid id)
    {
        await using var connection = new NpgsqlConnection(_fixture.ConnectionString);
        await connection.OpenAsync(Ct);
        await using var command = new NpgsqlCommand("select data::text from public.mt_doc_tenants where id = @id", connection);
        command.Parameters.AddWithValue("id", id);
        return JsonDocument.Parse((string)(await command.ExecuteScalarAsync(Ct))!).RootElement.Clone();
    }

    private void ForgetCachedTenants() =>
        _fixture.Services.GetRequiredService<ITenantDomainSource>().Invalidate();

    private static string NewSlug() => $"lg-{Guid.NewGuid():N}"[..14];

    [Theory]
    [MemberData(nameof(Shapes))]
    public async Task A_tenant_stored_by_an_earlier_release_loads_with_its_status_and_profile_without_any_start_step(string shape, int status)
    {
        var slug = NewSlug();
        await InsertRawAsync(shape, slug);

        ForgetCachedTenants();

        var tenant = await TenantProfileSeed.StoredAsync(_fixture, slug, Ct);
        ((int)tenant.Status).Should().Be(status);
        tenant.Name.Should().Be($"Club {slug}");
        tenant.Domains.Should().Equal($"{slug}.example.org");
        if (HasProfile(shape))
        {
            tenant.LogoUrl.Should().Be(Logo);
            tenant.About.Should().Be("A club");
            tenant.Location.Should().Be("Koronadal");
            tenant.LocationUrl.Should().Be("https://maps.example/club");
            tenant.SocialHandle.Should().Be("@club");
            tenant.Email.Should().Be("hello@club.example");
            tenant.ContactUrl.Should().Be("https://club.example/contact");
            tenant.Branding.Should().ContainKey("primary").WhoseValue.Should().Be("#112233");
        }
        else
        {
            tenant.LogoUrl.Should().BeNull();
            tenant.Branding.Should().BeEmpty();
        }
    }

    [Theory]
    [MemberData(nameof(Shapes))]
    public async Task The_public_profile_of_a_tenant_stored_by_an_earlier_release_is_served_only_while_it_is_active(string shape, int status)
    {
        var slug = NewSlug();
        await InsertRawAsync(shape, slug);
        ForgetCachedTenants();

        var response = await TenantProfileSeed.Anonymous(_fixture).GetAsync($"/api/tenants/{slug}/public", Ct);

        if (status != Active)
        {
            response.StatusCode.Should().Be(HttpStatusCode.NotFound, "the tenant is not served");
            return;
        }

        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync(Ct));
        var profile = await response.Content.ReadFromJsonAsync<JsonElement>(Ct);
        TenantProfileSeed.Field(profile, "logoUrl").Should().Be(HasProfile(shape) ? Logo : null);
        TenantProfileSeed.Field(profile, "about").Should().Be(HasProfile(shape) ? "A club" : null);
    }

    [Theory]
    [InlineData("4.0 active", HttpStatusCode.OK)]
    [InlineData("4.0 inactive", HttpStatusCode.NotFound)]
    [InlineData("4.9 inactive, profile moved", HttpStatusCode.NotFound)]
    [InlineData("5.0 active", HttpStatusCode.OK)]
    [InlineData("5.0 suspended", HttpStatusCode.NotFound)]
    [InlineData("5.0 archived", HttpStatusCode.NotFound)]
    public async Task Tenant_resolution_serves_or_refuses_a_tenant_stored_by_an_earlier_release_as_it_was(string shape, HttpStatusCode expected)
    {
        // The tenant is made and published through the API while it is active, then its document is
        // put back the way the earlier release stored it.
        var slug = await TenantProfileSeed.TenantAsync(_fixture, Ct);
        await TenantProfileSeed.StoreSiteTypeAsync(_fixture, slug, Ct);
        var admin = await TenantProfileSeed.AdminInAsync(_fixture, slug, Ct);
        var entry = await TenantProfileSeed.CreateSiteEntryAsync(admin, new Dictionary<string, object> { ["Name"] = "Open" }, Ct);
        await TenantProfileSeed.PublishAsync(admin, entry, Ct);
        var anonymous = TenantProfileSeed.Anonymous(_fixture, slug);
        (await anonymous.GetAsync("/api/public/site", Ct)).StatusCode.Should().Be(HttpStatusCode.OK, "the control: the tenant starts active");

        var id = (await TenantProfileSeed.StoredAsync(_fixture, slug, Ct)).Id;
        await OverwriteRawAsync(id, Json(shape, slug, id));
        ForgetCachedTenants();

        (await anonymous.GetAsync("/api/public/site", Ct)).StatusCode.Should().Be(expected);
    }

    [Fact]
    public async Task The_start_step_writes_Status_once_and_leaves_a_document_that_has_one()
    {
        var inactive = await InsertRawAsync("4.0 inactive", NewSlug());
        var active = await InsertRawAsync("4.0 active", NewSlug());
        var archived = await InsertRawAsync("5.0 archived", NewSlug());
        var neither = await InsertRawAsync("4.0 with neither flag nor status", NewSlug());
        var store = _fixture.Services.GetRequiredService<IDocumentStore>();

        (await TenantStatusBackfill.RunAsync(store, Ct)).Should().BeGreaterThanOrEqualTo(3);
        var after = new[] { inactive, active, archived, neither };
        var first = new List<string>();
        foreach (var id in after)
        {
            first.Add((await StoredJsonAsync(id)).GetRawText());
        }

        (await TenantStatusBackfill.RunAsync(store, Ct)).Should().Be(0, "every document has a Status now");
        var second = new List<string>();
        foreach (var id in after)
        {
            second.Add((await StoredJsonAsync(id)).GetRawText());
        }

        first.Should().HaveCount(4);
        second.Should().Equal(first);
        (await StoredJsonAsync(inactive)).GetProperty("Status").GetInt32().Should().Be(Suspended);
        (await StoredJsonAsync(active)).GetProperty("Status").GetInt32().Should().Be(Active);
        (await StoredJsonAsync(neither)).GetProperty("Status").GetInt32().Should().Be(Active);
        (await StoredJsonAsync(archived)).GetProperty("Status").GetInt32().Should().Be(Archived, "an Archived tenant keeps its own Status");
    }

    [Fact]
    public async Task A_tenant_stored_as_inactive_by_4x_is_refused_with_no_start_step_and_saved_as_Suspended()
    {
        var slug = await TenantProfileSeed.TenantAsync(_fixture, Ct);
        await TenantProfileSeed.StoreSiteTypeAsync(_fixture, slug, Ct);
        var admin = await TenantProfileSeed.AdminInAsync(_fixture, slug, Ct);
        var entry = await TenantProfileSeed.CreateSiteEntryAsync(admin, new Dictionary<string, object> { ["Name"] = "Open" }, Ct);
        await TenantProfileSeed.PublishAsync(admin, entry, Ct);
        var anonymous = TenantProfileSeed.Anonymous(_fixture, slug);
        (await anonymous.GetAsync("/api/public/site", Ct)).StatusCode.Should().Be(HttpStatusCode.OK, "the control: the tenant starts active");

        var id = (await TenantProfileSeed.StoredAsync(_fixture, slug, Ct)).Id;
        await OverwriteRawAsync(id, Json("4.0 inactive", slug, id));
        ForgetCachedTenants();
        (await StoredJsonAsync(id)).TryGetProperty("Status", out _).Should().BeFalse("the control: nothing has written a Status");

        (await anonymous.GetAsync("/api/public/site", Ct)).StatusCode.Should().Be(HttpStatusCode.NotFound,
            "IsActive false with no Status is Suspended, whether or not a start step has rewritten the row");

        using (var scope = _fixture.Services.CreateScope())
        {
            var session = scope.ServiceProvider.GetRequiredService<IDocumentSession>();
            var tenant = await session.Query<Tenant>().SingleAsync(t => t.Slug == slug, Ct);
            tenant.Name = "Renamed";
            session.Store(tenant);
            await session.SaveChangesAsync(Ct);
        }

        var stored = await StoredJsonAsync(id);
        stored.GetProperty("Name").GetString().Should().Be("Renamed");
        stored.GetProperty("Status").GetInt32().Should().Be(Suspended, "a save must not turn a suspended tenant into an active one");
        stored.GetProperty("LogoUrl").GetString().Should().Be(Logo, "a profile value that was never moved survives a save");
        stored.TryGetProperty("IsActive", out _).Should().BeFalse("Status carries the fact, so the flag is not written back");

        ForgetCachedTenants();
        (await anonymous.GetAsync("/api/public/site", Ct)).StatusCode.Should().Be(HttpStatusCode.NotFound);
    }
}
