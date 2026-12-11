using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using barakoCMS.Infrastructure.Multitenancy;
using BarakoCMS.Tests.Features.Tenants;
using FluentAssertions;
using Marten;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace BarakoCMS.Tests;

/// <summary>
/// A request that names a scratch slug, by header or by host, in Single or in Multi, ends at the edge with the
/// 404 an unknown tenant gets, before sign in, whatever it carries.
/// </summary>
/// <remarks>
/// The probe is <c>GET /api/contents</c>: a request that gets past resolution answers 401 with no token, so the
/// refusal text can only come from the middleware.
/// </remarks>
[Collection("Integration2")]
public class ScratchEdgeTests : IAsyncLifetime
{
    private const string Probe = "/api/contents";

    private readonly IntegrationTestFixture _fixture;
    private readonly HttpClient _multi;
    private readonly HttpClient _single;
    private readonly List<string> _made = [];

    public ScratchEdgeTests(IntegrationTestFixture fixture)
    {
        _fixture = fixture;
        _multi = MultiTenancyHost.For(fixture).CreateClient();
        _single = fixture.CreateClient();
    }

    public ValueTask InitializeAsync() => ValueTask.CompletedTask;

    public async ValueTask DisposeAsync() =>
        await ScratchSeed.ForgetAsync(_fixture.Services.GetRequiredService<IDocumentStore>(), _made);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static HttpRequestMessage Get(string? tenant = null, string? host = null, string? authorization = null)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, host is null ? Probe : $"http://{host}{Probe}");
        if (tenant is not null)
        {
            request.Headers.Add(TenantResolutionMiddleware.TenantHeader, tenant);
        }

        if (authorization is not null)
        {
            request.Headers.TryAddWithoutValidation("Authorization", authorization);
        }

        return request;
    }

    private static async Task ShouldBeRefusedAsync(HttpResponseMessage response, string because)
    {
        response.StatusCode.Should().Be(HttpStatusCode.NotFound, because);
        (await response.Content.ReadAsStringAsync(Ct)).Should().Be(TenantResolutionMiddleware.NoTenantMessage, because);
    }

    public static TheoryData<string> Modes => ["single", "multi"];

    private HttpClient In(string mode) => mode == "multi" ? _multi : _single;

    [Theory]
    [MemberData(nameof(Modes))]
    public async Task A_scratch_slug_in_the_header_is_refused_with_no_sign_in(string mode)
    {
        var slug = ScratchTenants.NewSlug();

        await ShouldBeRefusedAsync(await In(mode).SendAsync(Get(tenant: slug), Ct), $"{mode}: nobody can reach a scratch tenant");
    }

    [Theory]
    [MemberData(nameof(Modes))]
    public async Task A_scratch_slug_in_the_header_is_refused_when_the_caller_is_signed_in_as_a_super_admin(string mode)
    {
        var token = await _fixture.StoredUserTokenAsync("SuperAdmin");

        var response = await In(mode).SendAsync(Get(tenant: ScratchTenants.NewSlug(), authorization: $"Bearer {token}"), Ct);

        await ShouldBeRefusedAsync(response, $"{mode}: a token does not reach a scratch tenant, the refusal comes first");
    }

    [Theory]
    [MemberData(nameof(Modes))]
    public async Task A_scratch_slug_in_the_header_is_refused_for_a_key_and_for_a_token_nobody_issued(string mode)
    {
        foreach (var authorization in new[] { "ApiKey brk_not-a-real-key", "Bearer not.a.token" })
        {
            var response = await In(mode).SendAsync(Get(tenant: ScratchTenants.NewSlug(), authorization: authorization), Ct);

            await ShouldBeRefusedAsync(response, $"{mode}: {authorization.Split(' ')[0]} is not looked at");
        }
    }

    [Theory]
    [MemberData(nameof(Modes))]
    public async Task A_scratch_slug_in_the_header_is_refused_in_any_case(string mode)
    {
        var slug = ScratchTenants.NewSlug().ToUpperInvariant();

        await ShouldBeRefusedAsync(await In(mode).SendAsync(Get(tenant: $"  {slug} "), Ct), "the middleware lowers and trims the slug first");
    }

    [Theory]
    [MemberData(nameof(Modes))]
    public async Task A_scratch_slug_in_the_subdomain_is_refused(string mode)
    {
        var host = $"{ScratchTenants.NewSlug()}.example.com";

        await ShouldBeRefusedAsync(await In(mode).SendAsync(Get(host: host), Ct), $"{mode}: the host names the tenant");
    }

    [Fact]
    public async Task A_tenantless_route_is_refused_for_a_scratch_slug_too()
    {
        var request = new HttpRequestMessage(HttpMethod.Get, "/api/meta");
        request.Headers.Add(TenantResolutionMiddleware.TenantHeader, ScratchTenants.NewSlug());

        await ShouldBeRefusedAsync(await _single.SendAsync(request, Ct), "the middleware runs before the route is picked");
    }

    [Fact]
    public async Task A_domain_cannot_be_made_to_name_a_scratch_tenant_through_the_api()
    {
        var client = await _fixture.CreateClientAsync("SuperAdmin");
        var slug = ScratchTenants.NewSlug();

        var response = await client.PutAsJsonAsync($"/api/tenants/{slug}", new { name = "x", domains = new[] { $"{slug}.example.test" } }, Ct);

        new[] { HttpStatusCode.BadRequest, HttpStatusCode.NotFound }.Should().Contain(response.StatusCode,
            "a domain is written with a tenant, and a scratch slug is neither a handle nor registered");
    }

    [Fact]
    public async Task A_handle_that_is_the_prefix_with_a_hyphen_is_served_as_it_is_on_master()
    {
        var slug = $"cfgtest-{Guid.NewGuid():N}"[..28];
        ScratchTenants.IsScratch(slug).Should().BeFalse();

        var response = await _single.SendAsync(Get(tenant: slug), Ct);

        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized, "in Single an unregistered slug is served, and with no token the endpoint answers 401");
        (await response.Content.ReadAsStringAsync(Ct)).Should().NotBe(TenantResolutionMiddleware.NoTenantMessage);
    }

    [Fact]
    public async Task A_handle_that_is_the_prefix_with_a_hyphen_can_still_be_created_and_imported()
    {
        var platform = await _fixture.CreateClientAsync("SuperAdmin");
        var created = $"cfgtest-{Guid.NewGuid():N}"[..28];
        var imported = $"cfgtest-{Guid.NewGuid():N}"[..28];
        _made.AddRange([created, imported]);

        var create = await platform.PostAsJsonAsync("/api/tenants", new { handle = created, name = "Created" }, Ct);
        var source = await TenantProfileSeed.TenantAsync(_fixture, Ct);
        _made.Add(source);
        var export = await platform.GetAsync($"/api/tenants/{source}/export", Ct);
        using var bundle = JsonDocument.Parse(await export.Content.ReadAsStringAsync(Ct));
        var import = await platform.PostAsJsonAsync("/api/tenants/import",
            new { handle = imported, name = "Imported", bundle = bundle.RootElement.Clone() }, Ct);

        create.StatusCode.Should().Be(HttpStatusCode.OK, await create.Content.ReadAsStringAsync(Ct));
        import.StatusCode.Should().Be(HttpStatusCode.OK, await import.Content.ReadAsStringAsync(Ct));
    }
}
