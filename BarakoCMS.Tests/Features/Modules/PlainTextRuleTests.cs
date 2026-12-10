using System.Globalization;
using barakoCMS.Core.Validation;
using barakoCMS.Features.Screens;
using barakoCMS.Modules;
using FluentAssertions;
using Xunit;

namespace BarakoCMS.Tests.Features.Modules;

/// <summary>
/// The plain text rule for screen titles, labels, units and option values, judged by code point. A
/// module screen (<see cref="ModuleCatalogue"/>) and a stored screen (<see cref="ScreenShape"/>)
/// ask the same helper, so each case is put to both. The characters are written as escapes so no
/// invisible character sits in this file.
/// </summary>
public class PlainTextRuleTests
{
    private static string Cp(int codePoint) => char.ConvertFromUtf32(codePoint);

    // Built from names, not from InlineData: a lone surrogate in test data is not safe to serialize
    // into a test case id.
    private static readonly Dictionary<string, string> RefusedText = new()
    {
        ["control-bell"] = "ab\u0007cd",
        ["control-next-line"] = "ab\u0085cd",
        ["format-left-to-right-mark"] = "ab\u200Ecd",
        ["format-right-to-left-override"] = "ab\u202Ecd",
        ["format-zero-width-joiner"] = "ab\u200Dcd",
        ["format-zero-width-non-joiner"] = "ab\u200Ccd",
        ["line-separator"] = "ab\u2028cd",
        ["paragraph-separator"] = "ab\u2029cd",
        ["format-outside-the-basic-plane-language-tag"] = "ab" + Cp(0xE0001) + "cd",
        ["format-outside-the-basic-plane-tag-letter"] = "ab" + Cp(0xE0041) + "cd",
        ["format-outside-the-basic-plane-musical-beam"] = "ab" + Cp(0x1D173) + "cd",
        ["lone-high-surrogate"] = "ab\uD800cd",
        ["lone-high-surrogate-at-the-end"] = "abcd\uD83D",
        ["lone-low-surrogate"] = "ab\uDC00cd",
        ["reversed-pair"] = "ab\uDE00\uD83Dcd",
    };

    private static readonly Dictionary<string, string> KeptText = new()
    {
        ["letter-outside-the-basic-plane"] = "ab" + Cp(0x1D400) + "cd",
        ["emoji-outside-the-basic-plane"] = "ab" + Cp(0x1F600) + "cd",
        ["combining-mark"] = "abe\u0301cd",
        ["variation-selector"] = "ab\u2764\uFE0Fcd",
        ["replacement-character-as-written"] = "ab\uFFFDcd",
        ["latin"] = "Open orders",
        ["arabic"] = "\u0645\u0631\u062D\u0628\u0627",
        ["devanagari"] = "\u0928\u092E\u0938\u094D\u0924\u0947",
        ["japanese"] = "\u65E5\u672C\u8A9E",
        ["thai"] = "\u0E2A\u0E27\u0E31\u0E2A\u0E14\u0E35",
        ["emoji-pair-first-and-last"] = Cp(0x1F600) + "ab" + Cp(0x1F600),
    };

    public static TheoryData<string> Refused() => Names(RefusedText);

    public static TheoryData<string> Kept() => Names(KeptText);

    private static TheoryData<string> Names(Dictionary<string, string> cases)
    {
        var data = new TheoryData<string>();
        foreach (var name in cases.Keys)
        {
            data.Add(name);
        }

        return data;
    }

    private sealed class ScreenModule(params ModuleScreen[] screens) : IBarakoModule
    {
        public string Name => "Reports";
        public string? ConsoleRoutePrefix => "/api/reports";
        public IReadOnlyList<ModuleScreen> ConsoleScreens { get; } = screens;
    }

    private static (IReadOnlyList<ModuleScreen> Screens, List<string> Warnings) Run(params ModuleScreen[] screens)
    {
        var warnings = new List<string>();
        var module = new ScreenModule(screens);
        var entry = ModuleCatalogue.Of([module], [module], warnings.Add, FieldTypeRegistry.CanonicalName).Entries.Single();
        return (entry.Screens, warnings);
    }

    private static ModuleScreen WithTitle(string title, string slug = "all") =>
        new(ModuleScreenKind.List, slug, title, "view_reports")
        {
            Route = "/api/reports/all",
            Fields = [new ModuleScreenField("title", "string")],
        };

    [Theory]
    [MemberData(nameof(Refused))]
    public void Text_with_an_unsafe_code_point_or_ill_formed_UTF_16_is_not_plain_text_on_both_checks(string name)
    {
        var text = RefusedText[name];

        ScreenShape.IsPlainText(text).Should().BeFalse(name);
        var (screens, warnings) = Run(WithTitle(text));
        screens.Should().BeEmpty(name);
        warnings.Should().ContainSingle(name).Which.Should().Contain("the title must be");
    }

    [Theory]
    [MemberData(nameof(Kept))]
    public void Ordinary_text_and_characters_that_are_not_control_or_format_stay_plain_text_on_both_checks(string name)
    {
        var text = KeptText[name];

        ScreenShape.IsPlainText(text).Should().BeTrue(name);
        var (screens, warnings) = Run(WithTitle(text));
        warnings.Should().BeEmpty(name);
        screens.Should().ContainSingle(name).Which.Title.Should().Be(text);
    }

