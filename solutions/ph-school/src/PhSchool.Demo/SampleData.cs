using PhSchool.Rules;
using PhSchool.Rules.Enrolments;
using PhSchool.Rules.Ledger;
using PhSchool.Rules.Model;

namespace PhSchool.Demo;

/// <summary>One made-up school and one made-up section. The surnames are household things, on purpose.</summary>
internal static class SampleData
{
    private static readonly SchoolYear Year = new(2027);
    private static readonly GradeLevel Grade7 = new(7);
    private static readonly DateOnly FirstDay = new(2027, 6, 7);
    private static readonly DateOnly PracticeToday = new(2027, 7, 16);

    private static readonly (string Last, string First, string Middle, Sex Sex, DateOnly Born, bool Voucher, PaymentPlan Plan, long PaidPesos)[] Roster =
    [
        ("Bakya", "Andoy", "Tabo", Sex.Male, new(2015, 3, 14), true, PaymentPlan.Monthly, 14000),
        ("Kutsara", "Benjo", "Mangkok", Sex.Male, new(2014, 11, 2), false, PaymentPlan.Monthly, 14103),
        ("Parol", "Carlito", "Kandila", Sex.Male, new(2015, 1, 27), true, PaymentPlan.Monthly, 10000),
        ("Salakot", "Dindo", "Kapote", Sex.Male, new(2014, 9, 9), false, PaymentPlan.Full, 46925),
        ("Walis", "Edong", "Pandakot", Sex.Male, new(2015, 5, 21), true, PaymentPlan.Monthly, 6000),
        ("Banig", "Luningning", "Unan", Sex.Female, new(2015, 2, 8), true, PaymentPlan.Monthly, 13300),
        ("Kaldero", "Mayumi", "Sandok", Sex.Female, new(2014, 12, 19), false, PaymentPlan.Monthly, 12000),
        ("Payong", "Nenita", "Bota", Sex.Female, new(2015, 4, 3), true, PaymentPlan.Monthly, 14000),
        ("Suklay", "Perlita", "Salamin", Sex.Female, new(2014, 10, 30), false, PaymentPlan.Monthly, 10000),
        ("Tsinelas", "Rosing", "Medyas", Sex.Female, new(2015, 6, 1), true, PaymentPlan.Monthly, 13214),
    ];

    public static DemoState Create()
    {
        List<Learner> learners = [];
        List<Enrolment> enrolments = [];
        List<LearnerFile> files = [];
        List<LedgerEntry> ledger = [];
        List<VoucherRecord> vouchers = [];
        SchoolPolicy policy = Policy();

        for (int i = 0; i < Roster.Length; i++)
        {
            var row = Roster[i];
            string id = $"learner-{i + 1}";
            DateOnly enrolledOn = new(2027, 5, 10 + i);
            string? lrn = row.Last == "Payong" ? null : $"9999000000{i + 1:00}";
            learners.Add(new Learner(id, lrn, row.Last, row.First, row.Middle, null, row.Sex, row.Born));
            Enrolment enrolment = new($"enrolment-{i + 1}", id, Year, Grade7, "section-1", EnrolmentStatus.Enrolled, enrolledOn, null);
            enrolments.Add(enrolment);
            files.Add(new LearnerFile(id, row.Plan, row.Last == "Suklay" ? ["BIRTH"] : ["BIRTH", "CARD"]));
            Assessment assessment = Assessments.Assess(enrolment, policy.Fees, EnrolmentDesk.Discounts(policy, row.Last == "Kaldero"), policy.Assessment).Value!;
            ledger.AddRange(assessment.ToEntries($"SOA-{id}", enrolledOn));
            if (row.Voucher)
            {
                vouchers.Add(new VoucherRecord($"voucher-{i + 1}", id, $"SAMPLE-{101 + i}", policy.VoucherAmount));
                ledger.Add(EnrolmentDesk.VoucherCredit(id, Year, enrolledOn, policy.VoucherAmount));
            }

            ledger.AddRange(Payments(i + 1, id, enrolledOn, row.PaidPesos));
        }

        ledger.Add(new LedgerEntry("remittance-1", "learner-1", Year, new(2027, 7, 14), "REMIT-0001", LedgerEntryKind.Payment, policy.VoucherAmount, "Voucher money received") { SubsidyCode = Accounts.VoucherCode });
        learners.Add(new Learner("learner-11", "999900000011", "Duyan", "Ligaya", "Kumot", null, Sex.Female, new(2015, 7, 12)));
        enrolments.Add(new Enrolment("enrolment-11", "learner-11", Year, Grade7, null, EnrolmentStatus.Applied, null, null));
        PlantVoucherMistakes(vouchers);

        return new DemoState(
            1,
            PracticeToday,
            new School("school-1", "Kunwari Academy", null, null, null),
            new Section("section-1", "Sampaguita", Grade7, Year, "Gng. Pisara"),
            40,
            policy,
            learners,
            enrolments,
            files,
            ledger,
            Days(),
            Records(),
            vouchers);
    }

