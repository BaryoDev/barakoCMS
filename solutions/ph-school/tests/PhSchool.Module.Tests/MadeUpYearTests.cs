using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;
using PhSchool.Module.ContentTypes;
using Xunit;
using static PhSchool.Module.Tests.FormCalls;
using static PhSchool.Module.Tests.MadeUpYear;
using static PhSchool.Module.Tests.TestSchool;
using static PhSchool.Module.Tests.YearSchool;

namespace PhSchool.Module.Tests;

/// <summary>
/// Two made-up schools go through the whole of 2027-28 over HTTP, with the clock of the server on the day of each step.
/// Every grade below was worked out by hand from the scores, and every balance is compared with <see cref="AccountBook"/>,
/// which adds up what was sent and uses nothing of the product.
/// </summary>
/// <remarks>
/// Molave has Alpa, who pays on time and gets the awards. Beta, who holds a voucher. Bagsak, who fails Mathematics and
/// passes after the Summer Remedial Class. Alis, who leaves in August. Lipat, who moves to Yakal in the second term.
/// Yakal has Delta, whose first term is corrected after the card went out, and Huli, who comes in November.
/// </remarks>
[Collection(nameof(SchoolCollection))]
public class MadeUpYearTests(SchoolHost host)
{
    private static readonly string[] Months = ["2027-06-12", "2027-06-30", "2027-08-31", "2027-10-31", "2027-12-31", "2028-06-10"];

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Two_schools_go_from_enrolment_to_the_forms_of_the_end_of_the_year()
    {
        using var year = await OpenAsync(host);
        await EnrolmentAsync(year);
        await FirstTermAsync(year);
        await SecondTermAsync(year);
        await ThirdTermAsync(year);
        await EndOfYearAsync(year);
        await FormsAsync(year);
        await MoneyAsync(year);
        await AnotherSchoolAsync(year);
    }

    private static async Task EnrolmentAsync(MadeUpYear year)
    {
        var school = year.School;
        year.It_is("2027-06-10");
        foreach (var (name, sex, section) in new[]
        {
            ("Alpa", "female", Molave), ("Beta", "male", Molave), ("Bagsak", "male", Molave), ("Alis", "male", Molave), ("Lipat", "male", Molave), ("Delta", "female", Yakal),
        })
        {
            await year.ApplyAsync(name, sex, section);
        }

        await school.AddAsync(school.Registrar, SchoolTypes.SubsidyGrant, new
        {
            Enrolment = year.Enrolments["Beta"], Program = VoucherSchool.Programme, CertificateNumber = "SAMPLE-CERT-1", Amount = VoucherSchool.Grant, Status = "active",
        });
        await year.ChargeAsync("2027-06-10", year.Vouchers.Plan, ["Alpa", "Beta", "Bagsak", "Alis", "Lipat", "Delta"]);
        year.Book.Subsidy(year.Learners["Beta"], "2027-06-10", 9_000_25);

        year.It_is("2027-06-15");
        foreach (var name in year.Enrolments.Keys)
        {
            await year.ComeInAsync(name, "2027-06-14", "2027-06-15");
        }

        var lis = await ReadAsync(school.Registrar, "/api/schools/lis/check?schoolYear=2027");
        lis.GetProperty("learners").GetInt32().Should().Be(6);
        lis.GetProperty("items").EnumerateArray().Select(f => f.GetRawText()).Should().BeEmpty("everything the LIS asks for is there");
    }

