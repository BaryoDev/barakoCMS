using barakoCMS.Infrastructure.Jobs;
using FastEndpoints;

namespace barakoCMS.Features.Tenants.Imports;

/// <summary>Runs a <see cref="TenantImportJob"/> on the job queue.</summary>
internal sealed class TenantImportCommand : ICommand
{
    /// <summary>The Marten tenant id of the handle the import writes into, which is its partition.</summary>
    public string TenantId { get; set; } = string.Empty;

    public Guid JobId { get; set; }
}

/// <remarks>
/// Built from the root container on a worker. It works for a bounded slice and queues itself again when work is left, so
/// no run is held past the queue's lease. A failure is thrown, so the queue retries it with backoff and the job goes on from
/// its last closed chunk. The queue also counts a run it cancelled at the lease as a failed attempt, so that is noted on the
/// job too. What it records on the job, and what it throws, is a fixed sentence: the queue stores a handler's exception as
/// the job's last error and logs it, and the text of an exception from Marten, Npgsql, the JSON reader or the zip reader can
/// quote a row of the archive. The log line holds the type name only.
/// </remarks>
internal sealed class TenantImportCommandHandler(
    TenantImportRunner runner,
    TenantImportService service,
    IConfiguration configuration,
    ILogger<TenantImportCommandHandler> logger) : ICommandHandler<TenantImportCommand>
{
    public async Task ExecuteAsync(TenantImportCommand command, CancellationToken ct)
    {
        try
        {
            if (await runner.RunAsync(command.TenantId, command.JobId, TenantImportRunner.SliceBudget(configuration), ct))
            {
                await service.QueueAsync(command.TenantId, command.JobId, delay: null, ct);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // The lease ran out or the host is stopping. The queue counts that as a failed attempt, and the token is
            // spent, so the note is written without it.
            logger.LogWarning("Tenant import {JobId} was cancelled before its run ended and will be retried or given up", command.JobId);
            await NoteAsync(command);
            throw;
        }
        catch (Exception e)
        {
            logger.LogError("Tenant import {JobId} failed in a run ({Error}) and will be retried or given up", command.JobId, e.GetType().Name);
            await NoteAsync(command);

            // Never the exception itself: only a fixed one reaches the queue.
            throw new TenantImportRetryException();
        }
    }

    /// <summary>
    /// Best effort: a note that cannot be written must not hide the failure the queue retries on. It is written without the
    /// run's token, which is spent when the lease ran out.
    /// </summary>
    private async Task NoteAsync(TenantImportCommand command)
    {
        try
        {
            await runner.NoteFailureAsync(
                command.TenantId, command.JobId, JobOptions.FromConfiguration(configuration).MaxAttempts, CancellationToken.None);
        }
        catch (Exception noteError) when (noteError is not OperationCanceledException)
        {
            logger.LogWarning("Tenant import {JobId} could not record its failure: {Error}", command.JobId, noteError.GetType().Name);
        }
    }
}
