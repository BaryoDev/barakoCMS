using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using barakoCMS.Models;
using FluentAssertions;
using PhSchool.Module.ContentTypes;
using Xunit;
using static PhSchool.Module.Tests.TestSchool;

namespace PhSchool.Module.Tests;

/// <summary>What stops one receipt, one date or one refund from being posted that no school could mean.</summary>
[Collection(nameof(SchoolCollection))]
public class PostingRuleTests(SchoolHost host)
{
    private const string Used = "ledger.receipt.used";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task One_receipt_sent_five_times_at_once_is_posted_once()
    {
        var (school, learner, enrolment) = await StartedAsync();

        var sent = await Task.WhenAll(Enumerable.Range(0, 5).Select(i => PayAsync(school.Cashier, enrolment, 500m, i % 2 == 0 ? "OR-7001" : " or - 7001")));

        sent.Count(r => r.StatusCode == HttpStatusCode.OK).Should().Be(1);
        foreach (var refused in sent.Where(r => r.StatusCode != HttpStatusCode.OK))
        {
            var body = JsonDocument.Parse(await ShouldBeAsync(refused, HttpStatusCode.Conflict)).RootElement;
            body.GetProperty("code").GetString().Should().Be(Used);
        }

        (await StatementAsync(school, learner)).GetProperty("familyOwes").GetDecimal().Should().Be(500.50m);
    }

    [Fact]
    public async Task One_receipt_for_two_siblings_is_posted_when_accepted_and_stays_flagged()
    {
        var (school, _, enrolment) = await StartedAsync();
        var (sibling, second) = await EnrolledAsync(school, "Kapatid");
        await ShouldBeAsync(await PayAsync(school.Cashier, enrolment, 500m, "OR-7002"), HttpStatusCode.OK);

        var refused = await ShouldBeAsync(await PayAsync(school.Cashier, second, 300m, "OR-7002"), HttpStatusCode.Conflict);
        var paid = JsonDocument.Parse(await ShouldBeAsync(await PayAsync(school.Cashier, second, 300m, "OR-7002", accept: true), HttpStatusCode.OK)).RootElement;
        var plain = JsonDocument.Parse(await ShouldBeAsync(await PayAsync(school.Cashier, second, 1m, "OR-7003", accept: true), HttpStatusCode.OK)).RootElement;

        var used = JsonDocument.Parse(refused).RootElement.GetProperty("usedBy").EnumerateArray().Should().ContainSingle().Subject;
        used.GetProperty("date").GetString().Should().Be("2027-06-20");
        used.GetProperty("amount").GetDecimal().Should().Be(500m);
        refused.Should().NotContain("Halimbawa").And.NotContain(enrolment.ToString());
        Codes(paid).Should().Contain("ledger.reference.duplicate");
        (await school.StoredAsync(paid.GetProperty("id").GetGuid()))!.Data["AcceptUsedReceipt"].Should().Be(true);
        (await school.StoredAsync(plain.GetProperty("id").GetGuid()))!.Data.Should().NotContainKey("AcceptUsedReceipt", "nothing had the number");
        (await StatementAsync(school, sibling)).GetProperty("lines").EnumerateArray().Where(l => l.GetProperty("acceptedUsedReceipt").GetBoolean())
            .Should().ContainSingle().Which.GetProperty("reference").GetString().Should().Be("OR-7002");
    }

    [Fact]
    public async Task Who_may_post_but_not_read_payments_is_not_told_when_or_how_much()
    {
        var (school, _, enrolment) = await StartedAsync();
        await ShouldBeAsync(await PayAsync(school.Cashier, enrolment, 512.25m, "OR-7004"), HttpStatusCode.OK);
        var clerk = await StaffRoles.SignInWithAsync(host, school, SchoolTypes.LedgerEntry, [SchoolCapabilities.PostToLedger], SchoolTypes.Enrolment, SchoolTypes.Learner, SchoolTypes.SchoolYear);

        var refused = await ShouldBeAsync(await PayAsync(clerk, enrolment, 10m, "OR-7004"), HttpStatusCode.Conflict);

        refused.Should().Contain(Used).And.NotContain("512").And.NotContain("2027-06-20");
    }