    private static async Task FirstTermAsync(MadeUpYear year)
    {
        var school = year.School;
        string[] all = ["Alpa", "Beta", "Bagsak", "Lipat"];
        await year.AttendAsync(Molave, "2027-06-15", [.. all, "Alis"]);
        await year.AttendAsync(Yakal, "2027-06-15", ["Delta"]);
        await year.PayAsync("Alpa", "2027-06-20", 2_000_00);
        var wrong = await year.PayAsync("Beta", "2027-06-20", 5_000_00);
        await year.PayAsync("Alis", "2027-06-20", 3_000_00);
        await year.PayAsync("Lipat", "2027-06-20", 21_600_15);
        await year.VoidAsync("Beta", wrong, "2027-06-25", 5_000_00);
        await year.PayAsync("Beta", "2027-06-25", 500_00);
        await year.RefundAsync("Lipat", "2027-07-01", 100_00);

        await year.AttendAsync(Molave, "2027-07-01", [.. all, "Alis"], "Alis");
        await year.AttendAsync(Yakal, "2027-07-01", ["Delta"]);
        await school.AddAsync(school.HealthOfficer, SchoolTypes.HealthRecord, new { Enrolment = year.Enrolments["Alpa"], MeasuredOn = "2027-07-01", WeightKg = 41.5, HeightCm = 145 });
        await year.GiveWorkAsync(Molave, 1, "2027-07-01");
        await year.GiveWorkAsync(Yakal, 1, "2027-07-01");
        await year.PayAsync("Alpa", "2027-07-15", 6_500_05);
        await year.PayAsync("Beta", "2027-07-15", 7_499_90);
        await year.PayAsync("Bagsak", "2027-07-15", 1);

        await year.AttendAsync(Molave, "2027-08-02", [.. all, "Alis"]);
        await year.AttendAsync(Yakal, "2027-08-02", ["Delta"]);
        await year.PayAsync("Alpa", "2027-08-15", 6_500_05);
        year.It_is("2027-08-16");
        await year.StepAsync("Alis", "TransferredOut", "2027-08-16", "Sample reason");
        await year.DiscountAsync("Alis", "2027-08-20", 10_000_00);
        await year.AttendAsync(Molave, "2027-09-01", all);
        await year.AttendAsync(Yakal, "2027-09-01", ["Delta"]);

        year.It_is("2027-09-09");
        await year.ScoreAsync(Molave, English, 1, "Alpa", 19, 28, 48, 28, 27, 46);
        await year.ScoreAsync(Molave, Mathematics, 1, "Alpa", 18, 27, 46, 27, 27, 44);
        await year.ScoreAsync(Molave, English, 1, "Beta", 15, 22, 40, 22, 23, 38);
        await year.ScoreAsync(Molave, Mathematics, 1, "Beta", 14, 20, 39, 20, 21, 36);
        await year.ScoreAsync(Molave, English, 1, "Lipat", 16, 25, 43, 25, 24, 42);
        await year.ScoreAsync(Molave, Mathematics, 1, "Lipat", 15, 23, 41, 23, 24, 39);
        await year.ScoreAsync(Molave, English, 1, "Bagsak", 15, 22, 40, 22, 23, 38);
        await year.ScoreAsync(Molave, Mathematics, 1, "Bagsak", 10, 16, 36, 17, 16, 31);
        await year.ScoreAsync(Yakal, English, 1, "Delta", 17, 26, 44, 26, 25, 43);
        await year.ScoreAsync(Yakal, Mathematics, 1, "Delta", 16, 25, 43, 24, 25, 42);
        year.It_is("2027-09-10");
        await year.LockAsync(Molave, 1);
        await year.LockAsync(Yakal, 1);
        foreach (var (name, english, mathematics) in new[] { ("Alpa", "94", "91"), ("Beta", "77", "74"), ("Lipat", "84", "80"), ("Bagsak", "77", "64"), ("Delta", "87", "84") })
        {
            var card = (await year.IssueCardAsync(name, 1)).GetProperty("card");
            Texts(RowOf(card, English), "terms").Should().Equal([english, "", ""], name);
            Texts(RowOf(card, Mathematics), "terms").Should().Equal([mathematics, "", ""], name);
            card.GetProperty("generalAverage").GetString().Should().BeNullOrEmpty(name);
        }

        await CorrectionAsync(year);
    }

    /// <summary>One score of Delta was read wrong. The card that went out stays, and the next one says what it replaces.</summary>
    private static async Task CorrectionAsync(MadeUpYear year)
    {
        year.It_is("2027-09-15");
        await year.PayAsync("Alpa", "2027-09-15", 6_500_05);
        await year.ReopenAsync(Yakal, 1, Mathematics);
        await year.CorrectAsync(Yakal, Mathematics, 1, "Delta", item: 2, was: 43, now: 45);
        await year.LockAsync(Yakal, 1, Mathematics);

        var issued = (await ReadAsync(year.School.Auditor, $"/api/schools/enrolments/{year.Enrolments["Delta"]}/report-cards")).GetProperty("issued").EnumerateArray().Should().ContainSingle().Subject;
        Texts(RowOf(issued.GetProperty("card"), Mathematics), "terms")[0].Should().Be("84");
        issued.GetProperty("differences").EnumerateArray().Select(d => $"{d.GetProperty("where")} {d.GetProperty("was")} {d.GetProperty("now")}").Should().Equal("Mathematics, term 1 84 86");
        Texts(RowOf((await year.IssueCardAsync("Delta", 1)).GetProperty("card"), Mathematics), "terms")[0].Should().Be("86");
    }

