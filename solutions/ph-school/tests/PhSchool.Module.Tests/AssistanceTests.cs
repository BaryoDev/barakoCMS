using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;
using PhSchool.Module.ContentTypes;
using Xunit;
using static PhSchool.Module.Tests.TestSchool;

namespace PhSchool.Module.Tests;

[Collection(nameof(SchoolCollection))]
public class AssistanceTests(SchoolHost host)
{
    private const string Path = "/api/schools/assistance?schoolYear=2027&asOf=2027-12-31";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task The_record_of_assistance_adds_up_to_what_the_learners_statements_say()
    {
        var school = await OpenAsync(host);
        await school.AddAsync(school.Principal, SchoolTypes.VoucherProgramme, new { SchoolYear = school.Year, Code = "sample-voucher", Name = "Sample voucher" });
        var random = new Random(12327);
        var learners = new List<Guid>();
        for (var i = 0; i < 4; i++)
        {
            var learner = await school.AddLearnerAsync($"Halimbawa{(char)('A' + i)}");
            learners.Add(learner);
            var enrolment = await school.ApplyAsync(learner);
            await PostAsync(school, enrolment, "charge", random.Next(1_000_000, 3_000_000), null);
            // The same programme typed two ways, and another one for the last learner.
            await PostAsync(school, enrolment, "subsidy", random.Next(100_000, 900_000), i == 1 ? "SAMPLE-VOUCHER" : i == 3 ? "other-sample" : "sample-voucher");
            var voided = await PostAsync(school, enrolment, "subsidy", 777, "sample-voucher");
            await school.AddAsync(school.Cashier, SchoolTypes.LedgerEntry, Entry(enrolment, "void", 7.77m, voided, "Sample reason"));
            await PostAsync(school, enrolment, "payment", random.Next(1, 100_000), "sample-voucher");
            await PostAsync(school, enrolment, "payment", 50_000, null);
        }

        var record = await ReadAsync(school.Auditor, Path);

        var programs = record.GetProperty("programs").EnumerateArray().ToList();
        programs.Select(p => p.GetProperty("code").GetString()).Should().Equal("other-sample", "sample-voucher");
        programs[1].GetProperty("name").GetString().Should().Be("Sample voucher");
        programs[1].GetProperty("learners").EnumerateArray().Select(l => l.GetProperty("displayName").GetString())
            .Should().Equal("HalimbawaA, Subok", "HalimbawaB, Subok", "HalimbawaC, Subok", "HalimbawaD, Subok");
        record.GetProperty("rule").GetProperty("paragraph").GetString().Should().Be("Sec. 4");

        var totals = record.GetProperty("total");
        foreach (var (field, ofStatement) in new[] { ("credited", "subsidyCredits"), ("received", "subsidyPayments"), ("returned", "subsidyRefunds"), ("owes", null) })
        {
            var expected = 0m;
            foreach (var learner in learners)
            {
                var statement = await ReadAsync(school.Cashier, $"/api/schools/learners/{learner}/statement?schoolYear=2027&asOf=2027-12-31");
                expected += ofStatement is null
                    ? statement.GetProperty("subsidyOwes").GetDecimal()
                    : statement.GetProperty("totals").GetProperty(ofStatement).GetDecimal();
            }

            totals.GetProperty(field).GetDecimal().Should().Be(expected, field);
            programs.Sum(p => p.GetProperty("total").GetProperty(field).GetDecimal()).Should().Be(expected, field);
        }

        totals.GetProperty("credited").GetDecimal().Should().BePositive();
    }

    [Fact]
    public async Task An_auditor_reads_the_record_and_never_another_schools()
    {
        var school = await OpenAsync(host);
        var other = await OpenAsync(host);
        var theirs = await other.ApplyAsync(await other.AddLearnerAsync());
        await PostAsync(other, theirs, "subsidy", 123_456, "sample-voucher");

        foreach (var caller in new[] { school.Auditor, school.Principal, school.Cashier })
        {
            var record = await ReadAsync(caller, Path);
            record.GetProperty("programs").GetArrayLength().Should().Be(0);
            record.GetProperty("total").GetProperty("credited").GetDecimal().Should().Be(0);
        }

        (await ReadAsync(other.Auditor, Path)).GetProperty("total").GetProperty("credited").GetDecimal().Should().Be(1234.56m);
        foreach (var caller in new[] { school.Registrar, school.Teacher })
        {
            await ShouldBeAsync(await caller.GetAsync(Path, Ct), HttpStatusCode.Forbidden);
        }

        await ShouldBeAsync(await host.CreateClient().GetAsync(Path, Ct), HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task An_unpaid_subsidy_holds_back_no_record_and_no_step()
    {
        var school = await OpenAsync(host);
        var learner = await school.AddLearnerAsync();
        var enrolment = await school.EnrolAsync(learner);
        await PostAsync(school, enrolment, "subsidy", 100_050, "sample-voucher");

        var release = await ReadAsync(school.Registrar, $"/api/schools/learners/{learner}/release");

        (await StatementAsync(school, learner)).GetProperty("subsidyOwes").GetDecimal().Should().Be(1000.50m, "the programme has paid nothing");
        release.GetProperty("mayWithhold").GetString().Should().Be("No");
        release.GetProperty("reason").GetString().Should().Contain("Only a government subsidy is unpaid");
        release.GetProperty("rule").GetProperty("paragraph").GetString().Should().Be("Sec. 14(a)");
        await ShouldBeAsync(await school.Registrar.GetAsync($"/api/schools/learners/{learner}/record", Ct), HttpStatusCode.OK);
        await ShouldBeAsync(await StepAsync(school.Registrar, enrolment, "TransferredOut", "2027-08-01", "Sample reason"), HttpStatusCode.OK);
    }

    [Fact]
    public async Task What_a_family_owes_is_said_to_be_undecided_and_not_a_reason()
    {
        var school = await OpenAsync(host);
        var learner = await school.AddLearnerAsync();
        await school.EnrolAsync(learner);

        var release = await ReadAsync(school.Registrar, $"/api/schools/learners/{learner}/release");

        release.GetProperty("mayWithhold").GetString().Should().Be("NotDecided");
        release.GetProperty("rule").GetProperty("status").GetString().Should().Be("Assumption");
        await ShouldBeAsync(await school.Registrar.GetAsync($"/api/schools/learners/{learner}/record", Ct), HttpStatusCode.OK);
        await ShouldBeAsync(await school.Cashier.GetAsync($"/api/schools/learners/{learner}/release", Ct), HttpStatusCode.Forbidden);
    }

    private static Task<JsonElement> StatementAsync(TestSchool school, Guid learner) =>
        ReadAsync(school.Auditor, $"/api/schools/learners/{learner}/statement?schoolYear=2027&asOf=2027-12-31");

    private static Task<Guid> PostAsync(TestSchool school, Guid enrolment, string kind, int centavos, string? program)
    {
        var data = (Dictionary<string, object>)Entry(enrolment, kind, centavos / 100m);
        if (program is not null)
        {
            data["Program"] = program;
        }

        return school.AddAsync(school.Cashier, SchoolTypes.LedgerEntry, data);
    }
}
