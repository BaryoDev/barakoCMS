using System.Globalization;
using barakoCMS.Features.Public;
using barakoCMS.Features.Queries.Run;
using barakoCMS.Infrastructure.Services;
using barakoCMS.Models;
using Marten;

namespace barakoCMS.Infrastructure.Connectors;

/// <summary>
/// What a without clause was checked against: the other type, the reference field on it, and what
/// this reader may see of its entries, decided before any row is read.
/// </summary>
/// <param name="Schema">The other type, as the account defines it.</param>
/// <param name="Reference">The schema's own spelling of the reference field.</param>
/// <param name="ExactName">
/// Two stored types differ only by case, so the entries are matched on the schema's spelling and not
/// ignoring case, the way the queried type is.
/// </param>
/// <param name="Allowed">The fields of the other type this reader may name, with their types.</param>
/// <param name="Reads">The reader's read rules as SQL, or null for a reader with no rules to apply.</param>
/// <param name="Hidden">The levels of document the reader may not see at all.</param>
/// <param name="Branch">The branch condition for this reader, or null when no type is branch scoped.</param>
internal sealed record WithoutPlan(
    ContentTypeDefinition Schema, string Reference, bool ExactName, Dictionary<string, string> Allowed,
    ReadPredicate? Reads, int[] Hidden, BranchScopeFilter? Branch);

internal sealed partial class QueryRunner
{
    /// <summary>Why a run with no reader at all, a request or a connector, cannot use a without clause.</summary>
    internal const string WithoutNeedsAReader =
        "A query with a without clause is read as a user, so it cannot be used by a request or a connector.";

    /// <summary>
    /// Checks a without clause, or returns why it cannot be used. The other type, its reference field
    /// and every filter on it are held to what this reader may read, the same rules a query on that
    /// type has, and the reader's read rules for it have to be expressible in SQL.
    /// </summary>
    private async Task<(WithoutPlan? Plan, string? Refusal)> CheckWithoutAsync(
        QueryDefinition definition, ContentTypeDefinition schema, Reader? reader, QueryRunContext? context, CancellationToken ct)
    {
        if (definition.Without is not { } without) return (null, null);

        // Entries of another type are read as someone. A request or a connector reads as nobody with
        // grants, and a grant names fields of one type, so there is no reader to judge the other by.
        if (reader is null || context is null || permissions is null)
        {
            return (null, WithoutNeedsAReader);
        }

        if (!QueryText.IsFieldName(without.ContentType, allowDot: false) || !QueryText.IsFieldName(without.Field, allowDot: false))
        {
            return (null, "A without clause names a content type and the field of it that points back, each letters, digits and underscores.");
        }

        var other = await AccountContentTypes.ResolveAsync(session, without.ContentType, ct);
        if (other is null) return (null, $"Content type '{Safe(without.ContentType)}' does not exist.");

        if (!await reader.MayReadTypeAsync(other.Name, ct))
        {
            return (null, $"The user this run reads as may not read '{Safe(other.Name)}'.");
        }

        var allowed = await AllowedFieldsAsync(other, reader, ct);
        var field = other.Fields.FirstOrDefault(f => string.Equals(f.Name, without.Field, StringComparison.OrdinalIgnoreCase));
        if (field is null || !allowed.ContainsKey(field.Name))
        {
            // The same answer for a field that does not exist and one that is not readable.
            return (null, Unknown(without.Field, allowed, other.Name, "used to match entries of"));
        }

        if (!string.Equals(field.Type, "reference", StringComparison.OrdinalIgnoreCase)
            || !string.Equals(field.ReferenceType, schema.Name, StringComparison.OrdinalIgnoreCase))
        {
            return (null, $"'{Safe(field.Name)}' of '{Safe(other.Name)}' is not a reference to '{Safe(schema.Name)}', so entries of '{Safe(other.Name)}' cannot be matched on it.");
        }

        if (without.Filters is null || without.Filters.Any(f => f is null)) return (null, "Every filter needs a field.");

        var filterRefusal = ValidateFilters(new QueryDefinition { Filters = without.Filters }, other, allowed, context);
        if (filterRefusal is not null) return (null, filterRefusal);

        ReadPredicate? reads = null;
        if (reader.User is { } user)
        {
            reads = await permissions.ReadPredicateAsync(user, other.Name, ct);
            if (!reads.Compiled)
            {
                return (null, $"The user this run reads as has read rules for '{Safe(other.Name)}' that depend on the entry, "
                            + "so its entries cannot be matched in the database.");
            }
        }

        var named = await session.Query<ContentTypeDefinition>().Where(barakoCMS.Core.ContentTypeName.Named(other.Name)).ToListAsync(ct);
        var hidden = (await reader.HiddenLevelsAsync(ct)).Select(l => (int)l).ToArray();
        var branch = branches is null ? null : await branches.FilterAsync(reader.Principal, ct);

        return (new WithoutPlan(other, field.Name, named.Count > 1, allowed, reads, hidden, branch), null);
    }

