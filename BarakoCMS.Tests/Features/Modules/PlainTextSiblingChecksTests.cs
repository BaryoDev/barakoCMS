using System.Globalization;
using barakoCMS.Core.Validation;
using barakoCMS.Features.Site.ShareLinks;
using barakoCMS.Features.Workflows;
using barakoCMS.Features.Workflows.Decisions;
using barakoCMS.Infrastructure.Services;
using barakoCMS.Models;
using FluentAssertions;
using Marten;
using Moq;
using Xunit;

namespace BarakoCMS.Tests.Features.Modules;

/// <summary>
/// Four checks hold the plain text rule: a decision option label and a decision title, the content
/// type name an error repeats, an entry share link path and a workflow action label. Each asks the
/// shared helper, so each is put the same cases, and each is swept over the basic plane against the
/// rule it applied to one UTF-16 unit.
/// </summary>
public class PlainTextSiblingChecksTests
{
    private static string Cp(int codePoint) => char.ConvertFromUtf32(codePoint);

    // Named, not InlineData: a lone surrogate in test data is not safe to serialize into a test case id.
    private static readonly Dictionary<string, string> Unsafe = new()
    {
        ["tag-letter"] = Cp(0xE0041),
        ["language-tag"] = Cp(0xE0001),
        ["musical-beam"] = Cp(0x1D173),
        ["lone-high-surrogate"] = "\uD800",
        ["lone-low-surrogate"] = "\uDC00",
        ["reversed-pair"] = "\uDE00\uD83D",
        ["bidi-override"] = "\u202E",
        ["zero-width-space"] = "\u200B",
        ["zero-width-joiner"] = "\u200D",
        ["line-separator"] = "\u2028",
        ["paragraph-separator"] = "\u2029",
        ["control"] = "\u0007",
        ["next-line"] = "\u0085",
    };

    private static readonly Dictionary<string, string> Safe = new()
    {
        ["emoji"] = Cp(0x1F600),
        ["letter-outside-the-basic-plane"] = Cp(0x1D400),
        ["combining-mark"] = "e\u0301",
        ["variation-selector"] = "\u2764\uFE0F",
        ["replacement-character-as-written"] = "\uFFFD",
        ["accented"] = "\u00E9",
        ["japanese"] = "\u65E5\u672C",
    };

    public static TheoryData<string> UnsafeNames() => Names(Unsafe);

    public static TheoryData<string> SafeNames() => Names(Safe);

    private static TheoryData<string> Names(Dictionary<string, string> cases)
    {
        var data = new TheoryData<string>();
        foreach (var name in cases.Keys)
        {
            data.Add(name);
        }

        return data;
    }

    /// <summary>What the four checks asked of one UTF-16 unit before: control, format, line and paragraph separator.</summary>
    private static bool WasHidden(char c) =>
        char.IsControl(c)
        || char.GetUnicodeCategory(c) is UnicodeCategory.Format or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator;

    private static IEnumerable<char> BasicPlane() =>
        Enumerable.Range(0, 0x10000).Select(u => (char)u).Where(c => !char.IsSurrogate(c));

    /// <summary>The flag of England: a black flag followed by tag characters (U+E0067 U+E0062 U+E0065 U+E006E U+E0067) and a cancel tag.</summary>
    private static readonly string FlagOfEngland =
        Cp(0x1F3F4) + Cp(0xE0067) + Cp(0xE0062) + Cp(0xE0065) + Cp(0xE006E) + Cp(0xE0067) + Cp(0xE007F);

    /// <summary>A family: three emoji joined by zero width joiners (U+200D).</summary>
    private static readonly string JoinedFamily = Cp(0x1F468) + "\u200D" + Cp(0x1F469) + "\u200D" + Cp(0x1F467);

