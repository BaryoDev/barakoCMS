using PhSchool.Rules.Model;
using PhSchool.Rules.Vouchers;

namespace PhSchool.Rules.Tests.Vouchers;

/// <summary>
/// A made-up school with no mistake in it, different for each seed. It holds what an honest school year holds: people
/// who came late, left, came back, moved in or were cancelled after the cut-off, twins, many born on one day, papers
/// waived or still to come, bills in every state, a bill the programme has paid a part of, two children of one name whom
/// somebody compared, and money posted in one piece or in parts.
/// </summary>
internal sealed class RandomSchool
{
    private static readonly string[] FirstNames = ["Bituin", "Tala", "Alon", "Ligaya", "Sinag", "Hiraya", "Marikit", "Bagwis", "Dakila", "Lakan", "Mayumi", "Amihan"];
    private static readonly string[] SecondNames = ["Kidlat", "Luntian", "Perlas", "Tadhana", "Diwata"];
    private static readonly string[] MiddleNames = ["Kunwari", "Gawa", "Likha", "Hulma", "Sulat", "Guhit", "Hinuha"];
    private static readonly string[] Starts = ["Hali", "Suba", "Lara", "Mula", "Tuka", "Baga", "Kata", "Dula", "Pina", "Guni"];
    private static readonly string[] Ends = ["mbawa", "ngkod", "wanan", "yugan", "lipon", "sariw", "tungko", "dakip", "rohan", "bulos"];

    private static readonly string[] BillIds = ["bill-esc", "bill-elementary-voucher", "bill-shs-voucher-1", "bill-shs-voucher-2"];
    private static readonly BillState[] AnyState = [BillState.Draft, BillState.Sent, BillState.Paid];

    private readonly Random _random;
    private readonly TestSchool _school = new();
    private readonly Dictionary<string, BillState> _bills = [];
    private readonly HashSet<DateOnly> _birthdays = [];
    private int _made;
    private bool _holdsUnfinished;

    private enum BillState
    {
        Draft,
        Sent,
        Paid,
    }

    private RandomSchool(int seed) => _random = new Random(seed);

    /// <summary>A school to put a mistake in. Its bills are as far along as the mistakes expect: two sent, one paid, one a draft.</summary>
    public static TestSchool MakeForAMistake(int seed)
    {
        RandomSchool made = new(seed);
        return made.Fill(140, [BillState.Sent, BillState.Sent, BillState.Paid, BillState.Draft], freeSlots: 0);
    }

    public static TestSchool Make(int seed)
    {
        RandomSchool made = new(seed);
        BillState senior = made.Any(AnyState);
        BillState[] states = [made.Any(AnyState), made.Any(AnyState), senior, made.Any([.. AnyState.Where(s => s <= senior)])];
        return made.Fill(made._random.Next(40, 160), states, freeSlots: 20, holdsUnfinished: true);
    }

    private TestSchool Fill(int learners, BillState[] states, int freeSlots, bool holdsUnfinished = false)
    {
        _holdsUnfinished = holdsUnfinished;
        _school.AsOf = new DateOnly(2027, 11, 15).AddDays(_random.Next(120));
        MakeBills(states);
        while (_school.Learners.Count < learners)
        {
            AddFamily();
        }

        if (_holdsUnfinished && Chance(40))
        {
            PayAPart(Any(BillIds));
        }

        MoveMoneyOfACancelledLine();
        _school.Summarise();
        AllotSlots(freeSlots);
        return _school;
    }

    private bool Chance(int percent) => _random.Next(100) < percent;

    private T Any<T>(IReadOnlyList<T> of) => of[_random.Next(of.Count)];

