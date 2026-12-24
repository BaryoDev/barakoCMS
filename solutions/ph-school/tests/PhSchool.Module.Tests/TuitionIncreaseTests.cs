using System.Net;
using System.Text.Json;
using FluentAssertions;
using PhSchool.Module.ContentTypes;
using Xunit;
using static PhSchool.Module.Tests.TestSchool;

namespace PhSchool.Module.Tests;

[Collection(nameof(SchoolCollection))]
public class TuitionIncreaseTests(SchoolHost host)
{
    private const string Path = "/api/schools/tuition-increase?schoolYear=2027";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_minimum_missed_by_one_centavo_is_reported_and_one_met_exactly_is_not()
    {
        var school = await OpenAsync(host);
        // 70% is 70,000.707 and 20% is 20,000.202, so the least whole amounts are 70,000.71 and 20,000.21.
        var increase = await RecordAsync(school, 100001.01m);
        var pay = await SpendAsync(school, increase, "pay-and-benefits", 70000.70m);
        await SpendAsync(school, increase, "facilities-and-operating-costs", 15000.21m);
        await SpendAsync(school, increase, "facilities-and-operating-costs", 5000m);
        await SpendAsync(school, increase, "other", 1.10m);

        var oneShort = await ReadAsync(school.Auditor, Path);
        await ShouldBeAsync(await school.UpdateAsync(school.Principal, pay, ("Amount", 70000.71m)), HttpStatusCode.OK);
        var met = await ReadAsync(school.Auditor, Path);

        Minimums(oneShort).Should().Equal(("PayAndBenefits", 70, 70000.71m, 70000.70m, 0.01m, false), ("FacilitiesAndOperatingCosts", 20, 20000.21m, 20000.21m, 0m, true));
        Codes(oneShort).Should().Equal("tuition.increase.below-minimum");
        oneShort.GetProperty("flags")[0].GetProperty("message").GetString().Should().Contain("PHP 70,000.70").And.Contain("PHP 0.01 is missing");
        oneShort.GetProperty("used").GetDecimal().Should().Be(90002.01m);
        oneShort.GetProperty("notYetUsed").GetDecimal().Should().Be(9999.00m);
        oneShort.GetProperty("uses").GetArrayLength().Should().Be(4);

        Minimums(met)[0].Should().Be(("PayAndBenefits", 70, 70000.71m, 70000.71m, 0m, true));
        Codes(met).Should().BeEmpty();
        met.GetProperty("rule").GetProperty("paragraph").GetString().Should().Be("Sec. 4");
        met.GetProperty("rule").GetProperty("status").GetString().Should().Be("OfficialText");
        met.GetProperty("consultation").GetProperty("heldOn").GetString().Should().Be("2026-02-10");
        met.GetProperty("consultation").GetProperty("whoWasTold").GetString().Should().Be("Sample parents of all grades");
    }

    [Fact]
    public async Task What_is_not_entered_is_reported_and_stops_nothing()
    {
        var school = await OpenAsync(host);
        var none = await ReadAsync(school.Auditor, Path);
        var increase = await school.AddAsync(school.Principal, SchoolTypes.TuitionIncrease, new { SchoolYear = school.Year });
        await SpendAsync(school, increase, "pay-and-benefits", 10m);
        var bare = await ReadAsync(school.Auditor, Path);
        await ShouldBeAsync(await school.UpdateAsync(school.Principal, increase, ("AmountBroughtIn", 5m), ("ConsultedOn", "2199-01-01")), HttpStatusCode.OK);
        var overspent = await ReadAsync(school.Auditor, Path);

        none.GetProperty("isRecorded").GetBoolean().Should().BeFalse();
        Codes(none).Should().Equal("tuition.increase.not-recorded");
        Codes(bare).Should().Equal(
            "tuition.consultation.date-missing", "tuition.consultation.who-missing", "tuition.consultation.evidence-missing", "tuition.increase.amount-missing");
        bare.GetProperty("minimums")[0].GetProperty("isMet").ValueKind.Should().Be(JsonValueKind.Null, "nobody can tell yet");
        Codes(overspent).Should().Contain("tuition.consultation.not-held-yet").And.Contain("tuition.increase.used-more-than-brought-in")
            .And.NotContain("tuition.consultation.date-missing");

        // An increase with every flag up holds back no fee, no enrolment and no payment.
        await school.AddAsync(school.Principal, SchoolTypes.FeeScheduleLine, new { SchoolYear = school.Year, GradeLevel = 7, Code = "TUITION", Name = "Sample tuition", Amount = 1, Category = "tuition" });
        await school.EnrolAsync(await school.AddLearnerAsync());
    }

