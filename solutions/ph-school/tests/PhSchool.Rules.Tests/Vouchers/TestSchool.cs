using PhSchool.Rules.Model;
using PhSchool.Rules.Vouchers;

namespace PhSchool.Rules.Tests.Vouchers;

/// <summary>
/// A made-up school of 300 with no mistakes in it, but with the ordinary things that look like mistakes.
/// Names are invented words with letters added. LRNs start with 9999.
/// </summary>
internal sealed class TestSchool
{
    public const string Esc = VoucherProgrammeTable.Esc;
    public const string Senior = VoucherProgrammeTable.SeniorHighVoucher;
    public const string Elementary = VoucherProgrammeTable.ElementaryVoucher;

    public static readonly SchoolYear Year = new(2027);
    public static readonly SchoolYear LastYear = new(2026);
    public static readonly DateOnly CutOff = new(2027, 9, 30);
    public static readonly DateOnly FirstDay = new(2027, 6, 14);
    public static readonly DateOnly BilledOn = new(2027, 10, 1);
    public static readonly DateOnly PapersCompleteOn = new(2027, 10, 4);
    public static readonly DateOnly PaidOn = new(2027, 10, 29);

    private static readonly (DateOnly Month, int SchoolDays)[] Months =
    [
        (new(2027, 6, 1), 12), (new(2027, 7, 1), 22), (new(2027, 8, 1), 21), (new(2027, 9, 1), 22), (new(2027, 10, 1), 20),
    ];

    private readonly HashSet<string> _special = [];

    public List<VoucherProgramme> Programmes { get; } = [.. ConfirmedProgrammes()];

    public List<Learner> Learners { get; } = [];

    public List<Enrolment> Enrolments { get; } = [];

    public List<VoucherGrant> Grants { get; } = [];

    public List<VoucherBillingLine> Lines { get; } = [];

    public List<MonthlyAttendance> Attendance { get; } = [];

    public List<LearnerCharges> Charges { get; } = [];

    public List<SubsidyCredit> Credits { get; } = [];

    public List<SubsidyPayment> Payments { get; } = [];

    public List<BillingReceivable> Bills { get; } = [];

    public DateOnly AsOf { get; set; } = new(2027, 11, 5);

    public List<DocumentOnFile> Documents { get; } = [];

    public List<BillingSummaryLine> Summary { get; } = [];

    public List<SlotAllotment> Slots { get; } = [];

    public List<TransferRecord> Transfers { get; } = [];

    public List<TwoChildren> CheckedPairs { get; } = [];

    public VoucherRecords ToRecords() => new(Year, Programmes, Learners, Enrolments, Grants, Lines)
    {
        Attendance = Attendance,
        Charges = Charges,
        SubsidyCredits = Credits,
        Documents = Documents,
        BillingSummary = Summary,
        Slots = Slots,
        TransferRecords = Transfers,
        Receivables = Bills,
        SubsidyPayments = Payments,
        CheckedPairs = CheckedPairs,
        AsOf = AsOf,
    };

    /// <summary>Everything a person is asked to act on, so without the Info items.</summary>
    public List<VoucherFinding> Problems() => [.. VoucherCheck.Run(ToRecords()).Where(f => f.Severity != FindingSeverity.Info)];

    public static TestSchool Clean(int learners = 300)
    {
        TestSchool school = new();
        for (int i = 0; i < learners; i++)
        {
            school.AddLearner(i);
        }

        school.Bills.AddRange(
        [
            new BillingReceivable("bill-esc", Esc, PapersCompleteOn, null, BilledOn),
            new BillingReceivable("bill-elementary-voucher", Elementary, PapersCompleteOn, null, BilledOn),
            new BillingReceivable("bill-shs-voucher-1", Senior, PapersCompleteOn, PaidOn, BilledOn),
            new BillingReceivable("bill-shs-voucher-2", Senior, null, null),
        ]);
        school.AddOrdinaryOddities();
        school.Summarise();
        school.AllotSlotsExactly();
        return school;
    }

    /// <summary>Billed learners with nothing unusual about them, in id order.</summary>
    public List<string> PlainBilled(string programme) =>
        [.. Lines.Where(l => l.ProgrammeId == programme && !_special.Contains(l.LearnerId)).Select(l => l.LearnerId).Distinct().Order(StringComparer.Ordinal)];

