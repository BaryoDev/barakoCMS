using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Security.Claims;
using System.Text.Json;
using barakoCMS.Core.Interfaces;
using barakoCMS.Features.Workflows;
using barakoCMS.Infrastructure.Connectors;
using barakoCMS.Infrastructure.Http;
using barakoCMS.Infrastructure.Services;
using barakoCMS.Models;
using BarakoCMS.Tests.Features.Config;
using BarakoCMS.Tests.Features.Connectors;
using FluentAssertions;
using Marten;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Xunit;
using static BarakoCMS.Tests.Features.Connectors.GrantKit;

namespace BarakoCMS.Tests.Features.Workflows;

/// <summary>
/// Issue #1203, slice 4b: a <c>Wait</c> with <c>Until: Poll</c> sends a stored GET request every interval until the
/// job's state is a final one.
/// </summary>
/// <remarks>
/// The provider is a stub behind the outbound client of a derived host, one host name per test. The hosted runner
/// is stopped while a test runs, and a poll is made due by taking ten minutes off the next one on the stored run.
/// </remarks>
[Collection("Integration2")]
public class WorkflowPollWaitTests(IntegrationTestFixture fixture) : IAsyncDisposable
{
    private const string Working = "{\"state\":\"working\"}";
    private const string Done = "{\"state\":\"done\",\"url\":\"https://files.example/out.mp4\"}";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly WorkflowStopHarness _harness = new(fixture);
    private readonly List<string> _hosts = [];

    private IServiceProvider Services => OAuthProviderStub.HostFor(fixture).Services;

    public async ValueTask DisposeAsync()
    {
        foreach (var host in _hosts)
        {
            OAuthProviderStub.Forget(host);
        }

        await _harness.RemoveSeededAsync();
    }

    // ---- the answers ---------------------------------------------------------------------------

    [Fact]
    public async Task A_polling_wait_resumes_when_the_status_turns_done_and_keeps_the_requests_outputs()
    {
        var job = await RequestAsync();
        Answers(job.Host, (HttpStatusCode.OK, Working), (HttpStatusCode.OK, Done));
        var runner = Runner();
        WorkflowRun run = null!;

        await _harness.WithHostedRunnerPausedAsync(async () =>
        {
            run = await SeedAsync(job, Step(job.Request.Slug));
            await DrainAsync(runner, run.Id);
            await TickAsync(runner, run.Id);

            (await _harness.LoadRunAsync(run.Id)).Status.Should().Be(RunStatus.Parked, "the job is still working");
            var view = await ViewAsync(run.Id);
            view.Should().Contain($"\"request\":\"{job.Request.Slug}\"", "the run names the request it polls");

            await TickAsync(runner, run.Id);
        });

        var done = await _harness.LoadRunAsync(run.Id);
        done.Status.Should().Be(RunStatus.Succeeded, done.Actions[0].Error);
        done.Actions[0].Outputs.Should().Contain("result", "ConditionMet").And.Contain("status", "done")
            .And.Contain("url", "https://files.example/out.mp4");
        WorkflowStopHarness.TimesRun(done.Actions[1]).Should().Be(1);

        var calls = OAuthProviderStub.CallsTo(job.Host);
        calls.Should().HaveCount(2, "one call a tick, and none once the job is done");
        calls.Should().OnlyContain(c => c.Path == "/jobs/job-7" && c.Body == null);
    }

    [Fact]
    public async Task A_failed_status_fails_the_step_naming_the_authors_value()
    {
        var job = await RequestAsync();
        Answers(job.Host, (HttpStatusCode.OK, "{\"state\":\"ERROR\"}"));

        var failed = await OneTickAsync(job, Step(job.Request.Slug));

        failed.Actions[0].Status.Should().Be(AttemptStatus.Failed);
        failed.Actions[0].Error.Should().Contain("The job reported a failed state: 'error'.", "the workflow's spelling is the one kept")
            .And.NotContain("ERROR");
        OAuthProviderStub.CallsTo(job.Host).Should().HaveCount(1);
    }

    [Fact]
    public async Task A_status_that_never_turns_final_takes_the_timeout_branch()
    {
        var job = await RequestAsync();
        Answers(job.Host, (HttpStatusCode.OK, Working));
        var address = $"poll-{Guid.NewGuid():N}@example.com";
        var branch = JsonSerializer.Serialize(new[]
        {
            new { Type = "Email", Parameters = new Dictionary<string, string> { ["To"] = address, ["Subject"] = "s", ["Body"] = "b" } },
        });
        var runner = Runner();
        WorkflowRun run = null!;

        await _harness.WithHostedRunnerPausedAsync(async () =>
        {
            run = await SeedAsync(job, Step(job.Request.Slug, ("OnTimeout", branch)));
            await DrainAsync(runner, run.Id);
            await TickAsync(runner, run.Id);
            await ExpireAsync(run.Id);
            await DrainAsync(runner, run.Id);
        });

        var done = await _harness.LoadRunAsync(run.Id);
        done.Status.Should().Be(RunStatus.Succeeded, done.Actions[0].Error);
        done.Actions[0].Outputs.Should().Contain("result", "TimedOut");
        Services.GetRequiredService<RecordingEmailService>().Messages.Count(m => m.To == address).Should().Be(1);
        OAuthProviderStub.CallsTo(job.Host).Should().HaveCount(2, "one tick and the last poll at the deadline");
    }

    [Fact]
    public async Task The_deadline_polls_once_more_and_a_job_that_finished_late_is_not_a_timeout()
    {
        var job = await RequestAsync();
        Answers(job.Host, (HttpStatusCode.OK, Done));
        var runner = Runner();
        WorkflowRun run = null!;

        await _harness.WithHostedRunnerPausedAsync(async () =>
        {
            run = await SeedAsync(job, Step(job.Request.Slug));
            await DrainAsync(runner, run.Id);
            await ExpireAsync(run.Id);
            await DrainAsync(runner, run.Id);
        });

        var done = await _harness.LoadRunAsync(run.Id);
        done.Status.Should().Be(RunStatus.Succeeded, done.Actions[0].Error);
        done.Actions[0].Outputs.Should().Contain("result", "ConditionMet").And.Contain("url", "https://files.example/out.mp4");
        OAuthProviderStub.CallsTo(job.Host).Should().HaveCount(1);
    }

    [Theory]
    [InlineData("status", WorkflowPollOutcome.BadStatus)]
    [InlineData("unreachable", WorkflowPollOutcome.TimedOut)]
    [InlineData("not-json", WorkflowPollOutcome.NotJson)]
    [InlineData("no-path", WorkflowPollOutcome.NoStatus)]
    [InlineData("too-long", WorkflowPollOutcome.NoStatus)]
    public async Task Three_bad_polls_in_a_row_fail_the_step_and_a_good_one_resets_the_count(
        string answer, WorkflowPollOutcome outcome)
    {
        var job = await RequestAsync();
        var bad = true;
        OAuthProviderStub.Route(job.Host, (_, _) => bad
            ? Bad(answer)
            : Task.FromResult(OAuthProviderStub.Json(HttpStatusCode.OK, Working)));
        var runner = Runner();
        var seen = new List<(RunStatus Status, int Failures, WorkflowPollOutcome? Outcome)>();
        WorkflowRun run = null!;

        await _harness.WithHostedRunnerPausedAsync(async () =>
        {
            run = await SeedAsync(job, Step(job.Request.Slug));
            await DrainAsync(runner, run.Id);
            foreach (var good in new[] { false, true, false, false })
            {
                bad = !good;
                await TickAsync(runner, run.Id);
                var now = await _harness.LoadRunAsync(run.Id);
                seen.Add((now.Status, now.Actions[0].Wait!.Poll!.Failures, now.Actions[0].Wait!.Poll!.LastOutcome));
            }

            bad = true;
            await TickAsync(runner, run.Id);
        });

        seen.Should().Equal(
            (RunStatus.Parked, 1, outcome),
            (RunStatus.Parked, 0, WorkflowPollOutcome.Waiting),
            (RunStatus.Parked, 1, outcome),
            (RunStatus.Parked, 2, outcome));
        var failed = await _harness.LoadRunAsync(run.Id);
        failed.Actions[0].Status.Should().Be(AttemptStatus.Failed);
        failed.Actions[0].Error.Should().Contain("The poll failed 3 times in a row.");
    }

