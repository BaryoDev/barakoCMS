using System.Net.Http.Json;
using System.Text.Json;
using barakoCMS.Core.Interfaces;
using barakoCMS.Features.Config.Test;
using barakoCMS.Infrastructure.Capture;
using barakoCMS.Infrastructure.Http;
using barakoCMS.Models;
using barakoCMS.Features.Workflows;
using BarakoCMS.Tests.Features.Capture;
using BarakoCMS.Tests.Features.Tenants;
using FluentAssertions;
using Marten;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Serilog.Core;
using Serilog.Events;
using Serilog.Formatting.Display;

namespace BarakoCMS.Tests.Features.Config.TestRoute;

/// <summary>What the test actions saw, and the gates that hold one of them open.</summary>
internal sealed class Probes
{
    private int _unsafeRuns;

    /// <summary>Times the action that does not say it is safe in a test ran.</summary>
    public int UnsafeRuns => Volatile.Read(ref _unsafeRuns);

    public void Ran() => Interlocked.Increment(ref _unsafeRuns);

    /// <summary>Set when the gate action starts.</summary>
    public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>The gate action ends when this is set.</summary>
    public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>One count for each call to the route whose request has ended on the server, a cancelled one included.</summary>
    public SemaphoreSlim Finished { get; } = new(0);
}

/// <summary>Counts the end of each request to the route on the server, so a test can wait for work that goes on after its client has gone.</summary>
internal sealed class CompletionFilter(Probes probes) : IStartupFilter
{
    public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
    {
        app.Use(async (context, run) =>
        {
            try
            {
                await run();
            }
            finally
            {
                if (context.Request.Path == "/api/config/test")
                {
                    probes.Finished.Release();
                }
            }
        });
        next(app);
    };
}

/// <summary>
/// Keeps every line the host logs, so a test can say what a run did not log. A Serilog sink, since Serilog owns logging in
/// the host and reads its sinks from the container, so a plain ILoggerProvider never sees a line.
/// </summary>
internal sealed class CapturedLogs : ILogEventSink
{
    // Literal rendering, so a string property is not wrapped in quotes in the message text.
    private static readonly MessageTemplateTextFormatter Literal = new("{Message:lj}");

    private readonly List<(string Category, LogEventLevel Level, string Message)> _lines = [];

    public IReadOnlyList<(string Category, LogEventLevel Level, string Message)> Lines
    {
        get
        {
            lock (_lines)
            {
                return [.. _lines];
            }
        }
    }

    public void Emit(LogEvent logEvent)
    {
        using var message = new StringWriter();
        Literal.Format(logEvent, message);
        var category = logEvent.Properties.TryGetValue("SourceContext", out var source) && source is ScalarValue { Value: string name } ? name : string.Empty;
        lock (_lines)
        {
            _lines.Add((category, logEvent.Level, message.ToString()));
        }
    }
}

/// <summary>An action that always fails and never retries, so a run ends Failed with a reason a test can read.</summary>
internal sealed class FailAction : IWorkflowAction
{
    public const string Name = "TestFail";

    public const string Reason = "The test step failed on purpose.";

    public string Type => Name;

    public bool HonoursIdempotencyKey => true;

    public bool SafeInConfigTest => true;

    public Task<WorkflowActionResult> RunAsync(Dictionary<string, string> parameters, Content content, CancellationToken ct) =>
        Task.FromResult(WorkflowActionResult.PermanentFailure(Reason));
}

/// <summary>An action that parks its run on a wait nothing answers, as a wait, a decision or a callback does.</summary>
internal sealed class ParkAction : IWorkflowAction
{
    public const string Name = "TestPark";

    public string Type => Name;

    public bool HonoursIdempotencyKey => true;

    public bool SafeInConfigTest => true;

    public Task<WorkflowActionResult> RunAsync(Dictionary<string, string> parameters, Content content, CancellationToken ct) =>
        Task.FromResult(WorkflowActionResult.Park(new WorkflowWait
        {
            Kind = Name,
            Key = "test-park",
            Description = "a wait nothing answers",
            Deadline = DateTimeOffset.UtcNow.AddHours(1),
        }));
}

/// <summary>An action that waits for <see cref="Probes.Release"/>, so a test can hold a run open without a sleep.</summary>
internal sealed class GateAction(Probes probes) : IWorkflowAction
{
    public const string Name = "TestGate";

    public string Type => Name;

    public bool HonoursIdempotencyKey => true;

    public bool SafeInConfigTest => true;

    public async Task<WorkflowActionResult> RunAsync(Dictionary<string, string> parameters, Content content, CancellationToken ct)
    {
        probes.Entered.TrySetResult();
        await probes.Release.Task.WaitAsync(ct);
        return WorkflowActionResult.Success();
    }
}

