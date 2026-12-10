using barakoCMS.Infrastructure.Auth;
using barakoCMS.Modules;
using FastEndpoints;
using Marten;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Options;

namespace BarakoCMS.AI.Features;

/// <summary>
/// POST /api/ai/reindex: index every Published, Public entry of one content type, or of every content type of the
/// tenant, in the background.
/// </summary>
/// <remarks>
/// Answers 202 with the job and a link to read it. The job walks entries by id in batches that each commit with their
/// cursor, so it indexes none twice, and a stopped job goes on from where it stopped. An entry created or published at an id
/// the job has already passed is not read. One reindex runs
/// per tenant: a request for what the running job already does is answered with that job (200, <c>joined</c>), and a
/// request for anything else is refused with 409. It writes the same vectors as <c>POST /api/ai/index/{type}</c>, which
/// stays as the quick form for the first 500 entries of a type.
/// </remarks>
internal sealed class StartReindexEndpoint(IDocumentSession session, IEmbeddingClient embed, TimeProvider clock)
    : Endpoint<StartReindexRequest, ReindexJobResponse>
{
    private const int MaxTypeLength = 100;

    public override void Configure()
    {
        Post("/api/ai/reindex");
        Definition.RequireCapability(AiCapabilities.ManageSearchIndex, AiCapabilities.Defaults.LegacyRoles);
        Description(b => b
            .Produces<ReindexJobResponse>(StatusCodes.Status202Accepted)
            .Produces<ReindexJobResponse>(StatusCodes.Status200OK));
    }

    public override async Task HandleAsync(StartReindexRequest req, CancellationToken ct)
    {
        if (!embed.IsConfigured)
        {
            AddError("No embedding backend is configured, so nothing can be indexed.");
            await Send.ErrorsAsync(503, ct);
            return;
        }

        if (req.Type is not null && string.IsNullOrWhiteSpace(req.Type))
        {
            // A type that is there and blank is most likely an empty variable. Leaving it out is how to ask for every type.
            AddError(r => r.Type, "The type is empty. Leave it out to reindex every content type.");
            await Send.ErrorsAsync(400, ct);
            return;
        }

        var type = req.Type?.Trim();
        if (type is { Length: > MaxTypeLength })
        {
            AddError(r => r.Type, $"The type is at most {MaxTypeLength} characters.");
            await Send.ErrorsAsync(400, ct);
            return;
        }

        User.TryGetUserId(out var userId);
        ReindexRunner.StartResult started;
        try
        {
            started = await ReindexRunner.StartAsync(
                session, type, userId, Resolve<IOptions<AiOptions>>().Value.EmbeddingModel, clock, ct);
        }
        catch (barakoCMS.Core.AmbiguousContentTypeException ambiguous)
        {
            AddError(ambiguous.Message);
            await Send.ErrorsAsync(400, ct);
            return;
        }

        switch (started.Outcome)
        {
            case ReindexRunner.StartOutcome.UnknownType:
                await Send.NotFoundAsync(ct);
                break;
            case ReindexRunner.StartOutcome.Busy:
                AddError($"A reindex of {started.Job!.ContentType ?? "every content type"} is running. Read it at /api/ai/reindex/{started.Job.Id}, and start this one when it is done.");
                await Send.ErrorsAsync(409, ct);
                break;
            case ReindexRunner.StartOutcome.Joined:
                await Send.ResponseAsync(ReindexJobResponse.From(started.Job!, joined: true), 200, ct);
                break;
            default:
                HttpContext.Response.Headers.Location = $"/api/ai/reindex/{started.Job!.Id}";
                await Send.ResponseAsync(ReindexJobResponse.From(started.Job), 202, ct);
                break;
        }
    }
}