    public List<string> PlainWithoutGrant() =>
    [
        .. Enrolments
            .Where(e => e.SchoolYear == Year && e.Status == EnrolmentStatus.Enrolled && !_special.Contains(e.LearnerId) && Grants.All(g => g.LearnerId != e.LearnerId))
            .Select(e => e.LearnerId)
            .Order(StringComparer.Ordinal),
    ];

    public void MarkSpecial(string learnerId) => _special.Add(learnerId);

    public void Summarise()
    {
        Summary.Clear();
        Summary.AddRange(Lines
            .Where(l => l.Status != BillingLineStatus.Cancelled && l.SchoolYear == Year)
            .GroupBy(l => (l.BillingId, l.ProgrammeId, l.GradeLevel))
            .Select(g => new BillingSummaryLine(g.Key.BillingId, g.Key.ProgrammeId, g.Key.GradeLevel, g.Count(), new Centavos(g.Sum(l => l.Amount.Value)))));
    }

    /// <summary>For a mistake that was already there when the summary was made.</summary>
    public void ChangeWithSummary(Action change)
    {
        Dictionary<string, VoucherBillingLine> before = Lines.ToDictionary(l => l.Id);
        change();
        foreach (VoucherBillingLine line in Lines.Where(l => before.TryGetValue(l.Id, out VoucherBillingLine? old) && old != l))
        {
            VoucherBillingLine old = before[line.Id];
            AddToSummary(old, -1, -old.Amount);
            AddToSummary(line, 1, line.Amount);
        }
    }

    private void AddToSummary(VoucherBillingLine line, int learners, Centavos amount)
    {
        int row = Summary.FindIndex(s => s.BillingId == line.BillingId && s.GradeLevel == line.GradeLevel);
        if (row < 0)
        {
            Summary.Add(new BillingSummaryLine(line.BillingId, line.ProgrammeId, line.GradeLevel, learners, amount));
            return;
        }

        Summary[row] = Summary[row] with { Learners = Summary[row].Learners + learners, Total = Summary[row].Total + amount };
    }

    public GradeLevel GradeOf(string learnerId) => Enrolments.Single(e => e.LearnerId == learnerId && e.SchoolYear == Year).GradeLevel;

    public Learner Learner(string id) => Learners.Single(l => l.Id == id);

    public VoucherBillingLine Line(string learnerId) => Lines.First(l => l.LearnerId == learnerId && l.Status != BillingLineStatus.Cancelled);

    public static void Edit<T>(List<T> list, Func<T, bool> which, Func<T, T> change)
    {
        int changed = 0;
        for (int i = 0; i < list.Count; i++)
        {
            if (which(list[i]))
            {
                list[i] = change(list[i]);
                changed++;
            }
        }

        if (changed == 0)
        {
            throw new InvalidOperationException("The test meant to change something and changed nothing.");
        }
    }

    public static void Remove<T>(List<T> list, Predicate<T> which)
    {
        if (list.RemoveAll(which) == 0)
        {
            throw new InvalidOperationException("The test meant to remove something and removed nothing.");
        }
    }

    public void EditEnrolment(string learnerId, Func<Enrolment, Enrolment> change) =>
        Edit(Enrolments, e => e.LearnerId == learnerId && e.SchoolYear == Year, change);

    public void EditLines(string learnerId, Func<VoucherBillingLine, VoucherBillingLine> change) =>
        Edit(Lines, l => l.LearnerId == learnerId && l.Status != BillingLineStatus.Cancelled, change);

    /// <summary>How a void reaches the check: the credit stays and a second record takes it back.</summary>
    public void ReverseCredit(string learnerId) =>
        Credits.AddRange([.. Credits.Where(c => c.LearnerId == learnerId).Select(c => c with { Id = c.Id + "-void", Amount = -c.Amount })]);

    /// <summary>The programme paid every line of the learner, on the lines and on the account.</summary>
    public void Pay(string learnerId)
    {
        Payments.RemoveAll(p => p.LearnerId == learnerId);
        EditLines(learnerId, l => l with { Status = BillingLineStatus.Paid, ReceivedAmount = l.Amount, ReceivedOn = PaidOn });
        Payments.AddRange([.. Lines
            .Where(l => l.LearnerId == learnerId && l.Status == BillingLineStatus.Paid)
            .Select(l => new SubsidyPayment("payment-" + l.Id, learnerId, l.ProgrammeId, Year, l.Amount, PaidOn))]);
    }

    public void EditPayments(string learnerId, Func<SubsidyPayment, SubsidyPayment> change) => Edit(Payments, p => p.LearnerId == learnerId, change);

