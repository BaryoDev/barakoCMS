using barakoCMS.Features.Tenants.TenantDocuments;
using barakoCMS.Infrastructure.Multitenancy;
using Marten;

namespace barakoCMS.Features.Tenants.Imports;

internal sealed partial class TenantImportRunner
{
    /// <summary>
    /// Writes the rows chunk by chunk, in the job's order of sources, until every source is finished or the slice is spent,
    /// then moves the job to the activate phase.
    /// </summary>
    /// <returns>True when every row is in and the job is in the activate phase. False when the slice ran out first.</returns>
    private async Task<bool> WriteAsync(Run run, CancellationToken ct)
    {
        while (run.Job.Sources.FirstOrDefault(s => !s.Finished) is { } next)
        {
            if (run.OutOfTime)
            {
                return false;
            }

            run.Job = await WriteChunkAsync(run, next.Name, ct);
            run.Units++;
            run.Chunks++;
            if (AfterChunk is { } hook)
            {
                await hook(run.Chunks);
            }
        }

        run.Job = await UpdateAsync(run.Slug, run.Job.Id, (_, j) => { j.Phase = TenantImportPhase.Activate; return Task.CompletedTask; }, ct);
        return true;
    }

    /// <summary>
    /// One chunk's transaction. The session loads the job itself, stages the chunk's rows and advances that same instance, and
    /// one save commits the rows and the cursor together. A save refused for the job's version is read again once: a job that
    /// is now cancelled or gone ends the run quietly, and any other write is tried again from the stored cursor, then fails.
    /// </summary>
    private async Task<TenantImportJob> WriteChunkAsync(Run run, string sourceName, CancellationToken ct)
    {
        for (var attempt = 0; ; attempt++)
        {
            await using var session = store.LightweightSession(TenantScopes.TenantIdFor(run.Slug));

            // Marten logs a failed statement with the database's own text, which can quote the line that failed.
            session.Logger = TenantImportQuietLogger.Instance;
            try
            {
                var job = await session.LoadAsync<TenantImportJob>(run.Job.Id, ct);
                if (job is not { State: TenantImportState.Running })
                {
                    throw new TenantImportCancelledException();
                }

                await StageChunkAsync(run, session, job, job.Sources.First(s => s.Name == sourceName), ct);
                job.UpdatedAt = clock.GetUtcNow();
                session.Store(job);
                if (BeforeChunkSave is { } hook)
                {
                    await hook();
                }

                await session.SaveChangesAsync(ct);
                return job;
            }
            catch (Exception e) when (ConcurrencyConflict.Is(e))
            {
                if (await LoadAsync(run.Slug, run.Job.Id, ct) is not { State: TenantImportState.Running })
                {
                    throw new TenantImportCancelledException();
                }

                if (attempt > 0)
                {
                    throw new TenantImportStopException(TenantImportMessages.Conflict);
                }
            }
            catch (Exception e) when (TenantImportFailures.IsForeign(e, ct))
            {
                logger.LogWarning("Tenant import {JobId} could not write a chunk ({Error})", run.Job.Id, e.GetType().Name);
                throw TenantImportFailures.Classify(e);
            }
        }
    }

    /// <summary>
    /// Reads the open part of <paramref name="progress"/> from its cursor, hands each line to the writer on the chunk's session
    /// and advances the cursor on <paramref name="job"/>. The chunk ends at <c>BatchSize</c> rows or <c>PartMaxBytes</c> bytes,
    /// or at the end of the part, where the part's rows, bytes and SHA-256 have to equal the manifest's.
    /// </summary>
    private async Task StageChunkAsync(
        Run run, IDocumentSession session, TenantImportJob job, TenantImportSourceProgress progress, CancellationToken ct)
    {
        var (source, policy, listed) = run.Resolved[progress.Name];
        var part = listed.Parts[progress.PartsDone];
        try
        {
            var reader = ReaderFor(run, progress, part);
            await ReadChunkAsync(run, session, job, progress, (source, policy, part), reader, ct);
        }
        catch
        {
            // The reader is ahead of what the job holds, so the next chunk opens the part again from the stored cursor.
            run.DropPart();
            throw;
        }
    }

