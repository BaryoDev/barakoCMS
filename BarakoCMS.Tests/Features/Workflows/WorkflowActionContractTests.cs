using FluentAssertions;
using Xunit;
using barakoCMS.Features.Workflows;
using barakoCMS.Models;

namespace BarakoCMS.Tests.Features.Workflows;

/// <summary>
/// What <see cref="IWorkflowAction"/> asks of an action.
/// </summary>
/// <remarks>
/// <c>ExecuteAsync</c> is gone and <c>RunAsync</c> with parameters has no default, so an action
/// compiled against 5.x that implements only <c>ExecuteAsync</c> has nothing to run and its type
/// does not load. <c>ModuleLoadFailureTests</c> loads one built that way and checks the host
/// refuses it. These tests hold the shape of the interface that makes that so.
/// </remarks>
public class WorkflowActionContractTests
{
    private static readonly Type[] RunSignature = [typeof(Dictionary<string, string>), typeof(Content), typeof(CancellationToken)];

    [Fact]
    public void The_interface_no_longer_declares_ExecuteAsync()
    {
        typeof(IWorkflowAction).GetMethods().Select(m => m.Name).Should().NotContain("ExecuteAsync");
    }

    [Fact]
    public void RunAsync_with_parameters_has_no_default_so_an_action_must_implement_it()
    {
        var run = typeof(IWorkflowAction).GetMethod(nameof(IWorkflowAction.RunAsync), RunSignature);

        run.Should().NotBeNull();
        run!.IsAbstract.Should().BeTrue(
            "a default here would let an action built for ExecuteAsync load and then do nothing");
    }

    [Fact]
    public async Task The_context_overload_passes_the_contexts_parameters_and_content_to_RunAsync_with_parameters()
    {
        var parameters = new Dictionary<string, string> { ["to"] = "a@example.com" };
        var content = new Content { Id = Guid.NewGuid(), ContentType = "article" };
        using var cts = new CancellationTokenSource();
        var action = new Recording();

        IWorkflowAction viaInterface = action;
        var result = await viaInterface.RunAsync(
            new WorkflowContext { Parameters = parameters, Content = content, TriggerEvent = "Created" }, cts.Token);

        result.Succeeded.Should().BeTrue();
        action.Parameters.Should().BeSameAs(parameters);
        action.Content.Should().BeSameAs(content);
        action.Token.Should().Be(cts.Token);
    }

    private sealed class Recording : IWorkflowAction
    {
        public string Type => "Recording";

        public Dictionary<string, string>? Parameters { get; private set; }

        public Content? Content { get; private set; }

        public CancellationToken Token { get; private set; }

        public Task<WorkflowActionResult> RunAsync(Dictionary<string, string> parameters, Content content, CancellationToken ct)
        {
            Parameters = parameters;
            Content = content;
            Token = ct;
            return Task.FromResult(WorkflowActionResult.Success());
        }
    }

    [Fact]
    public void A_failure_carries_its_reason_and_a_success_does_not()
    {
        WorkflowActionResult.Success().Succeeded.Should().BeTrue();
        WorkflowActionResult.Success().Error.Should().BeNull();

        var failure = WorkflowActionResult.Failure("the target answered 500");
        failure.Succeeded.Should().BeFalse();
        failure.Error.Should().Be("the target answered 500");
    }
}
