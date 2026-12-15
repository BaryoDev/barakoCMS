using System.Text;
using System.Text.Json;
using barakoCMS.Features.Tenants.TenantDocuments;
using barakoCMS.Infrastructure.Multitenancy;
using barakoCMS.Infrastructure.Numbering;
using Marten;

namespace barakoCMS.Features.Tenants.Imports;

/// <summary>
/// Writes a line of the number counters. The table is not a document: a line is a JSON object of <c>tenant_id</c>,
/// <c>series</c>, <c>period</c> and <c>last_value</c>, and the statement that stores it has fixed text, so nothing
/// from the file is in it.
/// </summary>
internal static class TenantImportCounters
{
    private static readonly string[] Columns = ["tenant_id", "series", "period", "last_value"];

    private static readonly UTF8Encoding Strict = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    /// <summary>
    /// Stages the counter on the chunk's session. The line has to name the handle's own partition, and a series and period of
    /// one to <see cref="TenantImportLimits.MaxCounterText"/> characters with no control character. The value is below <c>long.MaxValue</c>, because the allocators add one in SQL. The higher value wins over
    /// one the handle already holds, because the origin numbers a build allocates share this table.
    /// </summary>
    public static void Stage(TenantImportLine line, string schema)
    {
        if (!string.Equals(line.Source.Name, NumberCounterTable.Name, StringComparison.Ordinal) || line.Policy.Kind != TenantImportKind.Import)
        {
            throw new TenantImportStopException(TenantImportMessages.NotAccepted);
        }

        var partition = TenantScopes.TenantIdFor(line.Handle);
        var (series, period, value) = Read(line.Json, partition);
        line.Session.QueueSqlCommand(Sql(schema), partition, series, period, value);
    }

    /// <summary>The statement. The schema is the store's and the table is this host's, and every value is a parameter.</summary>
    internal static string Sql(string schema) =>
        $"insert into {schema}.{NumberCounterTable.Name} as c (tenant_id, series, period, last_value) values (?, ?, ?, ?) "
        + "on conflict (tenant_id, series, period) do update set last_value = greatest(c.last_value, excluded.last_value)";

    private static (string Series, string Period, long Value) Read(ReadOnlyMemory<byte> json, string partition)
    {
        try
        {
            using var document = JsonDocument.Parse(json, new JsonDocumentOptions { MaxDepth = 4 });
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object || root.EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal)
                    .SequenceEqual(Columns.Order(StringComparer.Ordinal)) is false)
            {
                throw new TenantImportStopException(TenantImportMessages.BadCounter);
            }

            if (root.GetProperty("tenant_id") is not { ValueKind: JsonValueKind.String } tenant
                || !string.Equals(tenant.GetString(), partition, StringComparison.Ordinal))
            {
                throw new TenantImportStopException(TenantImportMessages.OtherTenantRow);
            }

            var value = root.GetProperty("last_value");
            if (value.ValueKind != JsonValueKind.Number || !value.TryGetInt64(out var last) || last < 0 || last >= long.MaxValue)
            {
                throw new TenantImportStopException(TenantImportMessages.BadCounter);
            }

            return (TextOf(root.GetProperty("series")), TextOf(root.GetProperty("period")), last);
        }
        catch (Exception e) when (e is JsonException or InvalidOperationException or EncoderFallbackException)
        {
            // Not the exception's own text: a JSON error can quote the line.
            throw new TenantImportStopException(TenantImportMessages.BadCounter);
        }
    }

    private static string TextOf(JsonElement element)
    {
        var text = element.ValueKind == JsonValueKind.String ? element.GetString() : null;
        if (string.IsNullOrEmpty(text) || text.Length > TenantImportLimits.MaxCounterText || text.Any(char.IsControl))
        {
            throw new TenantImportStopException(TenantImportMessages.BadCounter);
        }

        // A lone surrogate is not text the database can store. Strict throws for one.
        _ = Strict.GetByteCount(text);
        return text;
    }
}
