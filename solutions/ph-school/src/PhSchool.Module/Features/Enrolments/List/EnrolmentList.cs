using System.Text.Json.Serialization;
using Marten;
using PhSchool.Module.ContentTypes;
using PhSchool.Module.Loading;
using PhSchool.Module.Mapping;
using PhSchool.Rules.Model;

namespace PhSchool.Module.Features.Enrolments.List;

/// <summary>Counts and sorts the enrolments of a year in the database, so that a page of a large school reads a page.</summary>
internal sealed class EnrolmentList(IQuerySession session)
{
    // Core leaves the state of an entry empty until its first step.
    private const string State = "coalesce(e.data ->> 'LifecycleState', 'Applied')";

    private string Table => $"{session.DocumentStore.Options.DatabaseSchemaName}.mt_doc_contents";

    // Written out, so nothing adds the tenant for us.
    private const string OfYear = "e.tenant_id = ? and e.data ->> 'ContentType' = ? and e.data -> 'Data' ->> 'SchoolYear' = ?";

    public async Task<IReadOnlyList<(EnrolmentStatus Status, Guid? Section, int Count)>> CountsAsync(Guid year, CancellationToken ct)
    {
        var sql = $"""
            select jsonb_build_object('Status', {State}, 'Section', e.data -> 'Data' ->> 'Section', 'Count', count(*))
            from {Table} e where {OfYear}
            group by {State}, e.data -> 'Data' ->> 'Section'
            """;
        var rows = await session.QueryAsync<CountRow>(sql, ct, session.TenantId, SchoolTypes.Enrolment, year.ToString());
        return [.. rows.Select(r => (StatusOf(r.Status), Guid.TryParse(r.Section, out var section) ? section : (Guid?)null, r.Count))];
    }

    /// <summary>One page, in the order of a class list.</summary>
    public async Task<IReadOnlyList<Guid>> PageAsync(Guid year, EnrolmentStatus? only, int skip, int take, CancellationToken ct)
    {
        var sql = $"""
            select jsonb_build_object('Id', e.id)
            from {Table} e left join {Table} d on d.tenant_id = e.tenant_id and d.id::text = e.data -> 'Data' ->> 'Learner'
            where {OfYear} and (? = '' or {State} = ?)
            order by {NameSql.Sorted}, e.id offset ? limit ?
            """;
        var status = only?.ToString() ?? string.Empty;
        var rows = await session.QueryAsync<IdRow>(sql, ct, session.TenantId, SchoolTypes.Enrolment, year.ToString(), status, status, skip, take);
        return [.. rows.Select(r => r.Id)];
    }

    private static EnrolmentStatus StatusOf(string state) =>
        Enum.TryParse<EnrolmentStatus>(state, out var status) ? status : throw new UnreadableRecordException($"An enrolment has the state '{state}', which is none of its steps.");

    private sealed class CountRow
    {
        [JsonPropertyName("Status")]
        public string Status { get; set; } = string.Empty;

        [JsonPropertyName("Section")]
        public string? Section { get; set; }

        [JsonPropertyName("Count")]
        public int Count { get; set; }
    }

    private sealed class IdRow
    {
        [JsonPropertyName("Id")]
        public Guid Id { get; set; }
    }
}
