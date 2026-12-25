using PhSchool.Rules.Model;
using PhSchool.Rules.Vouchers;

namespace PhSchool.Rules.Tests.Vouchers;

/// <summary>
/// One correct school year, different for each seed, that can be read on any day of it. The senior high voucher has a
/// cut-off for each half and ESC has one, and a record is there only from the day the school would have made it.
/// </summary>
internal sealed class RandomYear
{
    public static readonly string[] Kinds =
        ["plain", "rest on a new bill", "raised", "newcomer", "left early", "left between", "left late", "paid and sent back", "twins", "two grades up", "came in July"];

    private const string EscBill = "bill-esc";
    private const string RestBill = "bill-esc-rest";
    private const string RaisedBill = "bill-shs-voucher-raised";
    private static readonly DateOnly Start = new(2027, 5, 20);
    private static readonly DateOnly Never = new(2029, 1, 1);

    private static readonly (DateOnly Month, int Days)[] Months =
    [
        (new(2027, 6, 1), 12), (new(2027, 7, 1), 22), (new(2027, 8, 1), 21), (new(2027, 9, 1), 22), (new(2027, 10, 1), 20),
        (new(2027, 11, 1), 20), (new(2027, 12, 1), 12), (new(2028, 1, 1), 20), (new(2028, 2, 1), 19), (new(2028, 3, 1), 20),
    ];

    private readonly Random _random;
    private readonly DateOnly _today;
    private readonly TestSchool _school = new();
    private readonly Dictionary<string, (DateOnly Billed, DateOnly Paid)> _bills = [];

    private RandomYear(int seed, DateOnly today)
    {
        _random = new Random(seed);
        _today = today;
        _school.AsOf = today;
        _school.EditProgramme(TestSchool.Senior, p => p with
        {
            CutOffs = PolicyValue<IReadOnlyList<BillingCutOff>>.Known([new(1, TwoCutOffSchool.First), new(2, TwoCutOffSchool.Second)], p.CutOffs.Source),
        });
    }

    public static (VoucherRecords Records, Dictionary<string, string> KindOf) Read(int seed, DateOnly today)
    {
        RandomYear year = new(seed, today);
        year.MakeBills();
        Dictionary<string, string> kindOf = [];
        for (int i = 0; i < 66; i++)
        {
            string kind = i < Kinds.Length * 3 ? Kinds[i % Kinds.Length] : Kinds[0];
            kindOf[$"learner-{i:000}"] = kind;
            year.AddLearner(i, kind);
        }

        TestSchool.Edit(year._school.Documents, d => d.ReceivedOn == TestSchool.PapersCompleteOn, d => d with { ReceivedOn = Start });
        year._school.Bills.RemoveAll(b => year._school.Lines.All(l => l.BillingId != b.BillingId));
        year._school.Summarise();
        return (year._school.ToRecords() with { YearEndsOn = new DateOnly(2028, 4, 7) }, kindOf);
    }

    private bool IsHereBy(DateOnly day) => day <= _today;

    /// <summary>A bill goes out within the days there are to make one, and is a draft from the day after its cut-off.</summary>
    private void MakeBills()
    {
        AddBill(TwoCutOffSchool.FirstBill, TestSchool.Senior, TwoCutOffSchool.First);
        AddBill(EscBill, TestSchool.Esc, TestSchool.CutOff);
        AddBill(RestBill, TestSchool.Esc, _bills[EscBill].Billed.AddDays(20));
        AddBill(RaisedBill, TestSchool.Senior, new DateOnly(2027, 11, 3));
        AddBill(TwoCutOffSchool.SecondBill, TestSchool.Senior, TwoCutOffSchool.Second);
    }

    private void AddBill(string id, string programme, DateOnly after)
    {
        DateOnly billed = after.AddDays(_random.Next(2, 29));
        DateOnly paid = billed.AddDays(_random.Next(15, 70));
        _bills[id] = (billed, paid);
        if (IsHereBy(after.AddDays(1)))
        {
            _school.Bills.Add(new BillingReceivable(id, programme, IsHereBy(billed) ? billed : null, IsHereBy(paid) ? paid : null, IsHereBy(billed) ? billed : null));
        }
    }

