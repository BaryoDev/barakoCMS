using System.Net;
using Xunit;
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
        await AddGradingAsync(school, enrolment, Add);
        return made;
    }

    /// <summary>Somebody with a score in one section who went to another that teaches the same subject.</summary>
    private static async Task AddMoveAsync(TestSchool school, Func<HttpClient, string, object, Task<Guid>> add)
    {
        var section = await school.AddSectionAsync("Sample Molave", school.Teacher);
        var taught = await school.AddAsync(school.Registrar, "class", new
        {
            Subject = (await school.StoredAsync(school.Class))!.Data["Subject"], Section = section, Teacher = UserIdOf(school.Teacher), WeightGroup = "academic",
        });
        var mover = await school.EnrolAsync(await school.AddLearnerAsync("Lipat"));
        var item = await school.AddItemAsync();
        await school.AddAsync(school.Teacher, "score", new { Item = item, school.Class, Enrolment = mover, Points = 3 });
        await ShouldBeAsync(await school.UpdateAsync(school.Registrar, mover, ("Section", section)), System.Net.HttpStatusCode.OK);
        await add(school.Principal, "moved-term-decision", new { Class = taught, school.Term, Enrolment = mover, Choice = "this-section", Reason = "Sample reason" });
    }

    private static async Task AddGradingAsync(TestSchool school, Guid enrolment, Func<HttpClient, string, object, Task<Guid>> add)
    {
        var policy = await add(school.Principal, "grading-policy", new { SchoolYear = school.Year, Adoption = "modified", ApprovalNumber = "SAMPLE-RO-1", ApprovedOn = "2027-05-03" });
        await add(school.Principal, "approved-weights", new { Policy = policy, WeightGroup = "academic", WrittenWorks = 30, PerformanceTasks = 40, Examinations = 30 });

        // The learner has a score in the other class, and only one of a score, an excuse and an outside grade can stand.
        var second = await school.AddClassAsync(school.Section, school.Teacher, "SAMPLE-2", null, ("WeightGroup", "academic"));
        var excusedFrom = await school.AddItemAsync(inClass: second);
        await add(school.Principal, "score-excuse", new { Item = excusedFrom, Class = second, Enrolment = enrolment, Reason = "Sample excuse" });
        var third = await school.AddClassAsync(school.Section, school.Teacher, "SAMPLE-3", null, ("WeightGroup", "academic"));
        await add(school.Registrar, "outside-grade", new { Class = third, school.Term, Enrolment = enrolment, School = "Sample Other School", Grade = 88, Evidence = "Sample report card" });

        var gradeOne = await school.AddSectionAsync("Sample Sampaguita", school.Teacher, grade: 1);
        var reading = await school.AddClassAsync(gradeOne, school.Teacher, "SAMPLE-4", null, ("WeightGroup", "academic"));
        var small = await school.EnrolAsync(await school.AddLearnerAsync("Munti"), gradeOne, 1);
        await add(school.Teacher, "learning-rating", new { Class = reading, school.Term, Enrolment = small, Code = "B", Narrative = "Sample narrative" });
        await add(school.Teacher, "year-end-rating", new { Class = reading, Enrolment = small, Code = "A" });
        await AddMoveAsync(school, add);
        await add(school.Teacher, "term-lock", new { school.Class, school.Term });
        await add(school.Principal, "term-reopening", new { school.Class, school.Term, Reason = "Sample correction" });

        // A day of this year that is also in the past while the tests run.
        await ShouldBeAsync(await school.UpdateAsync(school.Registrar, school.Year, ("EnrolmentOpensOn", "2026-01-02")), HttpStatusCode.OK);
        // Taught in one term only, so its final grade is already there to fail.
        var brief = await school.AddClassAsync(school.Section, school.Teacher, "SAMPLE-5", null, ("WeightGroup", "academic"), ("TermsTaught", "1"));
        await school.AddAsync(school.Registrar, "outside-grade", new { Class = brief, school.Term, Enrolment = enrolment, School = "Sample Other School", Grade = 70, Evidence = "Sample report card" });
        await ShouldBeAsync(await school.Teacher.PostAsync($"/api/schools/classes/{brief}/terms/{school.Term}/lock", null, TestContext.Current.CancellationToken), HttpStatusCode.OK);
        await add(school.Registrar, "remedial-mark", new { Enrolment = enrolment, Subject = (await school.StoredAsync(brief))!.Data["Subject"], Mark = 80, CompletedOn = "2026-01-05" });
        await add(school.Principal, "head-decision", new { Enrolment = enrolment, About = "absences", Exempted = false, DecidedOn = "2026-01-05", Reason = "Sample reason" });
        await add(school.Principal, "award-clearance", new { Enrolment = enrolment, HasDerogatoryRecord = false });
        await add(school.Registrar, "report-card-issue", new { Enrolment = enrolment, ThroughTerm = 1 });
    }
}