    /// <summary>
    /// The reader of the part the chunk continues, kept from the last chunk of this run when it stopped exactly at the
    /// cursor the job holds, so the part is hashed and parsed once however many chunks it takes. Otherwise (the first chunk
    /// of a run, after a crash, or after a chunk that did not commit) the part is opened and the rows before the cursor are
    /// skipped, which reads and hashes them once.
    /// </summary>
    private TenantImportPartReader ReaderFor(Run run, TenantImportSourceProgress progress, TenantImportManifest.Part part)
    {
        if (run.OpenPart is { } kept && kept.Source == progress.Name && kept.Part == progress.PartsDone && kept.Reader.Rows == progress.RowsInPart)
        {
            return kept.Reader;
        }

        run.DropPart();
        var reader = TenantImportPartReader.Open(run.Zip, part.Path, part.Bytes!.Value, run.Limits.PartMaxBytes);
        run.OpenPart = (progress.Name, progress.PartsDone, reader);
        reader.Skip(progress.RowsInPart);
        AfterPartOpen?.Invoke(progress.RowsInPart);
        return reader;
    }

    /// <summary>
    /// True when a chunk of files has taken what it may: the entries it opened add up to the part limit, or the slice is out of time after
    /// at least one file. A chunk of rows that are not files is never full by this rule.
    /// </summary>
    private static bool FilesFull(TenantImportFileChunk? files, long rows, Run run) =>
        files is not null && (files.Bytes >= run.Limits.PartMaxBytes || (rows > 0 && run.Clock.Elapsed >= run.Budget));

    private async Task ReadChunkAsync(
        Run run, IDocumentSession session, TenantImportJob job, TenantImportSourceProgress progress,
        (TenantRowSource Source, TenantImportPolicy Policy, TenantImportManifest.Part Part) target,
        TenantImportPartReader reader, CancellationToken ct)
    {
        var (source, policy, part) = target;
        var (rows, skipped, startBytes, ended) = (0L, 0L, reader.Bytes, false);
        var chunk = new TenantImportChunk();
        var actor = PrincipalOf(job);
        var entries = TenantImportEntryStreams.IsEntries(source);

        // The scope of the file store lives as long as the chunk. The store commits on its own session, so the chunk's commit holds the job only.
        using var files = TenantImportFiles.IsFiles(source) ? new TenantImportFileChunk(fileHost, run.Slug, run.Zip, run.FileEntries) : null;
        chunk.Files = files;
        while (rows < run.Limits.BatchSize && !TenantImportEntryStreams.IsFull(entries, reader.Bytes - startBytes, run.Limits.PartMaxBytes)
               && !FilesFull(files, rows, run))
        {
            ct.ThrowIfCancellationRequested();
            if (!reader.TryRead(out var json))
            {
                ended = true;
                break;
            }

            if (reader.Rows > part.Rows)
            {
                throw new TenantImportStopException(TenantImportMessages.Changed);
            }

            var line = new TenantImportLine(session, run.Slug, source, policy, job.EnableWorkflows, job.Id, job.Warnings, run.Inventory!.ExportPolicyOf(source), json, chunk, actor);
            skipped += await writer.WriteAsync(line, ct) == TenantImportLineResult.SkippedRunning ? 1 : 0;
            rows++;
        }

        // A chunk that stops exactly at the last row has not seen the end yet: nothing may follow it.
        if (!ended && reader.Rows >= part.Rows)
        {
            if (reader.TryRead(out _))
            {
                throw new TenantImportStopException(TenantImportMessages.Changed);
            }

            ended = true;
        }

        progress.Done += rows;
        progress.RowsInPart += rows;
        progress.SkippedRunning += skipped;
        if (ended)
        {
            ClosePart(reader, part, progress);
            run.DropPart();
            if (files is not null && progress.Finished)
            {
                TenantImportFiles.CountUnreferenced(job.Warnings, run.FileEntries.Count, progress.Done);
            }
        }
    }

    /// <summary>
    /// The end of a part: its rows, bytes and the SHA-256 of every byte read since its start (the skipped ones too) equal the
    /// manifest's. The pass that parses is the pass that is hashed, so a file changed after the verify phase cannot make a
    /// completed job.
    /// </summary>
    private static void ClosePart(TenantImportPartReader reader, TenantImportManifest.Part part, TenantImportSourceProgress progress)
    {
        if (reader.Rows != part.Rows || reader.Bytes != part.Bytes || !string.Equals(reader.Sha256, part.Sha256, StringComparison.Ordinal))
        {
            throw new TenantImportStopException(TenantImportMessages.Changed);
        }

        progress.PartsDone++;
        progress.RowsInPart = 0;
        progress.Finished = progress.PartsDone >= progress.PartsTotal;
    }
}
