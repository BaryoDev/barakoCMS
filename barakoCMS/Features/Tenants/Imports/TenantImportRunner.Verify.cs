using barakoCMS.Features.Tenants.TenantDocuments;

namespace barakoCMS.Features.Tenants.Imports;

internal sealed partial class TenantImportRunner
{
    /// <summary>
    /// Reads every part of every written source once, in the job's order, and compares rows, bytes and SHA-256 with the
    /// manifest and each line with the line cap. Nothing is written, so a damaged archive is found before the first row is,
    /// and the handle is left claimed and empty. The parts verified so far are on the job, so a run resumes here.
    /// </summary>
    /// <returns>True when every part is verified and the job is in the write phase. False when the slice ran out first.</returns>
    private async Task<bool> VerifyAsync(Run run, CancellationToken ct)
    {
        var parts = OrderedParts(run);
        for (var i = run.Job.VerifiedParts; i < parts.Count; i++)
        {
            if (run.OutOfTime)
            {
                return false;
            }

            VerifyPart(run, parts[i], ct);
            var verified = i + 1;
            run.Job = await UpdateAsync(run.Slug, run.Job.Id, (_, j) => { j.VerifiedParts = verified; return Task.CompletedTask; }, ct);
            run.Units++;
        }

        run.Job = await UpdateAsync(run.Slug, run.Job.Id, (_, j) =>
        {
            j.Phase = TenantImportPhase.Write;

            // A source with no part has no chunk to close it.
            foreach (var empty in j.Sources.Where(s => s.PartsTotal == 0))
            {
                empty.Finished = true;
                if (run.Resolved[empty.Name].Source.Name == CoreTenantImportPolicies.StoredFileSource)
                {
                    TenantImportFiles.CountUnreferenced(j.Warnings, run.FileEntries.Count, 0);
                }
            }

            // Entries of an archive whose manifest lists no StoredFile source are named by no row either. A job that was planned to skip
            // the files (the manifest lists them) does not read the entries and counts nothing.
            if (run.FilesImportable && run.Manifest!.Sources.All(s => s.Name != CoreTenantImportPolicies.StoredFileSource))
            {
                TenantImportFiles.CountUnreferenced(j.Warnings, run.FileEntries.Count, 0);
            }

            return Task.CompletedTask;
        }, ct);
        return true;
    }

    /// <summary>The parts of the written sources, in the order of the job's sources and then of the manifest's parts.</summary>
    private static List<TenantImportManifest.Part> OrderedParts(Run run) =>
        [.. run.Job.Sources.SelectMany(s => run.Resolved[s.Name].Listed.Parts)];

    private static void VerifyPart(Run run, TenantImportManifest.Part part, CancellationToken ct)
    {
        try
        {
            using var reader = TenantImportPartReader.Open(run.Zip, part.Path, part.Bytes!.Value, run.Limits.PartMaxBytes);
            while (reader.TryRead(out _))
            {
                ct.ThrowIfCancellationRequested();
            }

            if (reader.Rows != part.Rows || reader.Bytes != part.Bytes || !string.Equals(reader.Sha256, part.Sha256, StringComparison.Ordinal))
            {
                throw new TenantImportStopException(TenantImportMessages.Changed);
            }
        }
        catch (TenantImportPartException)
        {
            throw new TenantImportStopException(TenantImportMessages.Changed);
        }
    }
}
