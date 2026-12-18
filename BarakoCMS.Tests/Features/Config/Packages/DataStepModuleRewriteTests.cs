using System.Text.Json;
using barakoCMS.Features.Config.Packages;
using barakoCMS.Models;
using barakoCMS.Modules;
using FluentAssertions;

namespace BarakoCMS.Tests.Features.Config.Packages;

/// <summary>
/// What core lets a module's data step kind do to one entry: it is handed a copy and the names the type spells, it writes
/// only the fields the step names and only values of their types, and what it throws is never read (#1204). No database.
/// </summary>
[Collection(nameof(GlobalLoggerCollection))]
public class DataStepModuleRewriteTests
{
    private const string Secret = "password=hunter2";

    private static readonly ContentTypeDefinition Person = new()
    {
        Name = "person",
        Fields =
        [
            new() { Name = "Phone", Type = "string" },
            new() { Name = "Age", Type = "int" },
            new() { Name = "Nick", Type = "string" },
            new() { Name = "Level", Type = "choice", Options = [new() { Value = "low", Label = "Low" }, new() { Value = "high", Label = "High" }] },
            new() { Name = "Tags", Type = "string", Multiple = true },
        ],
    };

    private sealed class Kind(Func<IReadOnlyDictionary<string, object>, IReadOnlyList<string>, JsonElement, IReadOnlyDictionary<string, object>?> rewrite) : IDataStepKind
    {
        public IReadOnlyList<string> Validate(IReadOnlyList<string> fields, JsonElement with) => [];

        public IReadOnlyDictionary<string, object>? Rewrite(IReadOnlyDictionary<string, object> entry, IReadOnlyList<string> fields, JsonElement with) =>
            rewrite(entry, fields, with);
    }

    private static DataStep Step(params string[] fields) =>
        new("tidy-phone", "Shop.tidy", "person", null, null, null, default) { Fields = fields.Length == 0 ? ["Phone"] : fields, With = JsonDocument.Parse("""{"digits":10}""").RootElement.Clone() };

    private static ModuleDataStepKinds KindsOf(IDataStepKind kind)
    {
        var registry = new ModuleDataStepRegistry();
        registry.For(new Mod()).AddKind("Shop.tidy", kind);
        return registry.Kinds;
    }

    private sealed class Mod : IBarakoModule
    {
        public string Name => "Shop";
    }

    private static StepRewrite Apply(DataStep step, IDataStepKind kind, params (string Key, object Value)[] data) =>
        DataStepRewriter.Apply(step, Person, data.ToDictionary(d => d.Key, d => d.Value), KindsOf(kind));

    private static Kind Answers(Dictionary<string, object>? answer) => new((_, _, _) => answer);

    [Fact]
    public void A_value_for_a_field_the_step_names_is_written_and_the_rest_of_the_entry_is_kept()
    {
        var result = Apply(Step(), Answers(new() { ["Phone"] = "5551234" }), ("Title", "t"), ("Phone", "555 1234"));

        result.Error.Should().BeNull();
        result.Data.Should().Equal(new Dictionary<string, object> { ["Title"] = "t", ["Phone"] = "5551234" });
    }

    [Fact]
    public void A_name_in_another_case_is_written_under_the_spelling_the_entry_and_the_type_have()
    {
        var held = Apply(Step("phone"), Answers(new() { ["PHONE"] = "5551234" }), ("PHONE", "x"));
        var absent = Apply(Step("phone"), Answers(new() { ["phone"] = "5551234" }), ("Title", "t"));

        held.Data.Should().Equal(new Dictionary<string, object> { ["PHONE"] = "5551234" });
        absent.Data.Should().Equal(new Dictionary<string, object> { ["Title"] = "t", ["Phone"] = "5551234" }, "a key the entry does not have is the type's spelling");
    }

    [Fact]
    public void A_kind_that_answers_nothing_or_what_the_entry_holds_leaves_it_alone()
    {
        Apply(Step(), Answers(null), ("Phone", "x")).Should().Be(new StepRewrite(null));
        Apply(Step(), Answers([]), ("Phone", "x")).Should().Be(new StepRewrite(null));
        Apply(Step(), Answers(new() { ["Phone"] = "x" }), ("Phone", "x")).Should().Be(new StepRewrite(null), "the same value is not a change, so a run over what it wrote finds nothing");
        Apply(Step("Age"), Answers(new() { ["Age"] = 7 }), ("Age", JsonDocument.Parse("7").RootElement.Clone())).Should().Be(new StepRewrite(null));
    }

