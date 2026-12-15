using System.Text.Json;
using barakoCMS.Features.Config;
using barakoCMS.Features.Config.Packages;
using barakoCMS.Modules;
using FluentAssertions;

namespace BarakoCMS.Tests.Features.Config.Packages;

/// <summary>
/// The data step kinds beyond a rename and a default (#1204): how a split, a convert and a step of a module's kind are read,
/// and what the file's own content types, and the installed file, say about them. Nothing here needs a database.
/// </summary>
[Collection(nameof(GlobalLoggerCollection))]
public class PackageDataStepKindsManifestTests
{
    private const string Secret = "password=hunter2";

    private static readonly IReadOnlyDictionary<string, bool> Sections = new Dictionary<string, bool> { ["contentTypes"] = true };

    private static readonly string[] Known = ["contentTypes"];

    private const string Types = """
        {
          "person": {
            "displayName": "Person",
            "fields": [
              {"name":"First","displayName":"First","type":"string"},
              {"name":"Last","displayName":"Last","type":"string"},
              {"name":"Nick","displayName":"Nick","type":"string","sensitivity":"Hidden"},
              {"name":"Age","displayName":"Age","type":"int"},
              {"name":"Bio","displayName":"Bio","type":"text"},
              {"name":"Level","displayName":"Level","type":"choice","options":[{"value":"low","label":"Low"},{"value":"high","label":"High"}]},
              {"name":"Tags","displayName":"Tags","type":"string","multiple":true},
              {"name":"Key","displayName":"Key","type":"token"},
              {"name":"Doubled","displayName":"Doubled","type":"int","computed":{"fn":"add","args":["Age","Age"]}},
              {"name":"Slug","displayName":"Slug","type":"slug"},
              {"name":"Phone","displayName":"Phone","type":"string"}
            ],
            "uniqueness": [{"name":"slug-unique","fields":["Slug"]}]
          }
        }
        """;

    private static string Document(string steps, string types = Types) =>
        $$"""{"version":1,"package":{"name":"people","version":"1.0.0","title":"People","requires":{"core":">=6.0.0"},"dataSteps":{{steps}}},"contentTypes":{{types}}}""";

    private static JsonElement Read(string json) => JsonSerializer.Deserialize<JsonElement>(json);

    private static (PackageManifest? Manifest, List<string> Errors) Run(string steps, ModuleDataStepKinds? kinds = null, string types = Types)
    {
        var (manifest, errors) = PackageManifest.Parse(Read(Document(steps, types)), Sections);
        if (manifest is null)
        {
            return (null, errors);
        }

        var parsed = ConfigDocument.Parse(Read($$"""{"version":1,"contentTypes":{{types}}}"""), Known);
        parsed.Errors.Should().BeEmpty("the control: the file's sections read");
        return (manifest, DataStepRules.Check(manifest.DataSteps, parsed, null, kinds));
    }

    private static string Split(string id = "split-name", string field = "FullName", string into = """["First","Last"]""", string separator = "\" \"", string type = "person") =>
        $$"""{"id":"{{id}}","kind":"splitField","type":"{{type}}","field":"{{field}}","into":{{into}},"separator":{{separator}}}""";

    private static string Convert(string id = "convert-age", string field = "Age", string map = """{"ten":"10"}""", string type = "person") =>
        $$"""{"id":"{{id}}","kind":"convert","type":"{{type}}","field":"{{field}}","map":{{map}}}""";

    private static string Module(string id = "tidy-phone", string kind = "Shop.tidy", string fields = """["Phone"]""", string? with = """{"digits":10}""") =>
        $$"""{"id":"{{id}}","kind":"{{kind}}","type":"person","fields":{{fields}}{{(with is null ? string.Empty : $",\"with\":{with}")}}}""";

    private static string Default(string id, string field) =>
        $$"""{"id":"{{id}}","kind":"setDefault","type":"person","field":"{{field}}","value":"x"}""";

    private static string Rename(string id, string from, string to) =>
        $$"""{"id":"{{id}}","kind":"renameField","type":"person","from":"{{from}}","to":"{{to}}"}""";

    private static string Steps(params string[] steps) => "[" + string.Join(",", steps) + "]";

    private sealed class Mod(string name) : IBarakoModule
    {
        public string Name { get; } = name;
    }