    private void AddLearner(int i, string kind)
    {
        string id = $"learner-{i:000}";
        string programme = kind switch
        {
            "rest on a new bill" => TestSchool.Esc,
            "newcomer" or "left between" => TestSchool.Senior,
            _ => _random.Next(2) == 0 ? TestSchool.Esc : TestSchool.Senior,
        };
        GradeLevel grade = new(programme == TestSchool.Esc ? _random.Next(9, 11) : _random.Next(11, 13));
        DateOnly from = kind == "newcomer" ? new DateOnly(2027, 11, 8) : Start;
        DateOnly left = kind switch
        {
            "left early" or "paid and sent back" => new DateOnly(2027, 8, 10),
            "left between" => new DateOnly(2027, 10, 5).AddDays(_random.Next(100)),
            "left late" => new DateOnly(2028, 2, 3).AddDays(_random.Next(40)),
            _ => Never,
        };
        AddPeople(i, id, kind, grade);
        Enrol(id, kind, grade, from, left);
        Attend(id, kind == "came in July" ? new DateOnly(2027, 7, 1) : from, left);
        AddMoney(id, kind, programme, grade, from, left);
    }

    private void AddPeople(int i, string id, string kind, GradeLevel grade)
    {
        Sex sex = _random.Next(2) == 0 ? Sex.Male : Sex.Female;
        Learner learner = new(
            id, $"9999{i * 7919 % 100_000_000:00000000}", "Halimbawa" + TestSchool.Letters(i * 37), "Subok" + TestSchool.Letters(i * 311), "Kunwari", null, sex,
            new DateOnly(2022 - grade.Value, 1, 3).AddDays(i * 5));
        _school.Learners.Add(learner);
        if (kind == "twins")
        {
            _school.Learners.Add(learner with { Id = id + "-twin", Lrn = $"9999{(i * 7919) + 500:00000000}", FirstName = learner.FirstName + "a", Sex = sex == Sex.Male ? Sex.Female : Sex.Male });
            Enrol(id + "-twin", kind, grade, Start, Never);
            Attend(id + "-twin", Start, Never);
            AddMoney(id + "-twin", kind, TestSchool.ProgrammeFor(grade), grade, Start, Never);
        }
    }

    private void Enrol(string id, string kind, GradeLevel grade, DateOnly from, DateOnly left)
    {
        if (!IsHereBy(from))
        {
            return;
        }

        bool isGone = IsHereBy(left);
        _school.Enrolments.Add(new Enrolment($"enrolment-{id}", id, TestSchool.Year, grade, $"section-{grade.Value}", isGone ? EnrolmentStatus.TransferredOut : EnrolmentStatus.Enrolled, from, isGone ? left : null));
        _school.Enrolments.Add(new Enrolment($"enrolment-2026-{id}", id, TestSchool.LastYear, new GradeLevel(grade.Value - (kind == "two grades up" ? 2 : 1)), null, EnrolmentStatus.Completed, new DateOnly(2026, 5, 20), null));
    }

    private void Attend(string id, DateOnly from, DateOnly left)
    {
        foreach ((DateOnly month, int days) in Months)
        {
            int absent = _random.Next(4);
            if (IsHereBy(month.AddMonths(1)) && month.AddMonths(1) > from && month <= left)
            {
                _school.Attendance.Add(new MonthlyAttendance(id, TestSchool.Year, month, days, days - absent));
            }
        }
    }

    private void AddMoney(string id, string kind, string programme, GradeLevel grade, DateOnly from, DateOnly left)
    {
        Centavos full = TestSchool.AmountFor(programme, grade);
        Centavos half = new(full.Value / 2);
        Centavos raisedTo = Centavos.FromPesos(20_000m);
        DateOnly raisedOn = programme == TestSchool.Esc ? _bills[EscBill].Billed.AddDays(21) : new DateOnly(2027, 11, 4);
        bool isRaised = kind == "raised" && IsHereBy(raisedOn);
        Centavos amount = isRaised ? raisedTo : kind == "newcomer" ? full - half : full;
        _school.Charges.Add(new LearnerCharges(id, TestSchool.Year, Centavos.FromPesos(40_000m), Centavos.FromPesos(3_000m), Centavos.Zero, Centavos.FromPesos(_random.Next(8_000))));
        if (!IsHereBy(from))
        {
            _school.Charges.RemoveAt(_school.Charges.Count - 1);
            return;
        }

        bool isEnded = IsHereBy(left);
        _school.Grants.Add(new VoucherGrant($"grant-{id}", id, programme, TestSchool.Year, "CERT-" + id, amount, isEnded ? GrantStatus.Ended : GrantStatus.Active, isEnded ? left : null, from));
        _school.FilePapers(id);
        VoucherBillingLine line = new("line-" + id, EscBill, programme, id, TestSchool.Year, _school.Learner(id).Lrn, "CERT-" + id, grade, full, BillingLineStatus.Draft);
        List<VoucherBillingLine> lines = LinesOf(line, kind, full, half, left);
        if (isRaised)
        {
            lines.Add(line with { Id = line.Id + "-raised", BillingId = programme == TestSchool.Esc ? RestBill : RaisedBill, Amount = raisedTo - full, Instalment = programme == TestSchool.Esc ? null : 1 });
        }

        lines.ForEach(l => AddLine(l, kind == "paid and sent back"));
        PostCredit(id, programme, amount, left, isEnded && kind != "left late" ? lines.Where(l => kind != "paid and sent back").Aggregate(Centavos.Zero, (sum, l) => sum + l.Amount) : amount);
    }

