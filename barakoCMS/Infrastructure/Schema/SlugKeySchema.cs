using System.Data.Common;
using Marten;
using Weasel.Core;
using Weasel.Core.Migrations;
using Weasel.Postgresql;
using DbCommandBuilder = Weasel.Core.DbCommandBuilder;

namespace barakoCMS.Infrastructure.Schema;

/// <summary>
/// Creates the slug key with a new content table. A content table that already exists is left as it
/// is: adding the column rewrites the table, which is a migration an operator runs.
/// </summary>
internal sealed class SlugKeySchema(StoreOptions options)
    : FeatureSchemaBase("barako_slug_key", options.Advanced.Migrator)
{
    protected override IEnumerable<ISchemaObject> schemaObjects()
    {
        yield return new SlugKeyObject(options.DatabaseSchemaName);
    }

    private sealed class SlugKeyObject(string schema) : ISchemaObject
    {
        public DbObjectName Identifier { get; } = new PostgresqlObjectName(schema, SlugKey.Index, SchemaUtils.IdentifierUsage.General);

        public void WriteCreateStatement(Migrator migrator, TextWriter writer) =>
            writer.WriteLine(SlugKey.CreateSql(schema));

        public void WriteDropStatement(Migrator migrator, TextWriter writer) =>
            writer.WriteLine(SlugKey.DropSql(schema));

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
