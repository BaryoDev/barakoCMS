using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;
using PhSchool.Module.ContentTypes;
using Xunit;
using static PhSchool.Module.Tests.TestSchool;

namespace PhSchool.Module.Tests;

[Collection(nameof(SchoolCollection))]
public class AssessmentTests(SchoolHost host)
{
    private const long Fees = 2_150_015;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Assessing_a_grade_level_charges_the_fees_and_sets_due_dates_that_add_up()
    {
        var (school, voucher) = await WithFeesAsync();
        var plain = await ApplicantAsync(school, "A");
        var holder = await ApplicantAsync(school, "B");
        await school.AddAsync(school.Registrar, SchoolTypes.SubsidyGrant, new { holder.Enrolment, Program = "sample-voucher", Amount = 21_000, Status = "active" });
        var pending = await ApplicantAsync(school, "C");
        await school.AddAsync(school.Registrar, SchoolTypes.SubsidyGrant, new { pending.Enrolment, Program = "sample-voucher", Amount = 21_000, Status = "pending" });

        var answer = await AnswerAsync(await voucher.AssessAsync());

        answer.GetProperty("stored").GetBoolean().Should().BeTrue();
        answer.GetProperty("assessed").EnumerateArray().Select(a => a.GetProperty("displayName").GetString()).Should().Equal("HalimbawaA, Subok", "HalimbawaB, Subok", "HalimbawaC, Subok");
        await DuesShouldBeAsync(school, plain.Learner, ("2027-06-20", 200_000), ("2027-07-15", 650_005), ("2027-08-15", 650_005), ("2027-09-15", 650_005));
        // This family owes less than the down payment, so the down payment is all of it.
        await DuesShouldBeAsync(school, holder.Learner, ("2027-06-20", 50_015));
        await DuesShouldBeAsync(school, pending.Learner, ("2027-06-20", 200_000), ("2027-07-15", 650_005), ("2027-08-15", 650_005), ("2027-09-15", 650_005));
        (await school.StoredAsync(plain.Enrolment))!.LifecycleState.Should().Be("Assessed");

        await ShouldBeAsync(await school.Cashier.PostAsJsonAsync($"/api/schools/enrolments/{plain.Enrolment}/payments", new { amount = 3000, paidOn = "2027-06-20" }, Ct), HttpStatusCode.OK);
        var july = await ReadAsync(school.Cashier, $"/api/schools/learners/{plain.Learner}/statement?schoolYear=2027&asOf=2027-07-20");
        Centavos(july.GetProperty("overdue")).Should().Be(200_000 + 650_005 - 300_000);
        july.GetProperty("nextDue").GetProperty("dueOn").GetString().Should().Be("2027-08-15");
    }

    [Fact]
    public async Task One_learner_who_cannot_be_assessed_stops_all_of_them()
    {
        var (school, voucher) = await WithFeesAsync();
        var requirement = await school.AddAsync(school.Registrar, SchoolTypes.DocumentRequirement, new
        {
            SchoolYear = school.Year, Code = "sample-form", Name = "Sample form", NeededFor = "assessment", Blocks = true,
        });
        requirement.Should().NotBeEmpty();
        var made = new List<(Guid Learner, Guid Enrolment)>();
        foreach (var letter in new[] { "A", "B", "C" })
        {
            made.Add(await ApplicantAsync(school, letter));
        }

        // The one without the paper is neither first nor last in the order they are taken in.
        var without = made.OrderBy(m => m.Learner.ToString(), StringComparer.Ordinal).ElementAt(1);
        foreach (var learner in made.Where(m => m != without))
        {
            await school.AddAsync(school.Registrar, SchoolTypes.LearnerDocument, new { learner.Learner, Kind = "sample-form", Status = "received" });
        }

        var refused = await ShouldBeAsync(await voucher.AssessAsync(), HttpStatusCode.Conflict);

        const string word = "Halimbawa";
        refused.Should().Contain("Halimbawa" + (char)('A' + made.IndexOf(without)) + ", Subok: ").And.Contain("Sample form").And.NotContain(without.Enrolment.ToString());
        refused.Split(word).Should().HaveCount(refused.Split("Sample form").Length, "it is about nobody else");
        (await ListIdsAsync(school.Cashier, SchoolTypes.LedgerEntry)).Should().BeEmpty();
        (await ListIdsAsync(school.Cashier, SchoolTypes.Instalment)).Should().BeEmpty();
        foreach (var learner in made)
        {
            (await school.StoredAsync(learner.Enrolment))!.LifecycleState.Should().NotBe("Assessed");
        }

        var answer = await AnswerAsync(await voucher.AssessAsync(leaveOut: without.Enrolment));
        answer.GetProperty("assessed").GetArrayLength().Should().Be(2);
        answer.GetProperty("leftOut").EnumerateArray().Select(e => e.GetGuid()).Should().Equal(without.Enrolment);
        (await ListIdsAsync(school.Cashier, SchoolTypes.LedgerEntry)).Should().HaveCount(4);
    }

