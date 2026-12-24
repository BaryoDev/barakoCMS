using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using barakoCMS.Models;
using FluentAssertions;
using Marten;
using PhSchool.Module.ContentTypes;
using PhSchool.Module.Forms;
using PhSchool.Rules.Forms.Workbooks;
using Xunit;
using static PhSchool.Module.Tests.SameAnswer;
using static PhSchool.Module.Tests.TestSchool;

namespace PhSchool.Module.Tests;

/// <summary>
/// Two schools whose entries have the same ids and point at each other the same way. Ids alone then keep
/// nothing apart, so a query that forgets which school asks answers with both.
/// </summary>
[Collection(nameof(SchoolCollection))]
public class TwinSchoolTests(SchoolHost host)
{
    private const string First = "Unangpaaralan";
    private const string Second = "Ikalawangpaaralan";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Two_schools_with_the_same_ids_each_read_only_their_own()
    {
        var one = await OpenAsync(host);
        var ids = await OneOfEach.AddAsync(one, First);
        var alone = await AnswersAsync(one, ids);
        alone.Should().HaveCountGreaterThan(40);
        string.Concat(alone.Values).Should().Contain(First);

        var two = await OpenAsync(host);
        await CopyAsync(one, two);
        var beside = await AnswersAsync(one, ids);
        var twin = await AnswersAsync(two, ids);

        foreach (var (asked, answer) in alone)
        {
            beside[asked].Should().Be(answer, "{0} answered so before the twin was there", asked);
            twin[asked].Should().NotContain(First, asked);
            twin[asked].Contains(Second).Should().Be(answer.Contains(First), asked);
        }
    }

    [Fact]
    public async Task Writing_to_an_entry_leaves_the_same_id_in_another_school_alone()
    {
        var one = await OpenAsync(host);
        var ids = await OneOfEach.AddAsync(one, First);
        var two = await OpenAsync(host);
        await CopyAsync(one, two);
        var before = await StoredAsync(two);
        before.Should().HaveCountGreaterThan(TypeCount);
        var (enrolment, learner) = (ids["enrolment"].Id, ids["learner"].Id);

        // Not PUT /api/contents/{id} and not an enrolment step, which save an update the same way: core asks Marten's MetadataForAsync for the version, which does not look at the
        // tenant, and then refuses the write as stale. It never writes to the other school.
        var written = new[]
        {
            await CreateAsync(one.Registrar, SchoolTypes.Guardian, new { Learner = learner, Name = "Sample Guardian Two" }),
            await one.Cashier.PostAsJsonAsync($"/api/schools/enrolments/{enrolment}/payments", new { amount = 1, paidOn = "2027-06-20" }, Ct),
            await one.Cashier.PostAsJsonAsync($"/api/schools/ledger/{ids["ledger-entry"].Id}/void", new { voidedOn = "2027-06-20", reason = "Sample" }, Ct),
        };

        foreach (var response in written)
        {
            response.IsSuccessStatusCode.Should().BeTrue(await response.Content.ReadAsStringAsync(Ct));
        }

        (await StoredAsync(two)).Should().Equal(before);
    }

