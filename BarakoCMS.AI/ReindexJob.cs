namespace BarakoCMS.AI;

public enum ReindexJobState
{
    /// <summary>Started and waiting for a worker.</summary>
    Queued,

    /// <summary>At least one batch has been indexed.</summary>
    Running,

    /// <summary>Every visible entry of the type, or of every type, was read.</summary>
    Completed,

    /// <summary>The job could not go on and will not. Entries already indexed stay indexed.</summary>
    Failed,
}

/// <summary>
/// One background reindex of a content type, or of every content type of a tenant: where it has got to and
/// what it did. Tenant data.
/// </summary>
/// <remarks>
/// The cursor and the counts commit in the same transaction as the vectors they describe, so a job that stops
/// anywhere, a crash included, goes on after <see cref="Cursor"/> and indexes no entry twice. Nothing here
/// carries an entry's text or a vector.
/// </remarks>
public sealed class ReindexJob
{
    public Guid Id { get; set; }

    /// <summary>The content type the job was asked for, as its definition spells it, or null for every type of the tenant.</summary>
    public string? ContentType { get; set; }

    /// <summary>The content types the job walks, in the order it walks them, resolved when it started.</summary>
    public List<string> Types { get; set; } = [];

    /// <summary>The position in <see cref="Types"/> of the type being walked.</summary>
    public int TypeIndex { get; set; }

    /// <summary>The id of the last entry of the current type that was read. The next batch starts after it.</summary>
    public Guid Cursor { get; set; }

    public ReindexJobState State { get; set; } = ReindexJobState.Queued;

    /// <summary>The embedding model at the start. Each batch writes the model the host is configured with at that time.</summary>
    public string Model { get; set; } = string.Empty;

    /// <summary>Published, Public entries of the types, counted when the job started. Entries made since are read only when their id is after the job's cursor, so this is a guide.</summary>
    public int Total { get; set; }

    /// <summary>Entries embedded and stored.</summary>
    public int Indexed { get; set; }

    /// <summary>Entries not stored: the entry has no public text, the embedding backend gave no vector, or the entry stopped being visible before its batch was written.</summary>
    public int Skipped { get; set; }

    /// <summary>
    /// Failed attempts of the queue's current run of this job, counted since a run last queued its successor. A batch
    /// that commits does not clear it, so at the queue's attempt limit the job fails when the queue gives up on that run.
    /// </summary>
    public int FailedRuns { get; set; }

    public string? Message { get; set; }

    /// <summary>The user who started the job.</summary>
    public Guid StartedBy { get; set; }

    public DateTimeOffset CreatedAt { get; set; }

    public DateTimeOffset UpdatedAt { get; set; }

    public DateTimeOffset? FinishedAt { get; set; }

    public bool IsFinal() => State is ReindexJobState.Completed or ReindexJobState.Failed;

    /// <summary>Whether a request for <paramref name="type"/>, or for every type when null, asks for what this job does.</summary>
    public bool Covers(string? type) =>
        type is null ? ContentType is null : string.Equals(ContentType, type, StringComparison.OrdinalIgnoreCase);
}
