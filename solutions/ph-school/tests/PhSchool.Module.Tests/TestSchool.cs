using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using barakoCMS.Models;
using FluentAssertions;
using PhSchool.Module.ContentTypes;
using PhSchool.Module.Roles;
using Xunit;

namespace PhSchool.Module.Tests;

/// <summary>One invented school with its staff signed in, set up through the API the way a real one is.</summary>
internal sealed class TestSchool
{
    /// <summary>How many content types the module has, by hand, so a change is noticed.</summary>
    public const int TypeCount = 43;

    private static int _references;

    private readonly SchoolHost _host;

    private TestSchool(SchoolHost host, string slug)
    {
        _host = host;
        Slug = slug;
    }

    public string Slug { get; }
    public HttpClient Admin { get; private set; } = null!;
    public HttpClient Registrar { get; private set; } = null!;
    public HttpClient Cashier { get; private set; } = null!;
    public HttpClient Teacher { get; private set; } = null!;
    public HttpClient Principal { get; private set; } = null!;
    public HttpClient Auditor { get; private set; } = null!;
    public HttpClient HealthOfficer { get; private set; } = null!;

    public Guid Year { get; private set; }
    public Guid Term { get; private set; }
    public Guid Section { get; private set; }
    public Guid Class { get; private set; }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>A school with its types, staff, one year, one term, and one class taught by <see cref="Teacher"/>.</summary>
    /// <remarks><c>setUp</c>: Done instead of the setup of this version, to make an older school.</remarks>
    public static async Task<TestSchool> OpenAsync(SchoolHost host, Func<string, Task>? setUp = null)
    {
        var school = new TestSchool(host, await host.CreateTenantAsync(ct: Ct));
        school.Admin = await host.CreateAdminClientAsync(school.Slug, Ct);
        if (setUp is null)
        {
            await ShouldBeAsync(await school.Admin.PostAsync("/api/schools/setup", null, Ct), HttpStatusCode.OK);
        }
        else
        {
            await setUp(school.Slug);
        }

        school.Registrar = await school.SignInAsync(SchoolRoles.Registrar);
        school.Cashier = await school.SignInAsync(SchoolRoles.Cashier);
        school.Teacher = await school.SignInAsync(SchoolRoles.Teacher);
        school.Principal = await school.SignInAsync(SchoolRoles.Principal);
        school.Auditor = await school.SignInAsync(SchoolRoles.Auditor);
        school.HealthOfficer = await school.SignInAsync(SchoolRoles.HealthOfficer);

        school.Year = await school.AddAsync(school.Registrar, SchoolTypes.SchoolYear, new { StartYear = 2027, AgeCutOff = "2027-10-31" });
        school.Term = await school.AddAsync(school.Registrar, SchoolTypes.Term, new
        {
            SchoolYear = school.Year, Number = 1, Name = "First term", StartsOn = "2027-06-14", EndsOn = "2027-09-10",
        });
        school.Section = await school.AddSectionAsync("Sample Narra", school.Teacher);
        school.Class = await school.AddClassAsync(school.Section, school.Teacher, "SAMPLE-1");
        return school;
    }

    public Task<HttpClient> SignInAsync(SeededRole role) => _host.CreateClientAsync([role.Name], Slug, Ct);

    /// <summary>Somebody who may do everything core lets anybody do.</summary>
    public Task<HttpClient> SuperAdminAsync() => _host.CreateClientAsync(["SuperAdmin"], Slug, Ct);

    public Task<Guid> AddSectionAsync(string name, HttpClient adviser, int capacity = 40, int grade = 7) => AddAsync(Registrar, SchoolTypes.Section, new
    {
        Name = name, GradeLevel = grade, SchoolYear = Year, Adviser = UserIdOf(adviser), Capacity = capacity,
    });

