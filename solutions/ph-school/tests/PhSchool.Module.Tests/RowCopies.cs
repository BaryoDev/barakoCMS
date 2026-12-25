using Npgsql;
using Xunit;

namespace PhSchool.Module.Tests;

/// <summary>Fills the entries table with copies of one entry, straight in the database.</summary>
internal static class RowCopies
{
    /// <param name="db">An open connection.</param>
    /// <param name="changes">What of the row <c>t</c> is another in each copy, as a jsonb value.</param>
    /// <param name="from">What follows <c>from</c>, with the table as <c>t</c>.</param>
    public static async Task<string> SqlAsync(NpgsqlConnection db, string changes, string from)
    {
        // The database works the generated columns out by itself and refuses a value for them.
        await using var command = new NpgsqlCommand(
            "select string_agg(quote_ident(column_name), ', ') from information_schema.columns where table_schema = 'public' and table_name = 'mt_doc_contents' and is_generated = 'NEVER'", db);
        var columns = (string)(await command.ExecuteScalarAsync(TestContext.Current.CancellationToken))!;
        return $"insert into mt_doc_contents ({columns}) select {columns} from (select (jsonb_populate_record(t, {changes})).* from {from}) copies";
    }
}
