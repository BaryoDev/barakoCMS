using System.Buffers;
using System.Net;
using System.Text;
using barakoCMS.Core.Interfaces;
using barakoCMS.Infrastructure.Connectors;
using Microsoft.Extensions.Logging;

namespace barakoCMS.Infrastructure.Capture;

/// <summary>
/// The outermost handler of every client the HTTP factory builds. For a call that belongs to a scratch run it records
/// the request and answers 200 with an empty body, and never calls the handlers behind it, so the address guard does
/// not look a name up and nothing connects. For every other call it passes the request on and changes nothing.
/// </summary>
/// <remarks>
/// <para>
/// Whether a call belongs to a scratch run is read from <see cref="ScratchRunMark"/>, because a pooled handler cannot
/// see the DI scope of the code that called it. The item is kept in the capture <see cref="OutboundCaptureRegistry"/>
/// holds for that slug, so it counts against the same bounds as an email or a connector request. With no run open for the
/// slug, or for a run that has ended, there is no capture to keep it in: see <see cref="Route"/> for what the call does then.
/// </para>
/// <para>
/// What is kept: the method, the host with a port that is not the default, the path, the names of the query parameters,
/// the headers, and the start of the body. Not the values of the query, which is where a key or a token goes, and not the
/// user info or the fragment of the address. A header whose name reads as a
/// credential (an authorization, a cookie, a signature, an API key) is left out whole. A credential written into the path
/// itself has no name to be found by and is kept as written, which is what the webhook address of some providers is.
/// </para>
/// <para>
/// What it costs a real tenant's request: one read of an <see cref="AsyncLocal{T}"/> and one more call down the chain.
/// Nothing is allocated, and the handlers behind it are the same, in the same order.
/// </para>
/// </remarks>
internal sealed class OutboundCaptureHandler(OutboundCaptureRegistry registry, ILogger<OutboundCaptureHandler> logger) : DelegatingHandler
{
    /// <summary>The kind of item a captured request is kept as, the same as a request a connector sends.</summary>
    internal const string Kind = "request";

    /// <summary>
    /// How long after a run ended a call that still carries its mark is refused. Longer than the longest run plus whatever
    /// it left behind that finishes on its own (a request in flight, a retry, a task the run did not await). Past it, the
    /// work is taken to be long lived work that was created during the run, such as a timer or a refresh loop, and its
    /// calls go through as the ordinary calls they now are.
    /// </summary>
    internal static readonly TimeSpan EndedGrace = TimeSpan.FromMinutes(15);

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
        Route(request, out var state) switch
        {
            Outcome.Capture => CaptureAsync(state!, request, cancellationToken),
            Outcome.Refuse => Task.FromException<HttpResponseMessage>(Refused()),
            _ => base.SendAsync(request, cancellationToken),
        };

    protected override HttpResponseMessage Send(HttpRequestMessage request, CancellationToken cancellationToken) =>
        Route(request, out var state) switch
        {
            Outcome.Capture => Capture(state!, request, cancellationToken),
            Outcome.Refuse => throw Refused(),
            _ => base.Send(request, cancellationToken),
        };

    private enum Outcome
    {
        PassThrough,
        Capture,
        Refuse,
    }

    private static InvalidOperationException Refused() =>
        new("This request was started by a test run that has ended, and it was not sent.");

    /// <summary>
    /// What to do with a call, from the mark of the flow it is on and the run the mark names:
    /// no mark, pass through; a live run with an open capture, capture; a run that ended less than <see cref="EndedGrace"/>
    /// ago, or a live one with no capture to keep it in, refuse; a run that ended longer ago, pass through.
    /// </summary>
    /// <remarks>
    /// A refused call is not sent and is not kept. A call that passes through after the grace is real: work a run starts
    /// and does not await can outlive the run and then sends for real once the grace has passed, so an action that says
    /// <see cref="barakoCMS.Features.Workflows.IWorkflowAction.SafeInConfigTest"/> has to await everything it sends. Work
    /// created while a run is live, a timer or a loop, has its calls captured until the run ends.
    /// </remarks>
    private Outcome Route(HttpRequestMessage request, out CaptureState? state)
    {
        state = null;
        if (ScratchRunMark.Current is not { } run)
        {
            return Outcome.PassThrough;
        }

        if (run.EndedAt is null && (state = registry.Find(run.Slug)) is not null)
        {
            return Outcome.Capture;
        }

        // A run whose end was not seen ends at EndedAtUnknown, which is after any clock, so it never reaches the grace.
        if (run.EndedAt is { } ended && registry.Clock.GetUtcNow() - ended >= EndedGrace)
        {
            if (run.FirstWarning(1))
            {
                logger.LogWarning("Work created during test run {Slug} kept its context and is now treated as ordinary work: a request to {Host} was sent", run.Slug, request.RequestUri?.Host);
            }

            return Outcome.PassThrough;
        }

        if (run.FirstWarning(0))
        {
            logger.LogWarning("A request to {Host} was started by test run {Slug}, which has ended, and was not sent", request.RequestUri?.Host, run.Slug);
        }

        return Outcome.Refuse;
    }