    [Fact]
    public void A_flag_built_from_tag_characters_is_refused_in_a_label_and_a_path_as_an_emoji_joined_with_a_zero_width_joiner_is()
    {
        var validator = Validator();

        foreach (var text in new[] { FlagOfEngland, JoinedFamily })
        {
            LabelRefused(validator, "Go " + text).Should().BeTrue(text.Length.ToString());
            EntryShareLinks.IsSitePath("/a/" + text).Should().BeFalse(text.Length.ToString());
            DecisionOptions.LabelProblem("Approve " + text).Should().NotBeNull(text.Length.ToString());
        }
    }

    // ---- decision option label and title ----

    [Theory]
    [MemberData(nameof(UnsafeNames))]
    public void A_decision_label_with_an_unsafe_code_point_or_ill_formed_text_is_refused_and_its_title_text_is_stripped(string name)
    {
        var piece = Unsafe[name];

        DecisionOptions.LabelProblem("Ap" + piece + "prove").Should().NotBeNull(name);
        DecisionOptions.Clean("  Ap" + piece + "prove  ").Should().Be("Approve", name);
    }

    [Theory]
    [MemberData(nameof(SafeNames))]
    public void A_decision_label_with_other_characters_is_kept_as_written(string name)
    {
        var piece = Safe[name];

        DecisionOptions.LabelProblem("Ap" + piece + "prove").Should().BeNull(name);
        DecisionOptions.Clean("  Ap" + piece + "prove  ").Should().Be("Ap" + piece + "prove", name);
    }

    [Fact]
    public void Every_character_of_the_basic_plane_is_judged_by_a_decision_label_and_title_as_it_was_by_unit()
    {
        var seen = 0;
        var hidden = 0;
        var changed = new List<int>();
        foreach (var c in BasicPlane())
        {
            seen++;
            hidden += WasHidden(c) ? 1 : 0;
            var refused = DecisionOptions.LabelProblem("a" + c + "b") is not null;
            var expectedRefused = WasHidden(c) || c is '<' or '>';
            var cleaned = DecisionOptions.Clean("a" + c + "b");
            var expectedCleaned = WasHidden(c) ? "ab" : "a" + c + "b";
            if (refused != expectedRefused || cleaned != expectedCleaned)
            {
                changed.Add(c);
            }
        }

        seen.Should().BeGreaterThan(60000);
        hidden.Should().BeGreaterThan(100);
        changed.Should().BeEmpty();
    }

    // ---- the content type name an error repeats ----

    [Theory]
    [MemberData(nameof(UnsafeNames))]
    public void A_refusal_drops_an_unsafe_code_point_or_ill_formed_unit_from_the_type_name(string name)
    {
        var message = RequiredContentType.Refusal("Ty" + Unsafe[name] + "pe");

        message.Should().Contain("'Type'", name);
    }

    [Theory]
    [MemberData(nameof(SafeNames))]
    public void A_refusal_keeps_other_characters_of_the_type_name(string name)
    {
        var message = RequiredContentType.Refusal("Ty" + Safe[name] + "pe");

        message.Should().Contain("'Ty" + Safe[name] + "pe'", name);
    }

    [Fact]
    public void A_refusal_cuts_after_the_unsafe_code_points_are_gone_and_never_inside_a_pair()
    {
        var head = new string('x', 63);

        // The tag character goes first, so the emoji's first half is the 64th character and the cut falls before it.
        var split = RequiredContentType.Refusal(head[..60] + Cp(0xE0041) + head[60..] + Cp(0x1F600) + "tail");
        // The lone high surrogate goes too, so nothing half is left to cut.
        var lone = RequiredContentType.Refusal("short\uD800name");

        split.Should().Contain("'" + head + "...'");
        lone.Should().Contain("'shortname'");
        split.Any(char.IsSurrogate).Should().BeFalse(split);
    }

    [Fact]
    public void Every_character_of_the_basic_plane_is_judged_by_a_type_name_in_a_refusal_as_it_was_by_unit()
    {
        var seen = 0;
        var hidden = 0;
        var changed = new List<int>();
        foreach (var c in BasicPlane())
        {
            seen++;
            hidden += WasHidden(c) ? 1 : 0;
            var expected = "'" + (WasHidden(c) ? "ab" : "a" + c + "b") + "'";
            if (!RequiredContentType.Refusal("a" + c + "b").Contains(expected, StringComparison.Ordinal))
            {
                changed.Add(c);
            }
        }

        seen.Should().BeGreaterThan(60000);
        hidden.Should().BeGreaterThan(100);
        changed.Should().BeEmpty();
    }

