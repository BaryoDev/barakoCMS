using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace BarakoCMS.AI;

/// <summary>
/// Every statement the vector path sends, built once from three checked values: the schema pgvector lives in,
/// the schema the content tables live in, and the dimension. Nothing a request carries reaches the text.
/// </summary>
/// <remarks>
/// A request supplies values only, as parameters (<c>?</c>). The builder has no member that takes text, so a
/// type name, a tenant or a query cannot be put in a statement by mistake, and
/// <c>VectorSqlTests.No_member_takes_text_so_no_request_value_can_reach_the_statement</c> holds that.
/// The two schema names are not quoted. They must be lower case words that need no quoting, which is how
/// <c>public</c> and <c>extensions</c> are written, and a name that is not is refused when this is made.
/// The app role cannot write to the extension schema, and every name below is qualified, because its
/// <c>search_path</c> does not include that schema.
/// </remarks>
internal sealed partial class VectorSql
{
    /// <summary>
    /// The start of every table name. Core lists tables by the same text to count and erase a tenant's rows
    /// (<c>CoreTenantDocuments.AiVectorTablePrefix</c>), and a test holds the two equal.
    /// </summary>
    public const string TablePrefix = "barako_ai_embedding_vectors_";

    /// <summary>The stored cosine distance past which a match is dropped. The old floor of 0.4 on similarity, as a distance.</summary>
    public const double MaxDistance = 0.6;

    [GeneratedRegex(@"^[a-z_][a-z0-9_]*\z", RegexOptions.CultureInvariant)]
    private static partial Regex IdentifierPattern();

    private readonly string _ext;
    private readonly string _content;

    public VectorSql(string extensionSchema, string contentSchema, int dimensions)
    {
        _ext = CheckedIdentifier(extensionSchema, nameof(extensionSchema));
        _content = CheckedIdentifier(contentSchema, nameof(contentSchema));
        if (dimensions is < 1 or > AiOptions.MaxEmbeddingDimensions)
        {
            throw new ArgumentOutOfRangeException(
                nameof(dimensions), dimensions, $"The dimension is 1 to {AiOptions.MaxEmbeddingDimensions}.");
        }

        Dimensions = dimensions;
        TableName = TablePrefix + dimensions.ToString(CultureInfo.InvariantCulture);
        Schema = _content;
    }

    public static bool IsIdentifier(string? name) => name is { Length: > 0 and <= 63 } && IdentifierPattern().IsMatch(name);

    private static string CheckedIdentifier(string name, string parameter) =>
        IsIdentifier(name)
            ? name
            : throw new ArgumentException("The schema name is not a plain lower case identifier, so it is not used in a statement.", parameter);

    public int Dimensions { get; }

    /// <summary>The table name without its schema, for example <c>barako_ai_embedding_vectors_768</c>.</summary>
    public string TableName { get; }

    /// <summary>The schema the table is in, the same as the content tables.</summary>
    public string Schema { get; }

    public string Table => $"{_content}.{TableName}";

    private string TypeIndexName => TableName + "_tenant_type_idx";

    private string Vector => $"{_ext}.vector";

    private string CosineDistance(string left, string right) => $"({left} OPERATOR({_ext}.<=>) {right})";

    private string QueryVector => $"CAST(? AS {Vector})";

    private string Documents => $"{_content}.mt_doc_content_embeddings";

    private string Contents => $"{_content}.mt_doc_contents";

    // ---- schema ----

    public string CreateTable =>
        $"CREATE TABLE IF NOT EXISTS {Table} ("
        + "tenant_id varchar NOT NULL, "
        + "id uuid NOT NULL, "
        + "content_type varchar NOT NULL, "
        + "model varchar NOT NULL, "
        + $"embedding {_ext}.vector({Dimensions.ToString(CultureInfo.InvariantCulture)}) NOT NULL, "
        + "updated_at timestamptz NOT NULL, "
        + "PRIMARY KEY (tenant_id, id))";

    public string CreateTypeIndex =>
        $"CREATE INDEX IF NOT EXISTS {TypeIndexName} ON {Table} (tenant_id, content_type)";

    /// <summary>The length of the <c>embedding</c> column (<c>atttypmod</c>), or no row when the table is missing. One parameter: <c>schema.table</c>.</summary>
    public const string ReadColumnLength =
        "SELECT a.atttypmod FROM pg_attribute a "
        + "WHERE a.attrelid = to_regclass(@table) AND a.attname = 'embedding' AND NOT a.attisdropped";

