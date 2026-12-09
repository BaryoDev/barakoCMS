using System.Security.Claims;
using barakoCMS.Infrastructure.Services;
using barakoCMS.Models;
using FluentAssertions;
using Marten;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Xunit;
using static BarakoCMS.Tests.Rules.RuleKit;

namespace BarakoCMS.Tests.Features.ContentApi;

/// <summary>
/// The seam a module uses to create content from its own route. It must refuse what
/// <c>POST /api/contents</c> refuses, in the same way, and each step is pinned by a test that fails
/// when the step is taken out.
/// </summary>
[Collection("Integration2")]
public class AuthorizedContentCreateTests(IntegrationTestFixture fixture)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>Stands in front of the real creator to count calls and to change what a check or a stage does.</summary>
    private sealed class SpyCreator(IContentCreator inner) : IContentCreator
    {
        public int CheckCalls { get; private set; }
        public IServiceProvider Services { get; init; } = null!;
        public Action<ContentCreateRequest>? AfterCheck { get; init; }
        public Exception? ThrowOnCheck { get; init; }
        public Func<IServiceProvider, Task>? AfterStage { get; init; }

        public async Task<IReadOnlyList<string>> CheckAsync(
            ContentCreateRequest request, Guid userId, HttpContext httpContext, ContentCreateBatch? batch, CancellationToken ct)
        {
            CheckCalls++;
            if (ThrowOnCheck is not null)
                throw ThrowOnCheck;
            var errors = await inner.CheckAsync(request, userId, httpContext, batch, ct);
            AfterCheck?.Invoke(request);
            return errors;
        }

        public async Task<Content> StageAsync(ContentCreateRequest request, Guid userId, ContentCreateBatch? batch, CancellationToken ct)
        {
            var entry = await inner.StageAsync(request, userId, batch, ct);
            if (AfterStage is not null)
                await AfterStage(Services);
            return entry;
        }
    }

    private async Task<string> StoreTypeAsync(
        RuleDefinition? rule = null, LinesDefinition? lines = null, bool hiddenPin = false, bool titleRequired = true)
    {
        var type = $"acc{Guid.NewGuid():N}"[..16];
        var fields = new List<FieldDefinition>
        {
            new() { Name = "Title", DisplayName = "Title", Type = "string", IsRequired = titleRequired },
            new() { Name = "Branch", DisplayName = "Branch", Type = "string" },
            new() { Name = "Total", DisplayName = "Total", Type = "decimal" },
        };
        if (hiddenPin)
            fields.Add(new FieldDefinition { Name = "Pin", DisplayName = "Pin", Type = "string", Sensitivity = SensitivityLevel.Hidden });

        using var scope = fixture.Services.CreateScope();
        var session = scope.ServiceProvider.GetRequiredService<IDocumentSession>();
        session.Store(new ContentTypeDefinition
        {
            Id = Guid.NewGuid(),
            Name = type,
            DisplayName = type,
            Fields = fields,
            Rules = rule is null ? [] : [rule],
            Lines = lines,
        });
        await session.SaveChangesAsync(Ct);
        return type;
    }

    /// <summary>A stored user whose one role holds the given create rule on the type, or no permission at all.</summary>
    private async Task<Guid> UserAsync(string type, PermissionRule? create)
    {
        var role = new Role
        {
            Id = Guid.NewGuid(),
            Name = $"Creator {Guid.NewGuid():N}",
            Permissions = create is null
                ? []
                : [new ContentTypePermission { ContentTypeSlug = type, Read = new PermissionRule { Enabled = true }, Create = create }],
        };
        var userId = Guid.NewGuid();
        using var scope = fixture.Services.CreateScope();
        var session = scope.ServiceProvider.GetRequiredService<IDocumentSession>();
        session.Store(role);
        session.Store(new User { Id = userId, Username = $"acc-{userId:n}", Email = $"acc-{userId:n}@example.com", RoleIds = [role.Id] });
        await session.SaveChangesAsync(Ct);
        return userId;
    }

    private static PermissionRule Anyone() => new() { Enabled = true };

    private static PermissionRule BranchA() => new()
    {
        Enabled = true,
        Conditions = new Dictionary<string, object> { ["Branch"] = new Dictionary<string, object> { ["_eq"] = "A" } },
    };

    private async Task<(AuthorizedCreateResult Result, int Stored, SpyCreator Spy)> CreateAsync(
        Guid? userId, string type, Dictionary<string, object> data,
        Func<IContentCreator, IServiceProvider, SpyCreator>? spy = null,
        ContentStatus status = ContentStatus.Draft, SensitivityLevel sensitivity = SensitivityLevel.Public)
    {
        using var scope = fixture.Services.CreateScope();
        var services = scope.ServiceProvider;
        var http = new DefaultHttpContext
        {
            RequestServices = services,
            User = new ClaimsPrincipal(new ClaimsIdentity(
                userId is { } id ? [new Claim("UserId", id.ToString())] : [], "test")),
        };
        var real = services.GetRequiredService<IContentCreator>();
        var creator = spy?.Invoke(real, services) ?? new SpyCreator(real) { Services = services };

        // No save here: the seam commits, so what is stored is what the seam stored.
        var result = await creator.CreateAuthorizedAsync(
            services.GetRequiredService<IPermissionResolver>(), type, data, http, Ct, status, sensitivity);

        using var read = fixture.Services.CreateScope();
        var stored = await read.ServiceProvider.GetRequiredService<IQuerySession>()
            .Query<Content>().CountAsync(c => c.ContentType == type, Ct);
        return (result, stored, (SpyCreator)creator);
    }

    [Fact]
    public async Task A_caller_who_may_create_gets_a_stored_entry_with_nothing_left_to_commit()
    {
        var type = await StoreTypeAsync();
        var userId = await UserAsync(type, Anyone());

        var (result, stored, _) = await CreateAsync(userId, type, new() { ["Title"] = "t" });

        result.Status.Should().Be(AuthorizedCreateStatus.Created);
        result.Entry.Should().NotBeNull();
        stored.Should().Be(1, "the seam committed it");
    }

    [Fact]
    public async Task A_caller_whose_role_may_not_create_the_type_is_refused_before_any_check_runs()
    {
        var type = await StoreTypeAsync();
        var userId = await UserAsync(type, create: null);

        var (result, stored, spy) = await CreateAsync(userId, type, new() { ["Title"] = "t" });

        result.Status.Should().Be(AuthorizedCreateStatus.Forbidden);
        result.Entry.Should().BeNull();
        stored.Should().Be(0);
        spy.CheckCalls.Should().Be(0, "the role check comes first, so no hook or rule ran for a caller who may not write");
    }

    [Fact]
    public async Task A_create_rule_that_refuses_the_built_entry_is_honoured_and_one_that_allows_it_stores_it()
    {
        var type = await StoreTypeAsync();
        var userId = await UserAsync(type, BranchA());

        var (outside, storedOutside, _) = await CreateAsync(userId, type, new() { ["Title"] = "b", ["Branch"] = "B" });
        var (inside, storedInside, _) = await CreateAsync(userId, type, new() { ["Title"] = "a", ["Branch"] = "A" });

        outside.Status.Should().Be(AuthorizedCreateStatus.Forbidden);
        storedOutside.Should().Be(0, "the refused create stored nothing");
        inside.Status.Should().Be(AuthorizedCreateStatus.Created);
        storedInside.Should().Be(1);
    }

    [Fact]
    public async Task The_create_rule_is_asked_again_of_the_entry_a_hook_leaves_behind()
    {
        var type = await StoreTypeAsync();
        var userId = await UserAsync(type, BranchA());

        // The entry is in branch A when the rule is first asked, and a hook moves it to B afterwards.
        var (result, stored, _) = await CreateAsync(userId, type, new() { ["Title"] = "t", ["Branch"] = "A" },
            (real, services) => new SpyCreator(real) { Services = services, AfterCheck = r => r.Data["Branch"] = "B" });

        result.Status.Should().Be(AuthorizedCreateStatus.Forbidden);
        stored.Should().Be(0);
    }

    [Fact]
    public async Task A_failing_save_rule_gives_a_caller_who_may_create_the_rule_message_as_RuleRefused()
    {
        var rule = Rule("title", Cond("Title", "notEmpty"));
        rule.Message = "Title is required.";
        var type = await StoreTypeAsync(rule, titleRequired: false);
        var userId = await UserAsync(type, Anyone());

        var (result, stored, _) = await CreateAsync(userId, type, new() { ["Title"] = "" });

        result.Status.Should().Be(AuthorizedCreateStatus.RuleRefused);
        result.Errors.Should().Equal("Title is required.");
        stored.Should().Be(0);
    }

    [Fact]
    public async Task A_caller_who_may_not_create_learns_nothing_of_a_failing_save_rule()
    {
        var rule = Rule("title", Cond("Title", "notEmpty"));
        rule.Message = "Title is required.";
        var type = await StoreTypeAsync(rule, titleRequired: false);
        var userId = await UserAsync(type, create: null);

        var (result, _, _) = await CreateAsync(userId, type, new() { ["Title"] = "" });

        result.Status.Should().Be(AuthorizedCreateStatus.Forbidden);
        result.Errors.Should().BeEmpty();
    }

    [Fact]
    public async Task A_caller_whose_create_rule_fails_for_the_entry_learns_nothing_of_a_failing_save_rule()
    {
        var rule = Rule("title", Cond("Title", "notEmpty"));
        rule.Message = "Title is required.";
        var type = await StoreTypeAsync(rule, titleRequired: false);
        var userId = await UserAsync(type, BranchA());

        // Branch B is outside the create rule and the empty title breaks the save rule.
        var (result, _, _) = await CreateAsync(userId, type, new() { ["Title"] = "", ["Branch"] = "B" });

        result.Status.Should().Be(AuthorizedCreateStatus.Forbidden);
        result.Errors.Should().BeEmpty();
    }

    [Fact]
    public async Task A_field_the_caller_may_not_write_is_dropped_before_the_entry_is_stored()
    {
        var type = await StoreTypeAsync(hiddenPin: true);
        var userId = await UserAsync(type, Anyone());

        var (result, _, _) = await CreateAsync(userId, type, new() { ["Title"] = "t", ["Pin"] = "1234" });

        result.Status.Should().Be(AuthorizedCreateStatus.Created);
        result.Entry!.Data.Keys.Should().Contain("Title").And.NotContain("Pin");
    }

    [Fact]
    public async Task A_type_name_that_matches_two_stored_types_is_Invalid_with_the_exception_message()
    {
        var type = await StoreTypeAsync();
        var userId = await UserAsync(type, Anyone());

        var (result, stored, _) = await CreateAsync(userId, type, new() { ["Title"] = "t" },
            (real, services) => new SpyCreator(real) { Services = services, ThrowOnCheck = new barakoCMS.Core.AmbiguousContentTypeException(type) });

        result.Status.Should().Be(AuthorizedCreateStatus.Invalid);
        result.Errors.Should().ContainSingle().Which.Should().Contain("more than one stored type");
        stored.Should().Be(0);
    }

    [Fact]
    public async Task A_bad_entry_is_Invalid_with_the_schema_errors()
    {
        var type = await StoreTypeAsync();
        var userId = await UserAsync(type, Anyone());

        var (result, stored, _) = await CreateAsync(userId, type, new() { ["Branch"] = "A" });

        result.Status.Should().Be(AuthorizedCreateStatus.Invalid);
        result.Errors.Should().NotBeEmpty();
        stored.Should().Be(0);
    }

    [Fact]
    public async Task A_header_whose_total_does_not_add_up_with_no_lines_is_Invalid_and_a_zero_total_is_stored()
    {
        var lineType = await StoreTypeAsync();
        var lines = new LinesDefinition { ContentType = lineType, ParentField = "Branch", TotalField = "Total", LineAmountField = "Total" };
        var header = await StoreTypeAsync(lines: lines);
        var userId = await UserAsync(header, Anyone());

        var (wrong, storedWrong, _) = await CreateAsync(userId, header, new() { ["Title"] = "t", ["Total"] = 999 });
        var (right, storedRight, _) = await CreateAsync(userId, header, new() { ["Title"] = "t", ["Total"] = 0 });

        wrong.Status.Should().Be(AuthorizedCreateStatus.Invalid);
        wrong.Errors.Should().ContainSingle().Which.Should().Contain("999");
        storedWrong.Should().Be(0);
        right.Status.Should().Be(AuthorizedCreateStatus.Created);
        storedRight.Should().Be(1);
    }

    [Fact]
    public async Task An_undefined_status_or_sensitivity_or_empty_data_is_Invalid_before_anything_else_runs()
    {
        var type = await StoreTypeAsync();
        var userId = await UserAsync(type, Anyone());

        var (status, _, statusSpy) = await CreateAsync(userId, type, new() { ["Title"] = "t" }, status: (ContentStatus)99);
        var (sensitivity, _, _) = await CreateAsync(userId, type, new() { ["Title"] = "t" }, sensitivity: (SensitivityLevel)99);
        var (empty, _, emptySpy) = await CreateAsync(userId, type, new());

        status.Status.Should().Be(AuthorizedCreateStatus.Invalid);
        status.Errors.Should().Equal("Status is not a valid value");
        sensitivity.Status.Should().Be(AuthorizedCreateStatus.Invalid);
        sensitivity.Errors.Should().Equal("Sensitivity is not a valid value");
        empty.Status.Should().Be(AuthorizedCreateStatus.Invalid);
        empty.Errors.Should().Equal("Data is required");
        (statusSpy.CheckCalls + emptySpy.CheckCalls).Should().Be(0);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public async Task A_null_or_blank_type_name_is_a_programming_error(string? type)
    {
        var act = () => CreateAsync(Guid.NewGuid(), type!, new() { ["Title"] = "t" });

        await act.Should().ThrowAsync<ArgumentException>();
    }

    [Fact]
    public async Task A_request_with_no_signed_in_caller_is_Unauthorized()
    {
        var type = await StoreTypeAsync();

        var (result, stored, _) = await CreateAsync(userId: null, type, new() { ["Title"] = "t" });

        result.Status.Should().Be(AuthorizedCreateStatus.Unauthorized);
        stored.Should().Be(0);
    }

    [Fact]
    public async Task A_client_number_taken_by_another_request_at_commit_is_a_Conflict_and_stores_nothing()
    {
        var type = await StoreTypeAsync();
        var userId = await UserAsync(type, Anyone());
        var taken = Guid.NewGuid();
        using (var scope = fixture.Services.CreateScope())
        {
            var session = scope.ServiceProvider.GetRequiredService<IDocumentSession>();
            session.Insert(new ExternalNumberUse { Id = taken, Series = "s", Number = 1 });
            await session.SaveChangesAsync(Ct);
        }

        // The ledger row the create would record is already there, as it is when two creates race.
        var (result, stored, _) = await CreateAsync(userId, type, new() { ["Title"] = "t" },
            (real, services) => new SpyCreator(real)
            {
                Services = services,
                AfterStage = sp =>
                {
                    sp.GetRequiredService<IDocumentSession>().Insert(new ExternalNumberUse { Id = taken, Series = "s", Number = 1 });
                    return Task.CompletedTask;
                },
            });

        result.Status.Should().Be(AuthorizedCreateStatus.Conflict);
        result.Errors.Should().Equal("That number is already issued.");
        stored.Should().Be(0);
    }
}