/// <summary>An action that never ends on its own, so the deadline of a case is what stops it.</summary>
internal sealed class StallAction : IWorkflowAction
{
    public const string Name = "TestStall";

    public string Type => Name;

    public bool HonoursIdempotencyKey => true;

    public bool SafeInConfigTest => true;

    public async Task<WorkflowActionResult> RunAsync(Dictionary<string, string> parameters, Content content, CancellationToken ct)
    {
        await Task.Delay(Timeout.Infinite, ct);
        return WorkflowActionResult.Success();
    }
}

/// <summary>An action that does not say it is safe in a test. It counts when it runs.</summary>
internal sealed class UnsafeAction(Probes probes) : IWorkflowAction
{
    public const string Name = "TestUnsafe";

    public string Type => Name;

    public bool HonoursIdempotencyKey => true;

    public bool SafeInConfigTest => false;

    public Task<WorkflowActionResult> RunAsync(Dictionary<string, string> parameters, Content content, CancellationToken ct)
    {
        probes.Ran();
        return Task.FromResult(WorkflowActionResult.Success());
    }
}

/// <summary>The real transports behind each sender of a host: a call that reaches one is counted.</summary>
internal sealed class RealSenders
{
    private int _emails;
    private int _sms;

    public int Emails => Volatile.Read(ref _emails);

    public int Sms => Volatile.Read(ref _sms);

    public int Requests => Http.Calls;

    public int Total => Emails + Sms + Requests;

    public OutboundCaptureHandlerTests.Transport Http { get; } = new();

    public IEmailService Email => new CountingEmail(this);

    public ISmsService Text => new CountingSms(this);

    private sealed class CountingEmail(RealSenders owner) : IEmailService
    {
        public Task SendEmailAsync(string to, string subject, string body, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref owner._emails);
            return Task.CompletedTask;
        }

        public Task SendEmailAsync(string to, string subject, string body, IReadOnlyList<EmailAttachment> attachments, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref owner._emails);
            return Task.CompletedTask;
        }
    }

    private sealed class CountingSms(RealSenders owner) : ISmsService
    {
        public Task SendSmsAsync(string to, string message, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref owner._sms);
            return Task.CompletedTask;
        }
    }
}

/// <summary>A host derived from the fixture's with the test actions and counting senders, and the calls the route tests make.</summary>
internal sealed class ConfigTestHost : IAsyncDisposable
{
    private readonly IntegrationTestFixture _fixture;
    private readonly List<string> _slugs = [];

