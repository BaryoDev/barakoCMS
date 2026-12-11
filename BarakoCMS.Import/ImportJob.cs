using BarakoCMS.Import.Features.BulkCreate;

namespace BarakoCMS.Import;

public enum ImportJobState
{
    /// <summary>Started and waiting for a worker.</summary>
    Queued,

    /// <summary>A worker has written at least one batch, or is writing the first.</summary>
    Running,

    /// <summary>Every row was read. Some may have been refused, and are listed.</summary>
    Completed,

    /// <summary>The import could not go on and will not: the sheet is gone, or the type is.</summary>
    Failed,

    /// <summary>The user who started it lost the right to create the type, so the job stopped before writing more.</summary>
    Stopped,
}

/// <summary>
/// One background import of a kept sheet: what to write, how far it got and what it refused.
/// Tenant data, and private to the user who started it.
/// </summary>
/// <remarks>
/// The cursor and the counts commit in the same transaction as the rows they describe, so a job
/// that stops anywhere, a crash included, continues from <see cref="NextRow"/> and writes no row
/// twice. Nothing here carries the sheet's cells.
/// </remarks>
public sealed class ImportJob
{
    public Guid Id { get; set; }

    /// <summary>The user who started the job. Only this user reads it, and the job writes with this user's rights.</summary>
    public Guid OwnerUserId { get; set; }

    /// <summary>The content type's name, as its definition spells it.</summary>
    public string ContentType { get; set; } = string.Empty;

    /// <summary>The kept sheet the job reads. It is deleted when the job reaches a final state.</summary>
    public Guid SheetId { get; set; }

    public int HeaderRow { get; set; }

    /// <summary>The column mapping as the request sent it, a JSON object of field name to column index.</summary>
    public string Mapping { get; set; } = string.Empty;

    public barakoCMS.Models.ContentStatus Status { get; set; } = barakoCMS.Models.ContentStatus.Published;

    /// <summary>The branch the request was made for, as its <c>X-Branch-Id</c> header named it, or null. The job writes for it.</summary>
    public Guid? BranchId { get; set; }

    /// <summary>The code of <see cref="BranchId"/>, read at the start, for numbering and rules that name the branch.</summary>
    public string? BranchCode { get; set; }

    public ImportJobState State { get; set; } = ImportJobState.Queued;

    /// <summary>
    /// Failed attempts of the queue's current run of this job, counted since a run last queued its successor. A batch
    /// that commits does not clear it, so at the queue's attempt limit the job fails when the queue gives up on that run.
    /// </summary>
    public int FailedRuns { get; set; }

    /// <summary>Rows below the header that hold a value, counted when the job started.</summary>
    public int DataRows { get; set; }

    /// <summary>Rows below the header with every mapped cell blank. Skipped.</summary>
    public int SkippedBlankRows { get; set; }

    /// <summary>The zero-based sheet row the next batch starts at. Rows before it are done.</summary>
    public int NextRow { get; set; }

    /// <summary>Entries written.</summary>
    public int Created { get; set; }

    /// <summary>Rows refused, all of them. <see cref="Errors"/> lists only the first ones.</summary>
    public int Failed { get; set; }

    /// <summary>The first refused rows, bounded by <see cref="ImportLimits.MaxReportedErrorsKey"/>. Each row is the zero-based sheet row.</summary>
    public List<Response.RowError> Errors { get; set; } = [];

    /// <summary>Why the job failed or stopped, or that a batch failed and will be retried. A fixed sentence, never an exception's text.</summary>
    public string? Message { get; set; }

    public DateTimeOffset CreatedAt { get; set; }

    public DateTimeOffset UpdatedAt { get; set; }

    public DateTimeOffset? FinishedAt { get; set; }

    public bool IsFinal() => State is ImportJobState.Completed or ImportJobState.Failed or ImportJobState.Stopped;
}
