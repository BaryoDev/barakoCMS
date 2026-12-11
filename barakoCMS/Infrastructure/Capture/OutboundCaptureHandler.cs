using System.Buffers;
using System.Net;
using System.Text;
using barakoCMS.Core.Interfaces;
using barakoCMS.Infrastructure.Connectors;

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
/// slug there is no capture to find, and the call goes through unchanged.
/// </para>
/// <para>
/// What is kept: the method, the host with a port that is not the default, the path, the headers, and the start of the
/// body. Not the query, which is where a token goes, and not the user info of the address. A header whose name reads as a
/// credential (an authorization, a cookie, a signature, an API key) is left out whole. A credential written into the path
/// itself has no name to be found by and is kept as written, which is what the webhook address of some providers is.
/// </para>
/// <para>
/// What it costs a real tenant's request: one read of an <see cref="AsyncLocal{T}"/> and one more call down the chain.
/// Nothing is allocated, and the handlers behind it are the same, in the same order.
/// </para>
/// </remarks>
internal sealed class OutboundCaptureHandler(OutboundCaptureRegistry registry) : DelegatingHandler
{
    /// <summary>The kind of item a captured request is kept as, the same as a request a connector sends.</summary>
    internal const string Kind = "request";

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
        LiveRun() is { } state ? CaptureAsync(state, request, cancellationToken) : base.SendAsync(request, cancellationToken);

    protected override HttpResponseMessage Send(HttpRequestMessage request, CancellationToken cancellationToken) =>
        LiveRun() is { } state ? Capture(state, request, cancellationToken) : base.Send(request, cancellationToken);

    /// <summary>
    /// The capture of the run this call belongs to, or null when it belongs to none. A mark whose run has ended is no
    /// mark: a timer, a loop or a singleton's refresh task made while a run was live keeps a copy of the mark for good, and
    /// a real tenant's request from it must go through. The slug is unique to its run and the run's capture is removed
    /// when it ends, so a run that is gone has no capture to find.
    /// </summary>
    /// <remarks>
    /// What this leaves open: work a run starts and does not await can outlive it, and from then on its calls are real.
    /// An action that says <see cref="barakoCMS.Features.Workflows.IWorkflowAction.SafeInConfigTest"/> has to
    /// await everything it sends.
    /// </remarks>
    private CaptureState? LiveRun() => ScratchRunMark.Slug is { } slug ? registry.Find(slug) : null;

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
            ["headers"] = Headers(request),
            ["body"] = body,
        });

        return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent([]), RequestMessage = request };
    }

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
