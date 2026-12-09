using BarakoCMS.Import.Features.BulkCreate;

namespace BarakoCMS.Import.Features.ImportJobStatus;

internal sealed class Request
{
    /// <summary>The <c>jobId</c> that <c>POST /api/import/spreadsheet</c> answered with.</summary>
    public string Id { get; set; } = string.Empty;
}

internal sealed class JobResponse
{
    public Guid Id { get; set; }

    /// <summary><c>Queued</c>, <c>Running</c>, <c>Completed</c>, <c>Failed</c> or <c>Stopped</c>.</summary>
    public string State { get; set; } = string.Empty;

    public string ContentType { get; set; } = string.Empty;

    /// <summary>Rows below the header that hold a value, which is what the job writes.</summary>
    public int DataRows { get; set; }

    public int SkippedBlankRows { get; set; }

    /// <summary>Rows read so far, written or refused. <c>created</c> plus <c>failed</c>.</summary>
    public int RowsDone { get; set; }

    public int Created { get; set; }

    /// <summary>Every row refused so far. <c>errors</c> lists only the first ones.</summary>
    public int Failed { get; set; }

    /// <summary>The first refused rows, each with the zero-based sheet row analyze numbers and the reasons.</summary>
    public List<Response.RowError> Errors { get; set; } = [];

    /// <summary>True when more rows were refused than <c>errors</c> lists.</summary>
    public bool ErrorsTruncated { get; set; }

    /// <summary>Why the job failed or stopped, or that a batch failed and it will try again. Null otherwise.</summary>
    public string? Message { get; set; }

    public DateTimeOffset StartedAt { get; set; }

    public DateTimeOffset UpdatedAt { get; set; }

    /// <summary>Null until the job has completed, failed or stopped.</summary>
    public DateTimeOffset? FinishedAt { get; set; }
}