    private static async Task SecondTermAsync(MadeUpYear year)
    {
        var school = year.School;
        await VoucherBillAsync(year);
        string[] all = ["Alpa", "Beta", "Bagsak"];
        await year.AttendAsync(Molave, "2027-10-04", [.. all, "Lipat"], "Bagsak");
        await year.AttendAsync(Yakal, "2027-10-04", ["Delta"]);
        await year.GiveWorkAsync(Molave, 2, "2027-10-04");
        await year.ScoreAsync(Molave, English, 2, "Lipat", 1, 1, 1, 1, 1, 1);

        year.It_is("2027-11-02");
        await LateComerAsync(year);
        await year.AttendAsync(Molave, "2027-11-08", [.. all, "Lipat"]);
        await year.AttendAsync(Yakal, "2027-11-08", ["Delta", "Huli"]);
        year.It_is("2027-11-15");
        await ShouldBeAsync(await school.UpdateAsync(school.Registrar, year.Enrolments["Lipat"], ("Section", year.Sections[Yakal]), ("MovedOn", "2027-11-15")), HttpStatusCode.OK);
        await year.PayAsync("Beta", "2027-11-30", 9_000_25, VoucherSchool.Programme);
        await year.PayAsync("Huli", "2027-11-30", 10_000_00);
        await year.AttendAsync(Molave, "2027-12-01", all);
        await year.AttendAsync(Yakal, "2027-12-01", ["Delta", "Huli", "Lipat"]);
        await year.AttendAsync(Molave, "2027-12-02", all);
        await year.AttendAsync(Yakal, "2027-12-02", ["Delta", "Huli", "Lipat"]);
        await year.GiveWorkAsync(Yakal, 2, "2027-12-01");

        year.It_is("2027-12-16");
        await year.ScoreAsync(Molave, English, 2, "Alpa", 20, 29, 47, 29, 28, 47);
        await year.ScoreAsync(Molave, Mathematics, 2, "Alpa", 19, 28, 46, 26, 28, 45);
        await year.ScoreAsync(Molave, English, 2, "Beta", 16, 24, 41, 23, 24, 40);
        await year.ScoreAsync(Molave, Mathematics, 2, "Beta", 15, 23, 40, 22, 22, 37);
        await year.ScoreAsync(Molave, English, 2, "Bagsak", 15, 23, 40, 22, 22, 37);
        await year.ScoreAsync(Molave, Mathematics, 2, "Bagsak", 11, 17, 35, 16, 17, 32);
        await year.ScoreAsync(Yakal, English, 2, "Lipat", 15, 24, 42, 24, 25, 41);
        await year.ScoreAsync(Yakal, Mathematics, 2, "Lipat", 14, 22, 40, 21, 23, 38);
        await year.ScoreAsync(Yakal, English, 2, "Delta", 18, 26, 45, 26, 26, 44);
        await year.ScoreAsync(Yakal, Mathematics, 2, "Delta", 17, 25, 44, 25, 25, 43);
        await year.ScoreAsync(Yakal, English, 2, "Huli", 15, 23, 41, 23, 23, 39);
        await year.ScoreAsync(Yakal, Mathematics, 2, "Huli", 14, 21, 40, 21, 22, 37);
        await year.DecideMoveAsync("Lipat", Yakal, English, 2, "this-section");
        year.It_is("2027-12-17");
        await year.LockAsync(Molave, 2);
        await year.LockAsync(Yakal, 2);
        await CardsShouldSayAsync(year, 2, ("Alpa", "94 95", "91 92"), ("Beta", "77 81", "74 77"), ("Bagsak", "77 77", "64 64"), ("Lipat", "84 82", "80 77"), ("Delta", "87 89", "86 86"), ("Huli", "82* 79", "82* 76"));
    }

