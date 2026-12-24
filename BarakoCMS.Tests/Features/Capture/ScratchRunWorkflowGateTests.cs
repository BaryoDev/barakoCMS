using System.Collections.Concurrent;
using System.Diagnostics;
using System.Reflection;
using System.Text.Json;
using barakoCMS.Core.Interfaces;
using barakoCMS.Features.WorkflowRuns;
using barakoCMS.Features.Workflows;
using barakoCMS.Infrastructure.Capture;
using barakoCMS.Infrastructure.Http;
using barakoCMS.Infrastructure.Multitenancy;
using barakoCMS.Models;
using barakoCMS.Modules;
using BarakoCMS.Testing.Fixture;
using BarakoCMS.Tests.Features.Tenants;
using FluentAssertions;
using Marten;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace BarakoCMS.Tests.Features.Capture;

/// <summary>
/// An action and a failure handler that do not say they are safe in a configuration test are not run for a scratch tenant,
/// and are run for a real one. A step that is not run is recorded as skipped in a test, with a reason that names the action,
/// and the run goes on.
/// </summary>
/// <remarks>
/// The runner is built on a derived host, because no route starts one for a scratch tenant yet, and its partition list is
/// set by reflection to the scratch slug, since the list the runner scans for itself leaves scratch tenants out. The class
/// writes rows under scratch slugs and pauses the fixture's runner, so it is on the serial list.
/// </remarks>
[Collection("IntegrationSerial")]
public class ScratchRunWorkflowGateTests : IAsyncLifetime
{
    private const string Safe = "ProbeSafe";
    private const string Unsafe = "ProbeUnsafe";
    private const string Failing = "ProbeFailing";
    private const string FailingError = "The probe failed on purpose.";

    private readonly IntegrationTestFixture _fixture;
    private readonly List<string> _slugs = [];
    private readonly List<WebApplicationFactory<Program>> _hosts = [];

    public ScratchRunWorkflowGateTests(IntegrationTestFixture fixture) => _fixture = fixture;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private IDocumentStore Store => _fixture.Services.GetRequiredService<IDocumentStore>();

    public ValueTask InitializeAsync() => ValueTask.CompletedTask;

    public async ValueTask DisposeAsync()
    {
        _hosts.ForEach(h => h.Dispose());
        foreach (var slug in _slugs)
        {
            await using var session = Store.LightweightSession(slug);
            session.DeleteWhere<WorkflowRun>(_ => true);
            await session.SaveChangesAsync();
        }

        await ScratchSeed.ForgetAsync(Store, _slugs);
    }

    /// <summary>What the probes and the handlers were asked to do, in order.</summary>
    internal sealed class Calls
    {
        private readonly ConcurrentQueue<string> _seen = new();

        public IReadOnlyList<string> Seen => [.. _seen];

        public void Add(string what) => _seen.Enqueue(what);
    }

    private sealed class Probe(string type, bool safe, Calls calls) : IWorkflowAction
    {
        public string Type => type;

        public bool HonoursIdempotencyKey => true;

        public bool SafeInConfigTest => safe;

        public Task<WorkflowActionResult> RunAsync(Dictionary<string, string> parameters, Content content, CancellationToken ct)
        {
            calls.Add(type);
            return Task.FromResult(WorkflowActionResult.Success());
        }
    }

    /// <summary>An action that has opted in and always fails for good.</summary>
    private sealed class FailingProbe(Calls calls) : IWorkflowAction
    {
        public string Type => Failing;

        public bool HonoursIdempotencyKey => true;

        public bool SafeInConfigTest => true;

        public Task<WorkflowActionResult> RunAsync(Dictionary<string, string> parameters, Content content, CancellationToken ct)
        {
            calls.Add(Failing);
            return Task.FromResult(WorkflowActionResult.PermanentFailure(FailingError));
        }
    }

    private sealed class EmailingHandler(IEmailService mail, Calls calls) : IWorkflowRunFailureHandler
    {
        public bool SafeInConfigTest => true;

        public Task OnRunFailedAsync(WorkflowRunFailure failure, CancellationToken ct)
        {
            calls.Add("opted-in-handler:" + failure.Run.Id);
            return mail.SendEmailAsync("owner@example.test", "A run failed", failure.Run.WorkflowName, ct);
        }
    }

    private sealed class CountingHandler(Calls calls) : IWorkflowRunFailureHandler
    {
        public Task OnRunFailedAsync(WorkflowRunFailure failure, CancellationToken ct)
        {
            calls.Add("handler:" + failure.Run.Id);
            return Task.CompletedTask;
        }
    }

    private sealed class HttpProbe(IHttpClientFactory clients, Calls calls) : IWorkflowAction
    {
        public string Type => "ProbeHttp";

