using System.Security.Claims;
using barakoCMS.Core.Interfaces;
using barakoCMS.Features.Workflows;
using barakoCMS.Infrastructure.Services;
using barakoCMS.Models;
using FluentAssertions;
using Marten;
using Microsoft.Extensions.DependencyInjection;
using Xunit;
using static BarakoCMS.Tests.Features.Connectors.GrantKit;

namespace BarakoCMS.Tests.Features.Connectors;

/// <summary>
/// A Request step sends what its connector was granted as the system, so a workflow that runs one is
/// saved only by someone who may read each granted field the request names (#1423).
/// </summary>
[Collection("Integration2")]
public class ConnectorGrantWorkflowSaveTests(IntegrationTestFixture fixture)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static WorkflowDefinition Workflow(string trigger, string request) => new()
    {
        Name = "Sends " + request, TriggerContentType = trigger, TriggerEvent = "Created",
        Actions = [new WorkflowAction { Type = "Request", Parameters = new() { ["Request"] = request } }],
    };

    private async Task<List<string>> MissingAsync(Guid saver, WorkflowDefinition workflow)
    {
        using var scope = fixture.Services.CreateScope();
        var sp = scope.ServiceProvider;
        var principal = new ClaimsPrincipal(new ClaimsIdentity([new Claim("UserId", saver.ToString())], "test"));
        return await WorkflowSaveRights.MissingAsync(
            sp.GetRequiredService<IDocumentSession>(), sp.GetRequiredService<IPermissionResolver>(),
            sp.GetRequiredService<IWorkflowPluginRegistry>(), principal, workflow, Ct,
            sp.GetRequiredService<ISensitivityService>());
    }

    private async Task<(RequestKit.Subject Subject, string Slug)> PlainAsync(string body, string[] granted)
    {
        var subject = await GrantKit.SeedAsync(fixture, granted);
        var definition = Definition(subject, body);
        await StoreAsync(fixture, definition);
        return (subject, definition.Slug);
    }

    private async Task<(GrantKit.LineSeed Seed, string Slug)> QueryAsync(
        Func<string, string, string[]> grants, string[] fields)
    {
        var seed = await GrantKit.SeedLinesAsync(fixture, grants);
        var query = new QueryDefinition
        {
            Id = Guid.NewGuid(), Slug = Name("wsq"), Name = "Workflow query", ContentType = seed.Lines, Fields = [.. fields],
        };
        var definition = RequestKit.Definition(seed.Subject, "{{query.rows}}");
        definition.QuerySlug = query.Slug;
        await StoreAsync(fixture, query, definition);
        return (seed, definition.Slug);
    }

    [Fact]
    public async Task A_saver_who_may_not_read_a_granted_field_a_template_names_is_refused_by_name()
    {
        var (subject, slug) = await PlainAsync("{\"v\":\"{{Ssn}}\"}", ["Ssn"]);
        var (saver, _) = await UserAsync(fixture, [], subject.Type);

        var missing = await MissingAsync(saver, Workflow(subject.Type, slug));

        missing.Should().ContainSingle().Which.Should().Contain(subject.Type + ".Ssn").And.NotContain(SsnValue);
    }

    [Fact]
    public async Task A_saver_is_still_asked_about_a_granted_field_of_a_deleted_connector()
    {
        var (subject, slug) = await PlainAsync("{\"v\":\"{{Ssn}}\"}", ["Ssn"]);
        var (saver, _) = await UserAsync(fixture, [], subject.Type);
        await RequestKit.MarkDeletedAsync(fixture, subject);

        var missing = await MissingAsync(saver, Workflow(subject.Type, slug));

        missing.Should().ContainSingle("a restore brings the grant back, so a workflow saved meanwhile is judged against it")
            .Which.Should().Contain(subject.Type + ".Ssn").And.Contain("the deleted connector '");
    }

    [Fact]
    public async Task A_saver_is_still_asked_about_a_granted_field_of_a_deleted_request()
    {
        var subject = await GrantKit.SeedAsync(fixture, ["Ssn"]);
        var definition = Definition(subject, "{\"v\":\"{{Ssn}}\"}");
        await StoreAsync(fixture, definition);
        var (saver, _) = await UserAsync(fixture, [], subject.Type);
        await RequestKit.MarkRequestDeletedAsync(fixture, definition);

        var missing = await MissingAsync(saver, Workflow(subject.Type, definition.Slug));

        missing.Should().ContainSingle("a restore brings the request back under this workflow, so it is judged now")
            .Which.Should().Contain(subject.Type + ".Ssn").And.Contain("the deleted request '");
    }

    [Fact]
    public async Task A_live_request_is_not_called_deleted_in_the_refusal()
    {
        var (subject, slug) = await PlainAsync("{\"v\":\"{{Ssn}}\"}", ["Ssn"]);
        var (saver, _) = await UserAsync(fixture, [], subject.Type);

        var missing = await MissingAsync(saver, Workflow(subject.Type, slug));

        missing.Should().ContainSingle().Which.Should().Contain("the request '").And.NotContain("deleted request");
    }

    [Fact]
    public async Task A_live_connector_is_not_called_deleted_in_the_refusal()
    {
        var (subject, slug) = await PlainAsync("{\"v\":\"{{Ssn}}\"}", ["Ssn"]);
        var (saver, _) = await UserAsync(fixture, [], subject.Type);

        var missing = await MissingAsync(saver, Workflow(subject.Type, slug));

        missing.Should().ContainSingle().Which.Should().Contain("the connector '").And.NotContain("deleted");
    }

    [Fact]
    public async Task A_templated_slug_is_still_asked_about_the_granted_fields_of_a_deleted_connector()
    {
        var (subject, _) = await PlainAsync("{\"v\":\"{{Ssn}}\"}", ["Ssn"]);
        var (saver, _) = await UserAsync(fixture, [], subject.Type);
        await RequestKit.MarkDeletedAsync(fixture, subject);

        var missing = await MissingAsync(saver, Workflow(subject.Type, "{{data.Which}}"));

        missing.Should().Contain(m => m.Contains(subject.Type + ".Ssn") && m.Contains("the deleted connector '"));
    }

    [Fact]
    public async Task A_saver_who_may_read_the_granted_field_is_not_refused()
    {
        var (subject, slug) = await PlainAsync("{\"v\":\"{{Ssn}}\"}", ["Ssn"]);
        var (saver, _) = await UserAsync(fixture, [SystemCapabilities.ViewSensitive], subject.Type);

        (await MissingAsync(saver, Workflow(subject.Type, slug))).Should().BeEmpty();
    }

    [Fact]
    public async Task A_saver_is_not_asked_about_a_field_the_connector_is_not_granted()
    {
        var (subject, slug) = await PlainAsync("{\"v\":\"{{Title}}\"}", ["Ssn"]);
        var (saver, _) = await UserAsync(fixture, [], subject.Type);

        (await MissingAsync(saver, Workflow(subject.Type, slug))).Should().BeEmpty();
    }

    [Fact]
    public async Task A_saver_who_may_not_read_a_granted_field_in_a_header_or_the_path_is_refused()
    {
        var subject = await GrantKit.SeedAsync(fixture, ["Ssn"]);
        var definition = Definition(subject, "{}", "/people/{{Ssn}}", new() { ["X-Ref"] = "{{Ssn}}" });
        await StoreAsync(fixture, definition);
        var (saver, _) = await UserAsync(fixture, [], subject.Type);

        var missing = await MissingAsync(saver, Workflow(subject.Type, definition.Slug));

        missing.Should().ContainSingle().Which.Should().Contain(subject.Type + ".Ssn");
    }

    [Fact]
    public async Task A_saver_who_may_not_read_a_granted_field_a_query_row_projects_is_refused_by_name()
    {
        var (seed, slug) = await QueryAsync((lines, _) => [lines + ".Note"], ["Qty", "Note"]);
        var (saver, _) = await UserAsync(fixture, [], seed.Lines);

        var missing = await MissingAsync(saver, Workflow(seed.Lines, slug));

        missing.Should().ContainSingle().Which.Should().Contain("Note").And.NotContain(NoteValue);
    }

    [Fact]
    public async Task A_saver_who_may_read_the_field_a_query_row_projects_is_not_refused()
    {
        var (seed, slug) = await QueryAsync((lines, _) => [lines + ".Note"], ["Qty", "Note"]);
        var (saver, _) = await UserAsync(fixture, [SystemCapabilities.ViewSensitive], seed.Lines);

        (await MissingAsync(saver, Workflow(seed.Lines, slug))).Should().BeEmpty();
    }

    [Fact]
    public async Task A_saver_who_may_not_read_a_followed_reference_field_is_refused_by_name()
    {
        var (seed, slug) = await QueryAsync((_, products) => [products + ".Cost"], ["Qty", "Product.Cost"]);
        var (saver, _) = await UserAsync(fixture, [], seed.Lines, seed.Products);

        var missing = await MissingAsync(saver, Workflow(seed.Lines, slug));

        missing.Should().ContainSingle().Which.Should().Contain("Cost").And.NotContain(CostValue);
    }

    [Fact]
    public async Task A_saver_who_may_read_the_followed_reference_field_is_not_refused()
    {
        var (seed, slug) = await QueryAsync((_, products) => [products + ".Cost"], ["Qty", "Product.Cost"]);
        var (saver, _) = await UserAsync(fixture, [SystemCapabilities.ViewSensitive], seed.Lines, seed.Products);

        (await MissingAsync(saver, Workflow(seed.Lines, slug))).Should().BeEmpty();
    }

    [Fact]
    public async Task A_query_the_request_names_that_does_not_exist_refuses_the_save()
    {
        var seed = await GrantKit.SeedLinesAsync(fixture, (lines, _) => [lines + ".Note"]);
        var definition = RequestKit.Definition(seed.Subject, "{{query.rows}}");
        definition.QuerySlug = Name("missing");
        await StoreAsync(fixture, definition);
        var (saver, _) = await UserAsync(fixture, [SystemCapabilities.ViewSensitive], seed.Lines);

        var missing = await MissingAsync(saver, Workflow(seed.Lines, definition.Slug));

        missing.Should().ContainSingle().Which.Should().Contain("could not be found");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_request_that_sends_the_rows_of_a_query_with_a_without_clause_is_refused_at_save(bool granted)
    {
        var seed = await GrantKit.SeedLinesAsync(fixture, (lines, _) => granted ? [lines + ".Note"] : []);
        var query = new QueryDefinition
        {
            Id = Guid.NewGuid(), Slug = Name("wsw"), Name = "Without", ContentType = seed.Lines, Fields = ["Qty"],
            Without = new QueryWithout { ContentType = seed.Products, Field = "Name" },
        };
        var definition = RequestKit.Definition(seed.Subject, "{{query.rows}}");
        definition.QuerySlug = query.Slug;
        await StoreAsync(fixture, query, definition);
        var (saver, _) = await UserAsync(fixture, [SystemCapabilities.ViewSensitive], seed.Lines, seed.Products);

        var missing = await MissingAsync(saver, Workflow(seed.Lines, definition.Slug));

        missing.Should().NotBeEmpty();
        missing.Should().Contain(m => m.Contains(query.Slug) && m.Contains("without clause"));
    }

    [Fact]
    public async Task A_request_whose_connector_has_no_grants_adds_no_requirement_for_query_rows()
    {
        var (seed, slug) = await QueryAsync((_, _) => [], ["Qty"]);
        var (saver, _) = await UserAsync(fixture, [], seed.Lines);

        (await MissingAsync(saver, Workflow(seed.Lines, slug))).Should().BeEmpty();
    }

    [Fact]
    public async Task A_templated_slug_asks_the_saver_for_every_granted_field_of_every_connector_and_names_the_field()
    {
        var (subject, _) = await PlainAsync("{\"v\":\"{{Ssn}}\"}", ["Ssn"]);
        var (saver, _) = await UserAsync(fixture, [], subject.Type);

        var missing = await MissingAsync(saver, Workflow(subject.Type, "{{data.Which}}"));

        missing.Should().Contain(m => m.Contains(subject.Type + ".Ssn")).Which.Should().NotContain(SsnValue);
    }

    [Fact]
    public async Task A_templated_slug_runs_the_query_row_check_of_each_granted_request_and_names_the_field()
    {
        var (seed, _) = await QueryAsync((lines, _) => [lines + ".Note"], ["Qty", "Note"]);
        var (saver, _) = await UserAsync(fixture, [], seed.Lines);

        var missing = await MissingAsync(saver, Workflow(seed.Lines, "{{data.Which}}"));

        missing.Should().Contain(m => m.Contains("Note")).Which.Should().NotContain(NoteValue);
    }

    [Fact]
    public async Task A_templated_slug_is_not_refused_for_a_saver_who_may_read_every_granted_field()
    {
        var (subject, _) = await PlainAsync("{\"v\":\"{{Ssn}}\"}", ["Ssn"]);
        await ClearOtherGrantsAsync(subject.Type);
        var (saver, _) = await UserAsync(fixture, [SystemCapabilities.ViewSensitive], subject.Type);

        (await MissingAsync(saver, Workflow(subject.Type, "{{data.Which}}"))).Should().BeEmpty();
    }

    [Fact]
    public async Task A_templated_slug_asks_nothing_for_a_granted_connector_that_no_request_uses()
    {
        var subject = await GrantKit.SeedAsync(fixture, ["Ssn"]);
        var (saver, _) = await UserAsync(fixture, [], subject.Type);

        var missing = await MissingAsync(saver, Workflow(subject.Type, "{{data.Which}}"));

        missing.Should().NotContain(m => m.Contains(subject.Type + ".Ssn"));
    }

    [Fact]
    public async Task A_templated_slug_adds_no_requirement_when_no_connector_has_grants()
    {
        var subject = await GrantKit.SeedAsync(fixture, []);
        await ClearOtherGrantsAsync(subject.Type);
        var (saver, _) = await UserAsync(fixture, [], subject.Type);

        (await MissingAsync(saver, Workflow(subject.Type, "{{data.Which}}"))).Should().BeEmpty();
    }

    /// <summary>Takes the grants off every connector in the default tenant, which holds those of earlier tests.</summary>
    private async Task ClearOtherGrantsAsync(string keep)
    {
        using var scope = fixture.Services.CreateScope();
        var session = scope.ServiceProvider.GetRequiredService<IDocumentSession>();
        foreach (var connector in (await session.Query<Connector>().ToListAsync(Ct)).Where(c => c.AllowedFields is { Count: > 0 }))
        {
            if (connector.AllowedFields!.All(e => e.StartsWith(keep + ".", StringComparison.OrdinalIgnoreCase))) continue;
            connector.AllowedFields = null;
            session.Store(connector);
        }

        await session.SaveChangesAsync(Ct);
    }
}
