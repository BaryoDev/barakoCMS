using barakoCMS.Modules;
using FastEndpoints;
using Marten;

namespace BarakoCMS.Import.Features.ImportJobStatus;

/// <summary>GET /api/import/jobs/{id}: how far a background import got, and which rows it refused.</summary>
/// <remarks>
/// Only the user who started the job reads it, in the tenant it ran in. An id that is unknown, not a
/// guid, another user's or another tenant's answers the same 404, so a caller cannot tell which of
/// them it holds. No permission on the content type is asked: a user who lost the right to create
/// still sees that the job stopped, and why.
/// </remarks>
internal sealed class Endpoint(IDocumentSession session) : Endpoint<Request, JobResponse>
{
    public override void Configure() => Get("/api/import/jobs/{id}");

    public override async Task HandleAsync(Request req, CancellationToken ct)
    {
        if (!User.TryGetUserId(out var userId) || userId == Guid.Empty || !Guid.TryParse(req.Id, out var id)
            || await session.LoadAsync<ImportJob>(id, ct) is not { } job || job.OwnerUserId != userId)
        {
            await Send.NotFoundAsync(ct);
            return;
        }

        await Send.ResponseAsync(new JobResponse
        {
            Id = job.Id,
            State = job.State.ToString(),
            ContentType = job.ContentType,
            DataRows = job.DataRows,
            SkippedBlankRows = job.SkippedBlankRows,
            RowsDone = job.Created + job.Failed,
            Created = job.Created,
            Failed = job.Failed,
            Errors = job.Errors,
            ErrorsTruncated = job.Failed > job.Errors.Count,
            Message = job.Message,
            StartedAt = job.CreatedAt,
            UpdatedAt = job.UpdatedAt,
            FinishedAt = job.FinishedAt,
        }, cancellation: ct);
    }
}