    /// <summary>What a school is told, by everybody in it who may ask, for every way the module has of reading.</summary>
    private static async Task<Dictionary<string, string>> AnswersAsync(TestSchool school, IReadOnlyDictionary<string, (Guid Id, object Data, HttpClient By)> ids)
    {
        var (learner, answers) = (ids["learner"].Id, new Dictionary<string, string>());
        async Task Ask(string name, HttpClient by, string path, HttpContent? body = null)
        {
            var response = body is null ? await by.GetAsync(path, Ct) : await by.PostAsync(path, body, Ct);
            response.IsSuccessStatusCode.Should().BeTrue("{0} answered {1}", name, await response.Content.ReadAsStringAsync(Ct));
            answers[name] = response.Content.Headers.ContentType?.MediaType == "application/json"
                ? Plain(await response.Content.ReadAsStringAsync(Ct), Guid.NewGuid())
                : Written(await response.Content.ReadAsByteArrayAsync(Ct));
        }

        foreach (var type in SchoolTypeDefinitions.All().Select(t => t.Name).Where(t => t is not (SchoolTypes.HealthRecord or SchoolTypes.ReportCardIssue)))
        {
            await Ask($"list of {type}", school.Principal, $"/api/contents?contentType={type}&pageSize=100");
            await Ask($"entry of {type}", school.Principal, $"/api/contents/{ids[type].Id}");
        }

        await Ask("health", school.HealthOfficer, $"/api/schools/learners/{learner}/health");
        await Ask("record", school.Principal, $"/api/schools/learners/{learner}/record");
        await Ask("release", school.Principal, $"/api/schools/learners/{learner}/release?asOf=2027-09-01");
        await Ask("statement", school.Cashier, $"/api/schools/learners/{learner}/statement?schoolYear=2027&asOf=2027-09-01");
        await Ask("class list", school.Teacher, $"/api/schools/classes/{ids["class"].Id}/learners");
        await Ask("class grades", school.Teacher, $"/api/schools/classes/{ids["class"].Id}/grades?termId={ids["school-term"].Id}");
        await Ask("section grades", school.Teacher, $"/api/schools/sections/{ids["section"].Id}/grades");
        await Ask("awards", school.Principal, "/api/schools/awards?schoolYear=2027&gradeLevel=7");
        await Ask("card draft", school.Teacher, $"/api/schools/enrolments/{ids["enrolment"].Id}/report-card?throughTerm=1");
        await Ask("cards issued", school.Auditor, $"/api/schools/enrolments/{ids["enrolment"].Id}/report-cards");
        await Ask("card file", school.Auditor, $"/api/schools/report-cards/{ids["report-card-issue"].Id}/file");
        await Ask("staff", school.Registrar, "/api/schools/staff?pageSize=100");
        await Ask("section list", school.Principal, $"/api/schools/sections/{ids["section"].Id}/learners");
        await Ask("search", school.Principal, "/api/schools/learners/search", JsonContent.Create(new { text = "paaralan", schoolYear = 2027 }));
        await Ask("enrolments", school.Principal, "/api/schools/enrolments?schoolYear=2027");
        await Ask("names", school.Principal, $"/api/schools/learners/names?ids={learner}");
        await Ask("assistance", school.Auditor, "/api/schools/assistance?schoolYear=2027&asOf=2027-09-01");
        await Ask("voucher check", school.Auditor, "/api/schools/vouchers/check?schoolYear=2027&asOf=2027-10-15");
        await Ask("lis check", school.Registrar, "/api/schools/lis/check?schoolYear=2027");
        await Ask("increase", school.Auditor, "/api/schools/tuition-increase?schoolYear=2027");
        // The other forms are for grades that no section here has. They are read the same way, by the same loader.
        foreach (var form in new[] { "sf5", "sf8", "sf6", "sf10-jhs", "sf10-es" })
        {
            foreach (var action in new[] { "check", "fill" })
            {
                var blank = new ByteArrayContent(MadeUpBlank.Of(form));
                blank.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
                await Ask($"{form} {action}", school.Registrar, $"/api/schools/forms/{form}/{action}?sectionId={ids["section"].Id}&learnerId={learner}&schoolYear=2027", blank);
            }
        }

        return answers;
    }

    private static string Written(byte[] workbook) => string.Join('\n', WorkbookContents.Read(workbook).Sheets
        .SelectMany(s => s.Cells.OrderBy(c => c.Key.Row).ThenBy(c => c.Key.Column).Select(c => $"{s.Name}!{c.Key} {c.Value.Text} {c.Value.Number}")));

    /// <summary>Every entry of the first school again in the second, with other names and amounts and the second school's staff.</summary>
    private async Task CopyAsync(TestSchool from, TestSchool to)
    {
        await using var read = host.OpenSession(from.Slug);
        var entries = await read.Query<Content>().ToListAsync(Ct);
        entries.Should().HaveCountGreaterThan(TypeCount);
        var staff = new[] { (from.Teacher, to.Teacher), (from.Registrar, to.Registrar), (from.Principal, to.Principal) }
            .ToDictionary(p => UserIdOf(p.Item1).ToString(), p => UserIdOf(p.Item2).ToString());

        await using var write = host.OpenSession(to.Slug);
        write.DeleteWhere<Content>(c => c.Id != Guid.Empty);
        await write.SaveChangesAsync(Ct);
        foreach (var entry in entries)
        {
            foreach (var (field, value) in entry.Data.ToList())
            {
                entry.Data[field] = value switch
                {
                    string text when staff.TryGetValue(text, out var member) => member,
                    string text => text.Replace(First, Second, StringComparison.Ordinal),
                    decimal amount => amount + 1,
                    _ => value,
                };
            }

            write.Store(entry);
        }

        await write.SaveChangesAsync(Ct);
    }

    private async Task<Dictionary<Guid, string>> StoredAsync(TestSchool school)
    {
        await using var session = host.OpenSession(school.Slug);
        return (await session.Query<Content>().ToListAsync(Ct)).ToDictionary(c => c.Id, c => JsonSerializer.Serialize(c));
    }
}
