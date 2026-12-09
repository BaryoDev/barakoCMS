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
    /// The length of <see cref="Content"/>, written when the sheet is kept so the size budgets add up
    /// a number and do not read the file. A sheet kept before this field existed reads 0, and the
    /// budget measures its stored content instead until the sheet expires.
    /// </summary>
    public long SizeBytes { get; set; }

    public DateTimeOffset CreatedAt { get; set; }

    /// <summary>From here the sheet answers as if it did not exist, whether or not the sweep has removed it yet.</summary>
    public DateTimeOffset ExpiresAt { get; set; }

    /// <summary>
    /// The background import that took this sheet, or null. Set once, in the request that starts the
    /// job: a sheet with a job answers no other import, and is not evicted to make room. The job
    /// deletes the sheet when it finishes.
    /// </summary>
    public Guid? JobId { get; set; }
}
