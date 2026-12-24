using PhSchool.Rules.Model;
using PhSchool.Rules.Vouchers;

namespace PhSchool.Rules.Tests.Vouchers;

/// <summary>Mistakes a reviewer planted that the check once said nothing about, or said wrongly.</summary>
internal static partial class PlantedMistakes
{
    private static readonly Centavos One = new(1);

    private static PlantedMistake[] MoneyReceived() =>
    [
        new("paid one centavo short", VoucherCodes.PaidShort, Warning, OnPaid((s, id) =>
        {
            s.EditLines(id, l => l with { ReceivedAmount = l.Amount - One });
            s.EditPayments(id, p => p with { Amount = p.Amount - One });
        })),
        new("account shows one centavo less than the line", VoucherCodes.PaymentDiffers, Warning, OnPaid((s, id) =>
            s.EditPayments(id, p => p with { Amount = p.Amount - One }))),
        new("line shows one centavo less than the account", VoucherCodes.PaymentDiffers, Warning, OnPaid((s, id) =>
            s.EditLines(id, l => l with { ReceivedAmount = l.Amount - One }))),
        new("paid, and nothing on the account", VoucherCodes.PaymentDiffers, Warning, On(TestSchool.Senior, (s, id) =>
            TestSchool.Remove(s.Payments, p => p.LearnerId == id))),
        new("payment went back, line still says paid", VoucherCodes.PaymentDiffers, Warning, OnPaid((s, id) =>
            s.Payments.AddRange([.. s.Payments.Where(p => p.LearnerId == id).Select(p => p with { Id = p.Id + "-back", Amount = -p.Amount })]))),
        new("paid twice on the line", VoucherCodes.PaidTooMuch, Error, OnPaid((s, id) =>
            s.EditLines(id, l => l with { ReceivedAmount = l.Amount + l.Amount }))),
        new("paid twice on the account", VoucherCodes.PaidTooMuch, Error, OnPaid((s, id) =>
            s.Payments.AddRange([.. s.Payments.Where(p => p.LearnerId == id).Select(p => p with { Id = p.Id + "-again" })]))),
        new("received before it was billed", VoucherCodes.PaidBeforeBilled, Warning, OnPaid((s, id) =>
        {
            s.EditLines(id, l => l with { ReceivedOn = TestSchool.FirstDay });
            s.EditPayments(id, p => p with { ReceivedOn = TestSchool.FirstDay });
        })),
        new("money on the account before the bill", VoucherCodes.PaidBeforeBilled, Warning, OnPaid((s, id) =>
            s.EditPayments(id, p => p with { ReceivedOn = TestSchool.FirstDay }))),
        new("money for a line that is a draft", VoucherCodes.PaidBeforeBilled, Warning, On(TestSchool.Esc, (s, id) =>
        {
            s.Pay(id);
            s.EditLines(id, l => l with { Status = BillingLineStatus.Draft });
        })),
        new("paid line without an amount", VoucherCodes.PaymentIncomplete, Warning, OnPaid((s, id) =>
            s.EditLines(id, l => l with { ReceivedAmount = null }))),
        new("paid line without a date", VoucherCodes.PaymentIncomplete, Warning, OnPaid((s, id) =>
            s.EditLines(id, l => l with { ReceivedOn = null }))),
        new("bill paid, its lines not", VoucherCodes.NotMarkedPaid, Warning, (s, _) =>
        {
            TestSchool.Edit(s.Bills, b => b.BillingId == "bill-esc", b => b with { PaidOn = TestSchool.PaidOn });
            return "bill-esc";
        }),
        new("money on the account, line not marked paid", VoucherCodes.NotMarkedPaid, Warning, On(TestSchool.Esc, (s, id) =>
        {
            s.Pay(id);
            s.EditLines(id, l => l with { Status = BillingLineStatus.Sent, ReceivedAmount = null, ReceivedOn = null });
        })),
        new("money received after the day of the check", VoucherCodes.DateNotPossible, Warning, OnPaid((s, id) =>
        {
            s.EditLines(id, l => l with { ReceivedOn = s.AsOf.AddDays(1) });
            s.EditPayments(id, p => p with { ReceivedOn = s.AsOf.AddDays(1) });
        })),
        new("money for a learner with no grant", VoucherCodes.MoneyWithoutClaim, Error, (s, random) =>
        {
            string id = Pick(s.PlainWithoutGrant(), random);
            s.MarkSpecial(id);
            s.Payments.Add(new SubsidyPayment("payment-stray", id, TestSchool.Esc, TestSchool.Year, Centavos.FromPesos(9_000.25m), TestSchool.PaidOn));
            s.Credits.Add(new SubsidyCredit("credit-paid-stray", id, TestSchool.Esc, TestSchool.Year, Centavos.FromPesos(9_000.25m)));
            return id;
        }),
        new("money for a learner who left early, on no bill", VoucherCodes.MoneyWithoutClaim, Error, OnPaid((s, id) =>
        {
            LeaveEarly(s, id, EnrolmentStatus.Dropped);
            TestSchool.Remove(s.Lines, l => l.LearnerId == id);
        })),
        new("money for a learner nobody billed", VoucherCodes.MoneyWithoutClaim, Warning, OnPaid((s, id) =>
            TestSchool.Remove(s.Lines, l => l.LearnerId == id))),
        new("grant ended, line cancelled, money kept", VoucherCodes.MoneyWithoutClaim, Error, OnPaid((s, id) =>
        {
            s.EditLines(id, l => l with { Status = BillingLineStatus.Cancelled });
            TestSchool.Edit(s.Grants, g => g.LearnerId == id, g => g with { Status = GrantStatus.Ended, EndedOn = new DateOnly(2027, 8, 1) });
        })),
        new("paid line cancelled and billed again", VoucherCodes.PaidLineCancelled, Error, OnPaid((s, id) =>
        {
            List<VoucherBillingLine> paid = [.. s.Lines.Where(l => l.LearnerId == id && l.Status == BillingLineStatus.Paid)];
            s.EditLines(id, l => l with { Status = BillingLineStatus.Cancelled });
            s.Lines.AddRange(paid.Select(l => l with { Id = l.Id + "-new", Status = BillingLineStatus.Sent, ReceivedAmount = null, ReceivedOn = null }));
        })),
    ];

