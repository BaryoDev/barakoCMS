using System.Text.Json;
using barakoCMS.Features.Config.Packages;
using barakoCMS.Models;
using FluentAssertions;

namespace BarakoCMS.Tests.Features.Config.Packages;

/// <summary>
/// What a split and a convert do to the data of one entry, case by case, and that doing either again finds nothing to do
/// (#1204). No database.
/// </summary>
public class DataStepKindsRewriteTests
{
    private static JsonElement Json(string text) => JsonDocument.Parse(text).RootElement.Clone();

    private static Dictionary<string, object> Entry(params (string Key, object Value)[] pairs) => pairs.ToDictionary(p => p.Key, p => p.Value);

    private static Dictionary<string, object>? Split(Dictionary<string, object> data, string separator = " ") =>
        DataStepRewrite.Split(data, "FullName", "First", "Last", separator);

    [Fact]
    public void A_split_cuts_at_the_separator_writes_both_sides_and_drops_the_source_and_leaves_the_input_alone()
    {
        var data = Entry(("FullName", "Ada Lovelace"), ("Title", "t"));

        var rewritten = Split(data);

        rewritten.Should().Equal(Entry(("Title", "t"), ("First", "Ada"), ("Last", "Lovelace")));
        data.Keys.Should().BeEquivalentTo("FullName", "Title");
    }

    [Fact]
    public void A_text_with_no_separator_goes_whole_to_the_first_field_and_the_second_is_not_written()
    {
        Split(Entry(("FullName", "Madonna"))).Should().Equal(Entry(("First", "Madonna")));
    }

    [Fact]
    public void A_text_with_more_than_one_separator_is_cut_at_the_first_and_the_rest_goes_to_the_second_with_its_separators()
    {
        Split(Entry(("FullName", "Ada King  Lovelace"))).Should().Equal(Entry(("First", "Ada"), ("Last", "King  Lovelace")));
    }

    [Fact]
    public void A_side_that_is_empty_is_not_written_and_the_source_is_still_dropped()
    {
        Split(Entry(("FullName", " Lovelace"))).Should().Equal(Entry(("Last", "Lovelace")), "nothing before the separator");
        Split(Entry(("FullName", "Ada "))).Should().Equal(Entry(("First", "Ada")), "nothing after it");
        Split(Entry(("FullName", " "))).Should().BeEmpty("a text of the separator alone leaves both sides empty and still moves out of the old field");
        Split(Entry(("FullName", "Ada  Lovelace"))).Should().Equal(Entry(("First", "Ada"), ("Last", " Lovelace")), "only the first separator is cut");
    }

    [Fact]
    public void A_target_that_already_holds_a_value_keeps_it_and_the_other_side_is_still_written()
    {
        var kept = Split(Entry(("FullName", "Ada Lovelace"), ("First", "Augusta")));
        var both = Split(Entry(("FullName", "Ada Lovelace"), ("First", "Augusta"), ("Last", "King")));

        kept.Should().Equal(Entry(("First", "Augusta"), ("Last", "Lovelace")));
        both.Should().Equal(Entry(("First", "Augusta"), ("Last", "King")), "the old text is dropped and neither target is touched");
    }

    [Fact]
    public void A_target_that_holds_a_null_is_written_under_the_spelling_the_entry_has()
    {
        var rewritten = Split(Entry(("FullName", "Ada Lovelace"), ("first", Json("null"))));

        rewritten.Should().Equal(Entry(("first", "Ada"), ("Last", "Lovelace")));
    }

    [Theory]
    [InlineData(".", "a.b", "a", "b")]
    [InlineData(".", "a-b", "a-b", null)]
    [InlineData("\\s+", "a b", "a b", null)]
    [InlineData("\\s+", "a\\s+b", "a", "b")]
    [InlineData("(.*)", "x(.*)y", "x", "y")]
    [InlineData("::", "a::b::c", "a", "b::c")]
    [InlineData("\n", "line one\nline two", "line one", "line two")]
    public void The_separator_is_a_literal_and_never_a_pattern(string separator, string text, string first, string? last)
    {
        var rewritten = Split(Entry(("FullName", text)), separator);

        var expected = last is null ? Entry(("First", first)) : Entry(("First", first), ("Last", last));
        rewritten.Should().Equal(expected);
    }

    [Fact]
    public void An_entry_whose_source_is_not_a_non_empty_text_is_left_alone()
    {
        Split(Entry(("Title", "t"))).Should().BeNull("no source");
        Split(Entry(("FullName", Json("null")))).Should().BeNull("a null");
        Split(Entry(("FullName", ""))).Should().BeNull("an empty text");
        Split(Entry(("FullName", 12))).Should().BeNull("a number");
        Split(Entry(("FullName", Json("12")))).Should().BeNull("a number as stored");
        Split(Entry(("FullName", Json("[\"a b\"]")))).Should().BeNull("a list");
    }