    private void MakeBills(BillState[] states)
    {
        foreach ((string bill, BillState state) in BillIds.Zip(states))
        {
            _bills[bill] = state;
            DateOnly billed = TestSchool.CutOff.AddDays(_random.Next(1, 10));
            DateOnly complete = billed.AddDays(_random.Next(-2, 6));
            DateOnly paid = complete.AddDays(_random.Next(6, 30));
            _school.Bills.Add(new BillingReceivable(
                bill, bill.Contains("shs") ? TestSchool.Senior : bill["bill-".Length..], state == BillState.Draft && Chance(50) ? null : complete,
                state == BillState.Paid ? paid : null, state == BillState.Draft && Chance(50) ? null : billed));
        }
    }

    /// <summary>One child, or twins, or a child with another born on the same day.</summary>
    private void AddFamily()
    {
        Learner first = NewLearner();
        AddLearner(first);
        if (Chance(6))
        {
            string twin = Any([.. FirstNames.Where(n => !first.FirstName.Contains(n))]);
            AddLearner(NewLearner() with { LastName = first.LastName, MiddleName = first.MiddleName, BirthDate = first.BirthDate, FirstName = twin, Sex = first.Sex });
        }
        else if (Chance(10))
        {
            string other = Any([.. MiddleNames.Where(n => n[0] != first.MiddleName![0])]);
            AddLearner(NewLearner() with { BirthDate = first.BirthDate, FirstName = first.FirstName, MiddleName = other, Sex = first.Sex });
        }
        else if (_holdsUnfinished && Chance(3))
        {
            Learner cousin = NewLearner() with { LastName = first.LastName, MiddleName = null, NameExtension = first.NameExtension, BirthDate = first.BirthDate, FirstName = first.FirstName, Sex = first.Sex };
            AddLearner(cousin);
            _school.CheckedPairs.Add(new TwoChildren(cousin.Id, first.Id, TestSchool.FirstDay));
        }
    }

    /// <summary>The programme paid the same share for every learner of one bill, and the rest is still to come.</summary>
    private void PayAPart(string bill)
    {
        int share = _random.Next(20, 90);
        DateOnly on = _school.Bills.Single(b => b.BillingId == bill).BilledOn is { } billed ? billed.AddDays(12) : TestSchool.CutOff.AddDays(20);
        bool isOnAccounts = _school.Payments.Count > 0 || Chance(50);
        foreach (VoucherBillingLine line in _school.Lines.Where(l => l.BillingId == bill && l.Status == BillingLineStatus.Sent).ToList())
        {
            Centavos part = new(line.Amount.Value * share / 100);
            _school.Lines[_school.Lines.IndexOf(line)] = line with { ReceivedAmount = part, ReceivedOn = on };
            if (isOnAccounts)
            {
                _school.Payments.Add(new SubsidyPayment("part-" + line.Id, line.LearnerId, line.ProgrammeId, TestSchool.Year, part, on));
            }
        }
    }

    private Learner NewLearner()
    {
        _made++;
        string firstName = Any(FirstNames) + (Chance(30) ? " " + Any(SecondNames) : string.Empty);
        string lastName = Any(Starts) + Any(Ends) + (Chance(20) ? " " + Any(Starts) + Any(Ends) : string.Empty);
        GradeLevel grade = new(_random.Next(13));
        DateOnly born = new DateOnly(2022 - grade.Value, 1, 1).AddDays(_made * 3 % 360);
        while (!_birthdays.Add(born))
        {
            // The pool of names is small, so two families share a birthday only where this class says so.
            born = born.AddDays(1);
        }

        return new Learner(
            $"learner-{_made:000}", $"9999{((_made * 7919) + _random.Next(7919)) % 100_000_000:00000000}", lastName, firstName,
            Any(MiddleNames), Chance(4) ? "Jr." : null, Chance(50) ? Sex.Male : Sex.Female, born);
    }