    private static PlantedMistake[] Records() =>
    [
        new("enrolment cancelled before the cut-off", VoucherCodes.EnrolmentCancelled, Error, OnBilled((s, id) => LeaveEarly(s, id, EnrolmentStatus.Cancelled))),
        new("enrolment cancelled, no date", VoucherCodes.LeftDateMissing, Warning, OnBilled((s, id) =>
            s.EditEnrolment(id, e => e with { Status = EnrolmentStatus.Cancelled }))),
        new("charges typed without a fee", VoucherCodes.ChargesNotLinked, Warning, OnBilled((s, id) =>
            TestSchool.Edit(s.Charges, c => c.LearnerId == id, c => c with { Tuition = Centavos.Zero, NotLinkedToAFee = c.Tuition }))),
        new("a paper that came after the bill said complete", VoucherCodes.PaperAfterBill, Warning, On(TestSchool.Esc, (s, id) =>
            TestSchool.Edit(s.Documents, d => d.LearnerId == id && d.Kind == "signed-grant-form", d => d with { ReceivedOn = s.Bills.Single(b => b.BillingId == "bill-esc").DocumentsCompleteOn!.Value.AddDays(1) }))),
        new("a paper dated after the day of the check", VoucherCodes.DateNotPossible, Warning, OnBilled((s, id) =>
            TestSchool.Edit(s.Documents, d => d.LearnerId == id && d.Kind == "signed-grant-form", d => d with { ReceivedOn = s.AsOf.AddDays(1) }))),
        new("two learners billed with each other's LRN", VoucherCodes.LrnSwapped, Error, OnBilled((s, id) =>
        {
            string other = s.PlainBilled(s.Line(id).ProgrammeId).Last(x => x != id);
            s.MarkSpecial(other);
            (string? mine, string? theirs) = (s.Learner(id).Lrn, s.Learner(other).Lrn);
            s.EditLines(id, l => l with { Lrn = theirs });
            s.EditLines(other, l => l with { Lrn = mine });
        })),
        new("billed with the LRN of a learner who is not billed", VoucherCodes.LrnDiffers, Error, OnBilled((s, id) =>
        {
            string other = s.PlainWithoutGrant()[^1];
            s.MarkSpecial(other);
            s.EditLines(id, l => l with { Lrn = s.Learner(other).Lrn });
        })),
        new("billed in two programmes, a grant in one", VoucherCodes.NoGrant, Error, On(TestSchool.Esc, (s, id) =>
            s.Lines.Add(s.Line(id) with { Id = "line-town-" + id, ProgrammeId = "town-aid", BillingId = "bill-town", CertificateNumber = "CERT-CITY" }))),
        new("child entered twice, surname one letter different", VoucherCodes.MaybeSameChild, Warning, OnBilled((s, id) =>
            AddLookAlike(s, id, l => l with { LastName = l.LastName + "h" }))),
        new("child entered twice, second first name left out", VoucherCodes.MaybeSameChild, Warning, OnBilled((s, id) =>
            AddLookAlike(s, id, l => l with { FirstName = l.FirstName + " Dagdag" }))),
        new("child entered twice, under a new surname", VoucherCodes.MaybeSameChild, Warning, OnBilled((s, id) =>
            AddLookAlike(s, id, l => l with { LastName = "Bagongapelyido" }))),
    ];

