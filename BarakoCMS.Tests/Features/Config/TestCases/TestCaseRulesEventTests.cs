using barakoCMS.Features.Config.TestCases;
using barakoCMS.Models;
using FluentAssertions;

namespace BarakoCMS.Tests.Features.Config.TestCases;

/// <summary>
/// What a case is held to for the transition and schedule events and for the expectations of stored outcomes (#1205 slice 6).
/// Each rule is broken on its own in a case that is otherwise valid, so a refusal is the rule's and not another's.
/// </summary>
public class TestCaseRulesEventTests
{
    private const string Key = "invoice-approved";

    private static ContentTypeDefinition Invoice() => new()
    {
        Id = Guid.NewGuid(),
        Name = "invoice",
        Lifecycle = new LifecycleDefinition
        {
            States = ["Submitted", "Approved"],
            InitialState = "Submitted",
            Transitions = [new StateTransition { Name = "Approve", From = "Submitted", To = "Approved" }],
        },
    };

    private static ContentTypeDefinition Note() => new() { Id = Guid.NewGuid(), Name = "note" };

    private static TestCaseLookups Lookups() => new(
        new Dictionary<string, ContentTypeDefinition>(StringComparer.OrdinalIgnoreCase) { ["invoice"] = Invoice(), ["note"] = Note() },
        new HashSet<string>(StringComparer.Ordinal) { "invoice-approved" },
        new HashSet<string>(StringComparer.Ordinal),
        new HashSet<string>(StringComparer.Ordinal) { "open-invoices" });

    private static List<string> Check(TestCaseBody body) => TestCaseRules.Check(Key, body, Lookups(), new ConfigTestOptions(200, 20));

    private static TestCaseGiven Given() => new()
    {
        Entries = [new TestCaseEntry { Ref = "inv1", Type = "invoice", State = "Submitted", Data = new() { ["total"] = 120L } }],
    };

    private static TestCaseBody Transition() => new()
    {
        Given = Given(),
        When = new TestCaseWhen { Event = "transition", Entry = "inv1", Transition = "approve" },
        Expect = new TestCaseExpect { Entries = [new ExpectedEntry { Ref = "inv1", State = "Approved" }] },
    };

    private static TestCaseBody Schedule() => new()
    {
        Given = Given(),
        When = new TestCaseWhen { Event = "schedule", Now = "2026-12-09T10:00:00Z" },
        Expect = new TestCaseExpect { None = ["emails"] },
    };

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
    public void A_transition_of_a_given_entry_by_a_name_its_type_declares_breaks_no_rule_and_the_name_ignores_case()
    {
        Check(Transition()).Should().BeEmpty();
        Check(Schedule()).Should().BeEmpty();
    }

    [Fact]
    public void A_transition_has_to_move_an_entry_the_case_gives()
    {
        var created = Transition();
        created.When!.Entry = "fresh";
        var malformed = Transition();
        malformed.When!.Entry = "Not A Ref";

        Refused(Check(created), "when.entry", "'fresh'", "gives");
        Refused(Check(malformed), "when.entry");
    }

    [Fact]
    public void A_transition_has_to_be_named_and_declared_by_the_type_of_the_entry()
    {
        var unnamed = Transition();
        unnamed.When!.Transition = null;
        var undeclared = Transition();
        undeclared.When!.Transition = "Reject";
        var noLifecycle = Transition();
        noLifecycle.Given!.Entries!.Add(new TestCaseEntry { Ref = "n1", Type = "note" });
        noLifecycle.When!.Entry = "n1";

        Refused(Check(unnamed), "when.transition", "required");
        Refused(Check(undeclared), "when.transition", "'Reject'", "'invoice'");
        Refused(Check(noLifecycle), "when.transition", "'note'", "no lifecycle");
    }

