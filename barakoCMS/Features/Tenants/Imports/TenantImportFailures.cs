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
        for (var current = e; current is not null; current = current.InnerException)
        {
            if (current is TenantImportPartException)
            {
                return new TenantImportStopException(TenantImportMessages.Changed);
            }

            if (current is Npgsql.PostgresException { SqlState: "23505" } || current.GetType().Name == "DocumentAlreadyExistsException")
            {
                return new TenantImportStopException(TenantImportMessages.DuplicateRow);
            }

            if (current is JsonException or FormatException || current.GetType().Name is "JsonReaderException" or "JsonSerializationException")
            {
                return new TenantImportStopException(TenantImportMessages.BadRow);
            }
        }

        return new TenantImportRetryException();
    }
}
