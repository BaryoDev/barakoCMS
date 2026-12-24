using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;
using PhSchool.Module.Loading;
using Xunit;
using static PhSchool.Module.Tests.TestSchool;

namespace PhSchool.Module.Tests;

[Collection(nameof(SchoolCollection))]
public class ReceiptNumberTests(SchoolHost host)
{
    private const string Duplicate = "ledger.reference.duplicate";

    /// <summary>These tests post in a school year that has not begun.</summary>
    private const string ToCome = "ledger.date.future";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_receipt_number_of_another_learner_is_flagged_without_telling_whose_it_is()
    {
        var (school, first, second) = await StartedAsync();
        (await PayAsync(school, first, "OR-100")).Flags.Should().BeEmpty();

        var again = await PayAsync(school, second, " or-100 ", accept: true);

        again.Flags.Should().Equal(Duplicate);
        again.Body.Should().NotContain("Unahan").And.NotContain(first.ToString());
        (await PayAsync(school, second, "OR-101")).Flags.Should().BeEmpty();
        (await PayAsync(school, second, null)).Flags.Should().BeEmpty();
    }

    [Fact]
    public async Task A_voided_payment_and_another_school_do_not_use_up_a_receipt_number()
    {
        var (school, first, second) = await StartedAsync();
        var (other, theirs, _) = await StartedAsync();
        await PayAsync(other, theirs, "OR-200");

        var payment = await PayAsync(school, first, "OR-200");
        payment.Flags.Should().BeEmpty();
        await ShouldBeAsync(
            await school.Cashier.PostAsJsonAsync($"/api/schools/ledger/{payment.Id}/void", new { voidedOn = "2027-06-20", reason = "Sample wrong learner" }, Ct), HttpStatusCode.OK);

        (await PayAsync(school, second, "OR-200")).Flags.Should().BeEmpty();
    }

    [Fact]
    public async Task Two_cashiers_using_one_receipt_number_at_the_same_moment_do_not_both_miss_it()
    {
        var (school, first, second) = await StartedAsync();
        var holder = host.OpenSession(school.Slug);
        await SchoolLock.HoldAsync(holder, "receipt:OR-300", Ct);

        var sent = new[] { PayAsync(school, first, "OR-300", true), PayAsync(school, second, "OR-300", true) };
        await TermLockTests.WaitForAsync(holder, 2, Ct);
        // It has nothing to save, and Marten then leaves the transaction and its lock open.
        await holder.DisposeAsync();
        var paid = await Task.WhenAll(sent);

        paid.Select(p => p.Flags.Count).Should().BeEquivalentTo([0, 1]);
        paid.SelectMany(p => p.Flags).Should().Equal(Duplicate);
    }

    private static async Task<(Guid Id, IReadOnlyList<string> Flags, string Body)> PayAsync(TestSchool school, Guid enrolment, string? receipt, bool accept = false)
    {
        var body = await ShouldBeAsync(
            await school.Cashier.PostAsJsonAsync($"/api/schools/enrolments/{enrolment}/payments", new { amount = 10.25m, paidOn = "2027-06-20", receiptNumber = receipt, acceptUsedReceipt = accept }, Ct), HttpStatusCode.OK);
        var answer = JsonDocument.Parse(body).RootElement;
        return (answer.GetProperty("id").GetGuid(), [.. answer.GetProperty("flags").EnumerateArray().Select(f => f.GetProperty("code").GetString()!).Where(c => c != ToCome)], body);
    }

    private async Task<(TestSchool School, Guid First, Guid Second)> StartedAsync()
    {
        var school = await OpenAsync(host);
        return (school, await school.EnrolAsync(await school.AddLearnerAsync("Unahan")), await school.EnrolAsync(await school.AddLearnerAsync("Ikalawa")));
    }
}
