using Npgsql;
using Xunit;

namespace PhSchool.Module.Tests;

/// <summary>The columns of the entries that take a value. PostgreSQL fills in the others itself and refuses one for them.</summary>
internal static class ContentColumns
{
    public static async Task<string> WritableAsync(NpgsqlConnection db)
    {
        await using var command = new NpgsqlCommand("""
            select string_agg(quote_ident(attname), ', ' order by attnum) from pg_attribute
            where attrelid = 'mt_doc_contents'::regclass and attnum > 0 and not attisdropped and attgenerated = ''
            """, db);
        return (string)(await command.ExecuteScalarAsync(TestContext.Current.CancellationToken))!;
    }
}
