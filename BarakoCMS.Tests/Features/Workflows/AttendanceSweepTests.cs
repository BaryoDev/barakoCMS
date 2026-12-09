using System.Globalization;
using System.Net.Http.Json;
using System.Text.Json;
using BarakoCMS.Tests.Features.Config;
using barakoCMS.Features.Workflows;
using barakoCMS.Features.Workflows.Actions;
using barakoCMS.Models;
using FluentAssertions;
using Marten;
using Microsoft.Extensions.DependencyInjection;

namespace BarakoCMS.Tests.Features.Workflows;

/// <summary>
/// The attendance sweep of #835 as configuration: one workflow on a clock, two ForEach steps, two
/// small workflows they start, and two saved queries. One day has an open time entry, a complete one
/// and a teacher with none.
/// </summary>
/// <remarks>
/// <para>
/// The clock is the due time each sweep is handed, as in the other schedule tests: <see cref="Due"/>
/// is a UTC midnight fifteen days ahead, so the host's own scheduler never reaches the workflow, and
/// the day the sweep covers is the day before it. The queries and the absence carry that day as text,
/// because a saved query takes no value from the schedule.
/// </para>
/// <para>
/// Everything is made through the routes a person uses: the types, the entries, the queries and the
/// workflows. One caller makes the entries and another saves the workflows and runs the sweep, since
/// a run acts as the person who last saved it and the person who created an entry may not move it on.
/// The runner is stopped while the sweep fires and drains, so no other thread claims its runs.
/// </para>
/// </remarks>
[Collection("Integration2")]
public class AttendanceSweepTests(IntegrationTestFixture factory)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>When the sweep is due: a UTC midnight, fifteen days ahead of the real clock.</summary>
    private static readonly DateTime Due = DateTime.UtcNow.Date.AddDays(15);

    /// <summary>The day the sweep covers: the one before its due time.</summary>
    private static readonly string Day = Due.AddDays(-1).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    private const string MissingTimeOut = "MissingTimeOut";

    private WorkflowStopHarness? _stopHarness;

    private WorkflowStopHarness Harness => _stopHarness ??= new WorkflowStopHarness(factory);

    private IDocumentStore Store => factory.Services.GetRequiredService<IDocumentStore>();

    private sealed record Setup(
        Guid SaverId, string TimeEntry, string Absence, Guid Sweep, Guid Close, Guid Record,
        Guid TeacherA, Guid TeacherB, Guid TeacherC, Guid EntryA, Guid EntryB);

    private sealed record Snapshot(List<string> TimeEntries, List<string> Absences, List<Guid> Runs);

    [Fact]
    public async Task A_day_with_one_open_entry_one_complete_entry_and_one_idle_teacher_moves_one_entry_and_records_one_absence()
    {
        var w = await SetUpAsync();

        await SweepAsync(w);

        var parents = await Harness.RunsOfAsync(w.Sweep);
        parents.Should().ContainSingle("one due time is one run of the sweep");
        var parent = parents[0];
        parent.ScheduledFor.Should().Be(Due);
        parent.RunAsUserId.Should().Be(w.SaverId, "a run on a clock acts as the person who last saved it");
        parent.Actions.Should().HaveCount(2);
        foreach (var step in parent.Actions)
        {
            step.Status.Should().Be(AttemptStatus.Succeeded, step.Error);
            step.Outputs.Should().Contain("staged", "1").And.Contain("existing", "0");
        }

        var closing = await Harness.RunsOfAsync(w.Close);
        closing.Should().HaveCount(1, "only teacher A has an open entry on the day");
        closing[0].ContentId.Should().Be(w.EntryA);
        var recording = await Harness.RunsOfAsync(w.Record);
        recording.Should().HaveCount(1, "only teacher C has no entry on the day");
        recording[0].ContentId.Should().Be(w.TeacherC);
        closing.Concat(recording).Should().OnlyContain(r => r.Status == RunStatus.Succeeded);

        var entries = await EntriesAsync(w.TimeEntry);
        entries.Should().HaveCount(2);
        entries.Where(e => e.LifecycleState == MissingTimeOut).Should().HaveCount(1, "one entry moved");
        entries.Single(e => e.LifecycleState == MissingTimeOut).Id.Should().Be(w.EntryA);
        entries.Single(e => e.Id == w.EntryB).LifecycleState.Should().Be("Complete", "teacher B clocked out");

        var absences = await EntriesAsync(w.Absence);
        absences.Should().HaveCount(1, "one teacher was absent");
        absences[0].Data["Teacher"]?.ToString().Should().Be(w.TeacherC.ToString());
        absences[0].Data["Date"]?.ToString().Should().Be(Day);
        absences[0].Data["Reason"]?.ToString().Should().Be("No activity");
    }

    [Fact]
    public async Task A_due_time_that_was_already_claimed_starts_no_run_and_changes_nothing()
    {
        var w = await SetUpAsync();
        await SweepAsync(w);
        var first = await SnapshotAsync(w);
        first.Runs.Should().HaveCount(3, "the sweep, one closing run and one recording run");
        first.TimeEntries.Should().HaveCount(2);
        first.Absences.Should().HaveCount(1);

        await SweepAsync(w);

        var second = await SnapshotAsync(w);
        second.Runs.Should().HaveCount(3, "the due time is claimed, so no run is queued for it again");
        second.Runs.Should().BeEquivalentTo(first.Runs);
        second.TimeEntries.Should().BeEquivalentTo(first.TimeEntries);
        second.TimeEntries.Count(e => e.EndsWith(":" + MissingTimeOut, StringComparison.Ordinal)).Should().Be(1);
        second.Absences.Should().BeEquivalentTo(first.Absences);
    }

    /// <summary>
    /// The sweep for the next due time reads the same day, so it runs again for entries the first sweep
    /// already handled: the closing run finds teacher A's entry already moved and counts it done, and the
    /// recording run, which sets SkipIfExists, counts the absence the uniqueness rule refuses as done.
    /// </summary>
    [Fact]
    public async Task A_catch_up_sweep_for_the_next_due_time_moves_no_second_entry_and_records_no_second_absence()
    {
        var w = await SetUpAsync();
        await SweepAsync(w, Due);
        var firstRuns = (await SnapshotAsync(w)).Runs;
        firstRuns.Should().HaveCount(3, "the sweep, one closing run and one recording run");

        await SweepAsync(w, Due.AddDays(1));

        var entries = await EntriesAsync(w.TimeEntry);
        entries.Should().HaveCount(2);
        entries.Where(e => e.LifecycleState == MissingTimeOut).Should().HaveCount(1, "teacher A's entry is not moved twice");
        entries.Single(e => e.LifecycleState == MissingTimeOut).Id.Should().Be(w.EntryA);
        entries.Single(e => e.Id == w.EntryB).LifecycleState.Should().Be("Complete");

        var absences = await EntriesAsync(w.Absence);
        absences.Should().HaveCount(1, "the uniqueness rule on Teacher and Date refuses a second absence for the day");
        absences[0].Data["Teacher"]?.ToString().Should().Be(w.TeacherC.ToString());
        absences[0].Data["Date"]?.ToString().Should().Be(Day);

        var parents = await Harness.RunsOfAsync(w.Sweep);
        parents.Should().HaveCount(2, "each due time is one run of the sweep");
        var catchUp = parents.Single(r => r.ScheduledFor == Due.AddDays(1));
        catchUp.Actions.Should().HaveCount(2);
        foreach (var step in catchUp.Actions)
        {
            step.Status.Should().Be(AttemptStatus.Succeeded, step.Error);
            step.Outputs.Should().Contain("staged", "1", "a new sweep run has its own run ids").And.Contain("existing", "0");
        }

        var closing = (await Harness.RunsOfAsync(w.Close)).Where(r => !firstRuns.Contains(r.Id)).ToList();
        closing.Should().HaveCount(1);
        closing[0].ContentId.Should().Be(w.EntryA);
        closing[0].Status.Should().Be(RunStatus.Succeeded, "the entry is already in the end state, which the Transition step counts as done");

        var recording = (await Harness.RunsOfAsync(w.Record)).Where(r => !firstRuns.Contains(r.Id)).ToList();
        recording.Should().HaveCount(1);
        recording[0].ContentId.Should().Be(w.TeacherC);
        recording[0].Status.Should().Be(RunStatus.Succeeded, "the uniqueness refusal is counted as done");
        var skipped = recording[0].Actions.Should().ContainSingle().Subject;
        skipped.Status.Should().Be(AttemptStatus.Succeeded, skipped.Error);
        skipped.Attempts.Should().Be(1);
        skipped.Outputs.Should().Contain("skipped", "true");
    }

    /// <summary>Without SkipIfExists the refusal is the step's answer: it fails at once, keeps the rule's words and is not retried.</summary>
    [Fact]
    public async Task A_catch_up_sweep_without_SkipIfExists_fails_the_absence_step_at_once_and_records_no_second_absence()
    {
        var w = await SetUpAsync(skipExistingAbsence: false);
        await SweepAsync(w, Due);
        var firstRuns = (await SnapshotAsync(w)).Runs;

        await SweepAsync(w, Due.AddDays(1));

        (await EntriesAsync(w.Absence)).Should().HaveCount(1, "the uniqueness rule on Teacher and Date refuses a second absence for the day");
        var recording = (await Harness.RunsOfAsync(w.Record)).Where(r => !firstRuns.Contains(r.Id)).ToList();
        recording.Should().HaveCount(1);
        recording[0].Status.Should().Be(RunStatus.Failed);
        var refused = recording[0].Actions.Should().ContainSingle().Subject;
        refused.Status.Should().Be(AttemptStatus.Failed, "a refusal by the rule is the same on every try, so it is not retried");
        refused.Attempts.Should().Be(1);
        refused.Error.Should().Contain("OneAbsencePerTeacherPerDay").And.Contain("another entry already holds this one");
    }

    [Fact]
    public async Task Saving_a_CreateEntry_step_with_a_SkipIfExists_that_is_not_true_or_false_is_refused()
    {
        var w = await SetUpAsync();
        var saver = await new ConfigCallers(factory).SuperAdminAsync(null);

        var response = await saver.PostAsJsonAsync("/api/workflows", new
        {
            name = NewName("sweep-bad"), triggerContentType = w.Absence, triggerContentTypes = new[] { w.Absence },
            triggerEvent = WorkflowEvents.Deleted, triggerEvents = new[] { WorkflowEvents.Deleted },
            actions = new[]
            {
                new
                {
                    type = "CreateEntry",
                    parameters = new Dictionary<string, string> { ["ContentType"] = w.Absence, [CreateEntryAction.SkipIfExistsParameter] = "yes" },
                    capture = Array.Empty<string>(),
                },
            },
        }, Ct);

        response.StatusCode.Should().Be(System.Net.HttpStatusCode.BadRequest);
        (await response.Content.ReadAsStringAsync(Ct)).Should().Contain("SkipIfExists must be true or false");
    }

    // ---- the day -----------------------------------------------------------------------------

    private async Task<Setup> SetUpAsync(bool skipExistingAbsence = true)
    {
        var callers = new ConfigCallers(factory);
        var clerk = await callers.SuperAdminAsync(null);
        var saver = await callers.SuperAdminAsync(null);
        var teacher = NewName("swt");
        var timeEntry = NewName("swe");
        var absence = NewName("swa");

        await PostAsync(clerk, "/api/content-types", new
        {
            name = teacher, displayName = "Teacher", fields = new[] { Field("Name", "string") },
        });
        await PostAsync(clerk, "/api/content-types", new
        {
            name = timeEntry, displayName = "Time entry",
            fields = new[] { Field("Teacher", "reference", teacher), Field("Date", "date") },
            lifecycle = new LifecycleDefinition
            {
                States = ["Open", "Complete", MissingTimeOut],
                InitialState = "Open",
                Transitions =
                [
                    new StateTransition { Name = "ClockOut", From = "Open", To = "Complete" },
                    new StateTransition { Name = MissingTimeOut, From = "Open", To = MissingTimeOut },
                ],
            },
        });
        await PostAsync(clerk, "/api/content-types", new
        {
            name = absence, displayName = "Absence",
            // A uniqueness rule does not accept a date field today, so the day is stored as text.
            fields = new[] { Field("Teacher", "reference", teacher), Field("Date", "string"), Field("Reason", "string") },
            uniqueness = new[] { new UniquenessRule { Name = "OneAbsencePerTeacherPerDay", Fields = ["Teacher", "Date"] } },
        });

        var (a, b, c) = (
            await CreateAsync(clerk, teacher, new() { ["Name"] = "Ana" }),
            await CreateAsync(clerk, teacher, new() { ["Name"] = "Ben" }),
            await CreateAsync(clerk, teacher, new() { ["Name"] = "Cai" }));

        // A's entry is still open and stays a draft. B's is published and moved on to Complete by the
        // other caller, since the person who created an entry may not move it on.
        var entryA = await CreateAsync(clerk, timeEntry, new() { ["Teacher"] = a.ToString(), ["Date"] = Day });
        var entryB = await CreateAsync(clerk, timeEntry, new() { ["Teacher"] = b.ToString(), ["Date"] = Day }, ContentStatus.Published);
        await PutAsync(saver, $"/api/contents/{entryB}/status", new { id = entryB, transition = "ClockOut" });

        var openSlug = NewSlug("sweep-open");
        var absentSlug = NewSlug("sweep-absent");

        // The saved query cannot read the lifecycle state, so what is still open is told by status:
        // an entry is a draft until it is complete, and B's was published.
        await PostAsync(saver, "/api/queries", new
        {
            name = "Open time entries on the day", slug = openSlug, contentType = timeEntry, limit = 50,
            fields = new[] { "Date" },
            filters = new[] { new { field = "Date", op = "eq", value = Day }, new { field = "status", op = "eq", value = "Draft" } },
        });
        await PostAsync(saver, "/api/queries", new
        {
            name = "Teachers with no time entry on the day", slug = absentSlug, contentType = teacher, limit = 50,
            fields = new[] { "Name" }, sortField = "Name",
            without = new
            {
                contentType = timeEntry, field = "Teacher",
                filters = new[] { new { field = "Date", op = "eq", value = Day } },
            },
        });

        // The workflows a ForEach starts are saved first and listen for an event nothing here fires,
        // so only the sweep starts them.
        var closeName = NewName("sweep-close");
        var recordName = NewName("sweep-record");
        var close = await WorkflowAsync(saver, closeName, timeEntry, WorkflowEvents.Deleted, new[]
        {
            new { type = "Transition", parameters = new Dictionary<string, string> { ["ContentType"] = timeEntry, ["Transition"] = MissingTimeOut }, capture = Array.Empty<string>() },
        });
        var record = await WorkflowAsync(saver, recordName, teacher, WorkflowEvents.Deleted, new[]
        {
            new
            {
                type = "CreateEntry",
                parameters = new Dictionary<string, string>
                {
                    ["ContentType"] = absence, ["Data.Teacher"] = "{{id}}", ["Data.Date"] = Day, ["Data.Reason"] = "No activity",
                    [CreateEntryAction.SkipIfExistsParameter] = skipExistingAbsence ? "true" : "false",
                },
                capture = new[] { "skipped" },
            },
        });

        var sweep = await PostAsync(saver, "/api/workflows", new
        {
            name = NewName("sweep"), triggerContentType = teacher, triggerContentTypes = new[] { teacher },
            triggerEvent = WorkflowEvents.Schedule, triggerEvents = new[] { WorkflowEvents.Schedule },
            schedule = "0 0 * * *", scheduleTimeZone = "UTC",
            actions = new[] { ForEachStep(openSlug, closeName), ForEachStep(absentSlug, recordName) },
        });

        return new Setup(
            UserOf(saver), timeEntry, absence, sweep.GetProperty("id").GetGuid(), close, record, a, b, c, entryA, entryB);
    }

    private static object ForEachStep(string query, string workflow) => new
    {
        type = "ForEach",
        parameters = new Dictionary<string, string> { ["Query"] = query, ["Workflow"] = workflow },
        capture = new[] { "staged", "existing" },
    };

    private async Task<Guid> WorkflowAsync(HttpClient caller, string name, string type, string trigger, object actions) =>
        (await PostAsync(caller, "/api/workflows", new
        {
            name, triggerContentType = type, triggerContentTypes = new[] { type }, triggerEvent = trigger, triggerEvents = new[] { trigger }, actions,
        })).GetProperty("id").GetGuid();

    // ---- the sweep ---------------------------------------------------------------------------

    /// <summary>Fires the clock at the due time (the first one unless given), then runs the sweep and each run it staged.</summary>
    private Task SweepAsync(Setup w, DateTime? due = null) => Harness.WithHostedRunnerPausedAsync(async () =>
    {
        await using (var session = Store.LightweightSession())
        {
            await WorkflowSchedule.FireDueAsync(
                session, new WorkflowMetrics(Prometheus.Metrics.NewCustomRegistry()), (due ?? Due).AddSeconds(30), null, Ct);
        }

        await DrainAsync(w.Sweep);
        await DrainAsync(w.Close, w.Record);
    });

    private async Task DrainAsync(params Guid[] workflows)
    {
        var ids = new List<Guid>();
        foreach (var workflow in workflows)
        {
            ids.AddRange((await Harness.RunsOfAsync(workflow)).Select(r => r.Id));
        }

        if (ids.Count > 0)
        {
            await Harness.DrainAsync([.. ids]);
        }
    }

    private async Task<Snapshot> SnapshotAsync(Setup w)
    {
        var runs = new List<Guid>();
        foreach (var workflow in new[] { w.Sweep, w.Close, w.Record })
        {
            runs.AddRange((await Harness.RunsOfAsync(workflow)).Select(r => r.Id));
        }

        return new Snapshot(
            [.. (await EntriesAsync(w.TimeEntry)).Select(e => $"{e.Id}:{e.LifecycleState}")],
            [.. (await EntriesAsync(w.Absence)).Select(e => e.Id.ToString())],
            runs);
    }

    private async Task<List<Content>> EntriesAsync(string type)
    {
        await using var session = Store.QuerySession();
        return [.. await session.Query<Content>().Where(c => c.ContentType == type).ToListAsync(Ct)];
    }

    // ---- requests ----------------------------------------------------------------------------

    private static string NewName(string prefix) => prefix + Guid.NewGuid().ToString("n")[..8];

    private static string NewSlug(string prefix) => $"{prefix}-{Guid.NewGuid().ToString("n")[..8]}";

    private static object Field(string name, string type, string? reference = null) =>
        new { name, displayName = name, type, referenceType = reference };

    private static async Task<Guid> CreateAsync(HttpClient caller, string type, Dictionary<string, object> data, ContentStatus status = ContentStatus.Draft)
    {
        var body = await PostAsync(caller, "/api/contents", new { contentType = type, data, status = (int)status });
        return body.GetProperty("id").GetGuid();
    }

    private static Task<JsonElement> PostAsync(HttpClient caller, string url, object body) => ReadAsync(caller.PostAsJsonAsync(url, body, Ct));

    private static Task<JsonElement> PutAsync(HttpClient caller, string url, object body) => ReadAsync(caller.PutAsJsonAsync(url, body, Ct));

    private static async Task<JsonElement> ReadAsync(Task<HttpResponseMessage> call)
    {
        var response = await call;
        var text = await response.Content.ReadAsStringAsync(Ct);
        response.IsSuccessStatusCode.Should().BeTrue(text);
        return text.Length == 0 ? default : JsonDocument.Parse(text).RootElement.Clone();
    }

    private static Guid UserOf(HttpClient client) =>
        Guid.Parse(new System.IdentityModel.Tokens.Jwt.JwtSecurityTokenHandler()
            .ReadJwtToken(client.DefaultRequestHeaders.Authorization!.Parameter!)
            .Claims.First(c => c.Type == "UserId").Value);
}
