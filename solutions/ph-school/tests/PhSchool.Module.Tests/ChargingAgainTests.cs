using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using barakoCMS.Models;
using FluentAssertions;
using Marten;
using Npgsql;
using PhSchool.Module.ContentTypes;
using PhSchool.Module.Loading;
using Xunit;
using static PhSchool.Module.Tests.TestSchool;

namespace PhSchool.Module.Tests;

/// <summary>What a second run of charging, or a balance, rests on, and what a person is told when it would go wrong.</summary>
[Collection(nameof(SchoolCollection))]
public class ChargingAgainTests(SchoolHost host)
{
    private const string Before = "was charged for Grade 7 before";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData(SchoolTypes.LedgerEntry, "Enrolment")]
    [InlineData(SchoolTypes.LedgerEntry, "Fee")]
    [InlineData(SchoolTypes.LedgerEntry, "Grant")]
    [InlineData(SchoolTypes.LedgerEntry, "Program")]
    [InlineData(SchoolTypes.LedgerEntry, "Amount")]
    [InlineData(SchoolTypes.Instalment, "Enrolment")]
    [InlineData(SchoolTypes.Instalment, "Number")]
    public async Task A_field_the_cashier_may_not_write_stops_the_charging_and_is_named(string type, string field)
    {
        var (school, voucher, learner) = await WithOneAsync();
        await school.AddAsync(school.Registrar, SchoolTypes.SubsidyGrant, new { learner.Enrolment, Program = "sample-voucher", Amount = 9000, Status = "active" });
        await school.ApplyAsync(await school.AddLearnerAsync("HalimbawaB"));
        await HideAsync(school, type, field);

        for (var run = 0; run < 2; run++)
        {
            var said = JsonDocument.Parse(await ShouldBeAsync(await voucher.AssessAsync(), HttpStatusCode.Forbidden)).RootElement.GetProperty("errors").EnumerateArray();
            said.Should().ContainSingle("it is the same for every learner").Which.GetProperty("reason").GetString().Should().StartWith("Nothing was saved").And.Contain($"'{field}'");
        }

        (await StoredAsync(school)).Should().BeEmpty();
        (await StoredAsync(school, SchoolTypes.Instalment)).Should().BeEmpty();
        (await school.StoredAsync(learner.Enrolment))!.LifecycleState.Should().NotBe("Assessed");
    }

    [Fact]
    public async Task A_payment_or_a_void_that_would_lose_what_it_is_for_is_refused()
    {
        var (school, _, learner) = await WithOneAsync();
        var charge = await school.AddAsync(school.Cashier, SchoolTypes.LedgerEntry, Entry(learner.Enrolment, "charge", 500m));
        await HideAsync(school, SchoolTypes.LedgerEntry, "Program");
        await HideAsync(school, SchoolTypes.LedgerEntry, "Voids");

        var paid = await school.Cashier.PostAsJsonAsync($"/api/schools/enrolments/{learner.Enrolment}/payments", new { amount = 100, paidOn = "2027-06-20", program = "sample-voucher" }, Ct);
        var voided = await school.Cashier.PostAsJsonAsync($"/api/schools/ledger/{charge}/void", new { voidedOn = "2027-06-20", reason = "Sample reason" }, Ct);

        (await ShouldBeAsync(paid, HttpStatusCode.Forbidden)).Should().Contain("'Program'");
        (await ShouldBeAsync(voided, HttpStatusCode.Forbidden)).Should().Contain("'Voids'");
        (await StoredAsync(school)).Should().ContainSingle().Which.Id.Should().Be(charge);
        // A payment of the family names no programme, so nothing of it is lost.
        await ShouldBeAsync(await school.Cashier.PostAsJsonAsync($"/api/schools/enrolments/{learner.Enrolment}/payments", new { amount = 100, paidOn = "2027-06-20" }, Ct), HttpStatusCode.OK);
    }

    [Fact]
    public async Task A_second_cashier_who_waits_too_long_is_told_that_somebody_else_was_saving()
    {
        var (school, voucher, _) = await WithOneAsync();
        await using var other = new NpgsqlConnection(host.ConnectionString);
        await other.OpenAsync(Ct);
        await using var transaction = await other.BeginTransactionAsync(Ct);
        await using var hold = new NpgsqlCommand("select pg_advisory_xact_lock(hashtextextended(k, 0)) from unnest($1) k", other, transaction)
        {
            Parameters = { new() { Value = new[] { $"phschool:assess:{school.Slug}:2027:7", $"phschool:{school.Slug.Length}:{school.Slug}:assess:2027:7" } } },
        };
        await hold.ExecuteNonQueryAsync(Ct);
        var usual = SchoolLock.LongestWaitInSeconds;
        SchoolLock.LongestWaitInSeconds = 2;
        try
        {
            (await ShouldBeAsync(await voucher.AssessAsync(), HttpStatusCode.BadRequest)).Should().Contain("Somebody else was saving");
        }
        finally
        {
            SchoolLock.LongestWaitInSeconds = usual;
        }

        await transaction.RollbackAsync(Ct);
        await ShouldBeAsync(await voucher.AssessAsync(), HttpStatusCode.OK);
    }

    [Fact]
    public async Task A_learner_who_was_charged_for_another_grade_is_named_until_nothing_of_that_grade_stands()
    {
        var (school, voucher, moved) = await WithOneAsync();
        var section = await school.AddSectionAsync("Sample Narra", school.Teacher, grade: 8);
        await school.ApplyAsync(await school.AddLearnerAsync("HalimbawaB"), section, grade: 8);
        await ShouldBeAsync(await voucher.AssessAsync(), HttpStatusCode.OK);
        await school.AddAsync(school.Principal, SchoolTypes.FeeScheduleLine, new { SchoolYear = school.Year, GradeLevel = 8, Code = "TUITION", Name = "Sample tuition", Amount = 21000, Category = "tuition" });
        await ShouldBeAsync(await school.UpdateAsync(school.Registrar, moved.Enrolment, ("GradeLevel", 8), ("Section", section)), HttpStatusCode.OK);
        (await OtherGradesAsync(school)).Should().Equal([(moved.Learner, 7)], "the balance has the fees of a grade the learner is not in");

        var tried = await ChargeAsync(school, dryRun: true);
        var charged = await ChargeAsync(school);
        var again = await ChargeAsync(school);

        charged.GetProperty("assessed").GetArrayLength().Should().Be(2, "what was charged before stops nobody");
        foreach (var answer in new[] { tried, charged, again })
        {
            var named = answer.GetProperty("chargedForAnotherGrade").EnumerateArray().Should().ContainSingle().Subject;
            named.GetProperty("learnerId").GetGuid().Should().Be(moved.Learner);
            named.GetProperty("reason").GetString().Should().Contain(Before).And.Contain("Void what no longer applies");
        }

        var ledger = await StoredAsync(school);
        ledger.Should().HaveCount(4, "two fees of Grade 7, and one of Grade 8 for each of two learners").And.NotContain(e => (string)e.Data["Kind"] == "void", "a person decides that");
        foreach (var fee in ledger.Where(e => ((string)e.Data["ReferenceNumber"]).Contains("-G7/", StringComparison.Ordinal)))
        {
            await ShouldBeAsync(await school.Cashier.PostAsJsonAsync($"/api/schools/ledger/{fee.Id}/void", new { voidedOn = "2027-06-12", reason = "Sample reason" }, Ct), HttpStatusCode.OK);
        }

        (await ChargeAsync(school)).GetProperty("chargedForAnotherGrade").GetArrayLength().Should().Be(0);
        (await OtherGradesAsync(school)).Should().BeEmpty();
    }

    [Fact]
    public async Task An_enrolment_changed_from_a_page_that_was_opened_before_the_charging_says_to_open_it_again()
    {
        var (school, voucher, learner) = await WithOneAsync();
        var opened = (await school.StoredAsync(learner.Enrolment))!.Data;
        await ShouldBeAsync(await voucher.AssessAsync(), HttpStatusCode.OK);

        var late = await school.Registrar.PutAsJsonAsync($"/api/contents/{learner.Enrolment}", new { data = opened }, Ct);
        var typed = await school.UpdateAsync(school.Registrar, learner.Enrolment, ("EnrolledOn", "2027-06-14"));

        (await ShouldBeAsync(late, HttpStatusCode.BadRequest)).Should().Contain("changed after you opened it").And.Contain("Open it again").And.NotContain("AssessedOn");
        (await ShouldBeAsync(typed, HttpStatusCode.BadRequest)).Should().Contain("'EnrolledOn' is set by an enrolment step", "nobody changed that");
        (await school.StoredAsync(learner.Enrolment))!.Data["AssessedOn"].Should().Be("2027-06-10");
    }

    private async Task<(TestSchool School, VoucherSchool Fees, (Guid Learner, Guid Enrolment) Learner)> WithOneAsync()
    {
        var school = await OpenAsync(host);
        var voucher = new VoucherSchool(school);
        await voucher.EnterFeesAsync();
        var learner = await school.AddLearnerAsync("HalimbawaA");
        return (school, voucher, (learner, await school.ApplyAsync(learner)));
    }

    /// <summary>As a school does that keeps a field for its administrators.</summary>
    private async Task HideAsync(TestSchool school, string type, string field)
    {
        await using var session = host.OpenSession(school.Slug);
        var definition = await session.Query<ContentTypeDefinition>().SingleAsync(t => t.Name == type, Ct);
        var hidden = definition.Fields.Single(f => f.Name == field);
        (hidden.Sensitivity, hidden.VisibleToRoles) = (SensitivityLevel.Sensitive, ["Admin"]);
        session.Store(definition);
        await session.SaveChangesAsync(Ct);
    }

    private async Task<IReadOnlyList<Content>> StoredAsync(TestSchool school, string type = SchoolTypes.LedgerEntry)
    {
        await using var session = host.OpenSession(school.Slug);
        return await session.Query<Content>().Where(c => c.ContentType == type).ToListAsync(Ct);
    }

    private static async Task<JsonElement> ChargeAsync(TestSchool school, bool dryRun = false) => JsonDocument.Parse(await ShouldBeAsync(
        await school.Cashier.PostAsJsonAsync("/api/schools/assessments", new { schoolYear = 2027, gradeLevel = 8, on = "2027-06-11", dryRun }, Ct), HttpStatusCode.OK)).RootElement;

    private static async Task<IReadOnlyList<(Guid, int)>> OtherGradesAsync(TestSchool school)
    {
        var rows = (await ReadAsync(school.Cashier, "/api/schools/balances?schoolYear=2027&asOf=2027-06-30&pageSize=100")).GetProperty("items").EnumerateArray().ToList();
        rows.Should().NotBeEmpty();
        return [.. rows.SelectMany(r => r.GetProperty("alsoChargedForGrades").EnumerateArray().Select(g => (r.GetProperty("learnerId").GetGuid(), g.GetInt32())))];
    }
}
