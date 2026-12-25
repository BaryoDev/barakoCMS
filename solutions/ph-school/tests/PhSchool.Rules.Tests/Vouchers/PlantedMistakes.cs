using PhSchool.Rules.Model;
using PhSchool.Rules.Vouchers;

namespace PhSchool.Rules.Tests.Vouchers;

/// <summary>One kind of mistake, how to put it in a clean school, and the one finding it must cause.</summary>
/// <param name="Plant">Changes the school and returns the id of the record the finding must name.</param>
internal sealed record PlantedMistake(string Name, string Code, FindingSeverity Severity, Func<TestSchool, Random, string> Plant);

internal static partial class PlantedMistakes
{
    private const FindingSeverity Error = FindingSeverity.Error;
    private const FindingSeverity Warning = FindingSeverity.Warning;

    private static readonly string[] AllProgrammes = [TestSchool.Esc, TestSchool.Senior, TestSchool.Elementary];

    public static IReadOnlyList<PlantedMistake> All { get; } =
    [
        .. Standing(), .. Identity(), .. Grants(), .. Money(), .. MoneyReceived(), .. Records(), .. Coverage(), .. SecondReview(), .. FourthReview(),
    ];

    private static PlantedMistake[] Standing() =>
    [
        new("enrolment missing", VoucherCodes.NoEnrolment, Error, OnBilled((s, id) =>
            TestSchool.Remove(s.Enrolments, e => e.LearnerId == id && e.SchoolYear == TestSchool.Year))),
        new("only applied", VoucherCodes.NoEnrolment, Error, OnBilled((s, id) =>
            s.EditEnrolment(id, e => e with { Status = EnrolmentStatus.Applied, EnrolledOn = null }))),
        new("ghost added", VoucherCodes.NoEnrolment, Error, (s, _) =>
        {
            s.MarkSpecial("ghost-1");
            s.Learners.Add(s.Learners[0] with { Id = "ghost-1", Lrn = "999988887777", LastName = "Multokathang" });
            s.Lines.Add(s.Lines[0] with { Id = "ghost-line", LearnerId = "ghost-1", Lrn = "999988887777", CertificateNumber = "CERT-GHOST" });
            return "ghost-1";
        }),
        new("never attended", VoucherCodes.NeverAttended, Error, OnBilled((s, id) =>
            TestSchool.Edit(s.Attendance, a => a.LearnerId == id, a => a with { DaysPresent = 0 }))),
        new("not on any attendance record", VoucherCodes.NoAttendanceRecord, Warning, OnBilled((s, id) =>
            TestSchool.Remove(s.Attendance, a => a.LearnerId == id))),
        new("absent since August", VoucherCodes.AttendanceStops, Warning, OnBilled((s, id) =>
            TestSchool.Edit(s.Attendance, a => a.LearnerId == id && a.Month.Month >= 8, a => a with { DaysPresent = 0 }))),
        new("attendance rows stop in July", VoucherCodes.AttendanceStops, Warning, OnBilled((s, id) =>
            TestSchool.Remove(s.Attendance, a => a.LearnerId == id && a.Month.Month >= 8))),
        new("enrolled late", VoucherCodes.EnrolledLate, Error, OnBilled((s, id) =>
        {
            s.EditEnrolment(id, e => e with { EnrolledOn = new DateOnly(2027, 10, 4) });
            TestSchool.Remove(s.Attendance, a => a.LearnerId == id && a.Month.Month < 10);
        })),
        new("left early", VoucherCodes.LeftEarly, Error, OnBilled((s, id) =>
        {
            s.EditEnrolment(id, e => e with { Status = EnrolmentStatus.Dropped, LeftOn = new DateOnly(2027, 8, 20) });
            TestSchool.Remove(s.Attendance, a => a.LearnerId == id && a.Month.Month > 8);
        })),
        new("one row of absences, the rest not filed", VoucherCodes.NeverAttended, Error, OnBilled((s, id) =>
        {
            s.EditEnrolment(id, e => e with { EnrolledOn = TestSchool.FirstDay });
            TestSchool.Remove(s.Attendance, a => a.LearnerId == id && a.Month.Month > 6);
            TestSchool.Edit(s.Attendance, a => a.LearnerId == id, a => a with { DaysPresent = 0 });
        })),
        new("left with no date, back after the cut-off", VoucherCodes.LeftDateMissing, Warning, OnBilled((s, id) =>
        {
            GradeLevel grade = s.GradeOf(id);
            s.EditEnrolment(id, e => e with { Status = EnrolmentStatus.Dropped });
            s.Enrolments.Add(new Enrolment("back-" + id, id, TestSchool.Year, grade, $"section-{grade.Value}", EnrolmentStatus.Enrolled, new DateOnly(2027, 10, 4), null));
        })),
        new("two open enrolments", VoucherCodes.TwoEnrolments, Warning, OnBilled((s, id) =>
        {
            GradeLevel grade = s.GradeOf(id);
            s.Enrolments.Add(new Enrolment("open-" + id, id, TestSchool.Year, grade, $"section-{grade.Value}", EnrolmentStatus.Enrolled, new DateOnly(2027, 7, 1), null));
        })),
        new("99 days present in one month", VoucherCodes.AttendanceNotPossible, Warning, OnBilled((s, id) =>
            TestSchool.Edit(s.Attendance, a => a.LearnerId == id && a.Month.Month == 6, a => a with { DaysPresent = 99 }))),
        new("left, no date", VoucherCodes.LeftDateMissing, Warning, OnBilled((s, id) =>
        {
            s.EditEnrolment(id, e => e with { Status = EnrolmentStatus.TransferredOut });
            TestSchool.Remove(s.Attendance, a => a.LearnerId == id && a.Month.Month > 7);
        })),
    ];