    /// <summary>
    /// The condition that keeps the entries no counted entry of the other type points at, written for
    /// <c>MatchesSql</c> over the queried type (alias <c>d</c>), or why the run's values cannot make one.
    /// </summary>
    /// <remarks>
    /// One <c>NOT EXISTS</c> over a derived table of the other type, so the database plans an anti-join
    /// and the other type is never loaded. The derived table has its own <c>d</c>, which is what the
    /// filters, the read rules and the branch condition are written against, and the reference is
    /// compared outside it, where <c>d</c> is the queried entry again. Every value is a parameter.
    ///
    /// A stored reference is any form <c>Guid.TryParse</c> accepts (no hyphens, braces, capitals), so
    /// both sides are compared with the hyphens, brackets and spaces taken out and in lower case.
    ///
    /// An entry of the other type counts only when this reader may see it: its tenant, its level, the
    /// reader's read rules and its branch. An entry the reader cannot see is treated as one that is not
    /// there, so a row's presence in the answer says nothing about it.
    /// </remarks>
    private (string? Sql, object[] Parameters, string? Refusal) WithoutCondition(
        QueryWithout without, WithoutPlan plan, QueryRunContext? context)
    {
        var schema = session.DocumentStore.Options.DatabaseSchemaName;
        var args = new List<object> { plan.Reference };
        var sql = new System.Text.StringBuilder("NOT EXISTS (SELECT 1 FROM (SELECT unnest(")
            .Append(EntryFieldSql.References("lower(?)", "d"))
            .Append($") AS ref FROM {schema}.mt_doc_contents d WHERE d.tenant_id = ?");
        args.Add(session.TenantId);

        if (plan.ExactName)
        {
            sql.Append(" AND d.data ->> 'ContentType' = ?");
            args.Add(plan.Schema.Name);
        }
        else
        {
            sql.Append(" AND lower(d.data ->> 'ContentType') = ?");
            args.Add(plan.Schema.Name.ToLowerInvariant());
        }

        if (plan.Hidden.Length > 0)
        {
            sql.Append(" AND coalesce((d.data ->> 'Sensitivity')::int, 0) <> ALL(?)");
            args.Add(plan.Hidden);
        }

        if (plan.Reads is { Sql: { } reads } && reads != ReadPredicate.All.Sql)
        {
            sql.Append(" AND (").Append(reads).Append(')');
            args.AddRange(plan.Reads.Parameters);
        }

        if (plan.Branch is { } branch)
        {
            sql.Append(" AND ").Append(branch.Sql);
            args.AddRange(branch.Parameters);
        }

        var typeOf = plan.Schema.Fields.ToDictionary(f => f.Name, f => f.Type ?? string.Empty, StringComparer.OrdinalIgnoreCase);
        var canonical = CanonicalNames(plan.Schema);
        var lists = DeliveryQuery.ListFields(plan.Schema);

        foreach (var filter in without.Filters)
        {
            var (part, values, refusal) = IsSystem(plan.Schema, filter.Field, context)
                ? SystemFilterSql(filter, schema, context!)
                : FieldFilterSql(filter, typeOf, canonical, lists, context);
            if (refusal is not null) return (null, [], refusal);

            sql.Append(" AND ").Append(part);
            args.AddRange(values);
        }

        sql.Append(") b WHERE translate(b.ref, '{}()- ', '') = replace(d.id::text, '-', ''))");
        return (sql.ToString(), args.ToArray(), null);
    }

    /// <summary>A filter on a field the type declares, built the way a filter on the queried type is.</summary>
    private static (string Sql, object[] Parameters, string? Refusal) FieldFilterSql(
        QueryFilter filter, Dictionary<string, string> typeOf, Dictionary<string, string> canonical,
        HashSet<string> lists, QueryRunContext? context)
    {
        var type = typeOf[filter.Field];
        var value = filter.Value;
        if (filter.Param is not null)
        {
            var (bound, refusal) = QueryParameters.Bind(filter.Param, type, context?.Values);
            if (refusal is not null) return ("", [], refusal);
            value = bound!;
        }

        var (sql, parameters) = DeliveryQuery.ToSql(
            new DeliveryFilter(canonical[filter.Field], Ops[filter.Op], value, type, lists.Contains(filter.Field)));
        return (sql, parameters, null);
    }

    /// <summary>
    /// A filter on id, status, createdAt or updatedAt, read as the same kind of value a filter on the
    /// queried type reads. Times are UTC, bound as a timestamp with no zone like the rollup window.
    /// </summary>
    private static (string Sql, object[] Parameters, string? Refusal) SystemFilterSql(
        QueryFilter filter, string schema, QueryRunContext context)
    {
        var text = filter.Value;
        if (filter.Param is not null)
        {
            var (raw, missing) = QueryParameters.Raw(filter.Param, context.Values);
            if (missing is not null) return ("", [], missing);
            text = raw!;
        }

        var what = filter.Param is null ? $"The value of the filter on '{filter.Field}'" : $"The value of @{filter.Param}";
        var op = Ops[filter.Op] switch
        {
            FilterOp.Eq => "=", FilterOp.Ne => "<>", FilterOp.Lt => "<", FilterOp.Lte => "<=", FilterOp.Gt => ">", _ => ">=",
        };

        switch (filter.Field)
        {
            case "id":
                return Guid.TryParse(text.Trim(), out var id)
                    ? ($"d.id {op} ?::uuid", [id.ToString()], null)
                    : ("", [], $"{what} is not an id.");

            case "status":
                var word = text.Trim();
                var named = Enum.GetNames<ContentStatus>().FirstOrDefault(n => string.Equals(n, word, StringComparison.OrdinalIgnoreCase));
                return named is not null && Enum.TryParse<ContentStatus>(named, out var status)
                    ? ($"(d.data ->> 'Status')::int {op} ?", [(int)status], null)
                    : ("", [], $"{what} is not a status. A status is Draft, Published, Archived or Scheduled.");

            default:
                if (!DateTimeOffset.TryParse(
                        text.Trim(), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var at))
                    return ("", [], $"{what} is not a date or a time.");

                var key = filter.Field == "createdAt" ? "CreatedAt" : "UpdatedAt";
                var wall = DateTime.SpecifyKind(at.UtcDateTime, DateTimeKind.Unspecified);
                return ($"{schema}.mt_immutable_timestamp(d.data ->> '{key}') {op} ?::timestamp", [wall], null);
        }
    }
}
