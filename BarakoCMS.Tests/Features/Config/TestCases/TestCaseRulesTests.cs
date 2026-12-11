using barakoCMS.Features.Config.TestCases;
using barakoCMS.Models;
using FluentAssertions;

namespace BarakoCMS.Tests.Features.Config.TestCases;

/// <summary>
/// What a test case is held to once it is read (#1205): each rule is broken on its own in a case that
/// is otherwise valid, so a refusal is the rule's and not another's.
/// </summary>
public class TestCaseRulesTests
{
    private const string Key = "invoice-approved";

    private static ContentTypeDefinition Invoice() => new()
    {
        Id = Guid.NewGuid(),
        Name = "invoice",
        Lifecycle = new LifecycleDefinition { States = ["Submitted", "Approved"], InitialState = "Submitted" },
    };

    private static ContentTypeDefinition Note() => new() { Id = Guid.NewGuid(), Name = "note" };

    private static TestCaseLookups Lookups() => new(
        new Dictionary<string, ContentTypeDefinition>(StringComparer.OrdinalIgnoreCase) { ["invoice"] = Invoice(), ["note"] = Note() },
        new HashSet<string>(StringComparer.Ordinal) { "invoice-approved" },
        new HashSet<string>(StringComparer.Ordinal) { "notify-erp" });

    private static ConfigTestOptions Options(int entries = 20) => new(200, entries);

    /// <summary>A case that breaks no rule: it gives an entry, saves it and expects every kind of outcome once.</summary>
    private static TestCaseBody Valid() => new()
    {
        Description = "Approving an invoice emails the supplier once",
        Given = new TestCaseGiven
        {
            Entries = [new TestCaseEntry { Ref = "inv1", Type = "invoice", State = "Submitted", Status = "Published", Data = new() { ["total"] = 120L } }],
            Responses = new() { ["notify-erp"] = new TestCaseResponse { Status = 200, Body = "{}" } },
        },
        When = new TestCaseWhen { Event = "save", Entry = "inv1" },
        Expect = new TestCaseExpect
        {
            Emails = [new ExpectedEmail { To = "a@example.com", Subject = "Invoice approved" }],
            Sms = [new ExpectedSms { To = "+15550100" }],
            Requests = [new ExpectedRequest { Request = "notify-erp", Method = "post" }],
            Entries = [new ExpectedEntry { Ref = "inv1", State = "Approved", Status = "Published" }],
            Runs = [new ExpectedRun { Workflow = "invoice-approved", Status = "Succeeded" }],
            None = [],
            Skipped = ["payments-capture"],
        },
    };

    private static List<string> Check(TestCaseBody body, string key = Key, ConfigTestOptions? options = null) =>
        TestCaseRules.Check(key, body, Lookups(), options ?? Options());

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
    public void A_case_that_breaks_no_rule_has_no_errors()
    {
        Check(Valid()).Should().BeEmpty();
    }

    [Fact]
    public void A_case_naming_a_content_type_that_nothing_has_is_refused_naming_the_field()
    {
        var body = Valid();
        body.Given!.Entries![0]!.Type = "ghost";
        body.Given.Entries[0]!.State = null;

        Refused(Check(body), "given.entries[0].type", "'ghost'", "no content type");
    }

    [Fact]
    public void A_content_type_name_is_matched_ignoring_case()
    {
        var body = Valid();
        body.Given!.Entries![0]!.Type = "INVOICE";

        Check(body).Should().BeEmpty();
    }

    [Fact]
    public void A_workflow_that_nothing_has_is_refused_naming_the_field()
    {
        var body = Valid();
        body.Expect!.Runs![0]!.Workflow = "nope";

        Refused(Check(body), "expect.runs[0].workflow", "'nope'", "no workflow");
    }

    [Fact]
    public void A_request_has_to_be_named_by_a_slug_in_given_and_in_expect()
    {
        var given = Valid();
        given.Given!.Responses = new() { ["Not A Slug"] = new TestCaseResponse { Status = 200 } };
        var expected = Valid();
        expected.Expect!.Requests![0]!.Request = "Not A Slug";
        var missing = Valid();
        missing.Expect!.Requests![0]!.Request = null;

        Refused(Check(given), "given.responses.Not A Slug", "slug");
        Refused(Check(expected), "expect.requests[0].request", "slug");
        Refused(Check(missing), "expect.requests[0].request", "slug");
    }