    public ConfigTestHost(
        IntegrationTestFixture fixture, IReadOnlyDictionary<string, string?>? settings = null, Action<IServiceCollection>? configure = null)
    {
        _fixture = fixture;
        Callers = new ConfigCallers(fixture);
        Host = fixture.WithWebHostBuilder(builder =>
        {
            if (settings is not null)
            {
                builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(settings));
            }

            builder.ConfigureTestServices(services =>
            {
                ScratchSeed.WithoutJanitor(services);

                // The fixture's email service is a singleton, which the capture check refuses a run on.
                services.RemoveAll<IEmailService>();
                services.RemoveAll<ISmsService>();
                services.AddScoped<IEmailService>(_ => Real.Email);
                services.AddScoped<ISmsService>(_ => Real.Text);
                services.AddHttpClient(HttpClientNames.ExternalApi).ConfigurePrimaryHttpMessageHandler(() => Real.Http);
                services.AddSingleton(Probes);
                services.AddSingleton<ILogEventSink>(Logs);
                services.AddScoped<IWorkflowAction, GateAction>();
                services.AddScoped<IWorkflowAction, StallAction>();
                services.AddScoped<IWorkflowAction, UnsafeAction>();
                services.AddScoped<IWorkflowAction, FailAction>();
                services.AddScoped<IWorkflowAction, ParkAction>();
                services.AddSingleton<IStartupFilter, CompletionFilter>();
                OutboundCaptureSwap.Add(services);
                configure?.Invoke(services);
            });
        });
        Runner.Ended = slug =>
        {
            _slugs.Add(slug);
            FirstEnded.TrySetResult(slug);
        };
    }

    /// <summary>The slug of the first run that ended, set once its tenant has been removed.</summary>
    public TaskCompletionSource<string> FirstEnded { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public ConfigCallers Callers { get; }

    public WebApplicationFactory<Program> Host { get; }

    public Probes Probes { get; } = new();

    public CapturedLogs Logs { get; } = new();

    public RealSenders Real { get; } = new();

    public ConfigTestRunner Runner => Host.Services.GetRequiredService<ConfigTestRunner>();

    /// <summary>The scratch slugs the runs of this host used, once each run has ended.</summary>
    public IReadOnlyList<string> Slugs => _slugs;

    private IDocumentStore Store => _fixture.Services.GetRequiredService<IDocumentStore>();

    /// <summary>A tenant with a <c>ticket</c> type that has a <c>Title</c>, and a super admin of it on this host.</summary>
    public async Task<(string Tenant, HttpClient Client)> TenantAsync()
    {
        var tenant = await Callers.TenantAsync();
        await Callers.StoreInTenantAsync(tenant, ConfigCallers.Type("ticket", ("Title", "string")));
        return (tenant, await Callers.SuperAdminAsync(tenant, Host));
    }

    public static async Task<(HttpResponseMessage Response, JsonElement Body)> PostAsync(
        HttpClient client, object document, string[]? only = null, CancellationToken? token = null)
    {
        var ct = token ?? TestContext.Current.CancellationToken;
        var response = await client.PostAsJsonAsync("/api/config/test", new { document, only }, ct);
        var text = await response.Content.ReadAsStringAsync(ct);
        return (response, text.StartsWith('{') ? JsonDocument.Parse(text).RootElement.Clone() : JsonDocument.Parse("{}").RootElement);
    }

    /// <summary>A workflow section entry that runs these actions when a ticket is created.</summary>
    public static object Workflow(params object[] actions) => new
    {
        triggerContentTypes = new[] { "ticket" },
        triggerEvents = new[] { "Created" },
        actions,
    };

    /// <summary>A workflow section entry for entries of <paramref name="type"/>, as <see cref="Workflow"/> does for tickets.</summary>
    public static object WorkflowFor(string type, params object[] actions) => new
    {
        triggerContentTypes = new[] { type },
        triggerEvents = new[] { "Created" },
        actions,
    };

    public static object Mail(string to, string subject, string body = "Hello") =>
        new { type = "Email", parameters = new Dictionary<string, string> { ["To"] = to, ["Subject"] = subject, ["Body"] = body } };

    public static object Step(string type, Dictionary<string, string>? parameters = null) =>
        new { type, parameters = parameters ?? [] };

    /// <summary>A case that saves a new ticket and expects what is given. <paramref name="given"/> is the case's <c>given</c>, when it has one.</summary>
    public static Dictionary<string, object> Case(object expect, object? given = null)
    {
        var body = new Dictionary<string, object>
        {
            ["when"] = new { @event = "save", entry = "t1", type = "ticket", data = new { Title = "A" } },
            ["expect"] = expect,
        };
        if (given is not null)
        {
            body["given"] = given;
        }

        return body;
    }

    /// <summary>A case that saves a new entry of <paramref name="type"/> with this title and expects what is given.</summary>
    public static Dictionary<string, object> CaseFor(string type, string title, object expect) => new()
    {
        ["when"] = new { @event = "save", entry = "e1", type, data = new Dictionary<string, string> { ["Title"] = title } },
        ["expect"] = expect,
    };

    /// <summary>The ticket type of <see cref="TenantAsync"/> as a document, for a run that is given no tenant configuration.</summary>
    public static object TicketType() => new
    {
        displayName = "ticket",
        fields = new[] { new { name = "Title", displayName = "Title", type = "string" } },
    };

    public static Dictionary<string, object> Document(object? workflows, params (string Key, object Body)[] cases)
    {
        var document = new Dictionary<string, object> { ["version"] = 1 };
        if (workflows is not null)
        {
            document["workflows"] = workflows;
        }

        if (cases.Length > 0)
        {
            document["tests"] = cases.ToDictionary(c => c.Key, c => c.Body);
        }

        return document;
    }

    public static JsonElement CaseOf(JsonElement body, string key) =>
        body.GetProperty("cases").EnumerateArray().Single(c => c.GetProperty("key").GetString() == key);

    /// <summary>Rows under a slug by source, with the tenant's own row left out.</summary>
    public Task<Dictionary<string, long>> CountsAsync(string slug) =>
        ScratchSeed.CountsAsync(_fixture.Services, slug, TestContext.Current.CancellationToken);

    /// <summary>Fails unless nothing is left under the slug, in any place the walker counts, and the ledger holds no row for it.</summary>
    public async Task AssertRemovedAsync(string slug)
    {
        var ct = TestContext.Current.CancellationToken;
        (await ScratchSeed.TotalAsync(_fixture.Services, Store, slug, ct)).Should().Be(0, $"nothing may be left under {slug}");
        (await ScratchSeed.LedgerRowsAsync(Store, slug, ct)).Should().BeEmpty();
    }

    public async ValueTask DisposeAsync()
    {
        Host.Dispose();
        await ScratchSeed.ForgetAsync(Store, _slugs);
    }
}