    private static async Task VoucherBillAsync(MadeUpYear year)
    {
        var (school, vouchers) = (year.School, year.Vouchers);
        year.It_is("2027-10-01");
        var line = await vouchers.AddLineAsync(year.Learners["Beta"], "999900000002", "SAMPLE-CERT-1");
        await school.AddAsync(school.Registrar, SchoolTypes.BillingSummaryLine, new { Statement = vouchers.Bill, GradeLevel = 7, Learners = 1, Total = VoucherSchool.Grant });

        var clean = await VoucherSchool.CheckAsync(school.Auditor);
        (clean.GetProperty("errors").GetInt32(), clean.GetProperty("warnings").GetInt32()).Should().Be((0, 0), clean.GetRawText());
        // The same learner billed again by mistake is found, and is right again once the line is gone.
        var twice = await vouchers.AddLineAsync(year.Learners["Beta"], "999900000002", "SAMPLE-CERT-1");
        (await VoucherSchool.CheckAsync(school.Auditor)).GetProperty("errors").GetInt32().Should().BePositive();
        await ShouldBeAsync(await school.UpdateAsync(school.Registrar, twice, ("Status", "cancelled")), HttpStatusCode.OK);
        (await VoucherSchool.CheckAsync(school.Auditor)).GetProperty("errors").GetInt32().Should().Be(0);
        line.Should().NotBeEmpty();
    }

    /// <summary>Huli comes from another school with the grades of the first term, which is locked here already.</summary>
    private static async Task LateComerAsync(MadeUpYear year)
    {
        var school = year.School;
        await year.ApplyAsync("Huli", "female", Yakal, "transferred-in");
        await school.AddAsync(school.Registrar, SchoolTypes.TransferRecord, new { Learner = year.Learners["Huli"], OtherSchoolId = "SAMPLE-9", LastSchoolYear = 2027, GradeLevel = 7, BilledThere = false });
        await year.ChargeAsync("2027-11-02", null, ["Huli"]);
        await year.ComeInAsync("Huli", "2027-11-02", "2027-11-08");
        await year.DiscountAsync("Huli", "2027-11-02", 5_375_04);
        foreach (var area in new[] { English, Mathematics })
        {
            await year.ReopenAsync(Yakal, 1, area);
            await school.AddAsync(school.Registrar, SchoolTypes.OutsideGrade, new
            {
                Class = year.ClassOf(Yakal, area), Term = year.Terms[0], Enrolment = year.Enrolments["Huli"], School = "Sample Other School", Grade = 82, Evidence = "Sample report card",
            });
        }

        await year.LockAsync(Yakal, 1);
    }

    private static async Task ThirdTermAsync(MadeUpYear year)
    {
        foreach (var (section, learners) in new[] { (Molave, new[] { "Alpa", "Beta", "Bagsak" }), (Yakal, ["Delta", "Huli", "Lipat"]) })
        {
            foreach (var day in new[] { "2028-01-10", "2028-02-01", "2028-03-01", "2028-03-30" })
            {
                await year.AttendAsync(section, day, learners);
            }

            year.It_is("2028-03-30");
            await year.GiveWorkAsync(section, 3, "2028-02-01");
        }

        await year.PayAsync("Bagsak", "2028-02-15", 333_33);
        await year.PayAsync("Bagsak", "2028-03-15", 666_66);
        year.It_is("2028-03-30");
        await year.ScoreAsync(Molave, English, 3, "Alpa", 18, 29, 49, 28, 29, 48);
        await year.ScoreAsync(Molave, Mathematics, 3, "Alpa", 19, 27, 47, 28, 27, 46);
        await year.ScoreAsync(Molave, English, 3, "Beta", 17, 24, 42, 24, 25, 40);
        await year.ScoreAsync(Molave, Mathematics, 3, "Beta", 16, 23, 41, 23, 24, 39);
        await year.ScoreAsync(Molave, English, 3, "Bagsak", 14, 22, 39, 21, 21, 37);
        await year.ScoreAsync(Molave, Mathematics, 3, "Bagsak", 12, 17, 36, 18, 17, 33);
        await year.ScoreAsync(Yakal, English, 3, "Lipat", 17, 25, 43, 25, 26, 43);
        await year.ScoreAsync(Yakal, Mathematics, 3, "Lipat", 16, 24, 42, 24, 24, 40);
        await year.ScoreAsync(Yakal, English, 3, "Delta", 18, 27, 45, 27, 26, 44);
        await year.ScoreAsync(Yakal, Mathematics, 3, "Delta", 17, 26, 44, 26, 25, 43);
        await year.ScoreAsync(Yakal, English, 3, "Huli", 16, 23, 41, 23, 24, 39);
        await year.ScoreAsync(Yakal, Mathematics, 3, "Huli", 15, 22, 40, 22, 22, 38);
        year.It_is("2028-03-31");
        await year.LockAsync(Molave, 3);
        await year.LockAsync(Yakal, 3);
        await CardsShouldSayAsync(year, 3, ("Alpa", "94 95 96", "91 92 93"), ("Beta", "77 81 83", "74 77 80"), ("Bagsak", "77 77 75", "64 64 66"), ("Lipat", "84 82 85", "80 77 82"), ("Delta", "87 89 89", "86 86 87"), ("Huli", "82* 79 80", "82* 76 77"));
    }

