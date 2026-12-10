namespace BarakoCMS.AI;

/// <summary>Where the start step has got to for this host. Semantic search ranks in the database only on <see cref="Ready"/>.</summary>
internal enum VectorSearchState
{
    /// <summary>The start step has not finished its first look, or the module is off. Search ranks in the application.</summary>
    NotStarted,

    /// <summary>
    /// The database cannot rank: no pgvector, one older than 0.8.0, a schema name the step will not put in a
    /// statement, or a start that failed. Search ranks in the application, as it did before pgvector.
    /// </summary>
    Unavailable,

    /// <summary>The table for this dimension exists with a column of another length. It is left alone and search ranks in the application.</summary>
    DimensionMismatch,

    /// <summary>The table exists and old embeddings are being copied in. New entries are written to it, search still ranks in the application.</summary>
    Converting,

    /// <summary>The table holds every embedding that was stored when it was made, and search ranks in the database.</summary>
    Ready,
}

/// <summary>What the last backfill read and did, for the log and for tests.</summary>
/// <param name="Scanned">Stored embeddings read.</param>
/// <param name="Converted">Rows added to the table.</param>
/// <param name="OtherLength">Embeddings left out because their length is not the configured dimension.</param>
/// <param name="Batches">Statements run.</param>
internal sealed record BackfillResult(long Scanned, long Converted, long OtherLength, int Batches)
{
    public static BackfillResult None { get; } = new(0, 0, 0, 0);

    public BackfillResult Add(BackfillResult other) =>
        new(Scanned + other.Scanned, Converted + other.Converted, OtherLength + other.OtherLength, Batches + other.Batches);
}

/// <summary>
/// The answer to "may this host rank in the database", set by <see cref="VectorStartup"/> and read by the
/// search and index endpoints. One per host.
/// </summary>
internal sealed class VectorSearch
{
    private sealed record Snapshot(VectorSearchState State, VectorSql? Sql);

    private volatile Snapshot _current = new(VectorSearchState.NotStarted, null);
    private readonly TaskCompletionSource _settled = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public VectorSearchState State => _current.State;

    /// <summary>True only on <see cref="VectorSearchState.Ready"/>: the one state that ranks in the database.</summary>
    public bool IsReady => State == VectorSearchState.Ready;

    /// <summary>The statements to write with: the table's, while it converts and once it is ready, else null. One read of the state.</summary>
    internal VectorSql? WritableSql => _current is { State: VectorSearchState.Converting or VectorSearchState.Ready } c ? c.Sql : null;

    /// <summary>The statements to rank with: the table's once it is ready, else null. One read of the state.</summary>
    internal VectorSql? ReadySql => _current is { State: VectorSearchState.Ready } c ? c.Sql : null;

    /// <summary>What the last start step's backfill did.</summary>
    internal BackfillResult Backfill { get; private set; } = BackfillResult.None;

    /// <summary>Completes when the start step has finished with any outcome, the index build included.</summary>
    public Task Settled => _settled.Task;

    internal void Set(VectorSearchState state, VectorSql? sql = null) => _current = new Snapshot(state, sql);

    internal void SetBackfill(BackfillResult result) => Backfill = result;

    internal void Settle() => _settled.TrySetResult();
}
