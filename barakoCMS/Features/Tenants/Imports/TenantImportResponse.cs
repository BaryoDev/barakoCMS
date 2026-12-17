namespace barakoCMS.Features.Tenants.Imports;

/// <summary>
/// A job as the routes answer it. Counts, names this host declared and fixed sentences: never a path on disk, an exception's
/// text, a row, or text from the archive that has not been through <c>TenantImportPlanner.Clean</c>.
/// </summary>
internal sealed class TenantImportResponse
{
    public Guid Id { get; init; }
    public string Handle { get; init; } = string.Empty;
    public string State { get; init; } = string.Empty;
    public string Phase { get; init; } = string.Empty;

    /// <summary>The bare name of the archive in the import folder.</summary>
    public string File { get; init; } = string.Empty;

    public bool EnableWorkflows { get; init; }

    /// <summary>Whether the members of the archive were asked for. False for a job that did not ask.</summary>
    public bool ImportMembers { get; init; }

    /// <summary>False when the tenant was Active while it was exported, so rows may have changed during that run.</summary>
    public bool Consistent { get; init; }

    public DateTimeOffset CreatedAt { get; init; }
    public DateTimeOffset UpdatedAt { get; init; }
    public DateTimeOffset? FinishedAt { get; init; }
    public long RowsDone { get; init; }
    public long RowsTotal { get; init; }
    public List<TenantImportSourceStatus> Sources { get; init; } = [];

    /// <summary>Sources this host skips, with its reasons, as the plan said when the job started.</summary>
    public List<TenantImportSkipStatus> WillSkip { get; init; } = [];

    /// <summary>Rows left out per source because they described work that was still running when the tenant was exported.</summary>
    public Dictionary<string, long> SkippedRunning { get; init; } = [];

    /// <summary>Counts of things worth knowing that did not stop the job, by a fixed name.</summary>
    public Dictionary<string, long> Warnings { get; init; } = [];

    /// <summary>A fixed sentence about a stop, a retry or a cancel. Never an exception's text.</summary>
    public string? Message { get; init; }

    public static TenantImportResponse From(string handle, TenantImportJob job) => new()
    {
        Id = job.Id,
        Handle = handle,
        State = job.State.ToString(),
        Phase = job.Phase.ToString(),
        File = job.File,
        EnableWorkflows = job.EnableWorkflows,
        ImportMembers = job.ImportMembers,
        Consistent = job.Consistent,
        CreatedAt = job.CreatedAt,
        UpdatedAt = job.UpdatedAt,
        FinishedAt = job.FinishedAt,
        RowsDone = job.Sources.Sum(s => s.Done),
        RowsTotal = job.Sources.Sum(s => s.Total),
        Sources = [.. job.Sources.Select(s => new TenantImportSourceStatus
        {
            Name = s.Name, Total = s.Total, Done = s.Done, PartsDone = s.PartsDone, PartsTotal = s.PartsTotal, Finished = s.Finished,
        })],
        WillSkip = [.. job.WillSkip.Select(s => new TenantImportSkipStatus { Source = s.Source, Rows = s.Rows, Reason = s.Reason })],
        SkippedRunning = job.Sources.Where(s => s.SkippedRunning > 0).ToDictionary(s => s.Name, s => s.SkippedRunning),
        Warnings = new Dictionary<string, long>(job.Warnings),
        Message = job.Message,
    };
}

internal sealed class TenantImportSourceStatus
{
    public string Name { get; init; } = string.Empty;
    public long Total { get; init; }
    public long Done { get; init; }
    public int PartsDone { get; init; }
    public int PartsTotal { get; init; }
    public bool Finished { get; init; }
}

internal sealed class TenantImportSkipStatus
{
    public string Source { get; init; } = string.Empty;
    public long Rows { get; init; }
    public string Reason { get; init; } = string.Empty;
}
