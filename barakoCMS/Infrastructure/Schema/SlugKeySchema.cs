using System.Data.Common;
using Marten;
using Weasel.Core;
using Weasel.Core.Migrations;
using Weasel.Postgresql;
using DbCommandBuilder = Weasel.Core.DbCommandBuilder;

namespace barakoCMS.Infrastructure.Schema;

/// <summary>
/// Creates the slug key, the list columns, the stored list totals and the indexes of entries with no search
/// text and of entries with a schedule time, with a new content table. A content table that already exists
/// is left as it is: each is a migration an operator runs. The tenant policy of the totals table and of the
/// search signature table is the exception, and follows the tenant wall like any other policy.
/// </summary>
internal sealed class SlugKeySchema(StoreOptions options)
    : FeatureSchemaBase("barako_slug_key", options.Advanced.Migrator)
{
    protected override IEnumerable<ISchemaObject> schemaObjects()
    {
        var schema = options.DatabaseSchemaName;
        yield return new NewContentOnly(schema, SlugKey.Index, SlugKey.CreateSql(schema), SlugKey.DropSql(schema));
        yield return new NewContentOnly(schema, ListColumns.Index, ListColumns.CreateSql(schema), ListColumns.DropSql(schema));
        yield return new NewContentOnly(
            schema, MissingSearchTextIndex.Name,
            MissingSearchTextIndex.CreateSql(schema), MissingSearchTextIndex.DropSql(schema));
        yield return new NewContentOnly(
            schema, ScheduledEntryIndex.Name,
            ScheduledEntryIndex.CreateSql(schema), ScheduledEntryIndex.DropSql(schema));
        // After the list columns, which its triggers read.
        yield return new NewContentOnly(
            schema, ListTotals.Table,
            ListTotals.CreateSql(schema, options.RlsTenantSessionSetting), ListTotals.DropSql(schema));
        yield return new TablePolicy(schema, ListTotals.Table, options.RlsTenantSessionSetting);
        // The search-signatures command creates its table. Nothing here does.
        yield return new TablePolicy(schema, SearchSignatures.Table, options.RlsTenantSessionSetting, optional: true);
    }

    /// <summary>What is made only when the content table is, known by the name of an index or table.</summary>
    private sealed class NewContentOnly(string schema, string name, string create, string drop) : ISchemaObject
    {
        public DbObjectName Identifier { get; } = new PostgresqlObjectName(schema, name, SchemaUtils.IdentifierUsage.General);

        public void WriteCreateStatement(Migrator migrator, TextWriter writer) =>
            writer.WriteLine(create);

        public void WriteDropStatement(Migrator migrator, TextWriter writer) =>
            writer.WriteLine(drop);

        public void ConfigureQueryCommand(DbCommandBuilder builder)
        {
            builder.Append("select to_regclass(");
            builder.AppendParameter(SlugKey.TableName(schema));
            builder.Append(") is not null;");
        }

        public async Task<ISchemaObjectDelta> CreateDeltaAsync(DbDataReader reader, CancellationToken ct = default)
        {
            var tableExists = await reader.ReadAsync(ct) && await reader.GetFieldValueAsync<bool>(0, ct);
            return new SchemaObjectDelta(this, tableExists ? SchemaPatchDifference.None : SchemaPatchDifference.Create);
        }

        public IEnumerable<DbObjectName> AllNames()
        {
            yield return Identifier;
        }
    }

    /// <summary>
    /// The tenant policy of a table beside the content table, when that table is there, so turning the
    /// wall on or off reaches it at the start that reaches the content table.
    /// </summary>
    private sealed class TablePolicy(string schema, string table, string? tenantSetting, bool optional = false)
        : ISchemaObject
    {
        public DbObjectName Identifier { get; } = new PostgresqlObjectName(
            schema, $"{table}_policy", SchemaUtils.IdentifierUsage.General);

        public void WriteCreateStatement(Migrator migrator, TextWriter writer)
        {
            var sql = TenantPolicy.Sql($"{schema}.{table}", tenantSetting);
            // A full schema script, such as db-dump writes, also runs where the table was never made.
            writer.WriteLine(optional
                ? $"""
                    DO $optional$
                    BEGIN
                        IF to_regclass('{schema}.{table}') IS NOT NULL THEN
                            {sql}
                        END IF;
                    END $optional$;
                    """
                : sql);
        }

        public void WriteDropStatement(Migrator migrator, TextWriter writer)
        {
            // The policy goes with its table.
        }

        public void ConfigureQueryCommand(DbCommandBuilder builder)
        {
            builder.Append("select c.relrowsecurity, c.relforcerowsecurity, exists (select 1 from pg_policy p ");
            builder.Append("where p.polrelid = c.oid and p.polname = 'marten_tenant_isolation') ");
            builder.Append("from pg_class c where c.oid = to_regclass(");
            builder.AppendParameter($"{schema}.{table}");
            builder.Append(");");
        }

        public async Task<ISchemaObjectDelta> CreateDeltaAsync(DbDataReader reader, CancellationToken ct = default)
        {
            var difference = SchemaPatchDifference.None;
            if (await reader.ReadAsync(ct))
            {
                var enabled = await reader.GetFieldValueAsync<bool>(0, ct);
                var forced = await reader.GetFieldValueAsync<bool>(1, ct);
                var policy = await reader.GetFieldValueAsync<bool>(2, ct);
                // Row security left on with no policy refuses every write, so off means all three gone.
                var wrong = tenantSetting is null ? policy || enabled || forced : !(enabled && forced && policy);
                if (wrong)
                {
                    // Create, so CreateOnly applies it too, as it does for the content table's policy.
                    difference = SchemaPatchDifference.Create;
                }
            }

            return new SchemaObjectDelta(this, difference);
        }

        public IEnumerable<DbObjectName> AllNames()
        {
            yield return Identifier;
        }
    }
}