    /// <summary>Puts what a finding names back as it was before the mistake, and takes away what the mistake added.</summary>
    public void PutRight(TestSchool clean, VoucherFinding finding)
    {
        HashSet<string> ids = [.. finding.Records.Select(r => r.Id)];
        Restore(Learners, clean.Learners, l => l.Id, ids);
        Restore(Enrolments, clean.Enrolments, e => e.LearnerId, ids);
        Restore(Grants, clean.Grants, g => g.LearnerId, ids);
        Restore(Attendance, clean.Attendance, a => a.LearnerId, ids);
        Restore(Charges, clean.Charges, c => c.LearnerId, ids);
        Restore(Credits, clean.Credits, c => c.LearnerId, ids);
        Restore(Payments, clean.Payments, p => p.LearnerId, ids);
        Restore(Documents, clean.Documents, d => d.LearnerId, ids);
        Restore(Transfers, clean.Transfers, t => t.LearnerId, ids);
        Restore(Bills, clean.Bills, b => b.BillingId, ids);
        Restore(Lines, clean.Lines, l => finding.Code == VoucherCodes.NotBilled || finding.Code == VoucherCodes.MoneyWithoutClaim ? l.LearnerId : l.Id, ids);
        Summarise();
    }

    private static void Restore<T>(List<T> now, List<T> before, Func<T, string> key, HashSet<string> ids)
    {
        now.RemoveAll(x => ids.Contains(key(x)));
        now.AddRange(before.Where(x => ids.Contains(key(x))));
    }

    public void EditProgramme(string id, Func<VoucherProgramme, VoucherProgramme> change) => Edit(Programmes, p => p.Id == id, change);

    public static Centavos AmountFor(string programme, GradeLevel grade) => programme switch
    {
        Esc => Centavos.FromPesos(9_000m + (grade.Value * 100)),
        Senior => Centavos.FromPesos(17_500.50m),
        _ => Centavos.FromPesos(8_000m),
    };

    public static string ProgrammeFor(GradeLevel grade) => grade.Value switch
    {
        >= 11 => Senior,
        >= 7 => Esc,
        _ => Elementary,
    };

    /// <summary>Stand-ins for confirmed values, invented for the tests. They say nothing about the real programmes.</summary>
    private static IEnumerable<VoucherProgramme> ConfirmedProgrammes()
    {
        RuleSource source = new("Invented order for tests", "1", new DateOnly(2027, 1, 1), RuleStatus.OfficialText);
        foreach (VoucherProgramme programme in VoucherProgrammeTable.For2027())
        {
            yield return programme with
            {
                Grades = PolicyValue<IReadOnlyList<GradeLevel>>.Known(programme.Grades.Value, source),
                CutOffs = PolicyValue<IReadOnlyList<BillingCutOff>>.Known([new BillingCutOff(null, CutOff)], source),
                PublishedAmounts = PolicyValue<IReadOnlyList<PublishedAmount>>.Known(
                    [
                        .. programme.Grades.Value.Select(g => new PublishedAmount(g, AmountFor(programme.Id, g), "region A")),
                        .. programme.Grades.Value.Select(g => new PublishedAmount(g, Centavos.FromPesos(20_000m), "region B")),
                    ],
                    source),
                InstalmentsPerYear = PolicyValue<int>.Known(programme.Id == Senior ? 2 : 1, source),
                RequiredDocuments = PolicyValue<IReadOnlyList<RequiredDocument>>.Known(programme.RequiredDocuments.Value, source),
                MayNotCombineWith = PolicyValue<IReadOnlyList<string>>.Known(programme.MayNotCombineWith.Value, source),
                RepeaterMayContinue = PolicyValue<bool>.Known(false, source),
                TransfereeMayContinue = PolicyValue<bool>.Known(true, source),
                LrnRequired = PolicyValue<bool>.Known(true, source),
                UsesSlots = PolicyValue<bool>.Known(programme.Id == Esc, source),
                Ceiling = PolicyValue<SubsidyCeiling>.Known(SubsidyCeiling.TuitionOnly, source),
            };
        }
    }