    private static List<VoucherBillingLine> LinesOf(VoucherBillingLine line, string kind, Centavos full, Centavos half, DateOnly left)
    {
        if (line.ProgrammeId == TestSchool.Esc)
        {
            Centavos part = Centavos.FromPesos(5_000m);
            return kind switch
            {
                "left early" => [],
                "rest on a new bill" => [line with { Id = line.Id + "-part", Amount = part }, line with { Id = line.Id + "-rest", BillingId = RestBill, Amount = full - part }],
                _ => [line],
            };
        }

        VoucherBillingLine first = line with { Id = line.Id + "-1", BillingId = TwoCutOffSchool.FirstBill, Amount = half, Instalment = 1 };
        VoucherBillingLine second = line with { Id = line.Id + "-2", BillingId = TwoCutOffSchool.SecondBill, Amount = full - half, Instalment = 2 };
        return kind switch
        {
            "left early" => [],
            "newcomer" => [second],
            _ when left < TwoCutOffSchool.Second => [first],
            _ => [first, second],
        };
    }

    /// <summary>The rest of a grant is on a draft from the day the first part is billed, so nothing is ever asked for too little.</summary>
    private void AddLine(VoucherBillingLine line, bool isSentBack)
    {
        (DateOnly billed, DateOnly paid) = _bills[line.BillingId];
        DateOnly made = line.Id.EndsWith("-rest", StringComparison.Ordinal) ? TestSchool.CutOff.AddDays(1)
            : line.BillingId == TwoCutOffSchool.FirstBill ? TwoCutOffSchool.First.AddDays(1)
            : line.BillingId == TwoCutOffSchool.SecondBill ? TwoCutOffSchool.Second.AddDays(1)
            : line.BillingId == EscBill ? TestSchool.CutOff.AddDays(1)
            : billed < paid ? _bills[EscBill].Billed.AddDays(21) : billed;
        if (!IsHereBy(made))
        {
            return;
        }

        if (_school.Bills.All(b => b.BillingId != line.BillingId))
        {
            _school.Bills.Add(new BillingReceivable(line.BillingId, line.ProgrammeId, null, null));
        }

        bool isPaid = IsHereBy(paid);
        BillingLineStatus status = isSentBack ? BillingLineStatus.Cancelled : isPaid ? BillingLineStatus.Paid : IsHereBy(billed) ? BillingLineStatus.Sent : BillingLineStatus.Draft;
        _school.Lines.Add(line with { Status = status, ReceivedAmount = isPaid ? line.Amount : null, ReceivedOn = isPaid ? paid : null });
        if (isPaid)
        {
            SubsidyPayment came = new("payment-" + line.Id, line.LearnerId, line.ProgrammeId, TestSchool.Year, line.Amount, paid);
            _school.Payments.Add(came);
            if (isSentBack)
            {
                _school.Payments.Add(came with { Id = came.Id + "-back", Amount = -came.Amount });
            }
        }
    }

    /// <summary>The account gets the whole grant, and loses what will not be billed on the day the learner leaves.</summary>
    private void PostCredit(string id, string programme, Centavos amount, DateOnly left, Centavos kept)
    {
        _school.Credits.Add(new SubsidyCredit("credit-" + id, id, programme, TestSchool.Year, amount));
        if (IsHereBy(left) && kept != amount)
        {
            _school.Credits.Add(new SubsidyCredit("credit-back-" + id, id, programme, TestSchool.Year, kept - amount));
        }
    }
}
