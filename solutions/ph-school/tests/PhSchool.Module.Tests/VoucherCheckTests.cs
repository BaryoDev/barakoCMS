using System.Net;
using System.Text.Json;
using barakoCMS.Models;
using FluentAssertions;
using Npgsql;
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

        Checked(report).Should().Be((2, 1, 2, 2));

        // Clean because it was checked, not because there was nothing to check.
        var said = Findings(report).Select(f => f.GetProperty("problem").GetString()!).ToList();
        said.Should().NotBeEmpty();
        said.Where(p => p.Contains("not been supplied")).Should().BeEmpty();
        said.Where(p => p.Contains("has no summary by grade")).Should().BeEmpty();
        Findings(report).Should().Contain(f => Code(f) == "VCH-INFO-AWAITING-PAYMENT" && f.GetProperty("evidence").GetString()!.Contains("14 days ago"));

        var earlier = Findings(await ReadAsync(voucher.School.Auditor, "/api/schools/vouchers/check?schoolYear=2027&asOf=2027-07-01"));
        earlier.Should().Contain(f => Code(f) == "VCH-INFO-AWAITING-PAYMENT" && f.GetProperty("evidence").GetString()!.Contains("which is after the day of this check, "));
        earlier.Should().NotContain(f => f.GetProperty("evidence").GetString()!.Contains("days ago"));
    }

    [Fact]
    public async Task A_school_with_nothing_in_it_is_told_so_and_not_warned()
    {
        var school = await TestSchool.OpenAsync(host);

        var report = await CheckAsync(school.Auditor);

        Checked(report).Should().Be((0, 0, 0, 0));
        report.GetProperty("errors").GetInt32().Should().Be(0);
        report.GetProperty("warnings").GetInt32().Should().Be(0);
        var note = Findings(report).Where(f => Code(f) == "VCH-NOTHING-BILLED").Should().ContainSingle().Subject;
        note.GetProperty("evidence").GetString().Should().Be("The year has 0 enrolments, 0 grants, 0 bills and no billing line.");
    }

    [Fact]
    public async Task A_school_that_entered_grants_and_no_bill_line_is_warned_with_what_there_is()
    {
        var school = await TestSchool.OpenAsync(host);
        await AddGrantAsync(school, "sample-first", "SAMPLE-CERT-1");
        var bill = await school.AddAsync(school.Registrar, SchoolTypes.BillingStatement, new { SchoolYear = school.Year, Program = "sample-first", Number = "SAMPLE-1" });

        var empty = await CheckAsync(school.Auditor);
        Checked(empty).Should().Be((1, 1, 0, 1));
        var warning = Mistakes(empty).Should().ContainSingle().Subject;
        Code(warning).Should().Be("VCH-NOTHING-BILLED");
        warning.GetProperty("evidence").GetString().Should().Be("The year has 1 enrolment, 1 grant, 1 bill and no billing line.");
        Records(warning).Should().Equal(("Programme", "sample-first"));

        // A line under the first programme leaves the second as the one with grants and no bill.
        await AddGrantAsync(school, "sample-second", "SAMPLE-CERT-2");
        var billed = await school.AddLearnerAsync("Nasingil", "999900008888");
        await school.AddAsync(school.Registrar, SchoolTypes.BillingLine, new
        {
            Statement = bill, Learner = billed, Lrn = "999900008888", CertificateNumber = "SAMPLE-CERT-3", GradeLevel = 7, Amount = 9000, Status = "sent",
        });
        var half = await CheckAsync(school.Auditor);
        Checked(half).Should().Be((2, 1, 1, 2));
        var second = Mistakes(half).Where(f => Code(f) == "VCH-PROGRAMME-NOT-BILLED").Should().ContainSingle().Subject;
        Severity(second).Should().Be("Warning");
        Records(second).Should().Equal(("Programme", "sample-second"));
        second.GetProperty("evidence").GetString().Should().Be("There is 1 active grant.");
        Mistakes(half).Should().NotContain(f => Code(f) == "VCH-NOTHING-BILLED");
    }

    [Fact]
    public async Task Grants_without_a_bill_are_a_note_until_the_days_to_make_a_bill_are_over()
    {
        var school = await TestSchool.OpenAsync(host);
        var voucher = new VoucherSchool(school);
        await voucher.EnterProgrammeAsync(2);
        await AddGrantAsync(school, VoucherSchool.Programme, "SAMPLE-CERT-1");
        async Task<JsonElement> OnAsync(string day) => await ReadAsync(school.Auditor, $"/api/schools/vouchers/check?schoolYear=2027&asOf={day}");

        Findings(await OnAsync("2027-10-15")).Where(f => Code(f) == "VCH-NOTHING-BILLED").Select(Severity).Should().Equal("Info");
        Findings(await OnAsync("2027-10-16")).Where(f => Code(f) == "VCH-NOTHING-BILLED").Select(Severity).Should().Equal("Warning");

        // Another programme is billed, so the note is about the first one alone.
        var bill = await school.AddAsync(school.Registrar, SchoolTypes.BillingStatement, new { SchoolYear = school.Year, Program = "sample-second", Number = "SAMPLE-2" });
        await school.AddAsync(school.Registrar, SchoolTypes.BillingLine, new
        {
            Statement = bill, Learner = await school.AddLearnerAsync("Nasingil", "999900008888"), Lrn = "999900008888", CertificateNumber = "SAMPLE-CERT-3", GradeLevel = 7, Amount = 9000, Status = "sent",
        });
        string[] codes = ["VCH-PROGRAMME-NOT-BILLED", "VCH-NO-BILLING-YET"];
        Findings(await OnAsync("2027-10-15")).Where(f => codes.Contains(Code(f)) || Code(f).Contains("BILLING-YET")).Select(Severity).Should().Equal("Info");
        Findings(await OnAsync("2027-10-16")).Where(f => codes.Contains(Code(f))).Select(Severity).Should().Equal("Warning");
    }

    [Fact]
    public async Task Two_children_somebody_compared_are_not_asked_about_again()
    {
        var voucher = await VoucherSchool.OpenAsync(host);
        var school = voucher.School;
        var (one, other) = (voucher.Holders[0], voucher.Holders[1]);
        async Task<int> AskedAsync() => Findings(await CheckAsync(school.Auditor)).Count(f => Code(f) == "VCH-PROBABLE-DUPLICATE");
        await ShouldBeAsync(await school.UpdateAsync(school.Registrar, other.Learner, ("LastName", one.LastName)), HttpStatusCode.OK);
        (await AskedAsync()).Should().Be(1);

        // Without who compared them it is not a record of anything.
        await ShouldBeAsync(await school.UpdateAsync(school.Registrar, other.Learner, ("NotTheSameAs", one.Learner), ("ComparedOn", "2027-10-02")), HttpStatusCode.OK);
        (await AskedAsync()).Should().Be(1);

        await ShouldBeAsync(await school.UpdateAsync(school.Registrar, other.Learner, ("ComparedBy", "Sample Registrar")), HttpStatusCode.OK);
        (await AskedAsync()).Should().Be(0);
    }

    [Fact]
    public async Task The_day_of_an_award_a_waived_paper_and_a_part_payment_reach_the_check()
    {
        var voucher = await VoucherSchool.OpenAsync(host);
        var school = voucher.School;
        var (late, waived) = (voucher.Holders[0], voucher.Holders[1]);
        var grant = (await ListIdsAsync(school.Auditor, SchoolTypes.SubsidyGrant, $"&filter[Enrolment][eq]={late.Enrolment}")).Should().ContainSingle().Subject;
        await ShouldBeAsync(await school.UpdateAsync(school.Registrar, grant, ("AwardedOn", "2027-10-03")), HttpStatusCode.OK);
        var paper = (await ListIdsAsync(school.Auditor, SchoolTypes.LearnerDocument, $"&filter[Learner][eq]={waived.Learner}")).Should().ContainSingle().Subject;
        await ShouldBeAsync(await school.UpdateAsync(school.Registrar, paper, ("Status", "waived")), HttpStatusCode.OK);
        await ShouldBeAsync(await school.UpdateAsync(school.Registrar, late.Line, ("ReceivedAmount", 5000m), ("ReceivedOn", "2027-10-10")), HttpStatusCode.OK);

        var report = await CheckAsync(school.Auditor);

        Findings(report).Should().Contain(f => Code(f) == "VCH-INFO-GRANT-AFTER-BILL").And.Contain(f => Code(f) == "VCH-INFO-PART-PAID");
        var missing = Mistakes(report).Should().ContainSingle().Subject;
        Code(missing).Should().Be("VCH-DOCUMENTS-MISSING");
        missing.GetProperty("evidence").GetString().Should().Contain("The school waived sample form");
    }

    [Fact]
    public async Task A_name_with_an_initial_ends_a_sentence_with_one_full_stop()
    {
        var voucher = await VoucherSchool.OpenAsync(host);
        await ReplaceLineAsync(voucher, 0, lrn: "999900009999");
        await ShouldBeAsync(await voucher.School.UpdateAsync(voucher.School.Registrar, voucher.Holders[0].Learner, ("MiddleName", "Reserba")), HttpStatusCode.OK);

        var error = Mistakes(await CheckAsync(voucher.School.Auditor)).Should().ContainSingle().Subject;

        error.GetProperty("problem").GetString().Should().Be($"The LRN on the bill is not the LRN on record for learner {voucher.Holders[0].LastName}, Subok R.");
    }

    [Fact]
    public async Task A_section_without_attendance_is_called_by_its_name()
    {
        var voucher = await VoucherSchool.OpenAsync(host);
        var section = await voucher.School.AddAsync(voucher.School.Registrar, SchoolTypes.Section, new { SchoolYear = voucher.School.Year, GradeLevel = 7, Name = "Sample Mahogany" });
        var (lrn, lastName) = voucher.NextPerson();
        var learner = await voucher.School.AddLearnerAsync(lastName, lrn);
        await voucher.School.EnrolAsync(learner, section);
        await voucher.AddLineAsync(learner, lrn, "SAMPLE-CERT-X");

        Findings(await CheckAsync(voucher.School.Auditor)).Select(f => f.GetProperty("problem").GetString())
            .Should().Contain("Attendance for section Sample Mahogany has not been supplied.");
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
        Label(error, "BillingLine").Should().StartWith($"{lastName}, ").And.EndWith($"(bill SAMPLE-1)");
        report.GetRawText().Should().NotContain(lrn);
    }

    [Fact]
    public async Task A_finding_names_its_records_only_to_those_who_may_read_the_learner_and_writes_no_id_in_a_sentence()
    {
        var voucher = await VoucherSchool.OpenAsync(host, holders: 2);
        var school = voucher.School;
        var (lrn, lastName) = voucher.NextPerson();
        await voucher.AddLineAsync(await school.AddLearnerAsync(lastName, lrn), lrn, "SAMPLE-CERT-X");
        await TakeBackCreditAsync(voucher, 0);
        var checker = await StaffRoles.SignInWithAsync(host, school, SchoolTypes.Guardian, [SchoolCapabilities.CheckVouchers], SchoolTypes.BillingLine);

        var (named, unnamed) = (Findings(await CheckAsync(school.Auditor)), Findings(await CheckAsync(checker)));

        named.Select(Code).Should().Contain(["VCH-NO-ENROLMENT", "VCH-CREDIT-VOIDED"]).And.Equal(unnamed.Select(Code));
        string.Concat(named).Should().Contain(lastName);
        string.Concat(unnamed).Should().NotContain(lastName).And.NotContain("Subok");
        Label(unnamed.Single(f => Code(f) == "VCH-NO-ENROLMENT"), "BillingLine").Should().Be($"bill SAMPLE-1");
        Label(unnamed.Single(f => Code(f) == "VCH-NO-ENROLMENT"), "Learner").Should().BeNull();
        foreach (var said in named.Concat(unnamed).SelectMany(f => new[] { "problem", "evidence", "action" }.Select(p => f.GetProperty(p).GetString()!)))
        {
            said.Should().NotMatchRegex("[0-9a-f]{8}-[0-9a-f]{4}");
        }
    }

    [Theory]
    [InlineData("2014-05-06", "born 2014-02-03")]
    [InlineData("2014-02-03", "LRN")]
    public async Task Learners_with_one_name_are_told_apart_by_what_the_reader_may_see(string otherBorn, string shown)
    {
        var voucher = await VoucherSchool.OpenAsync(host, holders: 2);
        var school = voucher.School;
        var (lrn, lastName) = voucher.NextPerson();
        var (otherLrn, _) = voucher.NextPerson();
        await voucher.AddLineAsync(await school.AddLearnerAsync(lastName, lrn), lrn, "SAMPLE-CERT-X");
        async Task<(string? Label, string Problem)> SaidToAsync(HttpClient reader)
        {
            var finding = Findings(await CheckAsync(reader)).Single(f => Code(f) == "VCH-NO-ENROLMENT");
            return (Label(finding, "Learner"), finding.GetProperty("problem").GetString()!);
        }

        (await SaidToAsync(school.Registrar)).Label.Should().Be($"{lastName}, Subok");

        // The other one is in the school and in no finding.
        var data = TestSchool.LearnerData(lastName, otherLrn);
        data["BirthDate"] = otherBorn;
        var other = await school.AddAsync(school.Registrar, SchoolTypes.Learner, data);

        var registrar = await SaidToAsync(school.Registrar);
        registrar.Label.Should().Be($"{lastName}, Subok, {(shown == "LRN" ? $"LRN {lrn}" : shown)}");
        registrar.Problem.Should().Contain(registrar.Label!);
        (await SaidToAsync(school.Auditor)).Label.Should().Be($"{lastName}, Subok, LRN {lrn}", "an auditor may not see a birth date");
        var checker = await StaffRoles.SignInWithAsync(host, school, SchoolTypes.Guardian, [SchoolCapabilities.CheckVouchers], SchoolTypes.BillingLine, SchoolTypes.Learner);
        (await SaidToAsync(checker)).Label.Should().StartWith($"{lastName}, Subok, record ").And.NotContain(lrn).And.NotContain(other.ToString());

        await ReplaceLineAsync(voucher, 0, lrn: "999900009999");
        Label(Findings(await CheckAsync(school.Registrar)).Single(f => Code(f) == "VCH-LRN-DIFFERS"), "Learner").Should().Be($"{voucher.Holders[0].LastName}, Subok");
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
        await TakeBackCreditAsync(voucher, 4);

        var found = Findings(await CheckAsync(school.Auditor)).Where(f => Severity(f) != "Info").ToList();

        found.Select(Code).Should().BeEquivalentTo(
            "VCH-LRN-DIFFERS", "VCH-CERTIFICATE-DIFFERS", "VCH-DOCUMENTS-MISSING", "VCH-AMOUNT-DIFFERS", "VCH-CREDIT-VOIDED");
        foreach (var (code, holder) in new[] { ("VCH-LRN-DIFFERS", 0), ("VCH-CERTIFICATE-DIFFERS", 1), ("VCH-DOCUMENTS-MISSING", 2), ("VCH-AMOUNT-DIFFERS", 3), ("VCH-CREDIT-VOIDED", 4) })
        {
            Records(found.Single(f => Code(f) == code)).Should().Contain(("Learner", voucher.Holders[holder].Learner.ToString()), code);
        }
    }

    [Fact]
    public async Task A_summary_that_does_not_add_up_to_its_lines_is_found()
    {
        var voucher = await VoucherSchool.OpenAsync(host);
        var school = voucher.School;

        await ShouldBeAsync(await school.UpdateAsync(school.Registrar, voucher.Summary, ("Total", (Grant * 2) + 0.01m)), HttpStatusCode.OK);

        var error = Mistakes(await CheckAsync(school.Auditor)).Should().ContainSingle().Subject;
        Code(error).Should().Be("VCH-SUMMARY-DIFFERS");
        Records(error).Should().Contain(("Billing", voucher.Bill.ToString()));
        error.GetProperty("evidence").GetString().Should().Contain("18,000.51").And.Contain("18,000.50");
    }

    [Theory]
    [InlineData("sent")]
    [InlineData("draft")]
    public async Task A_credit_taken_back_and_still_billed_is_found_and_one_posted_again_is_not(string status)
    {
        var voucher = await VoucherSchool.OpenAsync(host, status: status);
        var school = voucher.School;
        var (credit, reversal) = await TakeBackCreditAsync(voucher, 0);
        await TakeBackCreditAsync(voucher, 1);
        await school.AddAsync(school.Cashier, SchoolTypes.LedgerEntry, Entry(voucher.Holders[1].Enrolment, "subsidy", Grant, program: VoucherSchool.Programme));

        var report = await CheckAsync(school.Auditor);
        var found = Mistakes(report).Should().ContainSingle().Subject;
        await school.AddAsync(school.Cashier, SchoolTypes.LedgerEntry, Entry(voucher.Holders[0].Enrolment, "subsidy", Grant, program: VoucherSchool.Programme));
        var clean = await CheckAsync(school.Auditor);

        Code(found).Should().Be("VCH-CREDIT-VOIDED");
        found.GetProperty("evidence").GetString().Should().Contain("PHP 9,000.25 was reversed");
        Records(found).Should().Contain(("Learner", voucher.Holders[0].Learner.ToString())).And.Contain(("BillingLine", voucher.Holders[0].Line.ToString()))
            .And.Contain(("SubsidyCredit", credit.ToString())).And.Contain(("SubsidyCredit", reversal.ToString()))
            .And.NotContain(("Learner", voucher.Holders[1].Learner.ToString()));
        Findings(report).Select(Code).Should().NotContain("VCH-INFO-CREDIT-NOT-POSTED", "it was posted and then taken back");
        Mistakes(clean).Should().BeEmpty();
    }

    [Fact]
    public async Task Money_the_programme_paid_is_read_from_the_line_and_from_the_account()
    {
        var voucher = await VoucherSchool.OpenAsync(host, holders: 5);
        var school = voucher.School;
        async Task PaidAsync(int holder, decimal onLine, decimal onAccount, string on = "2027-10-08", string received = "2027-10-08")
        {
            await ShouldBeAsync(await school.UpdateAsync(school.Registrar, voucher.Holders[holder].Line, ("Status", "paid"), ("ReceivedAmount", onLine), ("ReceivedOn", received)), HttpStatusCode.OK);
            await PostAsync(holder, "payment", onAccount, on);
        }

        Task<Guid> PostAsync(int holder, string kind, decimal amount, string on = "2027-10-08", Guid? voids = null) => school.AddAsync(
            school.Cashier, SchoolTypes.LedgerEntry, Entry(voucher.Holders[holder].Enrolment, kind, amount, voids, kind == "payment" ? null : "Sample reason", on, kind == "void" ? null : VoucherSchool.Programme));

        await PaidAsync(0, Grant, Grant);
        var wrong = await PostAsync(0, "payment", Grant, "2027-06-20");
        await PostAsync(0, "void", Grant, voids: wrong);
        await PaidAsync(1, Grant - 0.01m, Grant - 0.01m);
        await PaidAsync(2, Grant, Grant * 2);
        await PaidAsync(3, Grant, Grant, received: "2027-09-01");
        await PostAsync(4, "payment", Grant);

        var found = Mistakes(await CheckAsync(school.Auditor));

        found.Select(Code).Should().BeEquivalentTo("VCH-PAID-SHORT", "VCH-PAID-TOO-MUCH", "VCH-PAID-BEFORE-BILLED", "VCH-NOT-MARKED-PAID");
        foreach (var (code, holder, words) in new[]
        {
            ("VCH-PAID-SHORT", 1, "PHP 0.01 is missing"), ("VCH-PAID-TOO-MUCH", 2, "PHP 18,000.50"), ("VCH-PAID-BEFORE-BILLED", 3, "2027-09-01"), ("VCH-NOT-MARKED-PAID", 4, "PHP 9,000.25"),
        })
        {
            var finding = found.Single(f => Code(f) == code);
            Records(finding).Should().Contain(("Learner", voucher.Holders[holder].Learner.ToString()), code);
            finding.GetProperty("evidence").GetString().Should().Contain(words);
        }

        var payment = found.Single(f => Code(f) == "VCH-PAID-SHORT").GetProperty("records").EnumerateArray().Single(r => r.GetProperty("kind").GetString() == "SubsidyPayment");
        payment.GetProperty("label").GetString().Should().StartWith(voucher.Holders[1].LastName);
    }

    [Fact]
    public async Task A_bill_marked_paid_and_its_lines_not_is_found_and_called_a_bill_once()
    {
        var voucher = await VoucherSchool.OpenAsync(host);
        var school = voucher.School;
        await ShouldBeAsync(await school.UpdateAsync(school.Registrar, voucher.Bill, ("PaidOn", "2027-10-08")), HttpStatusCode.OK);

        var report = await CheckAsync(school.Auditor);

        var found = Mistakes(report).Should().ContainSingle().Subject;
        Code(found).Should().Be("VCH-NOT-MARKED-PAID");
        found.GetProperty("problem").GetString().Should().Be("Bill SAMPLE-1 is marked paid, and 2 of its 2 lines are not.");
        report.GetRawText().Should().NotContainEquivalentOf("bill bill ").And.NotContainEquivalentOf("billing bill ");
    }

    [Theory]
    [InlineData("2027-09-20", null)]
    [InlineData("2027-09-10", "VCH-ENROLMENT-CANCELLED")]
    public async Task An_enrolment_that_was_cancelled_is_judged_by_the_day_of_the_cut_off(string on, string? code)
    {
        var voucher = await VoucherSchool.OpenAsync(host);
        var school = voucher.School;
        await ShouldBeAsync(await StepAsync(school.Registrar, voucher.Holders[0].Enrolment, "Cancelled", on, "Sample"), HttpStatusCode.OK);

        var found = Mistakes(await CheckAsync(school.Auditor));

        found.Select(Code).Should().Equal(code is null ? [] : [code]);
        found.Select(f => f.GetProperty("evidence").GetString()).Should().NotContain(e => e!.Contains("never became"));
    }

    [Fact]
    public async Task Charges_typed_without_a_fee_are_said_to_point_at_none()
    {
        var voucher = await VoucherSchool.OpenAsync(host);
        var school = voucher.School;
        var enrolment = voucher.Holders[0].Enrolment;
        var lines = (await StatementOfAsync(school, voucher.Holders[0].Learner)).GetProperty("lines").EnumerateArray().Where(l => l.GetProperty("kind").GetString() == "Charge").ToList();
        lines.Should().HaveCount(2);
        foreach (var line in lines)
        {
            var amount = line.GetProperty("amount").GetDecimal();
            await school.AddAsync(school.Cashier, SchoolTypes.LedgerEntry, Entry(enrolment, "void", amount, line.GetProperty("entryId").GetGuid(), "Sample reason"));
            await school.AddAsync(school.Cashier, SchoolTypes.LedgerEntry, Entry(enrolment, "charge", amount));
        }

        var found = Mistakes(await CheckAsync(school.Auditor)).Should().ContainSingle().Subject;

        Code(found).Should().Be("VCH-CHARGES-NOT-LINKED");
        Severity(found).Should().Be("Warning");
        found.GetProperty("evidence").GetString().Should().Contain("PHP 21,500.15 of the charges is not linked to a fee");
    }

    [Fact]
    public async Task The_day_a_paper_came_in_reaches_the_check()
    {
        var voucher = await VoucherSchool.OpenAsync(host);
        var school = voucher.School;
        async Task ReceivedAsync(int holder, string on)
        {
            var paper = (await ListIdsAsync(school.Auditor, SchoolTypes.LearnerDocument, $"&filter[Learner][eq]={voucher.Holders[holder].Learner}")).Should().ContainSingle().Subject;
            await ShouldBeAsync(await school.UpdateAsync(school.Registrar, paper, ("ReceivedOn", on)), HttpStatusCode.OK);
        }

        await ReceivedAsync(0, "2027-10-05");
        await ReceivedAsync(1, "2027-10-20");

        var found = Mistakes(await CheckAsync(school.Auditor));

        found.Select(Code).Should().BeEquivalentTo("VCH-PAPER-AFTER-BILL", "VCH-DATE-NOT-POSSIBLE");
        Records(found.Single(f => Code(f) == "VCH-PAPER-AFTER-BILL")).Should().Contain(("Learner", voucher.Holders[0].Learner.ToString()));
        Records(found.Single(f => Code(f) == "VCH-DATE-NOT-POSSIBLE")).Should().Contain(("Learner", voucher.Holders[1].Learner.ToString()));
    }

    [Fact]
    public async Task A_learner_another_school_already_billed_is_found()
    {
        var voucher = await VoucherSchool.OpenAsync(host);
        var school = voucher.School;
        var record = await school.AddAsync(school.Registrar, SchoolTypes.TransferRecord, new
        {
            voucher.Holders[1].Learner, OtherSchoolId = "SAMPLE-9", LastSchoolYear = 2027, GradeLevel = 7, Program = "SAMPLE-VOUCHER",
        });

        var unknown = await CheckAsync(school.Auditor);
        await ShouldBeAsync(await school.UpdateAsync(school.Registrar, record, ("BilledThere", true)), HttpStatusCode.OK);
        var found = Mistakes(await CheckAsync(school.Auditor)).Should().ContainSingle().Subject;

        Mistakes(unknown).Should().BeEmpty();
        Findings(unknown).Should().Contain(f => f.GetProperty("problem").GetString()!.StartsWith("Nobody can tell yet whether another school also billed"));
        Code(found).Should().Be("VCH-BILLED-BY-TWO-SCHOOLS");
        Records(found).Should().Contain(("TransferRecord", record.ToString())).And.Contain(("Learner", voucher.Holders[1].Learner.ToString()));
    }

    [Fact]
    public async Task A_paper_only_higher_grades_need_is_asked_of_them_alone()
    {
        var voucher = await VoucherSchool.OpenAsync(host);
        var school = voucher.School;
        var programme = (await ListIdsAsync(school.Auditor, SchoolTypes.VoucherProgramme)).Should().ContainSingle().Subject;
        var term = await school.AddAsync(school.Principal, SchoolTypes.ProgrammeTerm, new
        {
            Programme = programme, Term = "required-document", Text = "sample-certificate", Yes = false, FromGrade = 8, SourceStatus = "school-policy", SourceTitle = "Sample rule",
        });

        var notYet = await CheckAsync(school.Auditor);
        await ShouldBeAsync(await school.UpdateAsync(school.Principal, term, ("FromGrade", 7)), HttpStatusCode.OK);
        var now = Mistakes(await CheckAsync(school.Auditor));

        Mistakes(notYet).Should().BeEmpty("nobody billed is in Grade 8");
        now.Select(Code).Should().Equal("VCH-DOCUMENTS-MISSING", "VCH-DOCUMENTS-MISSING");
        now[0].GetRawText().Should().Contain("sample certificate");
    }

    [Fact]
    public async Task Records_the_school_should_have_and_did_not_enter_are_said_to_be_missing()
    {
        var school = await TestSchool.OpenAsync(host);
        var application = school.ApplicationData(await school.AddLearnerAsync());
        application["Origin"] = "transferred-in";
        await school.AddAsync(school.Registrar, SchoolTypes.Enrolment, application);
        await school.AddAsync(school.Registrar, SchoolTypes.BillingStatement, new { SchoolYear = school.Year, Program = VoucherSchool.Programme, Number = "SAMPLE-1" });

        var said = Findings(await CheckAsync(school.Auditor)).Select(f => f.GetProperty("problem").GetString()!).ToList();

        said.Should().Contain(p => p.StartsWith("The billing summary by grade") && p.Contains("has not been supplied"))
            .And.Contain(p => p.StartsWith("Transfer records from other schools") && p.Contains("have not been supplied"));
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

        // The same enrolment and section in another school, which no save would take.
        var other = await TestSchool.OpenAsync(host);
        var present = await other.AddAsync(other.Teacher, SchoolTypes.AttendanceDay, new { Enrolment = await other.EnrolAsync(await other.AddLearnerAsync()), other.Section, Day = "2027-07-20", Mark = "present" });
        await using (var db = new NpgsqlConnection(host.ConnectionString))
        {
            await db.OpenAsync(Ct);
            await using var same = new NpgsqlCommand(
                "update mt_doc_contents set data = jsonb_set(jsonb_set(data, '{Data,Enrolment}', to_jsonb(@enrolment)), '{Data,Section}', to_jsonb(@section)) where id = @id", db);
            same.Parameters.AddWithValue("enrolment", enrolment.ToString());
            same.Parameters.AddWithValue("section", school.Section.ToString());
            same.Parameters.AddWithValue("id", present);
            (await same.ExecuteNonQueryAsync(Ct)).Should().Be(1);
        }

        var found = Findings(await CheckAsync(school.Principal)).Where(f => Severity(f) == "Error").ToList();

        found.Should().Contain(f => Code(f) == "VCH-NEVER-ATTENDED")
            // Ten in July on the learner's own rows, and three in August and September that the section filed.
            .Which.GetProperty("evidence").GetString().Should().Contain("No day present is recorded in 13 school days");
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

    private static async Task<(Guid Credit, Guid Reversal)> TakeBackCreditAsync(VoucherSchool voucher, int holder)
    {
        var school = voucher.School;
        var credit = (await StatementOfAsync(school, voucher.Holders[holder].Learner)).GetProperty("lines").EnumerateArray()
            .Single(l => l.GetProperty("kind").GetString() == "SubsidyCredit").GetProperty("entryId").GetGuid();
        return (credit, await school.AddAsync(school.Cashier, SchoolTypes.LedgerEntry, Entry(voucher.Holders[holder].Enrolment, "void", Grant, credit, "Sample reason")));
    }

    private static async Task AddGrantAsync(TestSchool school, string programme, string certificate) =>
        await school.AddAsync(school.Registrar, SchoolTypes.SubsidyGrant, new
        {
            Enrolment = await school.ApplyAsync(await school.AddLearnerAsync($"Halimbawa {programme}")), Program = programme, CertificateNumber = certificate, Amount = 9000, Status = "active",
        });

    private static (int Grants, int Billings, int Lines, int Enrolments) Checked(JsonElement report)
    {
        var read = report.GetProperty("checked");
        return (read.GetProperty("grants").GetInt32(), read.GetProperty("billings").GetInt32(), read.GetProperty("billingLines").GetInt32(), read.GetProperty("enrolments").GetInt32());
    }

    private static IReadOnlyList<JsonElement> Mistakes(JsonElement report) => [.. Findings(report).Where(f => Severity(f) != "Info")];

    private static string? Label(JsonElement finding, string kind) =>
        finding.GetProperty("records").EnumerateArray().First(r => r.GetProperty("kind").GetString() == kind).GetProperty("label").GetString();

    private static string Code(JsonElement finding) => finding.GetProperty("code").GetString()!;

    private static string Severity(JsonElement finding) => finding.GetProperty("severity").GetString()!;

    private static IReadOnlyList<(string, string)> Records(JsonElement finding) =>
        [.. finding.GetProperty("records").EnumerateArray().Select(r => (r.GetProperty("kind").GetString()!, r.GetProperty("id").GetString()!))];
}
