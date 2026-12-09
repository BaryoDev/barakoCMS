using barakoCMS.Infrastructure.Jobs;
using FastEndpoints;
using Marten;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace BarakoCMS.Import;

/// <summary>Runs an <see cref="ImportJob"/> on the job queue.</summary>
internal sealed class ImportJobCommand : ICommand
{
    public string TenantId { get; set; } = string.Empty;

    public Guid JobId { get; set; }
}

/// <remarks>
/// Built from the root container on a worker, so it opens its own scope for the tenant the command
/// names. It runs for a bounded slice and queues itself again when rows are left, so no run is held
/// past the queue's lease. A failure is thrown, so the queue retries it with backoff and the job
/// continues from the row its last committed batch reached.
/// </remarks>
internal sealed class ImportJobCommandHandler(
    IServiceScopeFactory scopes,
    IDocumentStore store,
    IConfiguration configuration,
    ILogger<ImportJobCommandHandler> logger) : ICommandHandler<ImportJobCommand>
{
    public async Task ExecuteAsync(ImportJobCommand command, CancellationToken ct)
    {
        try
        {
            var more = await ImportRunner.RunAsync(
                scopes, store, configuration, command.TenantId, command.JobId,
                maxBatches: null, ImportRunner.SliceBudget(configuration), ct);
            if (more)
                await ImportRunner.QueueAsync(store, command.TenantId, command.JobId, delay: null, ct);
        }
        catch (Exception e) when (!ct.IsCancellationRequested)
        {
            // The type only: the message of a database error can quote a row's values. A
            // cancellation that is not the host's is the batch running past Import:MaxSeconds.
            var timedOut = e is OperationCanceledException;
            logger.LogError("Import job {JobId} failed in a batch ({Error}) and will be retried or given up", command.JobId, e.GetType().Name);
            await NoteAsync(command, timedOut, ct);
            throw;
        }
    }

    /// <summary>
    /// Best effort: the note must not hide the failure the queue retries on, so one that cannot be
    /// written is logged and the run's own exception goes on to the queue.
    /// </summary>
    private async Task NoteAsync(ImportJobCommand command, bool timedOut, CancellationToken ct)
    {
        try
        {
            await ImportRunner.NoteFailureAsync(
                store, command.TenantId, command.JobId, timedOut, JobOptions.FromConfiguration(configuration).MaxAttempts, ct);
        }
        catch (Exception noteError) when (noteError is not OperationCanceledException)
        {
            logger.LogWarning("Import job {JobId} could not record its failure: {Error}", command.JobId, noteError.GetType().Name);
        }
    }
}
