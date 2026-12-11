using System.Globalization;
using System.Text.Json;
using barakoCMS.Features.Workflows;
using barakoCMS.Models;
using FluentAssertions;

namespace BarakoCMS.Tests.Features.Workflows;

/// <summary>
/// How the entry field wait reads a value: compared by the field's declared type, fingerprinted for
/// the change form, and checked at save. No host, so each rule is read off its own input.
/// </summary>
public class EntryFieldValuesTests
{
    private static FieldDefinition Field(string type, bool multiple = false) =>
        new() { Name = "F", DisplayName = "F", Type = type, Multiple = multiple };

    [Theory]
    [InlineData("int", 1, "1.0", true)]
    [InlineData("int", 1, "2", false)]
    [InlineData("int", "1", "01", true)]
    [InlineData("decimal", "1.50", "1.5", true)]
    [InlineData("decimal", "1.5", "1,5", false)]
    [InlineData("money", 12.5, "12.50", true)]
    [InlineData("money", 12.5, "12.51", false)]
    [InlineData("bool", true, "TRUE", true)]
    [InlineData("bool", true, "false", false)]
    [InlineData("bool", "True", "true", true)]
    [InlineData("uuid", "AAAAAAAA-BBBB-CCCC-DDDD-EEEEEEEEEEEE", "{aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee}", true)]
    [InlineData("uuid", "aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee", "aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeef", false)]
    [InlineData("datetime", "2026-12-11T10:00:00+02:00", "2026-12-11T08:00:00Z", true)]
    [InlineData("datetime", "2026-12-11T10:00:00+02:00", "2026-12-11T10:00:00Z", false)]
    [InlineData("datetime", "2026-12-11T10:00:00.5+02:00", "2026-12-11T08:00:00.5Z", true)]
    [InlineData("datetime", "2026-12-11", "2026-12-11T00:00:00Z", true)]
    [InlineData("date", "2026-12-11", "2026-12-11", true)]
    [InlineData("date", "2026-12-11", "2026-12-12", false)]
    [InlineData("string", "Paid", "Paid", true)]
    [InlineData("string", "Paid", "paid", false)]
    [InlineData("string", "Paid", "Paid ", false)]
    [InlineData("choice", "Open", "open", false)]
    [InlineData("email", "a@example.com", "A@example.com", false)]
    public void Values_compare_by_the_field_type(string type, object stored, string literal, bool equal)
    {
        EntryFieldValues.Holds(Field(type), stored, literal).Should().Be(equal);
    }

    [Theory]
    [InlineData("int", "1", "1.0", true)]
    [InlineData("int", "2", "1.0", false)]
    [InlineData("bool", "true", "TRUE", true)]
    [InlineData("string", "\"Paid\"", "Paid", true)]
    [InlineData("string", "\"Paid\"", "paid", false)]
    public void A_value_read_back_from_stored_json_compares_as_the_plain_one_does(string type, string json, string literal, bool equal)
    {
        using var document = JsonDocument.Parse(json);

        EntryFieldValues.Holds(Field(type), document.RootElement.Clone(), literal).Should().Be(equal);
    }

    /// <summary>
    /// A date or a datetime is written out in ISO 8601 and nothing the clock or the culture could fill
    /// in: "10:00" would otherwise be today at ten, and "12/11" a day that depends on the culture. Run
    /// under two cultures, one with another calendar.
    /// </summary>
    [Theory]
    [InlineData("en-US")]
    [InlineData("th-TH")]
    [InlineData("de-DE")]
    public void A_literal_that_is_not_ISO_8601_is_no_value_of_a_date_or_datetime_in_any_culture(string culture)
    {
        var before = CultureInfo.CurrentCulture;
        CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo(culture);
        try
        {
            foreach (var type in new[] { "date", "datetime" })
            {
                foreach (var literal in new[] { "10:00", "12/11", "11.12.2026", "Dec 11 2026", "tomorrow", "" })
                {
                    EntryFieldValues.Canonical(EntryFieldValues.ComparisonOf(Field(type))!.Value, literal)
                        .Should().BeNull($"'{literal}' is not a {type} under {culture}");
                }
            }

            var datetime = EntryFieldValues.ComparisonOf(Field("datetime"))!.Value;
            EntryFieldValues.Canonical(datetime, "2026-12-11T10:00:00+02:00")
                .Should().Be(EntryFieldValues.Canonical(datetime, "2026-12-11T08:00:00Z"));
            EntryFieldValues.Canonical(EntryFieldValues.ComparisonOf(Field("date"))!.Value, "2026-12-11").Should().Be("2026-12-11");
        }
        finally
        {
            CultureInfo.CurrentCulture = before;
        }
    }

    [Fact]
    public void A_field_with_no_value_holds_no_literal()
    {
        EntryFieldValues.Holds(Field("string"), null, "Paid").Should().BeFalse();
        EntryFieldValues.Holds(Field("int"), null, "0").Should().BeFalse();
    }

