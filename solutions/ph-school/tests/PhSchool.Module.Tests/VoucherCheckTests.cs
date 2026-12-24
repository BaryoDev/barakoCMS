using System.Net;
using System.Text.Json;
using barakoCMS.Models;
using FluentAssertions;
using PhSchool.Module.ContentTypes;
using Xunit;
using static PhSchool.Module.Tests.TestSchool;
using static PhSchool.Module.Tests.VoucherSchool;

namespace PhSchool.Module.Tests;

[Collection(nameof(SchoolCollection))]
public class VoucherCheckTests(SchoolHost host)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_school_with_no_mistake_gets_no_error_and_no_warning()
    {
        var voucher = await VoucherSchool.OpenAsync(host);

        var report = await CheckAsync(voucher.School.Auditor);

        Findings(report).Where(f => Severity(f) != "Info").Should().BeEmpty();
        report.GetProperty("errors").GetInt32().Should().Be(0);
        report.GetProperty("warnings").GetInt32().Should().Be(0);

        // Clean because it was checked, not because there was nothing to check.
        var said = Findings(report).Select(f => f.GetProperty("problem").GetString()!).ToList();
        said.Where(p => p.Contains("has not been supplied")).Should().HaveCount(2, "only the summary and the transfer records are not kept here")
            .And.Contain(p => p.StartsWith("The billing summary by grade")).And.Contain(p => p.StartsWith("Transfer records from other schools"));
        Findings(report).Should().Contain(f => Code(f) == "VCH-INFO-AWAITING-PAYMENT" && f.GetProperty("evidence").GetString()!.Contains("14 day(s) ago"));
    }

    [Fact]
    public async Task A_billed_learner_who_is_not_enrolled_is_one_error()
    {
        var voucher = await VoucherSchool.OpenAsync(host);
        var (lrn, lastName) = voucher.NextPerson();
        var line = await voucher.AddLineAsync(await voucher.School.AddLearnerAsync(lastName, lrn), lrn, "SAMPLE-CERT-X");

        var report = await CheckAsync(voucher.School.Registrar);

        var error = Findings(report).Where(f => Severity(f) != "Info").Should().ContainSingle().Subject;
        Severity(error).Should().Be("Error");
        Code(error).Should().Be("VCH-NO-ENROLMENT");
        Records(error).Should().Contain(("BillingLine", line.ToString()));
        error.GetProperty("rule").GetProperty("title").GetString().Should().Be("RA 12327");
        report.GetRawText().Should().NotContain(lrn).And.NotContain(lastName);
    }

    [Fact]
    public async Task Each_kind_of_record_reaches_the_check()
    {
        var voucher = await VoucherSchool.OpenAsync(host, holders: 5);
        var school = voucher.School;
        async Task ChangeAsync(Guid id, string field, object value) =>
            await ShouldBeAsync(await school.UpdateAsync(school.Registrar, id, (field, value)), HttpStatusCode.OK);
        async Task<Guid> OneAsync(string type, string field, Guid target) =>
            (await ListIdsAsync(school.Auditor, type, $"&filter[{field}][eq]={target}")).Should().ContainSingle().Subject;

        // The bill of one holder carries another LRN, of the next another certificate, and so on.
        await ReplaceLineAsync(voucher, 0, lrn: "999900009999");
        await ReplaceLineAsync(voucher, 1, certificate: "SAMPLE-CERT-WRONG");
        await ChangeAsync(await OneAsync(SchoolTypes.LearnerDocument, "Learner", voucher.Holders[2].Learner), "Status", "waived");
        await ChangeAsync(await OneAsync(SchoolTypes.SubsidyGrant, "Enrolment", voucher.Holders[3].Enrolment), "Amount", 8000);
        var credit = (await StatementOfAsync(school, voucher.Holders[4].Learner)).GetProperty("lines").EnumerateArray()
            .Single(l => l.GetProperty("kind").GetString() == "SubsidyCredit").GetProperty("entryId").GetGuid();
        await school.AddAsync(school.Cashier, SchoolTypes.LedgerEntry, Entry(voucher.Holders[4].Enrolment, "void", Grant, credit, "Sample reason"));

        var found = Findings(await CheckAsync(school.Auditor)).Where(f => Severity(f) != "Info").ToList();

        found.Select(Code).Should().BeEquivalentTo(
            "VCH-LRN-DIFFERS", "VCH-CERTIFICATE-DIFFERS", "VCH-DOCUMENTS-MISSING", "VCH-AMOUNT-DIFFERS", "VCH-NEVER-CREDITED");
        foreach (var (code, holder) in new[] { ("VCH-LRN-DIFFERS", 0), ("VCH-CERTIFICATE-DIFFERS", 1), ("VCH-DOCUMENTS-MISSING", 2), ("VCH-AMOUNT-DIFFERS", 3), ("VCH-NEVER-CREDITED", 4) })
        {
            Records(found.Single(f => Code(f) == code)).Should().Contain(("Learner", voucher.Holders[holder].Learner.ToString()), code);
        }
    }

    [Fact]
    public async Task Attendance_is_counted_from_the_days_a_teacher_marked()
    {
        var voucher = await VoucherSchool.OpenAsync(host, holders: 1);
        var school = voucher.School;
        var (lrn, lastName) = voucher.NextPerson();
        var learner = await school.AddLearnerAsync(lastName, lrn);
        var enrolment = await school.EnrolAsync(learner);
        await school.AddAsync(school.Registrar, SchoolTypes.SubsidyGrant, new { Enrolment = enrolment, Program = VoucherSchool.Programme, CertificateNumber = "SAMPLE-CERT-9", Amount = Grant, Status = "active" });
        await voucher.AddLineAsync(learner, lrn, "SAMPLE-CERT-9");
        foreach (var day in Enumerable.Range(1, 10))
        {
            await school.AddAsync(school.Teacher, SchoolTypes.AttendanceDay, new { Enrolment = enrolment, school.Section, Day = $"2027-07-{day:00}", Mark = "absent" });
        }

        await using (var elsewhere = host.OpenSession((await TestSchool.OpenAsync(host)).Slug))
        {
            elsewhere.Store(new Content
            {
                Id = Guid.NewGuid(),
                ContentType = SchoolTypes.AttendanceDay,
                Data = new() { ["Enrolment"] = enrolment.ToString(), ["Section"] = school.Section.ToString(), ["Day"] = "2027-07-20", ["Mark"] = "present" },
            });
            await elsewhere.SaveChangesAsync(Ct);
        }

        var found = Findings(await CheckAsync(school.Principal)).Where(f => Severity(f) == "Error").ToList();

        found.Should().Contain(f => Code(f) == "VCH-NEVER-ATTENDED")
            .Which.GetProperty("evidence").GetString().Should().Contain("0 days present in 10 school days");
    }

    [Fact]
    public async Task Another_schools_records_never_appear()
    {
        var clean = await VoucherSchool.OpenAsync(host);
        var wrong = await VoucherSchool.OpenAsync(host);
        var (lrn, lastName) = wrong.NextPerson();
        await wrong.AddLineAsync(await wrong.School.AddLearnerAsync(lastName, lrn), lrn, "SAMPLE-CERT-X");

        var ofClean = await CheckAsync(clean.School.Auditor);
        var ofWrong = await CheckAsync(wrong.School.Auditor);

        ofWrong.GetProperty("errors").GetInt32().Should().Be(1);
        ofClean.GetProperty("errors").GetInt32().Should().Be(0);
        var theirs = wrong.Holders.SelectMany(h => new[] { h.Learner, h.Enrolment, h.Line }).Append(wrong.Bill).ToList();
        theirs.Should().HaveCount(7);
        theirs.Where(id => ofClean.GetRawText().Contains(id.ToString())).Should().BeEmpty();
        ofClean.GetRawText().Should().Contain(clean.Bill.ToString(), "its own bill is there");
    }

    [Fact]
    public async Task Only_those_who_answer_for_the_records_run_the_check()
    {
        var school = await TestSchool.OpenAsync(host);
        const string path = "/api/schools/vouchers/check?schoolYear=2027";

        foreach (var caller in new[] { school.Registrar, school.Principal, school.Auditor })
        {
            await ShouldBeAsync(await caller.GetAsync(path, Ct), HttpStatusCode.OK);
            await ShouldBeAsync(await caller.GetAsync("/api/schools/vouchers/check?schoolYear=2031", Ct), HttpStatusCode.NotFound);
        }

        foreach (var caller in new[] { school.Cashier, school.Teacher })
        {
            await ShouldBeAsync(await caller.GetAsync(path, Ct), HttpStatusCode.Forbidden);
        }

        await ShouldBeAsync(await host.CreateClient().GetAsync(path, Ct), HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task A_line_that_was_sent_keeps_what_was_billed()
    {
        var voucher = await VoucherSchool.OpenAsync(host, holders: 1);
        var school = voucher.School;
        var line = voucher.Holders[0].Line;

        foreach (var (field, value) in new (string, object)[] { ("Lrn", "999900000099"), ("CertificateNumber", "OTHER"), ("GradeLevel", 8), ("Amount", 1) })
        {
            (await ShouldBeAsync(await school.UpdateAsync(school.Registrar, line, (field, value)), HttpStatusCode.BadRequest)).Should().Contain($"'{field}'");
        }

        await ShouldBeAsync(await school.UpdateAsync(school.Registrar, line, ("Status", "draft")), HttpStatusCode.BadRequest);

        // A cashier cannot see the LRN, and noting the money does not lose it.
        var seen = (await ReadAsync(school.Cashier, $"/api/contents/{line}")).GetProperty("data");
        seen.TryGetProperty("Lrn", out _).Should().BeFalse();
        var noted = JsonSerializer.Deserialize<Dictionary<string, object>>(seen)!;
        (noted["Status"], noted["ReceivedAmount"], noted["ReceivedOn"]) = ("paid", Grant, "2027-11-20");
        await ShouldBeAsync(await System.Net.Http.Json.HttpClientJsonExtensions.PutAsJsonAsync(school.Cashier, $"/api/contents/{line}", new { data = noted }, Ct), HttpStatusCode.OK);
        var stored = (await school.StoredAsync(line))!.Data;
        stored["Lrn"].Should().Be(voucher.Holders[0].Lrn);
        stored["Status"].Should().Be("paid");
    }

    [Theory]
    [InlineData("cut-off", "On")]
    [InlineData("published-amount", "FromGrade")]
    [InlineData("lrn-required", "Yes")]
    public async Task A_programme_term_without_its_value_is_refused(string term, string missing)
    {
        var school = await TestSchool.OpenAsync(host);
        var programme = await school.AddAsync(school.Principal, SchoolTypes.VoucherProgramme, new { SchoolYear = school.Year, Code = VoucherSchool.Programme, Name = "Sample voucher" });

        var response = await CreateAsync(school.Principal, SchoolTypes.ProgrammeTerm, new { Programme = programme, Term = term, SourceStatus = "assumption", SourceTitle = "Sample" });

        (await ShouldBeAsync(response, HttpStatusCode.BadRequest)).Should().Contain($"'{missing}'");
    }

    private static async Task ReplaceLineAsync(VoucherSchool voucher, int holder, string? lrn = null, string? certificate = null)
    {
        var billed = voucher.Holders[holder];
        await ShouldBeAsync(await voucher.School.UpdateAsync(voucher.School.Registrar, billed.Line, ("Status", "cancelled")), HttpStatusCode.OK);
        await voucher.AddLineAsync(billed.Learner, lrn ?? billed.Lrn, certificate ?? $"SAMPLE-CERT-{holder + 1}");
    }

    private static Task<JsonElement> StatementOfAsync(TestSchool school, Guid learner) =>
        ReadAsync(school.Auditor, $"/api/schools/learners/{learner}/statement?schoolYear=2027&asOf=2027-12-31");

    private static IReadOnlyList<JsonElement> Findings(JsonElement report) => [.. report.GetProperty("findings").EnumerateArray()];

    private static string Code(JsonElement finding) => finding.GetProperty("code").GetString()!;

    private static string Severity(JsonElement finding) => finding.GetProperty("severity").GetString()!;

    private static IReadOnlyList<(string, string)> Records(JsonElement finding) =>
        [.. finding.GetProperty("records").EnumerateArray().Select(r => (r.GetProperty("kind").GetString()!, r.GetProperty("id").GetString()!))];
}