    private void AddLearner(Learner learner)
    {
        _school.Learners.Add(learner);
        string id = learner.Id;
        GradeLevel grade = new(2022 - learner.BirthDate.Year);
        _school.Enrol(id, grade);
        _school.Attend(id, _random.Next(6));
        if (Chance(30))
        {
            AddCharges(id, Centavos.Zero);
            Unbilled(id, grade);
            return;
        }

        string programme = TestSchool.ProgrammeFor(grade);
        Centavos amount = TestSchool.AmountFor(programme, grade);
        AddCharges(id, amount);
        AddClaim(learner, programme, grade, amount);
        FilePapers(id);
        Billed(id, programme, grade);
    }

    private void AddCharges(string id, Centavos subsidy)
    {
        Centavos tuition = Centavos.FromPesos(_random.Next(25_000, 60_000)) + new Centavos(_random.Next(100));
        Centavos fees = new(_random.Next(900_000));
        Centavos discount = Chance(30) ? Centavos.FromPesos(_random.Next(5_000)) : Centavos.Zero;
        long owed = (tuition + fees - discount - subsidy).Value;
        _school.Charges.Add(new LearnerCharges(id, TestSchool.Year, tuition, fees, discount, new Centavos(Chance(30) ? owed : _random.NextInt64(owed))));
    }

    private void AddClaim(Learner learner, string programme, GradeLevel grade, Centavos amount)
    {
        string id = learner.Id;
        string certificate = $"CERT-{programme}-{id}";
        DateOnly? awarded = Chance(50) ? TestSchool.FirstDay.AddDays(_random.Next(150)) : null;
        _school.Grants.Add(new VoucherGrant($"grant-{programme}-{id}", id, programme, TestSchool.Year, certificate, amount, GrantStatus.Active, null, awarded));
        VoucherBillingLine whole = new($"line-{programme}-{id}", $"bill-{programme}", programme, id, TestSchool.Year, learner.Lrn, certificate, grade, amount, BillingLineStatus.Draft);
        Centavos half = new(amount.Value / 2);
        List<VoucherBillingLine> lines = programme == TestSchool.Senior
            ?
            [
                whole with { Id = whole.Id + "-1", BillingId = whole.BillingId + "-1", Amount = half, Instalment = 1 },
                whole with { Id = whole.Id + "-2", BillingId = whole.BillingId + "-2", Amount = amount - half, Instalment = 2 },
            ]
            : [whole];
        lines.ForEach(AddLine);
        bool allDraft = lines.All(l => _bills[l.BillingId] == BillState.Draft);
        if (!allDraft || Chance(70))
        {
            PostCredit(id, programme, amount);
        }
    }

    private void AddLine(VoucherBillingLine line)
    {
        BillState state = _bills[line.BillingId];
        if (state != BillState.Paid)
        {
            _school.Lines.Add(line with { Status = state == BillState.Draft ? BillingLineStatus.Draft : BillingLineStatus.Sent });
            return;
        }

        DateOnly on = _school.Bills.Single(b => b.BillingId == line.BillingId).PaidOn!.Value;
        _school.Lines.Add(line with { Status = BillingLineStatus.Paid, ReceivedAmount = line.Amount, ReceivedOn = on });
        PostPayment("payment-" + line.Id, line, on);
    }

    private void PostPayment(string id, VoucherBillingLine line, DateOnly on)
    {
        SubsidyPayment payment = new(id, line.LearnerId, line.ProgrammeId, TestSchool.Year, line.Amount, on);
        if (Chance(10))
        {
            Centavos part = new(line.Amount.Value / 3);
            _school.Payments.Add(payment with { Id = id + "-a", Amount = part });
            _school.Payments.Add(payment with { Id = id + "-b", Amount = line.Amount - part, ReceivedOn = on.AddDays(2) });
            return;
        }

        if (Chance(5))
        {
            _school.Payments.Add(payment with { Id = id + "-wrong" });
            _school.Payments.Add(payment with { Id = id + "-wrong-void", Amount = -line.Amount });
        }

        _school.Payments.Add(payment);
    }

