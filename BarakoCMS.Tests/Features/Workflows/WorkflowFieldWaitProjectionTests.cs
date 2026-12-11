using barakoCMS.Core.Interfaces;
using barakoCMS.Features.Workflows;
using barakoCMS.Infrastructure.Multitenancy;
using barakoCMS.Models;
using FluentAssertions;
using JasperFx.Events;
using Marten;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;

namespace BarakoCMS.Tests.Features.Workflows;

/// <summary>
/// What <c>WorkflowProjection</c> does with the events that change entry data when a run may be
/// waiting on a field: an edit queues its workflows and wakes the waits, a job's change only wakes them.
/// </summary>
/// <remarks>
/// Both collaborators are substitutes that record the call, so what is asserted is what the projection
/// asked for and what it left alone.
/// </remarks>
public class WorkflowFieldWaitProjectionTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly IServiceProvider _services = Substitute.For<IServiceProvider>();
    private readonly IDocumentOperations _ops = Substitute.For<IDocumentOperations>();
    private readonly IWorkflowRunQueue _queue = Substitute.For<IWorkflowRunQueue>();
    private readonly IWorkflowWaits _waits = Substitute.For<IWorkflowWaits>();
    private readonly Guid _contentId = Guid.NewGuid();

    public WorkflowFieldWaitProjectionTests()
    {
        var scopes = Substitute.For<IServiceScopeFactory>();
        var scope = Substitute.For<IServiceScope>();

        _services.GetService(typeof(IServiceScopeFactory)).Returns(scopes);
        _services.GetService(typeof(TenantContext)).Returns(new TenantContext());
        _services.GetService(typeof(IWorkflowRunQueue)).Returns(_queue);
        _services.GetService(typeof(IWorkflowWaits)).Returns(_waits);
        scopes.CreateScope().Returns(scope);
        scope.ServiceProvider.Returns(_services);

        _ops.LoadAsync<Content>(_contentId, Arg.Any<CancellationToken>())
            .Returns(new Content { Id = _contentId, ContentType = "Article", Data = new Dictionary<string, object>() });
        _queue.EnqueueAsync(Arg.Any<Content>(), Arg.Any<string>(), Arg.Any<long>(), Arg.Any<CancellationToken>()).Returns(1);
    }

    [Fact]
    public async Task An_edit_queues_its_workflows_and_wakes_the_runs_waiting_on_a_field_of_the_entry()
    {
        await new WorkflowProjection(_services).Project(Updated(JasperFx.StorageConstants.DefaultTenantId), _ops, CancellationToken.None);

        await _queue.Received(1).EnqueueAsync(Arg.Any<Content>(), WorkflowEvents.Updated, Arg.Any<long>(), Arg.Any<CancellationToken>());
        await _waits.Received(1).SignalAsync(
            EntryFieldWaitTrigger.KindName, EntryFieldWaitTrigger.KeyOf(_contentId), null, Arg.Any<DateTimeOffset?>(), Arg.Any<CancellationToken>());
    }

    /// <summary>
    /// A rename, convert, remove or recount changes the field and nobody edited the entry, so a workflow
    /// that listens for edits does not start. The wait still has to hear of it.
    /// </summary>
    [Fact]
    public async Task A_field_change_job_wakes_the_runs_waiting_on_a_field_and_queues_no_workflow()
    {
        await new WorkflowProjection(_services).Project(Changed(JasperFx.StorageConstants.DefaultTenantId), _ops, CancellationToken.None);

        await _waits.Received(1).SignalAsync(
            EntryFieldWaitTrigger.KindName, EntryFieldWaitTrigger.KeyOf(_contentId), null, Arg.Any<DateTimeOffset?>(), Arg.Any<CancellationToken>());
        await _queue.DidNotReceiveWithAnyArgs().EnqueueAsync(default!, default!, default, Ct);
        _ops.ReceivedCalls().Should().BeEmpty("a job's change records no missed trigger and loads nothing to queue");
    }

    [Fact]
    public async Task A_scratch_tenant_signals_nothing_for_either_event()
    {
        var scratch = ScratchTenants.NewSlug();
        var projection = new WorkflowProjection(_services);

        await projection.Project(Updated(scratch), _ops, CancellationToken.None);
        await projection.Project(Changed(scratch), _ops, CancellationToken.None);

        await _waits.DidNotReceiveWithAnyArgs().SignalAsync(default!, default!, default, default, Ct);
        await _queue.DidNotReceiveWithAnyArgs().EnqueueAsync(default!, default!, default, Ct);
    }

    /// <summary>
    /// The deadline is the net for a signal that never lands, so a signal that fails is logged and
    /// dropped, and the edit still queues what it queues.
    /// </summary>
    [Fact]
    public async Task A_signal_that_fails_does_not_stop_the_edit_from_queueing_its_workflows()
    {
        _waits.SignalAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<DateTimeOffset?>(), Arg.Any<CancellationToken>())
            .Returns<Task<int>>(_ => throw new InvalidOperationException("The database is away."));

        var project = () => new WorkflowProjection(_services).Project(Updated(JasperFx.StorageConstants.DefaultTenantId), _ops, CancellationToken.None);

        await project.Should().NotThrowAsync();
        await _queue.Received(1).EnqueueAsync(Arg.Any<Content>(), WorkflowEvents.Updated, Arg.Any<long>(), Arg.Any<CancellationToken>());
    }

    private IEvent<barakoCMS.Events.ContentUpdated> Updated(string tenant) => Envelope(
        new barakoCMS.Events.ContentUpdated(_contentId, new Dictionary<string, object>(), Guid.NewGuid(), null, DateTime.UtcNow), tenant);

    private IEvent<barakoCMS.Events.ContentFieldChanged> Changed(string tenant) => Envelope(
        new barakoCMS.Events.ContentFieldChanged(_contentId, "Status", new Dictionary<string, object>(), null, Guid.NewGuid(), DateTime.UtcNow), tenant);

    private static IEvent<T> Envelope<T>(T data, string tenant) where T : notnull
    {
        var e = Substitute.For<IEvent<T>>();
        e.Data.Returns(data);
        e.TenantId.Returns(tenant);
        e.Sequence.Returns(42L);
        return e;
    }
}