        public bool HonoursIdempotencyKey => true;

        public bool SafeInConfigTest => true;

        public async Task<WorkflowActionResult> RunAsync(Dictionary<string, string> parameters, Content content, CancellationToken ct)
        {
            calls.Add("http");
            using var response = await clients.CreateClient(HttpClientNames.ExternalApi)
                .PostAsync("https://drain.example.test/in?token=SECRET", new StringContent("{}"), ct);
            return WorkflowActionResult.Success();
        }
    }

    private WebApplicationFactory<Program> HostWith(Calls calls, RecordingEmailProvider? mail = null, OutboundCaptureHandlerTests.Transport? transport = null)
    {
        var host = _fixture.WithWebHostBuilder(b => b.ConfigureTestServices(services =>
        {
            ScratchSeed.WithoutJanitor(services);
            services.AddScoped<IWorkflowAction>(_ => new Probe(Safe, true, calls));
            services.AddScoped<IWorkflowAction>(_ => new Probe(Unsafe, false, calls));
            services.AddScoped<IWorkflowAction>(_ => new FailingProbe(calls));
            services.AddScoped<IWorkflowRunFailureHandler>(sp => new EmailingHandler(sp.GetRequiredService<IEmailService>(), calls));
            services.AddScoped<IWorkflowRunFailureHandler>(_ => new CountingHandler(calls));
            if (mail is not null)
            {
                services.AddScoped<IEmailService>(_ => mail);
            }

            if (transport is not null)
            {
                services.AddScoped<IWorkflowAction>(sp => new HttpProbe(sp.GetRequiredService<IHttpClientFactory>(), calls));
                services.AddHttpClient(HttpClientNames.ExternalApi).ConfigurePrimaryHttpMessageHandler(() => transport);
            }

            OutboundCaptureSwap.Add(services);
        }));
        _hosts.Add(host);
        return host;
    }

    private static WorkflowRunner RunnerOf(WebApplicationFactory<Program> host) => new(
        host.Services,
        host.Services.GetRequiredService<ILogger<WorkflowRunner>>(),
        host.Services.GetRequiredService<IConfiguration>(),
        host.Services.GetRequiredService<WorkflowMetrics>());

    /// <summary>Points the runner at one tenant, scratch or not, for the pass about to run.</summary>
    private static void Pin(WorkflowRunner runner, string tenant)
    {
        var type = typeof(WorkflowRunner);
        var partitions = type.GetField("_partitions", BindingFlags.Instance | BindingFlags.NonPublic)
            ?? throw new InvalidOperationException("WorkflowRunner has no _partitions field any more. Update this helper.");
        var scanned = type.GetField("_scannedAt", BindingFlags.Instance | BindingFlags.NonPublic)
            ?? throw new InvalidOperationException("WorkflowRunner has no _scannedAt field any more. Update this helper.");
        var due = type.GetField("_due", BindingFlags.Instance | BindingFlags.NonPublic)
            ?? throw new InvalidOperationException("WorkflowRunner has no _due field any more. Update this helper.");
        partitions.SetValue(runner, new[] { tenant });
        due.SetValue(runner, new[] { tenant });
        scanned.SetValue(runner, Stopwatch.GetTimestamp());
    }

    private static async Task DrainAsync(WorkflowRunner runner, string tenant)
    {
        for (var pass = 0; pass < 6; pass++)
        {
            Pin(runner, tenant);
            if (!await runner.RunOnceAsync(Ct))
            {
                return;
            }
        }
    }

    private Task<Guid> SeedAsync(string tenant, params string[] actionTypes) =>
        SeedAttemptsAsync(tenant, [.. actionTypes.Select(t => new WorkflowActionAttempt { ActionType = t })]);

    private async Task<Guid> SeedAttemptsAsync(string tenant, WorkflowActionAttempt[] attempts)
    {
        var contentId = Guid.NewGuid();
        var definitionId = Guid.NewGuid();
        var run = new WorkflowRun
        {
            Id = Guid.NewGuid(),
            WorkflowDefinitionId = definitionId,
            WorkflowName = "Gate " + definitionId.ToString("N")[..8],
            ContentId = contentId,
            ContentType = "article",
            TriggerEvent = "Published",
            TriggeringEventSequence = 1,
            CreatedAt = DateTimeOffset.UtcNow.AddMinutes(-1),
        };
        for (var i = 0; i < attempts.Length; i++)
        {
            attempts[i].Ordinal = i;
            attempts[i].IdempotencyKey = $"{run.Id:N}-{i}";
            run.Actions.Add(attempts[i]);
        }

        run.Recompute();
        await using var session = Store.LightweightSession(tenant);
        session.Store(new WorkflowDefinition { Id = definitionId, Name = run.WorkflowName, TriggerContentType = "article", TriggerEvent = "Published" });
        session.Store(new Content { Id = contentId, ContentType = "article", Status = ContentStatus.Published, Data = new() { ["Title"] = "gate" } });
        session.Store(run);
        await session.SaveChangesAsync(Ct);
        return run.Id;
    }

