using PhSchool.Rules.Model;
using PhSchool.Rules.Vouchers;

namespace PhSchool.Rules.Tests.Vouchers;

/// <summary>Mistakes from a fourth review: money that moved the wrong way, or records that cannot be true and nobody said so.</summary>
internal static partial class PlantedMistakes
{
    private static PlantedMistake[] FourthReview() =>
    [
        new("money sent back that never came", VoucherCodes.SentBackTooMuch, Warning, On(TestSchool.Esc, (s, id) =>
            s.Payments.Add(new SubsidyPayment("back-" + id, id, TestSchool.Esc, TestSchool.Year, Centavos.FromPesos(-9_000m), TestSchool.PaidOn)))),
        new("first half cancelled without the amount that came for it", VoucherCodes.PaidLineCancelled, Warning, On(TestSchool.Senior, (s, id) =>
        {
            TestSchool.Edit(s.Lines, l => l.LearnerId == id && l.BillingId == SecondBill, l => l with { Status = BillingLineStatus.Sent });
            TestSchool.Edit(s.Lines, l => l.LearnerId == id && l.BillingId != SecondBill, l => l with { Status = BillingLineStatus.Cancelled, ReceivedAmount = null, ReceivedOn = null });
        })),
        new("received amounts divided wrongly over the halves", VoucherCodes.PaymentDivided, Warning, On(TestSchool.Senior, (s, id) =>
        {
            Centavos thousand = Centavos.FromPesos(1_000m);
            s.Pay(id);
            s.EditLines(id, l => l with { ReceivedAmount = l.BillingId == SecondBill ? l.Amount - thousand : l.Amount + thousand });
        })),
    ];
}