    /// <summary>The schema pgvector is in and its version. No row when it is not installed.</summary>
    public const string ReadExtension =
        "SELECT n.nspname::text, e.extversion::text FROM pg_extension e "
        + "JOIN pg_namespace n ON n.oid = e.extnamespace WHERE e.extname = 'vector'";

    /// <summary>Whether the table of stored embeddings exists, so a start before the schema is applied copies nothing.</summary>
    public string DocumentsExist => $"SELECT to_regclass('{Documents}') IS NOT NULL";

    /// <summary>The distinct tenants holding an embedding document, for a database that does not enforce the tenant filter.</summary>
    public string DocumentTenants => $"select distinct tenant_id from {Documents}";

    /// <summary>
    /// Puts the tenant policy on the table the way the database has it on the document tables: copied from one
    /// that has it, and removed when none does. Safe to run again.
    /// </summary>
    /// <remarks>
    /// The same block as <c>migrations/6.0.0/import-jobs.sql</c>, for a table that Marten does not map. Row
    /// level security is a property of the database, so it is read from the database and not from a setting.
    /// </remarks>
    public string SyncTenantPolicy =>
        $$"""
        DO $policy$
        DECLARE
            target constant text := '{{TableName}}';
            donor  record;
            forced boolean;
            roles  text;
            is_on  boolean;
            is_forced boolean;
        BEGIN
            SELECT c.relrowsecurity, c.relforcerowsecurity INTO is_on, is_forced
            FROM pg_class c
            JOIN pg_namespace n ON n.oid = c.relnamespace
            WHERE n.nspname = '{{_content}}' AND c.relname = target;

            SELECT p.tablename, p.permissive, p.roles, p.cmd, p.qual, p.with_check
            INTO donor
            FROM pg_policies p
            WHERE p.schemaname = '{{_content}}'
              AND p.policyname = 'marten_tenant_isolation'
              AND p.tablename <> target
            ORDER BY p.tablename
            LIMIT 1;

            -- Every ALTER and DROP below takes an exclusive lock on the table, even when it changes nothing,
            -- so each runs only when the catalog says it has something to do.
            IF NOT FOUND THEN
                IF EXISTS (SELECT 1 FROM pg_policies p
                           WHERE p.schemaname = '{{_content}}' AND p.tablename = target AND p.policyname = 'marten_tenant_isolation') THEN
                    DROP POLICY marten_tenant_isolation ON {{Table}};
                END IF;
                IF is_forced THEN
                    ALTER TABLE {{Table}} NO FORCE ROW LEVEL SECURITY;
                END IF;
                IF is_on THEN
                    ALTER TABLE {{Table}} DISABLE ROW LEVEL SECURITY;
                END IF;
                RETURN;
            END IF;

            IF NOT EXISTS (
                SELECT 1 FROM pg_policies p
                WHERE p.schemaname = '{{_content}}' AND p.tablename = target AND p.policyname = 'marten_tenant_isolation') THEN
                SELECT string_agg(CASE WHEN r = 'public' THEN 'PUBLIC' ELSE quote_ident(r) END, ', ')
                INTO roles
                FROM unnest(donor.roles) AS r;

                EXECUTE format('CREATE POLICY marten_tenant_isolation ON {{_content}}.%I AS %s FOR %s TO %s%s%s',
                    target,
                    donor.permissive,
                    donor.cmd,
                    roles,
                    CASE WHEN donor.qual IS NULL THEN '' ELSE format(' USING (%s)', donor.qual) END,
                    CASE WHEN donor.with_check IS NULL THEN '' ELSE format(' WITH CHECK (%s)', donor.with_check) END);
            END IF;

            SELECT c.relforcerowsecurity INTO forced
            FROM pg_class c
            JOIN pg_namespace n ON n.oid = c.relnamespace
            WHERE n.nspname = '{{_content}}' AND c.relname = donor.tablename;

            IF NOT is_on THEN
                EXECUTE format('ALTER TABLE {{_content}}.%I ENABLE ROW LEVEL SECURITY', target);
            END IF;
            IF forced AND NOT is_forced THEN
                EXECUTE format('ALTER TABLE {{_content}}.%I FORCE ROW LEVEL SECURITY', target);
            END IF;
        END
        $policy$;
        """;

    // ---- backfill ----