    [Fact]
    public async Task The_entry_routes_refuse_a_used_receipt_as_well()
    {
        var (school, _, enrolment) = await StartedAsync();
        await ShouldBeAsync(await PayAsync(school.Cashier, enrolment, 500m, "OR-7005"), HttpStatusCode.OK);
        var again = (Dictionary<string, object>)Entry(enrolment, "payment", 500m);
        again["ReferenceNumber"] = " or-7 005";
        var twice = new Dictionary<string, object>(again) { ["ReferenceNumber"] = "OR-7006" };

        var one = await CreateAsync(school.Cashier, SchoolTypes.LedgerEntry, again);
        var batch = await school.Cashier.PostAsJsonAsync("/api/contents/batch", new
        {
            steps = new[]
            {
                new { op = "create", id = Guid.NewGuid(), contentType = "ledger-entry", data = Named(twice) },
                new { op = "create", id = Guid.NewGuid(), contentType = "ledger-entry", data = Named(twice) },
            },
        }, Ct);

        (await ShouldBeAsync(one, HttpStatusCode.BadRequest)).Should().Contain("say so on the payment");
        (await ShouldBeAsync(batch, HttpStatusCode.BadRequest)).Should().Contain("say so on the payment");
        again["AcceptUsedReceipt"] = true;
        await ShouldBeAsync(await CreateAsync(school.Cashier, SchoolTypes.LedgerEntry, again), HttpStatusCode.OK);
    }

    [Fact]
    public async Task One_remittance_of_a_programme_covers_many_learners_and_each_of_them_once()
    {
        var (school, _, enrolment) = await StartedAsync();
        var (_, second) = await EnrolledAsync(school, "Kapatid");

        await ShouldBeAsync(await PayAsync(school.Cashier, enrolment, 10m, "SAMPLE-ADA-1", program: "sample-voucher"), HttpStatusCode.OK);
        var other = JsonDocument.Parse(await ShouldBeAsync(await PayAsync(school.Cashier, second, 10m, "SAMPLE-ADA-1", program: "sample-voucher"), HttpStatusCode.OK)).RootElement;

        Codes(other).Should().Contain("ledger.reference.shared-by-subsidy");
        await ShouldBeAsync(await PayAsync(school.Cashier, second, 10m, "SAMPLE-ADA-1", program: "sample-voucher"), HttpStatusCode.Conflict);
        await ShouldBeAsync(await PayAsync(school.Cashier, second, 10m, "SAMPLE-ADA-1"), HttpStatusCode.Conflict);
    }

    [Fact]
    public async Task A_date_no_school_year_could_mean_is_refused_and_one_to_come_is_flagged()
    {
        var (school, learner, enrolment) = await StartedAsync();
        var later = DateOnly.FromDateTime(DateTime.UtcNow).AddDays(3);
        var early = DateOnly.FromDateTime(DateTime.UtcNow).AddDays(-3);

        foreach (var on in new[] { "2072-07-01", "2030-06-01", "2026-05-31" })
        {
            (await ShouldBeAsync(await PayAsync(school.Cashier, enrolment, 1m, on: on), HttpStatusCode.BadRequest, on)).Should().Contain("1 Jun 2026").And.Contain("31 May 2030");
        }

        foreach (var on in new[] { "2030-05-31", "2026-06-01" })
        {
            await ShouldBeAsync(await PayAsync(school.Cashier, enrolment, 1m, on: on), HttpStatusCode.OK, on);
        }

        await SetYearAsync(school, ("PostUntil", "2027-12-31"), ("PostFrom", "2026-01-01"));
        await ShouldBeAsync(await PayAsync(school.Cashier, enrolment, 1m, on: "2028-01-01"), HttpStatusCode.BadRequest);
        await SetYearAsync(school, ("PostUntil", later.ToString("yyyy-MM-dd")));
        var coming = JsonDocument.Parse(await ShouldBeAsync(await PayAsync(school.Cashier, enrolment, 1m, on: later.ToString("yyyy-MM-dd")), HttpStatusCode.OK)).RootElement;
        var past = JsonDocument.Parse(await ShouldBeAsync(await PayAsync(school.Cashier, enrolment, 1m, on: early.ToString("yyyy-MM-dd")), HttpStatusCode.OK)).RootElement;
        Codes(coming).Should().Equal("ledger.date.future");
        Codes(past).Should().BeEmpty();
        (await StatementAsync(school, learner)).GetProperty("lastEntryOn").GetString().Should().NotBeNull();
    }

