using System.Net;
using BarakoCMS.Tests.Features.Screens;
using barakoCMS.Core;
using barakoCMS.Core.Interfaces;
using barakoCMS.Features.Config;
using barakoCMS.Features.Screens;
using barakoCMS.Models;
using FluentAssertions;
using Marten;
using Microsoft.Extensions.DependencyInjection;
using static BarakoCMS.Tests.Features.Config.ConfigCallers;
using static BarakoCMS.Tests.Features.Config.Screens.ScreenConfigKit;

namespace BarakoCMS.Tests.Features.Config.Screens;

/// <summary>
/// A content type name that matches two stored types differing only by case, neither spelled exactly, is a guess,
/// and the checks refuse it with one sentence whether the save route, the plan route or the provider asks (#1202).
/// Only data from before the name index ignores case can hold two such types.
/// </summary>
[Collection("Integration2")]
public class ScreenConfigAmbiguousTypeTests(IntegrationTestFixture fixture)
{
    private readonly ScreenConfigKit _kit = new(fixture);

    private static ContentTypeDefinition TypeNamed(string name) => new()
    {
        Id = Guid.NewGuid(), Name = name, DisplayName = name,
        Fields = [new FieldDefinition { Name = "Title", DisplayName = "Title", Type = "string" }],
    };

    [Fact]
    public async Task A_type_name_that_matches_two_stored_types_is_refused_with_one_sentence_by_the_route_the_plan_and_the_provider()
    {
        var w = await _kit.WorldAsync();
        var lower = $"amb{Guid.NewGuid():N}"[..12];
        var asked = char.ToUpperInvariant(lower[0]) + lower[1..];
        var store = fixture.Services.GetRequiredService<IDocumentStore>();
        await using var legacy = await LegacyNameIndex.DropAsync(store, async () =>
        {
            await using var cleanup = store.LightweightSession(w.Tenant);
            cleanup.DeleteWhere<ContentTypeDefinition>(d => d.Name.ToLower() == lower);
            await cleanup.SaveChangesAsync(CancellationToken.None);
        }, Ct);
        await _kit.Callers.StoreInTenantAsync(w.Tenant, TypeNamed(lower.ToUpperInvariant()), TypeNamed(lower));
        var slug = ScreenKit.Slug("amb");
        var screen = Body(asked, ["Title"], [w.Clerk.Name]);
        var sentence = new AmbiguousContentTypeException(asked).Message;

        var route = await ScreenKit.SaveAsync(w.Admin, ForRoute(slug, screen));
        var routeBody = await ScreenKit.BodyAsync(route);
        var (planned, plan) = await PlanAsync(w.Admin, new { version = 1, screens = new Dictionary<string, object> { [slug] = screen } });
        using var scope = _kit.ScopeFor(w.Tenant);
        var provider = scope.ServiceProvider.GetServices<IConfigProvider>().OfType<ScreenConfigProvider>().Single();
        var direct = await provider.PlanAsync(
            new Dictionary<string, System.Text.Json.JsonElement> { [slug] = Json(screen) }, ConfigCaller.ForUser(await _kit.PersonAsync(w.Tenant)), Ct);

        route.StatusCode.Should().Be(HttpStatusCode.BadRequest, routeBody.ToString());
        routeBody.GetProperty("errors").EnumerateArray().Select(e => e.GetProperty("reason").GetString())
            .Should().Equal([sentence], "the route names the guess it refuses");
        planned.StatusCode.Should().Be(HttpStatusCode.OK, plan.ToString());
        Errors(plan).Should().Equal([$"'{slug}': contentType: {sentence}"], "the plan route says what the save route says");
        direct.Errors.Should().Equal([$"'{slug}': contentType: {sentence}"], "the provider says what the plan route says");
        (await _kit.StoredAsync(w.Tenant)).Should().BeEmpty("nothing is written for a type that cannot be told apart");
    }

    [Fact]
    public async Task One_ambiguous_name_asked_by_many_screens_is_answered_the_same_for_each_and_the_exact_spelling_is_not_refused()
    {
        var w = await _kit.WorldAsync();
        var lower = $"amb{Guid.NewGuid():N}"[..12];
        var asked = char.ToUpperInvariant(lower[0]) + lower[1..];
        var store = fixture.Services.GetRequiredService<IDocumentStore>();
        await using var legacy = await LegacyNameIndex.DropAsync(store, async () =>
        {
            await using var cleanup = store.LightweightSession(w.Tenant);
            cleanup.DeleteWhere<ContentTypeDefinition>(d => d.Name.ToLower() == lower);
            await cleanup.SaveChangesAsync(CancellationToken.None);
        }, Ct);
        await _kit.Callers.StoreInTenantAsync(w.Tenant, TypeNamed(lower.ToUpperInvariant()), TypeNamed(lower));
        var sentence = new AmbiguousContentTypeException(asked).Message;
        var screens = new Dictionary<string, object>
        {
            ["amb-one"] = Body(asked, ["Title"], [w.Clerk.Name]),
            ["amb-two"] = Body(asked, ["Title"], [w.Clerk.Name]),
            ["amb-exact"] = Body(lower, ["Title"], [w.Clerk.Name]),
        };

        var (_, plan) = await PlanAsync(w.Admin, new { version = 1, screens });

        Errors(plan).Where(e => e.Contains(sentence, StringComparison.Ordinal)).Select(e => e[..e.IndexOf(": ", StringComparison.Ordinal)])
            .Should().BeEquivalentTo(["'amb-one'", "'amb-two'"], "each screen that asked is told, from the one answer the context kept");
        Errors(plan).Should().NotContain(e => e.StartsWith("'amb-exact'", StringComparison.Ordinal) && e.Contains("differ only by case", StringComparison.Ordinal),
            "the control: the exact spelling is stored, so it is not a guess");
    }

