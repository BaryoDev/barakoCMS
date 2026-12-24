using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using FastEndpoints;
using FluentAssertions;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using PhSchool.Module.ContentTypes;
using PhSchool.Module.Forms;
using PhSchool.Module.Roles;
using Xunit;
using static PhSchool.Module.Tests.SameAnswer;
using static PhSchool.Module.Tests.TestSchool;

namespace PhSchool.Module.Tests;

/// <summary>
/// Everything that takes an id, handed a real id of another school. The answer has to be the one a made-up
/// id gets, so it does not even say that the entry exists.
/// </summary>
[Collection(nameof(SchoolCollection))]
public class OtherSchoolIdTests(SchoolHost host)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <param name="Route">The method and route as the host knows them.</param>
    /// <param name="By">Somebody who may use the endpoint, so the id is what is refused.</param>
    private sealed record IdUse(string Route, HttpClient By, string Type, Func<HttpClient, Guid, Task<HttpResponseMessage>> Ask, HttpStatusCode Answer = HttpStatusCode.NotFound);

    [Fact]
    public async Task No_endpoint_of_the_module_knows_an_id_of_another_school()
    {
        var one = await OpenAsync(host);
        var two = await OpenAsync(host);
        var theirs = await OneOfEach.AddAsync(two);
        var ours = await OneOfEach.AddAsync(one);
        var uses = ModuleUses(one, await one.AssessedAsync(await one.AddLearnerAsync("Naghihintay")));
        uses.Select(u => u.Route).Distinct().Should().BeEquivalentTo(RoutesTakingAnId("/api/schools"), "each route that takes an id is tried here").And.HaveCountGreaterThan(8);

        foreach (var use in uses)
        {
            await SameAsNothingAsync(one, id => use.Ask(use.By, id), theirs[use.Type].Id, use.Answer, because: $"{use.Route} with a {use.Type}");

            // The registrar may not use all of them, and is told no more for it.
            var never = Guid.NewGuid();
            var about = await use.Ask(one.Registrar, theirs[use.Type].Id);
            var nothing = await use.Ask(one.Registrar, never);
            about.StatusCode.Should().Be(nothing.StatusCode).And.BeOneOf(HttpStatusCode.NotFound, HttpStatusCode.Forbidden, HttpStatusCode.BadRequest, HttpStatusCode.Conflict, use.Answer);
            Plain(await about.Content.ReadAsStringAsync(Ct), theirs[use.Type].Id).Should().Be(Plain(await nothing.Content.ReadAsStringAsync(Ct), never), use.Route);
        }
    }

    [Fact]
    public async Task No_reference_field_takes_an_id_of_another_school()
    {
        var one = await OpenAsync(host);
        var two = await OpenAsync(host);
        var theirs = await OneOfEach.AddAsync(two);
        var ours = await OneOfEach.AddAsync(one);
        var fields = SchoolTypeDefinitions.All().SelectMany(t => t.Fields.Where(f => f.Type == "reference").Select(f => (Type: t.Name, Field: f.Name, Shown: f.DisplayName, To: f.ReferenceType!))).ToList();
        fields.Should().HaveCountGreaterThan(35);
        fields.Select(f => f.To).Should().Contain(["learner", "class", "enrolment", "subsidy-grant", "school-year"]);

        foreach (var (type, field, shown, to) in fields)
        {
            var (id, data, by) = ours[type];
            var sent = Named(data).EnumerateObject().ToDictionary(p => p.Name, p => (object)p.Value);
            Dictionary<string, object> With(Guid target) => new(sent) { [field] = target };
            await SameAsNothingAsync(one, target => CreateAsync(by, type, With(target)), theirs[to].Id, HttpStatusCode.BadRequest, [field, shown], $"creating {type}.{field}");
            if (type != SchoolTypes.LedgerEntry)
            {
                var (answer, says) = GoesByTheRow(type, field) ? (HttpStatusCode.Forbidden, null) : (HttpStatusCode.BadRequest, new[] { field, shown });
                await SameAsNothingAsync(
                    one, target => by.PutAsJsonAsync($"/api/contents/{id}", new { data = With(target) }, Ct), theirs[to].Id, answer, says, $"updating {type}.{field}");
            }
        }
    }

    /// <summary>What a teacher may update goes by the class or section, so an unknown one is refused before the reference is looked up.</summary>
    private static bool GoesByTheRow(string type, string field) =>
        (type, field) is (SchoolTypes.ClassRecordItem, "Class") or (SchoolTypes.Score, "Class") or (SchoolTypes.AttendanceDay, "Section")
            or (SchoolTypes.LearningRating, "Class") or (SchoolTypes.YearEndRating, "Class")
        // Nobody updates these at all.
        || type is SchoolTypes.TermLock or SchoolTypes.TermReopening or SchoolTypes.ReportCardIssue;

    [Fact]
    public async Task No_route_for_one_entry_knows_an_id_of_another_school()
    {
        var one = await OpenAsync(host);
        var two = await OpenAsync(host);
        var theirs = await OneOfEach.AddAsync(two);
        var ours = await OneOfEach.AddAsync(one);
        var routes = AllRoutes().Where(r => r.Contains(" /api/contents/{", StringComparison.Ordinal) && r.Contains("/{id}", StringComparison.OrdinalIgnoreCase)).ToList();
        routes.Should().HaveCountGreaterThan(8).And.Contain(["GET /api/contents/{id}", "PUT /api/contents/{id}", "GET /api/contents/{id}/history"]);

        foreach (var route in routes)
        {
            var (method, path) = (route.Split(' ')[0], route.Split(' ')[1]);
            foreach (var type in new[] { "learner", "class", "enrolment", "subsidy-grant", "school-year", "transfer-record" })
            {
                foreach (var by in new[] { one.Registrar, one.Admin })
                {
                    Task<HttpResponseMessage> AskAsync(Guid id)
                    {
                        var at = path.Replace("{id}", id.ToString(), StringComparison.OrdinalIgnoreCase).Replace("{versionId}", "00000000-0000-0000-0000-000000000001").Replace("{linkId}", "00000000-0000-0000-0000-000000000001");
                        return by.SendAsync(new HttpRequestMessage(new HttpMethod(method), at) { Content = method is "GET" or "DELETE" ? null : JsonContent.Create(new { data = ours[type].Data, transition = "Assess" }) }, Ct);
                    }

                    var never = Guid.NewGuid();
                    var (about, nothing) = (await AskAsync(theirs[type].Id), await AskAsync(never));
                    about.StatusCode.Should().Be(nothing.StatusCode, "{0} {1}", route, type).And.BeOneOf(HttpStatusCode.NotFound, HttpStatusCode.Forbidden, HttpStatusCode.BadRequest);
                    Plain(await about.Content.ReadAsStringAsync(Ct), theirs[type].Id).Should().Be(Plain(await nothing.Content.ReadAsStringAsync(Ct), never), "{0} {1}", route, type);
                }
            }
        }
    }

    private static IEnumerable<IdUse> GradeUses(TestSchool school)
    {
        var (row, never) = (Guid.NewGuid(), Guid.NewGuid());
        Func<HttpClient, Guid, Task<HttpResponseMessage>> Scores(Func<Guid, (Guid Class, Guid Item, Guid Enrolment)> of) => (by, id) =>
        {
            var (taught, item, enrolment) = of(id);
            return by.PutAsJsonAsync($"/api/schools/classes/{taught}/scores", new { scores = new[] { new { itemId = item, enrolmentId = enrolment, points = 1 } } }, Ct);
        };
        const string scores = "PUT /api/schools/classes/{id}/scores";
        yield return new(scores, school.Teacher, "class", Scores(id => (id, row, never)));
        yield return new(scores, school.Teacher, "class-record-item", Scores(id => (school.Class, id, never)), HttpStatusCode.BadRequest);
        yield return new(scores, school.Teacher, "enrolment", Scores(id => (school.Class, row, id)), HttpStatusCode.BadRequest);
        yield return new("GET /api/schools/classes/{id}/grades", school.Principal, "class", (by, id) => by.GetAsync($"/api/schools/classes/{id}/grades", Ct));
        yield return new("GET /api/schools/classes/{id}/grades", school.Principal, "school-term", (by, id) => by.GetAsync($"/api/schools/classes/{school.Class}/grades?termId={id}", Ct));
        yield return new("GET /api/schools/classes/{id}/records", school.Principal, "class", (by, id) => by.GetAsync($"/api/schools/classes/{id}/records", Ct));
        yield return new("GET /api/schools/classes/{id}/records", school.Principal, "school-term", (by, id) => by.GetAsync($"/api/schools/classes/{school.Class}/records?termId={id}", Ct));
        yield return new("GET /api/schools/sections/{id}/grades", school.Principal, "section", (by, id) => by.GetAsync($"/api/schools/sections/{id}/grades", Ct));
        yield return new("GET /api/schools/sections/{id}/grades", school.Principal, "school-term", (by, id) => by.GetAsync($"/api/schools/sections/{school.Section}/grades?termId={id}", Ct));
        yield return new("GET /api/schools/enrolments/{id}/report-card", school.Teacher, "enrolment", (by, id) => by.GetAsync($"/api/schools/enrolments/{id}/report-card?throughTerm=1", Ct));
        yield return new("GET /api/schools/enrolments/{id}/report-cards", school.Principal, "enrolment", (by, id) => by.GetAsync($"/api/schools/enrolments/{id}/report-cards", Ct));
        yield return new("POST /api/schools/enrolments/{id}/report-cards", school.Registrar, "enrolment", (by, id) => YearSchool.IssueAsync(by, id, 1));
        yield return new("GET /api/schools/report-cards/{id}/file", school.Principal, "report-card-issue", (by, id) => by.GetAsync($"/api/schools/report-cards/{id}/file", Ct));
        foreach (var (what, type) in new[] { ("scores", "score"), ("attendance", "attendance-day"), ("ratings", "learning-rating"), ("year-end-ratings", "year-end-rating") })
        {
            yield return new($"POST /api/schools/{what}/{{id}}/clear", school.Teacher, type, (by, id) => by.PostAsJsonAsync($"/api/schools/{what}/{id}/clear", new { reason = "Sample" }, Ct));
        }

        foreach (var (step, body) in new[] { ("lock", (object?)null), ("reopening", new { reason = "Sample" }) })
        {
            var route = $"POST /api/schools/classes/{{id}}/terms/{{termId}}/{step}";
            Task<HttpResponseMessage> Send(HttpClient by, Guid taught, Guid term)
            {
                var path = $"/api/schools/classes/{taught}/terms/{term}/{step}";
                return body is null ? by.PostAsync(path, null, Ct) : by.PostAsJsonAsync(path, body, Ct);
            }

            yield return new(route, school.Principal, "class", (by, id) => Send(by, id, school.Term));
            yield return new(route, school.Principal, "school-term", (by, id) => Send(by, school.Class, id));
        }
    }

    private static List<IdUse> ModuleUses(TestSchool school, Guid assessed)
    {
        static Func<HttpClient, Guid, Task<HttpResponseMessage>> Get(string path) => (by, id) => by.GetAsync(string.Format(null, path, id), Ct);
        static Func<HttpClient, Guid, Task<HttpResponseMessage>> Fill(string form, string action, string field) => (by, id) =>
            by.PostAsync($"/api/schools/forms/{form}/{action}?{field}={id}&month=2027-07", Blank(form), Ct);
        static Task<HttpResponseMessage> Assess(HttpClient by, Guid? planId, params Guid[] leaveOut) =>
            by.PostAsJsonAsync("/api/schools/assessments", new { schoolYear = 2027, gradeLevel = 7, on = "2027-06-10", planId, leaveOut, dryRun = true }, Ct);

        var uses = new List<IdUse>
        {
            new("GET /api/schools/learners/{id}/record", school.Principal, "learner", Get("/api/schools/learners/{0}/record")),
            new("GET /api/schools/learners/{id}/statement", school.Cashier, "learner", Get("/api/schools/learners/{0}/statement?schoolYear=2027")),
            new("GET /api/schools/balances", school.Cashier, "section", Get("/api/schools/balances?schoolYear=2027&section={0}")),
            new("GET /api/schools/learners/{id}/release", school.Principal, "learner", Get("/api/schools/learners/{0}/release")),
            new("GET /api/schools/classes/{id}/learners", school.Principal, "class", Get("/api/schools/classes/{0}/learners")),
            new("POST /api/schools/enrolments/{id}/steps", school.Registrar, "enrolment", (by, id) => StepAsync(by, id, "Completed", "2028-03-31")),
            new("POST /api/schools/enrolments/{id}/steps", school.Registrar, "section", (by, id) => StepAsync(by, assessed, "Enrolled", "2027-06-14", sectionId: id), HttpStatusCode.BadRequest),
            new("POST /api/schools/enrolments/{id}/payments", school.Cashier, "enrolment", (by, id) => by.PostAsJsonAsync($"/api/schools/enrolments/{id}/payments", new { amount = 1, paidOn = "2027-06-20" }, Ct)),
            new("POST /api/schools/enrolments/{id}/refunds", school.Cashier, "enrolment", (by, id) => by.PostAsJsonAsync($"/api/schools/enrolments/{id}/refunds", new { amount = 1, refundedOn = "2027-06-20", reason = "Sample" }, Ct)),
            new("POST /api/schools/ledger/{id}/void", school.Cashier, "ledger-entry", (by, id) => by.PostAsJsonAsync($"/api/schools/ledger/{id}/void", new { voidedOn = "2027-06-20", reason = "Sample" }, Ct)),
            new("POST /api/schools/assessments", school.Cashier, "payment-plan", (by, id) => Assess(by, id), HttpStatusCode.Conflict),
            new("POST /api/schools/assessments", school.Cashier, "enrolment", (by, id) => Assess(by, null, id), HttpStatusCode.OK),
        };
        uses.AddRange(GradeUses(school));
        uses.Add(new("POST /api/schools/enrolments/{id}/undo-completion", school.Principal, "enrolment", (by, id) => by.PostAsJsonAsync($"/api/schools/enrolments/{id}/undo-completion", new { reason = "Sample" }, Ct)));
        uses.Add(new("GET /api/schools/staff", school.Principal, "class", Get("/api/schools/staff?ids={0}"), HttpStatusCode.OK));
        uses.Add(new("GET /api/schools/learners/names", school.Principal, "learner", Get("/api/schools/learners/names?ids={0}"), HttpStatusCode.OK));
        uses.Add(new("GET /api/schools/lis/check", school.Registrar, "section", Get("/api/schools/lis/check?sectionId={0}")));
        uses.Add(new("GET /api/schools/sections/{id}/learners", school.Principal, "section", Get("/api/schools/sections/{0}/learners")));
        uses.Add(new("GET /api/schools/sections/{id}/attendance", school.Principal, "section", Get("/api/schools/sections/{0}/attendance?from=2027-07-01&to=2027-07-31")));
        uses.Add(new("GET /api/schools/learners/{id}/health", school.HealthOfficer, "learner", Get("/api/schools/learners/{0}/health")));
        foreach (var form in OfficialForms.All.Where(f => f.FilledFrom is FormSubject.Section or FormSubject.Learner))
        {
            var (type, field) = form.FilledFrom == FormSubject.Section ? ("section", "sectionId") : ("learner", "learnerId");
            uses.AddRange(new[] { "fill", "check" }.Select(action => new IdUse($"POST /api/schools/forms/{{form}}/{action}", school.Registrar, type, Fill(form.Id, action, field))));
        }

        return uses;
    }

    private static ByteArrayContent Blank(string form)
    {
        var content = new ByteArrayContent(OfficialForms.Find(form)!.Map is null ? [] : MadeUpBlank.Of(form));
        content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        return content;
    }

    private IEnumerable<string> AllRoutes() => Endpoints().Select(RouteOf).Distinct();

    /// <summary>The routes with an id in the path, the query or the body, read from the host, so a new one cannot be forgotten here.</summary>
    private IEnumerable<string> RoutesTakingAnId(string under) => Endpoints()
        .Where(e => e.RoutePattern.RawText!.TrimStart('/').StartsWith(under.TrimStart('/'), StringComparison.Ordinal))
        .Where(e => e.RoutePattern.RawText!.Contains("id}", StringComparison.OrdinalIgnoreCase) || HoldsAnId(e.Metadata.GetMetadata<EndpointDefinition>()!.ReqDtoType))
        .Select(RouteOf)
        .Distinct();

    private static bool HoldsAnId(Type request) => request.GetProperties()
        .Any(p => p.PropertyType == typeof(Guid) || p.PropertyType == typeof(Guid?) || p.PropertyType.IsAssignableTo(typeof(IEnumerable<Guid>)));

    private IEnumerable<RouteEndpoint> Endpoints() => host.Services.GetServices<EndpointDataSource>().SelectMany(s => s.Endpoints).OfType<RouteEndpoint>()
        .Where(e => e.RoutePattern.RawText is not null && e.Metadata.GetMetadata<EndpointDefinition>() is not null);

    private static string RouteOf(RouteEndpoint endpoint) =>
        $"{endpoint.Metadata.GetMetadata<HttpMethodMetadata>()!.HttpMethods[0]} /{endpoint.RoutePattern.RawText!.TrimStart('/')}";
}