    private void PostCredit(string id, string programme, Centavos amount)
    {
        SubsidyCredit credit = new($"credit-{programme}-{id}", id, programme, TestSchool.Year, amount);
        if (Chance(10))
        {
            _school.MarkSpecial(id);
            Centavos part = new(amount.Value / 4);
            _school.Credits.Add(credit with { Id = credit.Id + "-a", Amount = part });
            _school.Credits.Add(credit with { Id = credit.Id + "-b", Amount = amount - part });
            return;
        }

        if (Chance(5))
        {
            _school.MarkSpecial(id);
            _school.Credits.Add(credit with { Id = credit.Id + "-wrong" });
            _school.Credits.Add(credit with { Id = credit.Id + "-wrong-void", Amount = -amount });
        }

        _school.Credits.Add(credit);
    }

    /// <summary>A waived paper is not held. It is one the programmes do not ask for.</summary>
    private void FilePapers(string id)
    {
        DateOnly? Day(int most) => Chance(15) ? null : TestSchool.FirstDay.AddDays(_random.Next(most));
        _school.Documents.Add(new DocumentOnFile(id, "proof-of-citizenship", null, Day(60)));
        _school.Documents.Add(new DocumentOnFile(id, "Proof-of-Income-Class", null, Day(60)));
        _school.Documents.Add(new DocumentOnFile(id, "previous-report-card", TestSchool.Year, Day(100)));
        _school.Documents.Add(new DocumentOnFile(id, "signed-grant-form", TestSchool.Year, Day(100)));
        if (Chance(80))
        {
            _school.Documents.Add(new DocumentOnFile(id, "good-moral-certificate", TestSchool.Year, Day(150)));
        }
    }

    private void Billed(string id, string programme, GradeLevel grade)
    {
        if (_holdsUnfinished && Chance(4))
        {
            // Not billed yet, because a paper is still to come.
            _school.MarkSpecial(id);
            TakeOffTheBill(id);
            TestSchool.Remove(_school.Documents, d => d.LearnerId == id && d.Kind == "signed-grant-form");
            return;
        }

        int turn = _random.Next(100);
        DateOnly late = TestSchool.CutOff.AddDays(_random.Next(0, 25));
        DateOnly early = TestSchool.CutOff.AddDays(-_random.Next(5, 60));
        if (turn >= 34)
        {
            return;
        }

        _school.MarkSpecial(id);
        switch (turn)
        {
            case < 5:
                Leave(id, Any([EnrolmentStatus.TransferredOut, EnrolmentStatus.Dropped]), late, endGrant: Chance(70));
                break;
            case < 10:
                Leave(id, EnrolmentStatus.Cancelled, late, endGrant: Chance(70));
                break;
            case < 15:
                TakeOffTheBill(id);
                Leave(id, Any([EnrolmentStatus.TransferredOut, EnrolmentStatus.Dropped, EnrolmentStatus.Cancelled]), early, endGrant: true);
                break;
            case < 19:
                Leave(id, EnrolmentStatus.TransferredOut, new DateOnly(2027, 7, 9), endGrant: false);
                ComeBack(id, grade, new DateOnly(2027, 8, 2));
                break;
            case < 22:
                TakeOffTheBill(id);
                Leave(id, EnrolmentStatus.Dropped, early, endGrant: false);
                ComeBack(id, grade, TestSchool.CutOff.AddDays(4));
                break;
            case < 25 when grade.Value > 0:
                _school.Transfers.Add(new TransferRecord("transfer-" + id, id, "school-b", TestSchool.LastYear, new GradeLevel(grade.Value - 1), Chance(50) ? programme : null, Chance(50)));
                break;
            case < 28:
                _school.Transfers.Add(new TransferRecord("transfer-" + id, id, "school-b", TestSchool.Year, grade, programme, false));
                break;
            case < 31:
                // Entered by mistake with an earlier day, cancelled, and entered again. The bill rests on the second one.
                _school.Enrolments.Add(_school.Enrolments.Single(e => e.Id == "enrolment-" + id) with
                {
                    Id = "mistake-" + id, GradeLevel = new GradeLevel((grade.Value + 1) % 13), Status = EnrolmentStatus.Cancelled, LeftOn = new DateOnly(2027, 5, 21),
                });
                break;
            default:
                _school.Enrolments.Add(new Enrolment("application-" + id, id, TestSchool.Year, grade, null, EnrolmentStatus.Cancelled, null, null));
                break;
        }
    }

