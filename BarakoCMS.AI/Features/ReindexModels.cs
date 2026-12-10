namespace BarakoCMS.AI.Features;

/// <summary>The body of <c>POST /api/ai/reindex</c>.</summary>
internal sealed class StartReindexRequest
{
    /// <summary>The content type to reindex. Leave it out to reindex every content type of the tenant.</summary>
    public string? Type { get; set; }
}

/// <summary>How far a reindex job got.</summary>
internal sealed class ReindexJobResponse
{
    public Guid Id { get; set; }

    /// <summary><c>Queued</c>, <c>Running</c>, <c>Completed</c> or <c>Failed</c>.</summary>
    public string State { get; set; } = string.Empty;

    /// <summary>The content type the job was asked for, or null when it reindexes every type.</summary>
    public string? ContentType { get; set; }

    /// <summary>The embedding model the host was configured with when the job started.</summary>
    public string Model { get; set; } = string.Empty;

    /// <summary>Published, Public entries the job was going to read when it started. A guide: entries made since are read only when their id is after the job's cursor.</summary>
    public int Total { get; set; }

    /// <summary>Entries embedded and stored so far.</summary>
    public int Indexed { get; set; }

    /// <summary>Entries not stored: the entry has no public text, the backend gave no vector, or the entry stopped being visible first.</summary>
    public int Skipped { get; set; }

    /// <summary>True when an earlier job of this tenant was still running and is the one answered.</summary>
    public bool Joined { get; set; }

    public string? Message { get; set; }

    public DateTimeOffset StartedAt { get; set; }

    public DateTimeOffset UpdatedAt { get; set; }

    public DateTimeOffset? FinishedAt { get; set; }

    internal static ReindexJobResponse From(ReindexJob job, bool joined = false) => new()
    {
        Id = job.Id,
        State = job.State.ToString(),
        ContentType = job.ContentType,
        Model = job.Model,
        Total = job.Total,
        Indexed = job.Indexed,
        Skipped = job.Skipped,
        Joined = joined,
        Message = job.Message,
        StartedAt = job.CreatedAt,
        UpdatedAt = job.UpdatedAt,
        FinishedAt = job.FinishedAt,
    };
}

/// <summary>Entries of one type that have a vector, under one model.</summary>
internal sealed class IndexedModel
{
    /// <summary>The model the vectors were made with, or null when the host stores no model (it ranks the stored documents in the application).</summary>
    public string? Model { get; set; }

    /// <summary>Published, Public entries with a vector under this model.</summary>
    public int Entries { get; set; }

    /// <summary>Of those, entries edited after their vector was written. They are still ranked, by the old vector.</summary>
    public int ChangedSinceIndexed { get; set; }

    public DateTimeOffset? OldestIndexedAt { get; set; }

    public DateTimeOffset? NewestIndexedAt { get; set; }
}

/// <summary>What the caller's tenant has indexed for one content type.</summary>
internal sealed class IndexStatusResponse
{
    public string Type { get; set; } = string.Empty;

    /// <summary>The embedding model the host is configured with.</summary>
    public string Model { get; set; } = string.Empty;

    /// <summary>The length of the vectors the host stores, <c>Modules:AI:EmbeddingDimensions</c>.</summary>
    public int Dimensions { get; set; }

    /// <summary>
    /// <c>database</c> when search ranks in Postgres. <c>application</c> when it ranks the stored documents in memory:
    /// the table is not ready, or the newest stored vectors are of another length than the table holds. Read from stored
    /// data, so it reflects the last index run and not a live probe of the model.
    /// </summary>
    public string Ranking { get; set; } = string.Empty;

    /// <summary>Published, Public entries of the type.</summary>
    public int Entries { get; set; }

    /// <summary>Entries with a vector, by model. One item with a null model when the host stores no model.</summary>
    public List<IndexedModel> Indexed { get; set; } = [];

    /// <summary>Entries with no vector at all.</summary>
    public int NotIndexed { get; set; }

    /// <summary>
    /// Entries whose vector was made with another model than the configured one. Search leaves them out, and answers 409
    /// only while no entry of the type has a vector of the configured model. Always 0 when the host stores no model.
    /// </summary>
    public int OtherModel { get; set; }

    /// <summary>The tenant's latest reindex job, whatever it covered, or null when it never ran one.</summary>
    public ReindexJobResponse? Job { get; set; }
}