    private static SchoolPolicy Policy()
    {
        RuleSource schoolDecides = new("Fee list of the made-up school", null, null, RuleStatus.SchoolPolicy);
        RuleSource documentList = new("Enrolment checklist of the made-up school", null, null, RuleStatus.SchoolPolicy);
        return new SchoolPolicy(
            new FeeSchedule(
                "fees-grade-7",
                Year,
                Grade7,
                [
                    new FeeLine("TUITION", "Tuition", Centavos.FromPesos(32000m)),
                    new FeeLine("MISC", "Miscellaneous fees", Centavos.FromPesos(8450m)),
                    new FeeLine("BOOKS", "Books", Centavos.FromPesos(5275.50m)),
                    new FeeLine("POWER", "Aircon and light", Centavos.FromPesos(1200m)),
                ]),
            schoolDecides,
            7.5m,
            new AssessmentPolicy(CentavoRounding.HalfUp, PercentageBase.FullAmount),
            RemainderPlacement.FirstInstalments,
            Centavos.FromPesos(10000m),
            [.. Enumerable.Range(0, 9).Select(n => new DateOnly(2027, 7, 15).AddMonths(n))],
            Centavos.FromPesos(8000m),
            new RuleSource("Voucher amount made up for this page", null, null, RuleStatus.Assumption),
            new EnrolmentPolicy(
                Year,
                [
                    new DocumentRequirement("BIRTH", "Birth certificate", EnrolmentStatus.Enrolled, false, [], [], documentList),
                    new DocumentRequirement("CARD", "Report card from last year", EnrolmentStatus.Enrolled, false, [], [], documentList),
                ],
                new AgeCutOff(FirstDay, new RuleSource("First day of class of the made-up school", null, null, RuleStatus.Assumption))));
    }

    private static IEnumerable<LedgerEntry> Payments(int number, string learnerId, DateOnly enrolledOn, long pesos)
    {
        long first = pesos > 40000 ? pesos : Math.Min(pesos, 10000);
        yield return Payment(1, enrolledOn, first, "Cash");
        if (pesos > first)
        {
            yield return Payment(2, new DateOnly(2027, 7, 12), pesos - first, "Bank transfer");
        }

        LedgerEntry Payment(int n, DateOnly date, long amount, string method) =>
            new($"payment-{number}-{n}", learnerId, Year, date, $"PR-{n}{number:00}", LedgerEntryKind.Payment, Centavos.FromPesos(amount), method);
    }

    private static void PlantVoucherMistakes(List<VoucherRecord> vouchers)
    {
        vouchers[2] = vouchers[2] with { ReferenceNo = vouchers[0].ReferenceNo };
        vouchers[3] = vouchers[3] with { Amount = Centavos.FromPesos(8500m) };
    }

    private static List<ClassDay> Days()
    {
        List<ClassDay> days = [];
        for (DateOnly date = FirstDay; date <= PracticeToday; date = date.AddDays(1))
        {
            if (date.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday)
            {
                continue;
            }

            bool suspended = date == new DateOnly(2027, 7, 6);
            bool untaken = date == PracticeToday;
            days.Add(new ClassDay(date, suspended || untaken ? new Dictionary<string, Mark>() : Marks(date), suspended ? "Suspended, heavy rain" : null));
        }

        return days;
    }

    private static Dictionary<string, Mark> Marks(DateOnly date) =>
        Enumerable.Range(1, Roster.Length).ToDictionary(
            n => $"learner-{n}",
            n => ((date.DayNumber * 7) + (n * 11)) % 23 == 0 ? Mark.Absent : ((date.DayNumber * 5) + (n * 3)) % 29 == 0 ? Mark.Late : Mark.Present);

    private static List<ClassRecord> Records()
    {
        ScoreItem[] items = [new("Quiz 1", 10), new("Quiz 2", 15), new("Seatwork", 20), new("Project", 50), new("Term test", 40)];
        List<ClassRecord> records = [];
        foreach (string subject in (string[])["Mathematics", "Science", "Filipino"])
        {
            for (int term = 1; term <= 3; term++)
            {
                int seed = subject.Length;
                Dictionary<string, decimal?[]> scores = term > 1 ? [] : Enumerable.Range(1, Roster.Length).ToDictionary(
                    n => $"learner-{n}",
                    n => items.Select((item, i) => Score(item, i, n, seed)).ToArray());
                records.Add(new ClassRecord($"{subject}-{term}", subject, term, items, scores));
            }
        }

        return records;
    }

    private static decimal? Score(ScoreItem item, int column, int learner, int seed)
    {
        bool notGivenYet = column == 4 || (column == 3 && seed != 11);
        bool missed = (learner + column + seed) % 13 == 0;
        return notGivenYet || missed ? null : item.Highest - ((learner * 3) + (column * 5) + seed) % (int)(item.Highest * 0.45m);
    }
}
