using System.Net;
using System.Text.RegularExpressions;
using BarakoCMS.Tests.Features.Screens;
using barakoCMS.Models;
using FluentAssertions;
using static BarakoCMS.Tests.Features.Config.ConfigCallers;
using static BarakoCMS.Tests.Features.Config.Screens.ScreenConfigKit;

namespace BarakoCMS.Tests.Features.Config.Screens;

/// <summary>
/// A screen the save route refuses is refused by a plan with the same words (#1202). Each case sends the
/// one bad screen to both and compares what they say, then sends the screen with that one thing put right
/// to both and expects both to take it.
/// </summary>
[Collection("Integration2")]
public partial class ScreenConfigRouteParityTests(IntegrationTestFixture fixture)
{
    private readonly ScreenConfigKit _kit = new(fixture);

    [GeneratedRegex(@"^'(?<key>.*?)': (?<name>[A-Za-z]+): (?<reason>.*)$", RegexOptions.Singleline)]
    private static partial Regex PlanLine();

    public static TheoryData<string> Cases() =>
    [
        "unknown-kind", "module-kind", "no-fields", "51-fields", "repeated-field", "no-roles", "21-roles", "unknown-type",
        "field-not-on-type", "field-a-role-cannot-read", "role-without-read-rule", "role-that-does-not-exist",
        "missing-transition", "missing-workflow", "repeated-workflow", "workflow-of-another-type",
        "bad-slug", "long-title", "negative-order",
    ];

    private sealed record Case(Dictionary<string, object?> Bad, Dictionary<string, object?> Good, string? BadSlug = null);

    private async Task<Case> BuildAsync(string name, World w)
    {
        Dictionary<string, object?> Good() => Body(w.Type.Name, ["Title", "Notes"], [w.Clerk.Name]);
        Dictionary<string, object?> With(string key, object? value)
        {
            var body = Good();
            body[key] = value;
            return body;
        }

        switch (name)
        {
            case "unknown-kind": return new(With("kind", "grid"), Good());
            case "module-kind": return new(With("kind", "detail"), Good());
            case "no-fields": return new(With("fields", Array.Empty<object>()), Good());
            case "51-fields": return new(With("fields", Enumerable.Range(0, 51).Select(i => new { name = $"F{i}" }).ToArray()), Good());
            case "repeated-field": return new(With("fields", new[] { new { name = "Title" }, new { name = "title" } }), Good());
            case "no-roles": return new(With("roles", Array.Empty<string>()), Good());
            case "21-roles": return new(With("roles", Enumerable.Range(0, 21).Select(i => $"Role {i}").ToArray()), Good());
            case "unknown-type": return new(With("contentType", "ghost-type"), Good());
            case "field-not-on-type": return new(With("fields", new[] { new { name = "Title" }, new { name = "Nope" } }), Good());
            case "role-that-does-not-exist": return new(With("roles", new[] { "No such role" }), Good());
            case "bad-slug": return new(Good(), Good(), "Bad Slug!");
            case "long-title": return new(With("title", new string('x', 1000)), Good());
            case "negative-order": return new(With("order", -1), Good());
            case "field-a-role-cannot-read":
            {
                var narrow = await _kit.Screens.RoleAsync(w.Tenant, [ScreenKit.Reads(w.Type.Name, "Title")]);
                var onlyTitle = Body(w.Type.Name, ["Title"], [narrow.Name]);
                return new(Body(w.Type.Name, ["Title", "Notes"], [narrow.Name]), onlyTitle);
            }

            case "role-without-read-rule":
            {
                var none = await _kit.Screens.RoleAsync(w.Tenant);
                return new(With("roles", new[] { none.Name }), Good());
            }

            default: return await BuildActionCaseAsync(name, w);
        }
    }

