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

    /// <summary>The request's services, with the spy standing in as the request's own creator.</summary>
    private sealed class RequestScope(IServiceProvider inner, IContentCreator creator) : IServiceProvider
    {
        public object? GetService(Type serviceType) =>
            serviceType == typeof(IContentCreator) ? creator : inner.GetService(serviceType);
    }

    private static string NewTypeName() => $"acc{Guid.NewGuid():N}"[..16];

    private async Task<string> StoreTypeAsync(
        RuleDefinition? rule = null, LinesDefinition? lines = null, bool hiddenPin = false, bool titleRequired = true,
        string? name = null, string? parentOf = null)
    {
        var type = name ?? NewTypeName();
        var fields = new List<FieldDefinition>
        {
            new() { Name = "Title", DisplayName = "Title", Type = "string", IsRequired = titleRequired },
            new() { Name = "Branch", DisplayName = "Branch", Type = "string" },
            new() { Name = "Total", DisplayName = "Total", Type = "decimal" },
        };
        if (hiddenPin)
            fields.Add(new FieldDefinition { Name = "Pin", DisplayName = "Pin", Type = "string", Sensitivity = SensitivityLevel.Hidden });
        if (parentOf is not null)
            fields.Add(new FieldDefinition { Name = "Header", DisplayName = "Header", Type = "reference", ReferenceType = parentOf });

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
        ContentStatus status = ContentStatus.Draft, SensitivityLevel sensitivity = SensitivityLevel.Public,
        Func<IDocumentSession, Task>? then = null,
        Action<IDocumentSession>? before = null)
    {
        using var scope = fixture.Services.CreateScope();
        var services = scope.ServiceProvider;
        var real = services.GetRequiredService<IContentCreator>();
        var creator = spy?.Invoke(real, services) ?? new SpyCreator(real) { Services = services };
        var http = new DefaultHttpContext { RequestServices = new RequestScope(services, creator), User = Caller(userId) };

        // What the route staged in the request's session before calling the seam.
        before?.Invoke(services.GetRequiredService<IDocumentSession>());

        // No save here: the seam commits, so what is stored is what the seam stored.
        AuthorizedCreateResult result;
        try
        {
            result = await creator.CreateAuthorizedAsync(
                services.GetRequiredService<IPermissionResolver>(), type, data, http, Ct, status, sensitivity);
        }
        finally
        {
            // What the route would do next with the request's session, whatever the seam answered.
            if (then is not null)
                await then(services.GetRequiredService<IDocumentSession>());
        }

        return (result, await StoredAsync(type), (SpyCreator)creator);
    }

    private static ClaimsPrincipal Caller(Guid? userId) => new(new ClaimsIdentity(
        userId is { } id ? [new Claim("UserId", id.ToString())] : [], "test"));

    private async Task<int> StoredAsync(string type)
    {
        using var read = fixture.Services.CreateScope();
        return await read.ServiceProvider.GetRequiredService<IQuerySession>().Query<Content>().CountAsync(c => c.ContentType == type, Ct);
    }

    private static void NothingPending(IDocumentSession session)
    {
        session.PendingChanges.Operations().Should().BeEmpty();
        session.PendingChanges.Streams().Should().BeEmpty();
    }

    [Fact]
    public async Task A_caller_who_may_create_gets_a_stored_entry_with_nothing_left_to_commit()
    {
        var type = await StoreTypeAsync();
        var userId = await UserAsync(type, Anyone());

        var pendingBefore = -1;
        var (result, stored, _) = await CreateAsync(userId, type, new() { ["Title"] = "t" }, then: session =>
        {
            pendingBefore = session.PendingChanges.Operations().Count() + session.PendingChanges.Streams().Count();
            return Task.CompletedTask;
        });

        result.Status.Should().Be(AuthorizedCreateStatus.Created);
        result.Entry.Should().NotBeNull();
        stored.Should().Be(1, "the seam committed it");
        pendingBefore.Should().Be(0, "the commit left nothing in the request's session for the route to save");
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
    public async Task A_refusal_drops_what_the_route_staged_before_the_call_so_a_later_save_writes_nothing()
    {
        var type = await StoreTypeAsync();
        var userId = await UserAsync(type, create: null);
        var staged = $"staged-{Guid.NewGuid():N}";

        var (result, stored, _) = await CreateAsync(userId, type, new() { ["Title"] = "t" },
            before: session => session.Store(new Content { Id = Guid.NewGuid(), ContentType = staged }),
            then: async session =>
            {
                NothingPending(session);
                await session.SaveChangesAsync(Ct);
            });

        result.Status.Should().Be(AuthorizedCreateStatus.Forbidden);
        stored.Should().Be(0);
        (await StoredAsync(staged)).Should().Be(0, "a refused call is all or nothing, so the route's staged write goes with it");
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
        var header = NewTypeName();
        var lineType = await StoreTypeAsync(parentOf: header);
        var lines = new LinesDefinition { ContentType = lineType, ParentField = "Header", TotalField = "Total", LineAmountField = "Total" };
        await StoreTypeAsync(lines: lines, name: header);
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
    public async Task A_header_whose_line_type_does_not_point_back_at_it_is_Invalid_as_POST_api_contents_answers()
    {
        // The parent field is a plain string, which POST /api/contents refuses before writing anything.
        var lineType = await StoreTypeAsync();
        var lines = new LinesDefinition { ContentType = lineType, ParentField = "Branch", TotalField = "Total", LineAmountField = "Total" };
        var header = await StoreTypeAsync(lines: lines);
        var userId = await UserAsync(header, Anyone());

        var (result, stored, spy) = await CreateAsync(userId, header, new() { ["Title"] = "t", ["Total"] = 0 });

        result.Status.Should().Be(AuthorizedCreateStatus.Invalid);
        result.Errors.Should().ContainSingle().Which.Should().Contain("no longer point at it");
        stored.Should().Be(0);
        spy.CheckCalls.Should().Be(0, "POST /api/contents answers this before the header is checked");
    }

    [Fact]
    public async Task No_caller_is_Unauthorized_before_the_input_is_looked_at_and_bad_input_is_Invalid_before_the_role_is_asked()
    {
        var type = await StoreTypeAsync();
        var roleless = await UserAsync(type, create: null);

        var (anonymous, _, _) = await CreateAsync(userId: null, type, new());
        var (noRole, _, _) = await CreateAsync(roleless, type, new());

        anonymous.Status.Should().Be(AuthorizedCreateStatus.Unauthorized);
        noRole.Status.Should().Be(AuthorizedCreateStatus.Invalid);
        noRole.Errors.Should().Equal("Data is required");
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
            },
            then: async session =>
            {
                // A route that saves anyway must not retry the refused insert, its event or the ledger row.
                NothingPending(session);
                await session.SaveChangesAsync(Ct);
            });

        result.Status.Should().Be(AuthorizedCreateStatus.Conflict);
        result.Errors.Should().Equal("That number is already issued.");
        stored.Should().Be(0);
    }

    [Fact]
    public async Task A_duplicate_of_another_document_type_at_commit_is_not_a_Conflict_and_leaves_nothing_to_retry()
    {
        var type = await StoreTypeAsync();
        var userId = await UserAsync(type, Anyone());
        var taken = new Role { Id = Guid.NewGuid(), Name = $"Taken {Guid.NewGuid():N}" };
        using (var scope = fixture.Services.CreateScope())
        {
            var session = scope.ServiceProvider.GetRequiredService<IDocumentSession>();
            session.Insert(taken);
            await session.SaveChangesAsync(Ct);
        }

        IDocumentSession? requestSession = null;
        var act = () => CreateAsync(userId, type, new() { ["Title"] = "t" },
            (real, services) => new SpyCreator(real)
            {
                Services = services,
                AfterStage = sp =>
                {
                    sp.GetRequiredService<IDocumentSession>().Insert(new Role { Id = taken.Id, Name = $"Other {Guid.NewGuid():N}" });
                    return Task.CompletedTask;
                },
            },
            then: async session =>
            {
                requestSession = session;
                NothingPending(session);
                await session.SaveChangesAsync(Ct);
            });

        (await act.Should().ThrowAsync<JasperFx.DocumentAlreadyExistsException>()).Which.DocType.Should().Be(typeof(Role));
        requestSession.Should().NotBeNull("the route's save ran after the failure");
        (await StoredAsync(type)).Should().Be(0);
    }

    [Fact]
    public async Task A_creator_from_another_scope_than_the_request_throws_and_stores_nothing()
    {
        var type = await StoreTypeAsync();
        var userId = await UserAsync(type, Anyone());
        using var request = fixture.Services.CreateScope();
        using var other = fixture.Services.CreateScope();
        var http = new DefaultHttpContext { RequestServices = request.ServiceProvider, User = Caller(userId) };

        var act = () => other.ServiceProvider.GetRequiredService<IContentCreator>().CreateAuthorizedAsync(
            request.ServiceProvider.GetRequiredService<IPermissionResolver>(), type, new() { ["Title"] = "t" }, http, Ct);

        (await act.Should().ThrowAsync<InvalidOperationException>()).Which.Message.Should().Contain("request's own IContentCreator");
        (await StoredAsync(type)).Should().Be(0);
    }

    [Fact]
    public async Task A_call_outside_a_request_throws_with_a_message_that_says_so()
    {
        var type = await StoreTypeAsync();
        using var scope = fixture.Services.CreateScope();
        var creator = scope.ServiceProvider.GetRequiredService<IContentCreator>();
        var permissions = scope.ServiceProvider.GetRequiredService<IPermissionResolver>();

        var noContext = () => creator.CreateAuthorizedAsync(permissions, type, new() { ["Title"] = "t" }, null!, Ct);
        var noServices = () => creator.CreateAuthorizedAsync(
            permissions, type, new() { ["Title"] = "t" }, new DefaultHttpContext { User = Caller(Guid.NewGuid()) }, Ct);

        (await noContext.Should().ThrowAsync<InvalidOperationException>()).Which.Message.Should().Contain("inside a request");
        (await noServices.Should().ThrowAsync<InvalidOperationException>()).Which.Message.Should().Contain("inside a request");
    }
}
