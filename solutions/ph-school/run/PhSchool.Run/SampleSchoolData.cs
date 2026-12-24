using barakoCMS.Models;
using PhSchool.Module.ContentTypes;
using PhSchool.Module.Roles;

namespace PhSchool.Run;

/// <summary>
/// The entries of one sample school. Every name, number, fee, amount and date is invented, learner
/// numbers start with 9999, and the voucher rules are entered as this school's own policy so that
/// they claim nothing about a real programme.
/// </summary>
internal sealed class SampleSchoolData(SampleSchool school, SchoolCaller admin, HttpClient http, string password)
{
    private const string Program = "sample-voucher";
    private const string Bill = "SAMPLE-BILL-1";
    private const decimal Voucher = 9000.25m;

    private readonly Dictionary<string, (SchoolCaller Caller, Guid UserId)> _staff = [];

    private SchoolCaller Registrar => _staff["registrar"].Caller;
    private SchoolCaller Cashier => _staff["cashier"].Caller;
    private SchoolCaller Teacher => _staff["teacher"].Caller;
    private SchoolCaller Principal => _staff["principal"].Caller;

    /// <summary>The allotment of slots is made last, so a school that stopped half way is taken up again.</summary>
    public async Task<bool> IsCompleteAsync(CancellationToken ct)
    {
        await admin.PostAsync("/api/schools/setup", null, ct);
        return await admin.FindAsync(SchoolTypes.SlotAllotment, ct) is not null;
    }

    public async Task FillAsync(CancellationToken ct)
    {
        foreach (var (name, role) in new[]
        {
            ("registrar", SchoolRoles.Registrar), ("cashier", SchoolRoles.Cashier), ("teacher", SchoolRoles.Teacher),
            ("principal", SchoolRoles.Principal), ("auditor", SchoolRoles.Auditor),
        })
        {
            _staff[name] = await AddStaffAsync(name, role, ct);
        }

        var year = await Registrar.EnsureAsync(SchoolTypes.SchoolYear, new()
        {
            ["StartYear"] = 2027, ["AgeCutOff"] = "2027-10-31", ["EnrolmentOpensOn"] = "2027-05-03", ["StartsOn"] = "2027-06-14", ["EndsOn"] = "2028-04-07",
        }, ["StartYear"], ct);
        await Principal.EnsureAsync(SchoolTypes.Profile, new()
        {
            ["Name"] = school.Name, ["SchoolId"] = "SAMPLE-1", ["Region"] = "Sample", ["Division"] = "Sample division", ["District"] = "Sample", ["SchoolHead"] = "Punong Halimbawa",
        }, ["Name"], ct);
        var section = await AddClassesAsync(year, ct);
        var plan = await AddFeesAsync(year, ct);
        var programme = await AddProgrammeAsync(year, ct);
        var learners = await AddLearnersAsync(year, section, ct);
        await Cashier.PostAsync("/api/schools/assessments", new { schoolYear = 2027, gradeLevel = 7, on = "2027-06-10", planId = plan }, ct);
        await EnrolAsync(learners, section, ct);
        await BillAsync(year, learners, ct);
        await Principal.EnsureAsync(SchoolTypes.SlotAllotment, new() { ["Programme"] = programme, ["Slots"] = school.Holders + 1 }, ["Programme"], ct);
    }

    private async Task<(SchoolCaller, Guid)> AddStaffAsync(string name, SeededRole role, CancellationToken ct)
    {
        var email = $"{name}@{school.Slug}.example";
        var member = await admin.PostAsync("/api/tenants/members", new { email, roleIds = new[] { role.Id } }, ct);
        var id = member.GetProperty("userId").GetGuid();
        if (await SchoolCaller.SignInAsync(http, school.Slug, email, password, ct) is { } known)
        {
            return (known, id);
        }

        await admin.PostAsync($"/api/users/{id}/password", new { newPassword = password }, ct);
        return (await SchoolCaller.SignInAsync(http, school.Slug, email, password, ct)
            ?? throw new InvalidOperationException($"{email} cannot sign in."), id);
    }

