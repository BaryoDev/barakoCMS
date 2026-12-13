using barakoCMS.Features.Tenants.TenantDocuments;
using Marten;

namespace barakoCMS.Features.Tenants.Imports;

/// <summary>What the writer did with one line.</summary>
internal enum TenantImportLineResult
{
    /// <summary>The row, or the part of it the policy uses, is staged on the chunk's session.</summary>
    Written,

    /// <summary>The row describes work that was still running when the tenant was exported, so it was left out and is counted.</summary>
    SkippedRunning,
}

/// <summary>One line of a part and what the writer needs to stage it.</summary>
/// <param name="Session">The chunk's session, opened for the handle's partition. The writer stages on it and never saves it.</param>
/// <param name="Handle">The handle the job imports into.</param>
/// <param name="Source">This host's source for the line. Its name and type come from this host's own list, never from the file.</param>
/// <param name="Policy">What this host does with the source's rows.</param>
/// <param name="EnableWorkflows">Whether workflow definitions and collection syncs keep their exported <c>Enabled</c>.</param>
/// <param name="JobId">The job that writes, for a row that records where it came from.</param>
/// <param name="Json">The line as the export wrote it, without its line break. Valid until the call returns.</param>
internal sealed record TenantImportLine(
    IDocumentSession Session, string Handle, TenantRowSource Source, TenantImportPolicy Policy, bool EnableWorkflows, Guid JobId,
    ReadOnlyMemory<byte> Json);

/// <summary>
/// Writes the rows of an archive into a claimed handle, one line at a time, inside the chunk's transaction. The runner owns
/// the cursor, the chunk bound, the hashes and the commit. The writer owns what a line means: decode, own tenant check,
/// policy and <c>Insert</c> (never <c>Store</c>).
/// </summary>
/// <remarks>
/// Anything the writer throws other than the exceptions of <see cref="TenantImportMessages"/> is turned into a fixed
/// sentence by the runner, so a writer need not take care that its exception says nothing of the line.
/// </remarks>
internal interface ITenantImportWriter
{
    /// <summary>False until a build can write rows, which the start route reads as its gate. A run with a writer that is not available stops.</summary>
    bool Available { get; }

    ValueTask<TenantImportLineResult> WriteAsync(TenantImportLine line, CancellationToken ct);
}

/// <summary>
/// The writer a production host has until a row writer exists. It is not available, so nothing can start an import,
/// and a job that exists anyway is stopped before it writes a row.
/// </summary>
internal sealed class UnavailableTenantImportWriter : ITenantImportWriter
{
    public bool Available => false;

    public ValueTask<TenantImportLineResult> WriteAsync(TenantImportLine line, CancellationToken ct) =>
        throw new TenantImportStopException(TenantImportMessages.NotAvailable);
}
