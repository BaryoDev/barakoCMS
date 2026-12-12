using barakoCMS.Infrastructure.Caching;
using barakoCMS.Infrastructure.Security;
using FastEndpoints;

namespace barakoCMS.Features.Workflows.Callbacks.Receive;

internal sealed class Response
{
    public bool Received { get; set; }
}

/// <summary>
/// POST /api/workflow-callbacks/{tenant}/{id}: an outside service answers a Request step that handed its
/// work off, and the run resumes at the next step.
/// </summary>
/// <remarks>
/// <para>
/// Anonymous. The id is the credential: 32 random bytes the step minted for one send, held only as a
/// SHA-256. The tenant is the one in the address, and the lookup reads that tenant's partition.
/// </para>
/// <para>
/// A first call answers 200 and a repeat answers 200 and changes nothing, so a sender retrying after a lost
/// response stops. An id that was never minted, is another tenant's, has run out, was voided by a retried
/// send or belongs to a run that was stopped answers the same empty 404. A body over 64 KB answers 413, a
/// body that is not JSON where the step reads outputs from it answers 400, and an output that is missing,
/// too long or holds the id answers 422. In each of those the run keeps waiting and the call can be made
/// again. Busy answers 503.
/// </para>
/// <para>
/// The body is read by hand, up to the limit, and never bound, so a body that is not JSON reaches the
/// step's own check and not a binder's error. It is never stored whole, and neither is the id.
/// </para>
/// </remarks>
[barakoCMS.Infrastructure.Filters.NoIdempotentReplay]
[barakoCMS.Infrastructure.Filters.ReadsOwnIdempotencyKey]
internal sealed class Endpoint(CallbackReceiver receiver) : EndpointWithoutRequest<Response>
{
    public override void Configure()
    {
        Post(barakoCMS.Infrastructure.Logging.SecretRoutes.Callback);
        AllowAnonymous();
        Options(x => x.RequireRateLimiting(RateLimitSetup.WorkflowCallbackPolicy));
        Description(b => b
            .Produces<Response>(200)
            .Produces(400)
            .Produces(404)
            .Produces(413)
            .Produces(422)
            .Produces(429)
            .Produces(503)
            .WithTags("Workflows"));
        Summary(s =>
        {
            s.Summary = "Resume a waiting workflow run from a callback.";
            s.Description = "The one-time address of a Request step's send. The first valid post resumes the run and a repeat answers 200.";
        });
    }

    public override async Task HandleAsync(CancellationToken ct)
    {
        DeliveryCache.NoStore(HttpContext);

        var body = await ReadBodyAsync(ct);
        if (body is null)
        {
            await Send.StringAsync(
                $"The body is larger than {CallbackReceiver.MaxBodyBytes} bytes.", StatusCodes.Status413PayloadTooLarge, cancellation: ct);
            return;
        }

        var answer = await receiver.ReceiveAsync(Route<string>("tenant"), Route<string>("id"), body, ct);

        switch (answer.Status)
        {
            case CallbackStatus.Received:
            case CallbackStatus.AlreadyReceived:
                await Send.OkAsync(new Response { Received = true }, ct);
                return;

            case CallbackStatus.BadBody:
                await Send.StringAsync(answer.Problem!, StatusCodes.Status400BadRequest, cancellation: ct);
                return;

            case CallbackStatus.OutputRefused:
                await Send.StringAsync(answer.Problem!, StatusCodes.Status422UnprocessableEntity, cancellation: ct);
                return;

            case CallbackStatus.Busy:
                HttpContext.Response.Headers.RetryAfter = "1";
                await Send.StringAsync("Try again.", StatusCodes.Status503ServiceUnavailable, cancellation: ct);
                return;

            default:
                await Send.NotFoundAsync(ct);
                return;
        }
    }

    /// <returns>The body, or null when it is larger than <see cref="CallbackReceiver.MaxBodyBytes"/>.</returns>
    private async Task<byte[]?> ReadBodyAsync(CancellationToken ct)
    {
        var request = HttpContext.Request;
        if (request.ContentLength > CallbackReceiver.MaxBodyBytes) return null;

        using var held = new MemoryStream();
        var chunk = new byte[8192];

        while (true)
        {
            var read = await request.Body.ReadAsync(chunk, ct);
            if (read == 0) return held.ToArray();

            held.Write(chunk, 0, read);
            if (held.Length > CallbackReceiver.MaxBodyBytes) return null;
        }
    }
}
