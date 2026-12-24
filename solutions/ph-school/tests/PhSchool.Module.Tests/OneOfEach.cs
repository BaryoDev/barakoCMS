using static PhSchool.Module.Tests.TestSchool;

namespace PhSchool.Module.Tests;

/// <summary>One entry of every type the module has, all about one learner.</summary>
internal static class OneOfEach
{
    /// <summary>Each entry with what was sent for it and somebody who may write it.</summary>
    public static async Task<Dictionary<string, (Guid Id, object Data, HttpClient By)>> AddAsync(TestSchool school, string lastName = "Halimbawa")
    {
        var made = new Dictionary<string, (Guid Id, object Data, HttpClient By)>();
        async Task<Guid> Add(HttpClient by, string type, object data)
        {
            var id = await school.AddAsync(by, type, data);
            made[type] = (id, data, by);
            return id;
        }

        async Task Existing(string type, Guid id) => made[type] = (id, (await school.StoredAsync(id))!.Data, school.Registrar);

        await Existing("school-year", school.Year);
        await Existing("school-term", school.Term);
        await Existing("section", school.Section);
        await Existing("class", school.Class);
        await Add(school.Principal, "school-profile", new { Name = "Sample School of Kathang-isip" });
        await Add(school.Registrar, "subject", new { Code = "SAMPLE-9", Name = "Sample subject" });
        await Add(school.Principal, "document-requirement", new
        {
            SchoolYear = school.Year, Code = "sample-form", Name = "Sample form", NeededFor = "enrolment", Blocks = false,
        });
        var learner = await Add(school.Registrar, "learner", LearnerData(lastName));
        await Add(school.Registrar, "guardian", new { Learner = learner, Name = "Sample Guardian", Phone = "000-0000" });
        await Add(school.Registrar, "learner-document", new { Learner = learner, Kind = "sample-form", Status = "pending" });
        var enrolment = await school.EnrolAsync(learner);
        await Existing("enrolment", enrolment);
        var item = await Add(school.Teacher, "class-record-item", school.ItemData(school.Class));
        await Add(school.Teacher, "score", new { Item = item, school.Class, Enrolment = enrolment, Points = 12.5 });
        await Add(school.Teacher, "attendance-day", new { Enrolment = enrolment, school.Section, Day = "2027-06-15", Mark = "present" });
        await Add(school.HealthOfficer, "health-record", new { Enrolment = enrolment, MeasuredOn = "2027-07-01", WeightKg = 41.5, HeightCm = 145, Remarks = $"Sample remark on {lastName}" });
        await Add(school.Principal, "fee-schedule-line", new { SchoolYear = school.Year, GradeLevel = 7, Code = "TUITION", Name = "Sample tuition", Amount = 1000.50, Category = "tuition" });
        var programme = await Add(school.Principal, "voucher-programme", new { SchoolYear = school.Year, Code = "sample-voucher", Name = "Sample voucher" });
        await Add(school.Principal, "programme-term", new
        {
            Programme = programme, Term = "lrn-required", Yes = true, SourceStatus = "school-policy", SourceTitle = "Sample rule",
        });
        await Add(school.Principal, "slot-allotment", new { Programme = programme, GradeLevel = 7, Slots = 5 });
        await Add(school.Registrar, "subsidy-grant", new { Enrolment = enrolment, Program = "sample-voucher", Amount = 500, Status = "active" });
        var bill = await Add(school.Registrar, "billing-statement", new { SchoolYear = school.Year, Program = "sample-voucher", Number = "SAMPLE-BATCH-1" });
        await Add(school.Registrar, "billing-line", new { Statement = bill, Learner = learner, GradeLevel = 7, Amount = 500, Status = "draft" });
        await Add(school.Registrar, "billing-summary-line", new { Statement = bill, GradeLevel = 7, Learners = 1, Total = 500 });
        await Add(school.Registrar, "transfer-record", new { Learner = learner, OtherSchoolId = "SAMPLE-9", LastSchoolYear = 2026, GradeLevel = 6 });
        var increase = await Add(school.Principal, "tuition-increase", new { SchoolYear = school.Year });
        await Add(school.Principal, "tuition-increase-use", new { Increase = increase, Use = "other", Amount = 10, Description = "Sample use" });
        var plan = await Add(school.Principal, "payment-plan", new { SchoolYear = school.Year, Code = "SAMPLE", Name = "Sample plan", Remainder = "last-instalment" });
        await Add(school.Principal, "payment-plan-date", new { Plan = plan, Number = 1, DueOn = "2027-08-15" });
        await Add(school.Cashier, "instalment", new { Enrolment = enrolment, Number = 1, DueOn = "2027-08-15", Amount = 20 });
        await Add(school.Cashier, "ledger-entry", Entry(enrolment, "charge", 20m));
        return made;
    }
}
