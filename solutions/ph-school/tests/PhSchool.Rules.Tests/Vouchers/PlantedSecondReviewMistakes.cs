using PhSchool.Rules.Model;
using PhSchool.Rules.Vouchers;

namespace PhSchool.Rules.Tests.Vouchers;

/// <summary>Mistakes from a second review: found with advice that moved money the wrong way, or not found.</summary>
internal static partial class PlantedMistakes
{
    private const string SecondBill = "bill-shs-voucher-2";

    private static PlantedMistake[] SecondReview() =>
    [
        new("second bill typed as the first instalment", VoucherCodes.BillRepeats, Error, (s, _) =>
        {
            TestSchool.Edit(s.Lines, l => l.BillingId == SecondBill, l => l with { Instalment = 1 });
            return SecondBill;
        }),
        new("programme money posted as the family's", VoucherCodes.AboveCharges, Warning, OnPaid((s, id) =>
        {
            s.Payments.RemoveAll(p => p.LearnerId == id);
            TestSchool.Edit(s.Charges, c => c.LearnerId == id, c => c with { FamilyPaid = c.Tuition + c.OtherFees - c.Discounts });
        })),
        new("a first part one centavo apart from the account", VoucherCodes.PaymentDiffers, Warning, On(TestSchool.Esc, (s, id) =>
        {
            Centavos part = Centavos.FromPesos(5_000m);
            s.EditLines(id, l => l with { ReceivedAmount = part, ReceivedOn = TestSchool.PaidOn });
            s.Payments.Add(new SubsidyPayment("part-" + id, id, TestSchool.Esc, TestSchool.Year, part - One, TestSchool.PaidOn));
        })),
        new("left off the bill of the second instalment", VoucherCodes.InstalmentNotBilled, Warning, On(TestSchool.Senior, (s, id) =>
        {
            s.EditProgramme(TestSchool.Senior, p => p with
            {
                CutOffs = PolicyValue<IReadOnlyList<BillingCutOff>>.Known([new BillingCutOff(1, TestSchool.CutOff), new BillingCutOff(2, TestSchool.CutOff)], p.CutOffs.Source),
            });
            TestSchool.Remove(s.Lines, l => l.LearnerId == id && l.BillingId == SecondBill && l.Status != BillingLineStatus.Cancelled);
        })),
        new("a needed paper waived", VoucherCodes.DocumentsMissing, Warning, OnBilled((s, id) =>
            TestSchool.Edit(s.Documents, d => d.LearnerId == id && d.Kind == "signed-grant-form", d => d with { IsWaived = true }))),
        new("child entered twice, birth year one off", VoucherCodes.MaybeSameChild, Warning, OnBilled((s, id) =>
            AddLookAlike(s, id, l => l with { BirthDate = l.BirthDate.AddYears(-1) }))),
        new("child entered twice, names in each other's box", VoucherCodes.MaybeSameChild, Warning, OnBilled((s, id) =>
            AddLookAlike(s, id, l => l with { LastName = l.FirstName, FirstName = l.LastName }))),
    ];
}