    private async Task<WorkflowRun> LoadAsync(string tenant, Guid runId)
    {
        await using var session = Store.QuerySession(tenant);
        return (await session.LoadAsync<WorkflowRun>(runId, Ct))!;
    }

    private string NewScratch()
    {
        var slug = ScratchTenants.NewSlug();
        _slugs.Add(slug);
        return slug;
    }

    private string NewReal()
    {
        var slug = $"gate-{Guid.NewGuid():N}"[..20];
        _slugs.Add(slug);
        return slug;
    }

    [Fact]
    public async Task In_a_scratch_tenant_a_step_whose_action_has_not_opted_in_is_not_run_and_is_recorded_as_skipped_in_the_test_with_the_action_named()
    {
        var calls = new Calls();
        var host = HostWith(calls);
        var slug = NewScratch();
        var id = await SeedAsync(slug, Unsafe);

        await _fixture.WithWorkflowRunnersPausedAsync(() => DrainAsync(RunnerOf(host), slug), Ct);

        calls.Seen.Should().BeEmpty("the action was never asked to run");
        var step = (await LoadAsync(slug, id)).Actions[0];
        step.Status.Should().Be(AttemptStatus.Skipped);
        step.SkippedInTest.Should().BeTrue();
        step.HaltedBy.Should().BeNull("it was skipped on its own, not because a step before it failed");
        step.Error.Should().Contain(Unsafe);
    }

    [Fact]
    public async Task In_a_scratch_tenant_the_run_goes_on_after_a_skipped_step_and_an_action_that_opted_in_runs()
    {
        var calls = new Calls();
        var host = HostWith(calls);
        var slug = NewScratch();
        var id = await SeedAsync(slug, Unsafe, Safe);

        await _fixture.WithWorkflowRunnersPausedAsync(() => DrainAsync(RunnerOf(host), slug), Ct);

        calls.Seen.Should().Equal(Safe);
        var run = await LoadAsync(slug, id);
        run.Actions[1].Status.Should().Be(AttemptStatus.Succeeded);
        run.Actions[1].SkippedInTest.Should().BeFalse();
        run.Status.Should().Be(RunStatus.Succeeded, "a step skipped in a test counts as done");
    }

    [Fact]
    public async Task For_a_real_tenant_the_same_action_runs_whatever_it_says_and_nothing_is_recorded_as_skipped_in_a_test()
    {
        var calls = new Calls();
        var host = HostWith(calls);
        var tenant = NewReal();
        Guid id = default;

        await _fixture.WithWorkflowRunnersPausedAsync(async () =>
        {
            id = await SeedAsync(tenant, Unsafe);
            await DrainAsync(RunnerOf(host), tenant);
        }, Ct);

        calls.Seen.Should().Equal(Unsafe);
        var step = (await LoadAsync(tenant, id)).Actions[0];
        step.Status.Should().Be(AttemptStatus.Succeeded);
        step.SkippedInTest.Should().BeFalse();
        JsonSerializer.Serialize(step).Should().NotContain("SkippedInTest", "a real tenant's stored step is the shape it always had");
    }

    [Fact]
    public async Task A_conditional_s_child_that_has_not_opted_in_is_not_run_in_a_scratch_tenant_and_the_note_names_it()
    {
        var calls = new Calls();
        var host = HostWith(calls);
        var slug = NewScratch();
        var children = JsonSerializer.Serialize(new[] { new { Type = Unsafe, Parameters = new Dictionary<string, string>() } });

        WorkflowActionResult result;
        using (var scope = host.Services.CreateScopeForTenant(slug))
        {
            await using var actions = WorkflowActionSet.Build(scope.ServiceProvider, NullLogger.Instance);
            result = await actions.Find("Conditional")!.RunAsync(
                new() { ["Condition"] = "{{status}} == Published", ["ThenActions"] = children },
                new Content { Id = Guid.NewGuid(), ContentType = "article", Status = ContentStatus.Published, Data = new() { ["Title"] = "gate" } }, Ct);
        }

        calls.Seen.Should().BeEmpty();
        result.Succeeded.Should().BeTrue(result.Error);
        result.Note.Should().Contain(Unsafe);
    }

