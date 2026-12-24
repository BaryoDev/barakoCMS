using System.Net;
using barakoCMS.Models;
using FluentAssertions;
using Marten;
using PhSchool.Module.ContentTypes;
using PhSchool.Module.Hooks;
using Xunit;
using static PhSchool.Module.Tests.TestSchool;

namespace PhSchool.Module.Tests;

/// <summary>What an administrator who may do everything still cannot erase.</summary>
[Collection(nameof(SchoolCollection))]
public class RemovalTests(SchoolHost host)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Nothing_that_another_record_names_can_be_erased()
    {
        var school = await OpenAsync(host);
        var learner = (await OneOfEach.AddAsync(school))[SchoolTypes.Learner].Id;
        var super = await school.SuperAdminAsync();
        IReadOnlyList<Content> all;
        await using (var session = host.OpenSession(school.Slug))
        {
            all = await session.Query<Content>().ToListAsync(Ct);
        }

        var named = all.Where(e => all.Any(o => o.Id != e.Id && o.Data.Values.Any(v => $"{v}".Contains(e.Id.ToString(), StringComparison.OrdinalIgnoreCase)))).ToList();
        named.Select(e => e.ContentType).Distinct().Should().Contain([
            SchoolTypes.Learner, SchoolTypes.SchoolYear, SchoolTypes.Section, SchoolTypes.Subject, SchoolTypes.Term, SchoolTypes.Class, SchoolTypes.Enrolment,
            SchoolTypes.BillingStatement, SchoolTypes.VoucherProgramme, SchoolTypes.PaymentPlan, SchoolTypes.TuitionIncrease, SchoolTypes.GradingPolicy, SchoolTypes.ClassRecordItem,
        ]);
        foreach (var entry in named)
        {
            await ShouldBeAsync(await EraseAsync(super, entry.Id), HttpStatusCode.BadRequest, entry.ContentType);
        }

        (await ShouldBeAsync(await EraseAsync(super, learner), HttpStatusCode.BadRequest)).Should().Contain("guardian").And.Contain("enrolment").And.NotContain("Halimbawa");
        await using var after = host.OpenSession(school.Slug);
        (await after.Query<Content>().CountAsync(Ct)).Should().Be(all.Count);
        await ReadAsync(school.Cashier, $"/api/schools/learners/{learner}/statement?schoolYear=2027&asOf=2027-10-01");
        await ReadAsync(school.Principal, "/api/schools/vouchers/check?schoolYear=2027&asOf=2027-10-15");
    }

    [Fact]
    public async Task A_learner_nothing_stands_on_is_erased_and_a_type_the_school_made_counts_as_well()
    {
        var school = await OpenAsync(host);
        var super = await school.SuperAdminAsync();
        var (learner, member) = (await school.AddLearnerAsync(), Guid.NewGuid());
        await using (var session = host.OpenSession(school.Slug))
        {
            var reference = new FieldDefinition { Name = "Members", DisplayName = "Members", Type = "reference", ReferenceType = SchoolTypes.Learner, Multiple = true };
            session.Store(new ContentTypeDefinition { Id = Guid.NewGuid(), Name = "sample-club", DisplayName = "Sample club", Fields = [reference] });
            session.Store(new Content { Id = member, ContentType = "sample-club", Data = new Dictionary<string, object> { ["Members"] = new[] { Guid.NewGuid().ToString(), learner.ToString() } } });
            await session.SaveChangesAsync(Ct);
        }

        (await ShouldBeAsync(await EraseAsync(super, learner), HttpStatusCode.BadRequest)).Should().Contain("sample club");
        await ShouldBeAsync(await EraseAsync(super, member), HttpStatusCode.NoContent);
        await ShouldBeAsync(await EraseAsync(super, learner), HttpStatusCode.NoContent);

        (await school.StoredAsync(learner)).Should().BeNull();
    }

    [Fact]
    public async Task Records_of_money_and_of_what_was_locked_stay_even_when_nothing_names_them()
    {
        var vouchers = await VoucherSchool.OpenAsync(host, holders: 1);
        var (school, holder) = (vouchers.School, vouchers.Holders[0]);
        var super = await school.SuperAdminAsync();
        async Task<Guid> FirstAsync(string type) => (await ListIdsAsync(super, type))[0];
        async Task StaysAsync(Guid id, string because) =>
            (await ShouldBeAsync(await EraseAsync(super, id), HttpStatusCode.BadRequest, because)).Should().Contain(because);

        await StaysAsync(holder.Line, "sent to the programme");
        await StaysAsync(await FirstAsync(SchoolTypes.SubsidyGrant), "active");
        await StaysAsync(await FirstAsync(SchoolTypes.Instalment), "due dates stay");
        await StaysAsync(await FirstAsync(SchoolTypes.FeeScheduleLine), "ledger entry");
        await StaysAsync(vouchers.Bill, "billing line");
        var programme = await FirstAsync(SchoolTypes.VoucherProgramme);
        foreach (var part in (await ListIdsAsync(super, SchoolTypes.ProgrammeTerm)).Concat(await ListIdsAsync(super, SchoolTypes.SlotAllotment)))
        {
            await ShouldBeAsync(await EraseAsync(super, part), HttpStatusCode.NoContent);
        }

        await StaysAsync(programme, "a grant or a bill");
        var draft = await vouchers.AddLineAsync(holder.Learner, holder.Lrn, "SAMPLE-CERT-9", status: "draft");
        await ShouldBeAsync(await EraseAsync(super, draft), HttpStatusCode.NoContent, "a draft was told to nobody");

        await ShouldBeAsync(await school.UpdateAsync(school.Registrar, school.Class, ("WeightGroup", "academic")), HttpStatusCode.OK);
        var policy = await school.AddAsync(school.Principal, SchoolTypes.GradingPolicy, new { SchoolYear = school.Year, Adoption = "as-written" });
        await ShouldBeAsync(await school.Teacher.PostAsync($"/api/schools/classes/{school.Class}/terms/{school.Term}/lock", null, Ct), HttpStatusCode.OK);
        await StaysAsync(policy, LockedGrades.Fixed);
        await StaysAsync(await FirstAsync(SchoolTypes.AttendanceDay), AttendanceHook.TermIsClosed);
    }

    [Fact]
    public async Task An_enrolment_that_a_locked_term_kept_stays_without_a_single_score_of_it()
    {
        var school = await OpenAsync(host);
        var super = await school.SuperAdminAsync();
        await ShouldBeAsync(await school.UpdateAsync(school.Registrar, school.Class, ("WeightGroup", "academic")), HttpStatusCode.OK);
        var enrolment = await school.ApplyAsync(await school.AddLearnerAsync());
        await using (var session = host.OpenSession(school.Slug))
        {
            session.Store(new Grading.LockedTerm { Id = Guid.NewGuid(), Class = school.Class, Term = school.Term, Step = 1, Grades = $$"""{"Learners":[{"Enrolment":"{{enrolment}}"}]}""" });
            await session.SaveChangesAsync(Ct);
        }

        (await ShouldBeAsync(await EraseAsync(super, enrolment), HttpStatusCode.BadRequest)).Should().Contain("locked");
    }

    private static Task<HttpResponseMessage> EraseAsync(HttpClient by, Guid id) => by.DeleteAsync($"/api/contents/{id}/erase", Ct);
}