    [Fact]
    public void A_request_the_tenant_does_not_have_is_no_error_and_is_noted_with_the_case_and_the_request()
    {
        var body = Valid();
        body.Given!.Responses = new() { ["gone-request"] = new TestCaseResponse { Status = 200 } };
        body.Expect!.Requests = [new ExpectedRequest { Request = "other-gone" }, new ExpectedRequest { Request = "gone-request" }, new ExpectedRequest { Request = "notify-erp" }];

        Check(body).Should().BeEmpty("a request is not part of a config document, so the run of the case fails it");
        var missing = TestCaseRules.MissingRequests(body, Lookups()).ToList();

        missing.Should().Equal("gone-request", "other-gone");
        var note = TestCaseRules.MissingRequestNote(Key, "gone-request");
        note.Should().StartWith($"'{Key}': ").And.Contain("'gone-request'").And.Contain("fails when it is run");
        TestCaseRules.MissingRequests(Valid(), Lookups()).Should().BeEmpty("the tenant has notify-erp");
    }

    [Fact]
    public void An_event_the_server_does_not_know_is_refused_and_the_known_ones_are_listed()
    {
        var body = Valid();
        body.When!.Event = "teleport";

        Refused(Check(body), "when.event", "'teleport'", "Known events: save");
    }

    [Theory]
    [InlineData(null)]
    [InlineData("Transition")]
    public void An_event_has_to_be_named_exactly(string? name)
    {
        var body = Valid();
        body.When!.Event = name;

        Refused(Check(body), "when.event");
    }

    [Fact]
    public void A_case_with_no_event_is_refused()
    {
        var body = Valid();
        body.When = null;

        Refused(Check(body), "when", "required");
    }

    [Fact]
    public void An_event_on_an_entry_nothing_gives_needs_a_content_type_that_exists()
    {
        var created = Valid();
        created.When = new TestCaseWhen { Event = "save", Entry = "fresh", Type = "note" };
        created.Expect!.Entries = [new ExpectedEntry { Ref = "fresh", Status = "Draft" }];
        var untyped = Valid();
        untyped.When = new TestCaseWhen { Event = "save", Entry = "fresh" };
        var unknown = Valid();
        unknown.When = new TestCaseWhen { Event = "save", Entry = "fresh", Type = "ghost" };

        Check(created).Should().BeEmpty("a new entry with a type is a creation, and expect may name its ref");
        Refused(Check(untyped), "when.type", "Name a content type");
        Refused(Check(unknown), "when.type", "'ghost'");
    }

    [Fact]
    public void An_event_on_a_given_entry_may_not_give_it_another_type()
    {
        var body = Valid();
        body.When!.Type = "note";

        Refused(Check(body), "when.type", "'inv1'");
    }

    [Fact]
    public void An_event_has_to_name_an_entry_by_a_well_formed_ref()
    {
        var body = Valid();
        body.When!.Entry = "Not A Ref";

        Refused(Check(body), "when.entry");
    }

    [Fact]
    public void A_ref_given_twice_is_refused()
    {
        var body = Valid();
        body.Given!.Entries!.Add(new TestCaseEntry { Ref = "inv1", Type = "note" });

        Refused(Check(body), "given.entries[1].ref", "'inv1'", "twice");
    }

    [Fact]
    public void A_given_entry_needs_a_well_formed_ref_and_a_type()
    {
        var noRef = Valid();
        noRef.Given!.Entries![0]!.Ref = null;
        var noType = Valid();
        noType.Given!.Entries![0]!.Type = null;
        noType.Given.Entries[0]!.State = null;

        Check(noRef).Should().Contain(e => e.Contains("given.entries[0].ref"));
        Refused(Check(noType), "given.entries[0].type", "Name a content type");
    }

    [Fact]
    public void A_state_the_type_does_not_have_is_refused_and_so_is_a_state_on_a_type_with_no_lifecycle()
    {
        var wrongState = Valid();
        wrongState.Given!.Entries![0]!.State = "Pending";
        var noLifecycle = Valid();
        noLifecycle.Given!.Entries![0]!.Type = "note";
        noLifecycle.Expect!.Entries![0]!.State = null;

        Refused(Check(wrongState), "given.entries[0].state", "'Pending'", "'invoice'");
        Refused(Check(noLifecycle), "given.entries[0].state", "'note'");
    }

