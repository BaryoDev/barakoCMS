using System.Text.Json;

namespace barakoCMS.Features.Tenants.Imports;

/// <summary>
/// Turns what a writer, the part reader or the database raises into one of the two exceptions that may leave a run. The
/// text of the original is dropped on purpose: the queue stores what a handler throws as the job's last error and logs it,
/// and the text of a Marten, Npgsql, JSON or zip exception can quote a row of the archive.
/// </summary>
internal static class TenantImportFailures
{
    /// <summary>True for an exception the runner did not raise itself and has not given a meaning to yet.</summary>
    public static bool IsForeign(Exception e, CancellationToken ct) =>
        e is not (TenantImportStopException or TenantImportRetryException or TenantImportCancelledException)
        && !(e is OperationCanceledException && ct.IsCancellationRequested);

    /// <summary>
    /// A stop for a failure that will happen again for the same row (a repeated id, a row that does not decode, a part that is
    /// damaged), and a retry for anything else, which may pass. Never carries the original.
    /// </summary>
    public static Exception Classify(Exception e)
    {
        // An account or a membership taken by a sign up or an invite between the lookup and the commit is not the row's fault.
        // The chunk starts again from the stored cursor, finds that account and matches it.
        if (IsAccountRace(e))
        {
            return new TenantImportRetryException();
        }

        for (var current = e; current is not null; current = current.InnerException)
        {
            if (current is TenantImportPartException)
            {
                return new TenantImportStopException(TenantImportMessages.Changed);
            }

            if (current is Npgsql.PostgresException { SqlState: "23505" } || current.GetType().Name is "DocumentAlreadyExistsException" or "ExistingStreamIdCollisionException")
            {
                return new TenantImportStopException(TenantImportMessages.DuplicateRow);
            }

            // A value the database refuses for what it is (class 22, a data exception, or 54, a limit such as an index row size) will
            // be refused again, so it is a stop. A bad connection or a deadlock is another class and is tried again.
            if (current is Npgsql.PostgresException { SqlState: { Length: >= 2 } state }
                && (state.StartsWith("22", StringComparison.Ordinal) || state.StartsWith("23", StringComparison.Ordinal) || state.StartsWith("54", StringComparison.Ordinal)))
            {
                return new TenantImportStopException(TenantImportMessages.BadRow);
            }

            if (current is JsonException or FormatException || current.GetType().Name is "JsonReaderException" or "JsonSerializationException")
            {
                return new TenantImportStopException(TenantImportMessages.BadRow);
            }
        }

        return new TenantImportRetryException();
    }

    /// <summary>The documents of the people tables, by name. The index names are not pinned, so the table decides.</summary>
    private static readonly string[] PeopleTables = ["mt_doc_users", "mt_doc_memberships"];

    private static bool IsAccountRace(Exception e)
    {
        for (var current = e; current is not null; current = current.InnerException)
        {
            if (current is Npgsql.PostgresException { SqlState: "23505", TableName: { } table } && PeopleTables.Contains(table, StringComparer.Ordinal))
            {
                return true;
            }
        }

        return false;
    }
}