    private void AddLearner(int i)
    {
        string id = $"learner-{i:000}";
        GradeLevel grade = new(i % 13);
        DateOnly birth = new DateOnly(2022 - grade.Value, 1, 15).AddDays(i);
        Learners.Add(new Learner(id, $"9999{i * 7919 % 100_000_000:00000000}", "Halimbawa" + Letters(i), "Subok" + Letters(i * 31), "Kunwari", null, i % 2 == 0 ? Sex.Male : Sex.Female, birth));
        Enrol(id, grade);
        Attend(id, seed: i);
        bool hasGrant = i % 3 != 0;
        Centavos subsidy = hasGrant ? AmountFor(ProgrammeFor(grade), grade) : Centavos.Zero;
        Centavos tuition = Centavos.FromPesos(28_000m);
        Centavos fees = Centavos.FromPesos(4_500.25m);
        Centavos discount = i % 5 == 0 ? Centavos.FromPesos(1_000m) : Centavos.Zero;
        Centavos owed = tuition + fees - discount - subsidy;
        Charges.Add(new LearnerCharges(id, Year, tuition, fees, discount, i % 4 == 0 ? new Centavos(owed.Value / 2) : owed));
        if (hasGrant)
        {
            AddGrant(id, ProgrammeFor(grade), grade, subsidy);
        }
    }

    public void Enrol(string id, GradeLevel grade)
    {
        Enrolments.Add(new Enrolment($"enrolment-{id}", id, Year, grade, $"section-{grade.Value}", EnrolmentStatus.Enrolled, new DateOnly(2027, 5, 20), null));
        if (grade.Value > 0)
        {
            Enrolments.Add(new Enrolment($"enrolment-2026-{id}", id, LastYear, new GradeLevel(grade.Value - 1), null, EnrolmentStatus.Completed, new DateOnly(2026, 5, 20), null));
        }
    }

    public void Attend(string id, int seed)
    {
        foreach ((DateOnly month, int schoolDays) in Months)
        {
            Attendance.Add(new MonthlyAttendance(id, Year, month, schoolDays, schoolDays - ((seed + month.Month) % 6)));
        }
    }

    public void AddGrant(string id, string programme, GradeLevel grade, Centavos amount, bool withLedgerAndPapers = true)
    {
        string certificate = $"CERT-{programme}-{id}";
        Grants.Add(new VoucherGrant($"grant-{programme}-{id}", id, programme, Year, certificate, amount, GrantStatus.Active));
        VoucherBillingLine line = new($"line-{programme}-{id}", $"bill-{programme}", programme, id, Year, Learner(id).Lrn, certificate, grade, amount, BillingLineStatus.Sent);
        if (programme == Senior)
        {
            Centavos half = new(amount.Value / 2);
            Lines.Add(line with { Id = line.Id + "-1", BillingId = line.BillingId + "-1", Amount = half, Instalment = 1, Status = BillingLineStatus.Paid, ReceivedAmount = half, ReceivedOn = PaidOn });
            Lines.Add(line with { Id = line.Id + "-2", BillingId = line.BillingId + "-2", Amount = amount - half, Instalment = 2, Status = BillingLineStatus.Draft });
        }
        else
        {
            Lines.Add(line);
        }

        if (withLedgerAndPapers)
        {
            Credits.Add(new SubsidyCredit($"credit-{programme}-{id}", id, programme, Year, amount));
            if (programme == Senior)
            {
                Payments.Add(new SubsidyPayment($"payment-{programme}-{id}", id, programme, Year, new Centavos(amount.Value / 2), PaidOn));
            }

            FilePapers(id);
        }
    }

    public void FilePapers(string id)
    {
        Documents.Add(new DocumentOnFile(id, "proof-of-citizenship", null, new DateOnly(2026, 6, 1)));
        Documents.Add(new DocumentOnFile(id, "Proof-of-Income-Class", LastYear));
        Documents.Add(new DocumentOnFile(id, "previous-report-card", Year, FirstDay));
        Documents.Add(new DocumentOnFile(id, "signed-grant-form", Year, PapersCompleteOn));
    }

