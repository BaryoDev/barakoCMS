using barakoCMS.Core.Interfaces;
using barakoCMS.Features.Workflows.Actions;
using barakoCMS.Infrastructure.Services;
using barakoCMS.Models;
using FluentAssertions;
using Marten;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using Xunit;

namespace BarakoCMS.Tests.Features.Workflows;

public class CreateEntryActionTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static Content Trigger() => new() { Id = Guid.NewGuid(), ContentType = "order" };

    private static (CreateEntryAction Action, IContentCreator Creator, IDocumentSession Session) Build(IReadOnlyList<string> errors, Exception? stageThrows = null, bool busy = false)
    {
        var creator = Substitute.For<IContentCreator>();
        creator.CheckAsync(default!, default, default!, default, default).ReturnsForAnyArgs(call =>
        {
            call.Arg<ContentCreateRequest>().Busy = busy;
            return errors;
        });
        creator.StageAsync(default!, default, default, default)
            .ReturnsForAnyArgs(_ => new Content { Id = Guid.NewGuid(), ContentType = "task" });
        if (stageThrows is not null)
        {
            creator.StageAsync(default!, default, default, default).ThrowsAsyncForAnyArgs(stageThrows);
        }

        var session = Substitute.For<IDocumentSession>();
        return (new CreateEntryAction(session, creator, NullLogger<CreateEntryAction>.Instance), creator, session);
    }

    [Fact]
    public async Task A_valid_entry_is_created_with_the_resolved_fields_and_its_id_is_returned()
    {
        var (action, creator, session) = Build([]);

        var result = await action.RunAsync(
            new Dictionary<string, string>
            {
                ["ContentType"] = "task",
                ["Status"] = "Published",
                ["Data.Title"] = "Review order 7",
            },
            Trigger(),
            Ct);

        result.Succeeded.Should().BeTrue(result.Error);
        result.Outputs.Should().ContainKey("Id");
        var staged = creator.ReceivedCalls()
            .Where(c => c.GetMethodInfo().Name == nameof(IContentCreator.StageAsync))
            .Select(c => (ContentCreateRequest)c.GetArguments()[0]!)
            .ToList();
        staged.Should().HaveCount(1);
        staged[0].ContentType.Should().Be("task");
        staged[0].Status.Should().Be(ContentStatus.Published);
        staged[0].Data["Title"].Should().Be("Review order 7");
        await session.Received(1).SaveChangesAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Invalid_data_fails_the_step_and_nothing_is_staged_or_saved()
    {
        var (action, creator, session) = Build(["Title is required."]);

        var result = await action.RunAsync(
            new Dictionary<string, string> { ["ContentType"] = "task" }, Trigger(), Ct);

        result.Succeeded.Should().BeFalse();
        result.Retryable.Should().BeFalse();
        result.Error.Should().Contain("Title is required.");
        await creator.DidNotReceiveWithAnyArgs().StageAsync(default!, default, default, default);
        await session.DidNotReceiveWithAnyArgs().SaveChangesAsync(default);
    }

    [Fact]
    public async Task A_type_busy_with_a_field_change_fails_the_step_but_is_retried_and_says_so()
    {
        const string refusal = "'task' has a field change running (7). Try again when it completes.";
        var (action, creator, session) = Build([refusal], busy: true);

        var result = await action.RunAsync(
            new Dictionary<string, string> { ["ContentType"] = "task" }, Trigger(), Ct);

        result.Succeeded.Should().BeFalse();
        result.Retryable.Should().BeTrue("the field change completes and the same create then passes");
        result.Error.Should().Contain("task type is busy").And.Contain(refusal);
        await creator.DidNotReceiveWithAnyArgs().StageAsync(default!, default, default, default);
        await session.DidNotReceiveWithAnyArgs().SaveChangesAsync(default);
    }

    [Fact]
    public async Task A_type_the_writer_finds_busy_fails_the_step_the_same_way()
    {
        var (action, _, session) = Build([], stageThrows: new ContentTypeBusyException("'task' has a field change running (7). Try again when it completes."));

        var result = await action.RunAsync(Parameters(), Trigger(), Ct);

        result.Succeeded.Should().BeFalse();
        result.Retryable.Should().BeTrue();
        result.Error.Should().Contain("task type is busy").And.Contain("field change running");
        await session.DidNotReceiveWithAnyArgs().SaveChangesAsync(default);
    }

    [Fact]
    public async Task A_refusal_that_is_not_busy_stays_permanent_beside_a_busy_one()
    {
        var (action, _, _) = Build(["Title is required."], busy: false);

        var result = await action.RunAsync(Parameters(), Trigger(), Ct);

        result.Retryable.Should().BeFalse();
        result.Error.Should().Be("The task entry was refused: Title is required.");
    }

    [Fact]
    public async Task The_entry_is_checked_as_the_workflow_and_not_as_a_user()
    {
        var (action, creator, _) = Build([]);

        await action.RunAsync(new Dictionary<string, string> { ["ContentType"] = "task" }, Trigger(), Ct);

        var check = creator.ReceivedCalls().Where(c => c.GetMethodInfo().Name == nameof(IContentCreator.CheckAsync)).ToList();
        check.Should().HaveCount(1);
        check[0].GetArguments()[1].Should().Be(Guid.Empty);
        ((HttpContext)check[0].GetArguments()[2]!).User.Identity!.IsAuthenticated.Should().BeFalse();
    }

    [Fact]
    public async Task A_missing_content_type_or_an_unknown_status_fails_the_step()
    {
        var (action, creator, _) = Build([]);

        var noType = await action.RunAsync(new Dictionary<string, string>(), Trigger(), Ct);
        var badStatus = await action.RunAsync(
            new Dictionary<string, string> { ["ContentType"] = "task", ["Status"] = "Nope" }, Trigger(), Ct);

        noType.Succeeded.Should().BeFalse();
        badStatus.Succeeded.Should().BeFalse();
        await creator.DidNotReceiveWithAnyArgs().CheckAsync(default!, default, default!, default, default);
    }

    [Fact]
    public async Task A_rerun_with_the_same_idempotency_key_returns_the_entry_it_already_made()
    {
        var (action, creator, session) = Build([]);
        var parameters = new Dictionary<string, string>
        {
            ["ContentType"] = "task",
            ["IdempotencyKey"] = "run-1:2",
        };

        await action.RunAsync(parameters, Trigger(), Ct);
        var staged = creator.ReceivedCalls()
            .Where(c => c.GetMethodInfo().Name == nameof(IContentCreator.StageAsync))
            .Select(c => (ContentCreateRequest)c.GetArguments()[0]!)
            .ToList();
        staged.Should().HaveCount(1);
        var id = staged[0].Id;
        id.Should().NotBeNull();

        session.LoadAsync<Content>(id!.Value, Arg.Any<CancellationToken>())
            .Returns(new Content { Id = id.Value, ContentType = "task" });
        var rerun = await action.RunAsync(parameters, Trigger(), Ct);

        rerun.Succeeded.Should().BeTrue(rerun.Error);
        rerun.Outputs["Id"].Should().Be(id.Value.ToString());
        creator.ReceivedCalls()
            .Count(c => c.GetMethodInfo().Name == nameof(IContentCreator.StageAsync))
            .Should().Be(1);
    }

    private static ContentUniquenessException Refused() => new("task", "OneTaskPerOrder", whenState: null);

    private static Dictionary<string, string> Parameters(string? skipIfExists = null)
    {
        var parameters = new Dictionary<string, string> { ["ContentType"] = "task", ["Data.Title"] = "Review order 7" };
        if (skipIfExists is not null) parameters[CreateEntryAction.SkipIfExistsParameter] = skipIfExists;
        return parameters;
    }

    [Fact]
    public async Task An_entry_a_uniqueness_rule_refuses_fails_the_step_for_good_with_the_rules_words()
    {
        var (action, _, session) = Build([], stageThrows: Refused());

        var result = await action.RunAsync(Parameters(), Trigger(), Ct);

        result.Succeeded.Should().BeFalse();
        result.Retryable.Should().BeFalse("the same values are refused the same way on a retry");
        result.Error.Should().Contain("The task entry was refused")
            .And.Contain("OneTaskPerOrder").And.Contain("'task'").And.Contain("another entry already holds this one");
        await session.DidNotReceiveWithAnyArgs().SaveChangesAsync(default);
    }

    [Fact]
    public async Task SkipIfExists_counts_a_uniqueness_refusal_as_done_and_writes_nothing()
    {
        var (action, _, session) = Build([], stageThrows: Refused());

        var result = await action.RunAsync(Parameters("true"), Trigger(), Ct);

        result.Succeeded.Should().BeTrue(result.Error);
        result.Outputs.Should().Contain("skipped", "true").And.NotContainKey("Id", "the refusal does not say which entry holds the values");
        await session.DidNotReceiveWithAnyArgs().SaveChangesAsync(default);
    }

    [Fact]
    public async Task SkipIfExists_set_to_false_is_the_default()
    {
        var (action, _, _) = Build([], stageThrows: Refused());

        var result = await action.RunAsync(Parameters("false"), Trigger(), Ct);

        result.Succeeded.Should().BeFalse();
        result.Retryable.Should().BeFalse();
    }

    [Fact]
    public async Task SkipIfExists_does_not_swallow_another_refusal()
    {
        var (action, creator, session) = Build(["Title is required."], stageThrows: Refused());

        var result = await action.RunAsync(Parameters("true"), Trigger(), Ct);

        result.Succeeded.Should().BeFalse();
        result.Retryable.Should().BeFalse();
        result.Error.Should().Contain("Title is required.");
        await creator.DidNotReceiveWithAnyArgs().StageAsync(default!, default, default, default);
        await session.DidNotReceiveWithAnyArgs().SaveChangesAsync(default);
    }

    public static TheoryData<Exception> OtherStageFailures => new()
    {
        new InvalidOperationException("the write failed"),
    };

    [Theory]
    [MemberData(nameof(OtherStageFailures))]
    public async Task SkipIfExists_does_not_turn_any_other_failure_of_the_write_into_a_skip(Exception failure)
    {
        // The checks pass and the write itself throws something that is not a uniqueness refusal.
        var (action, _, session) = Build([], stageThrows: failure);

        var act = async () => await action.RunAsync(Parameters("true"), Trigger(), Ct);

        (await act.Should().ThrowAsync<Exception>()).Which.Should().BeSameAs(failure);
        await session.DidNotReceiveWithAnyArgs().SaveChangesAsync(default);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("true")]
    public async Task A_create_refusal_of_the_numbering_fails_the_step_for_good_with_its_words_and_is_not_a_skip(string? skipIfExists)
    {
        var (action, _, session) = Build([], stageThrows: new ContentCreateRefusedException("That number is already issued."));

        var result = await action.RunAsync(Parameters(skipIfExists), Trigger(), Ct);

        result.Succeeded.Should().BeFalse();
        result.Retryable.Should().BeFalse("the same number is refused the same way on a retry");
        result.Error.Should().Be("The task entry was refused: That number is already issued.");
        await session.DidNotReceiveWithAnyArgs().SaveChangesAsync(default);
    }

    [Fact]
    public async Task A_write_another_write_of_the_values_has_not_finished_is_still_thrown_so_the_step_is_retried()
    {
        var (action, _, _) = Build([], stageThrows: ContentUniquenessException.InProgress("task", "OneTaskPerOrder", null));

        var act = async () => await action.RunAsync(Parameters("true"), Trigger(), Ct);

        (await act.Should().ThrowAsync<ContentUniquenessException>()).Which.IsInProgress.Should().BeTrue();
    }

    [Theory]
    [InlineData("yes")]
    [InlineData("1")]
    public async Task SkipIfExists_that_is_not_true_or_false_fails_the_step_before_anything_is_checked(string value)
    {
        var (action, creator, _) = Build([]);

        var result = await action.RunAsync(Parameters(value), Trigger(), Ct);

        result.Succeeded.Should().BeFalse();
        result.Retryable.Should().BeFalse();
        result.Error.Should().Contain("SkipIfExists must be true or false");
        await creator.DidNotReceiveWithAnyArgs().CheckAsync(default!, default, default!, default, default);
    }

    [Theory]
    [InlineData("true", true)]
    [InlineData("False", true)]
    [InlineData("{{data.Skip}}", true)]
    [InlineData(null, true)]
    [InlineData("  {{data.Skip}} ", true)]
    [InlineData("yes {{data.Skip}}", false)]
    [InlineData("{{data.Skip}} yes", false)]
    [InlineData("{{a}}{{b}}", false)]
    [InlineData("yes", false)]
    public void A_saved_SkipIfExists_is_true_false_or_a_placeholder(string? value, bool allowed) =>
        CreateEntryAction.IsSkipIfExistsValue(value).Should().Be(allowed);
}