    [Fact]
    public void A_transition_takes_no_type_and_no_moment_and_a_save_takes_no_transition_and_no_moment()
    {
        var typed = Transition();
        typed.When!.Type = "invoice";
        var timed = Transition();
        timed.When!.Now = "2026-12-09";
        var saveWithTransition = new TestCaseBody
        {
            Given = Given(), When = new TestCaseWhen { Event = "save", Entry = "inv1", Transition = "Approve" }, Expect = Transition().Expect,
        };
        var saveWithNow = new TestCaseBody
        {
            Given = Given(), When = new TestCaseWhen { Event = "save", Entry = "inv1", Now = "2026-12-09" }, Expect = Transition().Expect,
        };

        Refused(Check(typed), "when.type", "Leave it out");
        Refused(Check(timed), "when.now", "Leave it out");
        Refused(Check(saveWithTransition), "when.transition", "only a transition event");
        Refused(Check(saveWithNow), "when.now", "only a schedule event");
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("tomorrow")]
    [InlineData("1999-12-31T23:59:59Z")]
    [InlineData("2100-01-01T00:00:01Z")]
    [InlineData("2026-12-09")]
    [InlineData("10:00")]
    [InlineData("Dec 11")]
    public void A_schedule_event_needs_a_moment_between_2000_and_2100_and_a_part_of_one_is_refused(string? now)
    {
        var body = Schedule();
        body.When!.Now = now;

        Refused(Check(body), "when.now", "2000-01-01", "2100-01-01", "full date and time");
    }

    [Theory]
    [InlineData("2000-01-01T00:00:00Z", true)]
    [InlineData("2026-12-09T10:00:00Z", true)]
    [InlineData("2026-12-09T10:00:00.5Z", true)]
    [InlineData("2026-12-09T10:00:00+02:00", true)]
    [InlineData("2100-01-01T00:00:00Z", true)]
    [InlineData("1999-12-31T23:59:59Z", false)]
    [InlineData("2026-12-09", false)]
    [InlineData("2026-12-09T10:00", false)]
    [InlineData("2026-12-09T10:00Z", false)]
    [InlineData("2026-12-09T10:00:00", false)]
    [InlineData("2026-12", false)]
    [InlineData("10:00", false)]
    [InlineData("Dec 11", false)]
    [InlineData("12/11", false)]
    [InlineData("11/12/2026", false)]
    [InlineData("not a date", false)]
    public void The_moment_of_a_schedule_event_is_a_full_date_and_time_with_a_zone_read_as_utc_and_held_to_the_range(string text, bool valid)
    {
        TestCaseRules.TryParseNow(text, out var utc).Should().Be(valid);
        if (valid)
        {
            utc.Kind.Should().Be(DateTimeKind.Utc);
        }
    }

    [Fact]
    public void A_moment_with_an_offset_is_the_same_moment_in_utc()
    {
        TestCaseRules.TryParseNow("2026-12-09T12:00:00+02:00", out var utc).Should().BeTrue();

        utc.Should().Be(new DateTime(2026, 12, 9, 10, 0, 0, DateTimeKind.Utc));
        TestCaseRules.TryParseNow("2026-12-09T10:00:00Z", out var zulu).Should().BeTrue();
        zulu.Should().Be(new DateTime(2026, 12, 9, 10, 0, 0, DateTimeKind.Utc), "Z is UTC whatever the zone of the server");
    }

    [Fact]
    public void A_schedule_event_takes_no_entry_no_type_no_transition_and_no_data()
    {
        var entry = Schedule();
        entry.When!.Entry = "inv1";
        var type = Schedule();
        type.When!.Type = "invoice";
        var transition = Schedule();
        transition.When!.Transition = "Approve";
        var data = Schedule();
        data.When!.Data = new() { ["total"] = 1L };

        Refused(Check(entry), "when.entry", "Leave it out");
        Refused(Check(type), "when.type", "Leave it out");
        Refused(Check(transition), "when.transition", "Leave it out");
        Refused(Check(data), "when.data", "takes none");
    }

    [Fact]
    public void The_events_a_server_knows_are_listed_with_the_new_ones()
    {
        var body = Schedule();
        body.When!.Event = "teleport";
        body.When.Now = null;

        var errors = Check(body);

        errors.Should().Contain(e => e.Contains("when.event") && e.Contains("Known events: save, transition, schedule"));
    }

    private static TestCaseBody Expecting(TestCaseExpect expect) => new()
    {
        Given = Given(), When = new TestCaseWhen { Event = "save", Entry = "inv1" }, Expect = expect,
    };

    [Fact]
    public void The_new_expectations_are_each_enough_to_expect_something_and_break_no_rule_when_well_formed()
    {
        Check(Expecting(new TestCaseExpect { Queries = [new ExpectedQuery { Query = "open-invoices", Rows = 2 }] })).Should().BeEmpty();
        Check(Expecting(new TestCaseExpect { Created = [new ExpectedCreated { Type = "note", Data = new() { ["Title"] = "x" } }] })).Should().BeEmpty();
        Check(Expecting(new TestCaseExpect { Published = [new ExpectedPublished { Topic = "invoices" }] })).Should().BeEmpty();
        Check(Expecting(new TestCaseExpect { Builds = [new ExpectedBuild { Preset = "Netlify", UrlContains = "build_hooks" }] })).Should().BeEmpty();
        Check(Expecting(new TestCaseExpect { None = ["created", "published", "builds"] })).Should().BeEmpty();
    }