    private static async Task CardsShouldSayAsync(MadeUpYear year, int throughTerm, params (string Name, string English, string Mathematics)[] expected)
    {
        foreach (var (name, english, mathematics) in expected)
        {
            var card = (await year.IssueCardAsync(name, throughTerm)).GetProperty("card");
            string.Join(' ', Texts(RowOf(card, English), "terms")).Trim().Should().Be(english, name);
            string.Join(' ', Texts(RowOf(card, Mathematics), "terms")).Trim().Should().Be(mathematics, name);
        }
    }

    private static async Task EndOfYearAsync(MadeUpYear year)
    {
        var school = year.School;
        // Alpa 285/3 and 276/3. Beta 241/3 and 231/3. Bagsak 229/3 and 194/3. Lipat 251/3 and 239/3. Delta 265/3 and 259/3. Huli 241/3 and 235/3.
        foreach (var (name, english, mathematics, average, remark) in new[]
        {
            ("Alpa", "95", "92", "94", "Promoted"), ("Beta", "80", "77", "79", "Promoted"), ("Bagsak", "76", "65", "71", "For the Summer Remedial Class: Mathematics"),
            ("Lipat", "84", "80", "82", "Promoted"), ("Delta", "88", "86", "87", "Promoted"), ("Huli", "80", "78", "79", "Promoted"),
        })
        {
            var card = (await ReadAsync(school.Principal, $"/api/schools/enrolments/{year.Enrolments[name]}/report-card?throughTerm=3")).GetProperty("card");
            RowOf(card, English).GetProperty("final").GetString().Should().Be(english, name);
            RowOf(card, Mathematics).GetProperty("final").GetString().Should().Be(mathematics, name);
            card.GetProperty("generalAverage").GetString().Should().Be(average, name);
            card.GetProperty("remark").GetString().Should().Be(remark, name);
        }

        await school.AddAsync(school.Principal, SchoolTypes.AwardClearance, new { Enrolment = year.Enrolments["Alpa"], HasDerogatoryRecord = false });
        var awards = await ReadAsync(school.Principal, "/api/schools/awards?schoolYear=2027&gradeLevel=7");
        Names(awards.GetProperty("awardees")).Should().Equal("Alpa");
        awards.GetProperty("learningAreas").EnumerateArray().Select(a => $"{a.GetProperty("learningArea").GetString()} {a.GetProperty("grade")} {string.Join('+', Names(a.GetProperty("awardees")))}")
            .Should().BeEquivalentTo("English 95 Alpa", "Mathematics 92 Alpa");
        foreach (var name in new[] { "Alpa", "Beta", "Lipat", "Delta", "Huli" })
        {
            await year.StepAsync(name, "Completed", "2028-03-31");
        }

        year.It_is("2028-06-01");
        var mathematicsTaught = (await school.StoredAsync(year.ClassOf(Molave, Mathematics)))!.Data["Subject"];
        await school.AddAsync(school.Registrar, SchoolTypes.RemedialMark, new { Enrolment = year.Enrolments["Bagsak"], Subject = mathematicsTaught, Mark = 88, CompletedOn = "2028-05-30" });
        // (65 + 88) / 2 = 76.5, which is 77. The general average stays 71.
        var settled = (await year.IssueCardAsync("Bagsak", 3)).GetProperty("card");
        settled.GetProperty("remark").GetString().Should().Be("Promoted");
        settled.GetProperty("generalAverage").GetString().Should().Be("71");
        Texts(settled, "notes").Should().Contain(n => n.Contains("final grade 65, Summer Remedial Class 88, new final grade 77"));
        await year.StepAsync("Bagsak", "Completed", "2028-06-01");

        var listed = await ReadAsync(school.Auditor, "/api/schools/enrolments?schoolYear=2027");
        listed.GetProperty("counts").EnumerateArray().Where(c => c.GetProperty("count").GetInt32() > 0).Select(c => $"{c.GetProperty("status").GetString()} {c.GetProperty("count")}")
            .Should().Equal("TransferredOut 1", "Completed 6");
    }