    private static PlantedMistake[] Identity() =>
    [
        new("line entered twice", VoucherCodes.SameLearnerTwice, Error, OnBilled((s, id) =>
            s.Lines.Add(s.Line(id) with { Id = "line-again-" + id }))),
        new("child entered twice, same LRN", VoucherCodes.SameLrn, Error, OnBilled((s, id) =>
        {
            s.MarkSpecial("copy-" + id);
            s.Learners.Add(s.Learner(id) with { Id = "copy-" + id });
            s.Lines.Add(s.Line(id) with { Id = "line-copy-" + id, LearnerId = "copy-" + id, CertificateNumber = "CERT-COPY-" + id });
        })),
        new("LRN of another learner on the bill", VoucherCodes.SameLrn, Error, OnBilled((s, id) =>
        {
            string other = s.PlainBilled(TestSchool.Esc).Last(x => x != id);
            s.MarkSpecial(other);
            s.EditLines(id, l => l with { Lrn = s.Learner(other).Lrn });
        })),
        new("certificate of another learner on the bill", VoucherCodes.SameCertificate, Error, OnBilled((s, id) =>
        {
            string programme = s.Line(id).ProgrammeId;
            string other = s.PlainBilled(programme).Last(x => x != id);
            s.MarkSpecial(other);
            s.EditLines(id, l => l with { CertificateNumber = s.Line(other).CertificateNumber });
        })),
        new("child entered twice, all numbers different", VoucherCodes.ProbableDuplicate, Warning, OnBilled((s, id) =>
        {
            string twin = "twin-" + id;
            s.MarkSpecial(twin);
            GradeLevel grade = s.GradeOf(id);
            Learner original = s.Learner(id);
            s.Learners.Add(original with { Id = twin, Lrn = "999977776666", LastName = original.LastName.ToUpperInvariant() + " ", MiddleName = original.MiddleName![..1] + "." });
            s.Enrol(twin, grade);
            s.Attend(twin, 3);
            s.AddGrant(twin, TestSchool.ProgrammeFor(grade), grade, TestSchool.AmountFor(TestSchool.ProgrammeFor(grade), grade));
            s.Charges.Add(s.Charges.Single(c => c.LearnerId == id) with { LearnerId = twin });
        })),
        new("LRN also on a learner who is not billed", VoucherCodes.LrnOnAnotherRecord, Warning, OnBilled((s, id) =>
        {
            string other = s.PlainWithoutGrant()[^1];
            s.MarkSpecial(other);
            TestSchool.Edit(s.Learners, l => l.Id == other, l => l with { Lrn = s.Learner(id).Lrn });
        })),
        new("no LRN", VoucherCodes.LrnMissing, Error, OnBilled((s, id) => SetLrn(s, id, null))),
        new("LRN with a digit missing", VoucherCodes.LrnMalformed, Warning, OnBilled((s, id) => SetLrn(s, id, s.Learner(id).Lrn![..11]))),
        new("LRN is a filler", VoucherCodes.LrnMalformed, Warning, OnBilled((s, id) => SetLrn(s, id, "000000000000"))),
        new("LRN typed wrong on the bill", VoucherCodes.LrnDiffers, Error, OnBilled((s, id) =>
            s.EditLines(id, l => l with { Lrn = "999911112222" }))),
        new("certificate typed wrong on the bill", VoucherCodes.CertificateDiffers, Error, OnBilled((s, id) =>
            s.EditLines(id, l => l with { CertificateNumber = l.CertificateNumber + "9" }))),
        new("a paper missing", VoucherCodes.DocumentsMissing, Warning, OnBilled((s, id) =>
            TestSchool.Remove(s.Documents, d => d.LearnerId == id && d.Kind == "Proof-of-Income-Class"))),
        new("last year's report card only", VoucherCodes.DocumentsMissing, Warning, On(TestSchool.Esc, (s, id) =>
            TestSchool.Edit(s.Documents, d => d.LearnerId == id && d.Kind == "previous-report-card", d => d with { SchoolYear = TestSchool.LastYear }))),
    ];