    [Theory]
    [InlineData("Pending")]
    [InlineData("1")]
    [InlineData("")]
    public void A_status_has_to_be_the_name_of_a_content_status(string status)
    {
        var given = Valid();
        given.Given!.Entries![0]!.Status = status;
        var expected = Valid();
        expected.Expect!.Entries![0]!.Status = status;

        Refused(Check(given), "given.entries[0].status", "Draft", "Published");
        Refused(Check(expected), "expect.entries[0].status", "Draft");
    }

    [Fact]
    public void An_expected_entry_has_to_name_a_ref_the_case_gives_and_a_state_its_type_has()
    {
        var unknownRef = Valid();
        unknownRef.Expect!.Entries![0]!.Ref = "other";
        var wrongState = Valid();
        wrongState.Expect!.Entries![0]!.State = "Pending";

        Refused(Check(unknownRef), "expect.entries[0].ref", "'other'");
        Refused(Check(wrongState), "expect.entries[0].state", "'Pending'");
    }

    [Fact]
    public void A_run_status_has_to_be_a_run_status_and_a_method_one_a_request_may_use()
    {
        var run = Valid();
        run.Expect!.Runs![0]!.Status = "Done";
        var method = Valid();
        method.Expect!.Requests![0]!.Method = "TRACE";

        Refused(Check(run), "expect.runs[0].status", "Succeeded", "Parked");
        Refused(Check(method), "expect.requests[0].method", "GET, POST");
    }

    [Theory]
    [InlineData(99)]
    [InlineData(600)]
    public void A_canned_response_needs_an_http_status(int status)
    {
        var body = Valid();
        body.Given!.Responses!["notify-erp"] = new TestCaseResponse { Status = status };
        var none = Valid();
        none.Given!.Responses!["notify-erp"] = new TestCaseResponse();

        Refused(Check(body), "given.responses.notify-erp.status", "100 to 599");
        Refused(Check(none), "given.responses.notify-erp.status");
    }

    [Fact]
    public void A_case_has_to_expect_something()
    {
        var empty = Valid();
        empty.Expect = new TestCaseExpect { Emails = [], Skipped = ["payments-capture"] };
        var missing = Valid();
        missing.Expect = null;

        Refused(Check(empty), "expect", "something");
        Refused(Check(missing), "expect", "something");
    }

    [Fact]
    public void A_none_entry_has_to_be_a_known_kind_and_may_not_contradict_what_is_expected()
    {
        var unknown = Valid();
        unknown.Expect!.None = ["carrier-pigeon"];
        var contradicts = Valid();
        contradicts.Expect!.None = ["emails"];

        Refused(Check(unknown), "expect.none", "'carrier-pigeon'", "emails, sms, requests");
        Refused(Check(contradicts), "expect.none", "'emails'");
    }

    [Fact]
    public void A_skipped_action_is_plain_text_named_once()
    {
        var control = Valid();
        control.Expect!.Skipped = ["pay\nments"];
        var twice = Valid();
        twice.Expect!.Skipped = ["payments-capture", " payments-capture "];
        var tooMany = Valid();
        tooMany.Expect!.Skipped = Enumerable.Range(0, 51).Select(i => $"action-{i}").Cast<string?>().ToList();

        Refused(Check(control), "expect.skipped", "no control");
        Refused(Check(twice), "expect.skipped", "twice");
        Refused(Check(tooMany), "expect.skipped", "at most 50");
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("two\nlines")]
    [InlineData("reads \u202Eforwards")]
    [InlineData("zero\u200Bwidth")]
    [InlineData("tagged \U000E0020 text")]
    public void A_description_that_is_not_short_plain_text_is_refused(string description)
    {
        var body = Valid();
        body.Description = description;

        Refused(Check(body), "description", "no control or format characters");
    }

    [Fact]
    public void A_description_over_the_length_is_refused_and_one_at_the_length_is_not()
    {
        var long_ = Valid();
        long_.Description = new string('a', 201);
        var exact = Valid();
        exact.Description = new string('a', 200);

        Refused(Check(long_), "description", "200");
        Check(exact).Should().BeEmpty();
    }