    private static void LeaveEarly(TestSchool school, string id, EnrolmentStatus how)
    {
        DateOnly on = new(2027, 8, 20);
        school.EditEnrolment(id, e => e with { Status = how, LeftOn = on });
        TestSchool.Remove(school.Attendance, a => a.LearnerId == id && a.Month > on);
    }

    /// <summary>A second record with its own numbers, grant, line and papers, which only the name gives away.</summary>
    internal static string AddLookAlike(TestSchool school, string id, Func<Learner, Learner> change)
    {
        string other = "alike-" + id;
        school.MarkSpecial(other);
        GradeLevel grade = school.GradeOf(id);
        string programme = TestSchool.ProgrammeFor(grade);
        school.Learners.Add(change(school.Learner(id)) with { Id = other, Lrn = "999966665555" });
        school.Enrol(other, grade);
        school.Attend(other, 3);
        school.AddGrant(other, programme, grade, TestSchool.AmountFor(programme, grade));
        school.Charges.Add(school.Charges.Single(c => c.LearnerId == id) with { LearnerId = other });
        TestSchool.Edit(school.Slots, x => programme == TestSchool.Esc && x.GradeLevel == grade || programme != TestSchool.Esc, x => programme == TestSchool.Esc ? x with { Slots = x.Slots + 1 } : x);
        foreach (VoucherBillingLine line in school.Lines.Where(l => l.LearnerId == other))
        {
            // Not Summarise(), which would put right a summary that another planted mistake made wrong.
            TestSchool.Edit(school.Summary, x => x.BillingId == line.BillingId && x.ProgrammeId == line.ProgrammeId && x.GradeLevel == line.GradeLevel, x => x with { Learners = x.Learners + 1, Total = x.Total + line.Amount });
        }

        return other;
    }

    private static Func<TestSchool, Random, string> OnPaid(Action<TestSchool, string> plant) => OnBilled((school, id) =>
    {
        school.Pay(id);
        plant(school, id);
    });
}