    private static PlantedMistake[] Grants() =>
    [
        new("grant missing", VoucherCodes.NoGrant, Error, OnBilled((s, id) => TestSchool.Remove(s.Grants, g => g.LearnerId == id))),
        new("grant only pending", VoucherCodes.NoGrant, Error, OnBilled((s, id) =>
            TestSchool.Edit(s.Grants, g => g.LearnerId == id, g => g with { Status = GrantStatus.Pending }))),
        new("learner without a grant billed", VoucherCodes.NoGrant, Error, (s, random) =>
        {
            string id = Pick(s.PlainWithoutGrant(), random);
            s.MarkSpecial(id);
            GradeLevel grade = s.GradeOf(id);
            string programme = TestSchool.ProgrammeFor(grade);
            s.AddGrant(id, programme, grade, TestSchool.AmountFor(programme, grade), withLedgerAndPapers: false);
            TestSchool.Remove(s.Grants, g => g.LearnerId == id);
            return id;
        }),
        new("billed on the wrong learner", VoucherCodes.NoGrant, Error, (s, random) =>
        {
            HashSet<GradeLevel> grades = [.. s.PlainWithoutGrant().Select(s.GradeOf)];
            string grantee = Pick([.. s.PlainBilled(TestSchool.Esc).Where(x => grades.Contains(s.GradeOf(x)))], random);
            string wrong = s.PlainWithoutGrant().First(x => s.GradeOf(x) == s.GradeOf(grantee));
            s.MarkSpecial(grantee);
            s.MarkSpecial(wrong);
            s.EditLines(grantee, l => l with { LearnerId = wrong, Lrn = s.Learner(wrong).Lrn });
            return wrong;
        }),
        new("grant ended early", VoucherCodes.GrantEnded, Error, OnBilled((s, id) =>
            TestSchool.Edit(s.Grants, g => g.LearnerId == id, g => g with { Status = GrantStatus.Ended, EndedOn = new DateOnly(2027, 8, 1) }))),
        new("two grants", VoucherCodes.TwoGrants, Warning, OnBilled((s, id) =>
            s.Grants.Add(s.Grants.Single(g => g.LearnerId == id) with { Id = "grant-again-" + id, CertificateNumber = "CERT-AGAIN-" + id }))),
        new("grade wrong on the bill", VoucherCodes.GradeDiffers, Error, On(TestSchool.Esc, (s, id) =>
            s.EditLines(id, l => l with { GradeLevel = new GradeLevel(l.GradeLevel.Value == 10 ? 9 : l.GradeLevel.Value + 1) }))),
        new("grade wrong on the enrolment", VoucherCodes.GradeDiffers, Error, On(TestSchool.Senior, (s, id) =>
            s.EditEnrolment(id, e => e with { GradeLevel = new GradeLevel(e.GradeLevel.Value == 12 ? 10 : 12) }))),
        new("grade outside the programme", VoucherCodes.GradeNotCovered, Error, On(TestSchool.Esc, (s, id) =>
        {
            TestSchool.Remove(s.Enrolments, e => e.LearnerId == id && e.SchoolYear == TestSchool.LastYear);
            s.EditEnrolment(id, e => e with { GradeLevel = new GradeLevel(11) });
            s.ChangeWithSummary(() => s.EditLines(id, l => l with { GradeLevel = new GradeLevel(11) }));
        })),
        new("two programmes", VoucherCodes.TwoProgrammes, Error, On(TestSchool.Esc, (s, id) =>
            s.AddGrant(id, TestSchool.Senior, s.GradeOf(id), TestSchool.AmountFor(TestSchool.Senior, s.GradeOf(id)), withLedgerAndPapers: false))),
        new("repeats the grade", VoucherCodes.Repeater, Error, OnBilled((s, id) =>
            s.Enrolments.Add(new Enrolment("again-" + id, id, TestSchool.LastYear, s.GradeOf(id), null, EnrolmentStatus.Completed, null, null)))),
        new("other school billed too", VoucherCodes.BilledByTwoSchools, Warning, OnBilled((s, id) =>
            s.Transfers.Add(new TransferRecord("transfer-" + id, id, "school-b", TestSchool.Year, s.GradeOf(id), s.Line(id).ProgrammeId, true)))),
        new("billed before the programme began", VoucherCodes.BeforeProgrammeBegan, Error, (s, _) =>
        {
            s.Lines.Add(s.Line(s.PlainBilled(TestSchool.Elementary)[0]) with { Id = "line-too-early", SchoolYear = TestSchool.LastYear });
            return "line-too-early";
        }),
    ];

