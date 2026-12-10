using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;
using Marten;
using Microsoft.Extensions.DependencyInjection;
using Xunit;
using barakoCMS.Infrastructure.Auth;
using barakoCMS.Models;

namespace BarakoCMS.Tests.Features.ServicePrincipals;

/// <summary>
/// A key that acts as a service principal takes its roles from the principal, outlives the person who
/// made it, and can never hold a platform role. Keys are presented on <c>GET /api/jobs</c>, which is
/// gated on the <c>view_jobs</c> capability and sits outside the content API, so the <c>cap:</c> scope
/// is what reaches it.
/// </summary>
[Collection("Integration1")]
public class ServicePrincipalTests
{
    private readonly IntegrationTestFixture _factory;
    private static int _ipCounter;

    public ServicePrincipalTests(IntegrationTestFixture factory) => _factory = factory;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static string NextIp() => $"203.0.113.{Interlocked.Increment(ref _ipCounter) % 250 + 1}"; // TEST-NET-3

    private sealed record Caller(Guid UserId, string Tenant, HttpClient Client);

    private async Task<string> TenantAsync()
    {
        using var scope = _factory.Services.CreateScope();
        var session = scope.ServiceProvider.GetRequiredService<IDocumentSession>();
        var slug = $"sp-{Guid.NewGuid():N}"[..14].ToLowerInvariant();
        session.Store(new Tenant { Id = Guid.NewGuid(), Slug = slug, Name = slug });
        await session.SaveChangesAsync(Ct);
        return slug;
    }

    private async Task<Role> RoleAsync(string tenant, string[] capabilities, bool platform = false)
    {
        using var scope = _factory.Services.CreateScope();
        var session = scope.ServiceProvider.GetRequiredService<IDocumentSession>();
        var role = new Role
        {
            Id = Guid.NewGuid(),
            Name = $"sp-role-{Guid.NewGuid():N}"[..20],
            Permissions = new(),
            SystemCapabilities = capabilities.ToList(),
            TenantSlug = platform ? null : tenant,
            IsPlatform = platform,
        };
        session.Store(role);
        await session.SaveChangesAsync(Ct);
        return role;
    }

    private async Task<Guid> MemberAsync(string tenant, params Guid[] roleIds)
    {
        using var scope = _factory.Services.CreateScope();
        var session = scope.ServiceProvider.GetRequiredService<IDocumentSession>();
        var userId = Guid.NewGuid();
        session.Store(new User { Id = userId, Username = $"sp-{userId:N}"[..14], Email = $"{userId:N}@example.com" });
        session.Store(new Membership
        {
            Id = Guid.NewGuid(), UserId = userId, TenantSlug = tenant,
            Status = MembershipStatus.Active, RoleIds = roleIds.ToList(),
        });
        await session.SaveChangesAsync(Ct);
        return userId;
    }