    private async Task<Case> BuildActionCaseAsync(string name, World w)
    {
        var flow = await _kit.Screens.TypeAsync(w.Tenant);
        flow.Lifecycle = new LifecycleDefinition
        {
            States = ["Draft", "Approved"], InitialState = "Draft",
            Transitions = [new StateTransition { Name = "Approve", From = "Draft", To = "Approved" }],
        };
        var other = await _kit.Screens.TypeAsync(w.Tenant);
        var (good, twice, elsewhere) = (TestNames.Compact("good"), TestNames.Compact("twice"), TestNames.Compact("elsewhere"));
        await _kit.Screens.StoreAsync(w.Tenant, flow,
            ScreenSaveRulesTests.Workflow(good, flow.Name), ScreenSaveRulesTests.Workflow(twice, flow.Name),
            ScreenSaveRulesTests.Workflow(twice, flow.Name), ScreenSaveRulesTests.Workflow(elsewhere, other.Name));
        var reader = await _kit.Screens.RoleAsync(w.Tenant, [ScreenKit.Reads(flow.Name)]);

        Dictionary<string, object?> On(string kind, string target)
        {
            var body = Body(flow.Name, ["Title"], [reader.Name], actions: [ScreenKit.Action("go", kind, target)]);
            return body;
        }

        return name switch
        {
            "missing-transition" => new(On("transition", "Reject"), On("transition", "approve")),
            "missing-workflow" => new(On("workflow", "no-such-workflow"), On("workflow", good)),
            "repeated-workflow" => new(On("workflow", twice), On("workflow", good)),
            "workflow-of-another-type" => new(On("workflow", elsewhere), On("workflow", good)),
            _ => throw new ArgumentOutOfRangeException(nameof(name), name, "no such case"),
        };
    }

    private static List<(string Name, string Reason)> RouteErrors(System.Text.Json.JsonElement problem) =>
        [.. problem.GetProperty("errors").EnumerateArray()
            .Select(e => (e.GetProperty("name").GetString()!.ToLowerInvariant(), e.GetProperty("reason").GetString()!))];

    private static List<(string Name, string Reason)> PlanErrors(System.Text.Json.JsonElement plan, string key)
    {
        var lines = Errors(plan);
        lines.Should().NotBeEmpty("the plan names why it refuses the screen");
        return [.. lines.Select(line =>
        {
            var match = PlanLine().Match(line);
            match.Success.Should().BeTrue($"a plan error reads 'key': property: message, and this reads: {line}");
            match.Groups["key"].Value.Should().Be(barakoCMS.Features.Screens.ScreenShape.Quote(key));
            return (match.Groups["name"].Value.ToLowerInvariant(), match.Groups["reason"].Value);
        })];
    }

    [Theory]
    [MemberData(nameof(Cases))]
    public async Task Every_refusal_of_the_save_route_is_the_plans_refusal_with_the_same_text(string name)
    {
        var w = await _kit.WorldAsync();
        var screen = await BuildAsync(name, w);
        var (badSlug, goodSlug) = (screen.BadSlug ?? ScreenKit.Slug("par"), ScreenKit.Slug("par"));
        if (screen.BadSlug is null)
        {
            goodSlug = badSlug;
        }

        var route = await ScreenKit.SaveAsync(w.Admin, ForRoute(badSlug, screen.Bad));
        var routeBody = await ScreenKit.BodyAsync(route);
        var (planned, plan) = await PlanAsync(w.Admin, new { version = 1, screens = new Dictionary<string, object> { [badSlug] = screen.Bad } });

        route.StatusCode.Should().Be(HttpStatusCode.BadRequest, routeBody.ToString());
        planned.StatusCode.Should().Be(HttpStatusCode.BadRequest, plan.ToString());
        var onRoute = RouteErrors(routeBody);
        onRoute.Should().NotBeEmpty();
        PlanErrors(plan, badSlug).Should().BeEquivalentTo(onRoute, "the plan says what the route says, word for word");

        var saved = await ScreenKit.SaveAsync(w.Admin, ForRoute(goodSlug, screen.Good));
        var (control, controlPlan) = await PlanAsync(w.Admin, new { version = 1, screens = new Dictionary<string, object> { [goodSlug] = screen.Good } });

        saved.StatusCode.Should().Be(HttpStatusCode.OK, await saved.Content.ReadAsStringAsync(Ct));
        control.StatusCode.Should().Be(HttpStatusCode.OK, controlPlan.ToString());
        Errors(controlPlan).Should().BeEmpty("the control: with the one thing put right, the plan takes the screen");
    }

    [Fact]
    public async Task A_screen_with_several_faults_gets_the_routes_sentences_for_each()
    {
        var w = await _kit.WorldAsync();
        var slug = ScreenKit.Slug("many");
        var bad = Body(w.Type.Name, ["Title", "title", "Nope"], ["Nobody"], kind: "grid", order: -1, title: new string('x', 1000));

        var route = await ScreenKit.SaveAsync(w.Admin, ForRoute(slug, bad));
        var routeBody = await ScreenKit.BodyAsync(route);
        var (_, plan) = await PlanAsync(w.Admin, new { version = 1, screens = new Dictionary<string, object> { [slug] = bad } });

        var onRoute = RouteErrors(routeBody);
        onRoute.Select(e => e.Name).Distinct().Should().BeEquivalentTo("kind", "title", "fields", "order");
        PlanErrors(plan, slug).Should().BeEquivalentTo(onRoute);
    }
}
