namespace BarakoCMS.Import;

/// <summary>
/// A spreadsheet that analyze kept so the import can name it instead of receiving it again.
/// Tenant data: the table is conjoined by tenant, so a session for one tenant cannot load another's.
/// </summary>
/// <remarks>
/// The bytes are never part of a response and never logged. The id is a random guid, so it cannot
/// be walked from one sheet to the next. A sheet is private to the person who analyzed it.
/// </remarks>
public sealed class StoredSheet
{
    public Guid Id { get; set; }

    /// <summary>The user who analyzed the sheet. Only this user can import it.</summary>
    public Guid OwnerUserId { get; set; }

    /// <summary>The upload's own name. Its extension tells the parser CSV from xlsx. Never used as a path.</summary>
    public string FileName { get; set; } = string.Empty;

    public byte[] Content { get; set; } = [];

    /// <summary>
    /// The length of <see cref="Content"/>, written when the sheet is kept and stored in a column of
    /// its own, so the size budgets add up a number and never read the file. The migration fills it
    /// in for a sheet kept by a build from before the field. Where it could not (a database that
    /// enforces tenancy shows the migration no rows), the row has no size and no expiry in its
    /// columns, counts toward nothing, and is removed by the sweep once its document says it expired.
    /// </summary>
    public long SizeBytes { get; set; }

    public DateTimeOffset CreatedAt { get; set; }

    /// <summary>
    /// From here the sheet answers as if it did not exist, whether or not the sweep has removed it
    /// yet. Also stored in a column of its own, so counting the live sheets does not read the files.
    /// </summary>
    public DateTimeOffset ExpiresAt { get; set; }

    /// <summary>
    /// The background import that took this sheet, or null. Set once, in the request that starts the
    /// job: a sheet with a job answers no other import, and is not evicted to make room. The job
    /// deletes the sheet when it finishes.
    /// </summary>
    public Guid? JobId { get; set; }
}