    private async Task<Guid> AddClassesAsync(Guid year, CancellationToken ct)
    {
        foreach (var (number, name, from, to) in new[]
        {
            (1, "First term", "2027-06-14", "2027-09-10"), (2, "Second term", "2027-09-20", "2027-12-17"), (3, "Third term", "2028-01-10", "2028-04-07"),
        })
        {
            await Registrar.EnsureAsync(SchoolTypes.Term, new() { ["SchoolYear"] = year, ["Number"] = number, ["Name"] = name, ["StartsOn"] = from, ["EndsOn"] = to }, ["SchoolYear", "Number"], ct);
        }

        var teacher = _staff["teacher"].UserId;
        var section = await Registrar.EnsureAsync(SchoolTypes.Section, new()
        {
            ["Name"] = "Sample Narra", ["GradeLevel"] = 7, ["SchoolYear"] = year, ["Adviser"] = teacher, ["AdviserName"] = "Guro Halimbawa", ["Capacity"] = 40,
        }, ["SchoolYear", "Name"], ct);
        foreach (var code in new[] { "SAMPLE-1", "SAMPLE-2" })
        {
            var subject = await Registrar.EnsureAsync(SchoolTypes.Subject, new() { ["Code"] = code, ["Name"] = $"Sample subject {code[^1]}" }, ["Code"], ct);
            await Registrar.EnsureAsync(SchoolTypes.Class, new() { ["Subject"] = subject, ["Section"] = section, ["Teacher"] = teacher }, ["Subject", "Section"], ct);
        }

        return section;
    }

    private async Task<Guid> AddFeesAsync(Guid year, CancellationToken ct)
    {
        foreach (var (code, name, amount, category) in new[] { ("TUITION", "Tuition", 20000.10m, "tuition"), ("MISC", "Other school fees", 1500.05m, "other") })
        {
            await Principal.EnsureAsync(SchoolTypes.FeeScheduleLine, new()
            {
                ["SchoolYear"] = year, ["GradeLevel"] = 7, ["Code"] = code, ["Name"] = name, ["Amount"] = amount, ["Category"] = category,
            }, ["SchoolYear", "Code"], ct);
        }

        var plan = await Principal.EnsureAsync(SchoolTypes.PaymentPlan, new()
        {
            ["SchoolYear"] = year, ["Code"] = "THREE", ["Name"] = "Down payment and three instalments", ["Remainder"] = "last-instalment",
            ["DownPayment"] = 2000, ["DownPaymentOn"] = "2027-06-20",
        }, ["SchoolYear", "Code"], ct);
        foreach (var (number, due) in new[] { (1, "2027-07-15"), (2, "2027-08-15"), (3, "2027-09-15") })
        {
            await Principal.EnsureAsync(SchoolTypes.PaymentPlanDate, new() { ["Plan"] = plan, ["Number"] = number, ["DueOn"] = due }, ["Plan", "Number"], ct);
        }

        return plan;
    }

    private async Task<Guid> AddProgrammeAsync(Guid year, CancellationToken ct)
    {
        var programme = await Principal.EnsureAsync(SchoolTypes.VoucherProgramme, new() { ["SchoolYear"] = year, ["Code"] = Program, ["Name"] = "Sample voucher (made up)" }, ["SchoolYear", "Code"], ct);
        foreach (var term in new Dictionary<string, object>[]
        {
            new() { ["Term"] = "grades", ["FromGrade"] = 7, ["ToGrade"] = 10 }, new() { ["Term"] = "cut-off", ["On"] = "2027-09-15" },
            new() { ["Term"] = "published-amount", ["FromGrade"] = 7, ["ToGrade"] = 10, ["Amount"] = Voucher },
            new() { ["Term"] = "instalments-per-year", ["Count"] = 1 }, new() { ["Term"] = "required-document", ["Text"] = "sample-form", ["Yes"] = true },
            new() { ["Term"] = "may-not-combine-with", ["Text"] = "another-sample" }, new() { ["Term"] = "repeater-may-continue", ["Yes"] = false },
            new() { ["Term"] = "transferee-may-continue", ["Yes"] = true }, new() { ["Term"] = "lrn-required", ["Yes"] = true },
            new() { ["Term"] = "uses-slots", ["Yes"] = true }, new() { ["Term"] = "ceiling", ["Text"] = "tuition-only" }, new() { ["Term"] = "days-to-pay", ["Count"] = 60 },
        })
        {
            (term["Programme"], term["SourceStatus"], term["SourceTitle"]) = (programme, "school-policy", "Invented for the sample school");
            await Principal.EnsureAsync(SchoolTypes.ProgrammeTerm, term, ["Programme", "Term"], ct);
        }

        return programme;
    }

