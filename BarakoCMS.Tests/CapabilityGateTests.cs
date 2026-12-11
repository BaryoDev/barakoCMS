using Microsoft.AspNetCore.Mvc.Testing;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using FastEndpoints;
using FluentAssertions;
using Marten;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace BarakoCMS.Tests;

/// <summary>
/// The capability gate from issue #272: administrative endpoints ask for a capability the caller's
/// roles carry, rather than for a role name baked into C#.
/// </summary>
/// <remarks>
/// The fixture seeds SuperAdmin, Admin, HR and User with no capabilities at all, which is exactly the
/// state an existing deployment upgrades from. So the back-compat theory here runs against a real
/// pre-upgrade database rather than a contrived one.
/// </remarks>
[Collection("Integration2")]
public class CapabilityGateTests
{
    private readonly IntegrationTestFixture _factory;

    public CapabilityGateTests(IntegrationTestFixture factory)
    {
        _factory = factory;
    }

    /// <summary>
    /// The headline of the issue. No code change, no seeded name: a role invented at runtime and
    /// given the capability reaches the endpoint.
    /// </summary>
    [Fact]
    public async Task A_role_created_at_runtime_with_the_capability_reaches_an_administrative_endpoint()
    {
        var (client, _) = await CallerHolding("Auditor", barakoCMS.Models.SystemCapabilities.ManageRoles);

        var response = await client.GetAsync("/api/roles", TestContext.Current.CancellationToken);
        var vocabulary = await client.GetAsync("/api/capabilities", TestContext.Current.CancellationToken);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        vocabulary.StatusCode.Should().Be(HttpStatusCode.OK,
            "whoever can read roles can read what a role can be granted");
    }

