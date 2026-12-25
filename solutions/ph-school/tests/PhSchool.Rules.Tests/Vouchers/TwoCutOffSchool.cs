using PhSchool.Rules.Model;
using PhSchool.Rules.Vouchers;

namespace PhSchool.Rules.Tests.Vouchers;

/// <summary>The clean school with a cut-off for each half of the senior high voucher, the first in August and the second in January.</summary>
internal static class TwoCutOffSchool
{
    public const string FirstBill = "bill-shs-voucher-1";
    public const string SecondBill = "bill-shs-voucher-2";

    public static readonly DateOnly First = new(2027, 8, 31);
    public static readonly DateOnly Second = new(2028, 1, 31);

    public static TestSchool Make(DateOnly asOf)
    {
        TestSchool school = TestSchool.Clean();
        school.AsOf = asOf;
        school.EditProgramme(TestSchool.Senior, p => p with
        {
            CutOffs = PolicyValue<IReadOnlyList<BillingCutOff>>.Known([new BillingCutOff(1, First), new BillingCutOff(2, Second)], p.CutOffs.Source),
        });
        TestSchool.Edit(school.Bills, b => b.BillingId == FirstBill, b => b with { BilledOn = new DateOnly(2027, 9, 10) });
        return school;
    }

    /// <summary>The second bill went out on this day with this instalment number, and the programme paid it.</summary>
    public static void BillAndPayTheSecond(TestSchool school, DateOnly billedOn, int instalment)
    {
        DateOnly paidOn = billedOn.AddDays(20);
        TestSchool.Edit(school.Lines, l => l.BillingId == SecondBill, l => l with { Instalment = instalment, Status = BillingLineStatus.Paid, ReceivedAmount = l.Amount, ReceivedOn = paidOn });
        school.Payments.AddRange([.. school.Lines.Where(l => l.BillingId == SecondBill).Select(l => new SubsidyPayment("second-" + l.Id, l.LearnerId, l.ProgrammeId, TestSchool.Year, l.Amount, paidOn))]);
        TestSchool.Edit(school.Bills, b => b.BillingId == SecondBill, b => b with { BilledOn = billedOn, DocumentsCompleteOn = billedOn, PaidOn = paidOn });
    }

    public static Centavos PaidFor(TestSchool school, string bill) =>
        new(school.Lines.Where(l => l.BillingId == bill).Sum(l => l.ReceivedAmount?.Value ?? 0));
}