    /// <remarks>The name of a sample subject does not say which weights it uses, so <c>more</c> has to when it is graded.</remarks>
    public async Task<Guid> AddClassAsync(Guid section, HttpClient teacher, string subjectCode, string? name = null, params (string Field, object Value)[] more)
    {
        var subject = await AddAsync(Registrar, SchoolTypes.Subject, new { Code = subjectCode, Name = name ?? $"Sample subject {subjectCode}" });
        var data = new Dictionary<string, object> { ["Subject"] = subject, ["Section"] = section, ["Teacher"] = UserIdOf(teacher) };
        foreach (var (field, value) in more)
        {
            data[field] = value;
        }

        return await AddAsync(Registrar, SchoolTypes.Class, data);
    }

    public Task<Guid> AddTermAsync(int number, string startsOn, string endsOn) => AddAsync(Registrar, SchoolTypes.Term, new
    {
        SchoolYear = Year, Number = number, Name = $"Sample term {number}", StartsOn = startsOn, EndsOn = endsOn,
    });

    public Task<Guid> AddLearnerAsync(string lastName = "Halimbawa", string? lrn = null) =>
        AddAsync(Registrar, SchoolTypes.Learner, LearnerData(lastName, lrn));

    public static Dictionary<string, object> LearnerData(string lastName = "Halimbawa", string? lrn = null)
    {
        var data = new Dictionary<string, object>
        {
            ["LastName"] = lastName,
            ["FirstName"] = "Subok",
            ["Sex"] = "female",
            ["BirthDate"] = "2014-02-03",
            ["Address"] = "1 Kathang-isip Street",
            ["HealthNotes"] = "Invented note",
        };
        if (lrn is not null)
        {
            data["Lrn"] = lrn;
        }

        return data;
    }

    public Task<Guid> ApplyAsync(Guid learner, Guid? section = null, int grade = 7) =>
        AddAsync(Registrar, SchoolTypes.Enrolment, ApplicationData(learner, section, grade));

    public Dictionary<string, object> ApplicationData(Guid learner, Guid? section = null, int grade = 7) => new()
    {
        ["Learner"] = learner, ["SchoolYear"] = Year, ["GradeLevel"] = grade, ["Section"] = section ?? Section, ["Origin"] = "new",
    };

    /// <summary>An enrolment with its fees charged and its assessment done, one step from being enrolled.</summary>
    public async Task<Guid> AssessedAsync(Guid learner, Guid? section = null, int grade = 7)
    {
        var enrolment = await ApplyAsync(learner, section, grade);
        await AddAsync(Cashier, SchoolTypes.LedgerEntry, Entry(enrolment, "charge", 1000.50m));
        await ShouldBeAsync(await StepAsync(Registrar, enrolment, "Assessed", "2027-06-10"), HttpStatusCode.OK);
        return enrolment;
    }

    public async Task<Guid> EnrolAsync(Guid learner, Guid? section = null, int grade = 7, string on = "2027-06-14")
    {
        var enrolment = await AssessedAsync(learner, section, grade);
        await ShouldBeAsync(await StepAsync(Registrar, enrolment, "Enrolled", on), HttpStatusCode.OK);
        return enrolment;
    }

    public static Task<HttpResponseMessage> StepAsync(HttpClient caller, Guid enrolment, string to, string? on, string? reason = null, Guid? sectionId = null) =>
        caller.PostAsJsonAsync($"/api/schools/enrolments/{enrolment}/steps", new { to, on, reason, sectionId }, Ct);

    public Task<Guid> AddItemAsync(decimal highest = 20, Guid? inClass = null) =>
        AddAsync(Teacher, SchoolTypes.ClassRecordItem, ItemData(inClass ?? Class, highest));

    public object ItemData(Guid inClass, decimal highest = 20) => new
    {
        Class = inClass, Term, Component = "written-work", Title = "Sample quiz", HighestPossibleScore = highest, GivenOn = "2027-07-01",
    };