    [Fact]
    public void A_kind_is_handed_the_fields_as_the_type_spells_them_and_the_steps_with_and_a_copy_of_the_entry()
    {
        IReadOnlyList<string>? names = null;
        JsonElement seen = default;
        var original = new Dictionary<string, object> { ["Phone"] = "x" };
        var kind = new Kind((entry, fields, with) =>
        {
            names = [.. fields];
            seen = with;
            ((Dictionary<string, object>)entry)["Phone"] = "tampered";
            ((Dictionary<string, object>)entry)["Extra"] = "added";
            return null;
        });

        DataStepRewriter.Apply(Step("phone"), Person, original, KindsOf(kind));

        names.Should().Equal("Phone");
        seen.GetProperty("digits").GetInt32().Should().Be(10);
        original.Should().Equal(new Dictionary<string, object> { ["Phone"] = "x" }, "what a kind does to its argument is not done to the entry");
    }

    [Fact]
    public void A_step_with_no_with_hands_the_kind_an_empty_object()
    {
        JsonElement seen = default;
        var step = Step() with { With = default };

        DataStepRewriter.Apply(step, Person, new Dictionary<string, object>(), KindsOf(new Kind((_, _, with) =>
        {
            seen = with;
            return null;
        })));

        seen.ValueKind.Should().Be(JsonValueKind.Object);
        seen.EnumerateObject().Should().BeEmpty();
    }

    [Theory]
    [InlineData("Nick")]
    [InlineData("Missing")]
    public void An_answer_for_a_field_the_step_does_not_name_is_an_error_that_holds_no_value(string field)
    {
        var result = Apply(Step(), Answers(new() { [field] = "secret-value-sentinel" }), ("Phone", "x"));

        result.Data.Should().BeNull();
        result.Error.Should().Contain("'tidy-phone'").And.Contain("a field the step does not name").And.NotContain("sentinel");
    }

    [Fact]
    public void An_answer_that_is_not_a_value_of_the_fields_type_is_an_error_that_holds_no_value()
    {
        var wrongType = Apply(Step("Age"), Answers(new() { ["Age"] = "not-a-number-sentinel" }), ("Age", "1"));
        var list = Apply(Step(), Answers(new() { ["Phone"] = new[] { "a", "b" } }), ("Phone", "x"));
        var obj = Apply(Step(), Answers(new() { ["Phone"] = new { a = 1 } }), ("Phone", "x"));
        var nothing = Apply(Step(), Answers(new() { ["Phone"] = null! }), ("Phone", "x"));
        var tooLong = Apply(Step(), Answers(new() { ["Phone"] = new string('x', 1001) }), ("Phone", "x"));
        var option = Apply(Step("Level"), Answers(new() { ["Level"] = "medium-sentinel" }), ("Level", "low"));
        var multiple = Apply(Step("Tags"), Answers(new() { ["Tags"] = "a" }), ("Tags", "x"));

        foreach (var result in new[] { wrongType, list, obj, nothing, tooLong, option, multiple })
        {
            result.Data.Should().BeNull();
            result.Error.Should().Contain("not a value of its field's type").And.NotContain("sentinel").And.Contain("Nothing was applied");
        }
    }

    [Fact]
    public void A_string_a_number_a_boolean_and_an_option_the_field_takes_are_written_and_1000_characters_are_the_limit()
    {
        Apply(Step("Age"), Answers(new() { ["Age"] = 42 }), ("Age", "1")).Data!["Age"].Should().Be(42L);
        Apply(Step("Level"), Answers(new() { ["Level"] = "high" }), ("Level", "low")).Data!["Level"].Should().Be("high");
        Apply(Step(), Answers(new() { ["Phone"] = new string('x', 1000) }), ("Phone", "x")).Error.Should().BeNull();
        Apply(Step(), Answers(new() { ["Phone"] = JsonDocument.Parse("\"from json\"").RootElement.Clone() }), ("Phone", "x")).Data!["Phone"].Should().Be("from json");
    }

    [Fact]
    public void A_kind_that_throws_is_an_error_with_a_fixed_sentence_and_the_log_holds_the_type_and_not_the_text()
    {
        var lines = new List<string>();
        var previous = Serilog.Log.Logger;
        Serilog.Log.Logger = new Serilog.LoggerConfiguration().WriteTo.Sink(new Lines(lines)).CreateLogger();
        StepRewrite result;
        try
        {
            result = Apply(Step(), new Kind((_, _, _) => throw new InvalidOperationException(Secret)), ("Phone", "x"));
        }
        finally
        {
            Serilog.Log.Logger = previous;
        }

        result.Data.Should().BeNull();
        result.Error.Should().Be("Data step 'tidy-phone': the module's code ended with an error, and its text is not shown. Nothing was applied.");
        lines.Should().ContainSingle().Which.Should().Contain("InvalidOperationException").And.Contain("Shop.tidy");
        lines.Should().NotContain(l => l.Contains("hunter2", StringComparison.Ordinal));
    }

