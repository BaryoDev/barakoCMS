using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;
using PhSchool.Module.ContentTypes;
using Xunit;
using static PhSchool.Module.Tests.TestSchool;

namespace PhSchool.Module.Tests;

/// <summary>What families owe, against the statement of each one.</summary>
[Collection(nameof(SchoolCollection))]
public class BalancesTests(SchoolHost host)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData("2027-06-16")]
    [InlineData("2027-08-20")]
    [InlineData("2027-12-31")]
    public async Task The_list_and_its_totals_are_the_sum_of_the_statements_to_the_centavo(string asOf)
    {
        var (school, learners) = await WithAccountsAsync(9);

        var list = await ReadAsync(school.Cashier, $"/api/schools/balances?schoolYear=2027&asOf={asOf}&pageSize=100");

        var rows = list.GetProperty("items").EnumerateArray().ToDictionary(r => r.GetProperty("learnerId").GetGuid());
        rows.Should().HaveCount(9);
        rows.Keys.Should().BeEquivalentTo(learners);
        long owed = 0, overdue = 0, charged = 0, credit = 0;
        foreach (var learner in learners)
        {
            var statement = await ReadAsync(school.Cashier, $"/api/schools/learners/{learner}/statement?schoolYear=2027&asOf={asOf}");
            var row = rows[learner].GetProperty("amounts");
            Centavos(row, "balance").Should().Be(Centavos(statement, "familyOwes"));
            Centavos(row, "overdue").Should().Be(Centavos(statement, "overdue"));
            Centavos(row, "charged").Should().Be(Centavos(statement.GetProperty("totals"), "charges"));
            Centavos(row, "credit").Should().Be(Centavos(statement, "familyCredit"));
            ShouldAddUp(row);
            owed += Centavos(statement, "familyOwes");
            overdue += Centavos(statement, "overdue");
            charged += Centavos(statement.GetProperty("totals"), "charges");
            credit += Centavos(statement, "familyCredit");
        }

        var totals = list.GetProperty("totals");
        ShouldAddUp(totals);
        (Centavos(totals, "balance"), Centavos(totals, "overdue"), Centavos(totals, "charged"), Centavos(totals, "credit")).Should().Be((owed, overdue, charged, credit));
        charged.Should().BePositive();
        (await ReadAsync(school.Principal, $"/api/schools/balances?schoolYear=2027&asOf={asOf}")).GetProperty("totals").GetRawText().Should().Be(totals.GetRawText());
    }

    [Fact]
    public async Task A_page_has_its_own_rows_and_the_totals_of_all_with_the_most_overdue_first()
    {
        var (school, learners) = await WithAccountsAsync(5);

        var pages = new List<JsonElement>();
        for (var page = 1; page <= 4; page++)
        {
            pages.Add(await ReadAsync(school.Cashier, $"/api/schools/balances?schoolYear=2027&asOf=2027-12-31&page={page}&pageSize=2"));
        }

        pages.Select(p => p.GetProperty("items").GetArrayLength()).Should().Equal(2, 2, 1, 0);
        pages.Should().OnlyContain(p => p.GetProperty("totalItems").GetInt32() == 5);
        pages.Select(p => p.GetProperty("totals").GetRawText()).Distinct().Should().ContainSingle();
        var rows = pages.SelectMany(p => p.GetProperty("items").EnumerateArray()).ToList();
        rows.Select(r => r.GetProperty("learnerId").GetGuid()).Should().BeEquivalentTo(learners);
        rows.Select(r => Centavos(r.GetProperty("amounts"), "overdue")).Should().BeInDescendingOrder();
        rows[0].GetProperty("displayName").GetString().Should().StartWith("Halimbawa");
        rows[0].GetProperty("section").GetString().Should().NotBeNullOrEmpty();
    }

    [Fact]
    public async Task A_section_has_the_families_of_that_section_and_one_who_came_back_is_one_account()
    {
        var school = await OpenAsync(host);
        var other = await school.AddSectionAsync("Sample B", school.Teacher);
        var stays = await school.AddLearnerAsync("HalimbawaA");
        await school.EnrolAsync(stays);
        var back = await school.AddLearnerAsync("HalimbawaB");
        var left = await school.EnrolAsync(back);
        await ShouldBeAsync(await StepAsync(school.Registrar, left, "TransferredOut", "2027-07-05", "Sample reason"), HttpStatusCode.OK);
        await school.EnrolAsync(back, other, on: "2027-08-02");
        await school.ApplyAsync(await school.AddLearnerAsync("HalimbawaC"));

        async Task<(Guid[] Learners, long Balance)> OfAsync(string section)
        {
            var list = await ReadAsync(school.Cashier, $"/api/schools/balances?schoolYear=2027&asOf=2027-12-31{section}");
            return ([.. list.GetProperty("items").EnumerateArray().Select(r => r.GetProperty("learnerId").GetGuid())], Centavos(list.GetProperty("totals"), "balance"));
        }

        var (first, second, all) = (await OfAsync($"&section={school.Section}"), await OfAsync($"&section={other}"), await OfAsync(""));

        first.Learners.Should().Equal(stays);
        second.Learners.Should().Equal(back);
        all.Learners.Should().BeEquivalentTo([stays, back], "nothing was charged to the third");
        (first.Balance, second.Balance, all.Balance).Should().Be((100_050L, 200_100L, 300_150L));
    }

    [Fact]
    public async Task Only_who_may_read_a_statement_reads_the_list_and_only_of_their_own_school()
    {
        var (school, _) = await WithAccountsAsync(1);
        var twin = await OpenAsync(host);
        const string path = "/api/schools/balances?schoolYear=2027&asOf=2027-12-31";

        foreach (var caller in new[] { school.Registrar, school.Teacher, school.HealthOfficer })
        {
            await ShouldBeAsync(await caller.GetAsync(path, Ct), HttpStatusCode.Forbidden);
        }

        foreach (var caller in new[] { school.Cashier, school.Principal, school.Auditor })
        {
            (await ReadAsync(caller, path)).GetProperty("totalItems").GetInt32().Should().Be(1);
        }

        (await ReadAsync(twin.Cashier, path)).GetProperty("totalItems").GetInt32().Should().Be(0);
        await ShouldBeAsync(await school.Cashier.GetAsync($"{path}&section={twin.Section}", Ct), HttpStatusCode.NotFound);
        await ShouldBeAsync(await school.Cashier.GetAsync("/api/schools/balances?schoolYear=2031", Ct), HttpStatusCode.NotFound);
    }

    private static void ShouldAddUp(JsonElement a)
    {
        Centavos(a, "balance").Should().Be(Centavos(a, "charged") - Centavos(a, "less") - Centavos(a, "paid"));
        var ages = Centavos(a, "days1To30") + Centavos(a, "days31To60") + Centavos(a, "days61To90") + Centavos(a, "over90Days");
        ages.Should().Be(Centavos(a, "overdue"));
        Centavos(a, "balance").Should().Be(Centavos(a, "notDue") + ages + Centavos(a, "dueDateNotDecided") - Centavos(a, "credit"));
    }

    private async Task<(TestSchool School, List<Guid> Learners)> WithAccountsAsync(int count)
    {
        var school = await OpenAsync(host);
        var random = new Random(20270815);
        var learners = new List<Guid>();
        for (var i = 0; i < count; i++)
        {
            var learner = await school.AddLearnerAsync($"Halimbawa{(char)('A' + i)}");
            var enrolment = await school.ApplyAsync(learner);
            learners.Add(learner);
            foreach (var day in new[] { "2027-06-15", "2027-08-01", "2027-09-20", "2027-11-10" })
            {
                await school.AddAsync(school.Cashier, SchoolTypes.LedgerEntry, Entry(enrolment, "charge", random.Next(1, 900_000) / 100m, on: day));
            }

            await school.AddAsync(school.Cashier, SchoolTypes.LedgerEntry, Entry(enrolment, "discount", 12.34m, on: "2027-06-16"));
            if (i % 3 == 0)
            {
                await school.AddAsync(school.Cashier, SchoolTypes.Instalment, new { Enrolment = enrolment, Number = 1, DueOn = "2027-07-15", Amount = 1000.01m });
                await school.AddAsync(school.Cashier, SchoolTypes.Instalment, new { Enrolment = enrolment, Number = 2, DueOn = "2027-12-31", Amount = 2000.02m });
            }

            if (i % 4 == 1)
            {
                await school.WithdrawSubsidyAsync(enrolment, 50.05m);
            }

            // The third pays far more than is charged, so the school holds money for that family.
            var paid = i == 2 ? 60_000.07m : random.Next(1, 500_000) / 100m;
            await ShouldBeAsync(await school.Cashier.PostAsJsonAsync($"/api/schools/enrolments/{enrolment}/payments", new { amount = paid, paidOn = "2027-06-20" }, Ct), HttpStatusCode.OK);
        }

        return (school, learners);
    }

    private static long Centavos(JsonElement of, string name) => (long)(of.GetProperty(name).GetDecimal() * 100);
}
