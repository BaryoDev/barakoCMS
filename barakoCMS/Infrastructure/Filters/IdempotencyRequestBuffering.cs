using Microsoft.AspNetCore.Http;

namespace barakoCMS.Infrastructure.Filters;

/// <summary>
/// Makes the body of a keyed write rewindable, so <see cref="IdempotencyFilter"/> can hash it after
/// FastEndpoints has already read it for binding, and lets that write finish when its caller hangs up.
/// </summary>
/// <remarks>
/// <para>
/// Only buffering is switched on here, not the hash. The hash waits for the pre-processor, which runs
/// after authentication, so an unauthenticated body is never read for this. The body is still bounded
/// by <c>RequestLimits:MaxBodyBytes</c>, and the buffer spills to disk past a small size.
/// </para>
/// <para>
/// A keyed write cancelled halfway cannot say whether it was stored, and its key can be neither
/// completed nor released safely: releasing the key of a stored write lets the resend store it twice.
/// Detached from the connection it runs to its own answer, which the resend then gets. The token is
/// swapped before FastEndpoints reads it, because that is the one it hands to the endpoint and the
/// processors.
/// </para>
/// </remarks>
internal sealed class IdempotencyRequestBuffering(RequestDelegate next)
{
    public Task InvokeAsync(HttpContext context) =>
        IdempotencyFilter.IsKeyedWrite(context.Request) ? RunToItsEndAsync(context) : next(context);

    private async Task RunToItsEndAsync(HttpContext context)
    {
        context.Request.EnableBuffering();

        var connection = context.RequestAborted;
        context.RequestAborted = CancellationToken.None;
        try
        {
            await next(context);
        }
        finally
        {
            context.RequestAborted = connection;
        }
    }
}
