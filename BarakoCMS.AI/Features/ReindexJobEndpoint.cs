using barakoCMS.Infrastructure.Auth;
using FastEndpoints;
using Marten;

namespace BarakoCMS.AI.Features;

internal sealed class ReindexJobRequest
{
    /// <summary>The <c>id</c> that <c>POST /api/ai/reindex</c> answered with.</summary>
    public string Id { get; set; } = string.Empty;
}

/// <summary>GET /api/ai/reindex/{id}: how far a reindex job got. An id that is unknown, not a guid, or another tenant's answers the same 404.</summary>
internal sealed class ReindexJobEndpoint(IQuerySession session) : Endpoint<ReindexJobRequest, ReindexJobResponse>
{
    public override void Configure()
    {
        Get("/api/ai/reindex/{id}");
        Definition.RequireCapability(AiCapabilities.ManageSearchIndex, AiCapabilities.Defaults.LegacyRoles);
    }

    public override async Task HandleAsync(ReindexJobRequest req, CancellationToken ct)
    {
        if (!Guid.TryParse(req.Id, out var id) || await session.LoadAsync<ReindexJob>(id, ct) is not { } job)
        {
            await Send.NotFoundAsync(ct);
            return;
        }

        await Send.ResponseAsync(ReindexJobResponse.From(job), cancellation: ct);
    }
}