    [Theory]
    [InlineData("Invoice")]
    [InlineData("invoice_approved")]
    [InlineData("-leading")]
    [InlineData("")]
    public void A_key_that_is_not_lowercase_letters_digits_and_hyphens_is_refused(string key)
    {
        var errors = TestCaseRules.Check(key, Valid(), Lookups(), Options());

        errors.Should().ContainSingle();
        errors[0].Should().Contain("key: the key is lowercase letters, digits and hyphens");
    }

    [Fact]
    public void A_key_may_be_sixty_characters_and_not_sixty_one()
    {
        TestCaseRules.Check(new string('a', 60), Valid(), Lookups(), Options()).Should().BeEmpty();
        TestCaseRules.Check(new string('a', 61), Valid(), Lookups(), Options()).Should().ContainSingle();
    }

    [Fact]
    public void A_case_gives_at_most_the_entries_the_bound_allows()
    {
        var body = Valid();
        body.Given!.Entries = Enumerable.Range(0, 3).Select(i => (TestCaseEntry?)new TestCaseEntry { Ref = $"e{i}", Type = "note" }).ToList();
        body.When!.Entry = "e0";
        body.Expect!.Entries = [new ExpectedEntry { Ref = "e0", Status = "Published" }];

        Check(body, options: Options(entries: 3)).Should().BeEmpty("three entries sit at the bound");
        var over = Check(body, options: Options(entries: 2));
        over.Should().ContainSingle("the parts that name the entries are not refused for them").Which
            .Should().StartWith($"'{Key}': given.entries: ").And.Contain("at most 2").And.Contain("gives 3");
    }

    [Fact]
    public void A_case_with_many_problems_reports_the_first_ten_and_no_more()
    {
        var body = Valid();
        body.Given!.Entries = Enumerable.Range(0, 15).Select(i => (TestCaseEntry?)new TestCaseEntry { Ref = $"e{i}", Type = "ghost" }).ToList();

        var errors = Check(body, options: Options(entries: 20));

        errors.Should().HaveCount(10);
        errors.Should().OnlyContain(e => e.StartsWith($"'{Key}': "));
    }

    [Fact]
    public void A_name_quoted_in_a_message_has_its_control_characters_turned_to_question_marks()
    {
        var body = Valid();
        body.Given!.Entries![0]!.Type = "gh\u202Eost";
        body.Given.Entries[0]!.State = null;

        var errors = Check(body);

        errors.Should().ContainSingle();
        errors[0].Should().Contain("'gh?ost'").And.NotContain("\u202E");
    }

    [Fact]
    public void An_expected_email_has_to_be_there_and_say_what_to_match_in_plain_text()
    {
        var nothing = Valid();
        nothing.Expect!.Emails = [null];
        var empty = Valid();
        empty.Expect!.Emails = [new ExpectedEmail()];
        var control = Valid();
        control.Expect!.Emails = [new ExpectedEmail { To = "a@example.com", Subject = "Invoice\napproved" }];
        var blank = Valid();
        blank.Expect!.Emails = [new ExpectedEmail { BodyContains = "   " }];
        var alone = Valid();
        alone.Expect!.Emails = [new ExpectedEmail { BodyContains = "120" }];

        Refused(Check(nothing), "expect.emails[0]", "is empty");
        Refused(Check(empty), "expect.emails[0]", "to, subject, bodyContains");
        Refused(Check(control), "expect.emails[0].subject", "no control");
        Refused(Check(blank), "expect.emails[0].bodyContains", "1 to 200");
        Check(alone).Should().BeEmpty("one thing to match is enough");
    }

    [Fact]
    public void An_expected_sms_has_to_be_there_and_say_what_to_match_in_plain_text()
    {
        var nothing = Valid();
        nothing.Expect!.Sms = [null];
        var empty = Valid();
        empty.Expect!.Sms = [new ExpectedSms()];
        var control = Valid();
        control.Expect!.Sms = [new ExpectedSms { To = "+1555\u202E0100" }];

        Refused(Check(nothing), "expect.sms[0]", "is empty");
        Refused(Check(empty), "expect.sms[0]", "to, bodyContains");
        Refused(Check(control), "expect.sms[0].to", "no control");
    }

