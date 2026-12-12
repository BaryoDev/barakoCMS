using System.Text.Json;
using barakoCMS.Features.Config.Packages;
using FluentAssertions;

namespace BarakoCMS.Tests.Features.Config.Packages;

/// <summary>What a data step does to the data of one entry, and that doing it again finds nothing to do (#1204). No database.</summary>
public class DataStepRewriteTests
{
    private static JsonElement Json(string text) => JsonDocument.Parse(text).RootElement.Clone();

    [Fact]
    public void A_rename_moves_the_value_and_drops_the_old_key()
    {
        var data = new Dictionary<string, object> { ["Title"] = "t", ["OldName"] = "x" };

        var rewritten = DataStepRewrite.Rename(data, "OldName", "NewName");

        rewritten.Should().NotBeNull();
        rewritten!.Keys.Should().BeEquivalentTo("Title", "NewName");
        rewritten["NewName"].Should().Be("x");
        data.Keys.Should().BeEquivalentTo("Title", "OldName");
    }

    [Fact]
    public void A_rename_keeps_a_value_already_under_the_new_name_and_drops_the_old_one()
    {
        var data = new Dictionary<string, object> { ["OldName"] = "old", ["NewName"] = "keep" };

        var rewritten = DataStepRewrite.Rename(data, "OldName", "NewName");

        rewritten.Should().Equal(new Dictionary<string, object> { ["NewName"] = "keep" });
    }

    [Fact]
    public void A_rename_replaces_a_null_under_the_new_name_and_keeps_the_spelling_of_that_key()
    {
        var data = new Dictionary<string, object> { ["OLDNAME"] = "old", ["newName"] = Json("null") };

        var rewritten = DataStepRewrite.Rename(data, "OldName", "NewName");

        rewritten.Should().Equal(new Dictionary<string, object> { ["newName"] = "old" });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_rename_of_an_entry_with_no_value_under_the_old_name_is_nothing_to_do(bool oldKeyHoldsNull)
    {
        var data = new Dictionary<string, object> { ["Title"] = "t" };
        if (oldKeyHoldsNull)
        {
            data["OldName"] = Json("null");
        }

        DataStepRewrite.Rename(data, "OldName", "NewName").Should().BeNull();
    }

    [Fact]
    public void A_rename_run_over_what_it_wrote_finds_nothing()
    {
        var data = new Dictionary<string, object> { ["OldName"] = "x" };

        var once = DataStepRewrite.Rename(data, "OldName", "NewName");

        once.Should().NotBeNull();
        DataStepRewrite.Rename(once!, "OldName", "NewName").Should().BeNull();
    }

    [Fact]
    public void A_default_is_set_where_the_entry_holds_none_and_the_spelling_of_a_null_key_stays()
    {
        var none = new Dictionary<string, object> { ["Title"] = "t" };
        var empty = new Dictionary<string, object> { ["level"] = Json("null") };

        DataStepRewrite.SetDefault(none, "Level", "low")!["Level"].Should().Be("low");
        DataStepRewrite.SetDefault(empty, "Level", "low").Should().Equal(new Dictionary<string, object> { ["level"] = "low" });
    }

    [Theory]
    [InlineData("")]
    [InlineData("high")]
    public void A_default_is_not_set_where_the_entry_holds_a_value_even_an_empty_string(string held)
    {
        var data = new Dictionary<string, object> { ["Level"] = held };

        DataStepRewrite.SetDefault(data, "Level", "low").Should().BeNull();
    }

    [Fact]
    public void A_default_run_over_what_it_wrote_finds_nothing()
    {
        var once = DataStepRewrite.SetDefault(new Dictionary<string, object>(), "Level", "low");

        once.Should().NotBeNull();
        DataStepRewrite.SetDefault(once!, "Level", "other").Should().BeNull();
    }

    [Theory]
    [InlineData("\"low\"", typeof(string))]
    [InlineData("true", typeof(bool))]
    [InlineData("7", typeof(long))]
    [InlineData("7.25", typeof(decimal))]
    public void A_default_is_stored_as_a_plain_value_and_not_as_a_reference_into_the_file(string json, Type expected) =>
        DataStepRewrite.ValueOf(Json(json)).Should().BeOfType(expected);
}