    [Fact]
    public async Task One_poll_is_one_call_even_when_the_answer_would_be_tried_again()
    {
        var job = await RequestAsync();
        Answers(job.Host, (HttpStatusCode.ServiceUnavailable, "{}"));

        var parked = await OneTickAsync(job, Step(job.Request.Slug));

        OAuthProviderStub.CallsTo(job.Host).Should().HaveCount(1, "the next tick is the retry");
        parked.Actions[0].Wait!.Poll!.Failures.Should().Be(1);
    }

    [Fact]
    public async Task A_wait_that_ends_done_after_a_bad_poll_does_not_keep_the_bad_outcome()
    {
        var job = await RequestAsync();
        Answers(job.Host, (HttpStatusCode.ServiceUnavailable, "{}"), (HttpStatusCode.OK, Done));
        var runner = Runner();
        WorkflowRun run = null!;

        await _harness.WithHostedRunnerPausedAsync(async () =>
        {
            run = await SeedAsync(job, Step(job.Request.Slug));
            await DrainAsync(runner, run.Id);
            await TickAsync(runner, run.Id);
            await TickAsync(runner, run.Id);
        });

        var done = await _harness.LoadRunAsync(run.Id);
        done.Actions[0].Status.Should().Be(AttemptStatus.Succeeded, done.Actions[0].Error);
        done.Actions[0].Wait!.Poll!.LastOutcome.Should().Be(WorkflowPollOutcome.Waiting);
        done.Actions[0].Wait!.Poll!.LastHttpStatus.Should().Be(200);
    }

    [Fact]
    public async Task A_retried_timeout_branch_does_not_poll_again_or_end_as_met()
    {
        var job = await RequestAsync();
        var notify = RequestKit.Definition(job.Subject, body: null, "/notify");
        await StoreAsync(fixture, notify);
        var told = 0;
        // The job finishes only after the branch has failed once.
        OAuthProviderStub.Route(job.Host, (call, _) => Task.FromResult(call.Path == "/notify"
            ? OAuthProviderStub.Json(Interlocked.Increment(ref told) == 1 ? HttpStatusCode.InternalServerError : HttpStatusCode.OK, "{}")
            : OAuthProviderStub.Json(HttpStatusCode.OK, told == 0 ? Working : Done)));
        var branch = JsonSerializer.Serialize(new[]
        {
            new { Type = "Request", Parameters = new Dictionary<string, string> { ["Request"] = notify.Slug } },
        });
        var runner = Runner();
        WorkflowRun run = null!;

        await _harness.WithHostedRunnerPausedAsync(async () =>
        {
            run = await SeedAsync(job, Step(job.Request.Slug, ("OnTimeout", branch)));
            await DrainAsync(runner, run.Id);
            await ExpireAsync(run.Id);
            await DrainAsync(runner, run.Id);
            (await _harness.LoadRunAsync(run.Id)).Actions[0].Status.Should().Be(AttemptStatus.Pending, "the branch is tried again");
            await _harness.MakeDueAsync(run.Id);
            await DrainAsync(runner, run.Id);
        });

        var done = await _harness.LoadRunAsync(run.Id);
        done.Actions[0].Status.Should().Be(AttemptStatus.Succeeded, done.Actions[0].Error);
        done.Actions[0].Outputs.Should().Contain("result", "TimedOut");
        var calls = OAuthProviderStub.CallsTo(job.Host);
        calls.Count(c => c.Path == "/notify").Should().Be(2);
        calls.Count(c => c.Path == "/jobs/job-7").Should().Be(1, "the poll at the deadline is made once");
    }

    [Fact]
    public async Task An_answer_over_the_size_cap_is_a_bad_poll_and_not_the_end_of_the_step()
    {
        var job = await RequestAsync();
        Answers(job.Host, (HttpStatusCode.OK, $"{{\"state\":\"done\",\"pad\":\"{new string('x', 300_000)}\"}}"));

        var parked = await OneTickAsync(job, Step(job.Request.Slug));

        parked.Actions[0].Status.Should().Be(AttemptStatus.Parked, parked.Actions[0].Error);
        parked.Actions[0].Wait!.Poll!.LastOutcome.Should().Be(WorkflowPollOutcome.TooLarge);
        parked.Actions[0].Wait!.Poll!.Failures.Should().Be(1);
    }

    [Fact]
    public async Task A_credential_that_cannot_be_attached_is_not_reported_as_a_timeout()
    {
        var job = await RequestAsync();
        // A bearer connector with no token stored.
        await ConnectorAsync(job.Subject, c => c.Auth = ConnectorAuth.BearerToken);

        var parked = await OneTickAsync(job, Step(job.Request.Slug));

        parked.Actions[0].Wait!.Poll!.LastOutcome.Should().Be(WorkflowPollOutcome.Unknown);
        parked.Actions[0].Wait!.Poll!.Failures.Should().Be(1);
        OAuthProviderStub.CallsTo(job.Host).Should().BeEmpty();
    }

    [Fact]
    public async Task A_401_fails_the_step_at_once()
    {
        var job = await RequestAsync();
        Answers(job.Host, (HttpStatusCode.Unauthorized, "{}"));

        var failed = await OneTickAsync(job, Step(job.Request.Slug));

        failed.Actions[0].Status.Should().Be(AttemptStatus.Failed);
        failed.Actions[0].Error.Should().Contain("The poll was refused").And.Contain("HTTP 401");
    }

