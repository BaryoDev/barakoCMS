using System.Net;
using barakoCMS.Features.Workflows;
using barakoCMS.Features.Workflows.Actions;
using barakoCMS.Features.Workflows.Outbox;
using barakoCMS.Infrastructure.Http;
using barakoCMS.Infrastructure.Security;
using barakoCMS.Models;
using Marten;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace BarakoCMS.Tests;

/// <summary>
/// The background jobs that visit tenants, built over one host and driven a pass at a time, with the
/// rows a test puts in a tenant for them.
/// </summary>
internal sealed class TenantJobs(WebApplication host, IConfiguration? configuration = null)
{
    private static CancellationToken Ct => Xunit.TestContext.Current.CancellationToken;

    public IDocumentStore Store => host.Services.GetRequiredService<IDocumentStore>();

    public IConfiguration Configuration => configuration ?? host.Services.GetRequiredService<IConfiguration>();

    public Prometheus.CollectorRegistry Registry { get; } = Prometheus.Metrics.NewCustomRegistry();

    /// <summary>The URL of every message and build sent, in the order they went.</summary>
    public List<string> Sent { get; } = [];

    public WorkflowRunner Runner() => new(
        host.Services, NullLogger<WorkflowRunner>.Instance, Configuration, new WorkflowMetrics(Registry));

    public OutboxSender Outbox() => new(Store, new RecordingTransport(Sent), Configuration, NullLogger<OutboxSender>.Instance);

    public BuildHookSweepService BuildHooks() => new(
        Store, Configuration, new RecordingClientFactory(Sent), host.Services.GetRequiredService<ISecretProtector>(),
        new OutboundAddressGuard(
            resolve: (_, _) => Task.FromResult(new[] { IPAddress.Parse("203.0.113.10") }),
            isBlocked: _ => false),
        NullLoggerFactory.Instance, TimeProvider.System);

    /// <summary>Removes every tenant and every row of the three tables the jobs read.</summary>
    public async Task ResetAsync()
    {
        foreach (var type in new[] { typeof(Tenant), typeof(WorkflowRun), typeof(OutboxMessage), typeof(PendingBuild) })
        {
            await Store.Advanced.Clean.DeleteDocumentsByTypeAsync(type, Ct);
        }

        Sent.Clear();
    }

    public async Task<string> TenantAsync(string slug, TenantStatus status = TenantStatus.Active)
    {
        await using var session = Store.LightweightSession();
        session.Store(new Tenant { Id = Guid.NewGuid(), Slug = slug, Name = slug, Status = status });
        await session.SaveChangesAsync(Ct);
        return slug;
    }

    public async Task StoreAsync<T>(string tenant, params T[] documents) where T : notnull
    {
        await using var session = Store.LightweightSession(tenant);
        session.Store<T>(documents);
        await session.SaveChangesAsync(Ct);
    }

    /// <summary>A run with one action of a type nothing handles, which fails for good the first time it runs.</summary>
    public static WorkflowRun Run(
        AttemptStatus status = AttemptStatus.Pending, DateTimeOffset? retryAt = null, DateTimeOffset? createdAt = null)
    {
        var run = new WorkflowRun
        {
            Id = Guid.NewGuid(),
            WorkflowDefinitionId = Guid.NewGuid(),
            WorkflowName = "Tenant pass",
            ContentId = Guid.NewGuid(),
            ContentType = "article",
            TriggerEvent = "Published",
            CreatedAt = createdAt ?? DateTimeOffset.UtcNow,
        };
        run.Actions.Add(new WorkflowActionAttempt
        {
            Ordinal = 0,
            ActionType = "NoSuchAction",
            IdempotencyKey = $"{run.Id:N}-0",
            Status = status,
            NextAttemptAt = retryAt,
        });
        run.Recompute();
        return run;
    }

    public static OutboxMessage Message(string tenant, DateTimeOffset due, OutboxStatus status = OutboxStatus.Pending) => new()
    {
        Id = Guid.NewGuid(),
        Tenant = tenant,
        ContentType = "article",
        ContentId = Guid.NewGuid(),
        Topic = "articles",
        MessageType = "published",
        Url = $"https://receiver.example/{tenant}",
        Body = "{}",
        CreatedAt = due,
        NextAttemptAt = due,
        Status = status,
    };

    public static PendingBuild Build(string tenant, DateTimeOffset fireAt) => new()
    {
        Id = $"build-{tenant}",
        ActionKey = $"build-{tenant}",
        TenantId = tenant,
        FireAt = fireAt,
        Parameters = new Dictionary<string, string>
        {
            ["Preset"] = "netlify",
            ["Url"] = $"https://api.netlify.com/build_hooks/{tenant}",
        },
    };

    /// <summary>One tenant with rows for every job and nothing due: finished work, and work due tomorrow.</summary>
    public async Task<string> IdleTenantAsync(string slug)
    {
        var tomorrow = DateTimeOffset.UtcNow.AddDays(1);
        await TenantAsync(slug);
        await StoreAsync(slug, Run(AttemptStatus.Succeeded), Run(retryAt: tomorrow));
        await StoreAsync(slug, Message(slug, tomorrow), Message(slug, DateTimeOffset.UtcNow, OutboxStatus.Delivered));
        await StoreAsync(slug, Build(slug, tomorrow));
        return slug;
    }

    private sealed class RecordingTransport(List<string> sent) : IOutboxTransport
    {
        public Task<OutboxSendResult> SendAsync(OutboxMessage message, CancellationToken ct)
        {
            sent.Add(message.Url);
            return Task.FromResult(OutboxSendResult.Ok(200, 1));
        }
    }

    private sealed class RecordingClientFactory(List<string> sent) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(new Handler(sent));

        private sealed class Handler(List<string> sent) : HttpMessageHandler
        {
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
            {
                sent.Add(request.RequestUri!.ToString());
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{}") });
            }
        }
    }
}