    private async Task<HttpResponseMessage> CaptureAsync(CaptureState state, HttpRequestMessage request, CancellationToken ct)
    {
        string? body = null;
        if (request.Content is { } content)
        {
            body = await ReadAsync(content, ct);
        }

        return Answer(state, request, body);
    }

    private static HttpResponseMessage Capture(CaptureState state, HttpRequestMessage request, CancellationToken ct)
    {
        string? body = null;
        if (request.Content is { } content)
        {
            body = Read(content, ct);
        }

        return Answer(state, request, body);
    }

    private static HttpResponseMessage Answer(CaptureState state, HttpRequestMessage request, string? body)
    {
        var uri = request.RequestUri is { IsAbsoluteUri: true } absolute ? absolute : null;

        state.Add(Kind, ScratchRunMark.Slug!, new Dictionary<string, string?>
        {
            ["method"] = request.Method.Method,
            ["host"] = uri?.Authority,
            ["path"] = uri?.AbsolutePath,
            ["query"] = uri is null ? null : QueryNames(uri),
            ["headers"] = Headers(request),
            ["body"] = body,
        });

        return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent([]), RequestMessage = request };
    }

    /// <summary>What stands for a query parameter written with no <c>=</c>, whose text can be the secret itself.</summary>
    internal const string ValuelessParameter = "(no value)";

    /// <summary>What stands for a query parameter with an empty name.</summary>
    internal const string UnnamedParameter = "(no name)";

    /// <summary>
    /// The names of the query parameters, never their values: a key or a token travels in the query. A parameter with no
    /// <c>=</c> is a bare token and is counted by <see cref="ValuelessParameter"/>, with none of its text.
    /// </summary>
    private static string QueryNames(Uri uri) =>
        string.Join(", ", uri.Query.TrimStart('?')
            .Split('&', StringSplitOptions.RemoveEmptyEntries)
            .Select(pair => pair.Split('=', 2) is [var name, _]
                ? Uri.UnescapeDataString(name.Replace('+', ' ')) is { Length: > 0 } decoded ? decoded : UnnamedParameter
                : ValuelessParameter));

    /// <summary>One <c>Name: value</c> line for each header that does not read as a credential.</summary>
    private static string Headers(HttpRequestMessage request)
    {
        var lines = new List<string>();
        Add(lines, request.Headers);
        if (request.Content is { } content)
        {
            Add(lines, content.Headers);
        }

        return string.Join("\n", lines);
    }

    private static void Add(List<string> lines, IEnumerable<KeyValuePair<string, IEnumerable<string>>> headers)
    {
        foreach (var (name, values) in headers)
        {
            if (!ConnectorDeliveryRedaction.IsCredentialHeader(name))
            {
                lines.Add($"{name}: {string.Join(", ", values)}");
            }
        }
    }

    /// <summary>The first <see cref="OutboundCaptureLimits.MaxFieldBytes"/> bytes and one more, so a longer body is cut and flagged.</summary>
    private static async Task<string?> ReadAsync(HttpContent content, CancellationToken ct)
    {
        var buffer = ArrayPool<byte>.Shared.Rent(OutboundCaptureLimits.MaxFieldBytes + 1);
        try
        {
            await using var stream = await content.ReadAsStreamAsync(ct);
            var total = 0;
            while (total <= OutboundCaptureLimits.MaxFieldBytes)
            {
                var read = await stream.ReadAsync(buffer.AsMemory(total, OutboundCaptureLimits.MaxFieldBytes + 1 - total), ct);
                if (read == 0)
                {
                    break;
                }

                total += read;
            }

            return Encoding.UTF8.GetString(buffer, 0, total);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return null;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private static string? Read(HttpContent content, CancellationToken ct)
    {
        var buffer = ArrayPool<byte>.Shared.Rent(OutboundCaptureLimits.MaxFieldBytes + 1);
        try
        {
            using var stream = content.ReadAsStream(ct);
            var total = 0;
            while (total <= OutboundCaptureLimits.MaxFieldBytes)
            {
                var read = stream.Read(buffer, total, OutboundCaptureLimits.MaxFieldBytes + 1 - total);
                if (read == 0)
                {
                    break;
                }

                total += read;
            }

            return Encoding.UTF8.GetString(buffer, 0, total);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return null;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }
}
