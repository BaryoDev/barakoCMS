using System.Data.Common;
using Marten;
using Weasel.Core;
using Weasel.Core.Migrations;
using Weasel.Postgresql;
using DbCommandBuilder = Weasel.Core.DbCommandBuilder;

namespace barakoCMS.Infrastructure.Schema;

/// <summary>
/// Creates the slug key and the list columns with a new content table. A content table that already
/// exists is left as it is: adding a column rewrites the table, which is a migration an operator runs.
/// </summary>
internal sealed class SlugKeySchema(StoreOptions options)
    : FeatureSchemaBase("barako_slug_key", options.Advanced.Migrator)
{
    protected override IEnumerable<ISchemaObject> schemaObjects()
    {
        var schema = options.DatabaseSchemaName;
        yield return new ContentColumns(schema, SlugKey.Index, SlugKey.CreateSql(schema), SlugKey.DropSql(schema));
        yield return new ContentColumns(schema, ListColumns.Index, ListColumns.CreateSql(schema), ListColumns.DropSql(schema));
    }

    /// <summary>Generated columns on the content table, known by the index over them.</summary>
    private sealed class ContentColumns(string schema, string index, string create, string drop) : ISchemaObject
    {
        public DbObjectName Identifier { get; } = new PostgresqlObjectName(schema, index, SchemaUtils.IdentifierUsage.General);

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
}
