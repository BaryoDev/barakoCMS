using System.Text.Json;
using barakoCMS.Features.Config;
using barakoCMS.Features.Config.Test;
using barakoCMS.Features.Config.TestCases;
using barakoCMS.Models;
using barakoCMS.Modules;
using BarakoCMS.Tests.Features.Config.TestRoute;
using FluentAssertions;

namespace BarakoCMS.Tests.Features.Config.TestCases;

/// <summary>
/// What a case is held to when it uses a kind a module added: its key has to be one a module added, its value and fields
/// are checked by the kind, and a key nobody added is refused in the words any unknown field gets. Each rule is broken on
/// its own in a case that is otherwise valid.
/// </summary>
public class TestCaseRulesKindsTests
{
    private const string Key = "closes-the-day";

    private static readonly ConfigTestKinds Kinds = KindsOf(new ConfigKindsModule(new KindProbe()));

    private static ConfigTestKinds KindsOf(IBarakoModule module)
    {
        var registry = new ModuleConfigTestRegistry();
        module.ConfigureConfigTests(registry.For(module));
        return registry.Kinds;
    }

    private static TestCaseLookups Lookups() => new(
        new Dictionary<string, ContentTypeDefinition>(StringComparer.OrdinalIgnoreCase)
        {
            ["ticket"] = new() { Id = Guid.NewGuid(), Name = "ticket" },
        },
        new HashSet<string>(StringComparer.Ordinal),
        new HashSet<string>(StringComparer.Ordinal));

    private static List<string> Check(TestCaseBody body, ConfigTestKinds? kinds = null) =>
        TestCaseRules.Check(Key, body, Lookups(), new ConfigTestOptions(200, 20), kinds ?? Kinds);

    private static JsonElement Json(object value) => JsonSerializer.SerializeToElement(value);

    private static TestCaseWhen Ping(string label = "x") => new()
    {
        Event = ConfigKindsModule.Ping,
        Extra = new() { ["label"] = Json(label) },
    };

    private static TestCaseExpect Pinged(string? label = "x") => new()
    {
        Extra = new() { [ConfigKindsModule.Pinged] = Json(label is null ? new { } : new { label }) },
    };

    private static TestCaseBody Valid() => new() { When = Ping(), Expect = Pinged() };

    private static void Refused(List<string> errors, string field, params string[] mentions)
    {
        errors.Should().ContainSingle("the one rule that was broken, and nothing else");
        errors[0].Should().StartWith($"'{Key}': {field}: ");
        foreach (var text in mentions)
        {
            errors[0].Should().Contain(text);
        }
    }

    [Fact]
    public void A_case_that_uses_a_kind_of_each_and_expects_nothing_else_breaks_no_rule()
    {
        Check(Valid()).Should().BeEmpty("the module's kind is an expectation, so the case expects something");
    }

    [Fact]
    public void A_key_in_expect_no_module_added_is_refused_in_the_words_of_any_unknown_field()
    {
        var body = Valid();
        body.Expect = new TestCaseExpect { Extra = new() { ["nonsense"] = Json(new { }) } };

        var errors = Check(body);

        Refused(errors, "expect.nonsense", "a test case has no such field.");
        errors[0].Should().Be($"'{Key}': expect.nonsense: {TestCaseReader.NoSuchField}");
    }

    [Fact]
    public void A_key_a_module_would_add_is_refused_the_same_way_on_a_host_without_the_module()
    {
        var errors = Check(Valid(), new ConfigTestKinds());

        errors.Should().Contain($"'{Key}': expect.{ConfigKindsModule.Pinged}: {TestCaseReader.NoSuchField}");
        errors.Should().Contain(e => e.Contains("when.event", StringComparison.Ordinal) && e.Contains("is not an event this server knows"));
    }

    [Fact]
    public void A_value_the_kind_refuses_is_reported_at_its_key_with_the_kinds_own_sentence()
    {
        var body = Valid();
        body.Expect = Pinged(label: null);

        Refused(Check(body), $"expect.{ConfigKindsModule.Pinged}", "label is required, and is text.");
    }

    [Fact]
    public void A_field_the_event_kind_refuses_is_reported_at_when()
    {
        var body = Valid();
        body.When = new TestCaseWhen { Event = ConfigKindsModule.Ping, Extra = new() };

        Refused(Check(body), "when", "label is required, and is text.");
    }