    /// <summary>
    /// The other half of #272, and the #166 defect in general form. "Editor" is a name, not a grant.
    /// </summary>
    [Fact]
    public async Task A_role_gains_nothing_from_its_name_alone()
    {
        var (client, _) = await CallerHolding("Editor");

        var roles = await client.GetAsync("/api/roles", TestContext.Current.CancellationToken);
        var tenants = await client.GetAsync("/api/tenants", TestContext.Current.CancellationToken);

        roles.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        tenants.StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    /// <summary>
    /// A capability names one surface. Holding manage_tenants must not open the roles endpoints,
    /// otherwise the gate is a login check wearing a capability's name.
    /// </summary>
    [Fact]
    public async Task A_capability_opens_only_the_surface_it_names()
    {
        var (client, _) = await CallerHolding("Tenant Operator", barakoCMS.Models.SystemCapabilities.ManageTenants);

        var tenants = await client.GetAsync("/api/tenants", TestContext.Current.CancellationToken);
        var roles = await client.GetAsync("/api/roles", TestContext.Current.CancellationToken);
        var vocabulary = await client.GetAsync("/api/capabilities", TestContext.Current.CancellationToken);

        tenants.StatusCode.Should().Be(HttpStatusCode.OK);
        roles.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        vocabulary.StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    /// <summary>
    /// Why this is a per-request lookup and not a claim in the token. The same token, unchanged and
    /// unexpired, stops working the moment the capability is taken off the role.
    /// </summary>
    [Fact]
    public async Task Revoking_a_capability_takes_effect_without_reissuing_the_token()
    {
        var (client, roleId) = await CallerHolding("Revocable Auditor", barakoCMS.Models.SystemCapabilities.ManageRoles);

        var before = await client.GetAsync("/api/roles", TestContext.Current.CancellationToken);
        before.StatusCode.Should().Be(HttpStatusCode.OK);

        var admin = await SuperAdminClient();
        var revoke = await admin.PutAsJsonAsync(
            $"/api/roles/{roleId}",
            new { id = roleId, name = "Revocable Auditor", description = "", permissions = Array.Empty<object>(), systemCapabilities = Array.Empty<string>() },
            TestContext.Current.CancellationToken);
        revoke.StatusCode.Should().Be(HttpStatusCode.OK);

        var after = await client.GetAsync("/api/roles", TestContext.Current.CancellationToken);

        after.StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    /// <summary>
    /// Back compatibility, isolated. This caller's stored user holds no roles at all, so the
    /// capability lookup cannot possibly grant anything; only the role name in the token can. That is
    /// the upgraded deployment whose SuperAdmin document has no capabilities yet.
    /// </summary>
    [Theory]
    [InlineData("SuperAdmin", "/api/roles")]
    [InlineData("SuperAdmin", "/api/capabilities")]
    [InlineData("SuperAdmin", "/api/tenants")]
    [InlineData("Admin", "/api/tenants/members")]
    public async Task A_seeded_role_name_still_opens_the_gate_it_used_to_open(string roleName, string path)
    {
        var client = await CallerWithNoStoredRoles(roleName);

        var response = await client.GetAsync(path, TestContext.Current.CancellationToken);

        response.StatusCode.Should().NotBe(HttpStatusCode.Forbidden,
            "upgrading must not lock out a deployment whose stored roles predate capabilities");
        response.StatusCode.Should().NotBe(HttpStatusCode.Unauthorized);
    }

    /// <summary>
    /// Admin was never in the <c>Roles("SuperAdmin")</c> gate on roles and tenants, and must not
    /// acquire it here. Without this the back-compat fallback above could be written as "any admin
    /// role opens any admin endpoint" and still look green.
    /// </summary>
    [Fact]
    public async Task The_legacy_fallback_only_honours_the_names_the_endpoint_itself_gated_on()
    {
        var client = await CallerWithNoStoredRoles("Admin");

        var response = await client.GetAsync("/api/roles", TestContext.Current.CancellationToken);

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    /// <summary>
    /// The legacy fallback list on a destructive route is pinned, name by name.
    /// </summary>
    /// <remarks>
    /// Every other test of a migrated gate goes through <c>CallerHolding</c>, which mints the token
    /// role as <c>"{name} {guid}"</c> so the fallback cannot be what admits it. That is exactly right
    /// for proving a capability works, and it means the fallback list itself is never read. Adding
    /// "Admin" to the erase gate therefore handed every Admin an irreversible delete on any
    /// deployment running with <c>Auth:LegacyRoleFallback=true</c>, and the whole suite stayed green.
    ///
    /// Erase and rollback are the pair worth pinning: both destructive, and their gates deliberately
    /// differ, so one name would widen one of them. This reads the fallback path specifically, with
    /// the positive control beside it, because "Admin is refused" is also what a route that refuses
    /// everybody looks like.
    ///
    /// A deployment mid-upgrade is told to set the fallback back on, which is what makes this the
    /// live path rather than a historical one.
    /// </remarks>
    [Fact]
    public async Task The_erase_fallback_names_SuperAdmin_alone_and_rollback_names_both()
    {
        var admin = await CallerWithNoStoredRoles("Admin");
        var superAdmin = await CallerWithNoStoredRoles("SuperAdmin");

        var adminErase = await admin.SendAsync(
            Probe("DELETE", $"/api/contents/{Guid.NewGuid()}/erase"), TestContext.Current.CancellationToken);
        adminErase.StatusCode.Should().Be(HttpStatusCode.Forbidden,
            "erase was Roles(\"SuperAdmin\") and must stay that way: the name Admin opening it is the "
          + "widening #443 exists to prevent, and it is irreversible");

        var superAdminErase = await superAdmin.SendAsync(
            Probe("DELETE", $"/api/contents/{Guid.NewGuid()}/erase"), TestContext.Current.CancellationToken);
        superAdminErase.StatusCode.Should().NotBe(HttpStatusCode.Forbidden,
            "the positive control: without it a route that refused everybody would satisfy the "
          + "assertion above");

        // Rollback named both, so Admin passing here is correct and is what says the two routes were
        // not collapsed onto one name.
        var adminRollback = await admin.SendAsync(
            Probe("POST", $"/api/contents/{Guid.NewGuid()}/rollback/{Guid.NewGuid()}"),
            TestContext.Current.CancellationToken);
        adminRollback.StatusCode.Should().NotBe(HttpStatusCode.Forbidden,
            "rollback was Roles(\"SuperAdmin\", \"Admin\"), so the fallback still admits Admin");
    }

    private const string NotAGuid = "not-a-guid";

    /// <summary>
    /// The users routes that were <c>Roles("SuperAdmin")</c> before issue #443 migrated them, and so
    /// are <c>manage_users</c> now. Admin never reached these.
    /// </summary>
    /// <remarks>
    /// Probes use an unparseable id for the same reason <see cref="RoleGateTests"/> does: an allowed
    /// caller is answered 400 by request binding rather than by the handler, which proves the gate
    /// let it through without creating, deleting or resetting anything.
    /// </remarks>
    public static TheoryData<string, string> SuperAdminOnlyUsersRoutes() => new()
    {
        { "GET", "/api/users" },
        { "POST", $"/api/users/{NotAGuid}/password" },
    };

    /// <summary>
    /// The users and user-groups routes that were <c>Roles("SuperAdmin", "Admin")</c>, now
    /// <c>manage_user_membership</c> (the four under <c>/api/users</c>) and
    /// <c>manage_user_groups</c> (the seven under <c>/api/user-groups</c>).
    /// </summary>
    public static TheoryData<string, string> AdminReachableUsersRoutes() => new()
    {
        { "POST", $"/api/users/{NotAGuid}/roles" },
        { "DELETE", $"/api/users/{NotAGuid}/roles/{NotAGuid}" },
        { "POST", $"/api/users/{NotAGuid}/groups" },
        { "DELETE", $"/api/users/{NotAGuid}/groups/{NotAGuid}" },
        { "GET", "/api/user-groups" },
        { "POST", "/api/user-groups" },
        { "GET", $"/api/user-groups/{NotAGuid}" },
        { "PUT", $"/api/user-groups/{NotAGuid}" },
        { "DELETE", $"/api/user-groups/{NotAGuid}" },
        { "POST", $"/api/user-groups/{NotAGuid}/users" },
        { "DELETE", $"/api/user-groups/{NotAGuid}/users/{NotAGuid}" },
    };

    [Fact]
    public async Task A_role_created_at_runtime_with_manage_users_lists_the_accounts()
    {
        var (client, _) = await CallerHolding("Account Auditor", barakoCMS.Models.SystemCapabilities.ManageUsers);

        var response = await client.GetAsync("/api/users", TestContext.Current.CancellationToken);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    /// <summary>
    /// The split issue #443 warned about. Assigning roles and groups was Admin-reachable while the
    /// user list and the password reset were SuperAdmin only, so they are two capabilities, and
    /// holding the wide one must not open the narrow one.
    /// </summary>
    [Fact]
    public async Task Manage_user_membership_does_not_open_the_user_list_or_the_password_reset()
    {
        var (client, _) = await CallerHolding("Membership Clerk", barakoCMS.Models.SystemCapabilities.ManageUserMembership);

        var assign = await client.SendAsync(Probe("POST", $"/api/users/{NotAGuid}/roles"), TestContext.Current.CancellationToken);
        var list = await client.GetAsync("/api/users", TestContext.Current.CancellationToken);
        var reset = await client.SendAsync(Probe("POST", $"/api/users/{NotAGuid}/password"), TestContext.Current.CancellationToken);

        assign.StatusCode.Should().NotBe(HttpStatusCode.Forbidden, "manage_user_membership is what this route asks for");
        assign.StatusCode.Should().NotBe(HttpStatusCode.NotFound);
        list.StatusCode.Should().Be(HttpStatusCode.Forbidden, "listing accounts was SuperAdmin only and is manage_users, a separate capability");
        reset.StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task Manage_user_groups_opens_the_groups_surface_and_nothing_else()
    {
        var (client, _) = await CallerHolding("Group Steward", barakoCMS.Models.SystemCapabilities.ManageUserGroups);

        var groups = await client.GetAsync("/api/user-groups", TestContext.Current.CancellationToken);
        var users = await client.GetAsync("/api/users", TestContext.Current.CancellationToken);
        var assign = await client.SendAsync(Probe("POST", $"/api/users/{NotAGuid}/roles"), TestContext.Current.CancellationToken);

        groups.StatusCode.Should().Be(HttpStatusCode.OK);
        users.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        assign.StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task Manage_api_keys_opens_the_api_key_surface_and_nothing_else()
    {
        var (client, _) = await CallerHolding("Key Steward", barakoCMS.Models.SystemCapabilities.ManageApiKeys);

        var keys = await client.GetAsync("/api/api-keys", TestContext.Current.CancellationToken);
        var audit = await client.GetAsync("/api/audit", TestContext.Current.CancellationToken);
        var users = await client.GetAsync("/api/users", TestContext.Current.CancellationToken);

        keys.StatusCode.Should().Be(HttpStatusCode.OK);
        audit.StatusCode.Should().Be(HttpStatusCode.Forbidden,
            "the audit log is view_audit_log, a separate capability, even though both were the same role pair");
        users.StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    /// <summary>
    /// The audit log is its own capability, and it is read-only.
    /// </summary>
    /// <remarks>
    /// Both areas gated on the same <c>Roles("SuperAdmin", "Admin")</c> pair, so one name would have
    /// covered them and the seeded roles would not have noticed. They are split because a runtime
    /// role that should read the audit trail without being able to mint credentials is the ordinary
    /// case for an auditor, and one name makes that unexpressible.
    /// </remarks>
    [Fact]
    public async Task View_audit_log_opens_the_audit_log_and_not_the_keys()
    {
        var (client, _) = await CallerHolding("Compliance Reader", barakoCMS.Models.SystemCapabilities.ViewAuditLog);

        var audit = await client.GetAsync("/api/audit", TestContext.Current.CancellationToken);
        var keys = await client.GetAsync("/api/api-keys", TestContext.Current.CancellationToken);
        var mint = await client.SendAsync(Probe("POST", "/api/api-keys"), TestContext.Current.CancellationToken);

        audit.StatusCode.Should().Be(HttpStatusCode.OK);
        keys.StatusCode.Should().Be(HttpStatusCode.Forbidden,
            "an auditor reads the trail; issuing credentials is a different grant");
        mint.StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    /// <summary>
    /// Settings splits into two capabilities, and this is the half an Admin already had.
    /// </summary>
    /// <remarks>
    /// It stops at the email write. That gate was <c>Roles("SuperAdmin")</c> where the rest of
    /// settings was <c>Roles("SuperAdmin", "Admin")</c>, so a single <c>manage_settings</c> would
    /// have handed every Admin the ability to change where the deployment's mail comes from, which
    /// redirects every password reset and every verification token in it.
    /// </remarks>
    [Fact]
    public async Task Manage_settings_opens_the_settings_list_and_stops_at_the_email_write()
    {
        var (client, _) = await CallerHolding("Settings Clerk", barakoCMS.Models.SystemCapabilities.ManageSettings);

        var settings = await client.GetAsync("/api/settings", TestContext.Current.CancellationToken);
        var emailSummary = await client.GetAsync("/api/settings/email", TestContext.Current.CancellationToken);
        var emailWrite = await client.SendAsync(Probe("PUT", "/api/settings/email"), TestContext.Current.CancellationToken);
        var emailTest = await client.SendAsync(Probe("POST", "/api/settings/email/test"), TestContext.Current.CancellationToken);

        settings.StatusCode.Should().Be(HttpStatusCode.OK);
        emailSummary.StatusCode.Should().Be(HttpStatusCode.OK,
            "the summary reports whether a key is set, not what it is, and Admin already read it");
        emailWrite.StatusCode.Should().Be(HttpStatusCode.Forbidden,
            "changing the sending identity is manage_email_settings, which this role does not hold");
        emailTest.StatusCode.Should().Be(HttpStatusCode.Forbidden,
            "and so is sending real mail through the configured provider");
    }

    /// <summary>
    /// The other half, which no seeded role but SuperAdmin holds.
    /// </summary>
    [Fact]
    public async Task Manage_email_settings_opens_the_email_write_and_not_the_rest_of_settings()
    {
        var (client, _) = await CallerHolding(
            "Mail Operator", barakoCMS.Models.SystemCapabilities.ManageEmailSettings);

        var emailWrite = await client.SendAsync(Probe("PUT", "/api/settings/email"), TestContext.Current.CancellationToken);
        var settings = await client.GetAsync("/api/settings", TestContext.Current.CancellationToken);

        // Exactly 400, not "anything but 403". Probe sends invalid JSON, so an authorized caller
        // gets a binding failure and nothing else: asserting NotBe(Forbidden) would also pass on a
        // 401 from a broken token and on a 500, which is the shape of a gate test that cannot fail.
        emailWrite.StatusCode.Should().Be(HttpStatusCode.BadRequest,
            "the capability is what this endpoint asks for, so the gate is passed and the malformed "
          + "body is the only thing left to refuse");
        settings.StatusCode.Should().Be(HttpStatusCode.Forbidden,
            "the two are separate grants in both directions, or splitting them bought nothing");
    }

    /// <summary>
    /// Admin's defaults include manage_settings and deliberately not manage_email_settings.
    /// </summary>
    /// <remarks>
    /// Asserted through the gate rather than through the constant, because the constant agreeing
    /// with itself is not evidence. This is the grant a compromised Admin account does not get.
    /// </remarks>
    [Fact]
    public async Task Admin_defaults_reach_settings_but_not_the_email_write()
    {
        var client = await AdminDefaultsClient();

        var settings = await client.GetAsync("/api/settings", TestContext.Current.CancellationToken);
        var emailWrite = await client.SendAsync(Probe("PUT", "/api/settings/email"), TestContext.Current.CancellationToken);

        settings.StatusCode.Should().Be(HttpStatusCode.OK, "Admin could already read the settings list");
        emailWrite.StatusCode.Should().Be(HttpStatusCode.Forbidden,
            "Admin was never in that gate, and the migration does not widen it");
    }

    /// <summary>
    /// Designing a schema and deciding what an anonymous caller can read are two grants.
    /// </summary>
    /// <remarks>
    /// Both were <c>Roles("SuperAdmin", "Admin")</c>, so one name would have covered them and no
    /// seeded role would have noticed. Split for the reason API keys and the audit log are: a role
    /// that models content without also choosing what leaves the building is an ordinary thing to
    /// want, and one name makes it unexpressible.
    /// </remarks>
    [Fact]
    public async Task Manage_content_types_stops_at_the_disclosure_decisions()
    {
        var (client, _) = await CallerHolding(
            "Schema Author", barakoCMS.Models.SystemCapabilities.ManageContentTypes);

        var list = await client.GetAsync("/api/content-types", TestContext.Current.CancellationToken);
        var publicDelivery = await client.SendAsync(
            Probe("PUT", "/api/content-types/nosuchtype/public-delivery"), TestContext.Current.CancellationToken);
        var sensitivity = await client.SendAsync(
            Probe("PUT", "/api/content-types/nosuchtype/fields/Title/sensitivity"), TestContext.Current.CancellationToken);
        var seoFields = await client.SendAsync(
            Probe("POST", "/api/content-types/nosuchtype/seo-fields"), TestContext.Current.CancellationToken);
        var blueprints = await client.GetAsync("/api/content-types/blueprints", TestContext.Current.CancellationToken);
        var applyBlueprint = await client.SendAsync(
            Probe("POST", "/api/content-types/blueprints/nosuchblueprint"), TestContext.Current.CancellationToken);

        list.StatusCode.Should().Be(HttpStatusCode.OK);
        blueprints.StatusCode.Should().Be(HttpStatusCode.OK, "reading what a blueprint creates is reading schema");
        applyBlueprint.StatusCode.Should().BeOneOf(
            [HttpStatusCode.BadRequest, HttpStatusCode.NotFound],
            "applying a blueprint is creating types, so the gate is passed and only the missing name is left to refuse");
        seoFields.StatusCode.Should().BeOneOf(
            [HttpStatusCode.BadRequest, HttpStatusCode.NotFound],
            "adding the SEO field set is schema modelling, so the gate is passed and only the body "
          + "and the missing type are left to refuse");
        publicDelivery.StatusCode.Should().Be(HttpStatusCode.Forbidden,
            "turning anonymous delivery on is manage_public_delivery");
        sensitivity.StatusCode.Should().Be(HttpStatusCode.Forbidden,
            "and so is deciding which fields are scrubbed on the way out");
    }

    /// <summary>The other half, and it does not carry the schema surface with it.</summary>
    [Fact]
    public async Task Manage_public_delivery_opens_the_disclosure_decisions_and_not_the_schema()
    {
        var (client, _) = await CallerHolding(
            "Disclosure Officer", barakoCMS.Models.SystemCapabilities.ManagePublicDelivery);

        var publicDelivery = await client.SendAsync(
            Probe("PUT", "/api/content-types/nosuchtype/public-delivery"), TestContext.Current.CancellationToken);
        var create = await client.SendAsync(
            Probe("POST", "/api/content-types"), TestContext.Current.CancellationToken);
        var list = await client.GetAsync("/api/content-types", TestContext.Current.CancellationToken);
        var seoFields = await client.SendAsync(
            Probe("POST", "/api/content-types/nosuchtype/seo-fields"), TestContext.Current.CancellationToken);
        var blueprints = await client.GetAsync("/api/content-types/blueprints", TestContext.Current.CancellationToken);
        var applyBlueprint = await client.SendAsync(
            Probe("POST", "/api/content-types/blueprints/nosuchblueprint"), TestContext.Current.CancellationToken);

        // Not "anything but 403", which also passes on a 401 or a 500. Probe sends invalid JSON and
        // the type does not exist, so an authorized caller gets one of those two refusals and never
        // a 403.
        publicDelivery.StatusCode.Should().BeOneOf(
            [HttpStatusCode.BadRequest, HttpStatusCode.NotFound],
            "the capability is what the endpoint asks for, so the gate is passed and only the body "
          + "and the missing type are left to refuse");
        create.StatusCode.Should().Be(HttpStatusCode.Forbidden, "creating a type is a different grant");
        list.StatusCode.Should().Be(HttpStatusCode.Forbidden, "so is reading the schemas");
        seoFields.StatusCode.Should().Be(HttpStatusCode.Forbidden, "and so is adding fields to one");
        blueprints.StatusCode.Should().Be(HttpStatusCode.Forbidden, "and so is reading the blueprints");
        applyBlueprint.StatusCode.Should().Be(HttpStatusCode.Forbidden, "and so is applying one");
    }

    /// <summary>
    /// Admin reached all five content-type routes before this migration and still does.
    /// </summary>
    /// <remarks>
    /// The split is about what a runtime role can be given, not about narrowing a seeded one. A
    /// migration that quietly took something away from Admin would be a breaking change with no
    /// signature change to show for it.
    /// </remarks>
    [Fact]
    public async Task Admin_defaults_still_reach_every_content_type_route()
    {
        var client = await AdminDefaultsClient();

        var list = await client.GetAsync("/api/content-types", TestContext.Current.CancellationToken);
        var publicDelivery = await client.SendAsync(
            Probe("PUT", "/api/content-types/nosuchtype/public-delivery"), TestContext.Current.CancellationToken);
        var sensitivity = await client.SendAsync(
            Probe("PUT", "/api/content-types/nosuchtype/fields/Title/sensitivity"), TestContext.Current.CancellationToken);
        var rebuild = await client.SendAsync(
            Probe("POST", "/api/content-types/nosuchtype/rebuild"), TestContext.Current.CancellationToken);
        var seoFields = await client.SendAsync(
            Probe("POST", "/api/content-types/nosuchtype/seo-fields"), TestContext.Current.CancellationToken);
        var blueprints = await client.GetAsync("/api/content-types/blueprints", TestContext.Current.CancellationToken);
        var applyBlueprint = await client.SendAsync(
            Probe("POST", "/api/content-types/blueprints/nosuchblueprint"), TestContext.Current.CancellationToken);
        var modules = await client.GetAsync("/api/modules", TestContext.Current.CancellationToken);

        list.StatusCode.Should().Be(HttpStatusCode.OK);
        modules.StatusCode.Should().Be(HttpStatusCode.OK, "GET /api/modules was Roles(\"SuperAdmin\", \"Admin\") and view_modules is in Admin's defaults");
        blueprints.StatusCode.Should().Be(HttpStatusCode.OK, "blueprints are gated on manage_content_types, which Admin holds");
        applyBlueprint.StatusCode.Should().BeOneOf([HttpStatusCode.BadRequest, HttpStatusCode.NotFound],
            "through the gate, and the unknown name is what is refused");
        // Named refusals rather than "not 403": a 401 or a 500 would satisfy the loose form and
        // prove nothing about Admin still reaching these three.
        var reached = new[] { HttpStatusCode.BadRequest, HttpStatusCode.NotFound };
        publicDelivery.StatusCode.Should().BeOneOf(reached);
        sensitivity.StatusCode.Should().BeOneOf(reached);
        rebuild.StatusCode.Should().BeOneOf(reached);
        seoFields.StatusCode.Should().BeOneOf(reached);
    }

    /// <summary>
    /// The last core route to move. <c>view_modules</c> opens the module list and nothing else, and
    /// a role name with nothing stored behind it opens nothing.
    /// </summary>
    [Fact]
    public async Task View_modules_opens_the_module_list_and_nothing_else()
    {
        var (client, _) = await CallerHolding(
            "Module Reader", barakoCMS.Models.SystemCapabilities.ViewModules);
        // A name the seeder never creates, so nothing is stored under it to resolve. "Admin" would
        // reach it, because the seeded Admin role holds view_modules by default.
        var nameOnly = await CallerWithNoStoredRoles("Modules Team");

        var modules = await client.GetAsync("/api/modules", TestContext.Current.CancellationToken);
        var contentTypes = await client.GetAsync("/api/content-types", TestContext.Current.CancellationToken);
        var byName = await nameOnly.GetAsync("/api/modules", TestContext.Current.CancellationToken);

        modules.StatusCode.Should().Be(HttpStatusCode.OK);
        contentTypes.StatusCode.Should().Be(HttpStatusCode.Forbidden, "reading the module list is not modelling content");
        byName.StatusCode.Should().Be(HttpStatusCode.Forbidden,
            "the name opens nothing on its own now that the gate asks for a capability");
    }

    /// <summary>
    /// The invariant of issue #443, asserted through the gate rather than through the constants. A
    /// role holding exactly what the seeder gives Admin, under a name the legacy fallback does not
    /// recognise, reaches every users route Admin reached before.
    /// </summary>
    [Theory]
    [MemberData(nameof(AdminReachableUsersRoutes))]
    public async Task Admins_backfilled_defaults_reach_what_Admin_already_reached(string verb, string path)
    {
        var client = await AdminDefaultsClient();

        var response = await client.SendAsync(Probe(verb, path), TestContext.Current.CancellationToken);

        response.StatusCode.Should().NotBe(HttpStatusCode.Forbidden,
            "Admin reached this route under Roles(\"SuperAdmin\", \"Admin\") and its defaults must keep that");
        response.StatusCode.Should().NotBe(HttpStatusCode.Unauthorized);
        response.StatusCode.Should().NotBe(HttpStatusCode.NotFound);
    }

    /// <summary>
    /// The other half of the same invariant, and the failure #443 names: handing Admin
    /// <c>manage_users</c> would give every Admin the user list, which it never had.
    /// </summary>
    [Theory]
    [MemberData(nameof(SuperAdminOnlyUsersRoutes))]
    public async Task Admins_backfilled_defaults_do_not_reach_the_SuperAdmin_only_users_routes(string verb, string path)
    {
        var client = await AdminDefaultsClient();

        var response = await client.SendAsync(Probe(verb, path), TestContext.Current.CancellationToken);

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden,
            "Admin was never in the Roles(\"SuperAdmin\") gate on this route and must not acquire it from its defaults");
    }

    /// <summary>
    /// Back compatibility for the migrated users routes, on a caller whose stored user holds no
    /// roles so only the name in the token can open a gate. SuperAdmin was in every one of these
    /// gates; Admin only in the wide ones.
    /// </summary>
    [Theory]
    [MemberData(nameof(SuperAdminOnlyUsersRoutes))]
    [MemberData(nameof(AdminReachableUsersRoutes))]
    public async Task The_SuperAdmin_name_still_opens_every_migrated_users_gate(string verb, string path)
    {
        var client = await LegacyClient("SuperAdmin");

        var response = await client.SendAsync(Probe(verb, path), TestContext.Current.CancellationToken);

        response.StatusCode.Should().NotBe(HttpStatusCode.Forbidden,
            "upgrading must not lock out a deployment whose stored roles predate capabilities");
        response.StatusCode.Should().NotBe(HttpStatusCode.Unauthorized);
        response.StatusCode.Should().NotBe(HttpStatusCode.NotFound);
    }

    [Theory]
    [MemberData(nameof(AdminReachableUsersRoutes))]
    public async Task The_Admin_name_still_opens_the_users_gates_it_used_to_open(string verb, string path)
    {
        var client = await LegacyClient("Admin");

        var response = await client.SendAsync(Probe(verb, path), TestContext.Current.CancellationToken);

        response.StatusCode.Should().NotBe(HttpStatusCode.Forbidden,
            "upgrading must not lock out a deployment whose stored roles predate capabilities");
        response.StatusCode.Should().NotBe(HttpStatusCode.Unauthorized);
        response.StatusCode.Should().NotBe(HttpStatusCode.NotFound);
    }

    [Theory]
    [MemberData(nameof(SuperAdminOnlyUsersRoutes))]
    public async Task The_Admin_name_alone_still_does_not_reach_the_SuperAdmin_only_users_routes(string verb, string path)
    {
        var client = await LegacyClient("Admin");

        var response = await client.SendAsync(Probe(verb, path), TestContext.Current.CancellationToken);

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    /// <summary>Uppercase, so a slug check refuses it before any lookup happens.</summary>
    /// <remarks>
    /// The same trick <see cref="RoleGateTests"/> uses, and load bearing here for the same reason: an
    /// authorized caller is answered 400 by the endpoint's own check, which proves the gate let it
    /// through. A well formed slug would answer 404, and a 404 is also what a removed route looks
    /// like.
    /// </remarks>
    private const string NotASlug = "NOT_A_SLUG";

    /// <summary>
    /// The monitoring routes are one capability, and it is read-only. The cluster route is the
    /// Kubernetes module's and is held to it in <c>KubernetesStatusEndpointTests</c>.
    /// </summary>
    /// <remarks>
    /// They are not folded into <see cref="barakoCMS.Models.SystemCapabilities.ManageSettings"/>:
    /// they disclose infrastructure detail a settings screen never shows, and the gate they replaced
    /// was its own.
    /// </remarks>
    [Fact]
    public async Task View_monitoring_opens_the_monitoring_surface_and_nothing_else()
    {
        var (client, _) = await CallerHolding(
            "Dashboard Watcher", barakoCMS.Models.SystemCapabilities.ViewMonitoring);

        var health = await client.GetAsync("/api/monitoring/health", TestContext.Current.CancellationToken);
        var metrics = await client.GetAsync("/api/monitoring/metrics", TestContext.Current.CancellationToken);
        var settings = await client.GetAsync("/api/settings", TestContext.Current.CancellationToken);

        health.StatusCode.Should().Be(HttpStatusCode.OK);
        metrics.StatusCode.Should().Be(HttpStatusCode.OK);
        settings.StatusCode.Should().Be(HttpStatusCode.Forbidden,
            "watching the dashboard is not reading or writing the settings");
    }

    /// <summary>
    /// Redirects are one capability, import included.
    /// </summary>
    /// <remarks>
    /// The import writes exactly what the single create writes, only more of it, so a role allowed
    /// to add one redirect and not fifty would be a rate limit dressed up as an authorisation
    /// decision.
    /// </remarks>
    [Fact]
    public async Task Manage_redirects_covers_the_import_and_opens_nothing_else()
    {
        var (client, _) = await CallerHolding(
            "Redirect Editor", barakoCMS.Models.SystemCapabilities.ManageRedirects);

        var list = await client.GetAsync("/api/redirects", TestContext.Current.CancellationToken);
        var import = await client.SendAsync(Probe("POST", "/api/redirects/import"), TestContext.Current.CancellationToken);
        var queries = await client.GetAsync("/api/queries", TestContext.Current.CancellationToken);

        list.StatusCode.Should().Be(HttpStatusCode.OK);
        // Exactly 400, not "anything but 403": Probe sends invalid JSON, so passing the gate leaves
        // the malformed body as the only thing left to refuse. NotBe(Forbidden) would also pass on a
        // 401 and on a 500.
        import.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        queries.StatusCode.Should().Be(HttpStatusCode.Forbidden,
            "a neighbouring editorial surface is a separate grant");
    }

    /// <summary>
    /// Queries are one capability, preview included, which is the split deliberately not taken.
    /// </summary>
    /// <remarks>
    /// The preview reads content rows and does not consult the per-role content permissions, so it
    /// is a real disclosure. It stays with authoring because whoever can save a definition can point
    /// one at any content type and attach it to a request, which sends those same rows to a third
    /// party. Showing them to the author instead is strictly less, and withholding the preview would
    /// leave production as the only way to learn what a query selects.
    /// </remarks>
    [Fact]
    public async Task Manage_queries_covers_the_preview_and_opens_nothing_else()
    {
        var (client, _) = await CallerHolding(
            "Query Author", barakoCMS.Models.SystemCapabilities.ManageQueries);

        var list = await client.GetAsync("/api/queries", TestContext.Current.CancellationToken);
        var preview = await client.SendAsync(
            Probe("POST", $"/api/queries/{NotASlug}/preview"), TestContext.Current.CancellationToken);
        var requests = await client.GetAsync("/api/requests", TestContext.Current.CancellationToken);

        list.StatusCode.Should().Be(HttpStatusCode.OK);
        preview.StatusCode.Should().Be(HttpStatusCode.BadRequest,
            "the capability is what the endpoint asks for, so the gate is passed and the slug check "
          + "is what refuses it");
        requests.StatusCode.Should().Be(HttpStatusCode.Forbidden,
            "the request definitions that consume a query are a separate grant");
    }

    /// <summary>
    /// Request definitions are one capability, dry run included.
    /// </summary>
    /// <remarks>
    /// Unlike the query preview there is nothing to weigh: a request definition holds no credential
    /// by construction, because the connector holds those and the sender attaches them after the
    /// message is composed.
    /// </remarks>
    [Fact]
    public async Task Manage_requests_covers_the_dry_run_and_not_the_connector_it_names()
    {
        var (client, _) = await CallerHolding(
            "Integration Author", barakoCMS.Models.SystemCapabilities.ManageRequests);

        var list = await client.GetAsync("/api/requests", TestContext.Current.CancellationToken);
        var dryRun = await client.SendAsync(
            Probe("POST", $"/api/requests/{NotASlug}/dry-run/{Guid.NewGuid()}"), TestContext.Current.CancellationToken);
        var connectors = await client.GetAsync("/api/connectors", TestContext.Current.CancellationToken);
        var deleted = await client.GetAsync("/api/requests?deleted=true", TestContext.Current.CancellationToken);
        var restore = await client.SendAsync(
            Probe("POST", $"/api/requests/{NotASlug}/restore"), TestContext.Current.CancellationToken);
        var erase = await client.SendAsync(
            Probe("DELETE", $"/api/requests/{NotASlug}/erase"), TestContext.Current.CancellationToken);

        list.StatusCode.Should().Be(HttpStatusCode.OK);
        deleted.StatusCode.Should().Be(HttpStatusCode.OK, "the capability that deletes a request also lists the deleted ones");
        restore.StatusCode.Should().Be(HttpStatusCode.BadRequest, "the gate is passed and the slug check is what refuses it");
        erase.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        dryRun.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        connectors.StatusCode.Should().Be(HttpStatusCode.Forbidden,
            "composing a call is not reading the credentials it will be sent with");
    }

    /// <summary>
    /// Reading a connector and writing one are two capabilities, and this is the read half.
    /// </summary>
    /// <remarks>
    /// Both halves gated on the same role pair, so one name would have covered them and no seeded
    /// role would have noticed. They are split because a connector is the only document in core
    /// holding somebody else's credentials: the reads return the configuration and the secret key
    /// names, the writes take secret values, and the probe spends them against the configured base
    /// URL. Answering "where does the invoicing connector point" should not carry the grant that can
    /// repoint it.
    /// </remarks>
    [Fact]
    public async Task View_connectors_reads_the_configuration_and_stops_at_every_write()
    {
        var (client, _) = await CallerHolding(
            "Integration Auditor", barakoCMS.Models.SystemCapabilities.ViewConnectors);

        var list = await client.GetAsync("/api/connectors", TestContext.Current.CancellationToken);
        var one = await client.SendAsync(
            Probe("GET", $"/api/connectors/{NotASlug}"), TestContext.Current.CancellationToken);
        var create = await client.SendAsync(Probe("POST", "/api/connectors"), TestContext.Current.CancellationToken);
        var update = await client.SendAsync(
            Probe("PUT", $"/api/connectors/{NotASlug}"), TestContext.Current.CancellationToken);
        var remove = await client.SendAsync(
            Probe("DELETE", $"/api/connectors/{NotASlug}"), TestContext.Current.CancellationToken);
        var probe = await client.SendAsync(
            Probe("POST", $"/api/connectors/{NotASlug}/test"), TestContext.Current.CancellationToken);
        var deleted = await client.GetAsync("/api/connectors?deleted=true", TestContext.Current.CancellationToken);
        var restore = await client.SendAsync(
            Probe("POST", $"/api/connectors/{NotASlug}/restore"), TestContext.Current.CancellationToken);
        var erase = await client.SendAsync(
            Probe("DELETE", $"/api/connectors/{NotASlug}/erase"), TestContext.Current.CancellationToken);

        list.StatusCode.Should().Be(HttpStatusCode.OK);
        deleted.StatusCode.Should().Be(HttpStatusCode.Forbidden, "the deleted list names the secrets a connector kept, so it needs the delete capability");
        restore.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        erase.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        one.StatusCode.Should().Be(HttpStatusCode.BadRequest, "reading one connector is the same grant");
        create.StatusCode.Should().Be(HttpStatusCode.Forbidden, "writing a credential is manage_connectors");
        update.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        remove.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        probe.StatusCode.Should().Be(HttpStatusCode.Forbidden,
            "the probe sends the stored credential to the configured base URL, so it is a write");
    }

    /// <summary>
    /// The config routes are one capability, and it opens nothing else: a document's sections are
    /// each gated again on their own capability, which ConfigEngineTests covers.
    /// </summary>
    [Fact]
    public async Task Manage_config_opens_the_config_routes_and_nothing_else()
    {
        var (client, _) = await CallerHolding("Config Steward", barakoCMS.Models.SystemCapabilities.ManageConfig);

        var export = await client.GetAsync("/api/config/export", TestContext.Current.CancellationToken);
        var plan = await client.SendAsync(Probe("POST", "/api/config/plan"), TestContext.Current.CancellationToken);
        var apply = await client.SendAsync(Probe("POST", "/api/config/apply"), TestContext.Current.CancellationToken);
        var test = await client.SendAsync(Probe("POST", "/api/config/test"), TestContext.Current.CancellationToken);
        var packages = await client.GetAsync("/api/config/packages", TestContext.Current.CancellationToken);
        var packagePlan = await client.SendAsync(Probe("POST", "/api/config/packages/plan"), TestContext.Current.CancellationToken);
        var packageInstall = await client.SendAsync(Probe("POST", "/api/config/packages/install"), TestContext.Current.CancellationToken);
        var packageRemove = await client.SendAsync(Probe("DELETE", "/api/config/packages"), TestContext.Current.CancellationToken);
        var types = await client.GetAsync("/api/content-types", TestContext.Current.CancellationToken);
        var roles = await client.GetAsync("/api/roles", TestContext.Current.CancellationToken);

        export.StatusCode.Should().Be(HttpStatusCode.OK);
        plan.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        apply.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        test.StatusCode.Should().Be(HttpStatusCode.BadRequest, "the test route is manage_config at the gate, and its document is checked before anything else");
        packages.StatusCode.Should().Be(HttpStatusCode.OK, "the solution package routes are manage_config too");
        packagePlan.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        packageInstall.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        packageRemove.StatusCode.Should().Be(HttpStatusCode.NoContent);
        types.StatusCode.Should().Be(HttpStatusCode.Forbidden, "the schema routes are manage_content_types");
        roles.StatusCode.Should().Be(HttpStatusCode.Forbidden, "and the role routes manage_roles");
    }

    /// <summary>The other half, and it does not carry the read surface with it.</summary>
    [Fact]
    public async Task Manage_connectors_opens_the_writes_and_not_the_list()
    {
        var (client, _) = await CallerHolding(
            "Integration Operator", barakoCMS.Models.SystemCapabilities.ManageConnectors);

        var create = await client.SendAsync(Probe("POST", "/api/connectors"), TestContext.Current.CancellationToken);
        var probe = await client.SendAsync(
            Probe("POST", $"/api/connectors/{NotASlug}/test"), TestContext.Current.CancellationToken);
        var list = await client.GetAsync("/api/connectors", TestContext.Current.CancellationToken);

        create.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        probe.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        list.StatusCode.Should().Be(HttpStatusCode.Forbidden,
            "the two are separate grants in both directions, or splitting them bought nothing");
    }

    /// <summary>
    /// Authoring a workflow is one capability, and the dry run is part of it.
    /// </summary>
    /// <remarks>
    /// The dry run executes nothing: it resolves the templates and reports what each action would
    /// have done. Splitting it out would leave whoever wrote the workflow with running it in
    /// production as the only way to see what it does, which is the opposite of what the endpoint is
    /// for.
    /// </remarks>
    [Fact]
    public async Task Manage_workflows_covers_authoring_and_the_dry_run_and_not_the_runs()
    {
        var (client, _) = await CallerHolding(
            "Workflow Author", barakoCMS.Models.SystemCapabilities.ManageWorkflows);

        var list = await client.GetAsync("/api/workflows", TestContext.Current.CancellationToken);
        var actions = await client.GetAsync("/api/workflows/actions", TestContext.Current.CancellationToken);
        var validate = await client.SendAsync(
            Probe("POST", "/api/workflows/validate"), TestContext.Current.CancellationToken);
        var dryRun = await client.SendAsync(
            Probe("POST", "/api/workflows/dry-run"), TestContext.Current.CancellationToken);
        var runs = await client.GetAsync("/api/workflow-runs", TestContext.Current.CancellationToken);
        var retry = await client.SendAsync(
            Probe("POST", $"/api/workflow-runs/{NotAGuid}/actions/0/retry"), TestContext.Current.CancellationToken);
        var update = await client.SendAsync(
            Probe("PUT", $"/api/workflows/{NotAGuid}"), TestContext.Current.CancellationToken);
        var enabled = await client.SendAsync(
            Probe("PUT", $"/api/workflows/{NotAGuid}/enabled"), TestContext.Current.CancellationToken);
        var delete = await client.SendAsync(
            Probe("DELETE", $"/api/workflows/{NotAGuid}"), TestContext.Current.CancellationToken);
        var cancel = await client.SendAsync(
            Probe("POST", $"/api/workflow-runs/{NotAGuid}/cancel"), TestContext.Current.CancellationToken);

        list.StatusCode.Should().Be(HttpStatusCode.OK);
        actions.StatusCode.Should().Be(HttpStatusCode.OK);
        validate.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        dryRun.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        update.StatusCode.Should().Be(HttpStatusCode.BadRequest, "rewriting a workflow is authoring it");
        enabled.StatusCode.Should().Be(HttpStatusCode.BadRequest, "switching a workflow off is part of managing it");
        delete.StatusCode.Should().Be(HttpStatusCode.BadRequest, "and so is deleting it");
        cancel.StatusCode.Should().Be(HttpStatusCode.BadRequest,
            "stopping a run is the same power as stopping its workflow, so it needs no grant of its own");
        runs.StatusCode.Should().Be(HttpStatusCode.Forbidden,
            "what a workflow did when it ran is view_workflow_runs");
        retry.StatusCode.Should().Be(HttpStatusCode.Forbidden,
            "and making an action happen again is retry_workflow_actions");
    }

    /// <summary>
    /// Reading runs carries the debug log and stops at the retry.
    /// </summary>
    /// <remarks>
    /// <c>GET /api/workflows/{id}/debug</c> returns the execution log of what already ran, which is
    /// the run list seen from the other end, so it reads with the runs rather than with authoring.
    /// </remarks>
    [Fact]
    public async Task View_workflow_runs_reads_the_runs_and_the_debug_log_and_cannot_retry()
    {
        var (client, _) = await CallerHolding(
            "Run Watcher", barakoCMS.Models.SystemCapabilities.ViewWorkflowRuns);

        var runs = await client.GetAsync("/api/workflow-runs", TestContext.Current.CancellationToken);
        var debug = await client.GetAsync(
            $"/api/workflows/{Guid.NewGuid()}/debug", TestContext.Current.CancellationToken);
        var retry = await client.SendAsync(
            Probe("POST", $"/api/workflow-runs/{NotAGuid}/actions/0/retry"), TestContext.Current.CancellationToken);
        var author = await client.SendAsync(Probe("POST", "/api/workflows"), TestContext.Current.CancellationToken);

        runs.StatusCode.Should().Be(HttpStatusCode.OK);
        debug.StatusCode.Should().Be(HttpStatusCode.OK,
            "an unknown workflow has an empty history, which is still an answer this caller may read");
        retry.StatusCode.Should().Be(HttpStatusCode.Forbidden,
            "'did the notification go out' needs the run list and nothing else");
        author.StatusCode.Should().Be(HttpStatusCode.Forbidden, "authoring is a separate grant");
    }

    /// <summary>The other half: retrying is a write, and it does not carry the run list.</summary>
    /// <remarks>
    /// The runner picks the attempt up and the action happens for real, so this is the grant a
    /// support role reading runs must not also hold.
    /// </remarks>
    [Fact]
    public async Task Retry_workflow_actions_opens_the_retry_and_not_the_run_list()
    {
        var (client, _) = await CallerHolding(
            "Run Retrier", barakoCMS.Models.SystemCapabilities.RetryWorkflowActions);

        var retry = await client.SendAsync(
            Probe("POST", $"/api/workflow-runs/{NotAGuid}/actions/0/retry"), TestContext.Current.CancellationToken);
        var runs = await client.GetAsync("/api/workflow-runs", TestContext.Current.CancellationToken);
        var debug = await client.GetAsync(
            $"/api/workflows/{Guid.NewGuid()}/debug", TestContext.Current.CancellationToken);
        var cancel = await client.SendAsync(
            Probe("POST", $"/api/workflow-runs/{NotAGuid}/cancel"), TestContext.Current.CancellationToken);

        cancel.StatusCode.Should().Be(HttpStatusCode.Forbidden,
            "making an action happen again and stopping a run are different grants");
        retry.StatusCode.Should().Be(HttpStatusCode.BadRequest,
            "the capability is what this route asks for, so the unparseable run id is what refuses it");
        runs.StatusCode.Should().Be(HttpStatusCode.Forbidden,
            "separate grants in both directions, or splitting them bought nothing");
        debug.StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    /// <summary>
    /// The two destructive content routes are two capabilities, because their gates differ.
    /// </summary>
    /// <remarks>
    /// Rollback was <c>Roles("SuperAdmin", "Admin")</c> and the erasure was
    /// <c>Roles("SuperAdmin")</c>. One name would have to pick one of those, and picking the wider
    /// one hands every Admin an irreversible delete.
    /// </remarks>
    [Fact]
    public async Task Rollback_content_does_not_open_the_erasure()
    {
        var (client, _) = await CallerHolding(
            "Version Restorer", barakoCMS.Models.SystemCapabilities.RollbackContent);

        var rollback = await client.SendAsync(
            Probe("POST", $"/api/contents/{NotAGuid}/rollback/{NotAGuid}"), TestContext.Current.CancellationToken);
        var erase = await client.SendAsync(
            Probe("DELETE", $"/api/contents/{Guid.NewGuid()}/erase"), TestContext.Current.CancellationToken);

        rollback.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        erase.StatusCode.Should().Be(HttpStatusCode.Forbidden,
            "a rollback writes a new version; the erasure destroys the history and is its own grant");
    }

    /// <summary>The other direction, on a real content id so the erasure is the only thing refused.</summary>
    [Fact]
    public async Task Erase_content_opens_the_erasure_and_not_the_rollback()
    {
        var (client, _) = await CallerHolding(
            "Erasure Officer", barakoCMS.Models.SystemCapabilities.EraseContent);

        var erase = await client.SendAsync(
            Probe("DELETE", $"/api/contents/{Guid.NewGuid()}/erase"), TestContext.Current.CancellationToken);
        var rollback = await client.SendAsync(
            Probe("POST", $"/api/contents/{NotAGuid}/rollback/{NotAGuid}"), TestContext.Current.CancellationToken);

        erase.StatusCode.Should().Be(HttpStatusCode.NotFound,
            "the gate is passed and the content does not exist, which only the endpoint can answer");
        rollback.StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    /// <summary>
    /// Every route migrated in the last pass of #443, with the exact answer Admin's defaults get.
    /// </summary>
    /// <remarks>
    /// Exact statuses rather than <c>NotBe(Forbidden)</c>, which also passes on a 401 from a broken
    /// token and on a 500. Ids and slugs are deliberately unparseable, so a caller through the gate
    /// is answered by binding or by the endpoint's own check and nothing is created or deleted.
    /// </remarks>
    /// <summary>
    /// Every route this migration moved, with the status an Admin holding the defaults should get.
    /// </summary>
    /// <remarks>
    /// One array rather than a TheoryData literal, so the coverage test below can read the same
    /// source the theory runs on. Two routes were missing from the earlier literal and nothing said
    /// so, which is what a hand-kept list does by construction: it answers "did we miss one" with
    /// "no".
    /// </remarks>
    private static readonly (string Verb, string Path, HttpStatusCode Expected)[] MigratedRoutes =
    [
        ("GET", "/api/monitoring/health", HttpStatusCode.OK),
        ("GET", "/api/monitoring/metrics", HttpStatusCode.OK),
        ("GET", "/api/redirects", HttpStatusCode.OK),
        ("POST", "/api/redirects", HttpStatusCode.BadRequest),
        ("DELETE", $"/api/redirects/{NotAGuid}", HttpStatusCode.BadRequest),
        ("POST", "/api/redirects/import", HttpStatusCode.BadRequest),
        ("GET", "/api/queries", HttpStatusCode.OK),
        ("POST", "/api/queries", HttpStatusCode.BadRequest),
        ("GET", $"/api/queries/{NotASlug}", HttpStatusCode.BadRequest),
        ("DELETE", $"/api/queries/{NotASlug}", HttpStatusCode.BadRequest),
        ("POST", $"/api/queries/{NotASlug}/preview", HttpStatusCode.BadRequest),
        ("POST", $"/api/queries/{NotASlug}/run", HttpStatusCode.BadRequest),
        ("POST", $"/api/queries/{NotASlug}/restore", HttpStatusCode.BadRequest),
        ("DELETE", $"/api/queries/{NotASlug}/erase", HttpStatusCode.BadRequest),
        ("GET", "/api/requests", HttpStatusCode.OK),
        ("POST", "/api/requests", HttpStatusCode.BadRequest),
        ("GET", $"/api/requests/{NotASlug}", HttpStatusCode.BadRequest),
        ("DELETE", $"/api/requests/{NotASlug}", HttpStatusCode.BadRequest),
        ("POST", $"/api/requests/{NotASlug}/restore", HttpStatusCode.BadRequest),
        ("DELETE", $"/api/requests/{NotASlug}/erase", HttpStatusCode.BadRequest),
        ("POST", $"/api/requests/{NotASlug}/dry-run/{NotAGuid}", HttpStatusCode.BadRequest),
        ("GET", "/api/connectors", HttpStatusCode.OK),
        ("POST", "/api/connectors", HttpStatusCode.BadRequest),
        ("GET", $"/api/connectors/{NotASlug}", HttpStatusCode.BadRequest),
        ("PUT", $"/api/connectors/{NotASlug}", HttpStatusCode.BadRequest),
        ("DELETE", $"/api/connectors/{NotASlug}", HttpStatusCode.BadRequest),
        ("POST", $"/api/connectors/{NotASlug}/test", HttpStatusCode.BadRequest),
        ("POST", $"/api/connectors/{NotASlug}/restore", HttpStatusCode.BadRequest),
        ("DELETE", $"/api/connectors/{NotASlug}/erase", HttpStatusCode.BadRequest),
        ("GET", "/api/workflows", HttpStatusCode.OK),
        ("POST", "/api/workflows", HttpStatusCode.BadRequest),
        ("GET", "/api/workflows/actions", HttpStatusCode.OK),
        ("POST", "/api/workflows/validate", HttpStatusCode.BadRequest),
        ("POST", "/api/workflows/dry-run", HttpStatusCode.BadRequest),
        ("POST", $"/api/email-templates/{NotASlug}/preview", HttpStatusCode.BadRequest),
        ("GET", "/api/workflows/variables", HttpStatusCode.OK),
        ("GET", "/api/workflows/health", HttpStatusCode.OK),
        ("GET", $"/api/workflows/{NotAGuid}/debug", HttpStatusCode.BadRequest),
        ("PUT", $"/api/workflows/{NotAGuid}", HttpStatusCode.BadRequest),
        ("PUT", $"/api/workflows/{NotAGuid}/enabled", HttpStatusCode.BadRequest),
        ("DELETE", $"/api/workflows/{NotAGuid}", HttpStatusCode.BadRequest),
        ("GET", "/api/workflow-runs", HttpStatusCode.OK),
        ("GET", "/api/webhook-deliveries", HttpStatusCode.OK),
        ("GET", "/api/connector-deliveries", HttpStatusCode.OK),
        ("GET", $"/api/workflow-runs/{NotAGuid}", HttpStatusCode.BadRequest),
        ("GET", $"/api/contents/{NotAGuid}/runs", HttpStatusCode.BadRequest),
        ("POST", $"/api/workflow-runs/{NotAGuid}/actions/0/retry", HttpStatusCode.BadRequest),
        ("POST", $"/api/workflows/{NotAGuid}/run", HttpStatusCode.BadRequest),
        ("POST", $"/api/workflow-runs/{NotAGuid}/cancel", HttpStatusCode.BadRequest),
        ("POST", $"/api/workflow-runs/{NotAGuid}/abandon", HttpStatusCode.BadRequest),
        ("POST", $"/api/contents/{NotAGuid}/rollback/{NotAGuid}", HttpStatusCode.BadRequest),
        ("GET", "/api/config/export", HttpStatusCode.OK),
        ("POST", "/api/config/plan", HttpStatusCode.BadRequest),
        ("POST", "/api/config/apply", HttpStatusCode.BadRequest),
        ("POST", "/api/config/test", HttpStatusCode.BadRequest),
        ("GET", "/api/config/packages", HttpStatusCode.OK),
        ("POST", "/api/config/packages/plan", HttpStatusCode.BadRequest),
        ("POST", "/api/config/packages/install", HttpStatusCode.BadRequest),
        ("DELETE", "/api/config/packages", HttpStatusCode.NoContent),
    ];

    public static TheoryData<string, string, HttpStatusCode> RoutesMigratedLast()
    {
        var data = new TheoryData<string, string, HttpStatusCode>();
        foreach (var (verb, path, expected) in MigratedRoutes) data.Add(verb, path, expected);
        return data;
    }

    /// <summary>
    /// The list above covers every migrated route, so a new one cannot be added untested.
    /// </summary>
    /// <remarks>
    /// Two routes were missing from it and nothing said so, which is the failure a hand-kept list has
    /// by construction: it answers "did we miss one" with "no". Read off the running host instead,
    /// with the exclusions named rather than implied.
    ///
    /// Erase is excluded because Admin deliberately cannot reach it, which is the whole point of that
    /// gate. The two routes still on role names are excluded because they are not migrated yet.
    /// </remarks>
    [Fact]
    public void Every_migrated_route_is_in_the_list_above()
    {
        var core = typeof(Program).Assembly;

        // Scoped to the capabilities this migration introduced. The areas migrated earlier have
        // their own coverage, and pulling them in here would make this a second, worse copy of it.
        var mine = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            barakoCMS.Models.SystemCapabilities.ViewMonitoring,
            barakoCMS.Models.SystemCapabilities.ManageRedirects,
            barakoCMS.Models.SystemCapabilities.ManageQueries,
            barakoCMS.Models.SystemCapabilities.ManageRequests,
            barakoCMS.Models.SystemCapabilities.ViewConnectors,
            barakoCMS.Models.SystemCapabilities.ManageConnectors,
            barakoCMS.Models.SystemCapabilities.ManageWorkflows,
            barakoCMS.Models.SystemCapabilities.ViewWorkflowRuns,
            barakoCMS.Models.SystemCapabilities.RetryWorkflowActions,
            barakoCMS.Models.SystemCapabilities.RunWorkflows,
            barakoCMS.Models.SystemCapabilities.RollbackContent,
            barakoCMS.Models.SystemCapabilities.EraseContent,
            barakoCMS.Models.SystemCapabilities.ManageConfig,
        };

        var withCapability = _factory.Services.GetServices<EndpointDataSource>()
            .SelectMany(source => source.Endpoints)
            .Where(endpoint => endpoint.Metadata.OfType<FastEndpoints.EndpointDefinition>()
                .FirstOrDefault()?.EndpointType.Assembly == core)
            .Where(endpoint => endpoint.Metadata
                .GetMetadata<barakoCMS.Infrastructure.Auth.RequiredCapability>() is { } required
                     && mine.Contains(required.Capability))
            // Keyed on verb and path together. Comparing paths alone would let a new capability
            // gated method on an existing path pass with no row of its own, which is the same
            // "checks less than it claims" shape this test exists to close.
            .SelectMany(endpoint => (endpoint.Metadata.GetMetadata<HttpMethodMetadata>()?.HttpMethods
                                         ?? (IReadOnlyList<string>)["GET"])
                .Select(method => (Method: method, Route: (endpoint as RouteEndpoint)?.RoutePattern.RawText)))
            .Where(row => row.Route is not null)
            .Select(row => RouteKey(row.Method, row.Route!))
            .Distinct()
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        withCapability.Should().NotBeEmpty(
            "core endpoints declare capabilities, so reading none means this stopped looking");

        // Admin cannot reach erase, so it has no row in a list about what Admin still reaches.
        withCapability.Remove(RouteKey("DELETE", "/api/contents/{id}/erase"));

        // TheoryData rows are not indexable, so read the paths from the same source the theory does.
        var listed = MigratedRoutes
            .Select(row => RouteKey(row.Verb, row.Path))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        withCapability.Should().BeSubsetOf(listed,
            "a migrated route with no row here is a gate nobody checks Admin can still pass");
    }

    /// <summary>Verb plus path, with parameter names and sample values reduced to the same shape.</summary>
    private static string RouteKey(string method, string path) =>
        method.ToUpperInvariant() + " " + NormaliseRouteParameters("/" + path.TrimStart('/'));

    /// <summary>Route templates carry names; the theory rows carry values. Compare shapes.</summary>
    private static string NormaliseRouteParameters(string route) =>
        System.Text.RegularExpressions.Regex.Replace(
            System.Text.RegularExpressions.Regex.Replace(route, @"\{[^}]+\}", "*"),
            @"/(" + NotAGuid + "|" + NotASlug + @"|[0-9]+)(?=/|$)", "/*");

    [Theory]
    [MemberData(nameof(RoutesMigratedLast))]
    public async Task Admins_defaults_still_reach_every_route_migrated_last(
        string verb, string path, HttpStatusCode expected)
    {
        var client = await AdminDefaultsClient();

        var response = await client.SendAsync(Probe(verb, path), TestContext.Current.CancellationToken);

        response.StatusCode.Should().Be(expected,
            "Admin was named in every gate these replaced, so its defaults must keep the access");
    }

    /// <summary>
    /// The one route in this pass Admin must not pick up, and the reason the erasure has its own name.
    /// </summary>
    [Fact]
    public async Task Admins_defaults_do_not_reach_the_content_erasure()
    {
        var client = await AdminDefaultsClient();

        var response = await client.SendAsync(
            Probe("DELETE", $"/api/contents/{Guid.NewGuid()}/erase"), TestContext.Current.CancellationToken);

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden,
            "DELETE /api/contents/{id}/erase was Roles(\"SuperAdmin\") and Admin must not acquire it "
          + "from its defaults");
    }

    [Theory]
    [MemberData(nameof(RoutesMigratedLast))]
    public async Task The_SuperAdmin_name_still_opens_every_gate_migrated_last(
        string verb, string path, HttpStatusCode expected)
    {
        var client = await LegacyClient("SuperAdmin");

        var response = await client.SendAsync(Probe(verb, path), TestContext.Current.CancellationToken);

        response.StatusCode.Should().Be(expected,
            "upgrading must not lock out a deployment whose stored roles predate capabilities");
    }

    [Theory]
    [MemberData(nameof(RoutesMigratedLast))]
    public async Task The_Admin_name_still_opens_every_gate_migrated_last(
        string verb, string path, HttpStatusCode expected)
    {
        var client = await LegacyClient("Admin");

        var response = await client.SendAsync(Probe(verb, path), TestContext.Current.CancellationToken);

        response.StatusCode.Should().Be(expected);
    }

    /// <summary>
    /// Structural, in the spirit of <see cref="RoleGateTests"/>: a capability a core endpoint asks
    /// for must be one the vocabulary declares, so a typo cannot ship as an endpoint nobody can reach.
    /// </summary>
    [Fact]
    public void Every_capability_a_core_endpoint_requires_is_one_the_vocabulary_declares()
    {
        var core = typeof(Program).Assembly;

        var required = _factory.Services.GetServices<EndpointDataSource>()
            .SelectMany(source => source.Endpoints)
            .Where(endpoint => endpoint.Metadata.OfType<EndpointDefinition>()
                .FirstOrDefault()?.EndpointType.Assembly == core)
            .Select(endpoint => endpoint.Metadata.GetMetadata<barakoCMS.Infrastructure.Auth.RequiredCapability>())
            .Where(metadata => metadata is not null)
            .Select(metadata => metadata!.Capability)
            .Distinct()
            .OrderBy(capability => capability, StringComparer.Ordinal)
            .ToList();

        required.Should().NotBeEmpty(
            "core endpoints declare capability gates, so reading none means this test stopped looking");
        required.Should().OnlyContain(capability => barakoCMS.Models.SystemCapabilities.IsKnown(capability));
    }

    /// <summary>
    /// The Files module's one capability opens the media library routes as well as the upload, and
    /// a role name the seeder never made opens none of them.
    /// </summary>
    /// <remarks>
    /// One grant rather than a read/write split: whoever can upload can already publish a file
    /// anonymously on the deployment's domain, and listing, describing or editing one is the same
    /// editorial surface. Deleting is not: it destroys something the caller could not already see
    /// through those routes, so it also needs to be the uploader or an admin, on top of this gate.
    /// This test proves the random-id probes above the capability gate; it does not prove a holder
    /// may delete a stranger's upload, which <c>FilesEndpointTests</c> covers instead. The module
    /// declares the name, so this is the only place a runtime role holding it is presented to the
    /// gate.
    /// </remarks>
    [Fact]
    public async Task Upload_files_opens_the_media_library_and_a_name_alone_does_not()
    {
        var (client, _) = await CallerHolding("Media Editor", BarakoCMS.Files.FileCapabilities.UploadFiles);

        var list = await client.GetAsync("/api/files", TestContext.Current.CancellationToken);
        var meta = await client.GetAsync($"/api/files/{Guid.NewGuid()}/meta", TestContext.Current.CancellationToken);
        var usage = await client.GetAsync($"/api/files/{Guid.NewGuid()}/usage", TestContext.Current.CancellationToken);
        var update = await client.SendAsync(
            Probe("PATCH", $"/api/files/{Guid.NewGuid()}"), TestContext.Current.CancellationToken);
        var remove = await client.SendAsync(
            Probe("DELETE", $"/api/files/{Guid.NewGuid()}"), TestContext.Current.CancellationToken);

        list.StatusCode.Should().Be(HttpStatusCode.OK);
        meta.StatusCode.Should().Be(HttpStatusCode.NotFound, "the gate is passed and the id is what refuses it");
        usage.StatusCode.Should().Be(HttpStatusCode.NotFound);
        update.StatusCode.Should().Be(HttpStatusCode.BadRequest, "the gate is passed and the invalid body is what refuses it");
        remove.StatusCode.Should().Be(HttpStatusCode.NotFound);

        var (named, _) = await CallerHolding("Media Team");

        var namedList = await named.GetAsync("/api/files", TestContext.Current.CancellationToken);
        var namedRemove = await named.SendAsync(
            Probe("DELETE", $"/api/files/{Guid.NewGuid()}"), TestContext.Current.CancellationToken);

        namedList.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        namedRemove.StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    private static HttpRequestMessage Probe(string verb, string path)
    {
        var request = new HttpRequestMessage(new HttpMethod(verb), path);

        if (verb is "POST" or "PUT" or "PATCH")
        {
            // Deliberately not valid JSON, as in RoleGateTests: the gate refuses before a binding
            // failure is answered, and an allowed caller then gets a 400 that mutates nothing.
            request.Content = new StringContent("{", Encoding.UTF8, "application/json");
        }

        return request;
    }

    // One caller of each kind for the whole class rather than one per theory row. The database is
    // shared with every other test in the collection, and a few dozen throwaway users would sit at
    // the top of GET /api/users, where other tests read the first row.
    private static readonly Lock SharedCallers = new();
    private static Task<HttpClient>? _adminDefaults;
    private static Task<HttpClient>? _legacySuperAdmin;
    private static Task<HttpClient>? _legacyAdmin;

    /// <summary>
    /// A caller whose one role holds exactly <c>SystemCapabilities.DefaultsFor("Admin")</c> under a
    /// name the legacy fallback does not honour, so what it reaches is decided by the defaults alone.
    /// </summary>
    private Task<HttpClient> AdminDefaultsClient()
    {
        lock (SharedCallers)
        {
            return _adminDefaults ??= AdminDefaultsCallerAsync();
        }
    }

    private async Task<HttpClient> AdminDefaultsCallerAsync()
    {
        var (client, _) = await CallerHolding(
            "Admin Defaults", barakoCMS.Models.SystemCapabilities.DefaultsFor("Admin").ToArray());
        return client;
    }

    private Task<HttpClient> LegacyClient(string tokenRoleName)
    {
        lock (SharedCallers)
        {
            return tokenRoleName == "SuperAdmin"
                ? _legacySuperAdmin ??= CallerWithNoStoredRoles(tokenRoleName)
                : _legacyAdmin ??= CallerWithNoStoredRoles(tokenRoleName);
        }
    }

    /// <summary>
    /// A caller holding the seeded SuperAdmin role for real, so it is served by the capability path
    /// and not by the legacy name fallback. The revocation test uses it to make the change under
    /// test, and would otherwise be asserting two mechanisms at once.
    /// </summary>
    private async Task<HttpClient> SuperAdminClient()
    {
        using var scope = _factory.Services.CreateScope();
        var session = scope.ServiceProvider.GetRequiredService<IDocumentSession>();

        var userId = Guid.NewGuid();
        session.Store(new barakoCMS.Models.User
        {
            Id = userId,
            Username = $"cap-super-{userId}",
            Email = $"cap-super-{userId}@example.com",
            RoleIds = [barakoCMS.Models.SystemRoles.SuperAdminRoleId],
        });
        await session.SaveChangesAsync(TestContext.Current.CancellationToken);

        var client = _factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue(
            "Bearer", _factory.CreateToken(roles: ["SuperAdmin"], userId: userId.ToString()));
        return client;
    }

    /// <summary>
    /// A signed-in caller whose one role is created here with the given capabilities. The role name
    /// is made unique per run: the fixture database is shared and role names are unique.
    /// </summary>
    private async Task<(HttpClient Client, Guid RoleId)> CallerHolding(string roleName, params string[] capabilities)
    {
        var unique = $"{roleName} {Guid.NewGuid():N}";

        using var scope = _factory.Services.CreateScope();
        var session = scope.ServiceProvider.GetRequiredService<IDocumentSession>();

        var role = new barakoCMS.Models.Role
        {
            Id = Guid.NewGuid(),
            Name = unique,
            SystemCapabilities = capabilities.ToList(),
        };
        session.Store(role);

        var userId = Guid.NewGuid();
        session.Store(new barakoCMS.Models.User
        {
            Id = userId,
            Username = $"cap-{userId}",
            Email = $"cap-{userId}@example.com",
            RoleIds = [role.Id],
        });
        await session.SaveChangesAsync(TestContext.Current.CancellationToken);

        var client = _factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue(
            "Bearer", _factory.CreateToken(roles: [unique], userId: userId.ToString()));
        return (client, role.Id);
    }

    /// <summary>
    /// A caller whose token carries a role name but whose stored user holds no roles, so the
    /// capability lookup has nothing to resolve and only the legacy name can open a gate.
    /// </summary>
    /// <summary>
    /// With nobody setting it, a role name opens nothing.
    /// </summary>
    /// <remarks>
    /// The mirror of <see cref="A_seeded_role_name_still_opens_the_gate_it_used_to_open"/>, and the
    /// case that makes the 4.0 default real rather than assumed. Same caller, same routes, the only
    /// difference being which host answers: this one says nothing about
    /// <c>Auth:LegacyRoleFallback</c> and therefore gets the default.
    ///
    /// Without it the flip is a default nothing exercises: every other test in this file either
    /// holds a capability or asks for the fallback explicitly, so putting the old default back
    /// leaves the whole suite green.
    /// </remarks>
    [Theory]
    [InlineData("SuperAdmin", "/api/roles")]
    [InlineData("SuperAdmin", "/api/capabilities")]
    [InlineData("SuperAdmin", "/api/tenants")]
    [InlineData("Admin", "/api/tenants/members")]
    public async Task Unset_the_role_name_opens_nothing(string roleName, string path)
    {
        var client = await CallerWithNoStoredRoles(roleName, LegacyFallback.Unset);

        var response = await client.GetAsync(path, TestContext.Current.CancellationToken);

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden,
            "the name is all this caller has, and from 4.0 a name grants nothing unless a deployment "
          + "asks for the fallback");
    }

    /// <summary>
    /// The describe document leaves a part out with the gate's own check, fallback included. Same
    /// kind of caller on both hosts: a token naming SuperAdmin and a stored user holding no roles.
    /// </summary>
    /// <remarks>
    /// Red if the endpoint asks the permission resolver directly: this caller holds no capability,
    /// so with the fallback on it would get three nulls where the three listing endpoints serve it.
    /// </remarks>
    [Fact]
    public async Task The_describe_document_follows_the_legacy_fallback_the_way_the_listing_gates_do()
    {
        string[] parts = ["capabilities", "workflowActions", "modules"];

        var on = await DescribeDocumentAsync(await CallerWithNoStoredRoles("SuperAdmin"));
        foreach (var part in parts)
        {
            on.GetProperty(part).ValueKind.Should().Be(System.Text.Json.JsonValueKind.Array,
                "{0} is listed by an endpoint whose gate names SuperAdmin, and the fallback is on", part);
        }

        on.GetProperty("capabilities").GetArrayLength().Should().BeGreaterThan(0);
        on.GetProperty("workflowActions").GetArrayLength().Should().BeGreaterThan(0);

        var unset = await DescribeDocumentAsync(await CallerWithNoStoredRoles("SuperAdmin", LegacyFallback.Unset));
        foreach (var part in parts)
        {
            unset.GetProperty(part).ValueKind.Should().Be(System.Text.Json.JsonValueKind.Null,
                "{0} is not shown on a role name alone unless the deployment asks for the fallback", part);
        }

        unset.GetProperty("fieldTypes").GetArrayLength().Should().BeGreaterThan(0,
            "the caller is signed in, which is all the field types ask for");
    }

    /// <summary>
    /// The audit list returns a role entry's or a key entry's detail by the gate of the route that
    /// owns the data, fallback included. Same kind of caller on both hosts: a token naming Admin
    /// and a stored user holding no roles.
    /// </summary>
    /// <remarks>
    /// With the fallback on, Admin opens the audit list and the key list, and not the role list,
    /// whose gate names SuperAdmin alone. So the key entry comes back whole and the role entry
    /// with its name only. The entries are stored under actions of their own, so the two queries
    /// return these and nothing another test wrote.
    ///
    /// Red if the list asks the permission resolver directly: this caller holds no capability,
    /// so the key entry would lose its scopes where <c>GET /api/api-keys</c> serves the same caller.
    /// </remarks>
    [Fact]
    public async Task The_audit_list_shows_entry_detail_by_the_owning_routes_gate_with_the_legacy_fallback_on()
    {
        var keyAction = $"apikey.probe{Guid.NewGuid():N}";
        var roleAction = $"role.probe{Guid.NewGuid():N}";

        using (var scope = _factory.Services.CreateScope())
        {
            var session = scope.ServiceProvider.GetRequiredService<IDocumentSession>();
            session.Store(new barakoCMS.Models.AuditEvent
            {
                TenantSlug = barakoCMS.Models.Tenant.DefaultSlug,
                Action = keyAction,
                CreatedAt = DateTime.UtcNow,
                Metadata = new Dictionary<string, object> { ["name"] = "probe", ["scopes"] = new List<string> { "content:read" } },
            });
            session.Store(new barakoCMS.Models.AuditEvent
            {
                TenantSlug = barakoCMS.Models.Tenant.DefaultSlug,
                Action = roleAction,
                CreatedAt = DateTime.UtcNow,
                Metadata = new Dictionary<string, object> { ["name"] = "probe", ["capabilities"] = new List<string> { "manage_tenants" } },
            });
            await session.SaveChangesAsync(TestContext.Current.CancellationToken);
        }

        var client = await CallerWithNoStoredRoles("Admin");

        (await client.GetAsync("/api/api-keys", TestContext.Current.CancellationToken)).StatusCode
            .Should().Be(HttpStatusCode.OK, "the fallback is on and the key list's gate names Admin");
        (await client.GetAsync("/api/roles", TestContext.Current.CancellationToken)).StatusCode
            .Should().Be(HttpStatusCode.Forbidden, "the role list's gate names SuperAdmin alone");

        var key = await AuditMetadataKeysAsync(client, keyAction);
        key.Should().HaveCount(2);
        key.Should().BeEquivalentTo(new[] { "name", "scopes" });

        var role = await AuditMetadataKeysAsync(client, roleAction);
        role.Should().HaveCount(1);
        role.Should().BeEquivalentTo(new[] { "name" });
    }

    /// <summary>The metadata keys of the one entry stored under <paramref name="action"/>.</summary>
    private static async Task<List<string>> AuditMetadataKeysAsync(HttpClient client, string action)
    {
        var response = await client.GetAsync($"/api/audit?action={action}", TestContext.Current.CancellationToken);
        var body = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        response.StatusCode.Should().Be(HttpStatusCode.OK, body);

        using var parsed = System.Text.Json.JsonDocument.Parse(body);
        var items = parsed.RootElement.GetProperty("items");
        items.GetArrayLength().Should().Be(1, "the action is this test's own");
        return items[0].GetProperty("metadata").EnumerateObject().Select(p => p.Name).ToList();
    }

    private static async Task<System.Text.Json.JsonElement> DescribeDocumentAsync(HttpClient client)
    {
        var response = await client.GetAsync("/api/meta/describe", TestContext.Current.CancellationToken);
        var body = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        response.StatusCode.Should().Be(HttpStatusCode.OK, body);

        using var parsed = System.Text.Json.JsonDocument.Parse(body);
        return parsed.RootElement.Clone();
    }

    private enum LegacyFallback
    {
        /// <summary>Nobody set it, so the caller gets whatever 4.0 defaults to.</summary>
        Unset,

        /// <summary>A deployment that asked for the shim, mid-upgrade.</summary>
        On,
    }

    /// <summary>
    /// A caller on a host with the legacy fallback deliberately turned on.
    /// </summary>
    /// <remarks>
    /// The fallback defaults to off from 4.0, so a test of the fallback has to ask for it. These
    /// cases exist to prove an upgrading deployment is not locked out while its stored roles have no
    /// capabilities yet, which is a real thing the shim does and worth keeping tested. Relying on
    /// the default instead would mean the tests of the shim quietly became tests of nothing on the
    /// day the default changed.
    ///
    /// The stored user holds no roles at all, so the capability lookup cannot grant anything and
    /// only the role name in the token can.
    /// </remarks>
    private async Task<HttpClient> CallerWithNoStoredRoles(
        string tokenRoleName, LegacyFallback fallback = LegacyFallback.On)
    {
        using var scope = _factory.Services.CreateScope();
        var session = scope.ServiceProvider.GetRequiredService<IDocumentSession>();

        var userId = Guid.NewGuid();
        session.Store(new barakoCMS.Models.User
        {
            Id = userId,
            Username = $"legacy-{userId}",
            Email = $"legacy-{userId}@example.com",
            RoleIds = [],
        });
        await session.SaveChangesAsync(TestContext.Current.CancellationToken);

        var client = (fallback == LegacyFallback.On ? LegacyFallbackHost() : _factory).CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue(
            "Bearer", _factory.CreateToken(roles: [tokenRoleName], userId: userId.ToString()));
        return client;
    }

    private static readonly Lock LegacyHostGate = new();
    private static WebApplicationFactory<Program>? _legacyHost;

    /// <summary>One derived host for every legacy case, since each build costs a server.</summary>
    private WebApplicationFactory<Program> LegacyFallbackHost()
    {
        lock (LegacyHostGate)
        {
            return _legacyHost ??= _factory.WithSetting(
                barakoCMS.Infrastructure.Auth.CapabilityGateProcessor.LegacyRoleFallbackKey, "true");
        }
    }
}
