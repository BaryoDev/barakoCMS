using barakoCMS.Infrastructure.Connectors;
using barakoCMS.Infrastructure.Services;
using barakoCMS.Models;
using Marten;

namespace barakoCMS.Features.Config.TestCases;

/// <summary>
/// What the cases of a document name that the tenant has: content types, workflows and requests, as
/// they stand once the sections before <c>tests</c> are staged, so a case may name a type or a
/// workflow the same document creates.
/// </summary>
internal sealed class TestCaseLookups
{
    private readonly IReadOnlyDictionary<string, ContentTypeDefinition> _types;
    private readonly IReadOnlySet<string> _workflows;
    private readonly IReadOnlySet<string> _requests;
    private readonly IReadOnlySet<string> _queries;

    public TestCaseLookups(
        IReadOnlyDictionary<string, ContentTypeDefinition> types, IReadOnlySet<string> workflows, IReadOnlySet<string> requests,
        IReadOnlySet<string>? queries = null)
    {
        _types = types;
        _workflows = workflows;
        _requests = requests;
        _queries = queries ?? new HashSet<string>();
    }

    public ContentTypeDefinition? Type(string name) => _types.GetValueOrDefault(name);

    public bool HasWorkflow(string name) => _workflows.Contains(name);

    public bool HasRequest(string slug) => _requests.Contains(slug);

    public bool HasQuery(string slug) => _queries.Contains(slug);

    /// <summary>Looks up every name in <paramref name="bodies"/> in the session's tenant, in four reads.</summary>
    public static async Task<TestCaseLookups> LoadAsync(IDocumentSession session, IEnumerable<TestCaseBody> bodies, CancellationToken ct)
    {
        var types = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var workflows = new HashSet<string>(StringComparer.Ordinal);
        var requests = new HashSet<string>(StringComparer.Ordinal);
        var queries = new HashSet<string>(StringComparer.Ordinal);
        foreach (var body in bodies)
        {
            Collect(body, types, workflows, requests);
            queries.UnionWith(Names(body.Expect?.Queries?.Select(q => q?.Query)));
        }

        var foundTypes = await AccountContentTypes.ResolveManyAsync(session, types, ct);
        var workflowNames = workflows.ToArray();
        var requestSlugs = requests.ToArray();
        var foundWorkflows = workflowNames.Length == 0
            ? []
            : await session.Query<WorkflowDefinition>().Where(w => workflowNames.Contains(w.Name)).Select(w => w.Name).ToListAsync(ct);
        var foundRequests = requestSlugs.Length == 0
            ? []
            : await session.Query<RequestDefinition>().Live().Where(r => requestSlugs.Contains(r.Slug)).Select(r => r.Slug).ToListAsync(ct);

        var querySlugs = queries.ToArray();
        var foundQueries = querySlugs.Length == 0
            ? []
            : await session.Query<QueryDefinition>().Where(q => q.DeletedAt == null && querySlugs.Contains(q.Slug)).Select(q => q.Slug).ToListAsync(ct);

        return new TestCaseLookups(
            foundTypes, foundWorkflows.ToHashSet(StringComparer.Ordinal), foundRequests.ToHashSet(StringComparer.Ordinal),
            foundQueries.ToHashSet(StringComparer.Ordinal));
    }

    private static void Collect(TestCaseBody body, HashSet<string> types, HashSet<string> workflows, HashSet<string> requests)
    {
        types.UnionWith(Names(body.Given?.Entries?.Select(e => e?.Type)));
        types.UnionWith(Names([body.When?.Type]));
        types.UnionWith(Names(body.Expect?.Created?.Select(c => c?.Type)));
        requests.UnionWith(Names(body.Given?.Responses?.Keys));
        requests.UnionWith(Names(body.Expect?.Requests?.Select(r => r?.Request)));
        workflows.UnionWith(Names(body.Expect?.Runs?.Select(r => r?.Workflow)));
    }

    private static IEnumerable<string> Names(IEnumerable<string?>? values) =>
        (values ?? []).Where(v => !string.IsNullOrWhiteSpace(v)).Select(v => v!);
}