    [Fact]
    public void A_query_expectation_names_a_saved_query_by_slug_and_a_count_of_rows_a_query_can_return()
    {
        var noSlug = Expecting(new TestCaseExpect { Queries = [new ExpectedQuery { Query = "Not A Slug", Rows = 1 }] });
        var noRows = Expecting(new TestCaseExpect { Queries = [new ExpectedQuery { Query = "open-invoices" }] });
        var tooMany = Expecting(new TestCaseExpect { Queries = [new ExpectedQuery { Query = "open-invoices", Rows = 1001 }] });
        var negative = Expecting(new TestCaseExpect { Queries = [new ExpectedQuery { Query = "open-invoices", Rows = -1 }] });
        var past = Expecting(new TestCaseExpect
        {
            Queries = [.. Enumerable.Range(0, TestCaseRules.MaxQueriesPerCase + 1).Select(i => new ExpectedQuery { Query = $"query-{i}", Rows = 0 })],
        });

        Refused(Check(noSlug), "expect.queries[0].query", "slug");
        Refused(Check(noRows), "expect.queries[0].rows", "required");
        Refused(Check(tooMany), "expect.queries[0].rows", "1000");
        Refused(Check(negative), "expect.queries[0].rows");
        Refused(Check(past), "expect.queries", "at most 10");
    }

    [Fact]
    public void A_query_the_tenant_lacks_is_no_error_and_is_noted_with_the_case_and_the_query()
    {
        var body = Expecting(new TestCaseExpect
        {
            Queries = [new ExpectedQuery { Query = "gone-query", Rows = 0 }, new ExpectedQuery { Query = "open-invoices", Rows = 0 }, new ExpectedQuery { Query = "gone-query", Rows = 1 }],
        });

        Check(body).Should().BeEmpty("a saved query is not part of a config document, so the run of the case is not run");
        TestCaseRules.MissingQueries(body, Lookups()).Should().Equal("gone-query");
        TestCaseRules.MissingQueryNote(Key, "gone-query").Should().StartWith($"'{Key}': ").And.Contain("'gone-query'").And.Contain("not run");
    }

    [Fact]
    public void A_created_expectation_names_a_type_that_exists_and_data_the_store_can_hold()
    {
        var ghost = Expecting(new TestCaseExpect { Created = [new ExpectedCreated { Type = "ghost" }] });
        var untyped = Expecting(new TestCaseExpect { Created = [new ExpectedCreated { Data = new() { ["Title"] = "x" } }] });
        var huge = Expecting(new TestCaseExpect { Created = [new ExpectedCreated { Type = "note", Data = new() { ["Total"] = double.PositiveInfinity } }] });

        Refused(Check(ghost), "expect.created[0].type", "'ghost'");
        Refused(Check(untyped), "expect.created[0].type", "Name a content type");
        Refused(Check(huge), "expect.created[0].data.Total", "too large");
    }

    [Fact]
    public void A_published_and_a_build_expectation_say_what_to_match_and_a_preset_is_one_a_build_hook_takes()
    {
        var emptyMessage = Expecting(new TestCaseExpect { Published = [new ExpectedPublished()] });
        var emptyBuild = Expecting(new TestCaseExpect { Builds = [new ExpectedBuild()] });
        var preset = Expecting(new TestCaseExpect { Builds = [new ExpectedBuild { Preset = "jenkins" }] });

        Refused(Check(emptyMessage), "expect.published[0]", "topic, messageType, bodyContains");
        Refused(Check(emptyBuild), "expect.builds[0]", "preset, urlContains");
        Refused(Check(preset), "expect.builds[0].preset", "netlify", "github-dispatch");
    }

    [Fact]
    public void A_kind_under_none_that_is_also_listed_is_refused_for_the_new_kinds_too()
    {
        var body = Expecting(new TestCaseExpect
        {
            Created = [new ExpectedCreated { Type = "note" }],
            None = ["created"],
        });

        Refused(Check(body), "expect.none", "'created'", "also listed");
    }
}
