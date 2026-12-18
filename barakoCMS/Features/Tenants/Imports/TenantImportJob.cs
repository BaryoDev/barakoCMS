namespace barakoCMS.Features.Tenants.Imports;

/// <summary>
/// Where an import job is. The numbers are stored and never change: a later state takes the next number, and the
/// order of the names is not the order of the numbers by accident.
/// </summary>
internal enum TenantImportState
{
    /// <summary>Started and waiting for a worker.</summary>
    Queued = 0,

    /// <summary>A worker has begun, or is between two runs.</summary>
    Running = 1,

    /// <summary>Every row is in and the handle is live.</summary>
    Completed = 2,

    /// <summary>The import could not go on and will not. The handle stays Suspended with what was written.</summary>
    Failed = 3,

    /// <summary>An operator cancelled it. The handle stays Suspended with what was written.</summary>
    Cancelled = 4,
}

/// <summary>What a running job is doing. Stored as a number, so the numbers never change.</summary>
internal enum TenantImportPhase
{
    /// <summary>Every part is read once and compared with the manifest. Nothing is written.</summary>
    Verify = 0,

    /// <summary>Rows are written in chunks, each committed with the cursor.</summary>
    Write = 1,

    /// <summary>The handle is made Active and the requester its administrator.</summary>
    Activate = 2,
}

/// <summary>How far one source got. The cursor and the rows written commit together, one chunk at a time.</summary>
internal sealed class TenantImportSourceProgress
{
    /// <summary>The walker's name for the source.</summary>
    public string Name { get; set; } = string.Empty;

    /// <summary>The document type's full name, or null for a table that is not a document. Compared with this host's own on every run.</summary>
    public string? DocumentType { get; set; }

    /// <summary>Rows the manifest states for the source.</summary>
    public long Total { get; set; }

    /// <summary>Rows written so far, in closed chunks.</summary>
    public long Done { get; set; }

    /// <summary>Parts the manifest lists for the source.</summary>
    public int PartsTotal { get; set; }

    /// <summary>Parts whose last row is written.</summary>
    public int PartsDone { get; set; }

    /// <summary>Rows of the open part that are written, so the next chunk skips that many.</summary>
    public long RowsInPart { get; set; }

    public bool Finished { get; set; }

    /// <summary>Rows left out because they describe work that was still running when the tenant was exported.</summary>
    public long SkippedRunning { get; set; }
}

/// <summary>A source this host does not write, with the reason, as the plan said at the start.</summary>
internal sealed class TenantImportSkip
{
    public string Source { get; set; } = string.Empty;

    public long Rows { get; set; }

    public string Reason { get; set; } = string.Empty;
}

/// <summary>
/// One background import of an archive into a handle: what it writes, how far it got and why it stopped. Stored in the
/// partition of the handle it imports into, so the tenant erase removes it with the rest of the handle's rows, and a
/// route reads it by the handle in its path and nothing else.
/// </summary>
/// <remarks>
/// Mirrors <c>TenantExportJob</c>. It is optimistically versioned, because a session remembers the version of a job it
/// loaded and refuses to save over a cancel that landed in between. It holds no row's content and no archive text beyond
/// names that went through <c>TenantImportPlanner.Clean</c>.
/// </remarks>
internal sealed class TenantImportJob
{
    public Guid Id { get; set; }

    /// <summary>The platform user who asked for the import, and who becomes the administrator of the handle.</summary>
    public Guid RequestedBy { get; set; }

    public string? RequestedByName { get; set; }

    /// <summary>The bare name of the archive in the import folder.</summary>
    public string File { get; set; } = string.Empty;

    /// <summary>The SHA-256 of the manifest when the job started. A run that reads another manifest stops.</summary>
    public string ManifestSha256 { get; set; } = string.Empty;

    /// <summary>The length of the file when the job started.</summary>
    public long ArchiveBytes { get; set; }

    /// <summary>The id of the tenant row the start claimed. A run stops when the row has another id.</summary>
    public Guid TenantRowId { get; set; }

    /// <summary>Whether workflow definitions and collection syncs keep their exported <c>Enabled</c>.</summary>
    public bool EnableWorkflows { get; set; }

    /// <summary>Whether the members of the archive are written as accounts and memberships. False for a job stored before the option existed.</summary>
    public bool ImportMembers { get; set; }

    public TenantImportState State { get; set; } = TenantImportState.Queued;

    public TenantImportPhase Phase { get; set; } = TenantImportPhase.Verify;

    /// <summary>False when the archive says the tenant was Active while it was exported, so rows may have changed during that run.</summary>
    public bool Consistent { get; set; } = true;

    /// <summary>Failed attempts of the queue's current run, counted since a run last queued its successor.</summary>
    public int FailedRuns { get; set; }

    /// <summary>Why the job stopped, or that a run failed and will be retried. A fixed sentence, never an exception's text.</summary>
    public string? Message { get; set; }

    /// <summary>How many parts of the ordered list are verified, so a run resumes the verify phase where the last one stopped.</summary>
    public int VerifiedParts { get; set; }

    public List<TenantImportSourceProgress> Sources { get; set; } = [];

    /// <summary>The sources this host skips, with the reasons.</summary>
    public List<TenantImportSkip> WillSkip { get; set; } = [];

    /// <summary>Counts of things worth knowing that did not stop the job, by a fixed name.</summary>
    public Dictionary<string, long> Warnings { get; set; } = [];

    public DateTimeOffset CreatedAt { get; set; }

    public DateTimeOffset UpdatedAt { get; set; }

    public DateTimeOffset? FinishedAt { get; set; }

    public bool IsFinal() => State is TenantImportState.Completed or TenantImportState.Failed or TenantImportState.Cancelled;

    public bool IsActive() => State is TenantImportState.Queued or TenantImportState.Running;
}
