using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using PhSchool.Module.ContentTypes;
using Xunit;
using static PhSchool.Module.Tests.TestSchool;

namespace PhSchool.Module.Tests;

/// <summary>
/// A made-up school whose voucher records have no mistake in them. The programme, its amounts and its
/// dates are invented and entered as the school's own policy, so they claim nothing about a real one.
/// </summary>
internal sealed class VoucherSchool(TestSchool school)
{
    public const string Programme = "sample-voucher";
    public const decimal Grant = 9000.25m;
    public const decimal Tuition = 20000.10m;
    public const decimal Other = 1500.05m;

    private int _made;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public TestSchool School { get; } = school;
    public Guid Bill { get; private set; }
    public Guid Plan { get; private set; }
    public Guid Summary { get; private set; }
    public List<(Guid Learner, Guid Enrolment, Guid Line, string Lrn, string LastName)> Holders { get; } = [];

    public static async Task<VoucherSchool> OpenAsync(SchoolHost host, int holders = 2, string status = "sent")
    {
        var made = new VoucherSchool(await TestSchool.OpenAsync(host));
        await made.EnterProgrammeAsync(holders + 1);
        await made.EnterFeesAsync();
        for (var i = 0; i < holders; i++)
        {
            await made.AddHolderAsync(status);
        }

        made.Summary = await made.School.AddAsync(made.School.Registrar, SchoolTypes.BillingSummaryLine, new
        {
            Statement = made.Bill, GradeLevel = 7, Learners = holders, Total = Grant * holders,
        });
        await ShouldBeAsync(await made.AssessAsync(), HttpStatusCode.OK);
        foreach (var holder in made.Holders)
        {
            await ShouldBeAsync(await StepAsync(made.School.Registrar, holder.Enrolment, "Enrolled", "2027-06-14"), HttpStatusCode.OK);
            foreach (var day in new[] { "2027-06-15", "2027-07-01", "2027-08-02", "2027-09-01", "2027-09-02" })
            {
                await made.School.AddAsync(made.School.Teacher, SchoolTypes.AttendanceDay, new { holder.Enrolment, made.School.Section, Day = day, Mark = "present" });
            }
        }

        return made;
    }

    public async Task EnterFeesAsync()
    {
        await AddFeeAsync("TUITION", Tuition, "tuition");
        await AddFeeAsync("MISC", Other, "other");
        Plan = await School.AddAsync(School.Principal, SchoolTypes.PaymentPlan, new
        {
            SchoolYear = School.Year, Code = "SAMPLE", Name = "Sample plan", Remainder = "last-instalment", DownPayment = 2000, DownPaymentOn = "2027-06-20",
        });
        foreach (var (due, i) in new[] { "2027-07-15", "2027-08-15", "2027-09-15" }.Select((d, i) => (d, i)))
        {
            await School.AddAsync(School.Principal, SchoolTypes.PaymentPlanDate, new { Plan, Number = i + 1, DueOn = due });
        }
    }

    public Task<Guid> AddFeeAsync(string code, decimal amount, string category) => School.AddAsync(School.Principal, SchoolTypes.FeeScheduleLine, new
    {
        SchoolYear = School.Year, GradeLevel = 7, Code = code, Name = $"Sample {code}", Amount = amount, Category = category,
    });

    public Task<HttpResponseMessage> AssessAsync(HttpClient? caller = null, bool dryRun = false, params Guid[] leaveOut) =>
        (caller ?? School.Cashier).PostAsJsonAsync(
            "/api/schools/assessments", new { schoolYear = 2027, gradeLevel = 7, on = "2027-06-10", planId = Plan, leaveOut, dryRun }, Ct);

    public static async Task<JsonElement> CheckAsync(HttpClient caller) =>
        await ReadAsync(caller, "/api/schools/vouchers/check?schoolYear=2027&asOf=2027-10-15");

    public Task<Guid> AddLineAsync(Guid learner, string lrn, string certificate, decimal amount = Grant, string status = "sent") => School.AddAsync(School.Registrar, SchoolTypes.BillingLine, new
    {
        Statement = Bill, Learner = learner, Lrn = lrn, CertificateNumber = certificate, GradeLevel = 7, Amount = amount, Status = status,
    });

    public (string Lrn, string LastName) NextPerson()
    {
        _made++;
        return ($"99990000{_made:0000}", $"Halimbawa{(char)('A' + _made)}{(char)('A' + (_made * 7 % 26))}");
    }

    private async Task AddHolderAsync(string status)
    {
        var (lrn, lastName) = NextPerson();
        var certificate = $"SAMPLE-CERT-{_made}";
        var learner = await School.AddLearnerAsync(lastName, lrn);
        var enrolment = await School.ApplyAsync(learner);
        await School.AddAsync(School.Registrar, SchoolTypes.SubsidyGrant, new
        {
            Enrolment = enrolment, Program = Programme, CertificateNumber = certificate, Amount = Grant, Status = "active",
        });
        await School.AddAsync(School.Registrar, SchoolTypes.LearnerDocument, new { Learner = learner, Kind = "sample-form", Status = "received", SchoolYear = School.Year });
        Holders.Add((learner, enrolment, await AddLineAsync(learner, lrn, certificate, status: status), lrn, lastName));
    }

    private async Task EnterProgrammeAsync(int slots)
    {
        var programme = await School.AddAsync(School.Principal, SchoolTypes.VoucherProgramme, new { SchoolYear = School.Year, Code = Programme, Name = "Sample voucher" });
        foreach (var term in new object[]
        {
            new { Term = "grades", FromGrade = 7, ToGrade = 10 }, new { Term = "cut-off", On = "2027-09-15" },
            new { Term = "published-amount", FromGrade = 7, ToGrade = 10, Amount = Grant }, new { Term = "instalments-per-year", Count = 1 },
            new { Term = "required-document", Text = "sample-form", Yes = true }, new { Term = "may-not-combine-with", Text = "another-sample" },
            new { Term = "repeater-may-continue", Yes = false }, new { Term = "transferee-may-continue", Yes = true },
            new { Term = "lrn-required", Yes = true }, new { Term = "uses-slots", Yes = true }, new { Term = "ceiling", Text = "tuition-only" },
            new { Term = "days-to-pay", Count = 60 },
        })
        {
            var data = JsonSerializer.Deserialize<Dictionary<string, object>>(Named(term))!;
            (data["Programme"], data["SourceStatus"], data["SourceTitle"]) = (programme, "school-policy", "Sample rule");
            await School.AddAsync(School.Principal, SchoolTypes.ProgrammeTerm, data);
        }

        await School.AddAsync(School.Principal, SchoolTypes.SlotAllotment, new { Programme = programme, Slots = slots });
        Bill = await School.AddAsync(School.Registrar, SchoolTypes.BillingStatement, new
        {
            SchoolYear = School.Year, Program = Programme, Number = "SAMPLE-1", BilledOn = "2027-09-30", DocumentsCompleteOn = "2027-10-01",
        });
    }
}