    [Fact]
    public async Task Assessing_again_or_at_the_same_moment_charges_nobody_twice()
    {
        var (school, voucher) = await WithFeesAsync();
        foreach (var letter in new[] { "A", "B", "C" })
        {
            await ApplicantAsync(school, letter);
        }

        var sent = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => voucher.AssessAsync()));
        var last = await AnswerAsync(await voucher.AssessAsync());

        sent.Should().OnlyContain(r => r.StatusCode == HttpStatusCode.OK);
        last.GetProperty("assessed").GetArrayLength().Should().Be(0);
        last.GetProperty("alreadyDone").GetArrayLength().Should().Be(3);
        (await ListIdsAsync(school.Cashier, SchoolTypes.LedgerEntry)).Should().HaveCount(6, "two fees for each of three learners");
        (await ListIdsAsync(school.Cashier, SchoolTypes.Instalment)).Should().HaveCount(12);
    }

    [Fact]
    public async Task Assessing_again_charges_a_fee_added_since_and_leaves_a_voided_one_voided()
    {
        var (school, voucher) = await WithFeesAsync();
        var applicant = await ApplicantAsync(school, "A");
        await AnswerAsync(await voucher.AssessAsync());
        var misc = (await StatementAsync(school, applicant.Learner)).GetProperty("lines").EnumerateArray()
            .Single(l => l.GetProperty("reference").GetString()!.EndsWith("/MISC", StringComparison.Ordinal)).GetProperty("entryId").GetGuid();
        await ShouldBeAsync(await school.Cashier.PostAsJsonAsync($"/api/schools/ledger/{misc}/void", new { voidedOn = "2027-06-12", reason = "Sample reason" }, Ct), HttpStatusCode.OK);
        await voucher.AddFeeAsync("LATE", 300.30m, "other");

        var answer = await AnswerAsync(await voucher.AssessAsync());

        var assessed = answer.GetProperty("assessed").EnumerateArray().Should().ContainSingle().Subject;
        Centavos(assessed.GetProperty("charged")).Should().Be(30_030);
        assessed.GetProperty("instalments").GetInt32().Should().Be(0, "the due dates the family was told stay");
        var statement = await StatementAsync(school, applicant.Learner);
        Centavos(statement.GetProperty("familyOwes")).Should().Be(2_000_010 + 30_030);
    }

    [Fact]
    public async Task A_dry_run_answers_the_same_and_stores_nothing()
    {
        var (school, voucher) = await WithFeesAsync();
        await ApplicantAsync(school, "A");

        var tried = await AnswerAsync(await voucher.AssessAsync(dryRun: true));

        (await ListIdsAsync(school.Cashier, SchoolTypes.LedgerEntry)).Should().BeEmpty();
        var done = await AnswerAsync(await voucher.AssessAsync());
        tried.GetProperty("stored").GetBoolean().Should().BeFalse();
        tried.GetProperty("assessed").GetRawText().Should().Be(done.GetProperty("assessed").GetRawText());
        Centavos(done.GetProperty("assessed")[0].GetProperty("charged")).Should().Be(Fees);
    }

    [Fact]
    public async Task Only_a_cashier_assesses_a_grade_level_and_only_with_a_plan_of_their_school()
    {
        var (school, voucher) = await WithFeesAsync();
        var (_, other) = await WithFeesAsync();
        await ApplicantAsync(school, "A");

        foreach (var caller in new[] { school.Registrar, school.Teacher, school.Principal, school.Auditor })
        {
            await ShouldBeAsync(await voucher.AssessAsync(caller), HttpStatusCode.Forbidden);
        }

        var borrowed = await school.Cashier.PostAsJsonAsync("/api/schools/assessments", new { schoolYear = 2027, gradeLevel = 7, on = "2027-06-10", planId = other.Plan }, Ct);
        await ShouldBeAsync(borrowed, HttpStatusCode.Conflict);
        (await ListIdsAsync(school.Cashier, SchoolTypes.LedgerEntry)).Should().BeEmpty();
    }

    /// <summary>What the first stay still costs is the school's to decide, so the others go on and this one waits for a person.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_learner_who_left_and_came_back_is_passed_over_with_the_reason_and_the_others_are_charged(bool firstStayWasVoided)
    {
        var (school, voucher) = await WithFeesAsync();
        var back = await ApplicantAsync(school, "A");
        await AnswerAsync(await voucher.AssessAsync());
        if (firstStayWasVoided)
        {
            foreach (var line in (await StatementAsync(school, back.Learner)).GetProperty("lines").EnumerateArray())
            {
                await ShouldBeAsync(await school.Cashier.PostAsJsonAsync($"/api/schools/ledger/{line.GetProperty("entryId").GetGuid()}/void", new { voidedOn = "2027-06-12", reason = "Sample reason" }, Ct), HttpStatusCode.OK);
            }
        }

        await ShouldBeAsync(await StepAsync(school.Registrar, back.Enrolment, "Cancelled", "2027-06-12", "Sample reason"), HttpStatusCode.OK);
        var again = await school.ApplyAsync(back.Learner);
        await school.AddAsync(school.Registrar, SchoolTypes.SubsidyGrant, new { Enrolment = again, Program = "sample-voucher", Amount = 1000, Status = "active" });
        var other = await ApplicantAsync(school, "B");
        var before = Centavos((await StatementAsync(school, back.Learner)).GetProperty("familyOwes"));

        var tried = await AnswerAsync(await voucher.AssessAsync(dryRun: true));
        var answer = await AnswerAsync(await voucher.AssessAsync());

        answer.GetProperty("assessed").EnumerateArray().Should().ContainSingle().Which.GetProperty("enrolmentId").GetGuid().Should().Be(other.Enrolment);
        var waiting = answer.GetProperty("notDone").EnumerateArray().Should().ContainSingle().Subject;
        waiting.GetProperty("enrolmentId").GetGuid().Should().Be(again);
        waiting.GetProperty("reason").GetString().Should().Contain("came back").And.Contain("nothing was charged");
        tried.GetProperty("notDone").GetRawText().Should().Be(answer.GetProperty("notDone").GetRawText());
        Centavos((await StatementAsync(school, back.Learner)).GetProperty("familyOwes")).Should().Be(before, "nothing is charged twice by itself");
        (await school.StoredAsync(again))!.LifecycleState.Should().NotBe("Assessed");

        // A person decided and charged by hand, so the learner goes on, and no fee of the first stay comes back.
        await school.AddAsync(school.Cashier, SchoolTypes.LedgerEntry, Entry(again, "charge", 1500.25m, on: "2027-06-14"));
        var after = await AnswerAsync(await voucher.AssessAsync());
        after.GetProperty("notDone").GetArrayLength().Should().Be(0);
        after.GetProperty("assessed").EnumerateArray().Should().ContainSingle().Which.GetProperty("charged").GetDecimal().Should().Be(0);
        (await school.StoredAsync(again))!.LifecycleState.Should().Be("Assessed");
        Centavos((await StatementAsync(school, back.Learner)).GetProperty("familyOwes")).Should().Be(before + 150_025 - 100_000);
    }

    private async Task<(TestSchool School, VoucherSchool Fees)> WithFeesAsync()
    {
        var school = await OpenAsync(host);
        var voucher = new VoucherSchool(school);
        await voucher.EnterFeesAsync();
        return (school, voucher);
    }

    private static async Task<(Guid Learner, Guid Enrolment)> ApplicantAsync(TestSchool school, string letter)
    {
        var learner = await school.AddLearnerAsync($"Halimbawa{letter}");
        return (learner, await school.ApplyAsync(learner));
    }

    private static async Task DuesShouldBeAsync(TestSchool school, Guid learner, params (string DueOn, long Centavos)[] expected)
    {
        var statement = await StatementAsync(school, learner);
        var dues = statement.GetProperty("dues").EnumerateArray().Select(d => (d.GetProperty("dueOn").GetString()!, Centavos(d.GetProperty("remaining")))).ToList();
        dues.Should().Equal(expected);
        Centavos(statement.GetProperty("familyOwes")).Should().Be(expected.Sum(e => e.Centavos));
    }

    private static Task<JsonElement> StatementAsync(TestSchool school, Guid learner) =>
        ReadAsync(school.Cashier, $"/api/schools/learners/{learner}/statement?schoolYear=2027&asOf=2027-06-15");

    private static async Task<JsonElement> AnswerAsync(HttpResponseMessage response) =>
        JsonDocument.Parse(await ShouldBeAsync(response, HttpStatusCode.OK)).RootElement;

    private static long Centavos(JsonElement pesos) => (long)(pesos.GetDecimal() * 100);
}