    private static async Task FormsAsync(MadeUpYear year)
    {
        var school = year.School;
        var molave = $"sectionId={year.Sections[Molave]}";
        async Task<Dictionary<string, string>> OneAsync(string form, string query, bool ours) => (await DrawAsync(school, form, query, ours ? null : MadeUpBlank.Of(form))).Sheets.First(s => !s.Key.StartsWith("Nakatago", StringComparison.Ordinal)).Value;

        var sf1 = await OneAsync("sf1-school", molave, ours: true);
        sf1["C9"].Should().StartWith("Alis, Subok");
        sf1.Values.Should().Contain(v => v.StartsWith("T/O, last day 16 Aug 2027"));
        // In July all five are there, and Alis was absent on the only class day of the month.
        var sf2 = await OneAsync("sf2-school", $"{molave}&month=2027-07", ours: true);
        sf2.Should().Contain(new Dictionary<string, string> { ["N6"] = "School days: 1", ["AD23"] = "4", ["AE23"] = "1", ["AF23"] = "5", ["AB11"] = "1" });
        var sf4 = await OneAsync("sf4-school", "schoolYear=2027&month=2027-08", ours: true);
        var row = sf4.Single(c => c.Key[0] == 'B' && c.Key.Length < 4 && c.Value == Molave).Key[1..];
        (sf4[$"D{row}"], sf4[$"E{row}"], sf4[$"F{row}"]).Should().Be(("3", "1", "4"));
        (await OneAsync("sf3-school", molave, ours: true)).Values.Should().Contain(v => v.StartsWith("Beta, Subok"));
        (await DrawAsync(school, "sf7-school", "schoolYear=2027")).Sheets["SF7 personnel"].Values.Should().Contain($"Guro {Molave}").And.Contain($"Guro {Yakal}");

        var sf5 = await OneAsync("sf5", molave, ours: false);
        sf5.Should().Contain(new Dictionary<string, string>
        {
            ["F13"] = "71", ["G13"] = "PROMOTED", ["F14"] = "79", ["G14"] = "PROMOTED", ["F34"] = "94", ["G34"] = "PROMOTED", ["M15"] = "2", ["N15"] = "1", ["O15"] = "3", ["O19"] = "0",
        });
        (await OneAsync("sf6", "schoolYear=2027&gradeLevel=7", ours: false)).Should().Contain(new Dictionary<string, string> { ["C11"] = "3", ["D11"] = "3", ["E11"] = "6" });
        (await OneAsync("sf8", molave, ours: false)).Values.Should().Contain("41.5");
        // The grade of the first term came from Molave and the other two from Yakal.
        var sf10 = await OneAsync("sf10-jhs", $"learnerId={year.Learners["Lipat"]}", ours: false);
        sf10.Should().Contain(new Dictionary<string, string> { ["AJ27"] = "84", ["AJ28"] = "80", ["AJ40"] = "82", ["AP40"] = "PROMOTED" });
        (await OneAsync("lis-private-2015", "schoolYear=2027", ours: false)).Values.Should().Contain(["Alpa", "Huli", "999900000007"]);
    }