    [Fact]
    public async Task A_lookup_that_treats_no_definition_as_a_skip_finds_nothing_for_an_ambiguous_name_and_the_exact_spelling_is_still_found()
    {
        var w = await _kit.WorldAsync();
        var lower = $"amb{Guid.NewGuid():N}"[..12];
        var asked = char.ToUpperInvariant(lower[0]) + lower[1..];
        var store = fixture.Services.GetRequiredService<IDocumentStore>();
        await using var legacy = await LegacyNameIndex.DropAsync(store, async () =>
        {
            await using var cleanup = store.LightweightSession(w.Tenant);
            cleanup.DeleteWhere<ContentTypeDefinition>(d => d.Name.ToLower() == lower);
            await cleanup.SaveChangesAsync(CancellationToken.None);
        }, Ct);
        await _kit.Callers.StoreInTenantAsync(w.Tenant, TypeNamed(lower.ToUpperInvariant()), TypeNamed(lower));
        await using var session = store.QuerySession(w.Tenant);

        var strict = async () => await session.Query<ContentTypeDefinition>().FirstNamedAsync(asked, Ct);
        await strict.Should().ThrowAsync<AmbiguousContentTypeException>("the strict lookup refuses a guess");
        (await session.Query<ContentTypeDefinition>().FirstNamedOrNullAsync(asked, Ct)).Should().BeNull("the skipping lookup finds nothing, as an exact match did");
        (await session.Query<ContentTypeDefinition>().FirstNamedOrNullAsync(lower, Ct))!.Name.Should().Be(lower, "the exact spelling is not a guess");
        (await session.Query<ContentTypeDefinition>().FirstNamedOrNullAsync(lower.ToUpperInvariant(), Ct))!.Name.Should().Be(lower.ToUpperInvariant());
    }

    [Fact]
    public async Task An_entry_share_link_to_an_entry_spelled_with_an_ambiguous_name_opens_nothing_and_does_not_throw()
    {
        var w = await _kit.WorldAsync();
        var lower = $"amb{Guid.NewGuid():N}"[..12];
        var asked = char.ToUpperInvariant(lower[0]) + lower[1..];
        var store = fixture.Services.GetRequiredService<IDocumentStore>();
        await using var legacy = await LegacyNameIndex.DropAsync(store, async () =>
        {
            await using var cleanup = store.LightweightSession(w.Tenant);
            cleanup.DeleteWhere<ContentTypeDefinition>(d => d.Name.ToLower() == lower);
            await cleanup.SaveChangesAsync(CancellationToken.None);
        }, Ct);
        var upperType = TypeNamed(lower.ToUpperInvariant());
        var lowerType = TypeNamed(lower);
        upperType.IsPubliclyDeliverable = true;
        lowerType.IsPubliclyDeliverable = true;
        Content EntryOf(string type) => new()
        {
            Id = Guid.NewGuid(), ContentType = type, Status = ContentStatus.Published, Sensitivity = SensitivityLevel.Public,
            Data = new Dictionary<string, object> { ["Title"] = "Hello" },
        };
        var exact = EntryOf(lower);
        var guessed = EntryOf(asked);
        await _kit.Callers.StoreInTenantAsync(w.Tenant, upperType, lowerType, exact, guessed);
        await using var session = store.QuerySession(w.Tenant);

        var opened = await barakoCMS.Features.Site.ShareLinks.ShareLinkKeys.OpenEntryAsync(
            session, new SiteShareLink { EntryId = exact.Id }, Ct);
        var refused = async () => await barakoCMS.Features.Site.ShareLinks.ShareLinkKeys.OpenEntryAsync(
            session, new SiteShareLink { EntryId = guessed.Id }, Ct);

        opened.Should().NotBeNull("the exact spelling is stored, so the control opens");
        (await refused.Should().NotThrowAsync()).Subject.Should().BeNull("a guess between two stored types opens nothing");
    }
}