    [Fact]
    public void Every_character_of_the_basic_plane_is_judged_as_it_was_by_unit()
    {
        var seen = 0;
        var refused = 0;
        var changed = new List<int>();
        for (var unit = 0; unit <= 0xFFFF; unit++)
        {
            var c = (char)unit;
            if (char.IsSurrogate(c))
            {
                continue;
            }

            seen++;
            var before = char.IsControl(c)
                || char.GetUnicodeCategory(c) is UnicodeCategory.Format or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator;
            refused += before ? 1 : 0;
            if (PlainText.HasUnsafe(c.ToString()) != before)
            {
                changed.Add(unit);
            }
        }

        seen.Should().BeGreaterThan(60000);
        refused.Should().BeGreaterThan(100, "the rule refuses control, format and separator characters, so the sweep has something to compare");
        changed.Should().BeEmpty();
    }

    [Fact]
    public void A_valid_pair_is_judged_whole_and_half_of_a_pair_is_ill_formed()
    {
        PlainText.HasUnsafe(Cp(0x1F600)).Should().BeFalse();
        PlainText.HasUnsafe(Cp(0xE0041)).Should().BeTrue();
        PlainText.HasUnsafe(Cp(0xE0041)[..1]).Should().BeTrue("half of a pair is ill formed");
        PlainText.HasUnsafe(Cp(0xE0041)[1..]).Should().BeTrue("half of a pair is ill formed");
    }

    private static readonly Dictionary<string, (string Text, string Cleaned)> CleanedText = new()
    {
        ["bidi-override"] = ("a\u202Eb", "a?b"),
        ["control"] = ("a\u0007b", "a?b"),
        ["outside-the-basic-plane-format-is-one-mark-for-the-pair"] = ("a" + Cp(0xE0041) + "b", "a?b"),
        ["lone-high-surrogate"] = ("a\uD800b", "a?b"),
        ["lone-high-surrogate-at-the-end"] = ("ab\uD83D", "ab?"),
        ["lone-low-surrogate"] = ("a\uDC00b", "a?b"),
        ["reversed-pair-is-one-mark-for-each-unit"] = ("a\uDE00\uD83Db", "a??b"),
        ["valid-pair-is-kept"] = ("a" + Cp(0x1F600) + "b", "a" + Cp(0x1F600) + "b"),
        ["replacement-character-as-written-is-kept"] = ("a\uFFFDb", "a\uFFFDb"),
    };

    public static TheoryData<string> Cleaned() => Names(CleanedText.ToDictionary(p => p.Key, p => p.Value.Text));

    [Theory]
    [MemberData(nameof(Cleaned))]
    public void Quote_and_the_module_warning_turn_each_unsafe_code_point_and_ill_formed_unit_to_one_question_mark(string name)
    {
        var (text, cleaned) = CleanedText[name];

        var quoted = ScreenShape.Quote(text);

        quoted.Should().Be(cleaned, name);
        PlainText.HasUnsafe(quoted).Should().BeFalse(name);
        PlainText.Clean(text).Should().Be(cleaned, name);

        // The slug is not a valid slug, so the screen is dropped and the warning quotes it.
        var (screens, warnings) = Run(WithTitle("Reports", text));
        screens.Should().BeEmpty(name);
        var warning = warnings.Should().ContainSingle(name).Which;
        warning.Should().Contain($"console screen '{cleaned}' dropped", name);
        PlainText.HasUnsafe(warning).Should().BeFalse(name);
    }

    [Theory]
    [MemberData(nameof(Cleaned))]
    public void Strip_takes_out_each_unsafe_code_point_and_each_ill_formed_unit(string name)
    {
        var (text, cleaned) = CleanedText[name];

        var stripped = PlainText.Strip(text);

        stripped.Should().Be(cleaned.Replace("?", ""), name);
        PlainText.HasUnsafe(stripped).Should().BeFalse(name);
    }

    [Fact]
    public void A_cut_at_the_limit_never_leaves_half_of_a_pair()
    {
        var head = new string('x', 39);

        // The pair sits across the limit: both halves go.
        ScreenShape.Quote(head + Cp(0x1F600) + "tail", 40).Should().Be(head + "...");
        // The pair ends at the limit: it stays whole.
        ScreenShape.Quote(head + Cp(0x1F600) + "tail", 41).Should().Be(head + Cp(0x1F600) + "...");
        // A lone high surrogate at the limit is not half of a pair, so it is one question mark.
        ScreenShape.Quote(head + "\uD800tail", 40).Should().Be(head + "?...");

        var (_, whole) = Run(WithTitle("Reports", head + Cp(0x1F600) + "tail"));
        whole.Should().ContainSingle().Which.Should().Contain($"console screen '{head}' dropped");

        var (_, lone) = Run(WithTitle("Reports", head + "\uD800tail"));
        lone.Should().ContainSingle().Which.Should().Contain($"console screen '{head}?' dropped");
    }
}