    [Fact]
    public void A_source_stored_as_json_text_in_another_case_is_split_the_same()
    {
        var rewritten = Split(Entry(("FULLNAME", Json("\"Ada Lovelace\""))));

        rewritten.Should().Equal(Entry(("First", "Ada"), ("Last", "Lovelace")));
    }

    [Fact]
    public void A_split_run_over_what_it_wrote_finds_nothing()
    {
        var once = Split(Entry(("FullName", "Ada Lovelace")));

        Split(once!).Should().BeNull();
    }

    private static void NothingTo((Dictionary<string, object>? Data, bool Lost) result, bool lost, string because = "")
    {
        result.Data.Should().BeNull(because);
        result.Lost.Should().Be(lost, because);
    }

    private static FieldChange Change(string type, Dictionary<string, string>? map = null, params string[] options) => new()
    {
        ToType = type,
        Mapping = map,
        Options = options.Length == 0 ? null : [.. options.Select(o => new FieldOption { Value = o, Label = o })],
    };

    [Fact]
    public void A_convert_reads_the_stored_text_through_the_map_and_writes_a_value_of_the_new_type()
    {
        var change = Change("int", new() { ["ten"] = "10" });

        var mapped = DataStepRewrite.Convert(Entry(("Age", "ten"), ("Title", "t")), "Age", change);
        var plain = DataStepRewrite.Convert(Entry(("Age", "42")), "Age", change);

        mapped.Data.Should().Equal(Entry(("Age", 10L), ("Title", "t")), "the map is looked up first");
        mapped.Lost.Should().BeFalse();
        plain.Data.Should().Equal(Entry(("Age", 42L)), "a value the map does not name is read as it is");
        plain.Lost.Should().BeFalse();
    }

    [Fact]
    public void A_convert_of_a_value_that_does_not_become_a_value_of_the_new_type_is_lost_and_changes_nothing()
    {
        var change = Change("int", new() { ["ten"] = "10" });

        NothingTo(DataStepRewrite.Convert(Entry(("Age", "abc")), "Age", change), true);
        NothingTo(DataStepRewrite.Convert(Entry(("Age", "4.5")), "Age", change), true);
        NothingTo(DataStepRewrite.Convert(Entry(("Age", Json("[1]"))), "Age", change), true, "a list is not one value");
        NothingTo(DataStepRewrite.Convert(Entry(("Age", Json("{\"a\":1}"))), "Age", change), true, "nor is an object");
    }

    [Fact]
    public void A_convert_to_a_choice_takes_a_mapped_value_that_is_an_option_and_loses_one_that_is_not()
    {
        var change = Change("choice", new() { ["hi"] = "high" }, "low", "high");

        DataStepRewrite.Convert(Entry(("Level", "hi")), "Level", change).Data.Should().Equal(Entry(("Level", "high")));
        NothingTo(DataStepRewrite.Convert(Entry(("Level", "low")), "Level", change), false, "already an option, so already what it should be");
        NothingTo(DataStepRewrite.Convert(Entry(("Level", "medium")), "Level", change), true);
    }

    [Fact]
    public void A_convert_to_a_boolean_or_a_decimal_or_a_string_reads_the_text_as_that_type()
    {
        DataStepRewrite.Convert(Entry(("Ok", "yes")), "Ok", Change("bool", new() { ["yes"] = "true" })).Data.Should().Equal(Entry(("Ok", true)));
        DataStepRewrite.Convert(Entry(("Price", "1.5")), "Price", Change("decimal")).Data.Should().Equal(Entry(("Price", 1.5m)));
        DataStepRewrite.Convert(Entry(("Code", "a")), "Code", Change("string", new() { ["a"] = "b" })).Data.Should().Equal(Entry(("Code", "b")));
    }

    [Fact]
    public void A_value_that_is_already_what_the_convert_would_write_is_nothing_to_do_so_a_run_over_what_it_wrote_finds_nothing()
    {
        var change = Change("int", new() { ["ten"] = "10" });

        NothingTo(DataStepRewrite.Convert(Entry(("Age", Json("10"))), "Age", change), false, "a stored number that reads as itself");
        var once = DataStepRewrite.Convert(Entry(("Age", "ten")), "Age", change).Data;
        NothingTo(DataStepRewrite.Convert(once!, "Age", change), false);
    }

    [Fact]
    public void An_entry_with_no_value_or_a_null_under_the_field_is_nothing_to_do_and_not_lost()
    {
        var change = Change("int");

        NothingTo(DataStepRewrite.Convert(Entry(("Title", "t")), "Age", change), false);
        NothingTo(DataStepRewrite.Convert(Entry(("Age", Json("null"))), "Age", change), false);
    }

    [Fact]
    public void A_convert_writes_under_the_spelling_the_entry_has_and_leaves_the_input_alone()
    {
        var data = Entry(("AGE", "7"));

        var result = DataStepRewrite.Convert(data, "Age", Change("int"));

        result.Data.Should().Equal(Entry(("AGE", 7L)));
        data["AGE"].Should().Be("7");
    }
}