    public static object Entry(
        Guid enrolment, string kind, decimal amount, Guid? voids = null, string? reason = null, string on = "2027-06-15", string? program = null)
    {
        var data = new Dictionary<string, object>
        {
            ["Enrolment"] = enrolment, ["Kind"] = kind, ["Amount"] = amount, ["EntryDate"] = on,
        };
        if (program is not null)
        {
            data["Program"] = program;
        }

        if (kind != "payment")
        {
            data["ReferenceNumber"] = $"SAMPLE-{Interlocked.Increment(ref _references)}";
        }

        if (voids is { } id)
        {
            data["Voids"] = id;
        }

        if (reason is not null)
        {
            data["Reason"] = reason;
        }

        return data;
    }

    /// <summary>A subsidy credited to the learner in June and taken back on 5 August.</summary>
    public async Task WithdrawSubsidyAsync(Guid enrolment, decimal amount)
    {
        var credit = await AddAsync(Cashier, SchoolTypes.LedgerEntry, Entry(enrolment, "subsidy", amount, program: "sample-voucher"));
        await AddAsync(Cashier, SchoolTypes.LedgerEntry, Entry(enrolment, "void", amount, credit, "Sample withdrawal", "2027-08-05"));
    }

    public static Task<HttpResponseMessage> CreateAsync(HttpClient caller, string type, object data) =>
        caller.PostAsJsonAsync("/api/contents", new { contentType = type, data = Named(data) }, Ct);

    /// <summary>The fields under the names they were written with here. The JSON default would write them in camel case.</summary>
    public static JsonElement Named(object data) => JsonSerializer.SerializeToElement(data);

    public async Task<Guid> AddAsync(HttpClient caller, string type, object data)
    {
        var body = await ShouldBeAsync(await CreateAsync(caller, type, data), HttpStatusCode.OK);
        return JsonDocument.Parse(body).RootElement.GetProperty("id").GetGuid();
    }

    /// <summary>An update of the whole entry, starting from what is stored and changing what is named.</summary>
    public async Task<HttpResponseMessage> UpdateAsync(HttpClient caller, Guid id, params (string Field, object Value)[] changes)
    {
        var stored = (await StoredAsync(id))!;
        var data = new Dictionary<string, object>(stored.Data);
        foreach (var (field, value) in changes)
        {
            data[field] = value;
        }

        return await caller.PutAsJsonAsync($"/api/contents/{id}", new { data }, Ct);
    }

    public static Task<HttpResponseMessage> MoveAsync(HttpClient caller, Guid id, string transition, object? data = null) =>
        caller.PutAsJsonAsync($"/api/contents/{id}/status", new { transition, data = data is null ? (JsonElement?)null : Named(data) }, Ct);

    public async Task<Content?> StoredAsync(Guid id)
    {
        await using var session = _host.OpenSession(Slug);
        return await session.LoadAsync<Content>(id, Ct);
    }

    public static async Task<string> ShouldBeAsync(HttpResponseMessage response, HttpStatusCode expected, string about = "")
    {
        var body = await response.Content.ReadAsStringAsync(Ct);
        response.StatusCode.Should().Be(expected, "{0} answered {1}", about, body);
        return body;
    }

    public static async Task<JsonElement> ReadAsync(HttpClient caller, string path)
    {
        var body = await ShouldBeAsync(await caller.GetAsync(path, Ct), HttpStatusCode.OK);
        return JsonDocument.Parse(body).RootElement;
    }

    public static async Task<IReadOnlyList<Guid>> ListIdsAsync(HttpClient caller, string type, string more = "") =>
        [.. (await ReadAsync(caller, $"/api/contents?contentType={type}&pageSize=100{more}")).GetProperty("items").EnumerateArray()
            .Select(i => i.GetProperty("id").GetGuid())];

    public static Guid UserIdOf(HttpClient caller)
    {
        var payload = caller.DefaultRequestHeaders.Authorization!.Parameter!.Split('.')[1].Replace('-', '+').Replace('_', '/');
        payload = payload.PadRight(payload.Length + ((4 - (payload.Length % 4)) % 4), '=');
        return JsonDocument.Parse(Convert.FromBase64String(payload)).RootElement.GetProperty("UserId").GetGuid();
    }
}