    /// <summary>
    /// Copies one batch of a tenant's stored embeddings of this length, after a cursor, and answers
    /// <c>lastId|scanned|inserted|otherLength</c> as one text value. The cursor moves past rows of another
    /// length, so a batch of them cannot stall it. Parameters, in order: tenant, cursor (a uuid as text),
    /// batch size, tenant, model. A row that is already there is replaced only when the document is newer
    /// (the document's own <c>UpdatedAt</c> against the row's), so an entry indexed again on a node that was
    /// not writing rows gets its row, and a row written after the document is kept.
    /// </summary>
    public string BackfillBatch =>
        $"""
        WITH batch AS (
            SELECT e.id, e.data FROM {Documents} e
            WHERE e.tenant_id = ? AND e.id > CAST(? AS uuid)
            ORDER BY e.id LIMIT ?),
        usable AS (
            SELECT b.id, b.data FROM batch b
            WHERE b.data ->> 'ContentType' IS NOT NULL
              AND CASE WHEN jsonb_typeof(b.data -> 'Vector') = 'array'
                       THEN jsonb_array_length(b.data -> 'Vector') ELSE -1 END = {Dimensions.ToString(CultureInfo.InvariantCulture)}),
        inserted AS (
            INSERT INTO {Table} (tenant_id, id, content_type, model, embedding, updated_at)
            SELECT ?, u.id, u.data ->> 'ContentType', ?,
                   CAST(CAST(u.data -> 'Vector' AS text) AS {_ext}.vector({Dimensions.ToString(CultureInfo.InvariantCulture)})),
                   COALESCE(CAST(u.data ->> 'UpdatedAt' AS timestamptz), TIMESTAMPTZ 'epoch')
            FROM usable u
            ON CONFLICT (tenant_id, id) DO UPDATE
                SET content_type = EXCLUDED.content_type, model = EXCLUDED.model,
                    embedding = EXCLUDED.embedding, updated_at = EXCLUDED.updated_at
                WHERE {TableName}.updated_at < EXCLUDED.updated_at
            RETURNING 1)
        SELECT COALESCE((SELECT CAST(id AS text) FROM batch ORDER BY id DESC LIMIT 1), '')
            || '|' || CAST((SELECT count(*) FROM batch) AS text)
            || '|' || CAST((SELECT count(*) FROM inserted) AS text)
            || '|' || CAST((SELECT count(*) FROM batch) - (SELECT count(*) FROM usable) AS text)
        """;

    // ---- write ----

    /// <summary>
    /// Writes or replaces one entry's vector. Parameters, in order: tenant, entry id (a uuid as text), content
    /// type, model, the vector as text.
    /// </summary>
    public string Upsert =>
        $"INSERT INTO {Table} (tenant_id, id, content_type, model, embedding, updated_at) "
        + $"VALUES (?, CAST(? AS uuid), ?, ?, {QueryVector}, now()) "
        + "ON CONFLICT (tenant_id, id) DO UPDATE SET content_type = EXCLUDED.content_type, model = EXCLUDED.model, "
        + "embedding = EXCLUDED.embedding, updated_at = EXCLUDED.updated_at";

    // ---- read ----

    /// <summary>
    /// Ranks one tenant's vectors of one type and model, nearest first, and answers <c>id|distance</c> as one text
    /// value per row. The entry has to be Published and Public now and of the same type, in the same statement,
    /// so a vector never outlives the entry's visibility. Parameters, in order: query vector, tenant, type, model,
    /// published status, public sensitivity, [ids as a uuid array literal when <paramref name="withIds"/>], query
    /// vector, largest distance, query vector, limit.
    /// </summary>
    public string Search(bool withIds)
    {
        var distance = CosineDistance("e.embedding", QueryVector);
        var sql = new StringBuilder()
            .Append($"SELECT CAST(e.id AS text) || '|' || CAST({distance} AS text) FROM {Table} e ")
            .Append($"JOIN {Contents} c ON c.tenant_id = e.tenant_id AND c.id = e.id ")
            .Append("WHERE e.tenant_id = ? AND e.content_type = ? AND e.model = ? ")
            .Append("AND CAST(c.data ->> 'Status' AS integer) = ? AND CAST(c.data ->> 'Sensitivity' AS integer) = ? ")
            .Append("AND c.data ->> 'ContentType' = e.content_type ");
        if (withIds)
        {
            sql.Append("AND e.id = ANY(CAST(? AS uuid[])) ");
        }

        return sql
            .Append($"AND {distance} <= ? ")
            .Append($"ORDER BY {CosineDistance("e.embedding", QueryVector)}, e.id LIMIT ?")
            .ToString();
    }