    [Fact]
    public void A_case_whose_only_expectation_is_an_empty_item_is_refused_for_the_item()
    {
        var body = Valid();
        body.Expect = new TestCaseExpect { Emails = [null] };

        Refused(Check(body), "expect.emails[0]", "is empty");
    }

    [Fact]
    public void The_text_an_expected_request_matches_on_is_plain_text()
    {
        var body = Valid();
        body.Expect!.Requests = [new ExpectedRequest { Request = "notify-erp", BodyContains = "a\u200Bb" }];

        Refused(Check(body), "expect.requests[0].bodyContains", "no control");
    }

    [Fact]
    public void A_number_the_store_cannot_write_back_is_refused_at_any_depth_and_names_the_field()
    {
        var given = Valid();
        given.Given!.Entries![0]!.Data = new() { ["total"] = double.PositiveInfinity };
        var nested = Valid();
        nested.When!.Data = new() { ["lines"] = new List<object> { 1L, new Dictionary<string, object> { ["price"] = double.NegativeInfinity } } };
        var blank = Valid();
        blank.When!.Data = new() { [" "] = 1L };
        var fine = Valid();
        fine.When!.Data = new() { ["big"] = 1e300, ["money"] = 12.5m, ["text"] = "x", ["none"] = null! };

        Refused(Check(given), "given.entries[0].data.total", "too large");
        Refused(Check(nested), "when.data.lines[1].price", "too large");
        Refused(Check(blank), "when.data", "blank field name");
        Check(fine).Should().BeEmpty("a finite number is stored as it is");
    }

    [Fact]
    public void An_expected_entry_has_to_say_what_to_match_besides_its_ref()
    {
        var onlyRef = Valid();
        onlyRef.Expect!.Entries = [new ExpectedEntry { Ref = "inv1" }];
        var onlyState = Valid();
        onlyState.Expect!.Entries = [new ExpectedEntry { Ref = "inv1", State = "Approved" }];
        var onlyStatus = Valid();
        onlyStatus.Expect!.Entries = [new ExpectedEntry { Ref = "inv1", Status = "Published" }];
        var nothing = Valid();
        nothing.Expect!.Entries = [null];

        Refused(Check(onlyRef), "expect.entries[0]", "state or status");
        Refused(Check(nothing), "expect.entries[0]", "is empty");
        Check(onlyState).Should().BeEmpty();
        Check(onlyStatus).Should().BeEmpty();
    }

    [Fact]
    public void An_expected_run_may_name_only_its_workflow_and_means_that_the_workflow_ran()
    {
        var onlyWorkflow = Valid();
        onlyWorkflow.Expect!.Runs = [new ExpectedRun { Workflow = "invoice-approved" }];
        var nothing = Valid();
        nothing.Expect!.Runs = [null];
        var noWorkflow = Valid();
        noWorkflow.Expect!.Runs = [new ExpectedRun { Status = "Succeeded" }];

        Check(onlyWorkflow).Should().BeEmpty("a run of the workflow is something a case can match");
        Refused(Check(nothing), "expect.runs[0]", "is empty");
        Refused(Check(noWorkflow), "expect.runs[0].workflow", "no workflow");
    }

    [Fact]
    public void Text_beyond_ascii_is_accepted_in_a_description_a_subject_and_a_skipped_name()
    {
        var body = Valid();
        body.Description = "Caf\u00E9 \u65E5\u672C\u8A9E \U0001F600";
        body.Expect!.Emails = [new ExpectedEmail { Subject = "Facture approuv\u00E9e \u65E5\u672C", BodyContains = "\U0001F600" }];
        body.Expect.Skipped = ["paiement-captur\u00E9"];

        Check(body).Should().BeEmpty("accents, CJK and an emoji without joiners are plain text");
    }

    [Fact]
    public void A_format_character_outside_the_basic_plane_is_turned_to_one_question_mark_in_a_quoted_name()
    {
        var body = Valid();
        body.Given!.Entries![0]!.Type = "gh\U000E0020ost";
        body.Given.Entries[0]!.State = null;

        var errors = Check(body);

        errors.Should().ContainSingle();
        errors[0].Should().Contain("'gh?ost'");
    }
}
