using System.Net;
using System.Text.RegularExpressions;
using FluentAssertions;
using Marten;
using Microsoft.Extensions.DependencyInjection;
using barakoCMS.Models;
using static BarakoCMS.Tests.Features.Screens.ScreenKit;

namespace BarakoCMS.Tests.Features.Screens;

/// <summary>Two tenants, each with its own screens. Nothing one stores is seen, changed or named by the other.</summary>
[Collection("Integration1")]
public class ScreenTenancyTests(IntegrationTestFixture fixture)
{
    private readonly ScreenKit _kit = new(fixture);

    private sealed record Side(string Tenant, ContentTypeDefinition Type, Role Clerk, HttpClient Manager, HttpClient ClerkClient);

    private async Task<Side> SideAsync()
    {
        var tenant = await _kit.TenantAsync();
        var type = await _kit.TypeAsync(tenant);
        var clerk = await _kit.RoleAsync(tenant, [Reads(type.Name)]);
        return new Side(tenant, type, clerk, await _kit.ManagerAsync(tenant), await _kit.ClientAsync(tenant, clerk));
    }

    [Fact]
    public async Task Two_tenants_can_both_own_the_same_slug_and_each_lists_only_its_own()
    {
        var acme = await SideAsync();
        var globex = await SideAsync();
        var till = "till";
        var onlyGlobex = Slug("globex");
        (await SaveAsync(acme.Manager, Screen(till, acme.Type.Name, ["Title"], [acme.Clerk.Name], title: "Acme till"))).StatusCode
            .Should().Be(HttpStatusCode.OK);
        (await SaveAsync(globex.Manager, Screen(till, globex.Type.Name, ["Title"], [globex.Clerk.Name], title: "Globex till"))).StatusCode
            .Should().Be(HttpStatusCode.OK, "a slug is unique per tenant, not across them");
        (await SaveAsync(globex.Manager, Screen(onlyGlobex, globex.Type.Name, ["Title"], [globex.Clerk.Name]))).StatusCode
            .Should().Be(HttpStatusCode.OK);

        var acmeList = await BodyAsync(await acme.ClerkClient.GetAsync("/api/screens", Ct));
        var globexList = await BodyAsync(await globex.ClerkClient.GetAsync("/api/screens", Ct));

        Slugs(acmeList).Should().Equal(till);
        acmeList.GetProperty("items")[0].GetProperty("title").GetString().Should().Be("Acme till");
        acmeList.ToString().Should().NotContain(onlyGlobex).And.NotContain(globex.Type.Name);
        Slugs(globexList).Should().BeEquivalentTo([till, onlyGlobex]);
        var acmeAll = await BodyAsync(await acme.Manager.GetAsync("/api/screens?all=true", Ct));
        Slugs(acmeAll).Should().Equal(till);
    }

    [Fact]
    public async Task Another_tenants_screen_is_a_404_to_get_replace_and_delete_and_is_left_as_it_was()
    {
        var acme = await SideAsync();
        var globex = await SideAsync();
        var slug = Slug("theirs");
        (await SaveAsync(globex.Manager, Screen(slug, globex.Type.Name, ["Title"], [globex.Clerk.Name], title: "Theirs"))).StatusCode
            .Should().Be(HttpStatusCode.OK);
        (await globex.ClerkClient.GetAsync($"/api/screens/{slug}", Ct)).StatusCode.Should().Be(HttpStatusCode.OK, "the control, in its own tenant");

        var read = await acme.ClerkClient.GetAsync($"/api/screens/{slug}", Ct);
        var readByManager = await acme.Manager.GetAsync($"/api/screens/{slug}", Ct);
        var replace = await ReplaceAsync(acme.Manager, slug, Screen(slug, acme.Type.Name, ["Title"], [acme.Clerk.Name], title: "Taken"));
        var delete = await acme.Manager.DeleteAsync($"/api/screens/{slug}", Ct);

        read.StatusCode.Should().Be(HttpStatusCode.NotFound);
        readByManager.StatusCode.Should().Be(HttpStatusCode.NotFound);
        replace.StatusCode.Should().Be(HttpStatusCode.NotFound);
        delete.StatusCode.Should().Be(HttpStatusCode.NotFound);
        var still = await BodyAsync(await globex.ClerkClient.GetAsync($"/api/screens/{slug}", Ct));
        still.GetProperty("title").GetString().Should().Be("Theirs");
    }