    // ---- an entry share link path ----

    [Theory]
    [MemberData(nameof(UnsafeNames))]
    public void A_share_link_path_with_an_unsafe_code_point_or_ill_formed_text_is_not_a_site_path(string name)
    {
        EntryShareLinks.IsSitePath("/a" + Unsafe[name] + "b").Should().BeFalse(name);
    }

    [Theory]
    [MemberData(nameof(SafeNames))]
    public void A_share_link_path_with_other_characters_is_a_site_path(string name)
    {
        EntryShareLinks.IsSitePath("/a" + Safe[name] + "b").Should().BeTrue(name);
    }

    [Fact]
    public void Every_character_of_the_basic_plane_is_judged_by_a_share_link_path_as_it_was_by_unit()
    {
        var seen = 0;
        var refused = 0;
        var changed = new List<int>();
        foreach (var c in BasicPlane())
        {
            seen++;
            var before = c is '\\' or '?' or '#' or '%' || char.IsWhiteSpace(c) || WasHidden(c);
            refused += before ? 1 : 0;
            if (EntryShareLinks.IsSitePath("/a" + c + "b") == before)
            {
                changed.Add(c);
            }
        }

        seen.Should().BeGreaterThan(60000);
        refused.Should().BeGreaterThan(100);
        changed.Should().BeEmpty();
    }

    // ---- a workflow action label ----

    private static WorkflowSchemaValidator Validator()
    {
        var registry = new Mock<IWorkflowPluginRegistry>();
        registry.Setup(r => r.IsActionRegistered("Email")).Returns(true);
        registry.Setup(r => r.GetActionMetadata("Email")).Returns(new WorkflowActionMetadata { Type = "Email" });
        registry.Setup(r => r.GetAllActions()).Returns([new WorkflowActionMetadata { Type = "Email" }]);
        return new WorkflowSchemaValidator(registry.Object, Mock.Of<IQuerySession>(), null,
            WorkflowTriggerRegistry.BuiltIn, new WorkflowExecutors([]));
    }

    private static bool LabelRefused(WorkflowSchemaValidator validator, string label) =>
        validator.Validate(new WorkflowDefinition
        {
            Id = Guid.NewGuid(),
            Name = "Labelled",
            TriggerContentType = "article",
            TriggerEvent = WorkflowEvents.Published,
            Actions = [new WorkflowAction { Type = "Email", Label = label }],
        }).Errors.Any(e => e.Field == "actions[0].label");

    [Theory]
    [MemberData(nameof(UnsafeNames))]
    public void A_workflow_label_with_an_unsafe_code_point_or_ill_formed_text_is_refused(string name)
    {
        LabelRefused(Validator(), "Go" + Unsafe[name] + "now").Should().BeTrue(name);
    }

    [Theory]
    [MemberData(nameof(SafeNames))]
    public void A_workflow_label_with_other_characters_is_accepted(string name)
    {
        LabelRefused(Validator(), "Go" + Safe[name] + "now").Should().BeFalse(name);
    }

    [Fact]
    public void The_characters_of_the_basic_plane_that_were_hidden_are_still_refused_in_a_workflow_label_and_a_sample_of_the_rest_still_pass()
    {
        var validator = Validator();
        var seen = 0;
        var hidden = 0;
        var changed = new List<int>();
        foreach (var c in BasicPlane().Where(c => WasHidden(c) || c is '<' or '>' || c % 97 == 0))
        {
            seen++;
            hidden += WasHidden(c) ? 1 : 0;
            if (LabelRefused(validator, "a" + c + "b") != (WasHidden(c) || c is '<' or '>'))
            {
                changed.Add(c);
            }
        }

        seen.Should().BeGreaterThan(300);
        hidden.Should().BeGreaterThan(100);
        changed.Should().BeEmpty();
    }
}
