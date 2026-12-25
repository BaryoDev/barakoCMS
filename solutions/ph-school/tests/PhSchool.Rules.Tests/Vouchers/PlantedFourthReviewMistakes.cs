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
        new("on the sheets only after the cut-off", VoucherCodes.AttendanceStartsLate, Warning, OnBilled((s, id) =>
            TestSchool.Remove(s.Attendance, a => a.LearnerId == id && a.Month.Month < 10))),
        new("marked as left and on later sheets", VoucherCodes.PresentAfterLeaving, Warning, On(TestSchool.Esc, (s, id) =>
            s.EditEnrolment(id, e => e with { Status = EnrolmentStatus.TransferredOut, LeftOn = TestSchool.CutOff }))),
        new("a grade below last year's", VoucherCodes.GradeDoesNotFollow, Warning, On(TestSchool.Esc, (s, id) =>
            TestSchool.Edit(s.Enrolments, e => e.LearnerId == id && e.SchoolYear == TestSchool.LastYear, e => e with { GradeLevel = new GradeLevel(s.GradeOf(id).Value + 1) }))),
        new("born last year", VoucherCodes.BirthDateNotPossible, Warning, OnBilled((s, id) =>
            TestSchool.Edit(s.Learners, l => l.Id == id, l => l with { BirthDate = l.BirthDate.AddYears(2026 - l.BirthDate.Year) }))),
        new("a paid bill without lines", VoucherCodes.PaidBillWithoutLines, Warning, (s, random) =>
        {
            string bill = "bill-empty-" + random.Next();
            s.Bills.Add(new BillingReceivable(bill, TestSchool.Esc, TestSchool.PapersCompleteOn, TestSchool.PaidOn, TestSchool.BilledOn));
            return bill;
        }),
        new("first names turned round", VoucherCodes.MaybeSameChild, Warning, On(TestSchool.Esc, (s, id) =>
        {
            TestSchool.Edit(s.Learners, l => l.Id == id, l => l with { FirstName = l.FirstName + " Dagdag" });
            AddLookAlike(s, id, l => l with { FirstName = string.Join(' ', l.FirstName.Split(' ').Reverse()) });
        })),
    ];
}