    [Theory]
    [InlineData("entry")]
    [InlineData("type")]
    [InlineData("transition")]
    [InlineData("now")]
    [InlineData("data")]
    public void An_event_a_module_added_takes_none_of_the_fields_core_events_take(string field)
    {
        var body = Valid();
        switch (field)
        {
            case "entry": body.When!.Entry = "a"; break;
            case "type": body.When!.Type = "ticket"; break;
            case "transition": body.When!.Transition = "Pay"; break;
            case "now": body.When!.Now = "2026-12-09T10:00:00Z"; break;
            default: body.When!.Data = new() { ["Title"] = "A" }; break;
        }

        Refused(Check(body), $"when.{field}", "takes its own fields and none of core's");
    }

    [Fact]
    public void The_known_events_in_the_refusal_include_the_ones_modules_added()
    {
        var body = Valid();
        body.When = new TestCaseWhen { Event = "Kinds.nope", Entry = "t1", Type = "ticket" };

        var errors = Check(body);

        errors.Should().ContainSingle();
        errors[0].Should().Contain("Known events: save, transition, schedule, ")
            .And.Contain(ConfigKindsModule.Ping).And.Contain(ConfigKindsModule.Boom);
    }

    [Fact]
    public void A_field_a_built_in_event_does_not_have_is_refused_even_when_its_name_looks_like_a_module_kind()
    {
        var body = new TestCaseBody
        {
            When = new TestCaseWhen { Event = "save", Entry = "t1", Type = "ticket", Extra = new() { ["Kinds.label"] = Json("x") } },
            Expect = Pinged(),
        };

        Refused(Check(body), "when.Kinds.label", TestCaseReader.NoSuchField);
    }

    [Fact]
    public void A_case_names_at_most_ten_kinds_a_module_added()
    {
        var module = new Adds("Many", t =>
        {
            for (var i = 0; i < 11; i++)
            {
                t.AddExpectation($"Many.k{i}", new Quiet());
            }
        });
        var body = new TestCaseBody
        {
            When = new TestCaseWhen { Event = "save", Entry = "t1", Type = "ticket" },
            Expect = new TestCaseExpect { Extra = Enumerable.Range(0, 11).ToDictionary(i => $"Many.k{i}", i => Json(new { })) },
        };

        var errors = Check(body, KindsOf(module));

        Refused(errors, "expect", "at most 10 kinds");
    }

    [Fact]
    public void A_check_that_throws_gives_a_fixed_sentence_and_none_of_its_text()
    {
        var module = new Adds("Bad", t => t.AddExpectation("Bad.kind", new Throwing()));
        var body = new TestCaseBody
        {
            When = new TestCaseWhen { Event = "save", Entry = "t1", Type = "ticket" },
            Expect = new TestCaseExpect { Extra = new() { ["Bad.kind"] = Json(new { }) } },
        };

        var errors = Check(body, KindsOf(module));

        Refused(errors, "expect.Bad.kind", "ended with an error", "its text is not shown");
        errors[0].Should().NotContain(ConfigKindsModule.Secret);
    }

    [Fact]
    public void The_sentences_a_check_returns_are_cut_masked_and_at_most_five()
    {
        var module = new Adds("Loud", t => t.AddExpectation("Loud.kind", new Wordy()));
        var body = new TestCaseBody
        {
            When = new TestCaseWhen { Event = "save", Entry = "t1", Type = "ticket" },
            Expect = new TestCaseExpect { Extra = new() { ["Loud.kind"] = Json(new { }) } },
        };

        var errors = Check(body, KindsOf(module));

        errors.Should().HaveCount(5, "a kind may report at most five problems");
        errors.Should().OnlyContain(e => e.Length < 400, "each is cut");
        errors.Should().NotContain(e => e.Contains("hunter2", StringComparison.Ordinal), "a credential in a sentence is masked");
    }