    private static PlantedMistake[] Money() =>
    [
        new("ghost dated next year", VoucherCodes.NoEnrolment, Error, (s, _) => GhostDated(s, new SchoolYear(2028))),
        new("ghost dated last year", VoucherCodes.NoEnrolment, Error, (s, _) => GhostDated(s, TestSchool.LastYear)),
        new("line dated next year", VoucherCodes.SchoolYearDiffers, Error, OnBilled((s, id) =>
            s.EditLines(id, l => l with { SchoolYear = new SchoolYear(2028) }))),
        new("line dated last year", VoucherCodes.SchoolYearDiffers, Warning, On(TestSchool.Esc, (s, id) =>
            s.EditLines(id, l => l with { SchoolYear = TestSchool.LastYear }))),
        new("one instalment too large and one below zero", VoucherCodes.AmountNotPossible, Error, On(TestSchool.Senior, (s, id) =>
            s.EditLines(id, l => l with { Amount = Centavos.FromPesos(l.BillingId == "bill-shs-voucher-1" ? 50_000m : -32_499.50m) }))),
        new("third instalment of two", VoucherCodes.InstalmentWrong, Error, On(TestSchool.Senior, (s, id) =>
            TestSchool.Edit(s.Lines, l => l.LearnerId == id && l.BillingId == SecondBill, l => l with { Instalment = 3 }))),
        new("whole year billed as the first instalment", VoucherCodes.InstalmentWrong, Error, On(TestSchool.Senior, (s, id) =>
        {
            TestSchool.Remove(s.Lines, l => l.LearnerId == id && l.BillingId == SecondBill);
            s.EditLines(id, l => l with { Amount = s.Grants.Single(g => g.LearnerId == id).Amount });
        })),
        new("a second funder pays more than is left", VoucherCodes.AboveCharges, Warning, OnBilled((s, id) =>
        {
            LearnerCharges charged = s.Charges.Single(c => c.LearnerId == id);
            Centavos aid = charged.Tuition + charged.OtherFees - charged.Discounts - Centavos.FromPesos(100m);
            s.Grants.Add(new VoucherGrant("grant-city-" + id, id, "city-aid", TestSchool.Year, null, aid, GrantStatus.Active));
            s.Credits.Add(new SubsidyCredit("credit-city-" + id, id, "city-aid", TestSchool.Year, aid));
        })),
        new("billed too much", VoucherCodes.AmountDiffers, Error, On(TestSchool.Esc, (s, id) =>
            s.EditLines(id, l => l with { Amount = l.Amount + new Centavos(1) }))),
        new("billed ten times", VoucherCodes.AmountDiffers, Error, On(TestSchool.Elementary, (s, id) =>
            s.EditLines(id, l => l with { Amount = new Centavos(l.Amount.Value * 10) }))),
        new("billed too little", VoucherCodes.AmountDiffers, Warning, On(TestSchool.Esc, (s, id) =>
            s.EditLines(id, l => l with { Amount = l.Amount - new Centavos(1) }))),
        new("not a published amount", VoucherCodes.AmountNotPublished, Error, On(TestSchool.Esc, (s, id) =>
        {
            Centavos extra = Centavos.FromPesos(90m);
            TestSchool.Edit(s.Grants, g => g.LearnerId == id, g => g with { Amount = g.Amount + extra });
            TestSchool.Edit(s.Credits, c => c.LearnerId == id, c => c with { Amount = c.Amount + extra });
            s.ChangeWithSummary(() => s.EditLines(id, l => l with { Amount = l.Amount + extra }));
        })),
        new("family and programme paid too much", VoucherCodes.AboveCharges, Warning, OnBilled((s, id) =>
            TestSchool.Edit(s.Charges, c => c.LearnerId == id, c => c with { FamilyPaid = c.Tuition + c.OtherFees }))),
        new("subsidy above tuition", VoucherCodes.AboveCharges, Error, OnBilled((s, id) =>
            TestSchool.Edit(s.Charges, c => c.LearnerId == id, c => c with { Discounts = c.Tuition, OtherFees = Centavos.FromPesos(20_000m), FamilyPaid = Centavos.Zero }))),
        new("subsidy above everything charged", VoucherCodes.AboveCharges, Error, OnBilled((s, id) =>
            TestSchool.Edit(s.Charges, c => c.LearnerId == id, c => c with { Tuition = Centavos.FromPesos(3_000m) }))),
        new("never charged", VoucherCodes.NoCharges, Warning, OnBilled((s, id) => TestSchool.Remove(s.Charges, c => c.LearnerId == id))),
        new("subsidy never credited", VoucherCodes.NeverCredited, Warning, OnBilled((s, id) =>
        {
            Centavos credit = s.Credits.Single(c => c.LearnerId == id).Amount;
            TestSchool.Remove(s.Credits, c => c.LearnerId == id);
            TestSchool.Edit(s.Charges, c => c.LearnerId == id, c => c with { FamilyPaid = c.FamilyPaid + credit });
        })),
        new("subsidy credited wrong", VoucherCodes.CreditDiffers, Warning, OnBilled((s, id) =>
            TestSchool.Edit(s.Credits, c => c.LearnerId == id, c => c with { Amount = c.Amount - new Centavos(1) }))),
        new("credit voided on a draft bill", VoucherCodes.CreditVoided, Warning, On(TestSchool.Esc, (s, id) =>
        {
            s.EditLines(id, l => l with { Status = BillingLineStatus.Draft });
            s.ReverseCredit(id);
        })),
        new("credit voided after the bill was sent", VoucherCodes.CreditVoided, Warning, OnBilled((s, id) => s.ReverseCredit(id))),
        new("credit of the draft instalment voided", VoucherCodes.CreditVoided, Warning, On(TestSchool.Senior, (s, id) =>
        {
            SubsidyCredit whole = s.Credits.Single(c => c.LearnerId == id);
            Centavos draft = s.Lines.Single(l => l.LearnerId == id && l.BillingId == SecondBill).Amount;
            s.Credits.Remove(whole);
            s.Credits.Add(whole with { Id = whole.Id + "-1", Amount = whole.Amount - draft });
            s.Credits.Add(whole with { Id = whole.Id + "-2", Amount = draft });
            s.Credits.Add(whole with { Id = whole.Id + "-2-void", Amount = -draft });
        })),
        new("grant ended early on a draft bill", VoucherCodes.GrantEnded, Error, On(TestSchool.Esc, (s, id) =>
        {
            s.EditLines(id, l => l with { Status = BillingLineStatus.Draft });
            s.ReverseCredit(id);
            TestSchool.Edit(s.Grants, g => g.LearnerId == id, g => g with { Status = GrantStatus.Ended, EndedOn = new DateOnly(2027, 7, 1) });
        })),
        new("credit out of nowhere", VoucherCodes.CreditWithoutGrant, Warning, (s, random) =>
        {
            string id = Pick(s.PlainWithoutGrant(), random);
            s.MarkSpecial(id);
            s.Credits.Add(new SubsidyCredit("credit-stray", id, TestSchool.Esc, TestSchool.Year, Centavos.FromPesos(9_000m)));
            return id;
        }),
    ];