    /// <summary>
    /// Whether the table holds a vector for the tenant, type and model, and whether the stored embeddings hold
    /// any for the tenant and type, as <c>0,1</c> text. Parameters, in order: tenant, type, model, tenant, type.
    /// </summary>
    public string HoldsVectors =>
        $"SELECT CAST(CAST(EXISTS (SELECT 1 FROM {Table} WHERE tenant_id = ? AND content_type = ? AND model = ?) AS integer) AS text) "
        + $"|| ',' || CAST(CAST(EXISTS (SELECT 1 FROM {Documents} WHERE tenant_id = ? AND data ->> 'ContentType' = ?) AS integer) AS text)";

    /// <summary>
    /// What the table holds for one type, per model, counting only entries that are Published and Public now, as one
    /// text value per model: <c>count|changed|oldest|newest|model</c>. <c>changed</c> counts the entries edited after
    /// their vector was written, and the times are UTC. Parameters, in order: tenant, type, published status, public
    /// sensitivity.
    /// </summary>
    public string IndexStatus =>
        $"SELECT CAST(count(*) AS text) || '|' || CAST(count(*) FILTER (WHERE CAST(c.data ->> 'UpdatedAt' AS timestamptz) > e.updated_at) AS text) "
        + $"|| '|' || {Stamp("min(e.updated_at)")} || '|' || {Stamp("max(e.updated_at)")} || '|' || e.model "
        + $"FROM {Table} e JOIN {Contents} c ON c.tenant_id = e.tenant_id AND c.id = e.id "
        + "WHERE e.tenant_id = ? AND e.content_type = ? AND c.data ->> 'ContentType' = e.content_type "
        + "AND CAST(c.data ->> 'Status' AS integer) = ? AND CAST(c.data ->> 'Sensitivity' AS integer) = ? "
        + "GROUP BY e.model ORDER BY e.model";

    /// <summary>
    /// The same as <see cref="IndexStatus"/> for the stored embedding documents, which carry no model, as one text
    /// value: <c>count|changed|oldest|newest</c>. Parameters, in order: tenant, type, published status, public sensitivity.
    /// </summary>
    public string DocumentStatus =>
        "SELECT CAST(count(*) AS text) "
        + $"|| '|' || CAST(count(*) FILTER (WHERE CAST(c.data ->> 'UpdatedAt' AS timestamptz) > CAST(d.data ->> 'UpdatedAt' AS timestamptz)) AS text) "
        + $"|| '|' || {Stamp("min(CAST(d.data ->> 'UpdatedAt' AS timestamptz))")} || '|' || {Stamp("max(CAST(d.data ->> 'UpdatedAt' AS timestamptz))")} "
        + $"FROM {Documents} d JOIN {Contents} c ON c.tenant_id = d.tenant_id AND c.id = d.id "
        + "WHERE d.tenant_id = ? AND d.data ->> 'ContentType' = ? AND c.data ->> 'ContentType' = d.data ->> 'ContentType' "
        + "AND CAST(c.data ->> 'Status' AS integer) = ? AND CAST(c.data ->> 'Sensitivity' AS integer) = ?";

    private static string Stamp(string instant) =>
        $"COALESCE(to_char({instant} AT TIME ZONE 'UTC', 'YYYY-MM-DD\"T\"HH24:MI:SS.US\"Z\"'), '')";

    // ---- values ----

    /// <summary>A vector as pgvector reads it, <c>[0.1,0.2]</c>, with a point for a decimal separator whatever the culture.</summary>
    public static string FormatVector(IReadOnlyList<float> vector)
    {
        var text = new StringBuilder("[", 2 + vector.Count * 12);
        for (var i = 0; i < vector.Count; i++)
        {
            if (i > 0)
            {
                text.Append(',');
            }

            text.Append(vector[i].ToString("R", CultureInfo.InvariantCulture));
        }

        return text.Append(']').ToString();
    }

    /// <summary>A list of ids as a Postgres uuid array literal, <c>{a,b}</c>. Guids only, so there is nothing to escape.</summary>
    public static string FormatIds(IEnumerable<Guid> ids) =>
        "{" + string.Join(',', ids.Select(id => id.ToString("D", CultureInfo.InvariantCulture))) + "}";
}