    // A key steward of the tenant: a stored user whose membership role carries manage_api_keys.
    private async Task<Caller> StewardAsync(string tenant, params string[] extraCapabilities)
    {
        var role = await RoleAsync(tenant, [SystemCapabilities.ManageApiKeys, .. extraCapabilities]);
        var userId = await MemberAsync(tenant, role.Id);
        var client = _factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", _factory.CreateToken(
            roles: [role.Name], userId: userId.ToString(),
            additionalClaims: new Dictionary<string, string> { ["tenant"] = tenant }));
        client.DefaultRequestHeaders.Add("X-Tenant", tenant);
        client.DefaultRequestHeaders.Add(TestRemoteIpFilter.Header, NextIp());
        return new Caller(userId, tenant, client);
    }

    // A key steward who also holds these roles, so what they grant is something they hold.
    private async Task<Caller> StewardWithRolesAsync(string tenant, params Guid[] roleIds)
    {
        var role = await RoleAsync(tenant, [SystemCapabilities.ManageApiKeys]);
        var userId = await MemberAsync(tenant, [role.Id, .. roleIds]);
        var client = _factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", _factory.CreateToken(
            roles: [role.Name], userId: userId.ToString(),
            additionalClaims: new Dictionary<string, string> { ["tenant"] = tenant }));
        client.DefaultRequestHeaders.Add("X-Tenant", tenant);
        client.DefaultRequestHeaders.Add(TestRemoteIpFilter.Header, NextIp());
        return new Caller(userId, tenant, client);
    }

    private sealed record Principal(Guid Id, string Name);
    private sealed record Created(Guid Id, string Key);
    private sealed record EntryId(Guid Id);

    private async Task<HttpResponseMessage> CreatePrincipalRawAsync(Caller caller, params Guid[] roleIds) =>
        await caller.Client.PostAsJsonAsync("/api/service-principals",
            new { name = $"ci-{Guid.NewGuid():N}"[..10], roleIds }, Ct);

    private async Task<Principal> CreatePrincipalAsync(Caller caller, params Guid[] roleIds)
    {
        var res = await CreatePrincipalRawAsync(caller, roleIds);
        res.StatusCode.Should().Be(HttpStatusCode.OK, await res.Content.ReadAsStringAsync(Ct));
        return (await res.Content.ReadFromJsonAsync<Principal>(Ct))!;
    }

    private async Task<Created> CreateKeyAsync(Caller caller, Guid? principalId, params string[] scopes)
    {
        var res = await caller.Client.PostAsJsonAsync("/api/api-keys",
            new { name = "ci", scopes, servicePrincipalId = principalId }, Ct);
        res.StatusCode.Should().Be(HttpStatusCode.OK, await res.Content.ReadAsStringAsync(Ct));
        return (await res.Content.ReadFromJsonAsync<Created>(Ct))!;
    }

    private async Task<HttpStatusCode> JobsWithAsync(string secret, string tenant)
    {
        var req = new HttpRequestMessage(HttpMethod.Get, "/api/jobs");
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", secret);
        req.Headers.Add("X-Tenant", tenant);
        req.Headers.Add(TestRemoteIpFilter.Header, NextIp());
        return (await _factory.CreateClient().SendAsync(req, Ct)).StatusCode;
    }

    private async Task RemoveMembershipsAsync(Guid userId, string tenant)
    {
        using var scope = _factory.Services.CreateScope();
        var session = scope.ServiceProvider.GetRequiredService<IDocumentSession>();
        session.DeleteWhere<Membership>(m => m.UserId == userId && m.TenantSlug == tenant);
        await session.SaveChangesAsync(Ct);
    }

    [Fact]
    public async Task A_principal_key_survives_its_creator_losing_membership_and_a_creator_key_does_not()
    {
        var tenant = await TenantAsync();
        var viewer = await RoleAsync(tenant, [SystemCapabilities.ViewJobs]);
        var creator = await StewardAsync(tenant, SystemCapabilities.ViewJobs);
        var principal = await CreatePrincipalAsync(creator, viewer.Id);

        var principalKey = await CreateKeyAsync(creator, principal.Id, "cap:view_jobs");
        var ownKey = await CreateKeyAsync(creator, null, "cap:view_jobs");

        (await JobsWithAsync(principalKey.Key, tenant)).Should().Be(HttpStatusCode.OK);
        (await JobsWithAsync(ownKey.Key, tenant)).Should().Be(HttpStatusCode.OK);

        await RemoveMembershipsAsync(creator.UserId, tenant);

        (await JobsWithAsync(principalKey.Key, tenant)).Should().Be(HttpStatusCode.OK, "the principal, not the creator, is the identity");
        (await JobsWithAsync(ownKey.Key, tenant)).Should().Be(HttpStatusCode.Unauthorized, "a creator key stops with the creator's access");
    }

    [Fact]
    public async Task A_principal_key_without_the_cap_scope_is_refused_on_a_gated_endpoint()
    {
        var tenant = await TenantAsync();
        var viewer = await RoleAsync(tenant, [SystemCapabilities.ViewJobs]);
        var creator = await StewardAsync(tenant, SystemCapabilities.ViewJobs);
        var principal = await CreatePrincipalAsync(creator, viewer.Id);
        var key = await CreateKeyAsync(creator, principal.Id, "content:read");

        (await JobsWithAsync(key.Key, tenant)).Should().Be(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task A_principal_key_cannot_use_a_capability_its_roles_lack()
    {
        var tenant = await TenantAsync();
        var other = await RoleAsync(tenant, [SystemCapabilities.ViewAuditLog]);
        var creator = await StewardAsync(tenant, SystemCapabilities.ViewAuditLog);
        var principal = await CreatePrincipalAsync(creator, other.Id);
        var key = await CreateKeyAsync(creator, principal.Id, "cap:view_jobs");

        (await JobsWithAsync(key.Key, tenant)).Should().Be(HttpStatusCode.Forbidden, "the scope reaches the route, the roles still decide");
    }

    [Fact]
    public async Task A_disabled_principals_key_is_refused()
    {
        var tenant = await TenantAsync();
        var viewer = await RoleAsync(tenant, [SystemCapabilities.ViewJobs]);
        var creator = await StewardAsync(tenant, SystemCapabilities.ViewJobs);
        var principal = await CreatePrincipalAsync(creator, viewer.Id);
        var key = await CreateKeyAsync(creator, principal.Id, "cap:view_jobs");
        (await JobsWithAsync(key.Key, tenant)).Should().Be(HttpStatusCode.OK);

        var disable = await creator.Client.PostAsync($"/api/service-principals/{principal.Id}/disable", null, Ct);
        disable.StatusCode.Should().Be(HttpStatusCode.OK);

        (await JobsWithAsync(key.Key, tenant)).Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task A_key_cannot_be_made_for_a_principal_of_another_tenant()
    {
        var tenantA = await TenantAsync();
        var tenantB = await TenantAsync();
        var viewerB = await RoleAsync(tenantB, [SystemCapabilities.ViewJobs]);
        var stewardB = await StewardAsync(tenantB, SystemCapabilities.ViewJobs);
        var principalB = await CreatePrincipalAsync(stewardB, viewerB.Id);
        var stewardA = await StewardAsync(tenantA);

        var res = await stewardA.Client.PostAsJsonAsync("/api/api-keys",
            new { name = "x", scopes = new[] { "cap:view_jobs" }, servicePrincipalId = principalB.Id }, Ct);

        res.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task A_platform_role_cannot_be_put_on_a_principal()
    {
        var tenant = await TenantAsync();
        var platform = await RoleAsync(tenant, [SystemCapabilities.ViewJobs], platform: true);
        var carrier = await RoleAsync(tenant, [SystemCapabilities.ManagePlatformRoles]);
        var creator = await StewardAsync(tenant);

        (await CreatePrincipalRawAsync(creator, platform.Id)).StatusCode.Should().BeOneOf(HttpStatusCode.Forbidden, HttpStatusCode.BadRequest);
        (await CreatePrincipalRawAsync(creator, carrier.Id)).StatusCode.Should().BeOneOf(HttpStatusCode.Forbidden, HttpStatusCode.BadRequest);
        (await CreatePrincipalRawAsync(creator, SystemRoles.SuperAdminRoleId)).StatusCode.Should().BeOneOf(HttpStatusCode.Forbidden, HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task A_role_of_another_tenant_cannot_be_put_on_a_principal()
    {
        var tenantA = await TenantAsync();
        var tenantB = await TenantAsync();
        var foreign = await RoleAsync(tenantB, [SystemCapabilities.ViewJobs]);
        var creator = await StewardAsync(tenantA);

        (await CreatePrincipalRawAsync(creator, foreign.Id)).StatusCode.Should().BeOneOf(HttpStatusCode.Forbidden, HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task Setting_roles_refuses_a_platform_role_and_keeps_the_old_roles()
    {
        var tenant = await TenantAsync();
        var viewer = await RoleAsync(tenant, [SystemCapabilities.ViewJobs]);
        var platform = await RoleAsync(tenant, [SystemCapabilities.ViewJobs], platform: true);
        var creator = await StewardAsync(tenant, SystemCapabilities.ViewJobs);
        var principal = await CreatePrincipalAsync(creator, viewer.Id);

        var res = await creator.Client.PutAsJsonAsync($"/api/service-principals/{principal.Id}/roles",
            new { roleIds = new[] { platform.Id } }, Ct);

        res.StatusCode.Should().BeOneOf(HttpStatusCode.Forbidden, HttpStatusCode.BadRequest);
        using var scope = _factory.Services.CreateScope();
        var stored = await scope.ServiceProvider.GetRequiredService<IQuerySession>().LoadAsync<ServicePrincipal>(principal.Id, Ct);
        stored!.RoleIds.Should().Equal(viewer.Id);
    }

    [Fact]
    public async Task A_principal_cannot_hold_a_denied_cap_scope_at_creation()
    {
        var tenant = await TenantAsync();
        var creator = await StewardAsync(tenant);
        var principal = await CreatePrincipalAsync(creator);

        var res = await creator.Client.PostAsJsonAsync("/api/api-keys",
            new { name = "x", scopes = new[] { "cap:manage_api_keys" }, servicePrincipalId = principal.Id }, Ct);

        res.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task Rotating_a_principal_key_keeps_the_principal()
    {
        var tenant = await TenantAsync();
        var viewer = await RoleAsync(tenant, [SystemCapabilities.ViewJobs]);
        var creator = await StewardAsync(tenant, SystemCapabilities.ViewJobs);
        var principal = await CreatePrincipalAsync(creator, viewer.Id);
        var key = await CreateKeyAsync(creator, principal.Id, "cap:view_jobs");

        var res = await creator.Client.PostAsJsonAsync($"/api/api-keys/{key.Id}/rotate", new { overlapMinutes = 0 }, Ct);
        res.StatusCode.Should().Be(HttpStatusCode.OK, await res.Content.ReadAsStringAsync(Ct));
        var fresh = (await res.Content.ReadFromJsonAsync<Created>(Ct))!;

        using var scope = _factory.Services.CreateScope();
        var stored = await scope.ServiceProvider.GetRequiredService<IQuerySession>().LoadAsync<ApiKey>(fresh.Id, Ct);
        stored!.ServicePrincipalId.Should().Be(principal.Id);
    }

    [Fact]
    public async Task Moving_a_key_to_a_principal_is_opt_in_and_writes_an_audit_row()
    {
        var tenant = await TenantAsync();
        var viewer = await RoleAsync(tenant, [SystemCapabilities.ViewJobs]);
        var creator = await StewardAsync(tenant, SystemCapabilities.ViewJobs);
        var principal = await CreatePrincipalAsync(creator, viewer.Id);
        var mine = await CreateKeyAsync(creator, null, "cap:view_jobs");
        var bystander = await StewardAsync(tenant);
        var theirs = await CreateKeyAsync(bystander, null, "cap:view_jobs");

        // Nothing moves until a caller asks.
        await StoredAsync(mine.Id, k => k.ServicePrincipalId.Should().BeNull());

        var res = await creator.Client.PostAsJsonAsync("/api/api-keys/move-to-principal",
            new { servicePrincipalId = principal.Id, allManageable = true }, Ct);
        res.StatusCode.Should().Be(HttpStatusCode.OK, await res.Content.ReadAsStringAsync(Ct));

        await StoredAsync(mine.Id, k => k.ServicePrincipalId.Should().Be(principal.Id));
        await StoredAsync(theirs.Id, k => k.ServicePrincipalId.Should().BeNull("a caller moves only the keys they may manage"));

        await RemoveMembershipsAsync(creator.UserId, tenant);
        (await JobsWithAsync(mine.Key, tenant)).Should().Be(HttpStatusCode.OK, "the moved key no longer depends on its creator");

        using var scope = _factory.Services.CreateScope();
        var audit = await scope.ServiceProvider.GetRequiredService<IQuerySession>()
            .Query<AuditEvent>().Where(a => a.Action == "apikey.moved_to_principal" && a.TargetId == principal.Id.ToString())
            .ToListAsync(Ct);
        audit.Should().HaveCount(1);
    }

    [Fact]
    public async Task Moving_a_single_key_that_is_not_the_callers_answers_404()
    {
        var tenant = await TenantAsync();
        var creator = await StewardAsync(tenant);
        var principal = await CreatePrincipalAsync(creator);
        var bystander = await StewardAsync(tenant);
        var theirs = await CreateKeyAsync(bystander, null, "content:read");

        var res = await creator.Client.PostAsJsonAsync("/api/api-keys/move-to-principal",
            new { servicePrincipalId = principal.Id, keyId = theirs.Id }, Ct);

        res.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task Principal_endpoints_need_the_manage_api_keys_capability()
    {
        var tenant = await TenantAsync();
        var role = await RoleAsync(tenant, [SystemCapabilities.ViewJobs]);
        var userId = await MemberAsync(tenant, role.Id);
        var client = _factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", _factory.CreateToken(
            roles: [role.Name], userId: userId.ToString(),
            additionalClaims: new Dictionary<string, string> { ["tenant"] = tenant }));
        client.DefaultRequestHeaders.Add("X-Tenant", tenant);
        client.DefaultRequestHeaders.Add(TestRemoteIpFilter.Header, NextIp());

        (await client.GetAsync("/api/service-principals", Ct)).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await client.PostAsJsonAsync("/api/service-principals", new { name = "x" }, Ct)).StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task A_caller_cannot_give_a_principal_a_capability_they_do_not_hold()
    {
        var tenant = await TenantAsync();
        var viewer = await RoleAsync(tenant, [SystemCapabilities.ViewJobs]);
        var holder = await StewardAsync(tenant, SystemCapabilities.ViewJobs);
        var lacking = await StewardAsync(tenant);
        var principal = await CreatePrincipalAsync(holder, viewer.Id);
        var empty = await CreatePrincipalAsync(holder);
        var own = await CreateKeyAsync(lacking, null, "content:read");

        (await CreatePrincipalRawAsync(lacking, viewer.Id)).StatusCode.Should().Be(HttpStatusCode.Forbidden);

        var setRoles = await lacking.Client.PutAsJsonAsync($"/api/service-principals/{empty.Id}/roles",
            new { roleIds = new[] { viewer.Id } }, Ct);
        setRoles.StatusCode.Should().Be(HttpStatusCode.Forbidden);

        var bind = await lacking.Client.PostAsJsonAsync("/api/api-keys",
            new { name = "x", scopes = new[] { "cap:view_jobs" }, servicePrincipalId = principal.Id }, Ct);
        bind.StatusCode.Should().Be(HttpStatusCode.Forbidden);

        var move = await lacking.Client.PostAsJsonAsync("/api/api-keys/move-to-principal",
            new { servicePrincipalId = principal.Id, keyId = own.Id }, Ct);
        move.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        await StoredAsync(own.Id, k => k.ServicePrincipalId.Should().BeNull());

        using var scope = _factory.Services.CreateScope();
        var stored = await scope.ServiceProvider.GetRequiredService<IQuerySession>().LoadAsync<ServicePrincipal>(empty.Id, Ct);
        stored!.RoleIds.Should().BeEmpty();
    }

    [Fact]
    public async Task A_caller_cannot_give_a_principal_content_rights_they_do_not_hold()
    {
        var tenant = await TenantAsync();
        var (type, writer) = await ContentRoleAsync(tenant);
        var (_, reader) = await ContentRoleAsync(tenant, type, write: false);
        var holder = await StewardWithRolesAsync(tenant, writer.Id);
        var readOnly = await StewardWithRolesAsync(tenant, reader.Id);
        var wide = await CreatePrincipalAsync(holder, writer.Id);
        var empty = await CreatePrincipalAsync(holder);
        var own = await CreateKeyAsync(readOnly, null, "content:read");

        var create = await CreatePrincipalRawAsync(readOnly, writer.Id);
        create.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await create.Content.ReadAsStringAsync(Ct)).Should().Contain($"on '{type}' because you do not hold it");

        var setRoles = await readOnly.Client.PutAsJsonAsync($"/api/service-principals/{empty.Id}/roles",
            new { roleIds = new[] { writer.Id } }, Ct);
        setRoles.StatusCode.Should().Be(HttpStatusCode.Forbidden);

        var bind = await readOnly.Client.PostAsJsonAsync("/api/api-keys",
            new { name = "x", scopes = new[] { "content:read" }, servicePrincipalId = wide.Id }, Ct);
        bind.StatusCode.Should().Be(HttpStatusCode.Forbidden);

        var move = await readOnly.Client.PostAsJsonAsync("/api/api-keys/move-to-principal",
            new { servicePrincipalId = wide.Id, keyId = own.Id }, Ct);
        move.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        await StoredAsync(own.Id, k => k.ServicePrincipalId.Should().BeNull());

        using var scope = _factory.Services.CreateScope();
        var stored = await scope.ServiceProvider.GetRequiredService<IQuerySession>().LoadAsync<ServicePrincipal>(empty.Id, Ct);
        stored!.RoleIds.Should().BeEmpty();
    }

    [Fact]
    public async Task A_caller_can_give_a_principal_content_rights_they_hold()
    {
        var tenant = await TenantAsync();
        var (_, reader) = await ContentRoleAsync(tenant, write: false);
        var readOnly = await StewardWithRolesAsync(tenant, reader.Id);

        var principal = await CreatePrincipalAsync(readOnly, reader.Id);
        var empty = await CreatePrincipalAsync(readOnly);

        var setRoles = await readOnly.Client.PutAsJsonAsync($"/api/service-principals/{empty.Id}/roles",
            new { roleIds = new[] { reader.Id } }, Ct);
        setRoles.StatusCode.Should().Be(HttpStatusCode.OK, await setRoles.Content.ReadAsStringAsync(Ct));

        var own = await CreateKeyAsync(readOnly, null, "content:read");
        var move = await readOnly.Client.PostAsJsonAsync("/api/api-keys/move-to-principal",
            new { servicePrincipalId = principal.Id, keyId = own.Id }, Ct);
        move.StatusCode.Should().Be(HttpStatusCode.OK, await move.Content.ReadAsStringAsync(Ct));
        await CreateKeyAsync(readOnly, principal.Id, "content:read");
    }

    [Fact]
    public async Task A_weaker_caller_cannot_disable_or_strip_a_principal_that_holds_more()
    {
        var tenant = await TenantAsync();
        var viewer = await RoleAsync(tenant, [SystemCapabilities.ViewJobs]);
        var holder = await StewardAsync(tenant, SystemCapabilities.ViewJobs);
        var lacking = await StewardAsync(tenant);
        var principal = await CreatePrincipalAsync(holder, viewer.Id);

        var disable = await lacking.Client.PostAsync($"/api/service-principals/{principal.Id}/disable", null, Ct);
        disable.StatusCode.Should().Be(HttpStatusCode.Forbidden);

        var strip = await lacking.Client.PutAsJsonAsync($"/api/service-principals/{principal.Id}/roles",
            new { roleIds = Array.Empty<Guid>() }, Ct);
        strip.StatusCode.Should().Be(HttpStatusCode.Forbidden);

        using (var scope = _factory.Services.CreateScope())
        {
            var stored = await scope.ServiceProvider.GetRequiredService<IQuerySession>().LoadAsync<ServicePrincipal>(principal.Id, Ct);
            stored!.Disabled.Should().BeFalse();
            stored.RoleIds.Should().Equal(viewer.Id);
        }

        (await holder.Client.PostAsync($"/api/service-principals/{principal.Id}/disable", null, Ct))
            .StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("bad\u0007name")]
    [InlineData("bad\nname")]
    public async Task A_principal_name_that_is_blank_or_has_control_characters_is_refused(string name)
    {
        var tenant = await TenantAsync();
        var creator = await StewardAsync(tenant);

        var res = await creator.Client.PostAsJsonAsync("/api/service-principals", new { name }, Ct);

        res.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task A_principal_name_is_trimmed_and_capped_at_100_characters()
    {
        var tenant = await TenantAsync();
        var creator = await StewardAsync(tenant);

        var tooLong = await creator.Client.PostAsJsonAsync("/api/service-principals", new { name = new string('n', 101) }, Ct);
        tooLong.StatusCode.Should().Be(HttpStatusCode.BadRequest);

        var ok = await creator.Client.PostAsJsonAsync("/api/service-principals", new { name = "  ci runner  " }, Ct);
        ok.StatusCode.Should().Be(HttpStatusCode.OK);
        (await ok.Content.ReadFromJsonAsync<Principal>(Ct))!.Name.Should().Be("ci runner");
    }

    [Fact]
    public async Task A_cap_scope_cannot_name_manage_stations_config_or_connectors()
    {
        var tenant = await TenantAsync();
        var creator = await StewardAsync(tenant);

        foreach (var scope in new[] { "cap:manage_stations", "cap:manage_config", "cap:manage_connectors" })
        {
            var res = await creator.Client.PostAsJsonAsync("/api/api-keys", new { name = "x", scopes = new[] { scope } }, Ct);
            res.StatusCode.Should().Be(HttpStatusCode.BadRequest, scope);
            (await res.Content.ReadAsStringAsync(Ct)).Should().Contain("is not allowed on an API key", scope);
        }
    }

    // A role with one read rule on a type, with optional conditions and readable fields.
    private async Task<Role> ReadRoleAsync(string tenant, string type, Dictionary<string, object>? conditions, List<string>? fields)
    {
        using var scope = _factory.Services.CreateScope();
        var session = scope.ServiceProvider.GetRequiredService<IDocumentSession>();
        var role = new Role
        {
            Id = Guid.NewGuid(), Name = $"sp-read-{Guid.NewGuid():N}"[..20], TenantSlug = tenant,
            Permissions = [new ContentTypePermission
            {
                ContentTypeSlug = type,
                Read = new PermissionRule { Enabled = true, Conditions = conditions, ReadableFields = fields },
            }],
        };
        session.Store(role);
        await session.SaveChangesAsync(Ct);
        return role;
    }

    [Fact]
    public async Task A_caller_with_a_conditional_read_cannot_grant_an_unconditional_one()
    {
        var tenant = await TenantAsync();
        var type = $"Sp{Guid.NewGuid():N}"[..12];
        var conditional = await ReadRoleAsync(tenant, type, new() { ["Status"] = "Published" }, null);
        var open = await ReadRoleAsync(tenant, type, null, null);
        var sameConditions = await ReadRoleAsync(tenant, type, new() { ["Status"] = "Published" }, null);
        var caller = await StewardWithRolesAsync(tenant, conditional.Id);

        var refused = await CreatePrincipalRawAsync(caller, open.Id);
        refused.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await refused.Content.ReadAsStringAsync(Ct)).Should().Contain($"'read' on '{type}' because you do not hold it");

        var allowed = await CreatePrincipalRawAsync(caller, sameConditions.Id);
        allowed.StatusCode.Should().Be(HttpStatusCode.OK, await allowed.Content.ReadAsStringAsync(Ct));
    }

    [Fact]
    public async Task A_caller_limited_to_some_fields_cannot_grant_all_fields()
    {
        var tenant = await TenantAsync();
        var type = $"Sp{Guid.NewGuid():N}"[..12];
        var limited = await ReadRoleAsync(tenant, type, null, ["Title", "Body"]);
        var all = await ReadRoleAsync(tenant, type, null, null);
        var wider = await ReadRoleAsync(tenant, type, null, ["Title", "Secret"]);
        var subset = await ReadRoleAsync(tenant, type, null, ["Title"]);
        var caller = await StewardWithRolesAsync(tenant, limited.Id);

        (await CreatePrincipalRawAsync(caller, all.Id)).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await CreatePrincipalRawAsync(caller, wider.Id)).StatusCode.Should().Be(HttpStatusCode.Forbidden);

        var allowed = await CreatePrincipalRawAsync(caller, subset.Id);
        allowed.StatusCode.Should().Be(HttpStatusCode.OK, await allowed.Content.ReadAsStringAsync(Ct));
    }

    private async Task<(string Type, Role Role)> ContentRoleAsync(string tenant, string? existingType = null, bool write = true)
    {
        var type = existingType ?? $"Sp{Guid.NewGuid():N}"[..12];
        using var scope = _factory.Services.CreateScope();
        var session = scope.ServiceProvider.GetRequiredService<IDocumentSession>();
        if (existingType is null)
            session.Store(new ContentTypeDefinition
            {
                Id = Guid.NewGuid(), Name = type, DisplayName = type,
                Fields = new() { new FieldDefinition { Name = "Title", DisplayName = "Title", Type = "string" } },
            });
        var rule = () => new PermissionRule { Enabled = true };
        var off = () => new PermissionRule { Enabled = false };
        var role = new Role
        {
            Id = Guid.NewGuid(), Name = $"sp-content-{Guid.NewGuid():N}"[..20], TenantSlug = tenant,
            Permissions = [new ContentTypePermission
            {
                ContentTypeSlug = type, Create = write ? rule() : off(), Read = rule(), Update = write ? rule() : off(), Delete = write ? rule() : off(),
            }],
        };
        session.Store(role);
        await session.SaveChangesAsync(Ct);
        return (type, role);
    }

    private HttpClient KeyClient(string secret, string tenant)
    {
        var client = _factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", secret);
        client.DefaultRequestHeaders.Add("X-Tenant", tenant);
        client.DefaultRequestHeaders.Add(TestRemoteIpFilter.Header, NextIp());
        return client;
    }

    [Fact]
    public async Task A_principal_key_with_a_content_role_does_content_work_and_the_audit_names_the_principal()
    {
        var tenant = await TenantAsync();
        var (type, role) = await ContentRoleAsync(tenant);
        var steward = await StewardWithRolesAsync(tenant, role.Id);
        var principal = await CreatePrincipalAsync(steward, role.Id);
        var key = await CreateKeyAsync(steward, principal.Id, "content:read", "content:write");
        var client = KeyClient(key.Key, tenant);

        var created = await client.PostAsJsonAsync("/api/contents",
            new { contentType = type, data = new Dictionary<string, object> { ["Title"] = "one" } }, Ct);
        created.StatusCode.Should().Be(HttpStatusCode.OK, await created.Content.ReadAsStringAsync(Ct));
        var id = (await created.Content.ReadFromJsonAsync<EntryId>(Ct))!.Id;

        var updated = await client.PutAsJsonAsync($"/api/contents/{id}",
            new { data = new Dictionary<string, object> { ["Title"] = "two" } }, Ct);
        updated.StatusCode.Should().Be(HttpStatusCode.OK, await updated.Content.ReadAsStringAsync(Ct));

        var archived = await client.PutAsJsonAsync($"/api/contents/{id}/status", new { newStatus = 2 }, Ct);
        archived.StatusCode.Should().Be(HttpStatusCode.OK, await archived.Content.ReadAsStringAsync(Ct));

        var list = await client.GetAsync($"/api/contents?contentType={type}", Ct);
        list.StatusCode.Should().Be(HttpStatusCode.OK, await list.Content.ReadAsStringAsync(Ct));

        using var scope = _factory.Services.CreateScope();
        var audit = await scope.ServiceProvider.GetRequiredService<IQuerySession>().Query<AuditEvent>()
            .Where(e => e.TenantSlug == tenant && e.Action == "content.archived" && e.TargetId == id.ToString())
            .ToListAsync(Ct);
        audit.Should().ContainSingle();
        audit[0].ActorUserId.Should().Be(principal.Id);
        audit[0].ActorUsername.Should().Be("principal:" + principal.Name);
    }

    [Fact]
    public async Task A_workflow_saved_with_a_principal_key_is_audited_under_the_principal_id()
    {
        var tenant = await TenantAsync();
        var author = await RoleAsync(tenant, [SystemCapabilities.ManageWorkflows]);
        var steward = await StewardWithRolesAsync(tenant, author.Id);
        var principal = await CreatePrincipalAsync(steward, author.Id);
        var key = await CreateKeyAsync(steward, principal.Id, "cap:manage_workflows");

        var res = await KeyClient(key.Key, tenant).PostAsJsonAsync("/api/workflows", new
        {
            name = $"sp-wf-{Guid.NewGuid():N}"[..14],
            triggerContentType = $"Sp{Guid.NewGuid():N}"[..12],
            triggerEvent = "Published",
            actions = new[]
            {
                new
                {
                    type = "Email",
                    parameters = new Dictionary<string, string> { ["To"] = "a@example.com", ["Subject"] = "s", ["Body"] = "b" },
                },
            },
        }, Ct);
        var text = await res.Content.ReadAsStringAsync(Ct);
        res.StatusCode.Should().Be(HttpStatusCode.OK, text);
        var id = System.Text.Json.JsonDocument.Parse(text).RootElement.GetProperty("id").GetGuid();

        using var scope = _factory.Services.CreateScope();
        var audit = await scope.ServiceProvider.GetRequiredService<IQuerySession>().Query<AuditEvent>()
            .Where(e => e.Action == "workflow.created" && e.TargetId == id.ToString())
            .ToListAsync(Ct);
        audit.Should().ContainSingle();
        audit[0].ActorUserId.Should().Be(principal.Id);
    }

    [Fact]
    public async Task A_principal_key_on_a_person_only_route_gets_a_clean_401_or_403()
    {
        var tenant = await TenantAsync();
        var steward = await StewardAsync(tenant);
        var principal = await CreatePrincipalAsync(steward);
        var key = await CreateKeyAsync(steward, principal.Id, "content:read");
        var client = KeyClient(key.Key, tenant);

        foreach (var route in new[] { "/api/me", "/api/me/tenants", "/api/auth/mfa/status" })
        {
            var res = await client.GetAsync(route, Ct);
            res.StatusCode.Should().BeOneOf([HttpStatusCode.Unauthorized, HttpStatusCode.Forbidden], route);
        }
    }

    // A type with a public slug, a title, a body and a Sensitive field, for the field rule tests.
    // Stored on the tenant's own session: a definition kept on the default tenant is not found from
    // another tenant, and a type nobody finds has no field rules to apply.
    private async Task<string> FieldTypeAsync(string tenant)
    {
        var type = $"Sp{Guid.NewGuid():N}"[..12];
        using var scope = _factory.Services.CreateScope();
        await using var session = scope.ServiceProvider.GetRequiredService<IDocumentStore>().LightweightSession(tenant);
        session.Store(new ContentTypeDefinition
        {
            Id = Guid.NewGuid(), Name = type, DisplayName = type,
            Fields =
            [
                new FieldDefinition { Name = "Title", DisplayName = "Title", Type = "string" },
                new FieldDefinition { Name = "Body", DisplayName = "Body", Type = "string" },
                new FieldDefinition { Name = "Slug", DisplayName = "Slug", Type = "string" },
                new FieldDefinition { Name = "Secret", DisplayName = "Secret", Type = "string", Sensitivity = SensitivityLevel.Sensitive },
            ],
        });
        await session.SaveChangesAsync(Ct);
        return type;
    }

    // A role with Create, Read and Update rules on the type, each carrying the field lists given.
    private async Task<Role> FieldRoleAsync(
        string tenant, string type, List<string>? readable = null, List<string>? writable = null, params string[] capabilities)
    {
        using var scope = _factory.Services.CreateScope();
        var session = scope.ServiceProvider.GetRequiredService<IDocumentSession>();
        var role = new Role
        {
            Id = Guid.NewGuid(), Name = $"sp-fields-{Guid.NewGuid():N}"[..20], TenantSlug = tenant,
            SystemCapabilities = capabilities.ToList(),
            Permissions = [new ContentTypePermission
            {
                ContentTypeSlug = type,
                Create = new PermissionRule { Enabled = true, WritableFields = writable },
                Read = new PermissionRule { Enabled = true, ReadableFields = readable },
                Update = new PermissionRule { Enabled = true, WritableFields = writable },
                Delete = new PermissionRule { Enabled = false },
            }],
        };
        session.Store(role);
        await session.SaveChangesAsync(Ct);
        return role;
    }

    // An entry with every field set, made through the API by a caller whose role has no field lists.
    private async Task<Guid> SeedEntryAsync(string tenant, string type, string slug, string title = "the title", string body = "the body")
    {
        var role = await FieldRoleAsync(tenant, type, capabilities: SystemCapabilities.ViewSensitive);
        var author = await StewardWithRolesAsync(tenant, role.Id);
        var res = await author.Client.PostAsJsonAsync("/api/contents", new
        {
            contentType = type,
            data = new Dictionary<string, object>
            {
                ["Title"] = title, ["Body"] = body, ["Slug"] = slug, ["Secret"] = "classified",
            },
        }, Ct);
        res.StatusCode.Should().Be(HttpStatusCode.OK, await res.Content.ReadAsStringAsync(Ct));
        return (await res.Content.ReadFromJsonAsync<EntryId>(Ct))!.Id;
    }

    private static async Task<JsonElement> GetJsonAsync(HttpClient client, string url)
    {
        var res = await client.GetAsync(url, Ct);
        var text = await res.Content.ReadAsStringAsync(Ct);
        res.StatusCode.Should().Be(HttpStatusCode.OK, text);
        return JsonDocument.Parse(text).RootElement.Clone();
    }

    private static List<string> FieldNames(JsonElement data) => data.EnumerateObject().Select(p => p.Name).ToList();

    private static JsonElement RowOf(JsonElement list, Guid id)
    {
        var rows = list.GetProperty("items").EnumerateArray().ToList();
        rows.Should().NotBeEmpty();
        return rows.Single(r => r.GetProperty("id").GetGuid() == id).GetProperty("data");
    }

    // What a caller reads of one entry, on the list and on the id route.
    private static async Task<(List<string> InList, List<string> ById)> ReadFieldsAsync(HttpClient client, string type, Guid id) =>
    (
        FieldNames(RowOf(await GetJsonAsync(client, $"/api/contents?contentType={type}"), id)),
        FieldNames((await GetJsonAsync(client, $"/api/contents/{id}")).GetProperty("data"))
    );

    [Fact]
    public async Task A_principal_key_reads_only_the_fields_its_roles_Read_rule_lists()
    {
        var tenant = await TenantAsync();
        var type = await FieldTypeAsync(tenant);
        var id = await SeedEntryAsync(tenant, type, $"s-{Guid.NewGuid():N}"[..12]);
        var role = await FieldRoleAsync(tenant, type, readable: ["Title"]);
        var steward = await StewardWithRolesAsync(tenant, role.Id);
        var principal = await CreatePrincipalAsync(steward, role.Id);
        var key = await CreateKeyAsync(steward, principal.Id, "content:read");

        var asUser = await ReadFieldsAsync(steward.Client, type, id);
        asUser.InList.Should().Equal("Title");
        asUser.ById.Should().Equal("Title");

        var asPrincipal = await ReadFieldsAsync(KeyClient(key.Key, tenant), type, id);
        asPrincipal.InList.Should().Equal("Title");
        asPrincipal.ById.Should().Equal("Title");
    }

    [Fact]
    public async Task A_principal_key_is_refused_a_write_outside_its_roles_WritableFields_like_a_user()
    {
        var tenant = await TenantAsync();
        var type = await FieldTypeAsync(tenant);
        var id = await SeedEntryAsync(tenant, type, $"s-{Guid.NewGuid():N}"[..12]);
        var role = await FieldRoleAsync(tenant, type, writable: ["Title"]);
        var steward = await StewardWithRolesAsync(tenant, role.Id);
        var principal = await CreatePrincipalAsync(steward, role.Id);
        var key = await CreateKeyAsync(steward, principal.Id, "content:read", "content:write");
        var client = KeyClient(key.Key, tenant);

        var userBody = await steward.Client.PutAsJsonAsync($"/api/contents/{id}",
            new { data = new Dictionary<string, object> { ["Body"] = "by the user" } }, Ct);
        userBody.StatusCode.Should().Be(HttpStatusCode.Forbidden, await userBody.Content.ReadAsStringAsync(Ct));

        var body = await client.PutAsJsonAsync($"/api/contents/{id}",
            new { data = new Dictionary<string, object> { ["Body"] = "by the principal" } }, Ct);
        body.StatusCode.Should().Be(HttpStatusCode.Forbidden, await body.Content.ReadAsStringAsync(Ct));

        var title = await client.PutAsJsonAsync($"/api/contents/{id}",
            new { data = new Dictionary<string, object> { ["Title"] = "by the principal" } }, Ct);
        title.StatusCode.Should().Be(HttpStatusCode.OK, await title.Content.ReadAsStringAsync(Ct));
    }

    // What a caller reads of one entry on the slug route and in its history.
    private static async Task<(List<string> BySlug, List<string> InHistory)> ReadMoreFieldsAsync(
        HttpClient client, string type, string slug, Guid id)
    {
        var bySlug = await GetJsonAsync(client, $"/api/contents/by-slug/{type}/{slug}");
        var history = await GetJsonAsync(client, $"/api/contents/{id}/history");
        var versions = history.GetProperty("items").EnumerateArray().ToList();
        versions.Should().NotBeEmpty();
        var shown = versions
            .Where(v => v.TryGetProperty("data", out var d) && d.ValueKind == JsonValueKind.Object)
            .SelectMany(v => FieldNames(v.GetProperty("data")))
            .Distinct()
            .ToList();
        shown.Should().NotBeEmpty();
        return (FieldNames(bySlug.GetProperty("data")), shown);
    }

    [Fact]
    public async Task A_principal_key_gets_the_same_fields_as_a_user_on_the_slug_and_history_routes()
    {
        var tenant = await TenantAsync();
        var type = await FieldTypeAsync(tenant);
        var slug = $"s-{Guid.NewGuid():N}"[..12];
        var id = await SeedEntryAsync(tenant, type, slug);
        var role = await FieldRoleAsync(tenant, type, readable: ["Title", "Slug"]);
        var steward = await StewardWithRolesAsync(tenant, role.Id);
        var principal = await CreatePrincipalAsync(steward, role.Id);
        var key = await CreateKeyAsync(steward, principal.Id, "content:read");

        var asUser = await ReadMoreFieldsAsync(steward.Client, type, slug, id);
        asUser.BySlug.Should().BeEquivalentTo(["Title", "Slug"]);
        asUser.InHistory.Should().BeEquivalentTo(["Title", "Slug"]);

        var asPrincipal = await ReadMoreFieldsAsync(KeyClient(key.Key, tenant), type, slug, id);
        asPrincipal.BySlug.Should().BeEquivalentTo(["Title", "Slug"]);
        asPrincipal.InHistory.Should().BeEquivalentTo(["Title", "Slug"]);
    }

    [Fact]
    public async Task A_key_owned_by_a_user_still_follows_that_users_field_rules()
    {
        var tenant = await TenantAsync();
        var type = await FieldTypeAsync(tenant);
        var id = await SeedEntryAsync(tenant, type, $"s-{Guid.NewGuid():N}"[..12]);
        var role = await FieldRoleAsync(tenant, type, readable: ["Title"]);
        var viewer = await RoleAsync(tenant, [SystemCapabilities.ViewJobs]);
        var steward = await StewardWithRolesAsync(tenant, role.Id, viewer.Id);
        var plain = await CreateKeyAsync(steward, null, "content:read");
        var withCap = await CreateKeyAsync(steward, null, "content:read", "cap:view_jobs");

        foreach (var key in new[] { plain, withCap })
        {
            var read = await ReadFieldsAsync(KeyClient(key.Key, tenant), type, id);
            read.InList.Should().Equal("Title");
            read.ById.Should().Equal("Title");
        }
    }

    [Fact]
    public async Task A_role_with_no_field_lists_shows_a_principal_key_and_a_user_the_same_fields()
    {
        var tenant = await TenantAsync();
        var type = await FieldTypeAsync(tenant);
        var id = await SeedEntryAsync(tenant, type, $"s-{Guid.NewGuid():N}"[..12]);
        var role = await FieldRoleAsync(tenant, type);
        var steward = await StewardWithRolesAsync(tenant, role.Id);
        var principal = await CreatePrincipalAsync(steward, role.Id);
        var key = await CreateKeyAsync(steward, principal.Id, "content:read");

        var asUser = await ReadFieldsAsync(steward.Client, type, id);
        asUser.ById.Should().Contain(["Title", "Body", "Slug"]);

        var asPrincipal = await ReadFieldsAsync(KeyClient(key.Key, tenant), type, id);
        asPrincipal.InList.Should().BeEquivalentTo(asUser.InList);
        asPrincipal.ById.Should().BeEquivalentTo(asUser.ById);
    }

    [Fact]
    public async Task A_principal_key_never_sees_a_sensitive_field_whatever_its_role_lists_or_holds()
    {
        var tenant = await TenantAsync();
        var type = await FieldTypeAsync(tenant);
        var id = await SeedEntryAsync(tenant, type, $"s-{Guid.NewGuid():N}"[..12]);
        var listed = await FieldRoleAsync(tenant, type, readable: ["Title", "Secret"]);
        var holder = await FieldRoleAsync(tenant, type, capabilities: SystemCapabilities.ViewSensitive);

        foreach (var role in new[] { listed, holder })
        {
            var steward = await StewardWithRolesAsync(tenant, role.Id);
            var principal = await CreatePrincipalAsync(steward, role.Id);
            var key = await CreateKeyAsync(steward, principal.Id, "content:read");
            var client = KeyClient(key.Key, tenant);

            var row = RowOf(await GetJsonAsync(client, $"/api/contents?contentType={type}"), id);
            var entry = (await GetJsonAsync(client, $"/api/contents/{id}")).GetProperty("data");
            foreach (var data in new[] { row, entry })
            {
                data.GetRawText().Should().NotContain("classified");
                data.GetProperty("Title").GetString().Should().Be("the title");
            }
        }
    }

    private async Task<(Caller User, HttpClient Key)> UserAndPrincipalAsync(
        string tenant, Role role, params string[] scopes)
    {
        var steward = await StewardWithRolesAsync(tenant, role.Id);
        var principal = await CreatePrincipalAsync(steward, role.Id);
        var key = await CreateKeyAsync(steward, principal.Id, scopes);
        return (steward, KeyClient(key.Key, tenant));
    }

    [Fact]
    public async Task A_principal_key_is_refused_a_create_outside_its_roles_WritableFields_like_a_user()
    {
        var tenant = await TenantAsync();
        var type = await FieldTypeAsync(tenant);
        var role = await FieldRoleAsync(tenant, type, writable: ["Title"]);
        var (user, principal) = await UserAndPrincipalAsync(tenant, role, "content:read", "content:write");

        foreach (var client in new[] { user.Client, principal })
        {
            var refused = await client.PostAsJsonAsync("/api/contents", new
            {
                contentType = type, data = new Dictionary<string, object> { ["Title"] = "t", ["Body"] = "b" },
            }, Ct);
            refused.StatusCode.Should().Be(HttpStatusCode.Forbidden, await refused.Content.ReadAsStringAsync(Ct));

            var allowed = await client.PostAsJsonAsync("/api/contents", new
            {
                contentType = type, data = new Dictionary<string, object> { ["Title"] = "t" },
            }, Ct);
            allowed.StatusCode.Should().Be(HttpStatusCode.OK, await allowed.Content.ReadAsStringAsync(Ct));
        }
    }

    [Fact]
    public async Task A_principal_key_is_refused_a_batch_create_outside_its_roles_WritableFields_like_a_user()
    {
        var tenant = await TenantAsync();
        var type = await FieldTypeAsync(tenant);
        var role = await FieldRoleAsync(tenant, type, writable: ["Title"]);
        var (user, principal) = await UserAndPrincipalAsync(tenant, role, "content:read", "content:write");

        foreach (var client in new[] { user.Client, principal })
        {
            var refused = await client.PostAsJsonAsync("/api/contents/batch", new
            {
                steps = new[]
                {
                    new { op = "create", contentType = type, id = Guid.NewGuid(),
                          data = new Dictionary<string, object> { ["Title"] = "t", ["Body"] = "b" } },
                },
            }, Ct);
            refused.StatusCode.Should().Be(HttpStatusCode.Forbidden, await refused.Content.ReadAsStringAsync(Ct));

            var allowed = await client.PostAsJsonAsync("/api/contents/batch", new
            {
                steps = new[]
                {
                    new { op = "create", contentType = type, id = Guid.NewGuid(),
                          data = new Dictionary<string, object> { ["Title"] = "t" } },
                },
            }, Ct);
            allowed.StatusCode.Should().Be(HttpStatusCode.OK, await allowed.Content.ReadAsStringAsync(Ct));
        }
    }

    [Fact]
    public async Task A_principal_key_is_refused_a_push_outside_its_roles_WritableFields_like_a_user()
    {
        var tenant = await TenantAsync();
        var type = await FieldTypeAsync(tenant);
        var slug = $"s-{Guid.NewGuid():N}"[..12];
        await SeedEntryAsync(tenant, type, slug);
        var role = await FieldRoleAsync(tenant, type, writable: ["Title"]);
        var (user, principal) = await UserAndPrincipalAsync(tenant, role, "content:read", "content:write");

        foreach (var client in new[] { user.Client, principal })
        {
            var refused = await client.PostAsJsonAsync($"/api/collections/{type}/push", new
            {
                entries = new[] { new Dictionary<string, object> { ["Slug"] = slug, ["Body"] = "pushed" } },
            }, Ct);
            refused.StatusCode.Should().Be(HttpStatusCode.Forbidden, await refused.Content.ReadAsStringAsync(Ct));

            var allowed = await client.PostAsJsonAsync($"/api/collections/{type}/push", new
            {
                entries = new[] { new Dictionary<string, object> { ["Slug"] = slug, ["Title"] = "pushed" } },
            }, Ct);
            allowed.StatusCode.Should().Be(HttpStatusCode.OK, await allowed.Content.ReadAsStringAsync(Ct));
        }
    }

    private static async Task<List<Guid>> ListedIdsAsync(HttpClient client, string query)
    {
        var list = await GetJsonAsync(client, $"/api/contents?{query}");
        return list.GetProperty("items").EnumerateArray().Select(r => r.GetProperty("id").GetGuid()).ToList();
    }

    [Fact]
    public async Task A_search_by_a_principal_key_does_not_match_a_field_its_roles_do_not_list()
    {
        var tenant = await TenantAsync();
        var type = await FieldTypeAsync(tenant);
        var inBody = $"body{Guid.NewGuid():N}";
        var inTitle = $"title{Guid.NewGuid():N}";
        var id = await SeedEntryAsync(tenant, type, $"s-{Guid.NewGuid():N}"[..12], title: inTitle, body: inBody);
        var full = await FieldRoleAsync(tenant, type);
        var limited = await FieldRoleAsync(tenant, type, readable: ["Title"]);
        var everything = await StewardWithRolesAsync(tenant, full.Id);
        var (user, principal) = await UserAndPrincipalAsync(tenant, limited, "content:read");

        (await ListedIdsAsync(everything.Client, $"contentType={type}&search={inBody}")).Should().Contain(id,
            "the term is in the entry, which is the control");

        foreach (var client in new[] { user.Client, principal })
        {
            (await ListedIdsAsync(client, $"contentType={type}&search={inTitle}")).Should().Contain(id,
                "a field the role lists is searched");
            (await ListedIdsAsync(client, $"contentType={type}&search={inBody}")).Should().NotContain(id);
            (await ListedIdsAsync(client, $"search={inBody}")).Should().NotContain(id);
        }
    }

    private async Task StoredAsync(Guid keyId, Action<ApiKey> check)
    {
        using var scope = _factory.Services.CreateScope();
        var key = await scope.ServiceProvider.GetRequiredService<IQuerySession>().LoadAsync<ApiKey>(keyId, Ct);
        check(key!);
    }
}
