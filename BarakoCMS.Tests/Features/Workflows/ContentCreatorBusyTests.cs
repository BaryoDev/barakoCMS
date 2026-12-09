using barakoCMS.Core.Interfaces;
using barakoCMS.Events;
using barakoCMS.Infrastructure.Services;
using barakoCMS.Models;
using FluentAssertions;
using Marten;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using static BarakoCMS.Tests.Rules.RuleKit;

namespace BarakoCMS.Tests.Features.Workflows;

/// <summary>
/// The create checks mark a request busy only when a field change running on the type is the one
/// reason it is refused, and the writer refuses a write to a busy type with the same exception.
/// </summary>
[Collection("Integration1")]
public class ContentCreatorBusyTests(IntegrationTestFixture fixture)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData(false, "Writes to it resume when the change completes.")]
    [InlineData(true, "Try again when it completes.")]
    public async Task A_change_running_that_is_the_only_refusal_marks_the_request_busy(bool accountOwned, string words)
    {
        var type = await StoreBusyTypeAsync(accountOwned);

        var (errors, request) = await CheckAsync(type, new() { ["Title"] = "T" });

        request.Busy.Should().BeTrue();
        errors.Should().ContainSingle().Which.Should().Contain("field change running").And.EndWith(words);
    }

    [Fact]
    public async Task Invalid_data_is_not_busy_even_with_a_change_running()
    {
        var type = await StoreBusyTypeAsync(accountOwned: true, titleRequired: true);

        var (errors, request) = await CheckAsync(type, new());

        errors.Should().NotBeEmpty();
        request.Busy.Should().BeFalse("the fields are refused whether or not the change has finished");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_type_that_also_needs_a_branch_is_not_busy_since_a_retry_meets_the_same_refusal(bool accountOwned)
    {
        var type = await StoreBusyTypeAsync(accountOwned, branchScoped: true);

        var (errors, request) = await CheckAsync(type, new() { ["Title"] = "T" });

        errors.Should().Contain("A branch is required.");
        request.Busy.Should().BeFalse();
    }

    [Fact]
    public async Task A_caller_who_may_not_create_is_not_busy_even_with_a_change_running()
    {
        var type = await StoreBusyTypeAsync(accountOwned: false);

        var (errors, request) = await CheckAsync(type, new() { ["Title"] = "T" }, permitted: (_, _) => Task.FromResult(false));

        errors.Should().Equal("Forbidden.");
        request.Forbidden.Should().BeTrue();
        request.Busy.Should().BeFalse();
    }

    [Fact]
    public async Task A_rule_refusal_is_not_busy_even_with_a_change_running()
    {
        var rule = Rule("title", Cond("Title", "notEmpty"));
        rule.Message = "Title is required.";
        var type = await StoreBusyTypeAsync(accountOwned: false, rule: rule);

        var (errors, request) = await CheckAsync(type, new() { ["Title"] = "" });

        errors.Should().Equal("Title is required.");
        request.RuleFailure.Should().NotBeNull();
        request.Busy.Should().BeFalse();
    }

    [Fact]
    public async Task The_writer_refuses_a_write_to_a_busy_type_with_the_busy_exception()
    {
        var type = await StoreBusyTypeAsync(accountOwned: false);
        using var scope = fixture.Services.CreateScope();

        var act = async () => await scope.ServiceProvider.GetRequiredService<IContentWriter>().CreateAsync(
            new ContentCreated(
                Guid.NewGuid(), type, new Dictionary<string, object> { ["Title"] = "T" },
                ContentStatus.Draft, Guid.NewGuid(), null, SensitivityLevel.Public, DateTime.UtcNow),
            Ct);

        (await act.Should().ThrowAsync<ContentTypeBusyException>()).Which.Message.Should().Contain("field change running");
    }

    private async Task<(IReadOnlyList<string> Errors, ContentCreateRequest Request)> CheckAsync(
        string type, Dictionary<string, object> data,
        Func<ContentCreateRequest, CancellationToken, Task<bool>>? permitted = null)
    {
        using var scope = fixture.Services.CreateScope();
        var request = new ContentCreateRequest { ContentType = type, Data = data, Permitted = permitted };
        var errors = await scope.ServiceProvider.GetRequiredService<IContentCreator>()
            .CheckAsync(request, Guid.Empty, new DefaultHttpContext(), batch: null, Ct);
        return (errors, request);
    }

    /// <summary>A type with a field change running on it, stored for the tenant or for its account.</summary>
    private async Task<string> StoreBusyTypeAsync(
        bool accountOwned, bool branchScoped = false, bool titleRequired = false, RuleDefinition? rule = null)
    {
        var name = "busy-" + Guid.NewGuid().ToString("n")[..10];
        var definition = new ContentTypeDefinition
        {
            Id = Guid.NewGuid(), Name = name, DisplayName = name, BranchScoped = branchScoped,
            Fields = [new FieldDefinition { Name = "Title", DisplayName = "Title", Type = "string", IsRequired = titleRequired }],
            Rules = rule is null ? [] : [rule],
        };

        using var scope = fixture.Services.CreateScope();
        var session = scope.ServiceProvider.GetRequiredService<IDocumentSession>();
        if (accountOwned)
        {
            session.Store(new AccountContentType
            {
                Id = Guid.NewGuid(),
                AccountId = await AccountContentTypes.AccountOfAsync(session, AccountContentTypes.TenantSlugOf(session), Ct),
                Name = name,
                Definition = definition,
            });
        }
        else
        {
            session.Store(definition);
        }

        session.Store(new FieldChange
        {
            Id = Guid.NewGuid(), ContentType = name, Field = "Title", Kind = FieldChangeKind.Rename,
            NewName = "Heading", State = FieldChangeState.Running, Total = 5,
            StartedAt = DateTimeOffset.UtcNow, UpdatedAt = DateTimeOffset.UtcNow,
        });
        await session.SaveChangesAsync(Ct);
        return name;
    }
}