    [Fact]
    public void A_kind_is_handed_the_values_of_the_fields_the_step_names_and_no_other_field_of_the_entry()
    {
        IReadOnlyDictionary<string, object>? seen = null;
        var kind = new Kind((entry, _, _) =>
        {
            seen = new Dictionary<string, object>(entry);
            return null;
        });

        Apply(Step("phone"), kind, ("Title", "t"), ("PHONE", "x"), ("Nick", "n"), ("SecretNote", "s"));

        seen.Should().Equal(new Dictionary<string, object> { ["PHONE"] = "x" }, "the kind reads what the step names, in the entry's own spelling, and the rest of the entry is not its to read");
    }

    [Fact]
    public void A_field_the_kind_was_not_handed_is_kept_in_the_entry_when_the_kind_answers_another()
    {
        var result = Apply(Step(), Answers(new() { ["Phone"] = "5551234" }), ("Title", "t"), ("Nick", "n"), ("Phone", "555 1234"));

        result.Data.Should().Equal(new Dictionary<string, object> { ["Title"] = "t", ["Nick"] = "n", ["Phone"] = "5551234" });
    }

    [Fact]
    public void An_answer_that_cannot_be_serialized_is_the_fixed_sentence_and_the_log_holds_the_type_and_the_key_and_not_the_text()
    {
        foreach (var (field, bad) in new (string, object)[] { ("Age", double.NaN), ("Age", double.PositiveInfinity), ("Phone", "\uD83D"), ("Phone", "a\uDE00b"), ("Phone", Cycle()) })
        {
            var (result, lines) = Captured(() => Apply(Step(field), Answers(new() { [field] = bad }), (field, "1")));

            result.Data.Should().BeNull();
            result.Error.Should().Be("Data step 'tidy-phone': the module's code ended with an error, and its text is not shown. Nothing was applied.");
            lines.Should().ContainSingle().Which.Should().Contain("Shop.tidy").And.NotContain("hunter2");
        }
    }

    [Fact]
    public void An_answer_whose_count_throws_is_the_fixed_sentence_and_the_log_holds_the_type_and_the_key_and_not_the_text()
    {
        var (result, lines) = Captured(() => Apply(Step(), new Kind((_, _, _) => new Throwing()), ("Phone", "x")));

        result.Data.Should().BeNull();
        result.Error.Should().Be("Data step 'tidy-phone': the module's code ended with an error, and its text is not shown. Nothing was applied.");
        lines.Should().ContainSingle().Which.Should().Contain("InvalidOperationException").And.Contain("Shop.tidy").And.NotContain("hunter2");
    }

    /// <summary>An answer the serializer refuses: an object that holds itself.</summary>
    private static Dictionary<string, object> Cycle()
    {
        var self = new Dictionary<string, object>();
        self["me"] = self;
        return self;
    }

    private sealed class Throwing : Dictionary<string, object>, IReadOnlyDictionary<string, object>
    {
        int IReadOnlyCollection<KeyValuePair<string, object>>.Count => throw new InvalidOperationException(Secret);
    }

    private static (StepRewrite Result, List<string> Lines) Captured(Func<StepRewrite> run)
    {
        var lines = new List<string>();
        var previous = Serilog.Log.Logger;
        Serilog.Log.Logger = new Serilog.LoggerConfiguration().WriteTo.Sink(new Lines(lines)).CreateLogger();
        try
        {
            return (run(), lines);
        }
        finally
        {
            Serilog.Log.Logger = previous;
        }
    }

    [Fact]
    public void A_step_of_a_kind_no_module_adds_is_an_error_and_never_a_change()
    {
        var withoutKinds = DataStepRewriter.Apply(Step(), Person, new Dictionary<string, object> { ["Phone"] = "x" }, null);
        var other = DataStepRewriter.Apply(Step(), Person, new Dictionary<string, object> { ["Phone"] = "x" }, new ModuleDataStepRegistry().Kinds);

        foreach (var result in new[] { withoutKinds, other })
        {
            result.Data.Should().BeNull();
            result.Error.Should().Contain("no module on this server adds the data step kind 'Shop.tidy'").And.Contain("Nothing was applied");
        }
    }

    private sealed class Lines(List<string> lines) : Serilog.Core.ILogEventSink
    {
        public void Emit(Serilog.Events.LogEvent logEvent) => lines.Add(logEvent.RenderMessage() + (logEvent.Exception?.Message ?? string.Empty));
    }
}