    [Fact]
    public async Task One_increase_is_recorded_for_a_year_and_its_uses_stay_with_it()
    {
        var school = await OpenAsync(host);
        var increase = await RecordAsync(school, 100m);
        var use = await SpendAsync(school, increase, "other", 1m);
        var otherYear = await school.AddAsync(school.Registrar, SchoolTypes.SchoolYear, new { StartYear = 2028, AgeCutOff = "2028-10-31" });
        var later = await school.AddAsync(school.Principal, SchoolTypes.TuitionIncrease, new { SchoolYear = otherYear, AmountBroughtIn = 9 });

        (await CreateAsync(school.Principal, SchoolTypes.TuitionIncrease, new { SchoolYear = school.Year })).IsSuccessStatusCode.Should().BeFalse();
        await ShouldBeAsync(await school.UpdateAsync(school.Principal, use, ("Increase", later)), HttpStatusCode.BadRequest);
        await ShouldBeAsync(await school.UpdateAsync(school.Principal, increase, ("SchoolYear", otherYear)), HttpStatusCode.BadRequest);
        (await ReadAsync(school.Auditor, "/api/schools/tuition-increase?schoolYear=2028")).GetProperty("used").GetDecimal().Should().Be(0);
        await ShouldBeAsync(await school.Auditor.GetAsync("/api/schools/tuition-increase?schoolYear=2031", Ct), HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task Those_who_answer_for_the_accounts_read_it_and_nobody_else()
    {
        var school = await OpenAsync(host);
        foreach (var caller in new[] { school.Principal, school.Auditor, school.Cashier })
        {
            await ShouldBeAsync(await caller.GetAsync(Path, Ct), HttpStatusCode.OK);
        }

        foreach (var caller in new[] { school.Registrar, school.Teacher })
        {
            await ShouldBeAsync(await caller.GetAsync(Path, Ct), HttpStatusCode.Forbidden);
        }

        await ShouldBeAsync(await host.CreateClient().GetAsync(Path, Ct), HttpStatusCode.Unauthorized);
    }

    private static Task<Guid> RecordAsync(TestSchool school, decimal broughtIn) => school.AddAsync(school.Principal, SchoolTypes.TuitionIncrease, new
    {
        SchoolYear = school.Year, ConsultedOn = "2026-02-10", WhoWasTold = "Sample parents of all grades", Evidence = "Sample minutes, folder 1", AmountBroughtIn = broughtIn,
    });

    private static Task<Guid> SpendAsync(TestSchool school, Guid increase, string use, decimal amount) =>
        school.AddAsync(school.Principal, SchoolTypes.TuitionIncreaseUse, new { Increase = increase, Use = use, Amount = amount, Description = "Sample use" });

    private static IReadOnlyList<string> Codes(JsonElement report) => [.. report.GetProperty("flags").EnumerateArray().Select(f => f.GetProperty("code").GetString()!)];

    private static IReadOnlyList<(string, int, decimal, decimal, decimal, bool)> Minimums(JsonElement report) =>
    [
        .. report.GetProperty("minimums").EnumerateArray().Select(m => (
            m.GetProperty("use").GetString()!, m.GetProperty("percent").GetInt32(), m.GetProperty("least").GetDecimal(),
            m.GetProperty("used").GetDecimal(), m.GetProperty("short").GetDecimal(), m.GetProperty("isMet").GetBoolean())),
    ];
}