    [Fact]
    public async Task A_payment_of_another_age_stored_before_the_check_can_be_voided_and_sets_no_date()
    {
        var (school, learner, enrolment) = await StartedAsync();
        var payment = JsonDocument.Parse(await ShouldBeAsync(await PayAsync(school.Cashier, enrolment, 100m), HttpStatusCode.OK)).RootElement.GetProperty("id").GetGuid();
        var old = await PlantAsync(school, payment, e =>
        {
            e.Id = Guid.NewGuid();
            e.Data["EntryDate"] = "2072-07-01";
            e.Data["Number"] = "PAY-900000";
            e.Data["Sequence"] = 3;
        });

        (await StatementAsync(school, learner, null)).GetProperty("lastEntryOn").GetString().Should().Be("2027-06-20");
        (await StatementAsync(school, learner, null)).GetProperty("asOf").GetString().Should().Be(TodayInManila());
        await ShouldBeAsync(await VoidAsync(school, old, "2072-07-02"), HttpStatusCode.BadRequest);
        await ShouldBeAsync(await VoidAsync(school, old, "2072-07-01"), HttpStatusCode.OK);
    }

    [Fact]
    public async Task A_refund_is_never_more_than_was_paid_and_more_than_the_credit_is_flagged()
    {
        var (school, _, enrolment) = await StartedAsync();
        const string MoreThanPaid = "ledger.refund.more-than-paid";

        (await ShouldBeAsync(await RefundAsync(school, enrolment, 50_000m), HttpStatusCode.BadRequest)).Should().Contain("paid");
        var payment = JsonDocument.Parse(await ShouldBeAsync(await PayAsync(school.Cashier, enrolment, 1200.50m), HttpStatusCode.OK)).RootElement.GetProperty("id").GetGuid();
        await ShouldBeAsync(await RefundAsync(school, enrolment, 1200.51m), HttpStatusCode.BadRequest);
        await ShouldBeAsync(await RefundAsync(school, enrolment, 1m, "sample-voucher"), HttpStatusCode.BadRequest, "the programme paid nothing");
        await ShouldBeAsync(await RefundAsync(school, enrolment, 200m), HttpStatusCode.OK);
        await ShouldBeAsync(await RefundAsync(school, enrolment, 1000.51m), HttpStatusCode.BadRequest);
        await ShouldBeAsync(await RefundAsync(school, enrolment, 1000.50m), HttpStatusCode.OK);

        var voided = JsonDocument.Parse(await ShouldBeAsync(await VoidAsync(school, payment, "2027-06-25"), HttpStatusCode.OK)).RootElement;
        Codes(voided).Should().Contain(MoreThanPaid);
    }

    [Fact]
    public async Task A_refund_is_not_dated_before_the_money_it_gives_back_was_paid()
    {
        var (school, _, enrolment) = await StartedAsync();
        async Task PaidAsync(decimal amount, string on) =>
            await ShouldBeAsync(await school.Cashier.PostAsJsonAsync($"/api/schools/enrolments/{enrolment}/payments", new { amount, paidOn = on }, Ct), HttpStatusCode.OK);
        async Task<HttpResponseMessage> GiveBackAsync(decimal amount, string on) =>
            await school.Cashier.PostAsJsonAsync($"/api/schools/enrolments/{enrolment}/refunds", new { amount, refundedOn = on, reason = "Sample overpayment" }, Ct);
        await PaidAsync(100m, "2027-06-10");
        await PaidAsync(100m, "2027-06-20");

        (await ShouldBeAsync(await GiveBackAsync(100.01m, "2027-06-19"), HttpStatusCode.BadRequest)).Should().Contain("before the money it gives back was paid");
        await ShouldBeAsync(await GiveBackAsync(100m, "2027-06-12"), HttpStatusCode.OK);
        // The first payment is all given back on the 12th, so what is left came in on the 20th.
        (await ShouldBeAsync(await GiveBackAsync(50m, "2027-06-11"), HttpStatusCode.BadRequest)).Should().Contain("before the money it gives back was paid");
        await ShouldBeAsync(await GiveBackAsync(50m, "2027-06-20"), HttpStatusCode.OK);
    }

    [Theory]
    [InlineData("OR\u20137020")]
    [InlineData("\uFF2F\uFF32\uFF0D\uFF17\uFF10\uFF12\uFF10")]
    [InlineData("O\u200BR-70\u00AD20\u2060")]
    [InlineData("or\u22127020\uFE0F")]
    public async Task A_number_that_only_looks_like_another_one_is_used_too(string same)
    {
        var (school, _, enrolment) = await StartedAsync();
        await ShouldBeAsync(await PayAsync(school.Cashier, enrolment, 500m, "OR-7020"), HttpStatusCode.OK);

        (await ShouldBeAsync(await PayAsync(school.Cashier, enrolment, 300m, same), HttpStatusCode.Conflict)).Should().Contain(Used);
        await ShouldBeAsync(await PayAsync(school.Cashier, enrolment, 300m, "OR-7021"), HttpStatusCode.OK);

        var (other, _, theirs) = await StartedAsync();
        await ShouldBeAsync(await PayAsync(other.Cashier, theirs, 500m, same), HttpStatusCode.OK);
        (await ShouldBeAsync(await PayAsync(other.Cashier, theirs, 300m, "OR-7020"), HttpStatusCode.Conflict)).Should().Contain(Used);
    }

