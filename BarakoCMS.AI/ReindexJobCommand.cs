using barakoCMS.Infrastructure.Jobs;
using FastEndpoints;
using Marten;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace BarakoCMS.AI;

/// <summary>Runs a <see cref="ReindexJob"/> on the job queue.</summary>
internal sealed class ReindexJobCommand : ICommand
{
    public string TenantId { get; set; } = string.Empty;

    public Guid JobId { get; set; }
}

/// <remarks>
/// Built from the root container on a worker, so it takes the embedding client from a scope of its own and opens a
/// session for the tenant the command names. It runs for a bounded slice and queues itself again when entries are
/// left, so no run is held past the queue's lease. A batch gets half the lease for the backend, so one that hangs fails
/// the run before the lease does. A failure is thrown, so the queue retries it with backoff and the job continues from
/// the entry its last committed batch reached. The queue also counts a run it cancelled at the lease as a failed
/// attempt, so that is noted on the job too.
/// </remarks>
internal sealed class ReindexJobCommandHandler(
    IServiceScopeFactory scopes,
    IDocumentStore store,
    IConfiguration configuration,
    IOptions<AiOptions> options,
    VectorSearch search,
    TimeProvider clock,
    ILogger<ReindexJobCommandHandler> logger) : ICommandHandler<ReindexJobCommand>
{
    public async Task ExecuteAsync(ReindexJobCommand command, CancellationToken ct)
    {
        using var scope = scopes.CreateScope();
        var budget = ReindexRunner.SliceBudget(configuration);
        var context = new ReindexContext(
            store, scope.ServiceProvider.GetRequiredService<IEmbeddingClient>(), search, options.Value.EmbeddingModel, clock,
            logger, ReindexRunner.DefaultBatchSize, BatchDeadline: budget);
        try
        {
            var more = await ReindexRunner.RunAsync(context, command.TenantId, command.JobId, maxBatches: null, budget, ct);
            if (more)
            {
                await ReindexRunner.QueueAsync(store, command.TenantId, command.JobId, ct);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // The lease ran out or the host is stopping. The queue counts that as a failed attempt, and the token is
            // spent, so the note is written without it.
            logger.LogWarning("Reindex job {JobId} was cancelled before its run ended and will be retried or given up", command.JobId);
            await NoteAsync(context, command, ReindexRunner.TimedOutMessage);
            throw;
        }
        catch (Exception e)
        {
            // The type only: a database error can quote an entry's values.
            logger.LogError("Reindex job {JobId} failed in a batch ({Error}) and will be retried or given up", command.JobId, e.GetType().Name);
            await NoteAsync(context, command, MessageFor(e));
            throw;
        }
    }

    private static string MessageFor(Exception failure) => failure switch
    {
        TimeoutException => ReindexRunner.TimedOutMessage,
        InvalidOperationException when failure.Message == ReindexRunner.NoVectorsMessage => ReindexRunner.NoVectorsMessage,
        _ => ReindexRunner.RetryMessage,
    };

    /// <summary>
    /// Best effort: the note must not hide the failure the queue retries on, so one that cannot be written is logged
    /// and the run's own exception goes on to the queue. It is written without the run's token, which is spent when
    /// the lease ran out.
    /// </summary>
    private async Task NoteAsync(ReindexContext context, ReindexJobCommand command, string message)
    {
        try
        {
            await ReindexRunner.NoteFailureAsync(
                context, command.TenantId, command.JobId, message, JobOptions.FromConfiguration(configuration).MaxAttempts,
                CancellationToken.None);
        }
        catch (Exception noteError)
        {
            logger.LogWarning("Reindex job {JobId} could not record its failure: {Error}", command.JobId, noteError.GetType().Name);
        }
    }
}
