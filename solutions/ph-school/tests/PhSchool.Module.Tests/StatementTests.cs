using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;
using PhSchool.Module.ContentTypes;
using Xunit;
using static PhSchool.Module.Tests.TestSchool;

namespace PhSchool.Module.Tests;

[Collection(nameof(SchoolCollection))]
public class StatementTests(SchoolHost host)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task The_statement_equals_a_sum_in_centavos_of_the_entries_posted()
    {
        var school = await OpenAsync(host);
        var learner = await school.AddLearnerAsync();
        var enrolment = await school.ApplyAsync(learner);
        var other = await school.ApplyAsync(await school.AddLearnerAsync("Iba"));
        var random = new Random(20270614);
        long family = 0, subsidy = 0;
        var lines = 0;
        var voidable = new List<(Guid Id, string Kind, long Family, long Subsidy)>();

        for (var i = 0; i < 40; i++)
        {
            long centavos = random.Next(1, 2_500_000);
            // A refund is at most what the family paid, so it is a part of that here.
            var refundable = voidable.Where(v => v.Kind is "payment" or "refund" && v.Subsidy == 0).Sum(v => -v.Family);
            centavos = i % 7 == 6 ? 1 + (long)(random.NextDouble() * (refundable - 1)) : centavos;
            var (kind, program, toFamily, toSubsidy) = (i % 7) switch
            {
                0 or 1 => ("charge", null, centavos, 0L),
                2 => ("discount", null, -centavos, 0L),
                3 => ("subsidy", "SAMPLE-PROGRAM", -centavos, centavos),
                4 => ("payment", (string?)null, -centavos, 0L),
                5 => ("payment", "SAMPLE-PROGRAM", 0L, -centavos),
                _ => ("refund", null, centavos, 0L),
            };
            var data = (Dictionary<string, object>)Entry(enrolment, kind, centavos / 100m, on: kind == "refund" ? "2027-06-20" : "2027-06-15");
            if (program is not null)
            {
                data["Program"] = program;
            }

            var id = kind == "payment"
                ? await PayAsync(school, enrolment, centavos / 100m, program)
                : await school.AddAsync(school.Cashier, SchoolTypes.LedgerEntry, data);
            voidable.Add((id, kind, toFamily, toSubsidy));
            (family, subsidy, lines) = (family + toFamily, subsidy + toSubsidy, lines + 1);

            if (i % 9 == 8)
            {
                var pick = voidable[random.Next(voidable.Count)];
                voidable.Remove(pick);
                await ShouldBeAsync(await VoidAsync(school, pick.Id), HttpStatusCode.OK);
                (family, subsidy, lines) = (family - pick.Family, subsidy - pick.Subsidy, lines + 1);
            }
        }

        await school.AddAsync(school.Cashier, SchoolTypes.LedgerEntry, Entry(other, "charge", 77.77m));

        var statement = await ReadAsync(school.Cashier, $"/api/schools/learners/{learner}/statement?schoolYear=2027&asOf=2027-12-31");

        lines.Should().Be(44);
        statement.GetProperty("lines").GetArrayLength().Should().Be(lines);
        Centavos(statement, "familyOwes").Should().Be(family);
        Centavos(statement, "subsidyOwes").Should().Be(subsidy);
        statement.GetProperty("lines").EnumerateArray().Sum(l => Centavos(l, "familyEffect")).Should().Be(family);
        var early = await ReadAsync(school.Cashier, $"/api/schools/learners/{learner}/statement?schoolYear=2027&asOf=2027-06-01");
        Centavos(early, "familyOwes").Should().Be(0, "every entry is dated later");
    }

    [Fact]
    public async Task Many_people_voiding_one_entry_at_once_void_it_once()
    {
        var school = await OpenAsync(host);
        var learner = await school.AddLearnerAsync();
        var enrolment = await school.ApplyAsync(learner);
        await school.AddAsync(school.Cashier, SchoolTypes.LedgerEntry, Entry(enrolment, "charge", 1000m));
        var payment = await PayAsync(school, enrolment, 250.25m);

        // Half by the endpoint and half by the generic route.
        var generic = (Dictionary<string, object>)Entry(enrolment, "void", 250.25m, payment, "Sample reason");
        generic["EntryDate"] = "2027-06-25";
        var sent = await Task.WhenAll(Enumerable.Range(0, 8).Select(i => i % 2 == 0
            ? VoidAsync(school, payment)
            : CreateAsync(school.Cashier, SchoolTypes.LedgerEntry, generic)));

        sent.Count(r => r.StatusCode == HttpStatusCode.OK).Should().Be(1);
        foreach (var refused in sent.Where(r => r.StatusCode != HttpStatusCode.OK))
        {
            (await ShouldBeAsync(refused, HttpStatusCode.BadRequest)).Should().Contain("already voided");
        }

        var statement = await ReadAsync(school.Auditor, $"/api/schools/learners/{learner}/statement?schoolYear=2027&asOf=2027-12-31");
        Centavos(statement, "familyOwes").Should().Be(100_000);
        statement.GetProperty("lines").GetArrayLength().Should().Be(3);
    }

    [Fact]
    public async Task Payments_at_once_for_one_learner_keep_their_order_and_places()
    {
        var school = await OpenAsync(host);
        var learner = await school.AddLearnerAsync();
        var enrolment = await school.ApplyAsync(learner);

        var paid = await Task.WhenAll(Enumerable.Range(1, 8).Select(i => PayAsync(school, enrolment, i)));

        var places = new List<long>();
        foreach (var id in paid)
        {
            places.Add((long)(await school.StoredAsync(id))!.Data["Sequence"]);
        }

        places.Order().Should().Equal(1L, 2L, 3L, 4L, 5L, 6L, 7L, 8L);
        var statement = await ReadAsync(school.Principal, $"/api/schools/learners/{learner}/statement?schoolYear=2027&asOf=2027-12-31");
        Centavos(statement, "familyOwes").Should().Be(-3600);
        Centavos(statement, "familyCredit").Should().Be(3600);
    }

    [Fact]
    public async Task Only_a_cashier_posts_and_only_those_who_see_payments_read_a_statement()
    {
        var school = await OpenAsync(host);
        var learner = await school.AddLearnerAsync();
        var enrolment = await school.ApplyAsync(learner);
        var payment = await PayAsync(school, enrolment, 10m);

        foreach (var caller in new[] { school.Registrar, school.Teacher, school.Principal, school.Auditor })
        {
            var pay = await caller.PostAsJsonAsync($"/api/schools/enrolments/{enrolment}/payments", new { amount = 1, paidOn = "2027-06-20" }, Ct);
            var cancel = await caller.PostAsJsonAsync($"/api/schools/ledger/{payment}/void", new { voidedOn = "2027-06-20", reason = "Sample" }, Ct);
            await ShouldBeAsync(pay, HttpStatusCode.Forbidden);
            await ShouldBeAsync(cancel, HttpStatusCode.Forbidden);
        }

        var path = $"/api/schools/learners/{learner}/statement?schoolYear=2027";
        foreach (var caller in new[] { school.Registrar, school.Teacher })
        {
            await ShouldBeAsync(await caller.GetAsync(path, Ct), HttpStatusCode.Forbidden);
        }

        foreach (var caller in new[] { school.Cashier, school.Principal, school.Auditor })
        {
            await ShouldBeAsync(await caller.GetAsync(path, Ct), HttpStatusCode.OK);
        }

        await ShouldBeAsync(await host.CreateClient().GetAsync(path, Ct), HttpStatusCode.Unauthorized);
    }

    [Theory]
    [InlineData("0")]
    [InlineData("-5")]
    [InlineData("10.005")]
    public async Task A_payment_that_is_not_an_amount_of_money_is_refused(string amount)
    {
        var school = await OpenAsync(host);
        var enrolment = await school.ApplyAsync(await school.AddLearnerAsync());

        var response = await school.Cashier.PostAsJsonAsync($"/api/schools/enrolments/{enrolment}/payments",
            new { amount = decimal.Parse(amount, System.Globalization.CultureInfo.InvariantCulture), paidOn = "2027-06-20" }, Ct);

        await ShouldBeAsync(response, HttpStatusCode.BadRequest);
        (await ListIdsAsync(school.Cashier, SchoolTypes.LedgerEntry)).Should().BeEmpty();
    }

    // The test's own reading of the JSON, so it does not lean on the code it checks.
    private static long Centavos(JsonElement from, string name)
    {
        var centavos = from.GetProperty(name).GetDecimal() * 100;
        centavos.Should().Be(decimal.Truncate(centavos), name);
        return (long)centavos;
    }

    private static async Task<Guid> PayAsync(TestSchool school, Guid enrolment, decimal amount, string? program = null)
    {
        var response = await school.Cashier.PostAsJsonAsync($"/api/schools/enrolments/{enrolment}/payments", new { amount, paidOn = "2027-06-20", program }, Ct);
        return JsonDocument.Parse(await ShouldBeAsync(response, HttpStatusCode.OK)).RootElement.GetProperty("id").GetGuid();
    }

    private static Task<HttpResponseMessage> VoidAsync(TestSchool school, Guid entry) =>
        school.Cashier.PostAsJsonAsync($"/api/schools/ledger/{entry}/void", new { voidedOn = "2027-06-25", reason = "Sample reason" }, Ct);
}