    private async Task<List<SampleLearner>> AddLearnersAsync(Guid year, Guid section, CancellationToken ct)
    {
        var made = new List<SampleLearner>();
        for (var i = 1; i <= school.Learners; i++)
        {
            var (learner, lrn) = await AddLearnerAsync(i, ct);
            var enrolment = await Registrar.EnsureAsync(SchoolTypes.Enrolment, new()
            {
                ["Learner"] = learner, ["SchoolYear"] = year, ["GradeLevel"] = 7, ["Section"] = section, ["Origin"] = "new",
            }, ["Learner", "SchoolYear"], ct);
            var certificate = i <= school.Holders ? $"SAMPLE-CERT-{i}" : null;
            made.Add(new SampleLearner(learner, enrolment, lrn, certificate));
            if (certificate is null)
            {
                continue;
            }

            await Registrar.EnsureAsync(SchoolTypes.SubsidyGrant, new()
            {
                ["Enrolment"] = enrolment, ["Program"] = Program, ["CertificateNumber"] = certificate, ["Amount"] = Voucher, ["Status"] = "active",
            }, ["Enrolment", "Program"], ct);
            await Registrar.EnsureAsync(SchoolTypes.LearnerDocument, new()
            {
                ["Learner"] = learner, ["Kind"] = "sample-form", ["Status"] = "received", ["SchoolYear"] = year,
            }, ["Learner", "Kind"], ct);
        }

        return made;
    }

    private async Task<(Guid Id, string Lrn)> AddLearnerAsync(int number, CancellationToken ct)
    {
        var lrn = $"99990000{number:0000}";
        return (await Registrar.EnsureAsync(SchoolTypes.Learner, new()
        {
            ["Lrn"] = lrn, ["LastName"] = $"Halimbawa{(char)('A' + number - 1)}", ["FirstName"] = $"Subok {school.FirstName}",
            ["Sex"] = number % 2 == 0 ? "male" : "female", ["BirthDate"] = $"2014-0{number}-1{number}", ["Address"] = $"{number} Kathang-isip Street",
        }, ["Lrn"], ct), lrn);
    }

    private async Task EnrolAsync(IReadOnlyList<SampleLearner> learners, Guid section, CancellationToken ct)
    {
        foreach (var (learner, i) in learners.Select((l, i) => (l, i)))
        {
            var state = (await Registrar.GetAsync($"/api/contents/{learner.Enrolment}", ct)).GetProperty("lifecycleState").GetString();
            if (state == "Assessed")
            {
                await Registrar.PostAsync($"/api/schools/enrolments/{learner.Enrolment}/steps", new { to = "Enrolled", on = "2027-06-14", sectionId = section }, ct);
            }

            foreach (var (day, mark) in new[] { ("2027-06-15", "present"), ("2027-07-01", i == 1 ? "late" : "present"), ("2027-08-02", i == 2 ? "absent" : "present"), ("2027-09-01", "present") })
            {
                await Teacher.EnsureAsync(SchoolTypes.AttendanceDay, new() { ["Enrolment"] = learner.Enrolment, ["Section"] = section, ["Day"] = day, ["Mark"] = mark }, ["Enrolment", "Day"], ct);
            }

            var receipt = $"SAMPLE-OR-{i + 1}";
            if (i % 2 == 0 && await Cashier.FindAsync(SchoolTypes.LedgerEntry, ct, ("ReferenceNumber", receipt)) is null)
            {
                await Cashier.PostAsync($"/api/schools/enrolments/{learner.Enrolment}/payments", new { amount = 2000, paidOn = "2027-06-18", receiptNumber = receipt, method = "cash" }, ct);
            }
        }
    }

    private async Task BillAsync(Guid year, IReadOnlyList<SampleLearner> learners, CancellationToken ct)
    {
        var bill = await Registrar.EnsureAsync(SchoolTypes.BillingStatement, new()
        {
            ["SchoolYear"] = year, ["Program"] = Program, ["Number"] = Bill, ["BilledOn"] = "2027-09-30", ["DocumentsCompleteOn"] = "2027-10-01",
        }, ["SchoolYear", "Number"], ct);
        var billed = learners.Where(l => l.Certificate is not null).ToList();
        if (school.BillsSomeoneNotEnrolled)
        {
            var (id, lrn) = await AddLearnerAsync(school.Learners + 1, ct);
            billed.Add(new SampleLearner(id, Guid.Empty, lrn, "SAMPLE-CERT-9"));
        }

        foreach (var learner in billed)
        {
            await Registrar.EnsureAsync(SchoolTypes.BillingLine, new()
            {
                ["Statement"] = bill, ["Learner"] = learner.Id, ["Lrn"] = learner.Lrn, ["CertificateNumber"] = learner.Certificate!,
                ["GradeLevel"] = 7, ["Amount"] = Voucher, ["Status"] = "sent",
            }, ["Statement", "Learner"], ct);
        }

        await Registrar.EnsureAsync(SchoolTypes.BillingSummaryLine, new()
        {
            ["Statement"] = bill, ["GradeLevel"] = 7, ["Learners"] = billed.Count, ["Total"] = Voucher * billed.Count,
        }, ["Statement", "GradeLevel"], ct);
    }

    private sealed record SampleLearner(Guid Id, Guid Enrolment, string Lrn, string? Certificate);
}
