using System.Net;
using barakoCMS.Infrastructure.Multitenancy;
using FluentAssertions;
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
public class ScratchEdgeTests
{
    private const string Probe = "/api/contents";

    private readonly IntegrationTestFixture _fixture;
    private readonly HttpClient _multi;
    private readonly HttpClient _single;

    public ScratchEdgeTests(IntegrationTestFixture fixture)
    {
        _fixture = fixture;
        _multi = MultiTenancyHost.For(fixture).CreateClient();
        _single = fixture.CreateClient();
    }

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
    public async Task A_slug_that_only_holds_the_prefix_text_is_not_refused_by_this_rule()
    {
        var slug = $"acme-{ScratchTenants.Prefix}club";

        var response = await _single.SendAsync(Get(tenant: slug), Ct);

        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized, "in Single an unregistered slug is served, and with no token the endpoint answers 401");
        (await response.Content.ReadAsStringAsync(Ct)).Should().NotBe(TenantResolutionMiddleware.NoTenantMessage);
    }
}