    private sealed class Fake(
        Func<IReadOnlyList<string>, JsonElement, IReadOnlyList<string>>? validate = null,
        Func<IReadOnlyDictionary<string, object>, IReadOnlyList<string>, JsonElement, IReadOnlyDictionary<string, object>?>? rewrite = null) : IDataStepKind
    {
        public IReadOnlyList<string> Validate(IReadOnlyList<string> fields, JsonElement with) => validate?.Invoke(fields, with) ?? [];

        public IReadOnlyDictionary<string, object>? Rewrite(IReadOnlyDictionary<string, object> entry, IReadOnlyList<string> fields, JsonElement with) =>
            rewrite?.Invoke(entry, fields, with);
    }

    private static ModuleDataStepKinds KindsWith(IDataStepKind kind, string key = "Shop.tidy")
    {
        var registry = new ModuleDataStepRegistry();
        registry.For(new Mod(key.Split('.')[0])).AddKind(key, kind);
        return registry.Kinds;
    }

    [Fact]
    public void A_split_and_a_convert_parse_with_their_keys_and_a_module_step_with_its_fields_and_with()
    {
        var (manifest, errors) = Run(Steps(Split(), Convert(), Module()), KindsWith(new Fake()));

        manifest.Should().NotBeNull(string.Join("; ", errors));
        manifest!.DataSteps.Select(s => s.Kind).Should().Equal("splitField", "convert", "Shop.tidy");
        var split = manifest.DataSteps[0];
        split.Field.Should().Be("FullName");
        split.Fields.Should().Equal("First", "Last");
        split.Separator.Should().Be(" ");
        var convert = manifest.DataSteps[1];
        convert.Field.Should().Be("Age");
        convert.Map.Should().Equal(new Dictionary<string, string> { ["ten"] = "10" });
        var module = manifest.DataSteps[2];
        module.Fields.Should().Equal("Phone");
        module.With.GetProperty("digits").GetInt32().Should().Be(10);
        errors.Should().BeEmpty("the three steps name four different fields of a type that holds them");
    }