    [Theory]
    [InlineData("time")]
    [InlineData("json")]
    [InlineData("object")]
    [InlineData("array")]
    [InlineData("reference")]
    [InlineData("geopoint")]
    [InlineData("file")]
    [InlineData("inlineimage")]
    [InlineData("richtext")]
    public void A_type_with_no_one_written_form_can_only_be_waited_on_for_a_change(string type)
    {
        EntryFieldValues.ComparisonOf(Field(type)).Should().BeNull();
    }

    [Fact]
    public void A_field_holding_several_values_and_a_rollup_can_only_be_waited_on_for_a_change()
    {
        EntryFieldValues.ComparisonOf(Field("choice", multiple: true)).Should().BeNull();

        var rollup = Field("int");
        rollup.Rollup = new RollupDefinition { From = "line", Via = "order", Fn = "count" };
        EntryFieldValues.ComparisonOf(rollup).Should().BeNull();

        EntryFieldValues.ComparisonOf(Field("int")).Should().NotBeNull();
    }

    [Fact]
    public void Absent_and_null_are_one_value_and_an_empty_text_is_another()
    {
        var field = Field("string");
        var absent = EntryFieldValues.ValueOf(new Content { Data = new() }, "F");
        var nothing = EntryFieldValues.ValueOf(new Content { Data = new() { ["F"] = null! } }, "F");

        absent.Should().BeNull();
        nothing.Should().BeNull();
        EntryFieldValues.Fingerprint(field, absent).Should().Be(EntryFieldValues.Fingerprint(field, nothing));
        EntryFieldValues.Fingerprint(field, "").Should().NotBe(EntryFieldValues.Fingerprint(field, absent));
    }

    [Fact]
    public void A_fingerprint_follows_the_comparison_and_never_holds_the_value()
    {
        var number = Field("int");
        var print = EntryFieldValues.Fingerprint(number, 1);

        print.Should().StartWith(EntryFieldValues.FingerprintPrefix).And.HaveLength(3 + 64);
        print.Should().NotContain("1.0");
        EntryFieldValues.Fingerprint(number, "1.0").Should().Be(print, "1 and 1.0 are one value");
        EntryFieldValues.Fingerprint(number, 2).Should().NotBe(print);
        EntryFieldValues.Fingerprint(Field("string"), "Paid").Should().NotBe(EntryFieldValues.Fingerprint(Field("string"), "paid"));
    }

    [Fact]
    public void A_value_with_no_written_form_is_fingerprinted_by_what_it_holds_and_not_by_the_order_of_its_keys()
    {
        var field = Field("json");
        var one = new Dictionary<string, object> { ["a"] = 1, ["b"] = "x" };
        var reordered = new Dictionary<string, object> { ["b"] = "x", ["a"] = 1 };
        var other = new Dictionary<string, object> { ["a"] = 2, ["b"] = "x" };

        EntryFieldValues.Fingerprint(field, one).Should().Be(EntryFieldValues.Fingerprint(field, reordered));
        EntryFieldValues.Fingerprint(field, one).Should().NotBe(EntryFieldValues.Fingerprint(field, other));
    }

    [Fact]
    public void Save_refuses_a_missing_Field_and_one_that_is_not_a_name()
    {
        EntryFieldWaitTrigger.Check(new Dictionary<string, string>())
            .Should().Contain("Field is required when Until is EntryField.");

        foreach (var bad in new[] { "Bad Name", "a.b", "{{data.x}}", new string('a', EntryFieldWaitTrigger.MaxFieldLength + 1) })
        {
            EntryFieldWaitTrigger.Check(new Dictionary<string, string> { ["Field"] = bad })
                .Should().ContainSingle(e => e.Contains("letters, digits and underscore"), bad);
        }

        EntryFieldWaitTrigger.Check(new Dictionary<string, string> { ["Field"] = new string('a', EntryFieldWaitTrigger.MaxFieldLength) })
            .Should().BeEmpty();
    }

    [Theory]
    [InlineData("Status\n")]
    [InlineData("Status\r\n")]
    [InlineData(" Status")]
    [InlineData("Sta\ntus")]
    public void Save_refuses_a_field_name_with_a_line_feed_or_space_around_it(string name)
    {
        EntryFieldWaitTrigger.Check(new Dictionary<string, string> { ["Field"] = name })
            .Should().ContainSingle(e => e.Contains("letters, digits and underscore"));
    }

    [Fact]
    public void Save_refuses_an_Equals_that_is_a_placeholder_or_too_long()
    {
        var field = new Dictionary<string, string> { ["Field"] = "Status" };

        EntryFieldWaitTrigger.Check(new Dictionary<string, string>(field) { ["Equals"] = "{{data.Status}}" })
            .Should().ContainSingle(e => e.Contains("not a placeholder"));
        EntryFieldWaitTrigger.Check(new Dictionary<string, string>(field) { ["Equals"] = new string('a', EntryFieldWaitTrigger.MaxEqualsLength + 1) })
            .Should().ContainSingle(e => e.Contains("at most 100"));
        EntryFieldWaitTrigger.Check(new Dictionary<string, string>(field) { ["Equals"] = new string('a', EntryFieldWaitTrigger.MaxEqualsLength) })
            .Should().BeEmpty();
        EntryFieldWaitTrigger.Check(new Dictionary<string, string>(field) { ["Equals"] = "Paid" }).Should().BeEmpty();
    }
}
