using System.Globalization;
using System.Text.Json;
using barakoCMS.Core.Validation;
using barakoCMS.Features.Workflows;
using barakoCMS.Infrastructure.Services;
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
    /// Forms a date or datetime field accepts on a write, each with the same instant written another way.
    /// Each row is first put to the field's own type check, so the list cannot hold a form the field
    /// refuses.
    /// </summary>
    public static TheoryData<string, string, string> AcceptedForms => new()
    {
        { "datetime", "2026-12-11T10:00:00Z", "2026-12-11T12:00:00+02:00" },
        { "datetime", "2026-12-11T10:00", "2026-12-11T10:00:00Z" },
        { "datetime", "2026-12-11T10:00:00", "2026-12-11T10:00:00Z" },
        { "datetime", "2026-12-11T10:00:00.5Z", "2026-12-11T12:00:00.5+02:00" },
        { "datetime", "2026-12-11T10:00:00.123456789Z", "2026-12-11T12:00:00.123456789+02:00" },
        { "datetime", "2026-12-11T12:00:00+0200", "2026-12-11T10:00:00Z" },
        { "datetime", "2026-12-11T12:00:00+02", "2026-12-11T10:00:00Z" },
        { "datetime", "2026-12-11T10:00:00-00:00", "2026-12-11T10:00:00Z" },
        { "datetime", "2026-12-11 10:00:00", "2026-12-11T10:00:00Z" },
        { "datetime", "2026-12-11", "2026-12-11T00:00:00Z" },
        { "date", "2026-12-11", "2026-12-11T00:00:00Z" },
        { "date", "2026-12-11T10:00:00Z", "2026-12-11" },
    };

    /// <summary>
    /// A value the field accepted and stored, and the same text as an Equals, are one value, under
    /// cultures with another calendar and other separators too, since the wait reads both with the
    /// field's own reader. The same instant written another way is equal as well.
    /// </summary>
    [Theory]
    [MemberData(nameof(AcceptedForms))]
    public void Every_form_the_field_accepts_round_trips_through_an_Equals(string type, string form, string another)
    {
        var field = Field(type);
        FieldTypeRegistry.IsValidValue(type, form).Should().BeTrue("the row is a form the field accepts");
        FieldTypeRegistry.IsValidValue(type, another).Should().BeTrue("the row is a form the field accepts");

        var before = CultureInfo.CurrentCulture;
        try
        {
            foreach (var culture in new[] { "", "en-US", "th-TH", "de-DE" })
            {
                CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo(culture);
                EntryFieldValues.RefusalOf(field, form).Should().BeNull($"'{form}' is a {type} under '{culture}'");
                EntryFieldValues.Holds(field, form, form).Should().BeTrue($"'{form}' stored and as Equals under '{culture}'");
            }

            CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
            EntryFieldValues.Holds(field, form, another).Should().BeTrue($"'{form}' and '{another}' are one instant");
            EntryFieldValues.Holds(field, another, form).Should().BeTrue();
        }
        finally
        {
            CultureInfo.CurrentCulture = before;
        }
    }

    /// <summary>A form the field refuses on a write is refused for Equals in the field's own words.</summary>
    [Theory]
    [InlineData("datetime", "not a date")]
    [InlineData("datetime", "2026-13-11")]
    [InlineData("date", "2026-12-11T24:00:00")]
    [InlineData("int", "2.0")]
    public void A_form_the_field_refuses_is_refused_for_Equals_with_the_fields_message(string type, string literal)
    {
        var field = Field(type);
        FieldTypeRegistry.IsValidValue(type, literal).Should().BeFalse("the row is a form the field refuses");

        EntryFieldValues.RefusalOf(field, literal).Should().Be(ContentValidatorService.TypeError(field, literal))
            .And.Be($"Field 'F' expects type '{type}' but received 'string'");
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

    /// <summary>
    /// Text a date field accepts that names no day ("10:00", "Dec 11") is read by the clock and the culture,
    /// so what it means moves at midnight and at new year. A change wait on it must not: its fingerprint is
    /// the one a field with no typed reading gives the same text, which no clock is part of, so it is the same
    /// on every day and in every culture, and it differs when the stored text does.
    /// </summary>
    [Theory]
    [InlineData("date", "10:00", "11:00")]
    [InlineData("datetime", "10:00", "10:01")]
    [InlineData("datetime", "Dec 11", "Dec 12")]
    [InlineData("date", "2026-12-31", "2027-01-01")]
    public void A_date_or_datetime_is_fingerprinted_as_stored_and_not_by_the_instant_it_reads_as(string type, string stored, string changed)
    {
        var plain = EntryFieldValues.Fingerprint(Field("json"), stored);

        foreach (var culture in new[] { "en-US", "th-TH", "de-DE" })
        {
            var before = CultureInfo.CurrentCulture;
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo(culture);
            try
            {
                EntryFieldValues.Fingerprint(Field(type), stored).Should().Be(plain, culture);
                EntryFieldValues.Fingerprint(Field(type), changed).Should().NotBe(plain, culture);
            }
            finally
            {
                CultureInfo.CurrentCulture = before;
            }
        }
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