    private static PlantedMistake[] Coverage() =>
    [
        new("grantee left off the bill", VoucherCodes.NotBilled, Warning, OnBilled((s, id) =>
        {
            TestSchool.Remove(s.Lines, l => l.LearnerId == id);
            s.Payments.RemoveAll(p => p.LearnerId == id);
        })),
        new("more grantees than slots", VoucherCodes.OverSlots, Error, (s, _) =>
        {
            TestSchool.Edit(s.Slots, x => x.GradeLevel == new GradeLevel(8), x => x with { Slots = s.PlainBilled(TestSchool.Esc).Count(id => s.GradeOf(id) == new GradeLevel(8)) - 1 });
            return TestSchool.Esc;
        }),
        new("summary off by seven centavos", VoucherCodes.SummaryDiffers, Error, (s, random) => ChangeSummary(s, random, row => row with { Total = row.Total + new Centavos(7) })),
        new("summary counts one learner more", VoucherCodes.SummaryDiffers, Error, (s, random) => ChangeSummary(s, random, row => row with { Learners = row.Learners + 1 })),
        new("learner not in the list", VoucherCodes.UnknownLearner, Error, OnBilled((s, id) => TestSchool.Remove(s.Learners, l => l.Id == id))),
    ];

    private static string GhostDated(TestSchool school, SchoolYear year)
    {
        string id = $"ghost-{year.StartYear}";
        string lrn = $"99995555{year.StartYear}";
        school.MarkSpecial(id);
        school.Learners.Add(school.Learners[1] with { Id = id, Lrn = lrn, LastName = "Multo" + TestSchool.Letters(year.StartYear) });
        school.Lines.Add(school.Lines.First(l => l.ProgrammeId == TestSchool.Esc) with
        {
            Id = "line-" + id, LearnerId = id, Lrn = lrn, CertificateNumber = "CERT-" + id, SchoolYear = year,
        });
        return id;
    }

    private static string ChangeSummary(TestSchool school, Random random, Func<BillingSummaryLine, BillingSummaryLine> change)
    {
        int row = random.Next(school.Summary.Count);
        school.Summary[row] = change(school.Summary[row]);
        return school.Summary[row].BillingId;
    }

    private static void SetLrn(TestSchool school, string id, string? lrn)
    {
        TestSchool.Edit(school.Learners, l => l.Id == id, l => l with { Lrn = lrn });
        school.EditLines(id, l => l with { Lrn = lrn });
    }

    private static Func<TestSchool, Random, string> OnBilled(Action<TestSchool, string> plant) =>
        (school, random) => On(AllProgrammes[random.Next(AllProgrammes.Length)], plant)(school, random);

    private static Func<TestSchool, Random, string> On(string programme, Action<TestSchool, string> plant) => (school, random) =>
    {
        string id = Pick(school.PlainBilled(programme), random);
        school.MarkSpecial(id);
        plant(school, id);
        return id;
    };

    private static string Pick(List<string> ids, Random random) => ids[random.Next(ids.Count)];
}
