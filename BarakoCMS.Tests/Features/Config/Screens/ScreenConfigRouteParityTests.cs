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
        "bad-slug", "long-title", "negative-order", "empty-title", "content-type-pattern", "field-name-pattern", "field-label",
        "11-actions", "action-name", "repeated-action", "action-label", "action-kind", "action-target", "role-entry-length",
        "transition-without-lifecycle", "25-unknown-fields",
    ];

    /// <summary>The cases that change one property of the good screen, with the value that breaks the rule.</summary>
    private static readonly Dictionary<string, (string Key, object Value)> Breaks = new()
    {
        ["unknown-kind"] = ("kind", "grid"),
        ["module-kind"] = ("kind", "detail"),
        ["no-fields"] = ("fields", Array.Empty<object>()),
        ["51-fields"] = ("fields", Enumerable.Range(0, 51).Select(i => new { name = $"F{i}" }).ToArray()),
        ["repeated-field"] = ("fields", new[] { new { name = "Title" }, new { name = "title" } }),
        ["no-roles"] = ("roles", Array.Empty<string>()),
        ["21-roles"] = ("roles", Enumerable.Range(0, 21).Select(i => $"Role {i}").ToArray()),
        ["unknown-type"] = ("contentType", "ghost-type"),
        ["field-not-on-type"] = ("fields", new[] { new { name = "Title" }, new { name = "Nope" } }),
        ["role-that-does-not-exist"] = ("roles", new[] { "No such role" }),
        ["long-title"] = ("title", new string('x', 1000)),
        ["negative-order"] = ("order", -1),
        ["empty-title"] = ("title", "   "),
        ["content-type-pattern"] = ("contentType", "bad type!"),
        ["field-name-pattern"] = ("fields", new[] { new { name = "1bad" } }),
        ["field-label"] = ("fields", new[] { new { name = "Title", label = new string('x', 1000) } }),
        ["11-actions"] = ("actions", Enumerable.Range(0, 11).Select(i => ScreenKit.Action($"a{i}", "workflow", "x")).ToArray()),
        ["action-name"] = ("actions", new[] { ScreenKit.Action("Bad Name", "workflow", "x") }),
        ["repeated-action"] = ("actions", new[] { ScreenKit.Action("go", "workflow", "x"), ScreenKit.Action("go", "workflow", "x") }),
        ["action-label"] = ("actions", new[] { new { name = "go", label = new string('x', 1000), kind = "workflow", target = "x" } }),
        ["action-kind"] = ("actions", new[] { ScreenKit.Action("go", "dance", "x") }),
        ["action-target"] = ("actions", new[] { ScreenKit.Action("go", "workflow", new string('x', 200)) }),
        ["role-entry-length"] = ("roles", new[] { new string('r', 150) }),
        ["transition-without-lifecycle"] = ("actions", new[] { ScreenKit.Action("go", "transition", "Approve") }),
        ["25-unknown-fields"] = ("fields", Enumerable.Range(0, 25).Select(i => new { name = $"Nope{i}" }).ToArray()),
    };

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

        if (Breaks.TryGetValue(name, out var broken))
        {
            return new(With(broken.Key, broken.Value), Good());
        }

        switch (name)
        {
            case "bad-slug": return new(Good(), Good(), "Bad Slug!");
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
        planned.StatusCode.Should().Be(HttpStatusCode.OK, "a plan answers 200 and names a section's errors in the section");
        Sections(plan).Should().Contain("screens", "the plan looked at screens");
        var onRoute = RouteErrors(routeBody);
        onRoute.Should().NotBeEmpty();
        PlanErrors(plan, badSlug).Should().BeEquivalentTo(onRoute, "the plan says what the route says, word for word");

        var saved = await ScreenKit.SaveAsync(w.Admin, ForRoute(goodSlug, screen.Good));
        var (control, controlPlan) = await PlanAsync(w.Admin, new { version = 1, screens = new Dictionary<string, object> { [goodSlug] = screen.Good } });

        saved.StatusCode.Should().Be(HttpStatusCode.OK, await saved.Content.ReadAsStringAsync(Ct));
        control.StatusCode.Should().Be(HttpStatusCode.OK, controlPlan.ToString());
        Sections(controlPlan).Should().Contain("screens", "the plan looked at screens");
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