    [Fact]
    public void A_module_key_survives_a_read_and_comes_back_out_of_the_stored_form()
    {
        var errors = new List<string>();
        var document = JsonDocument.Parse("""
            { "when": { "event": "Kinds.ping", "label": "x" }, "expect": { "Kinds.pinged": { "label": "x", "times": 2 } } }
            """).RootElement;

        var body = TestCaseReader.Read(Key, document, errors, keepModuleKeys: true);

        errors.Should().BeEmpty("a key the reader does not map is kept for the rules to judge, when the caller checks them against the kinds");
        body.Should().NotBeNull();
        body!.Expect!.Extra.Should().ContainKey(ConfigKindsModule.Pinged);
        body.When!.Extra.Should().ContainKey("label");
        var stored = ConfigJson.ToElement(body);
        stored.GetProperty("expect").GetProperty(ConfigKindsModule.Pinged).GetProperty("times").GetInt32().Should().Be(2);
        stored.GetProperty("when").GetProperty("label").GetString().Should().Be("x");
        ConfigJson.Same(body, TestCaseReader.Read(Key, stored, errors, keepModuleKeys: true)).Should().BeTrue("exported and read back, the case is the one that was stored");
    }

    [Theory]
    [InlineData("""{ "when": { "event": "save", "entry": "t1", "type": "ticket" }, "expect": { "teleports": [] } }""", "expect.teleports")]
    [InlineData("""{ "when": { "event": "save", "entry": "t1", "type": "ticket", "user": "ana" }, "expect": { "none": ["emails"] } }""", "when.user")]
    public void A_key_no_module_added_is_refused_in_the_readers_words_whether_the_reader_or_the_rules_say_it(string json, string field)
    {
        var document = JsonDocument.Parse(json).RootElement;
        var strict = new List<string>();
        var kept = new List<string>();

        var refused = TestCaseReader.Read(Key, document, strict);
        var body = TestCaseReader.Read(Key, document, kept, keepModuleKeys: true);
        var errors = Check(body!, new ConfigTestKinds());

        refused.Should().BeNull("a caller that does not check the kinds gets the strict reader");
        strict.Should().ContainSingle().Which.Should().Be($"'{Key}': {field}: {TestCaseReader.NoSuchField}");
        kept.Should().BeEmpty();
        errors.Should().ContainSingle().Which.Should().Be($"'{Key}': {field}: {TestCaseReader.NoSuchField}", "the rules say the same thing, in the same words");
    }

    [Fact]
    public void A_field_that_is_misspelt_is_named_even_when_the_event_name_is_wrong()
    {
        var body = new TestCaseBody
        {
            When = new TestCaseWhen { Event = "sav", Entry = "t1", Type = "ticket", Extra = new() { ["evnt"] = Json("save") } },
            Expect = Pinged(),
        };

        var errors = Check(body);

        errors.Should().Contain(e => e.Contains("when.event", StringComparison.Ordinal));
        errors.Should().Contain($"'{Key}': when.evnt: {TestCaseReader.NoSuchField}", "the misspelt field is named at once and not after the event is fixed");
    }

    [Fact]
    public void A_field_of_a_built_in_part_the_reader_does_not_map_is_still_refused_by_the_reader()
    {
        var errors = new List<string>();
        var document = JsonDocument.Parse("""{ "expect": { "emails": [ { "subjekt": "x" } ] } }""").RootElement;

        var body = TestCaseReader.Read(Key, document, errors);

        body.Should().BeNull();
        errors.Should().ContainSingle().Which.Should().Contain(TestCaseReader.NoSuchField);
    }

    private sealed class Adds(string name, Action<IModuleConfigTests> add) : IBarakoModule
    {
        public string Name { get; } = name;

        public void ConfigureConfigTests(IModuleConfigTests tests) => add(tests);
    }

    private class Quiet : IConfigTestExpectation
    {
        public virtual IReadOnlyList<string> Validate(JsonElement value) => [];

        public Task<IReadOnlyList<ConfigTestDifference>> JudgeAsync(ConfigTestJudgement judgement, JsonElement value, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<ConfigTestDifference>>([]);
    }

    private sealed class Throwing : Quiet
    {
        public override IReadOnlyList<string> Validate(JsonElement value) => throw new InvalidOperationException(ConfigKindsModule.Secret);
    }

    private sealed class Wordy : Quiet
    {
        public override IReadOnlyList<string> Validate(JsonElement value) =>
            [.. Enumerable.Range(0, 8).Select(i => $"problem {i} with password=hunter2 " + new string('x', 1000))];
    }
}