    private static async Task MoneyAsync(MadeUpYear year)
    {
        year.It_is("2028-06-10");
        await year.Book.ShouldEqualTheStatementsAsync(year.School, Months);

        // Written out by hand once more: what each family owes at the end, in centavos.
        var owes = year.Learners.ToDictionary(l => l.Key, l => year.Book.Of(l.Value, "2028-06-10"));
        owes.Should().HaveCount(7);
        owes.Select(o => (o.Key, o.Value.Family)).Should().BeEquivalentTo(new[]
        {
            ("Alpa", 0L), ("Beta", 4_500_00L), ("Bagsak", 20_500_15L), ("Alis", 8_500_15L), ("Lipat", 0L), ("Delta", 21_500_15L), ("Huli", 6_125_11L),
        });
        owes.Values.Should().OnlyContain(o => o.Subsidy == 0, "the programme paid what it took over");
        var release = await ReadAsync(year.School.Registrar, $"/api/schools/learners/{year.Learners["Delta"]}/release");
        release.GetProperty("reason").GetString().Should().NotBeEmpty("Delta paid nothing and had every card");
    }

    /// <summary>The other school has a Grade 1 learner with ratings, one centavo of credit, and a bill that is wrong.</summary>
    private async Task AnotherSchoolAsync(MadeUpYear first)
    {
        const string reading = "Reading";
        first.It_is("2027-06-14");
        var year = await StartAsync(host, 1, reading);
        var (school, book) = (year.School, new AccountBook());
        var enrolment = await year.EnrolAsync("Munti");
        var learner = Guid.Parse((await school.StoredAsync(enrolment))!.Data["Learner"].ToString()!);
        book.Charge(learner, "2027-06-15", 1_000_50);
        first.It_is("2027-06-25");
        await ShouldBeAsync(await school.Cashier.PostAsJsonAsync($"/api/schools/enrolments/{enrolment}/payments", new { amount = 1234.56m, paidOn = "2027-06-20" }, Ct), HttpStatusCode.OK);
        book.Paid(learner, "2027-06-20", 1_234_56);
        await ShouldBeAsync(await school.Cashier.PostAsJsonAsync($"/api/schools/enrolments/{enrolment}/refunds", new { amount = 234.05m, refundedOn = "2027-06-25", reason = "Sample overpayment" }, Ct), HttpStatusCode.OK);
        book.TakenBack(learner, "2027-06-25", 234_05);
        await book.ShouldEqualTheStatementsAsync(school, "2027-06-14", "2027-06-20", "2027-06-30");
        book.Of(learner, "2027-06-30").Should().Be((-1L, 0L, 3));

        first.It_is("2028-03-31");
        await year.AttendAsync(enrolment);
        foreach (var (term, code) in year.Terms.Zip(new[] { "D", "C", "B" }))
        {
            await school.AddAsync(school.Teacher, SchoolTypes.LearningRating, new { Class = year.Classes[reading], Term = term, Enrolment = enrolment, Code = code, Narrative = $"Sample narrative {code}." });
        }

        await school.AddAsync(school.Teacher, SchoolTypes.YearEndRating, new { Class = year.Classes[reading], Enrolment = enrolment, Code = "B" });
        await year.LockAsync();
        var card = JsonDocument.Parse(await ShouldBeAsync(await IssueAsync(school.Registrar, enrolment, 3), HttpStatusCode.OK)).RootElement.GetProperty("card");
        Texts(RowOf(card, reading), "terms").Should().Equal("D", "C", "B");
        RowOf(card, reading).GetProperty("final").GetString().Should().Be("B");
        card.GetProperty("generalAverage").GetString().Should().BeNullOrEmpty("ratings have no average");

        var vouchers = new VoucherSchool(school);
        await vouchers.EnterProgrammeAsync(1);
        await vouchers.AddLineAsync(learner, "999900000999", "SAMPLE-CERT-9");
        var found = await VoucherSchool.CheckAsync(school.Auditor);
        found.GetProperty("errors").GetInt32().Should().BePositive("a Grade 1 learner without a grant is on the bill");

        (await ReadAsync(school.Principal, "/api/schools/enrolments?schoolYear=2027")).GetProperty("totalItems").GetInt32().Should().Be(1);
        await ShouldBeAsync(await school.Cashier.GetAsync($"/api/schools/learners/{first.Learners["Alpa"]}/statement?schoolYear=2027", Ct), HttpStatusCode.NotFound);
        await ShouldBeAsync(await school.Registrar.GetAsync($"/api/schools/enrolments/{first.Enrolments["Alpa"]}/report-cards", Ct), HttpStatusCode.NotFound);
    }

    private static IEnumerable<string> Names(JsonElement learners) => learners.EnumerateArray().Select(l => l.GetProperty("displayName").GetString()!.Split(',')[0]);
}
