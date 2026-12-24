using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.RegularExpressions;
using FluentAssertions;
using PhSchool.Module.ContentTypes;
using PhSchool.Module.Forms;
using Xunit;
using static PhSchool.Module.Tests.TestSchool;

namespace PhSchool.Module.Tests;

[Collection(nameof(SchoolCollection))]
public partial class SchoolIsolationTests(SchoolHost host)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_school_cannot_reach_another_schools_learner_by_list_search_or_id()
    {
        var one = await OpenAsync(host);
        var two = await OpenAsync(host);
        var theirs = await one.AddLearnerAsync("Unangpaaralan");
        var ours = await two.AddLearnerAsync("Ikalawangpaaralan");

        (await ListIdsAsync(one.Registrar, SchoolTypes.Learner, "&search=Unangpaaralan")).Should().Equal(theirs);

        (await ListIdsAsync(two.Registrar, SchoolTypes.Learner)).Should().Equal(ours);
        (await ListIdsAsync(two.Registrar, SchoolTypes.Learner, "&search=Unangpaaralan")).Should().BeEmpty();
        foreach (var path in new[] { "", "/history" })
        {
            await ShouldBeAsync(await one.Registrar.GetAsync($"/api/contents/{theirs}{path}", Ct), HttpStatusCode.OK);
            await ShouldBeAsync(await two.Registrar.GetAsync($"/api/contents/{theirs}{path}", Ct), HttpStatusCode.NotFound);
        }

        var update = await two.Registrar.PutAsJsonAsync($"/api/contents/{theirs}", new { data = LearnerData("Binago") }, Ct);
        await ShouldBeAsync(update, HttpStatusCode.NotFound);
        (await one.StoredAsync(theirs))!.Data["LastName"].Should().Be("Unangpaaralan");
    }

    [Fact]
    public async Task A_school_cannot_point_an_entry_at_another_schools_learner()
    {
        var one = await OpenAsync(host);
        var two = await OpenAsync(host);
        var theirs = await one.AddLearnerAsync();

        var enrolment = await CreateAsync(two.Registrar, SchoolTypes.Enrolment, two.ApplicationData(theirs));
        var guardian = await CreateAsync(two.Registrar, SchoolTypes.Guardian, new { Learner = theirs, Name = "Sample Guardian" });
        var section = await CreateAsync(two.Registrar, SchoolTypes.Enrolment, two.ApplicationData(await two.AddLearnerAsync(), one.Section));

        await ShouldBeAsync(enrolment, HttpStatusCode.BadRequest);
        await ShouldBeAsync(guardian, HttpStatusCode.BadRequest);
        await ShouldBeAsync(section, HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task The_schools_own_endpoints_answer_404_for_another_schools_entries()
    {
        var one = await OpenAsync(host);
        var two = await OpenAsync(host);
        var learner = await one.AddLearnerAsync();
        var enrolment = await one.EnrolAsync(learner);
        var charge = (await ListIdsAsync(one.Cashier, SchoolTypes.LedgerEntry)).Should().ContainSingle().Subject;

        foreach (var path in new[]
        {
            $"/api/schools/learners/{learner}/record", $"/api/schools/classes/{one.Class}/learners",
            $"/api/schools/learners/{learner}/statement?schoolYear=2027",
        })
        {
            await ShouldBeAsync(await one.Principal.GetAsync(path, Ct), HttpStatusCode.OK);
            await ShouldBeAsync(await two.Principal.GetAsync(path, Ct), HttpStatusCode.NotFound);
        }

        await ShouldBeAsync(await StepAsync(two.Registrar, enrolment, "Completed", "2028-03-31"), HttpStatusCode.NotFound);
        await ShouldBeAsync(await two.Cashier.PostAsJsonAsync($"/api/schools/enrolments/{enrolment}/payments", new { amount = 1, paidOn = "2027-06-20" }, Ct), HttpStatusCode.NotFound);
        await ShouldBeAsync(await two.Cashier.PostAsJsonAsync($"/api/schools/ledger/{charge}/void", new { voidedOn = "2027-06-20", reason = "Sample" }, Ct), HttpStatusCode.NotFound);
    }

    /// <summary>Every type this version added, with one entry of school one and a reference to it that school two tries to use.</summary>
    [Fact]
    public async Task The_newer_records_of_a_school_cannot_be_read_counted_or_pointed_at_by_another()
    {
        var one = await OpenAsync(host);
        var two = await OpenAsync(host);
        var theirs = await AddNewerRecordsAsync(one);
        var ours = await AddNewerRecordsAsync(two);
        theirs.Should().HaveCount(4);

        foreach (var (type, their) in theirs)
        {
            var our = ours[type];
            foreach (var path in new[] { "", "/history" })
            {
                await ShouldBeAsync(await one.Principal.GetAsync($"/api/contents/{their.Id}{path}", Ct), HttpStatusCode.OK);
                await SameAsNothingAsync(two, id => two.Principal.GetAsync($"/api/contents/{id}{path}", Ct), their.Id, HttpStatusCode.NotFound);
            }

            var writer = type is SchoolTypes.TuitionIncrease or SchoolTypes.TuitionIncreaseUse ? two.Principal : two.Registrar;
            await SameAsNothingAsync(two, id => writer.PutAsJsonAsync($"/api/contents/{id}", new { data = Named(our.Data) }, Ct), their.Id, HttpStatusCode.NotFound);

            // The list and its count hold school two's own entry, whatever is asked for.
            var list = await ReadAsync(two.Principal, $"/api/contents?contentType={type}");
            list.GetProperty("totalItems").GetInt32().Should().Be(1, type);
            list.GetProperty("items")[0].GetProperty("id").GetGuid().Should().Be(our.Id, type);
            (await ListIdsAsync(two.Principal, type, $"&filter[{our.Points}][eq]={their.Data[our.Points]}")).Should().BeEmpty(type);

            // A reference to their entry answers as one to an entry that never was.
            var stolen = new Dictionary<string, object>(our.Data);
            await SameAsNothingAsync(
                two,
                id =>
                {
                    stolen[our.Points] = id;
                    return CreateAsync(writer, type, stolen);
                },
                (Guid)their.Data[our.Points],
                HttpStatusCode.BadRequest);
        }
    }

    [Fact]
    public async Task Forms_and_reports_say_nothing_of_another_school()
    {
        var one = await OpenAsync(host);
        var two = await OpenAsync(host);
        var learner = await one.AddLearnerAsync("Unangpaaralan");
        await one.EnrolAsync(learner);
        await AddNewerRecordsAsync(one);

        foreach (var action in new[] { "fill", "check" })
        {
            foreach (var (form, field, id) in new[] { ("sf5", "sectionId", one.Section), ("sf10-jhs", "learnerId", learner) })
            {
                Task<HttpResponseMessage> AskAsync(HttpClient caller, Guid target) => caller.PostAsync(
                    $"/api/schools/forms/{form}/{action}?{field}={target}", Blank(form), Ct);
                await ShouldBeAsync(await AskAsync(one.Registrar, id), HttpStatusCode.OK);
                await SameAsNothingAsync(two, target => AskAsync(two.Registrar, target), id, HttpStatusCode.NotFound);
            }
        }

        // An id of another kind of entry in the caller's own school is no way round either.
        await ShouldBeAsync(await two.Registrar.PostAsync($"/api/schools/forms/sf5/fill?sectionId={two.Class}", Blank("sf5"), Ct), HttpStatusCode.NotFound);

        var report = await ReadAsync(two.Principal, "/api/schools/tuition-increase?schoolYear=2027");
        report.GetProperty("isRecorded").GetBoolean().Should().BeFalse();
        report.GetProperty("uses").GetArrayLength().Should().Be(0);
        (await ReadAsync(one.Principal, "/api/schools/tuition-increase?schoolYear=2027")).GetProperty("used").GetDecimal().Should().Be(10m);
    }

    /// <summary>An entry of each newer type. <c>Points</c> is the field that refers to another entry.</summary>
    private static async Task<Dictionary<string, (Guid Id, Dictionary<string, object> Data, string Points)>> AddNewerRecordsAsync(TestSchool school)
    {
        var made = new Dictionary<string, (Guid, Dictionary<string, object>, string)>();
        async Task<Guid> Add(HttpClient by, string type, string points, Dictionary<string, object> data)
        {
            var id = await school.AddAsync(by, type, data);
            made[type] = (id, data, points);
            return id;
        }

        var bill = await school.AddAsync(school.Registrar, SchoolTypes.BillingStatement, new { SchoolYear = school.Year, Program = "sample-voucher", Number = "SAMPLE-1" });
        await Add(school.Registrar, SchoolTypes.BillingSummaryLine, "Statement", new() { ["Statement"] = bill, ["GradeLevel"] = 7, ["Learners"] = 1, ["Total"] = 5 });
        await Add(school.Registrar, SchoolTypes.TransferRecord, "Learner", new()
        {
            ["Learner"] = await school.AddLearnerAsync(), ["OtherSchoolId"] = "SAMPLE-9", ["LastSchoolYear"] = 2026, ["GradeLevel"] = 6,
        });
        var increase = await Add(school.Principal, SchoolTypes.TuitionIncrease, "SchoolYear", new() { ["SchoolYear"] = school.Year, ["AmountBroughtIn"] = 100 });
        await Add(school.Principal, SchoolTypes.TuitionIncreaseUse, "Increase", new() { ["Increase"] = increase, ["Use"] = "other", ["Amount"] = 10, ["Description"] = "Sample use" });
        return made;
    }

    /// <summary>The answer about another school's entry has to be the answer about one that never was, word for word.</summary>
    private static async Task SameAsNothingAsync(TestSchool asker, Func<Guid, Task<HttpResponseMessage>> ask, Guid theirs, HttpStatusCode expected)
    {
        var never = Guid.NewGuid();
        (await asker.StoredAsync(theirs)).Should().BeNull("it belongs to the other school");
        var about = await ShouldBeAsync(await ask(theirs), expected);
        var nothing = await ShouldBeAsync(await ask(never), expected);
        Plain(about, theirs).Should().Be(Plain(nothing, never));
    }

    private static string Plain(string body, Guid id) => TraceId().Replace(body.Replace(id.ToString(), "ID", StringComparison.OrdinalIgnoreCase), "TRACE");

    [GeneratedRegex("\"traceId\":\"[^\"]*\"")]
    private static partial Regex TraceId();

    private static ByteArrayContent Blank(string form)
    {
        var content = new ByteArrayContent(MadeUpBlank.Of(OfficialForms.Find(form)!.Map));
        content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        return content;
    }

    [Fact]
    public async Task A_token_for_one_school_does_not_open_another_by_naming_it()
    {
        var one = await OpenAsync(host);
        var two = await OpenAsync(host);
        var theirs = await one.AddLearnerAsync();

        using var request = new HttpRequestMessage(HttpMethod.Get, $"/api/contents/{theirs}");
        request.Headers.Add("X-Tenant", one.Slug);
        request.Headers.Authorization = two.Registrar.DefaultRequestHeaders.Authorization;
        var response = await host.CreateClient().SendAsync(request, Ct);

        response.IsSuccessStatusCode.Should().BeFalse();
        (await response.Content.ReadAsStringAsync(Ct)).Should().NotContain("Halimbawa");
    }

    [Fact]
    public async Task An_lrn_is_unique_in_a_school_and_free_in_another()
    {
        const string lrn = "999900000001";
        var one = await OpenAsync(host);
        var two = await OpenAsync(host);
        var first = await one.AddLearnerAsync("Una", lrn);
        var other = await one.AddLearnerAsync("Pangalawa", "999900000002");

        var duplicate = await CreateAsync(one.Registrar, SchoolTypes.Learner, LearnerData("Ulit", lrn));
        (await ShouldBeAsync(duplicate, HttpStatusCode.BadRequest)).Should().Contain("LRN").And.NotContain(lrn);
        await ShouldBeAsync(await one.UpdateAsync(one.Registrar, other, ("Lrn", lrn)), HttpStatusCode.BadRequest);
        await ShouldBeAsync(await one.UpdateAsync(one.Registrar, first, ("MiddleName", "Gitna")), HttpStatusCode.OK);

        await two.AddLearnerAsync("Una", lrn);
        await one.AddLearnerAsync("Walang numero");
        await one.AddLearnerAsync("Wala rin");
    }

    [Fact]
    public async Task One_batch_or_many_requests_at_once_cannot_store_an_lrn_twice()
    {
        var school = await OpenAsync(host);
        var step = new { op = "create", contentType = SchoolTypes.Learner, data = LearnerData("Sabay", "999900000003") };
        await ShouldBeAsync(await school.Registrar.PostAsJsonAsync("/api/contents/batch", new { steps = new[] { step, step } }, Ct), HttpStatusCode.BadRequest);
        (await ListIdsAsync(school.Registrar, SchoolTypes.Learner)).Should().BeEmpty();

        var sent = await Task.WhenAll(Enumerable.Range(0, 8)
            .Select(_ => CreateAsync(school.Registrar, SchoolTypes.Learner, LearnerData("Sabay", "999900000003"))));

        sent.Count(r => r.StatusCode == HttpStatusCode.OK).Should().Be(1);
        (await ListIdsAsync(school.Registrar, SchoolTypes.Learner)).Should().HaveCount(1);
    }

    [Theory]
    [InlineData("99990000000")]
    [InlineData("9999000000012")]
    [InlineData("99990000000A")]
    public async Task An_lrn_is_twelve_digits(string lrn)
    {
        var school = await OpenAsync(host);
        await ShouldBeAsync(await CreateAsync(school.Registrar, SchoolTypes.Learner, LearnerData("Mali", lrn)), HttpStatusCode.BadRequest);
    }
}
