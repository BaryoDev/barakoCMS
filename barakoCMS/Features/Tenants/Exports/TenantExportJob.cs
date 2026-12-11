namespace barakoCMS.Features.Tenants.Exports;

internal enum TenantExportState
{
    /// <summary>Started and waiting for a worker.</summary>
    Queued,

    /// <summary>A worker has written at least one part, or is writing the first.</summary>
    Running,

    /// <summary>The archive is on disk and can be downloaded until <see cref="TenantExportJob.ExpiresAt"/>.</summary>
    Completed,

    /// <summary>The export could not go on and will not. No archive was kept.</summary>
    Failed,

    /// <summary>The archive was removed, by the sweep or by the operator.</summary>
    Expired,
}

/// <summary>One closed part of a source: a file in the archive, with its hash.</summary>
internal sealed class TenantExportPart
{
    /// <summary>The path inside the archive.</summary>
    public string Path { get; set; } = string.Empty;

    public long Rows { get; set; }

    public long Bytes { get; set; }

    public string Sha256 { get; set; } = string.Empty;
}

/// <summary>How far one source got. The cursor and the parts commit together, after each part.</summary>
internal sealed class TenantExportSourceProgress
{
    /// <summary>The walker's name for the source.</summary>
    public string Name { get; set; } = string.Empty;

    /// <summary>The document type's full name, or null for a table that is not a document.</summary>
    public string? DocumentType { get; set; }

    /// <summary>How the walker tells the tenant's rows apart: <c>Conjoined</c> or <c>Slug</c>.</summary>
    public string KeyKind { get; set; } = string.Empty;

    /// <summary>Whether this export writes the rows. False for an exclusion, and for the audit log unless it was asked for.</summary>
    public bool Written { get; set; }

    /// <summary>Why the rows are not written, for the manifest.</summary>
    public string? Reason { get; set; }

    /// <summary>Rows the walker counted when the export started, for the status.</summary>
    public long Total { get; set; }

    /// <summary>Rows written so far, in closed parts.</summary>
    public long Done { get; set; }

    /// <summary>The key of the last row in the last closed part, or null before the first. The next part starts after it.</summary>
    public string? Cursor { get; set; }

    /// <summary>True when the rows are written as a projection (the members), not as stored.</summary>
    public bool Projected { get; set; }

    public bool Finished { get; set; }

    public List<TenantExportPart> Parts { get; set; } = [];

    /// <summary>Rows each dropped field was present in, by field name.</summary>
    public Dictionary<string, long> Redacted { get; set; } = [];
}

/// <summary>
/// One background export of a tenant: what it writes, how far it got and where the archive is. Stored
/// in the exported tenant's own partition, so the tenant erase removes it with the rest of the
/// tenant's rows, and a route reads it by the handle in its path and nothing else.
/// </summary>
/// <remarks>
/// The cursor of each source and its closed parts commit in the same transaction, so a job that
/// stops anywhere, a crash included, goes on from its last closed part and writes no line twice.
/// Nothing here carries a row's content.
/// </remarks>
internal sealed class TenantExportJob
{
    public Guid Id { get; set; }

    /// <summary>The platform user who asked for the export.</summary>
    public Guid RequestedBy { get; set; }

    public string? RequestedByName { get; set; }

    /// <summary>Whether the audit log is in the archive.</summary>
    public bool IncludeAudit { get; set; }

    public TenantExportState State { get; set; } = TenantExportState.Queued;

    /// <summary>
    /// False once the tenant was seen Active during any slice. An Active tenant keeps changing while the
    /// export reads it, so the archive is not a point in time copy.
    /// </summary>
    public bool Consistent { get; set; } = true;

    /// <summary>
    /// Failed attempts of the queue's current run of this job, counted since a run last queued its successor. A closed
    /// part does not clear it, so at the queue's attempt limit the job fails when the queue gives up on that run.
    /// </summary>
    public int FailedRuns { get; set; }

    /// <summary>Why the job failed, or that a run failed and will be retried. A fixed sentence, never an exception's text.</summary>
    public string? Message { get; set; }

    /// <summary>Bytes the estimate said the archive would hold, for the cap.</summary>
    public long EstimatedBytes { get; set; }

    /// <summary>Bytes written to the work files so far, parts and entries.</summary>
    public long BytesWritten { get; set; }

    public List<TenantExportSourceProgress> Sources { get; set; } = [];

    /// <summary>Contributors whose entries are all written.</summary>
    public List<string> FinishedContributors { get; set; } = [];

    /// <summary>Entries a contributor could not write (a file whose bytes are gone), up to a thousand. The manifest names them.</summary>
    public List<string> Missing { get; set; } = [];

    /// <summary>How many entries were missing, which can be more than <see cref="Missing"/> lists.</summary>
    public int MissingCount { get; set; }

    public string? ArchiveSha256 { get; set; }

    public long? ArchiveBytes { get; set; }

    public DateTimeOffset CreatedAt { get; set; }

    public DateTimeOffset UpdatedAt { get; set; }

    public DateTimeOffset? FinishedAt { get; set; }

    public DateTimeOffset? ExpiresAt { get; set; }

    public bool IsFinal() => State is TenantExportState.Completed or TenantExportState.Failed or TenantExportState.Expired;

    public bool IsActive() => State is TenantExportState.Queued or TenantExportState.Running;
}