    [Fact]
    public async Task A_number_of_the_systems_own_series_is_refused_unless_the_system_gave_it()
    {
        var (school, _, enrolment) = await StartedAsync();
        var (_, second) = await EnrolledAsync(school, "Kapatid");

        (await ShouldBeAsync(await PayAsync(school.Cashier, enrolment, 500m, "pay \u2013 000001"), HttpStatusCode.BadRequest)).Should().Contain("given by this system");
        var own = JsonDocument.Parse(await ShouldBeAsync(await PayAsync(school.Cashier, enrolment, 500m), HttpStatusCode.OK)).RootElement.GetProperty("id").GetGuid();
        var number = (await school.StoredAsync(own))!.Data["Number"].ToString();
        number.Should().Be("PAY-000001");
        (await ShouldBeAsync(await PayAsync(school.Cashier, second, 300m, number), HttpStatusCode.Conflict)).Should().Contain(Used);
        await ShouldBeAsync(await PayAsync(school.Cashier, second, 300m, number, accept: true), HttpStatusCode.OK);
        (await ShouldBeAsync(await PayAsync(school.Cashier, second, 300m, "\u200B"), HttpStatusCode.BadRequest)).Should().Contain("nothing in it that prints");
    }

    [Fact]
    public async Task One_entry_is_at_most_a_hundred_million_pesos()
    {
        var (school, _, enrolment) = await StartedAsync();

        (await ShouldBeAsync(await PayAsync(school.Cashier, enrolment, 100_000_000.01m), HttpStatusCode.BadRequest)).Should().Contain("100,000,000 pesos");
        await ShouldBeAsync(await PayAsync(school.Cashier, enrolment, 100_000_000m), HttpStatusCode.OK);
    }

    [Fact]
    public async Task A_refund_above_the_credit_posts_with_a_flag()
    {
        var (school, _, enrolment) = await StartedAsync();
        await ShouldBeAsync(await PayAsync(school.Cashier, enrolment, 1200.50m), HttpStatusCode.OK);
        var clerk = school.Cashier;

        var within = await FlagsOfRefundAsync(200m);
        var above = await FlagsOfRefundAsync(0.01m);

        within.Should().NotContain("ledger.refund.more-than-credit");
        above.Should().Contain("ledger.refund.more-than-credit");

        async Task<IReadOnlyList<string>> FlagsOfRefundAsync(decimal amount) => Codes(JsonDocument.Parse(await ShouldBeAsync(
            await clerk.PostAsJsonAsync($"/api/schools/enrolments/{enrolment}/refunds", new { amount, refundedOn = "2027-06-22", reason = "Sample overpayment" }, Ct),
            HttpStatusCode.OK)).RootElement);
    }

    [Fact]
    public async Task A_lost_answer_can_be_asked_for_and_never_becomes_a_second_payment()
    {
        var (school, _, enrolment) = await StartedAsync();
        var key = Guid.NewGuid().ToString();
        (await AskAsync(school.Cashier, key)).GetProperty("posted").GetBoolean().Should().BeFalse();

        var first = await ShouldBeAsync(await PayAsync(school.Cashier, enrolment, 500m, "OR-7010", key: key), HttpStatusCode.OK);
        var again = await PayAsync(school.Cashier, enrolment, 500m, "OR-7010", key: key);

        again.Headers.GetValues("Idempotent-Replayed").Should().Equal("true");
        (await ShouldBeAsync(again, HttpStatusCode.OK)).Should().Be(first);
        var asked = await AskAsync(school.Cashier, key);
        asked.GetProperty("posted").GetBoolean().Should().BeTrue();
        var entry = asked.GetProperty("entries").EnumerateArray().Should().ContainSingle().Subject;
        entry.GetProperty("id").GetGuid().Should().Be(JsonDocument.Parse(first).RootElement.GetProperty("id").GetGuid());
        entry.GetProperty("number").GetString().Should().StartWith("PAY-");
        entry.GetProperty("amount").GetDecimal().Should().Be(500m);
        entry.GetProperty("enrolmentId").GetGuid().Should().Be(enrolment);

        var colleague = await school.SignInAsync(Roles.SchoolRoles.Cashier);
        (await AskAsync(colleague, key)).GetProperty("posted").GetBoolean().Should().BeFalse("the key is one person's");
        await ShouldBeAsync(await school.Registrar.SendAsync(Question(key), Ct), HttpStatusCode.Forbidden);
        await ShouldBeAsync(await school.Cashier.GetAsync("/api/schools/ledger/posted", Ct), HttpStatusCode.BadRequest);
        var (other, _, _) = await StartedAsync();
        (await AskAsync(other.Cashier, key)).GetProperty("posted").GetBoolean().Should().BeFalse();
    }

