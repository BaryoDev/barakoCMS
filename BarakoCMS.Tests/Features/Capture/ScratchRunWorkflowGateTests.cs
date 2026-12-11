using System.Collections.Concurrent;
using System.Diagnostics;
using System.Reflection;
using System.Text.Json;
using barakoCMS.Core.Interfaces;
using barakoCMS.Features.Workflows;
using barakoCMS.Infrastructure.Capture;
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

    private sealed class EmailingHandler(IEmailService mail) : IWorkflowRunFailureHandler
    {
        public bool SafeInConfigTest => true;

        public Task OnRunFailedAsync(WorkflowRunFailure failure, CancellationToken ct) =>
            mail.SendEmailAsync("owner@example.test", "A run failed", failure.Run.WorkflowName, ct);
    }

    private sealed class CountingHandler(Calls calls) : IWorkflowRunFailureHandler
    {
        public Task OnRunFailedAsync(WorkflowRunFailure failure, CancellationToken ct)
        {
            calls.Add("handler:" + failure.Run.Id);
            return Task.CompletedTask;
        }
    }

    private WebApplicationFactory<Program> HostWith(Calls calls, RecordingEmailProvider? mail = null)
    {
        var host = _fixture.WithWebHostBuilder(b => b.ConfigureTestServices(services =>
        {
            ScratchSeed.WithoutJanitor(services);
            services.AddScoped<IWorkflowAction>(_ => new Probe(Safe, true, calls));
            services.AddScoped<IWorkflowAction>(_ => new Probe(Unsafe, false, calls));
            services.AddScoped<IWorkflowRunFailureHandler, EmailingHandler>();
            services.AddScoped<IWorkflowRunFailureHandler>(_ => new CountingHandler(calls));
            if (mail is not null)
            {
                services.AddScoped<IEmailService>(_ => mail);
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
        partitions.SetValue(runner, new[] { tenant });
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

    private async Task<Guid> SeedAsync(string tenant, params string[] actionTypes)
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
        for (var i = 0; i < actionTypes.Length; i++)
        {
            run.Actions.Add(new WorkflowActionAttempt { Ordinal = i, ActionType = actionTypes[i], IdempotencyKey = $"{run.Id:N}-{i}" });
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
        var id = await SeedAsync(tenant, Unsafe);

        await _fixture.WithWorkflowRunnersPausedAsync(() => DrainAsync(RunnerOf(host), tenant), Ct);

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
        var id = await SeedAsync(tenant, "NoSuchAction");

        await _fixture.WithWorkflowRunnersPausedAsync(() => DrainAsync(RunnerOf(host), tenant), Ct);

        calls.Seen.Should().Contain("handler:" + id);
    }
}
