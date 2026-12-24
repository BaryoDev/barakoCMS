using System.Net;
using FluentAssertions;
using PhSchool.Module.ContentTypes;
using Xunit;
using static PhSchool.Module.Tests.TestSchool;

namespace PhSchool.Module.Tests;

[Collection(nameof(SchoolCollection))]
public class BillCorrectionTests(SchoolHost host)
{
    [Fact]
    public async Task What_was_received_for_a_paid_line_changes_with_a_reason_only_and_the_old_amount_stays_readable()
    {
        var vouchers = await VoucherSchool.OpenAsync(host, holders: 1);
        var (school, line) = (vouchers.School, vouchers.Holders[0].Line);
        await ShouldBeAsync(await school.UpdateAsync(school.Registrar, line, ("Status", "paid"), ("ReceivedAmount", 9000.25m), ("ReceivedOn", "2027-10-10")), HttpStatusCode.OK);
        (await school.StoredAsync(line))!.Data.Should().NotContainKey("ReceivedBefore");

        (await ShouldBeAsync(await school.UpdateAsync(school.Registrar, line, ("ReceivedAmount", 900m)), HttpStatusCode.BadRequest)).Should().Contain("Give the reason for the correction.");
        await ShouldBeAsync(await school.UpdateAsync(school.Registrar, line, ("ReceivedOn", "2027-10-11")), HttpStatusCode.BadRequest);
        await ShouldBeAsync(
            await school.UpdateAsync(school.Registrar, line, ("ReceivedAmount", 9000m), ("CorrectionReason", "Sample typing mistake"), ("ReceivedBefore", "Sample forged history")), HttpStatusCode.OK);

        var stored = (await school.StoredAsync(line))!.Data;
        Convert.ToDecimal(stored["ReceivedAmount"]).Should().Be(9000m);
        stored["ReceivedBefore"].Should().BeOfType<string>().Which.Should().Contain("9,000.25 on 10 Oct 2027").And.Contain("Sample typing mistake").And.Contain(UserIdOf(school.Registrar).ToString()).And.NotContain("forged");
        stored.Should().NotContainKey("CorrectionReason", "one reason is for one change");
        await ShouldBeAsync(await school.UpdateAsync(school.Registrar, line, ("ReceivedAmount", 1m)), HttpStatusCode.BadRequest);
        await ShouldBeAsync(await school.UpdateAsync(school.Registrar, line, ("Remarks", "Sample remark")), HttpStatusCode.OK);
        (await school.StoredAsync(line))!.Data["ReceivedBefore"].Should().Be(stored["ReceivedBefore"]);
    }

    [Fact]
    public async Task A_bill_keeps_its_days_while_its_lines_were_sent_or_paid()
    {
        var vouchers = await VoucherSchool.OpenAsync(host, holders: 1, status: "draft");
        var (school, bill, line) = (vouchers.School, vouchers.Bill, vouchers.Holders[0].Line);
        Task<HttpResponseMessage> SayAsync(string field, object? day) => school.UpdateAsync(school.Registrar, bill, (field, day!));
        await ShouldBeAsync(await SayAsync("BilledOn", null), HttpStatusCode.OK, "nothing was sent yet");
        await ShouldBeAsync(await SayAsync("BilledOn", "2027-09-30"), HttpStatusCode.OK);

        await ShouldBeAsync(await school.UpdateAsync(school.Registrar, line, ("Status", "sent")), HttpStatusCode.OK);
        (await ShouldBeAsync(await SayAsync("BilledOn", null), HttpStatusCode.BadRequest)).Should().Contain("were sent");
        await ShouldBeAsync(await SayAsync("PaidOn", "2027-10-10"), HttpStatusCode.OK);
        await ShouldBeAsync(await SayAsync("PaidOn", null), HttpStatusCode.OK, "no line was paid yet");
        await ShouldBeAsync(await SayAsync("PaidOn", "2027-10-10"), HttpStatusCode.OK);

        await ShouldBeAsync(await school.UpdateAsync(school.Registrar, line, ("Status", "paid"), ("ReceivedAmount", 9000.25m), ("ReceivedOn", "2027-10-10")), HttpStatusCode.OK);
        (await ShouldBeAsync(await SayAsync("PaidOn", null), HttpStatusCode.BadRequest)).Should().Contain("were paid");
        await ShouldBeAsync(await SayAsync("BilledOn", null), HttpStatusCode.BadRequest);
        await ShouldBeAsync(await SayAsync("PaidOn", "2027-10-11"), HttpStatusCode.OK, "a wrong day is put right");
    }
}