    [Theory]
    [InlineData("""{"id":"split-name","kind":"splitField","type":"person","field":"FullName","into":["First","Last"]}""", "'separator' is required")]
    [InlineData("""{"id":"split-name","kind":"splitField","type":"person","field":"FullName","into":["First","Last"],"separator":""}""", "'separator' is a literal text of 1 to 20 characters")]
    [InlineData("""{"id":"split-name","kind":"splitField","type":"person","field":"FullName","into":["First","Last"],"separator":"123456789012345678901"}""", "'separator' is a literal text of 1 to 20 characters")]
    [InlineData("""{"id":"split-name","kind":"splitField","type":"person","field":"FullName","into":["First"],"separator":" "}""", "'into' is a list of 2 field names")]
    [InlineData("""{"id":"split-name","kind":"splitField","type":"person","field":"FullName","into":["First","Last","Nick"],"separator":" "}""", "'into' is a list of 2 field names")]
    [InlineData("""{"id":"split-name","kind":"splitField","type":"person","field":"FullName","into":["First","first"],"separator":" "}""", "'into' names one field twice")]
    [InlineData("""{"id":"split-name","kind":"splitField","type":"person","field":"FullName","into":["First","La st"],"separator":" "}""", "each of 'into' is a field name")]
    [InlineData("""{"id":"split-name","kind":"splitField","type":"person","field":"FullName","into":["First","Last"],"separator":" ","from":"FullName"}""", "'from' is not a key of a splitField step")]
    [InlineData("""{"id":"split-name","kind":"splitField","type":"person","field":"FullName","into":["First","Last"],"separator":" ","pattern":"\\s+"}""", "'pattern' is not a key of a splitField step")]
    [InlineData("""{"id":"split-name","kind":"splitField","type":"person","field":"FullName","into":"First","separator":" "}""", "'into' is a list of 2 field names")]
    public void A_split_that_misses_a_key_or_holds_a_bad_one_is_refused_by_name(string step, string expected)
    {
        var (manifest, errors) = Run(Steps(step));

        manifest.Should().BeNull();
        errors.Should().NotBeEmpty();
        errors.Should().Contain(e => e.Contains(expected, StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(".")]
    [InlineData("\\n")]
    [InlineData(" ")]
    [InlineData(", ")]
    [InlineData("\\\\s+")]
    [InlineData("(.*)")]
    [InlineData("12345678901234567890")]
    public void A_separator_is_any_literal_text_of_up_to_20_characters_and_is_never_read_as_a_pattern(string separator)
    {
        var (manifest, errors) = Run(Steps(Split(separator: $"\"{separator}\"")));

        manifest.Should().NotBeNull(string.Join("; ", errors));
        manifest!.DataSteps[0].Separator.Should().Be(JsonSerializer.Deserialize<string>($"\"{separator}\""));
    }

    [Theory]
    [InlineData("""{"id":"convert-age","kind":"convert","type":"person","field":"Age"}""", "'map' is required")]
    [InlineData("""{"id":"convert-age","kind":"convert","type":"person","field":"Age","map":["ten"]}""", "'map' is required")]
    [InlineData("""{"id":"convert-age","kind":"convert","type":"person","field":"Age","map":{"ten":10}}""", "each pair of 'map' is text")]
    [InlineData("""{"id":"convert-age","kind":"convert","type":"person","field":"Age","map":{"":"10"}}""", "each pair of 'map' is text")]
    [InlineData("""{"id":"convert-age","kind":"convert","type":"person","field":"Age","map":{"ten":""}}""", "each pair of 'map' is text")]
    [InlineData("""{"id":"convert-age","kind":"convert","type":"person","field":"Age","map":{"ten":"10","10":"11"}}""", "a value of 'map' is also a key")]
    [InlineData("""{"id":"convert-age","kind":"convert","type":"person","field":"Age","map":{"ten":"10","ten":"11"}}""", "'map' holds one key twice")]
    [InlineData("""{"id":"convert-age","kind":"convert","type":"person","field":"Age","map":{},"value":"x"}""", "'value' is not a key of a convert step")]
    public void A_convert_that_misses_a_key_or_holds_a_bad_map_is_refused_by_name(string step, string expected)
    {
        var (manifest, errors) = Run(Steps(step));

        manifest.Should().BeNull();
        errors.Should().Contain(e => e.Contains(expected, StringComparison.Ordinal));
    }

    [Fact]
    public void A_map_of_100_pairs_is_accepted_and_one_of_101_is_not_and_an_empty_one_is_a_plain_retype()
    {
        string Map(int count) => "{" + string.Join(",", Enumerable.Range(0, count).Select(i => $"\"k{i}\":\"{i}\"")) + "}";

        Run(Steps(Convert(map: Map(100)))).Manifest.Should().NotBeNull("the limit itself");
        Run(Steps(Convert(map: "{}"))).Manifest.Should().NotBeNull("a convert with no map reads each value as it is");
        var (manifest, errors) = Run(Steps(Convert(map: Map(101))));
        manifest.Should().BeNull();
        errors.Should().ContainSingle().Which.Should().Contain("more than 100 pairs");
        Run(Steps(Convert(map: $"{{\"{new string('a', 200)}\":\"{new string('1', 200)}\"}}"))).Manifest.Should().NotBeNull("200 characters is the limit");
        Run(Steps(Convert(map: $"{{\"{new string('a', 201)}\":\"1\"}}"))).Manifest.Should().BeNull();
    }

    [Theory]
    [InlineData("""["Phone"]""", null, true)]
    [InlineData("""["Phone","Bio"]""", """{}""", true)]
    [InlineData("""[]""", null, false)]
    [InlineData("""["Phone","phone"]""", null, false)]
    [InlineData("""["A","B","C","D","E","F","G","H","I","J","K"]""", null, false)]
    [InlineData("""["Phone"]""", """["x"]""", false)]
    [InlineData("""["Phone"]""", "\"x\"", false)]
    public void A_module_step_takes_one_to_ten_distinct_fields_and_an_object_for_with(string fields, string? with, bool accepted)
    {
        var (manifest, _) = Run(Steps(Module(fields: fields, with: with)), KindsWith(new Fake()));

        (manifest is not null).Should().Be(accepted);
    }

    [Fact]
    public void A_with_object_of_4000_characters_is_accepted_and_one_of_4001_is_not_and_a_module_step_takes_no_other_key()
    {
        string With(int length) => $"{{\"a\":\"{new string('x', length - 8)}\"}}";

        Run(Steps(Module(with: With(4000))), KindsWith(new Fake())).Manifest.Should().NotBeNull("the limit itself");
        Run(Steps(Module(with: With(4000).Replace("{", "{ ").Replace("}", " }").Replace(":", " : "))), KindsWith(new Fake())).Manifest
            .Should().NotBeNull("the limit is on the compact text, so the spacing of the file does not move it");
        var (manifest, errors) = Run(Steps(Module(with: With(4001))), KindsWith(new Fake()));
        manifest.Should().BeNull();
        errors.Should().ContainSingle().Which.Should().Contain("'with' is at most 4000 characters");

        var (extra, extraErrors) = Run(Steps("""{"id":"tidy-phone","kind":"Shop.tidy","type":"person","fields":["Phone"],"value":"x"}"""));
        extra.Should().BeNull();
        extraErrors.Should().ContainSingle().Which.Should().Contain("'value' is not a key of a Shop.tidy step").And.Contain("id, kind, type, fields, with");
    }

    [Fact]
    public void A_kind_without_a_dot_that_core_does_not_have_is_refused_by_name_and_the_message_lists_the_kinds()
    {
        var (manifest, errors) = Run(Steps("""{"id":"tidy-phone","kind":"tidy","type":"person","fields":["Phone"]}"""));

        manifest.Should().BeNull();
        errors.Should().ContainSingle().Which.Should().Contain("'tidy' is not a data step kind")
            .And.Contain("convert").And.Contain("renameField").And.Contain("setDefault").And.Contain("splitField").And.Contain("Module.kind");
    }

    [Fact]
    public void A_split_into_two_declared_text_fields_of_a_type_that_no_longer_holds_the_source_is_clean()
    {
        Run(Steps(Split()), null).Errors.Should().BeEmpty();
        Run(Steps(Split(into: """["Bio","Phone"]"""))).Errors.Should().BeEmpty("a text field is a target as much as a string one");
    }

    [Theory]
    [InlineData("""{"id":"split-name","kind":"splitField","type":"person","field":"Last","into":["First","Phone"],"separator":" "}""", "'Last' is still a field of 'person'")]
    [InlineData("""{"id":"split-name","kind":"splitField","type":"person","field":"FullName","into":["First","Missing"],"separator":" "}""", "'Missing' is not a field of 'person'")]
    [InlineData("""{"id":"split-name","kind":"splitField","type":"person","field":"FullName","into":["First","Age"],"separator":" "}""", "'Age' is a int field")]
    [InlineData("""{"id":"split-name","kind":"splitField","type":"person","field":"FullName","into":["First","Tags"],"separator":" "}""", "'Tags' is a string list field")]
    [InlineData("""{"id":"split-name","kind":"splitField","type":"person","field":"FullName","into":["First","Nick"],"separator":" "}""", "'Nick' is Hidden")]
    [InlineData("""{"id":"split-name","kind":"splitField","type":"person","field":"FullName","into":["First","Key"],"separator":" "}""", "'Key' holds a token")]
    [InlineData("""{"id":"split-name","kind":"splitField","type":"person","field":"FullName","into":["First","Doubled"],"separator":" "}""", "'Doubled' is computed")]
    [InlineData("""{"id":"split-name","kind":"splitField","type":"person","field":"FullName","into":["First","Slug"],"separator":" "}""", "'Slug' is named by")]
    [InlineData("""{"id":"split-name","kind":"splitField","type":"person","field":"FullName","into":["First","fullname"],"separator":" "}""", "three names, and fields are matched ignoring case")]
    [InlineData("""{"id":"split-name","kind":"splitField","type":"nobody","field":"FullName","into":["First","Last"],"separator":" "}""", "'nobody' is not a content type of this file's contentTypes section")]
    public void A_split_whose_source_is_still_declared_or_whose_targets_are_not_public_text_is_refused_by_step_id(string step, string expected)
    {
        var (manifest, errors) = Run(Steps(step));

        manifest.Should().NotBeNull();
        errors.Should().NotBeEmpty();
        errors.Should().OnlyContain(e => e.Contains("'split-name'", StringComparison.Ordinal));
        errors.Should().Contain(e => e.Contains(expected, StringComparison.Ordinal));
    }

    [Fact]
    public void A_convert_of_a_field_with_a_type_a_convert_can_give_is_clean_for_a_number_and_for_a_choice()
    {
        Run(Steps(Convert())).Errors.Should().BeEmpty();
        Run(Steps(Convert(field: "Level", map: """{"hi":"high","lo":"low"}"""))).Errors.Should().BeEmpty();
    }

    [Fact]
    public void A_convert_or_a_module_step_on_a_field_that_is_not_public_is_refused_and_the_error_holds_no_value()
    {
        var kinds = KindsWith(new Fake());

        var convert = Run(Steps(Convert(field: "Nick", map: """{"secret-guess-sentinel":"10"}""")), kinds).Errors;
        var module = Run(Steps(Module(fields: """["Nick"]""")), kinds).Errors;

        convert.Should().ContainSingle().Which.Should().Contain("'convert-age'").And.Contain("'Nick' is Hidden in this file").And.Contain("would report counts of its values");
        module.Should().ContainSingle().Which.Should().Contain("'tidy-phone'").And.Contain("'Nick' is Hidden in this file").And.Contain("module step");
        string.Join(' ', convert.Concat(module)).Should().NotContain("sentinel");
    }

    [Theory]
    [InlineData("Missing", """{}""", "'Missing' is not a field of 'person'")]
    [InlineData("Tags", """{}""", "'Tags' is a list")]
    [InlineData("Key", """{}""", "'Key' holds a token")]
    [InlineData("Doubled", """{}""", "'Doubled' is computed")]
    [InlineData("Slug", """{}""", "'Slug' is named by")]
    public void A_convert_of_a_field_that_is_missing_a_list_a_token_computed_or_named_by_a_rule_is_refused(string field, string map, string expected)
    {
        var (manifest, errors) = Run(Steps(Convert(field: field, map: map)));

        manifest.Should().NotBeNull();
        errors.Should().NotBeEmpty();
        errors.Should().OnlyContain(e => e.Contains("'convert-age'", StringComparison.Ordinal));
        errors.Should().Contain(e => e.Contains(expected, StringComparison.Ordinal));
    }

    [Fact]
    public void A_convert_map_value_that_is_not_a_value_of_the_new_type_is_refused_and_the_error_holds_no_value()
    {
        var (_, number) = Run(Steps(Convert(map: """{"ten":"10","many":"not-a-number-sentinel"}""")));
        var (_, choice) = Run(Steps(Convert(field: "Level", map: """{"hi":"high","mid":"medium-sentinel"}""")));

        number.Should().ContainSingle().Which.Should().Contain("1 value(s) of the map are not values of type 'int'");
        choice.Should().ContainSingle().Which.Should().Contain("1 value(s) of the map are not values of type 'choice'").And.Contain("one of its options");
        string.Join(' ', number.Concat(choice)).Should().NotContain("sentinel", "an error never holds a value of the file");
    }

    [Fact]
    public void A_split_a_convert_or_a_module_step_after_a_step_on_a_field_it_names_is_refused_with_both_ids()
    {
        var kinds = KindsWith(new Fake());

        var afterRename = Run(Steps(Rename("rename-phone", "Cell", "Phone"), Module()), kinds).Errors;
        var afterDefault = Run(Steps(Default("default-phone", "Phone"), Convert(id: "convert-phone", field: "Phone", map: "{}")), kinds).Errors;
        var afterSplit = Run(Steps(Split(), Module(fields: """["Last"]""")), kinds).Errors;
        var clean = Run(Steps(Module(), Convert()), kinds).Errors;

        afterRename.Should().Contain(e => e.Contains("'tidy-phone'") && e.Contains("'rename-phone'") && e.Contains("two versions"));
        afterDefault.Should().Contain(e => e.Contains("'convert-phone'") && e.Contains("'default-phone'"));
        afterSplit.Should().Contain(e => e.Contains("'tidy-phone'") && e.Contains("'split-name'"));
        clean.Should().BeEmpty("steps on other fields are not ordered by anything");
    }

    [Fact]
    public void A_rename_or_a_default_after_a_split_of_the_field_it_names_is_refused_since_the_split_moves_the_values_away()
    {
        var afterSplitRename = Run(Steps(Split(), Rename("rename-full", "FullName", "Phone"))).Errors;
        var afterSplitDefault = Run(Steps(Split(), Default("default-first", "First"))).Errors;
        var unrelated = Run(Steps(Split(), Rename("rename-cell", "Cell", "Phone"))).Errors;

        afterSplitRename.Should().Contain(e => e.Contains("'rename-full'") && e.Contains("'split-name'") && e.Contains("two versions"));
        afterSplitDefault.Should().Contain(e => e.Contains("'default-first'") && e.Contains("'split-name'") && e.Contains("two versions"));
        unrelated.Should().NotContain(e => e.Contains("two versions"), "a step on other fields is not ordered by the split");
    }

    [Fact]
    public void A_split_into_a_target_that_is_not_public_says_a_split_and_not_a_rename_is_why()
    {
        var (_, errors) = Run(Steps("""{"id":"split-name","kind":"splitField","type":"person","field":"FullName","into":["First","Nick"],"separator":" "}"""));

        errors.Should().ContainSingle().Which.Should().Contain("'Nick' is Hidden in this file").And.Contain("only a Public field is a target").And.NotContain("renamed");
    }

    [Fact]
    public void A_default_after_a_convert_on_the_same_field_is_not_refused_since_it_can_only_find_fewer_entries_than_counted()
    {
        Run(Steps(Convert(id: "convert-phone", field: "Phone", map: "{}"), Default("default-phone", "Phone"))).Errors.Should().BeEmpty();
    }

    private static List<string> Installed(string steps, string installedFields, string incomingFields)
    {
        var listed = PackageManifest.Parse(Read(Document(steps)), Sections).Manifest!.DataSteps;
        string Section(string fields) => "{\"version\":1,\"contentTypes\":{\"person\":{\"displayName\":\"Person\",\"fields\":[" + fields + "]}}}";
        var installed = ConfigDocument.Parse(Read(Section(installedFields)), Known);
        var incoming = ConfigDocument.Parse(Read(Section(incomingFields)), Known);
        return DataStepRules.AgainstInstalled(listed, installed, incoming);
    }

    private const string TextField = """{"name":"FullName","displayName":"FullName","type":"string"}""";
    private const string NewFields = """{"name":"First","displayName":"First","type":"string"},{"name":"Last","displayName":"Last","type":"string"}""";

    [Fact]
    public void A_split_whose_source_is_not_public_text_in_the_installed_file_is_refused()
    {
        Installed(Steps(Split()), TextField, NewFields).Should().BeEmpty("the control: a Public string field is a source");
        Installed(Steps(Split()), TextField.Replace("\"string\"", "\"string\",\"sensitivity\":\"Hidden\""), NewFields)
            .Should().ContainSingle().Which.Should().Contain("'FullName' is Hidden in the installed file");
        Installed(Steps(Split()), TextField.Replace("\"string\"", "\"int\""), NewFields)
            .Should().ContainSingle().Which.Should().Contain("'FullName' is a int field in the installed file");
        Installed(Steps(Split()), TextField.Replace("\"string\"", "\"token\""), NewFields).Should().Contain(e => e.Contains("holds a token in the installed file"));
        Installed(Steps(Split()), """{"name":"Other","displayName":"Other","type":"int"}""", NewFields)
            .Should().BeEmpty("a source the installed file does not hold has no entries to split");
    }

    [Fact]
    public void A_convert_or_a_module_step_on_a_field_that_is_not_public_in_the_installed_file_is_refused()
    {
        const string hidden = """{"name":"Age","displayName":"Age","type":"string","sensitivity":"Hidden"}""";
        const string now = """{"name":"Age","displayName":"Age","type":"int"}""";

        Installed(Steps(Convert()), hidden, now).Should().ContainSingle().Which.Should().Contain("'Age' is Hidden in the installed file");
        Installed(Steps(Module(fields: """["Age"]""")), hidden, now).Should().ContainSingle().Which.Should().Contain("'Age' is Hidden in the installed file");
        Installed(Steps(Convert()), hidden.Replace(",\"sensitivity\":\"Hidden\"", string.Empty), now).Should().BeEmpty("the control: a Public field is read");
    }

    [Fact]
    public void A_convert_of_a_list_or_of_a_type_a_convert_does_not_read_in_the_installed_file_is_refused()
    {
        const string now = """{"name":"Age","displayName":"Age","type":"int"}""";

        Installed(Steps(Convert()), """{"name":"Age","displayName":"Age","type":"string"}""", now).Should().BeEmpty("the control: a string reads");
        Installed(Steps(Convert()), """{"name":"Age","displayName":"Age","type":"string","multiple":true}""", now)
            .Should().ContainSingle().Which.Should().Contain("'Age' is a list in the installed file");
        Installed(Steps(Convert()), """{"name":"Age","displayName":"Age","type":"array"}""", now)
            .Should().ContainSingle().Which.Should().Contain("'Age' is a array field in the installed file");
    }

    [Fact]
    public void A_module_step_names_a_kind_the_server_must_have_and_without_it_is_refused_by_name()
    {
        var withoutAny = Run(Steps(Module()), null).Errors;
        var withOther = Run(Steps(Module()), KindsWith(new Fake(), "Other.tidy")).Errors;
        var present = Run(Steps(Module()), KindsWith(new Fake())).Errors;

        withoutAny.Should().ContainSingle().Which.Should().Contain("'tidy-phone'").And.Contain("no module on this server adds the data step kind 'Shop.tidy'");
        withOther.Should().ContainSingle().Which.Should().Contain("no module on this server adds");
        present.Should().BeEmpty();
    }

    [Theory]
    [InlineData("""["Missing"]""", "'Missing' is not a field of 'person'")]
    [InlineData("""["Tags"]""", "'Tags' holds a list")]
    [InlineData("""["Key"]""", "'Key' holds a token")]
    [InlineData("""["Doubled"]""", "'Doubled' is computed")]
    [InlineData("""["Slug"]""", "'Slug' is named by")]
    public void A_module_steps_fields_are_held_to_what_a_rename_and_a_default_are_held_to(string fields, string expected)
    {
        var errors = Run(Steps(Module(fields: fields)), KindsWith(new Fake())).Errors;

        errors.Should().NotBeEmpty();
        errors.Should().OnlyContain(e => e.Contains("'tidy-phone'", StringComparison.Ordinal));
        errors.Should().Contain(e => e.Contains(expected, StringComparison.Ordinal));
    }

    [Fact]
    public void A_module_check_gets_the_fields_and_with_and_its_sentences_are_named_by_step_cut_masked_and_at_most_five()
    {
        string[]? seenFields = null;
        JsonElement seenWith = default;
        var kinds = KindsWith(new Fake((fields, with) =>
        {
            seenFields = [.. fields];
            seenWith = with;
            return [.. Enumerable.Range(0, 8).Select(i => $"problem {i} with {Secret} " + new string('x', 1000))];
        }));

        var errors = Run(Steps(Module()), kinds).Errors;

        seenFields.Should().Equal("Phone");
        seenWith.GetProperty("digits").GetInt32().Should().Be(10);
        errors.Should().HaveCount(5, "a kind may report at most five problems");
        errors.Should().OnlyContain(e => e.StartsWith("Data step 'tidy-phone': problem", StringComparison.Ordinal) && e.Length < 400);
        errors.Should().NotContain(e => e.Contains("hunter2", StringComparison.Ordinal), "a credential in a sentence is masked");
    }

    [Fact]
    public void A_module_step_with_no_with_is_checked_with_an_empty_object()
    {
        JsonElement seen = default;
        var kinds = KindsWith(new Fake((_, with) =>
        {
            seen = with;
            return [];
        }));

        Run(Steps(Module(with: null)), kinds).Errors.Should().BeEmpty();

        seen.ValueKind.Should().Be(JsonValueKind.Object);
        seen.EnumerateObject().Should().BeEmpty();
    }

    [Fact]
    public void A_module_check_that_throws_gives_a_fixed_sentence_and_the_log_holds_the_type_and_not_the_text()
    {
        var lines = new List<string>();
        var previous = Serilog.Log.Logger;
        Serilog.Log.Logger = new Serilog.LoggerConfiguration().WriteTo.Sink(new Lines(lines)).CreateLogger();
        List<string> errors;
        try
        {
            errors = Run(Steps(Module()), KindsWith(new Fake((_, _) => throw new InvalidOperationException(Secret)))).Errors;
        }
        finally
        {
            Serilog.Log.Logger = previous;
        }

        errors.Should().ContainSingle().Which.Should().Be("Data step 'tidy-phone': the module's check of this step ended with an error, and its text is not shown.");
        lines.Should().ContainSingle().Which.Should().Contain("InvalidOperationException").And.Contain("Shop.tidy");
        lines.Should().NotContain(l => l.Contains("hunter2", StringComparison.Ordinal));
    }

    private sealed class Lines(List<string> lines) : Serilog.Core.ILogEventSink
    {
        public void Emit(Serilog.Events.LogEvent logEvent) => lines.Add(logEvent.RenderMessage() + (logEvent.Exception?.Message ?? string.Empty));
    }
}