    private void AddOrdinaryOddities()
    {
        string[] esc = Take(Esc, 8);
        string[] senior = Take(Senior, 2);
        string[] elementary = Take(Elementary, 4);
        string[] others = [.. PlainWithoutGrant().Take(5)];
        foreach (string id in others)
        {
            MarkSpecial(id);
        }

        NamesakesAndTwins(esc, elementary);
        PeopleWhoCameAndWent(esc, others);

        // Absent the whole of July, then back.
        Edit(Attendance, a => a.LearnerId == esc[6] && a.Month.Month == 7, a => a with { DaysPresent = 0 });

        // A line cancelled and replaced, a credit posted in two parts, an LRN typed with hyphens.
        Lines.Add(Line(esc[7]) with { Id = "line-cancelled", Status = BillingLineStatus.Cancelled });
        SubsidyCredit whole = Credits.Single(c => c.LearnerId == senior[0]);
        Credits.Remove(whole);
        Credits.Add(whole with { Id = "credit-part-1", Amount = Centavos.FromPesos(7_000m) });
        Credits.Add(whole with { Id = "credit-part-2", Amount = whole.Amount - Centavos.FromPesos(7_000m) });
        EditLines(senior[1], l => l with { Lrn = l.Lrn!.Insert(4, "-").Insert(9, " ") });

        // A repeater, a kindergartner without an LRN yet, and someone who only applied. None is billed.
        Edit(Enrolments, e => e.LearnerId == others[1] && e.SchoolYear == LastYear, e => e with { GradeLevel = GradeOf(others[1]) });
        Edit(Learners, l => l.Id == others[0], l => l with { Lrn = null });
        Learners.Add(new Learner("learner-applicant", null, "Aplikante", "Subok", null, null, Sex.Female, new DateOnly(2015, 2, 2)));
        Enrolments.Add(new Enrolment("enrolment-applicant", "learner-applicant", Year, new GradeLevel(7), null, EnrolmentStatus.Applied, null, null));
    }

    private void NamesakesAndTwins(string[] esc, string[] elementary)
    {
        // Same name, another birth date. Then twins. Then the same name and birth date with another middle name.
        Learner first = Learner(esc[0]);
        Edit(Learners, l => l.Id == esc[1], l => l with { LastName = first.LastName, FirstName = first.FirstName });
        Learner twin = Learner(elementary[0]);
        Edit(Learners, l => l.Id == elementary[1], l => l with { LastName = twin.LastName, BirthDate = twin.BirthDate, FirstName = "Kambal" });
        Learner other = Learner(elementary[2]);
        Edit(Learners, l => l.Id == elementary[3], l => l with { LastName = other.LastName, FirstName = other.FirstName, BirthDate = other.BirthDate, Sex = other.Sex, MiddleName = "Iba" });
    }

    private void PeopleWhoCameAndWent(string[] esc, string[] others)
    {
        // Left after the cut-off, and the grant ended with it. The bill stands.
        DateOnly left = new(2027, 10, 15);
        EditEnrolment(esc[2], e => e with { Status = EnrolmentStatus.TransferredOut, LeftOn = left });
        Edit(Grants, g => g.LearnerId == esc[2], g => g with { Status = GrantStatus.Ended, EndedOn = left });

        // Left before the cut-off with a grant nobody closed. Rightly not billed.
        EditEnrolment(esc[3], e => e with { Status = EnrolmentStatus.Dropped, LeftOn = new DateOnly(2027, 8, 2) });
        Remove(Lines, l => l.LearnerId == esc[3]);
        Remove(Credits, c => c.LearnerId == esc[3]);

        // Came from other schools: one holding a grant that was not billed there, one that held none.
        Transfers.Add(new TransferRecord("transfer-1", esc[4], "school-b", LastYear, new GradeLevel(GradeOf(esc[4]).Value - 1), Esc, true));
        Transfers.Add(new TransferRecord("transfer-2", esc[5], "school-b", LastYear, new GradeLevel(GradeOf(esc[5]).Value - 1), null, null));

        // Enrolled after the cut-off, no grant.
        EditEnrolment(others[2], e => e with { EnrolledOn = new DateOnly(2027, 10, 4) });
        Remove(Attendance, a => a.LearnerId == others[2] && a.Month.Month < 10);
    }

    private string[] Take(string programme, int count)
    {
        string[] taken = [.. PlainBilled(programme).Take(count)];
        foreach (string id in taken)
        {
            MarkSpecial(id);
        }

        return taken;
    }

    public void AllotSlotsExactly() =>
        Slots.AddRange(Lines
            .Where(l => l.ProgrammeId == Esc && l.Status != BillingLineStatus.Cancelled)
            .GroupBy(l => l.GradeLevel)
            .Select(g => new SlotAllotment(Esc, Year, g.Key, g.Select(l => l.LearnerId).Distinct().Count())));

    public static string Letters(int n)
    {
        string text = string.Empty;
        do
        {
            text += (char)('a' + (n % 26));
            n /= 26;
        }
        while (n > 0);
        return text;
    }
}