    [Fact]
    public async Task A_role_of_another_tenant_is_refused_by_id_and_by_name_and_a_platform_role_is_allowed()
    {
        var acme = await SideAsync();
        var globex = await SideAsync();
        var platform = new Role
        {
            Id = Guid.NewGuid(),
            Name = $"scr-platform-{Guid.NewGuid():n}",
            IsPlatform = true,
            Permissions = [Reads(acme.Type.Name)],
        };
        await using (var session = fixture.Services.GetRequiredService<IDocumentStore>().LightweightSession())
        {
            session.Store(platform);
            await session.SaveChangesAsync(Ct);
        }

        var nobodyId = Guid.NewGuid().ToString();
        const string NobodyName = "No such role anywhere";
        var byId = await SaveAsync(acme.Manager, Screen(Slug("a"), acme.Type.Name, ["Title"], [globex.Clerk.Id.ToString()]));
        var byName = await SaveAsync(acme.Manager, Screen(Slug("b"), acme.Type.Name, ["Title"], [globex.Clerk.Name]));
        var nobodysId = await SaveAsync(acme.Manager, Screen(Slug("n"), acme.Type.Name, ["Title"], [nobodyId]));
        var nobodysName = await SaveAsync(acme.Manager, Screen(Slug("m"), acme.Type.Name, ["Title"], [NobodyName]));
        var shared = await SaveAsync(acme.Manager, Screen(Slug("c"), acme.Type.Name, ["Title"], [platform.Name]));

        foreach (var refused in new[] { byId, byName, nobodysId, nobodysName })
        {
            refused.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        }

        // A role of another tenant is refused exactly as a role that exists nowhere, so the answer does
        // not say whether another tenant has it. The only role text in a refusal is the quoted echo of
        // what the caller sent (cut to 40 characters), so each echo is checked against what was sent and
        // then replaced. The trace id differs on every request, so the detail and the errors are compared.
        static async Task<(string Normalized, string Raw)> ReasonAsync(HttpResponseMessage response, string sent)
        {
            var raw = await response.Content.ReadAsStringAsync(Ct);
            var body = await BodyAsync(response);
            var errors = body.GetProperty("errors").EnumerateArray()
                .Select(e => string.Join(",", e.EnumerateObject().Select(p => p.Name + "=" + p.Value)));
            var text = body.GetProperty("detail").GetString() + "|" + string.Join(";", errors);

            var echoed = Regex.Matches(text, "'([^']*)'").Select(m => m.Groups[1].Value).ToList();
            echoed.Should().NotBeEmpty("the refusal names the role that was sent");
            foreach (var echo in echoed)
            {
                var prefix = echo.EndsWith("...", StringComparison.Ordinal) ? echo[..^3] : echo;
                sent.StartsWith(prefix, StringComparison.Ordinal).Should()
                    .BeTrue($"the echo '{echo}' is the text the caller sent, '{sent}', and nothing else");
            }

            return (Regex.Replace(text, "'[^']*'", "'ROLE'"), raw);
        }

        var foreignId = await ReasonAsync(byId, globex.Clerk.Id.ToString());
        var missingId = await ReasonAsync(nobodysId, nobodyId);
        var foreignName = await ReasonAsync(byName, globex.Clerk.Name);
        var missingName = await ReasonAsync(nobodysName, NobodyName);
        foreignId.Normalized.Should().Be(missingId.Normalized, "a role id of another tenant is refused as an id that exists nowhere");
        foreignName.Normalized.Should().Be(missingName.Normalized, "a role name of another tenant is refused as a name that exists nowhere");
        foreignId.Raw.Should().NotContain(globex.Clerk.Name, "sent by id, the other tenant's role name is not given away");
        foreignName.Raw.Should().NotContain(globex.Clerk.Id.ToString(), "sent by name, the other tenant's role id is not given away");
        shared.StatusCode.Should().Be(HttpStatusCode.OK, await shared.Content.ReadAsStringAsync(Ct));
    }

    [Fact]
    public async Task A_screen_is_stored_in_the_tenant_that_saved_it_and_nowhere_else()
    {
        var acme = await SideAsync();
        var globex = await SideAsync();
        var slug = Slug("mine");
        (await SaveAsync(acme.Manager, Screen(slug, acme.Type.Name, ["Title"], [acme.Clerk.Name]))).StatusCode.Should().Be(HttpStatusCode.OK);

        var inAcme = await _kit.ReadAsync(acme.Tenant, q => q.Query<barakoCMS.Features.Screens.ScreenDefinition>().CountAsync(Ct));
        var inGlobex = await _kit.ReadAsync(globex.Tenant, q => q.Query<barakoCMS.Features.Screens.ScreenDefinition>().CountAsync(Ct));

        inAcme.Should().Be(1);
        inGlobex.Should().Be(0);
    }

    [Fact]
    public async Task The_limit_of_100_is_counted_per_tenant()
    {
        var acme = await SideAsync();
        var globex = await SideAsync();
        var seeded = Enumerable.Range(0, 100).Select(i => new barakoCMS.Features.Screens.ScreenDefinition
        {
            Id = Guid.NewGuid(),
            Slug = $"seed-{i}",
            Title = "Seed",
            Kind = "list",
            ContentType = acme.Type.Name,
            Fields = [new barakoCMS.Features.Screens.ScreenField { Name = "Title" }],
            RoleIds = [acme.Clerk.Id.ToString()],
        }).Cast<object>().ToArray();
        await _kit.StoreAsync(acme.Tenant, seeded);

        var full = await SaveAsync(acme.Manager, Screen(Slug("x"), acme.Type.Name, ["Title"], [acme.Clerk.Name]));
        var other = await SaveAsync(globex.Manager, Screen(Slug("y"), globex.Type.Name, ["Title"], [globex.Clerk.Name]));

        full.StatusCode.Should().Be(HttpStatusCode.Conflict);
        other.StatusCode.Should().Be(HttpStatusCode.OK, "another tenant's screens do not count toward this one's limit");
    }
}