    [Fact]
    public async Task A_failure_handler_that_has_opted_in_runs_for_a_scratch_tenant_and_its_email_is_captured_and_not_sent()
    {
        var calls = new Calls();
        var mail = new RecordingEmailProvider();
        var host = HostWith(calls, mail);
        var slug = NewScratch();
        host.Services.GetRequiredService<OutboundCaptureRegistry>().Begin(slug);
        await SeedAsync(slug, "NoSuchAction");

        await _fixture.WithWorkflowRunnersPausedAsync(() => DrainAsync(RunnerOf(host), slug), Ct);

        mail.Sent.Should().BeEmpty();
        var captured = host.Services.GetRequiredService<OutboundCaptureRegistry>().Find(slug)!.Items;
        captured.Should().ContainSingle(i => i.Kind == "email").Which.Fields["to"].Should().Be("owner@example.test");
        calls.Seen.Should().ContainSingle(c => c.StartsWith("opted-in-handler:", StringComparison.Ordinal), "the handler that said it is safe was called, once");
        calls.Seen.Should().NotContain(c => c.StartsWith("handler:", StringComparison.Ordinal), "the one that did not say so was not");
    }

    [Fact]
    public async Task A_failure_handler_that_has_not_opted_in_is_not_called_for_a_scratch_tenant()
    {
        var calls = new Calls();
        var host = HostWith(calls, new RecordingEmailProvider());
        var slug = NewScratch();
        await SeedAsync(slug, "NoSuchAction");

        await _fixture.WithWorkflowRunnersPausedAsync(() => DrainAsync(RunnerOf(host), slug), Ct);

        calls.Seen.Should().NotContain(c => c.StartsWith("handler:", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_failure_handler_that_has_not_opted_in_is_called_for_a_real_tenant()
    {
        var calls = new Calls();
        var host = HostWith(calls, new RecordingEmailProvider());
        var tenant = NewReal();
        Guid id = default;

        await _fixture.WithWorkflowRunnersPausedAsync(async () =>
        {
            id = await SeedAsync(tenant, "NoSuchAction");
            await DrainAsync(RunnerOf(host), tenant);
        }, Ct);

        calls.Seen.Should().Contain("handler:" + id);
    }

    private static string Branch(params (string Type, string? Children)[] children) => JsonSerializer.Serialize(
        children.Select(c => new
        {
            Type = c.Type,
            Parameters = c.Children is null
                ? new Dictionary<string, string>()
                : new Dictionary<string, string> { ["Condition"] = "{{status}} == Published", ["ThenActions"] = c.Children },
        }));

    private Task<WorkflowActionResult> RunConditionalAsync(WebApplicationFactory<Program> host, string slug, string children) =>
        RunWithAsync(host, slug, new() { ["Condition"] = "{{status}} == Published", ["ThenActions"] = children });

    private async Task<WorkflowActionResult> RunWithAsync(WebApplicationFactory<Program> host, string slug, Dictionary<string, string> parameters)
    {
        using var scope = host.Services.CreateScopeForTenant(slug);
        await using var actions = WorkflowActionSet.Build(scope.ServiceProvider, NullLogger.Instance);
        return await actions.Find("Conditional")!.RunAsync(
            parameters,
            new Content { Id = Guid.NewGuid(), ContentType = "article", Status = ContentStatus.Published, Data = new() { ["Title"] = "gate" } }, Ct);
    }

    [Fact]
    public async Task A_nested_conditional_passes_what_it_did_not_run_up_so_the_outer_note_names_it()
    {
        var calls = new Calls();
        var host = HostWith(calls);
        var slug = NewScratch();
        var inner = Branch((Unsafe, null), (Safe, null));
        var outer = Branch(("Conditional", inner));

        var result = await RunConditionalAsync(host, slug, outer);

        calls.Seen.Should().Equal(Safe);
        result.Succeeded.Should().BeTrue(result.Error);
        result.Note.Should().Contain(Unsafe, "the child was not run two levels down and the outer branch says so");
    }

    private const string Unevaluable = "data.Count >";

    /// <summary>A Conditional child whose condition cannot be evaluated, so its else branch runs.</summary>
    private static string UnevaluableChild(params (string Type, string? Children)[] elseChildren) => JsonSerializer.Serialize(new[]
    {
        new
        {
            Type = "Conditional",
            Parameters = new Dictionary<string, string> { ["Condition"] = Unevaluable, ["ElseActions"] = Branch(elseChildren) },
        },
    });

    private static string Both(string first, string second) =>
        JsonSerializer.Serialize(JsonSerializer.Deserialize<JsonElement[]>(first)!.Concat(JsonSerializer.Deserialize<JsonElement[]>(second)!));

    [Fact]
    public async Task A_real_tenant_s_nested_conditional_with_a_condition_that_cannot_be_evaluated_leaves_the_outer_result_as_it_always_was()
    {
        var calls = new Calls();
        var host = HostWith(calls);
        var real = NewReal();

        var alone = await RunWithAsync(host, real, new() { ["Condition"] = Unevaluable, ["ElseActions"] = Branch((Safe, null)) });
        var outer = await RunConditionalAsync(host, real, UnevaluableChild((Safe, null)));

        alone.Note.Should().NotBeNullOrEmpty("the condition cannot be evaluated, so the Conditional itself says so");
        outer.Succeeded.Should().BeTrue(outer.Error);
        outer.Error.Should().BeNull("master returns a plain success for the outer branch");
        outer.Note.Should().BeNull("the nested condition's note is not passed up in a real tenant");
        calls.Seen.Should().Equal(Safe, Safe);
    }

    [Fact]
    public async Task A_real_tenant_s_failing_branch_with_a_nested_conditional_that_cannot_be_evaluated_has_the_message_master_has()
    {
        var calls = new Calls();
        var host = HostWith(calls);
        var children = Both(UnevaluableChild((Safe, null)), Branch(("NoSuchAction", null)));

        var result = await RunConditionalAsync(host, NewReal(), children);

        result.Succeeded.Should().BeFalse();
        result.Retryable.Should().BeFalse("one child succeeded, so a retry would send it again");
        result.Error.Should().Be("1 of 2 child action(s) failed in the then branch: NoSuchAction.");
        result.Note.Should().BeNull();
        calls.Seen.Should().Equal(Safe);
    }

    [Fact]
    public async Task A_scratch_nested_conditional_passes_up_only_what_the_gate_did_not_run_and_not_its_condition_note()
    {
        var calls = new Calls();
        var host = HostWith(calls);

        var result = await RunConditionalAsync(host, NewScratch(), UnevaluableChild((Unsafe, null)));

        calls.Seen.Should().BeEmpty();
        result.Succeeded.Should().BeTrue(result.Error);
        result.Note.Should().Contain(Unsafe).And.NotContain("could not be evaluated");
    }

    [Fact]
    public async Task A_conditional_branch_that_has_a_failing_child_and_a_child_not_run_in_a_test_still_names_the_one_not_run()
    {
        var calls = new Calls();
        var host = HostWith(calls);
        var slug = NewScratch();

        var result = await RunConditionalAsync(host, slug, Branch((Unsafe, null), ("NoSuchAction", null)));

        calls.Seen.Should().BeEmpty();
        result.Succeeded.Should().BeFalse();
        result.Error.Should().Contain("NoSuchAction").And.Contain(Unsafe, "the failure message lists what the gate did not run");
        result.Note.Should().Contain(Unsafe);
    }

    [Fact]
    public async Task A_nested_conditional_that_fails_still_names_what_it_did_not_run_in_the_outer_failure()
    {
        var calls = new Calls();
        var host = HostWith(calls);
        var slug = NewScratch();
        var inner = Branch((Unsafe, null), ("NoSuchAction", null));

        var result = await RunConditionalAsync(host, slug, Branch(("Conditional", inner), (Safe, null)));

        calls.Seen.Should().Equal(Safe);
        result.Succeeded.Should().BeFalse();
        result.Error.Should().Contain(Unsafe);
    }

    [Fact]
    public async Task A_conditional_with_nothing_to_skip_has_no_note_in_a_scratch_tenant_and_a_real_tenant_never_has_one()
    {
        var calls = new Calls();
        var host = HostWith(calls);

        (await RunConditionalAsync(host, NewScratch(), Branch((Safe, null)))).Note.Should().BeNull();
        var real = await RunConditionalAsync(host, NewReal(), Branch((Unsafe, null)));

        real.Succeeded.Should().BeTrue(real.Error);
        real.Note.Should().BeNull();
        calls.Seen.Should().Equal(Safe, Unsafe);
    }

    [Fact]
    public async Task A_conditional_step_of_a_scratch_run_stores_what_it_did_not_run_in_the_step_note_at_every_depth()
    {
        var calls = new Calls();
        var host = HostWith(calls);
        var slug = NewScratch();
        var conditional = new WorkflowActionAttempt
        {
            ActionType = "Conditional",
            Parameters = new()
            {
                ["Condition"] = "{{status}} == Published",
                ["ThenActions"] = Branch(("Conditional", Branch((Unsafe, null)))),
            },
        };
        var id = await SeedAttemptsAsync(slug, [conditional]);

        await _fixture.WithWorkflowRunnersPausedAsync(() => DrainAsync(RunnerOf(host), slug), Ct);

        var step = (await LoadAsync(slug, id)).Actions[0];
        step.Status.Should().Be(AttemptStatus.Succeeded);
        step.SkippedInTest.Should().BeFalse("the Conditional itself ran");
        step.Error.Should().Contain(Unsafe);
        calls.Seen.Should().BeEmpty();
    }

    /// <summary>
    /// Runs a step whose compensation is <paramref name="compensateType"/>, then a step that fails for good and halts, so
    /// the run rolls back.
    /// </summary>
    private async Task<WorkflowRun> RollBackAsync(WebApplicationFactory<Program> host, string tenant, string compensateType)
    {
        var first = new WorkflowActionAttempt { ActionType = Safe, Compensate = new WorkflowCompensation { Type = compensateType } };
        var failing = new WorkflowActionAttempt { ActionType = "NoSuchAction", OnFailure = WorkflowFailurePolicy.Halt };
        Guid id = default;

        await _fixture.WithWorkflowRunnersPausedAsync(async () =>
        {
            id = await SeedAttemptsAsync(tenant, [first, failing]);
            await DrainAsync(RunnerOf(host), tenant);
        }, Ct);

        return await LoadAsync(tenant, id);
    }

    /// <summary>The fields master serves for a compensation, in order.</summary>
    private static readonly string[] MasterCompensationFields =
        ["ActionType", "Status", "Attempts", "NextAttemptAt", "Error", "CompletedAt", "DurationMs"];

    /// <summary>
    /// A real tenant's run is stored with no SkippedInTest anywhere, and each compensation is served with master's fields.
    /// </summary>
    private void ShouldBeStoredAndServedAsOnMaster(WorkflowRun run)
    {
        Store.Options.Serializer().ToJson(run).Should().NotContainEquivalentOf("SkippedInTest", "a real tenant's stored run is the shape it always had");
        foreach (var step in run.Actions.Where(a => a.Compensation is not null))
        {
            step.Compensation!.SkippedInTest.Should().BeFalse();
            using var served = JsonDocument.Parse(JsonSerializer.Serialize(CompensationResponse.From(step.Compensation, step.Compensate?.Type)));
            served.RootElement.EnumerateObject().Select(p => p.Name).Should().Equal(MasterCompensationFields);
        }
    }

    [Fact]
    public async Task A_compensation_the_gate_does_not_run_is_stored_as_not_declared_with_the_flag_and_the_run_reads_incomplete()
    {
        var calls = new Calls();
        var host = HostWith(calls);

        var run = await RollBackAsync(host, NewScratch(), Unsafe);

        calls.Seen.Should().Equal([Safe], "the forward action ran and its compensation did not");
        run.Actions[0].Status.Should().Be(AttemptStatus.Succeeded);
        var undo = run.Actions[0].Compensation!;
        undo.Status.Should().Be(CompensationStatus.NotDeclared);
        undo.SkippedInTest.Should().BeTrue("a later reader tells a compensation not run in a test by the flag, not by the message");
        undo.Error.Should().StartWith("Not run in a configuration test.").And.Contain(Unsafe);
        undo.Attempts.Should().Be(1);
        undo.NextAttemptAt.Should().BeNull("it is not retried");
        undo.CompletedAt.Should().NotBeNull();
        run.Compensation.Should().Be(RunCompensation.Incomplete, "the forward action ran and nothing undid it");
    }

    [Fact]
    public async Task In_a_scratch_tenant_a_compensation_whose_action_has_opted_in_runs_and_the_run_reads_compensated()
    {
        var calls = new Calls();
        var host = HostWith(calls);

        var run = await RollBackAsync(host, NewScratch(), Safe);

        calls.Seen.Should().Equal([Safe, Safe], "the forward action and its compensation both ran");
        var undo = run.Actions[0].Compensation!;
        undo.Status.Should().Be(CompensationStatus.Succeeded);
        undo.SkippedInTest.Should().BeFalse();
        undo.Error.Should().BeNull();
        run.Compensation.Should().Be(RunCompensation.Compensated);
    }

    [Fact]
    public void A_run_s_compensation_is_decided_on_the_status_and_never_on_the_flag_or_the_words_of_the_error()
    {
        static WorkflowRun Undone(CompensationState undo)
        {
            var run = new WorkflowRun { CompensationStartedAt = DateTimeOffset.UtcNow };
            run.Actions.Add(new WorkflowActionAttempt { Status = AttemptStatus.Succeeded, Compensation = undo });
            run.Recompute();
            return run;
        }

        const string Reason = "Not run in a configuration test. The ProbeUnsafe action does not say it is safe in a configuration test, so the step was not run.";
        var byText = Undone(new CompensationState { Status = CompensationStatus.NotDeclared, Error = Reason, CompletedAt = DateTimeOffset.UtcNow });
        var byFlag = Undone(new CompensationState { Status = CompensationStatus.NotDeclared, Error = Reason, SkippedInTest = true, CompletedAt = DateTimeOffset.UtcNow });

        byText.Compensation.Should().Be(RunCompensation.Incomplete);
        byFlag.Compensation.Should().Be(RunCompensation.Incomplete);
    }

    [Fact]
    public async Task A_compensation_that_is_not_declared_in_a_real_tenant_still_leaves_the_run_incomplete()
    {
        var calls = new Calls();
        var host = HostWith(calls);
        var tenant = NewReal();
        var first = new WorkflowActionAttempt { ActionType = Safe, Compensate = new WorkflowCompensation { Type = Unsafe } };
        var second = new WorkflowActionAttempt { ActionType = Safe };
        var failing = new WorkflowActionAttempt { ActionType = "NoSuchAction", OnFailure = WorkflowFailurePolicy.Halt };
        Guid id = default;

        await _fixture.WithWorkflowRunnersPausedAsync(async () =>
        {
            id = await SeedAttemptsAsync(tenant, [first, second, failing]);
            await DrainAsync(RunnerOf(host), tenant);
        }, Ct);

        var run = await LoadAsync(tenant, id);
        run.Actions[0].Compensation!.Status.Should().Be(CompensationStatus.Succeeded, "a real tenant runs the compensation whatever it says");
        var undo = run.Actions[1].Compensation!;
        undo.Status.Should().Be(CompensationStatus.NotDeclared);
        undo.Error.Should().BeNull();
        undo.Attempts.Should().Be(0);
        undo.CompletedAt.Should().NotBeNull();
        run.Compensation.Should().Be(RunCompensation.Incomplete);
        ShouldBeStoredAndServedAsOnMaster(run);
    }

    [Fact]
    public async Task A_real_tenant_s_compensation_that_succeeds_is_stored_and_served_as_on_master_and_the_run_reads_compensated()
    {
        var calls = new Calls();
        var host = HostWith(calls);

        var run = await RollBackAsync(host, NewReal(), Unsafe);

        calls.Seen.Should().Equal([Safe, Unsafe], "a real tenant runs the compensation whatever it says");
        var undo = run.Actions[0].Compensation!;
        undo.Status.Should().Be(CompensationStatus.Succeeded);
        undo.Attempts.Should().Be(1);
        undo.Error.Should().BeNull();
        undo.NextAttemptAt.Should().BeNull();
        undo.CompletedAt.Should().NotBeNull();
        run.Compensation.Should().Be(RunCompensation.Compensated);
        ShouldBeStoredAndServedAsOnMaster(run);
    }

    [Fact]
    public async Task A_real_tenant_s_compensation_that_fails_is_stored_and_served_as_on_master_and_the_run_reads_incomplete()
    {
        var calls = new Calls();
        var host = HostWith(calls);

        var run = await RollBackAsync(host, NewReal(), Failing);

        calls.Seen.Should().Equal([Safe, Failing]);
        var undo = run.Actions[0].Compensation!;
        undo.Status.Should().Be(CompensationStatus.Failed);
        undo.Attempts.Should().Be(1);
        undo.Error.Should().Be(FailingError);
        undo.NextAttemptAt.Should().BeNull();
        undo.CompletedAt.Should().NotBeNull();
        run.Compensation.Should().Be(RunCompensation.Incomplete);
        ShouldBeStoredAndServedAsOnMaster(run);
    }

    [Fact]
    public async Task A_real_tenant_s_compensation_whose_action_is_missing_is_stored_and_served_as_on_master_and_the_run_reads_incomplete()
    {
        var calls = new Calls();
        var host = HostWith(calls);

        var run = await RollBackAsync(host, NewReal(), "NoSuchAction");

        calls.Seen.Should().Equal([Safe]);
        var undo = run.Actions[0].Compensation!;
        undo.Status.Should().Be(CompensationStatus.Failed);
        undo.Attempts.Should().Be(1);
        undo.Error.Should().Be("No handler is registered for action type 'NoSuchAction'.");
        undo.NextAttemptAt.Should().BeNull();
        undo.CompletedAt.Should().NotBeNull();
        run.Compensation.Should().Be(RunCompensation.Incomplete);
        ShouldBeStoredAndServedAsOnMaster(run);
    }

    private static readonly WorkflowDrainLimits Roomy = new() { Deadline = WorkflowDrainLimits.DeadlineCeiling };

    [Fact]
    public async Task A_drain_of_a_scratch_tenant_runs_an_action_that_opted_in_skips_one_that_did_not_and_counts_every_attempt()
    {
        var calls = new Calls();
        var host = HostWith(calls);
        var slug = NewScratch();
        var id = await SeedAsync(slug, Safe, Unsafe, Safe);
        WorkflowDrainResult result = null!;

        await _fixture.WithWorkflowRunnersPausedAsync(async () => result = await RunnerOf(host).DrainAsync(slug, Roomy, Ct), Ct);

        calls.Seen.Should().Equal(Safe, Safe);
        var run = await LoadAsync(slug, id);
        run.Actions.Select(a => a.Status).Should().Equal(AttemptStatus.Succeeded, AttemptStatus.Skipped, AttemptStatus.Succeeded);
        run.Actions[1].SkippedInTest.Should().BeTrue();
        run.Actions[1].Error.Should().Contain(Unsafe);
        run.Status.Should().Be(RunStatus.Succeeded);
        result.Attempts.Should().Be(3, "the skipped step is an attempt the drain made, and it went on to the step after it");
        result.Stopped.Should().Be(DrainStop.Idle);
    }

    [Fact]
    public async Task A_drain_of_a_real_tenant_run_runs_an_action_that_has_not_opted_in()
    {
        var calls = new Calls();
        var host = HostWith(calls);
        var tenant = NewReal();
        Guid id = default;

        await _fixture.WithWorkflowRunnersPausedAsync(async () =>
        {
            id = await SeedAsync(tenant, Unsafe);
            await RunnerOf(host).DrainAsync(tenant, Roomy, Ct);
        }, Ct);

        calls.Seen.Should().Equal(Unsafe);
        (await LoadAsync(tenant, id)).Actions[0].SkippedInTest.Should().BeFalse();
    }

    [Fact]
    public async Task An_http_call_made_by_an_action_during_a_drain_with_no_run_open_is_refused_and_never_sent()
    {
        var calls = new Calls();
        var transport = new OutboundCaptureHandlerTests.Transport();
        var host = HostWith(calls, transport: transport);
        var slug = NewScratch();
        var id = await SeedAsync(slug, "ProbeHttp");

        await _fixture.WithWorkflowRunnersPausedAsync(async () => await RunnerOf(host).DrainAsync(slug, Roomy, Ct), Ct);

        calls.Seen.Should().Contain("http", "the action ran and tried to send");
        transport.Calls.Should().Be(0);
        (await LoadAsync(slug, id)).Actions[0].Status.Should().Be(AttemptStatus.Failed);
    }

    [Fact]
    public async Task An_http_call_made_by_an_action_during_a_drain_inside_an_open_run_is_captured_with_its_query_names_and_never_sent()
    {
        var calls = new Calls();
        var transport = new OutboundCaptureHandlerTests.Transport();
        var host = HostWith(calls, transport: transport);
        var slug = NewScratch();
        var registry = host.Services.GetRequiredService<OutboundCaptureRegistry>();
        registry.Begin(slug);
        var id = await SeedAsync(slug, "ProbeHttp");

        try
        {
            await _fixture.WithWorkflowRunnersPausedAsync(async () => await RunnerOf(host).DrainAsync(slug, Roomy, Ct), Ct);

            transport.Calls.Should().Be(0);
            (await LoadAsync(slug, id)).Actions[0].Status.Should().Be(AttemptStatus.Succeeded);
            var item = registry.Find(slug)!.Items.Should().ContainSingle(i => i.Kind == "request").Subject;
            item.Fields["host"].Should().Be("drain.example.test");
            item.Fields["query"].Should().Be("token");
            string.Concat(item.Fields.Values).Should().NotContain("SECRET");
        }
        finally
        {
            registry.End(slug);
        }
    }

    [Fact]
    public async Task A_drain_of_a_failed_scratch_run_calls_the_failure_handler_that_opted_in_and_not_the_one_that_did_not()
    {
        var calls = new Calls();
        var host = HostWith(calls, new RecordingEmailProvider());
        var slug = NewScratch();
        host.Services.GetRequiredService<OutboundCaptureRegistry>().Begin(slug);
        var id = await SeedAsync(slug, "NoSuchAction");

        try
        {
            await _fixture.WithWorkflowRunnersPausedAsync(async () => await RunnerOf(host).DrainAsync(slug, Roomy, Ct), Ct);

            calls.Seen.Should().Contain("opted-in-handler:" + id);
            calls.Seen.Should().NotContain(c => c.StartsWith("handler:", StringComparison.Ordinal));
        }
        finally
        {
            host.Services.GetRequiredService<OutboundCaptureRegistry>().End(slug);
        }
    }
}