    [Theory]
    [InlineData(null, RunStatus.Parked, 0)]
    [InlineData("[\"running\"]", RunStatus.Parked, 1)]
    public async Task A_status_in_no_list_waits_without_Pending_and_fails_with_it(string? pending, RunStatus status, int failures)
    {
        var job = await RequestAsync();
        Answers(job.Host, (HttpStatusCode.OK, "{\"state\":\"queued\"}"));
        var runner = Runner();
        WorkflowRun run = null!;

        await _harness.WithHostedRunnerPausedAsync(async () =>
        {
            run = await SeedAsync(job, Step(job.Request.Slug, ("Pending", pending)));
            await DrainAsync(runner, run.Id);
            await TickAsync(runner, run.Id);

            var first = await _harness.LoadRunAsync(run.Id);
            first.Status.Should().Be(status);
            first.Actions[0].Wait!.Poll!.Failures.Should().Be(failures);

            await TickAsync(runner, run.Id);
            await TickAsync(runner, run.Id);
        });

        var end = await _harness.LoadRunAsync(run.Id);
        end.Actions[0].Status.Should().Be(pending is null ? AttemptStatus.Parked : AttemptStatus.Failed);
        end.Status.Should().Be(pending is null ? RunStatus.Parked : RunStatus.Failed);
        end.Actions[1].Status.Should().Be(pending is null ? AttemptStatus.Pending : AttemptStatus.Skipped);
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized, AttemptStatus.Failed)]
    [InlineData(HttpStatusCode.ServiceUnavailable, AttemptStatus.Parked)]
    public async Task A_401_to_a_cached_token_gets_one_new_token_and_one_resend_in_the_same_poll(
        HttpStatusCode resend, AttemptStatus status)
    {
        var job = await RequestAsync();
        var provider = new FakeProvider(OAuthConnectors.NewSlug());
        _hosts.AddRange([provider.AuthHost, provider.ApiHost]);
        await ClientCredentialsAsync(job.Subject, provider);
        provider.ApiAnswer = _ => OAuthProviderStub.Json(HttpStatusCode.OK, Working);
        // Only the token cache is on this clock. Its host is started here, so its own runner is paused below.
        var clock = new TestClock();
        using var host = fixture.WithWebHostBuilder(b => b.ConfigureServices(services =>
        {
            services.AddHttpClient("ExternalApi").ConfigurePrimaryHttpMessageHandler(() => new OAuthProviderStub());
            services.AddSingleton(new ConnectorTokenCache(clock));
        }));
        var runner = RunnerOn(host.Services);
        WorkflowRun run = null!;

        await _harness.WithHostedRunnerPausedAsync(async () =>
        {
            run = await SeedAsync(job, Step(job.Request.Slug));
            await DrainAsync(runner, run.Id);
            await TickAsync(runner, run.Id);
            // The cached token is refused, and the new one gets the answer under test. A token just granted is kept.
            clock.Now = clock.Now.AddMinutes(2);
            provider.Revoke(1);
            provider.ApiAnswer = _ => OAuthProviderStub.Json(resend, "{}");
            await TickAsync(runner, run.Id);
        });

        var step = (await _harness.LoadRunAsync(run.Id)).Actions[0];
        step.Status.Should().Be(status, step.Error);
        step.Wait!.Poll!.Count.Should().Be(2, "the 401 and the resend are one poll");
        step.Wait!.Poll!.Failures.Should().Be(1);
        step.Wait!.Poll!.LastHttpStatus.Should().Be((int)resend);
        provider.TokenCalls.Should().HaveCount(2, "the first token and one more");
        provider.ApiCalls.Should().HaveCount(3, "the first poll, the 401 and one resend that is not tried again");
    }

    // ---- the save --------------------------------------------------------------------------------

    [Fact]
    public async Task Save_refuses_each_thing_a_poll_may_not_hold_and_names_the_bound()
    {
        var job = await RequestAsync();
        var post = await RequestAsync();
        await StoreMethodAsync(post.Request.Slug, "POST");
        var taken = await RequestAsync(shape: r => r.Outputs = new() { ["status"] = "$.s" });
        var cases = new (string Key, string? Value, string Refusal)[]
        {
            ("Request", null, "Request is required"),
            ("Request", "https://marker.example/x", "Request must be the slug of a stored request"),
            ("Request", post.Request.Slug, "is not a GET request"),
            ("Request", taken.Request.Slug, "which a polling step sets itself"),
            ("Job", "{{query.marker}}", "Job does not read the request's query."),
            ("Status", "$.marker[*]", "Status must be a path"),
            ("Done", "[\"error\"]", "both Done and Failed"),
            ("Interval", "7h", "Interval must not be longer than Timeout."),
            ("Interval", "30s", "Interval is required"),
            ("Done", "marker-done", "1 to 10 values"),
        };

        foreach (var (key, value, refusal) in cases)
        {
            var errors = await ErrorsAsync(Workflow(job.Subject.Type, Step(job.Request.Slug, (key, value)).Parameters));

            errors.Should().Contain(e => e.Contains(refusal), $"{key} = {value}")
                .And.NotContain(e => e.Contains("marker"), "a refusal echoes no value");
        }

        var tooMany = await ErrorsAsync(Workflow(
            job.Subject.Type, Step(job.Request.Slug, ("Interval", "1m"), ("Timeout", "24h")).Parameters));
        tooMany.Should().Contain(e => e.Contains("1440 polls") && e.Contains("500"));

        (await ErrorsAsync(Workflow(job.Subject.Type, Step(job.Request.Slug).Parameters))).Should().BeEmpty();
    }

    [Fact]
    public async Task An_unknown_Until_message_lists_Poll()
    {
        var errors = await ErrorsAsync(Workflow("ticket", new() { ["Until"] = "Nope", ["Timeout"] = "1h" }));

        errors.Should().Contain(e => e.Contains("Until must be one of:") && e.Contains("Poll"));
    }

    [Fact]
    public async Task A_scheduled_workflow_with_a_poll_saves()
    {
        var job = await RequestAsync();
        var workflow = Workflow(job.Subject.Type, Step(job.Request.Slug).Parameters);
        workflow.TriggerEvent = WorkflowEvents.Schedule;
        workflow.Schedule = "0 0 * * *";
        workflow.ScheduleTimeZone = "UTC";

        (await ErrorsAsync(workflow)).Should().BeEmpty();
    }

    [Fact]
    public async Task An_output_reference_in_Job_is_not_reported_as_sent_as_written()
    {
        var job = await RequestAsync();
        var workflow = Workflow(job.Subject.Type, Step(job.Request.Slug, ("Job", "{{actions.0.jobId}}")).Parameters);
        workflow.Actions.Insert(0, new WorkflowAction { Type = "Wait", Parameters = StateStep().Parameters, Capture = ["jobId"] });
        using var scope = fixture.Services.CreateScope();

        var result = await scope.ServiceProvider.GetRequiredService<IWorkflowSchemaValidator>().ValidateAsync(workflow, Ct);

        result.Warnings.Should().NotContain(w => w.Field == "actions[1].parameters.Job");
    }

    [Fact]
    public async Task A_saver_without_the_grants_of_the_requests_connector_cannot_save_the_wait()
    {
        var job = await RequestAsync(granted: ["Ssn"], path: "/jobs/{{Ssn}}/{{poll.job}}");
        var (saver, _) = await UserAsync(fixture, [], job.Subject.Type);

        var missing = await MissingAsync(saver, Workflow(job.Subject.Type, Step(job.Request.Slug).Parameters));

        missing.Should().ContainSingle().Which.Should().Contain(job.Subject.Type + ".Ssn").And.NotContain(SsnValue);
    }

    [Fact]
    public async Task The_new_parameters_are_listed_on_Wait()
    {
        var client = await _harness.AdminAsync();

        var body = await client.GetStringAsync("/api/workflows/actions", Ct);

        using var doc = JsonDocument.Parse(body);
        var wait = doc.RootElement.EnumerateArray().Single(a => a.GetProperty("type").GetString() == "Wait");
        wait.GetProperty("optionalParameters").EnumerateArray().Select(p => p.GetString())
            .Should().Contain(["Request", "Job", "Interval", "Status", "Done", "Failed", "Pending"]);
    }

    // ---- what goes out ----------------------------------------------------------------------------

    [Fact]
    public async Task The_job_value_is_escaped_into_the_path_the_header_and_the_body()
    {
        const string value = "a:b=c~d+e";
        var job = await RequestAsync(shape: request =>
        {
            request.HeaderTemplates = new() { ["X-Job"] = "{{poll.job}}" };
            request.BodyTemplate = "{\"job\":\"{{poll.job}}\"}";
        });
        Answers(job.Host, (HttpStatusCode.OK, Working));

        await OneTickAsync(job, Step(job.Request.Slug, ("Job", value)));

        var call = OAuthProviderStub.CallsTo(job.Host).Should().ContainSingle().Subject;
        call.Path.Should().Be("/jobs/a%3Ab%3Dc~d%2Be");
        call.Headers!["X-Job"].Should().Be(value);
        using var body = JsonDocument.Parse(call.Body!);
        body.RootElement.GetProperty("job").GetString().Should().Be(value);
    }

    [Theory]
    [InlineData(".")]
    [InlineData("..")]
    [InlineData("bad job")]
    [InlineData("a/b")]
    [InlineData("a?b=1")]
    public async Task A_job_over_the_charset_fails_the_step_without_echoing_it(string value)
    {
        var job = await RequestAsync();
        Answers(job.Host, (HttpStatusCode.OK, Working));
        var runner = Runner();
        WorkflowRun run = null!;

        await _harness.WithHostedRunnerPausedAsync(async () =>
        {
            run = await SeedAsync(job, Step(job.Request.Slug, ("Job", value)));
            await DrainAsync(runner, run.Id);
        });

        var error = (await _harness.LoadRunAsync(run.Id)).Actions[0].Error;
        error.Should().Contain("Job is not a value a poll sends");
        if (value.Length > 2)
        {
            error.Should().NotContain(value);
        }

        OAuthProviderStub.CallsTo(job.Host).Should().BeEmpty();
    }

    [Theory]
    [InlineData("working")]
    [InlineData("done")]
    public async Task A_url_in_a_response_is_never_followed(string state)
    {
        var job = await RequestAsync();
        var other = NewHost();
        Answers(other, (HttpStatusCode.OK, Done));
        Answers(job.Host, (HttpStatusCode.OK,
            $"{{\"state\":\"{state}\",\"url\":\"https://{other}/out\",\"next\":\"https://{other}/status\"}}"));

        await OneTickAsync(job, Step(job.Request.Slug));

        OAuthProviderStub.CallsTo(job.Host).Should().HaveCount(1);
        OAuthProviderStub.CallsTo(other).Should().BeEmpty();
    }

    [Fact]
    public async Task A_poll_at_a_blocked_address_is_a_bad_poll_and_nothing_connects()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var job = await RequestAsync();
        await ConnectorAsync(job.Subject, c => c.BaseUrl = $"https://127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}");

        // The fixture's own host, whose outbound client has the real handler and address guard.
        var parked = await OneTickAsync(job, Step(job.Request.Slug), RunnerOn(fixture.Services));

        listener.Pending().Should().BeFalse("the guard refuses the address before a socket is opened to it");
        parked.Actions[0].Wait!.Poll!.Failures.Should().Be(1);
        parked.Actions[0].Wait!.Poll!.LastHttpStatus.Should().BeNull();
    }

    // ---- what is kept -----------------------------------------------------------------------------

    [Fact]
    public async Task The_delivery_row_of_a_good_poll_is_not_written_and_a_bad_one_keeps_no_body()
    {
        var job = await RequestAsync();
        Answers(job.Host, (HttpStatusCode.OK, Working), (HttpStatusCode.InternalServerError, "{\"why\":\"body-marker\"}"));
        var runner = Runner();
        WorkflowRun run = null!;

        await _harness.WithHostedRunnerPausedAsync(async () =>
        {
            run = await SeedAsync(job, Step(job.Request.Slug));
            await DrainAsync(runner, run.Id);
            await TickAsync(runner, run.Id);
            (await DeliveriesAsync(job.Subject)).Should().BeEmpty("a poll that went through leaves no row");
            await TickAsync(runner, run.Id);
        });

        var row = (await DeliveriesAsync(job.Subject)).Should().ContainSingle().Subject;
        row.ResponseStatus.Should().Be(500);
        row.ResponseBody.Should().BeNull();
        row.RunId.Should().Be(run.Id);
    }

    [Fact]
    public async Task No_credential_response_or_job_value_is_in_the_log_the_run_view_or_the_error()
    {
        const string token = "token-marker-1203";
        const string response = "response-marker-1203";
        const string jobValue = "jobmarker-1203";
        // A query is what the HTTP client's own log line leaves out, so the job goes there and in a header.
        var job = await RequestAsync(granted: ["Ssn"], path: "/jobs?id={{poll.job}}",
            shape: request => request.HeaderTemplates = new() { ["X-Job"] = "{{poll.job}}" });
        await SetDataAsync(job.Subject, "Ssn", jobValue);
        await BearerAsync(job.Subject, token);
        Answers(job.Host, (HttpStatusCode.InternalServerError, $"{{\"state\":\"{response}\",\"why\":\"{response}\"}}"));
        var runner = Runner();
        WorkflowRun run = null!;
        var view = string.Empty;
        var lines = CapturedLogs.Start();

        try
        {
            await _harness.WithHostedRunnerPausedAsync(async () =>
            {
                run = await SeedAsync(job, Step(job.Request.Slug, ("Job", "{{Ssn}}")));
                await DrainAsync(runner, run.Id);
                await TickAsync(runner, run.Id);
                await TickAsync(runner, run.Id);
                await TickAsync(runner, run.Id);
                view = await ViewAsync(run.Id);
            });
        }
        finally
        {
            CapturedLogs.Stop();
        }

        var call = OAuthProviderStub.CallsTo(job.Host)[0];
        call.Authorization.Should().Be("Bearer " + token);
        call.Headers!["X-Job"].Should().Be(jobValue);

        var failed = await _harness.LoadRunAsync(run.Id);
        var rows = JsonSerializer.Serialize(await DeliveriesAsync(job.Subject));
        failed.Actions[0].Status.Should().Be(AttemptStatus.Failed);
        lines.Should().NotBeEmpty();
        foreach (var secret in new[] { token, response, jobValue })
        {
            lines.Should().NotContain(line => line.Contains(secret));
            view.Should().NotContain(secret);
            rows.Should().NotContain(secret);
            failed.Actions[0].Error.Should().NotContain(secret);
        }
    }

    [Fact]
    public async Task A_hung_provider_holds_the_runner_no_longer_than_ten_seconds_a_tick()
    {
        var job = await RequestAsync();
        var calls = 0;
        // One quick bad poll first, so the timed one is not also the first row this process writes.
        OAuthProviderStub.Route(job.Host, async (_, ct) =>
        {
            if (Interlocked.Increment(ref calls) > 1)
            {
                await Task.Delay(Timeout.Infinite, ct);
            }

            return OAuthProviderStub.Json(HttpStatusCode.InternalServerError, "{}");
        });
        var clock = new Stopwatch();
        var runner = Runner();
        WorkflowRun run = null!;

        await _harness.WithHostedRunnerPausedAsync(async () =>
        {
            run = await SeedAsync(job, Step(job.Request.Slug));
            await DrainAsync(runner, run.Id);
            await TickAsync(runner, run.Id);
            clock.Start();
            await TickAsync(runner, run.Id);
            clock.Stop();
        });

        clock.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(20));
        var parked = await _harness.LoadRunAsync(run.Id);
        parked.Actions[0].Wait!.Poll!.LastOutcome.Should().Be(WorkflowPollOutcome.TimedOut);
        (await DeliveriesAsync(job.Subject)).Should().HaveCount(
            2, "the request gives up before the poll is cut off, so the hung call is recorded too");
    }

    [Fact]
    public async Task A_poll_keeps_an_outbound_time_limit_that_is_shorter_than_its_own()
    {
        var job = await RequestAsync();
        var held = new TaskCompletionSource<TimeSpan>(TaskCreationOptions.RunContinuationsAsynchronously);
        OAuthProviderStub.Route(job.Host, async (_, ct) =>
        {
            var clock = Stopwatch.StartNew();
            try
            {
                await Task.Delay(Timeout.Infinite, ct);
            }
            finally
            {
                held.TrySetResult(clock.Elapsed);
            }

            return OAuthProviderStub.Json(HttpStatusCode.OK, Done);
        });
        using var host = fixture.WithWebHostBuilder(b =>
        {
            // The limit every connector call has on this host. A connector holds none of its own.
            b.UseSetting(OutboundResilienceOptions.AttemptTimeoutSecondsKey, "1");
            b.ConfigureServices(services =>
                services.AddHttpClient("ExternalApi").ConfigurePrimaryHttpMessageHandler(() => new OAuthProviderStub()));
        });
        host.Services.GetRequiredService<OutboundResilience>().Options.AttemptTimeout.Should().Be(TimeSpan.FromSeconds(1));

        var parked = await OneTickAsync(job, Step(job.Request.Slug), RunnerOn(host.Services));

        parked.Actions[0].Wait!.Poll!.LastOutcome.Should().Be(WorkflowPollOutcome.TimedOut);
        OAuthProviderStub.CallsTo(job.Host).Should().HaveCount(1);
        (await held.Task.WaitAsync(TimeSpan.FromSeconds(30), Ct)).Should().BeLessThan(
            TimeSpan.FromSeconds(5), "the host allows 1 second, and a poll's own limit is 9");
    }

    // ---- the bounds --------------------------------------------------------------------------------

    [Fact]
    public async Task Many_polling_runs_send_no_more_than_the_ceiling_a_minute()
    {
        var job = await RequestAsync();
        Answers(job.Host, (HttpStatusCode.OK, Working));
        const int bound = 3;
        var runner = Runner(new() { [WorkflowWaitLimits.MaxPollingRunsKey] = (await PollingCountAsync() + bound).ToString() });
        var ids = new List<Guid>();

        await _harness.WithHostedRunnerPausedAsync(async () =>
        {
            for (var i = 0; i < bound * 3; i++)
            {
                ids.Add((await SeedAsync(job, Step(job.Request.Slug, ("Interval", "1m")))).Id);
            }

            await DrainAsync(runner, [.. ids]);
            foreach (var id in ids)
            {
                if ((await _harness.LoadRunAsync(id)).Status == RunStatus.Parked)
                {
                    await MakeDueAsync(id);
                }
            }

            await DrainAsync(runner, [.. ids]);
        });

        OAuthProviderStub.CallsTo(job.Host).Should().HaveCount(bound, "one minute's tick of every run that may poll");
    }

    [Fact]
    public async Task A_polling_run_counts_in_both_tenant_bounds()
    {
        var job = await RequestAsync();
        // An EntryState wait needs a type with a lifecycle.
        await AddLifecycleAsync(job.Subject.Type);
        var pollingBound = await PollingCountAsync() + 1;
        var waitingBound = 0;
        var onePoll = Runner(new() { [WorkflowWaitLimits.MaxPollingRunsKey] = pollingBound.ToString() });
        WorkflowRun first = null!, second = null!, other = null!, third = null!, last = null!;

        await _harness.WithHostedRunnerPausedAsync(async () =>
        {
            first = await SeedAsync(job, Step(job.Request.Slug));
            await DrainAsync(onePoll, first.Id);
            second = await SeedAsync(job, Step(job.Request.Slug));
            await DrainAsync(onePoll, second.Id);
            other = await SeedAsync(job, StateStep());
            await DrainAsync(onePoll, other.Id);

            // Room for one more waiting run, which the next polling run takes.
            waitingBound = await ParkedCountAsync() + 1;
            var oneMore = Runner(new() { [WorkflowWaitLimits.MaxWaitingRunsKey] = waitingBound.ToString() });
            third = await SeedAsync(job, Step(job.Request.Slug));
            await DrainAsync(oneMore, third.Id);
            last = await SeedAsync(job, StateStep());
            await DrainAsync(oneMore, last.Id);
        });

        (await _harness.LoadRunAsync(first.Id)).Status.Should().Be(RunStatus.Parked);
        var full = (await _harness.LoadRunAsync(second.Id)).Actions[0];
        full.Status.Should().NotBe(AttemptStatus.Parked, "the polling bound is full");
        full.Error.Should().Be(WorkflowWaitLimits.AtThePollingBound(pollingBound));
        (await _harness.LoadRunAsync(other.Id)).Status.Should().Be(RunStatus.Parked, "a wait that does not poll is not in it");
        (await _harness.LoadRunAsync(third.Id)).Status.Should().Be(RunStatus.Parked);
        var over = (await _harness.LoadRunAsync(last.Id)).Actions[0];
        over.Status.Should().NotBe(AttemptStatus.Parked, "the polling run is one of the waiting runs too");
        over.Error.Should().Be(WorkflowWaitLimits.AtTheBound(waitingBound));
    }

    [Fact]
    public async Task A_real_tenant_does_not_poll_when_the_step_opens()
    {
        var job = await RequestAsync();
        Answers(job.Host, (HttpStatusCode.OK, Done));
        var runner = Runner();
        WorkflowRun run = null!;

        await _harness.WithHostedRunnerPausedAsync(async () =>
        {
            run = await SeedAsync(job, Step(job.Request.Slug));
            await DrainAsync(runner, run.Id);
        });

        var parked = await _harness.LoadRunAsync(run.Id);
        parked.Status.Should().Be(RunStatus.Parked);
        parked.Actions[0].Wait!.Poll!.Count.Should().Be(0);
        OAuthProviderStub.CallsTo(job.Host).Should().BeEmpty();
    }

    [Fact]
    public async Task The_dry_run_shows_the_poll_call_with_a_stand_in_job()
    {
        var job = await RequestAsync();
        var client = await CallerAsync(fixture, [SystemCapabilities.ManageRequests], job.Subject.Type);
        var url = $"/api/requests/{job.Request.Slug}/dry-run/{job.Subject.EntryId}";

        var response = await client.PostAsync(url + "?poll=true", null, Ct);
        var body = await response.Content.ReadAsStringAsync(Ct);

        response.StatusCode.Should().Be(HttpStatusCode.OK, body);
        body.Should().Contain("/jobs/sample-job");
        using var doc = JsonDocument.Parse(body);
        doc.RootElement.GetProperty("wouldSend").GetBoolean().Should().BeTrue(body);

        await StoreMethodAsync(job.Request.Slug, "POST");
        var refused = await client.PostAsync(url + "?poll=true", null, Ct);
        (await refused.Content.ReadAsStringAsync(Ct)).Should().Contain("A poll sends only GET");
    }

    [Fact]
    public async Task A_poll_in_one_tenant_reads_that_tenants_request()
    {
        var callers = new ConfigCallers(fixture);
        var slug = "status-" + Guid.NewGuid().ToString("n")[..10];
        var tenants = new[] { await callers.TenantAsync(), await callers.TenantAsync() };
        var hosts = new[] { NewHost(), NewHost() };
        var entries = new[] { Guid.NewGuid(), Guid.NewGuid() };
        var runs = new List<Guid>();
        for (var i = 0; i < 2; i++)
        {
            await StoreTenantRequestAsync(callers, tenants[i], slug, hosts[i], entries[i]);
            Answers(hosts[i], (HttpStatusCode.OK, Working));
        }

        var runner = Runner();
        await _harness.WithHostedRunnerPausedAsync(async () =>
        {
            for (var i = 0; i < 2; i++)
            {
                var run = await _harness.SeedRunAsync(Guid.NewGuid(), entries[i],
                    [Step(slug, ("Job", $"job-{i}"))], shape: r => r.ContentType = "note", tenant: tenants[i]);
                runs.Add(run.Id);
            }

            await DrainAllAsync(runner);
            for (var i = 0; i < 2; i++)
            {
                await MakeDueAsync(runs[i], tenant: tenants[i]);
            }

            await DrainAllAsync(runner);
        });

        for (var i = 0; i < 2; i++)
        {
            OAuthProviderStub.CallsTo(hosts[i]).Should().ContainSingle().Which.Path.Should().Be($"/jobs/job-{i}");
        }
    }

    // ---- the job and the connector's field grants ---------------------------------------------------

    [Theory]
    [InlineData("Ssn", false)]
    [InlineData("data.Ssn", false)] // the form a workflow fills in, which Job must keep as written
    [InlineData("Perk", false)]
    [InlineData("Vault", true)]
    public async Task A_job_that_reads_a_field_the_connector_may_not_send_is_refused_at_save_and_at_open(string field, bool granted)
    {
        var job = await RequestAsync(granted: granted ? [field] : []);
        Answers(job.Host, (HttpStatusCode.OK, Working));
        var runner = Runner();
        WorkflowRun run = null!;

        var errors = await ErrorsAsync(Workflow(job.Subject.Type, Step(job.Request.Slug, ("Job", $"{{{{{field}}}}}")).Parameters));
        await _harness.WithHostedRunnerPausedAsync(async () =>
        {
            run = await SeedAsync(job, Step(job.Request.Slug, ("Job", $"{{{{{field}}}}}")));
            await DrainAsync(runner, run.Id);
        });

        errors.Should().Contain(e => e.StartsWith("actions[0].parameters.Job:"));
        var failed = await _harness.LoadRunAsync(run.Id);
        failed.Actions[0].Status.Should().Be(AttemptStatus.Failed);
        failed.Actions[0].Error.Should().Contain("Job reads something this poll may not send").And.NotContain(field);
        OAuthProviderStub.CallsTo(job.Host).Should().BeEmpty();
    }

    [Fact]
    public async Task A_grant_removed_while_a_run_waits_stops_the_next_poll()
    {
        var job = await RequestAsync(granted: ["Ssn"]);
        Answers(job.Host, (HttpStatusCode.OK, Working));
        var runner = Runner();
        WorkflowRun run = null!;

        await _harness.WithHostedRunnerPausedAsync(async () =>
        {
            run = await SeedAsync(job, Step(job.Request.Slug, ("Job", "{{Ssn}}")));
            await DrainAsync(runner, run.Id);
            await TickAsync(runner, run.Id);
            await RequestKit.SetGrantsAsync(fixture, job.Subject, []);
            await TickAsync(runner, run.Id);
        });

        var failed = await _harness.LoadRunAsync(run.Id);
        failed.Actions[0].Status.Should().Be(AttemptStatus.Failed);
        failed.Actions[0].Error.Should().Contain("Job reads something this poll may not send").And.NotContain(SsnValue);
        OAuthProviderStub.CallsTo(job.Host).Should().HaveCount(1, "the refused poll sends nothing");
    }

    [Fact]
    public async Task A_granted_field_in_the_job_is_sent_and_is_in_no_delivery_row_or_log()
    {
        var job = await RequestAsync(granted: ["Ssn"], path: "/jobs?id={{poll.job}}",
            shape: request => request.HeaderTemplates = new() { ["X-Job"] = "{{poll.job}}" });
        Answers(job.Host, (HttpStatusCode.InternalServerError, "{}"));
        var lines = CapturedLogs.Start();
        WorkflowRun parked;

        try
        {
            parked = await OneTickAsync(job, Step(job.Request.Slug, ("Job", "{{Ssn}}")));
        }
        finally
        {
            CapturedLogs.Stop();
        }

        OAuthProviderStub.CallsTo(job.Host).Should().ContainSingle().Which.Headers!["X-Job"].Should().Be(SsnValue);
        var row = (await DeliveriesAsync(job.Subject)).Should().ContainSingle().Subject;
        row.RequestHeaders["X-Job"].Should().NotContain(SsnValue);
        JsonSerializer.Serialize(row).Should().NotContain(SsnValue);
        lines.Should().NotContain(line => line.Contains(SsnValue));
        (await ViewAsync(parked.Id)).Should().NotContain(SsnValue);
    }

    [Fact]
    public async Task A_saver_who_may_not_read_a_granted_field_the_job_names_cannot_save()
    {
        var job = await RequestAsync(granted: ["Ssn"]);
        var (saver, _) = await UserAsync(fixture, [], job.Subject.Type);

        var missing = await MissingAsync(saver,
            Workflow(job.Subject.Type, Step(job.Request.Slug, ("Job", "{{Ssn}}")).Parameters));

        missing.Should().ContainSingle().Which.Should().Contain(job.Subject.Type + ".Ssn").And.NotContain(SsnValue);
    }

    [Fact]
    public async Task A_job_from_an_earlier_steps_output_is_sent()
    {
        var job = await RequestAsync();
        Answers(job.Host, (HttpStatusCode.OK, Working));
        var earlier = WorkflowStopHarness.Finished(AttemptStatus.Succeeded);
        earlier.Outputs = new() { ["jobId"] = "job-42" };
        var runner = Runner();
        WorkflowRun run = null!;

        await _harness.WithHostedRunnerPausedAsync(async () =>
        {
            run = await _harness.SeedRunAsync(Guid.NewGuid(), job.Subject.EntryId,
                [earlier, Step(job.Request.Slug, ("Job", "{{actions.0.jobId}}"))], shape: r => r.ContentType = job.Subject.Type);
            await DrainAsync(runner, run.Id);
            await TickAsync(runner, run.Id, step: 1);
        });

        OAuthProviderStub.CallsTo(job.Host).Should().ContainSingle().Which.Path.Should().Be("/jobs/job-42");
    }

    [Fact]
    public async Task A_job_that_reads_an_output_no_step_kept_is_tried_again_and_sends_nothing()
    {
        var job = await RequestAsync();
        Answers(job.Host, (HttpStatusCode.OK, Working));
        WorkflowRun run = null!;

        await _harness.WithHostedRunnerPausedAsync(async () =>
        {
            run = await _harness.SeedRunAsync(Guid.NewGuid(), job.Subject.EntryId,
                [WorkflowStopHarness.Finished(AttemptStatus.Succeeded), Step(job.Request.Slug, ("Job", "{{actions.0.jobId}}"))],
                shape: r => r.ContentType = job.Subject.Type);
            await DrainAsync(Runner(), run.Id);
        });

        var step = (await _harness.LoadRunAsync(run.Id)).Actions[1];
        step.Status.Should().Be(AttemptStatus.Pending, "an earlier step can still be waiting on its retry");
        step.Error.Should().Contain("jobId");
        OAuthProviderStub.CallsTo(job.Host).Should().BeEmpty();
    }

    [Fact]
    public async Task A_request_that_reads_the_job_fails_a_step_that_gives_none_and_sends_nothing()
    {
        var job = await RequestAsync();
        Answers(job.Host, (HttpStatusCode.OK, Working));

        var run = await OneTickAsync(job, Step(job.Request.Slug, ("Job", null)));

        run.Actions[0].Error.Should().Contain("the step gives no Job");
        OAuthProviderStub.CallsTo(job.Host).Should().BeEmpty();
    }

    [Fact]
    public async Task A_state_that_repeats_the_connectors_token_is_a_bad_poll()
    {
        var token = Name("echoed");
        var job = await RequestAsync();
        await BearerAsync(job.Subject, token);
        Answers(job.Host, (HttpStatusCode.OK, $"{{\"state\":\"{token}\"}}"));

        var parked = await OneTickAsync(job, Step(job.Request.Slug));

        var poll = parked.Actions[0].Wait!.Poll!;
        poll.LastOutcome.Should().Be(WorkflowPollOutcome.NoStatus);
        poll.Failures.Should().Be(1);
    }

    [Fact]
    public async Task A_granted_field_in_the_job_is_not_sent_from_a_Hidden_entry()
    {
        var job = await RequestAsync(granted: ["Ssn"], entryLevel: SensitivityLevel.Hidden);
        Answers(job.Host, (HttpStatusCode.OK, Working));

        var failed = await OpenedAsync(job, Step(job.Request.Slug, ("Job", "{{Ssn}}")));

        failed.Actions[0].Status.Should().Be(AttemptStatus.Failed);
        failed.Actions[0].Error.Should().Contain("Job reads something this poll may not send").And.NotContain(SsnValue);
        OAuthProviderStub.CallsTo(job.Host).Should().BeEmpty();
    }

    [Fact]
    public async Task A_job_longer_than_a_template_may_be_is_refused_in_the_polls_own_words()
    {
        var job = await RequestAsync();
        Answers(job.Host, (HttpStatusCode.OK, Working));
        var tooLong = new string('x', TemplateHoles.MaxScanLength + 1);

        var failed = await OpenedAsync(job, Step(job.Request.Slug, ("Job", tooLong)));

        failed.Actions[0].Status.Should().Be(AttemptStatus.Failed);
        failed.Actions[0].Error.Should().Contain("Job reads something this poll may not send");
        OAuthProviderStub.CallsTo(job.Host).Should().BeEmpty();
    }

    [Fact]
    public async Task A_workflow_that_was_never_saved_has_its_parameters_checked_when_the_step_opens()
    {
        var job = await RequestAsync();
        Answers(job.Host, (HttpStatusCode.OK, Working));

        var failed = await OpenedAsync(job, Step(job.Request.Slug, ("Failed", "[\"done\"]")));

        failed.Actions[0].Status.Should().Be(AttemptStatus.Failed);
        failed.Actions[0].Error.Should().Contain("A value may not be in both Done and Failed.");
        OAuthProviderStub.CallsTo(job.Host).Should().BeEmpty();
    }

    [Fact]
    public async Task A_parked_runs_parameters_are_checked_again_before_a_poll_is_sent()
    {
        var job = await RequestAsync();
        Answers(job.Host, (HttpStatusCode.OK, Working));
        var runner = Runner();
        WorkflowRun run = null!;

        await _harness.WithHostedRunnerPausedAsync(async () =>
        {
            run = await SeedAsync(job, Step(job.Request.Slug));
            await DrainAsync(runner, run.Id);
            await EditAsync(run.Id, r => r.Actions[0].Parameters["Failed"] = "[\"done\"]");
            await TickAsync(runner, run.Id);
        });

        var failed = await _harness.LoadRunAsync(run.Id);
        failed.Actions[0].Status.Should().Be(AttemptStatus.Failed);
        failed.Actions[0].Error.Should().Contain("A value may not be in both Done and Failed.");
        OAuthProviderStub.CallsTo(job.Host).Should().BeEmpty();
    }

    [Fact]
    public async Task A_run_parked_on_a_poll_finishes_on_the_definition_it_was_queued_with()
    {
        var job = await RequestAsync();
        Answers(job.Host, (HttpStatusCode.OK, Done));
        var admin = await _harness.AdminAsync();
        var (before, after, added) = (Address(), Address(), Address());
        var queued = Step(job.Request.Slug).Parameters;
        // Under these lists the job's answer of done is a failure.
        var edited = Step(job.Request.Slug, ("Done", "[\"finished\"]"), ("Failed", "[\"done\"]")).Parameters;
        var name = WorkflowStopHarness.NewName("1203-edit");
        var type = job.Subject.Type;
        var runner = Runner();
        Guid workflow = default, run = default;

        await _harness.WithHostedRunnerPausedAsync(async () =>
        {
            workflow = await IdOfAsync(admin.PostAsJsonAsync("/api/workflows", PollThenMail(name, type, queued, before), Ct));
            run = await IdOfAsync(
                admin.PostAsJsonAsync($"/api/workflows/{workflow}/run", new { entryId = job.Subject.EntryId }, Ct), "runId");
            await DrainAsync(runner, run);
            (await _harness.LoadRunAsync(run)).Status.Should().Be(RunStatus.Parked);

            await IdOfAsync(admin.PutAsJsonAsync(
                $"/api/workflows/{workflow}", PollThenMail(name, type, edited, after, added), Ct));
            await TickAsync(runner, run);
        });

        var saved = (await _harness.LoadWorkflowAsync(workflow))!;
        saved.Actions.Should().HaveCount(3, "the edit was saved while the run waited");
        saved.Actions[0].Parameters["Failed"].Should().Be("[\"done\"]");
        var done = await _harness.LoadRunAsync(run);
        done.Status.Should().Be(RunStatus.Succeeded, done.Actions[0].Error);
        done.Actions.Should().HaveCount(2, "a step added after the run was queued is not part of it");
        Services.GetRequiredService<RecordingEmailService>().Messages.Select(m => m.To)
            .Should().ContainSingle(to => to == before).And.NotContain(after).And.NotContain(added);
    }

    [Fact]
    public async Task A_done_job_fails_when_the_sender_leaves_out_an_output_the_request_keeps()
    {
        var job = await RequestAsync();
        var sender = new RequestOutputsActionTests.IgnoringSender(new() { ["status"] = "done" });
        var context = new WorkflowContext
        {
            Parameters = Step(job.Request.Slug).Parameters,
            Content = await EntryAsync(fixture, job.Subject),
            TriggerEvent = WorkflowEvents.Created,
        };
        using var scope = Services.CreateScope();
        var trigger = new PollWaitTrigger(
            scope.ServiceProvider.GetRequiredService<IQuerySession>(),
            scope.ServiceProvider.GetRequiredService<IRequestComposer>(),
            sender);

        var result = await trigger.PollAsync(context, new WorkflowWait { Kind = trigger.Kind, Key = job.Request.Slug }, Ct);

        result.IsFailed.Should().BeTrue();
        result.Reason.Should().Contain("the sender did not return all of them");
    }

    // ---- helpers -----------------------------------------------------------------------------------

    private async Task AddLifecycleAsync(string type)
    {
        await using var session = _harness.Store.LightweightSession();
        var definition = await session.Query<ContentTypeDefinition>().SingleAsync(t => t.Name == type, Ct);
        definition.Lifecycle = new LifecycleDefinition { States = ["Waiting", "Approved"], InitialState = "Waiting" };
        session.Update(definition);
        await session.SaveChangesAsync(Ct);
    }

    private sealed record Polled(RequestKit.Subject Subject, RequestDefinition Request, string Host);

    private string NewHost()
    {
        var host = $"{Name("poll")}-api.example";
        _hosts.Add(host);
        return host;
    }

    private async Task<Polled> RequestAsync(
        string[]? granted = null, string path = "/jobs/{{poll.job}}", Action<RequestDefinition>? shape = null,
        SensitivityLevel entryLevel = SensitivityLevel.Public)
    {
        var subject = await GrantKit.SeedAsync(fixture, granted ?? [], entryLevel);
        var host = NewHost();
        await ConnectorAsync(subject, c => c.BaseUrl = "https://" + host);

        var request = RequestKit.Definition(subject, body: null, path);
        request.Method = "GET";
        request.Outputs = new() { ["url"] = "$.url" };
        shape?.Invoke(request);
        await StoreAsync(fixture, request);

        return new Polled(subject, request, host);
    }

    private static void Answers(string host, params (HttpStatusCode Status, string Body)[] answers)
    {
        var next = -1;
        OAuthProviderStub.Route(host, (_, _) =>
        {
            var (status, body) = answers[Math.Min(Interlocked.Increment(ref next), answers.Length - 1)];
            return Task.FromResult(OAuthProviderStub.Json(status, body));
        });
    }

    private static Task<HttpResponseMessage> Bad(string answer) => answer switch
    {
        "status" => Task.FromResult(OAuthProviderStub.Json(HttpStatusCode.InternalServerError, Working)),
        "not-json" => Task.FromResult(OAuthProviderStub.Json(HttpStatusCode.OK, "<html>")),
        "no-path" => Task.FromResult(OAuthProviderStub.Json(HttpStatusCode.OK, "{\"other\":1}")),
        "too-long" => Task.FromResult(OAuthProviderStub.Json(HttpStatusCode.OK, $"{{\"state\":\"{new string('x', 300)}\"}}")),
        _ => Task.FromException<HttpResponseMessage>(new InvalidOperationException("no route to the provider")),
    };

    private static WorkflowActionAttempt Step(string slug, params (string Key, string? Value)[] changes)
    {
        var step = WorkflowStopHarness.Waiting("Wait", due: true);
        // What queuing a run gives a Wait that does not say.
        step.OnFailure = WorkflowFailurePolicy.Halt;
        step.Parameters = new()
        {
            ["Until"] = "Poll", ["Request"] = slug, ["Job"] = "job-7", ["Interval"] = "5m", ["Status"] = "$.state",
            ["Done"] = "[\"done\",\"completed\"]", ["Failed"] = "[\"error\"]", ["Timeout"] = "6h",
        };
        foreach (var (key, value) in changes)
        {
            if (value is null)
            {
                step.Parameters.Remove(key);
            }
            else
            {
                step.Parameters[key] = value;
            }
        }

        step.Capture = ["result", "status", "url"];
        return step;
    }

    private static WorkflowActionAttempt StateStep()
    {
        var step = WorkflowStopHarness.Waiting("Wait", due: true);
        step.Parameters = new() { ["Until"] = "EntryState", ["State"] = "Approved", ["Timeout"] = "2h" };
        return step;
    }

    private Task<WorkflowRun> SeedAsync(Polled job, WorkflowActionAttempt step) => _harness.SeedRunAsync(
        Guid.NewGuid(), job.Subject.EntryId, [step, WorkflowStopHarness.Waiting(due: true)],
        shape: r => r.ContentType = job.Subject.Type);

    /// <summary>Runs the step as far as opening its wait, with no poll.</summary>
    private async Task<WorkflowRun> OpenedAsync(Polled job, WorkflowActionAttempt step)
    {
        WorkflowRun run = null!;

        await _harness.WithHostedRunnerPausedAsync(async () =>
        {
            run = await SeedAsync(job, step);
            await DrainAsync(Runner(), run.Id);
        });

        return await _harness.LoadRunAsync(run.Id);
    }

    /// <summary>Parks the run and makes its first poll.</summary>
    private async Task<WorkflowRun> OneTickAsync(Polled job, WorkflowActionAttempt step, WorkflowRunner? runner = null)
    {
        runner ??= Runner();
        WorkflowRun run = null!;

        await _harness.WithHostedRunnerPausedAsync(async () =>
        {
            run = await SeedAsync(job, step);
            await DrainAsync(runner, run.Id);
            await TickAsync(runner, run.Id);
        });

        return await _harness.LoadRunAsync(run.Id);
    }

    private WorkflowRunner Runner(Dictionary<string, string>? settings = null) => RunnerOn(Services, settings);

    private static WorkflowRunner RunnerOn(IServiceProvider services, Dictionary<string, string>? settings = null) => new(
        services,
        services.GetRequiredService<ILogger<WorkflowRunner>>(),
        new ConfigurationBuilder()
            .AddConfiguration(services.GetRequiredService<IConfiguration>())
            .AddInMemoryCollection((settings ?? []).ToDictionary(p => p.Key, p => (string?)p.Value))
            .Build(),
        services.GetRequiredService<WorkflowMetrics>());

    private async Task TickAsync(WorkflowRunner runner, Guid id, int step = 0)
    {
        await MakeDueAsync(id, step);
        await DrainAsync(runner, id);
    }

    private async Task DrainAsync(WorkflowRunner runner, params Guid[] ids)
    {
        while (await runner.RunOnceAsync(Ct))
        {
            await using var session = _harness.Store.QuerySession();
            var due = await session.Query<WorkflowRun>()
                .Where(WorkflowExecutors.DueFor(WorkflowExecutors.BuiltIn, DateTimeOffset.UtcNow))
                .Where(r => r.Id.IsOneOf(ids))
                .AnyAsync(Ct);
            if (!due)
            {
                return;
            }
        }
    }

    private static async Task DrainAllAsync(WorkflowRunner runner)
    {
        for (var pass = 0; pass < 500 && await runner.RunOnceAsync(Ct); pass++)
        {
        }
    }

    private Task MakeDueAsync(Guid runId, int step = 0, string? tenant = null) => EditAsync(runId, run =>
    {
        var poll = run.Actions[step].Wait!.Poll!;
        poll.NextAt = (poll.NextAt ?? DateTimeOffset.UtcNow) - TimeSpan.FromMinutes(10);
    }, tenant);

    private Task ExpireAsync(Guid runId) => EditAsync(
        runId, run => run.Actions[0].Wait!.Deadline = DateTimeOffset.UtcNow.AddMinutes(-1));

    private async Task EditAsync(Guid runId, Action<WorkflowRun> change, string? tenant = null)
    {
        await using var session = tenant is null ? _harness.Store.LightweightSession() : _harness.Store.LightweightSession(tenant);
        var run = (await session.LoadAsync<WorkflowRun>(runId, Ct))!;

        change(run);
        run.Recompute();
        session.Update(run);
        await session.SaveChangesAsync(Ct);
    }

    private async Task<int> ParkedCountAsync()
    {
        await using var session = _harness.Store.QuerySession();
        return await session.Query<WorkflowRun>().CountAsync(r => r.Status == RunStatus.Parked, Ct);
    }

    private async Task<int> PollingCountAsync()
    {
        await using var session = _harness.Store.QuerySession();
        return await session.Query<WorkflowRun>().CountAsync(r => r.Status == RunStatus.Parked && r.ParkedPolling, Ct);
    }

    private async Task<string> ViewAsync(Guid runId)
    {
        var client = await _harness.AdminAsync();
        return await client.GetStringAsync($"/api/workflow-runs/{runId}", Ct);
    }

    private async Task<IReadOnlyList<WebhookDelivery>> DeliveriesAsync(RequestKit.Subject subject)
    {
        await using var session = _harness.Store.QuerySession();
        var connector = await session.Query<Connector>().FirstAsync(c => c.Slug == subject.ConnectorSlug, Ct);
        return await session.Query<WebhookDelivery>().Where(d => d.ConnectorId == connector.Id).ToListAsync(Ct);
    }

    private async Task ConnectorAsync(RequestKit.Subject subject, Action<Connector> change)
    {
        await using var session = _harness.Store.LightweightSession();
        var connector = await session.Query<Connector>().FirstAsync(c => c.Slug == subject.ConnectorSlug, Ct);
        change(connector);
        session.Store(connector);
        await session.SaveChangesAsync(Ct);
    }

    private async Task BearerAsync(RequestKit.Subject subject, string token)
    {
        var id = Guid.Empty;
        await ConnectorAsync(subject, c =>
        {
            id = c.Id;
            c.Auth = ConnectorAuth.BearerToken;
            c.SecretKeys = [ConnectorSecretKeys.Token];
        });

        await StoreAsync(fixture, new ConnectorSecret
        {
            Id = Guid.NewGuid(),
            ConnectorId = id,
            Key = ConnectorSecretKeys.Token,
            ProtectedValue = fixture.Services.GetRequiredService<IConnectorSecretProtector>().Protect(token),
        });
    }

    private async Task ClientCredentialsAsync(RequestKit.Subject subject, FakeProvider provider)
    {
        var id = Guid.Empty;
        await ConnectorAsync(subject, c =>
        {
            id = c.Id;
            c.BaseUrl = provider.BaseUrl;
            c.Auth = ConnectorAuth.OAuth2ClientCredentials;
            c.Settings = new()
            {
                [ConnectorSettingKeys.TokenUrl] = provider.TokenUrl,
                [ConnectorSettingKeys.ClientId] = OAuthConnectors.ClientIdOf(provider),
            };
            c.SecretKeys = [ConnectorSecretKeys.ClientSecret];
        });

        await StoreAsync(fixture, new ConnectorSecret
        {
            Id = Guid.NewGuid(),
            ConnectorId = id,
            Key = ConnectorSecretKeys.ClientSecret,
            ProtectedValue = fixture.Services.GetRequiredService<IConnectorSecretProtector>().Protect("client-secret"),
        });
    }

    private async Task SetDataAsync(RequestKit.Subject subject, string field, string value)
    {
        await using var session = _harness.Store.LightweightSession();
        var entry = (await session.LoadAsync<Content>(subject.EntryId, Ct))!;
        entry.Data[field] = value;
        session.Store(entry);
        await session.SaveChangesAsync(Ct);
    }

    private async Task StoreMethodAsync(string slug, string method)
    {
        await using var session = _harness.Store.LightweightSession();
        var request = await session.Query<RequestDefinition>().FirstAsync(r => r.Slug == slug, Ct);
        request.Method = method;
        session.Store(request);
        await session.SaveChangesAsync(Ct);
    }

    private static Task StoreTenantRequestAsync(ConfigCallers callers, string tenant, string slug, string host, Guid entry) =>
        callers.StoreInTenantAsync(
            tenant,
            ConfigCallers.Type("note", ("Title", "string")),
            new Content
            {
                Id = entry, ContentType = "note", Status = ContentStatus.Published, Data = new() { ["Title"] = "t" },
            },
            new Connector
            {
                Id = Guid.NewGuid(), Name = "Jobs", Slug = "jobs", BaseUrl = "https://" + host, Auth = ConnectorAuth.None,
            },
            new RequestDefinition
            {
                Id = Guid.NewGuid(), Name = "Status", Slug = slug, ConnectorSlug = "jobs", Method = "GET",
                PathTemplate = "/jobs/{{poll.job}}",
            });

    private static string Address() => $"poll-{Guid.NewGuid():N}@example.com";

    /// <summary>A poll, then one email to each address, in the shape the save routes take.</summary>
    private static object PollThenMail(string name, string type, Dictionary<string, string> poll, params string[] to) => new
    {
        name,
        triggerContentType = type,
        triggerEvent = WorkflowEvents.Created,
        actions = to
            .Select(address => new
            {
                type = "Email",
                parameters = new Dictionary<string, string> { ["To"] = address, ["Subject"] = "s", ["Body"] = "b" },
            })
            .Prepend(new { type = "Wait", parameters = poll })
            .ToArray(),
    };

    /// <summary>The id a route answered with, after it accepted the request.</summary>
    private static async Task<Guid> IdOfAsync(Task<HttpResponseMessage> sent, string property = "id")
    {
        var response = await sent;
        var body = await response.Content.ReadAsStringAsync(Ct);
        response.IsSuccessStatusCode.Should().BeTrue(body);
        using var doc = JsonDocument.Parse(body);
        return doc.RootElement.GetProperty(property).GetGuid();
    }

    private static WorkflowDefinition Workflow(string type, Dictionary<string, string> parameters) => new()
    {
        Name = $"poll-{Guid.NewGuid():N}"[..20],
        TriggerContentType = type,
        TriggerEvent = WorkflowEvents.Created,
        Actions = [new WorkflowAction { Type = "Wait", Parameters = parameters }],
    };

    private async Task<List<string>> ErrorsAsync(WorkflowDefinition workflow)
    {
        using var scope = fixture.Services.CreateScope();
        var result = await scope.ServiceProvider.GetRequiredService<IWorkflowSchemaValidator>().ValidateAsync(workflow, Ct);
        return [.. result.Errors.Select(e => $"{e.Field}: {e.Message}")];
    }

    private async Task<List<string>> MissingAsync(Guid saver, WorkflowDefinition workflow)
    {
        using var scope = fixture.Services.CreateScope();
        var sp = scope.ServiceProvider;
        var principal = new ClaimsPrincipal(new ClaimsIdentity([new Claim("UserId", saver.ToString())], "test"));
        return await WorkflowSaveRights.MissingAsync(
            sp.GetRequiredService<IDocumentSession>(), sp.GetRequiredService<IPermissionResolver>(),
            sp.GetRequiredService<IWorkflowPluginRegistry>(), principal, workflow, Ct,
            sp.GetRequiredService<ISensitivityService>());
    }
}