    private void Unbilled(string id, GradeLevel grade)
    {
        if (Chance(80))
        {
            return;
        }

        _school.MarkSpecial(id);
        DateOnly late = TestSchool.CutOff.AddDays(_random.Next(1, 20));
        _school.EditEnrolment(id, e => e with { EnrolledOn = late });
        TestSchool.Remove(_school.Attendance, a => a.LearnerId == id && a.Month < late);
        if (Chance(50))
        {
            string programme = TestSchool.ProgrammeFor(grade);
            _school.Grants.Add(new VoucherGrant("grant-late-" + id, id, programme, TestSchool.Year, "CERT-LATE-" + id, TestSchool.AmountFor(programme, grade), GrantStatus.Pending));
        }
    }

    private void Leave(string id, EnrolmentStatus how, DateOnly on, bool endGrant)
    {
        _school.EditEnrolment(id, e => e with { Status = how, LeftOn = on });
        _school.Attendance.RemoveAll(a => a.LearnerId == id && a.Month > on);
        if (endGrant)
        {
            TestSchool.Edit(_school.Grants, g => g.LearnerId == id, g => g with { Status = GrantStatus.Ended, EndedOn = on });
        }
    }

    private void ComeBack(string id, GradeLevel grade, DateOnly on)
    {
        _school.Enrolments.Add(new Enrolment("back-" + id, id, TestSchool.Year, grade, $"section-{grade.Value}", EnrolmentStatus.Enrolled, on, null));
        _school.Attendance.RemoveAll(a => a.LearnerId == id);
        _school.Attend(id, 1);
        _school.Attendance.RemoveAll(a => a.LearnerId == id && a.Month.Month == 8 && on.Month > 8);
    }

    private void TakeOffTheBill(string id)
    {
        _school.Lines.RemoveAll(l => l.LearnerId == id);
        _school.Credits.RemoveAll(c => c.LearnerId == id);
        _school.Payments.RemoveAll(p => p.LearnerId == id);
        TestSchool.Edit(_school.Charges, c => c.LearnerId == id, c => c with { FamilyPaid = Centavos.Zero });
    }

    /// <summary>A slot for each learner who is billed or still holds a grant, and now and then one that is free.</summary>
    private void AllotSlots(int freeSlots)
    {
        HashSet<string> holders =
        [
            .. _school.Lines.Where(l => l.ProgrammeId == TestSchool.Esc && l.Status != BillingLineStatus.Cancelled).Select(l => l.LearnerId),
            .. _school.Grants.Where(g => g.ProgrammeId == TestSchool.Esc && g.Status == GrantStatus.Active).Select(g => g.LearnerId),
        ];
        _school.Slots.AddRange(holders
            .GroupBy(id => _school.Enrolments.Single(e => e.Id == "enrolment-" + id).GradeLevel)
            .Select(g => new SlotAllotment(TestSchool.Esc, TestSchool.Year, g.Key, g.Count() + (Chance(freeSlots) ? 1 : 0))));
    }

    /// <summary>A line with a typing mistake is cancelled and billed again, and the one payment stands on the new line.</summary>
    private void MoveMoneyOfACancelledLine()
    {
        foreach (VoucherBillingLine line in _school.Lines.Where(_ => Chance(4)).ToList())
        {
            _school.MarkSpecial(line.LearnerId);
            _school.Lines.Add(line with { Id = line.Id + "-cancelled", Status = BillingLineStatus.Cancelled, CertificateNumber = "CERT-TYPED-WRONG" });
        }
    }
}