    [Fact]
    public async Task A_caller_cannot_write_the_mark_that_answers_for_a_request()
    {
        var (school, _, enrolment) = await StartedAsync();
        var data = (Dictionary<string, object>)Entry(enrolment, "payment", 5m);
        data["RequestMark"] = "Sample";

        var id = await school.AddAsync(school.Cashier, SchoolTypes.LedgerEntry, data);

        (await school.StoredAsync(id))!.Data.Should().NotContainKey("RequestMark");
    }

    private static string TodayInManila() => DateTime.UtcNow.AddHours(8).ToString("yyyy-MM-dd");

    private static HttpRequestMessage Question(string key) => new(HttpMethod.Get, "/api/schools/ledger/posted") { Headers = { { "Idempotency-Key", key } } };

    private static async Task<JsonElement> AskAsync(HttpClient caller, string key) =>
        JsonDocument.Parse(await ShouldBeAsync(await caller.SendAsync(Question(key), Ct), HttpStatusCode.OK)).RootElement;

    private static async Task<HttpResponseMessage> PayAsync(
        HttpClient caller, Guid enrolment, decimal amount, string? receipt = null, bool? accept = null, string? program = null, string on = "2027-06-20", string? key = null)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, $"/api/schools/enrolments/{enrolment}/payments")
        {
            Content = JsonContent.Create(new { amount, paidOn = on, receiptNumber = receipt, acceptUsedReceipt = accept, program }),
        };
        if (key is not null)
        {
            request.Headers.Add("Idempotency-Key", key);
        }

        return await caller.SendAsync(request, Ct);
    }

    private static Task<HttpResponseMessage> RefundAsync(TestSchool school, Guid enrolment, decimal amount, string? program = null) =>
        CreateAsync(school.Cashier, SchoolTypes.LedgerEntry, Entry(enrolment, "refund", amount, on: "2027-06-22", program: program));

    private static Task<HttpResponseMessage> VoidAsync(TestSchool school, Guid entry, string on) =>
        school.Cashier.PostAsJsonAsync($"/api/schools/ledger/{entry}/void", new { voidedOn = on, reason = "Sample reason" }, Ct);

    private static IReadOnlyList<string> Codes(JsonElement posted) =>
        [.. posted.GetProperty("flags").EnumerateArray().Select(f => f.GetProperty("code").GetString()!)];

    private static Task<JsonElement> StatementAsync(TestSchool school, Guid learner, string? asOf = "2027-12-31") =>
        ReadAsync(school.Cashier, $"/api/schools/learners/{learner}/statement?schoolYear=2027{(asOf is null ? null : $"&asOf={asOf}")}");

    private static async Task SetYearAsync(TestSchool school, params (string, object)[] settings) =>
        await ShouldBeAsync(await school.UpdateAsync(school.Registrar, school.Year, settings), HttpStatusCode.OK);

    /// <summary>A copy of a stored entry, changed, written past every check a caller meets.</summary>
    private async Task<Guid> PlantAsync(TestSchool school, Guid like, Action<Content> change)
    {
        await using var session = host.OpenSession(school.Slug);
        var entry = JsonSerializer.Deserialize<Content>(JsonSerializer.Serialize((await session.LoadAsync<Content>(like, Ct))!))!;
        var stored = (await session.LoadAsync<Content>(like, Ct))!;
        entry.Data = new Dictionary<string, object>(stored.Data);
        change(entry);
        session.Store(entry);
        await session.SaveChangesAsync(Ct);
        return entry.Id;
    }

    private async Task<(TestSchool School, Guid Learner, Guid Enrolment)> StartedAsync()
    {
        var school = await OpenAsync(host);
        var (learner, enrolment) = await EnrolledAsync(school, "Halimbawa");
        return (school, learner, enrolment);
    }

    private static async Task<(Guid Learner, Guid Enrolment)> EnrolledAsync(TestSchool school, string lastName)
    {
        var learner = await school.AddLearnerAsync(lastName);
        return (learner, await school.EnrolAsync(learner));
    }
}
