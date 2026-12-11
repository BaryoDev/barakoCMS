using System.Text;
using barakoCMS.Core.Interfaces;
using barakoCMS.Infrastructure.Connectors;
using barakoCMS.Models;

namespace barakoCMS.Infrastructure.Capture;

/// <summary>
/// The connector sender of a scratch scope. It sends nothing, writes no delivery row and attaches no credential: a
/// request is recorded as it was composed, and what it answers is what the scope was given for it, or 200 with an
/// empty body.
/// </summary>
/// <remarks>
/// It stands before the credentials, which only the real sender attaches, and it never reads a connector's secrets,
/// so nothing it records can hold one. What a composed request can still carry is withheld: a header or a query
/// parameter under a credential's name, the user info of the address, a body field under a credential's name, a
/// value of a header the connector's grant redacts and a callback address.
/// </remarks>
internal sealed class CapturingConnectorSender(IOutboundCapture capture)
    : IConnectorSender, IConnectorFetcher, IConnectorDeliverySender, ICapturingSeam
{
    public Task<ConnectorCallResult> ProbeAsync(Connector connector, CancellationToken ct)
    {
        if (connector.DeletedAt is not null)
        {
            return Task.FromResult(Failed(ConnectorLife.DeletedRefusal(connector)));
        }

        capture.Record("request", new Dictionary<string, string?>
        {
            ["connector"] = connector.Slug,
            ["probe"] = "true",
            ["method"] = "GET",
            ["url"] = SafeUrl(connector.BaseUrl, []),
        });

        var answer = capture.ResponseFor(connector.Slug);
        return Task.FromResult(new ConnectorCallResult(IsSuccess(answer), answer.Status, 0, IsSuccess(answer) ? null : $"HTTP {answer.Status}"));
    }

    public Task<ConnectorCallResult> SendAsync(
        Connector connector, ComposedRequest request, SuccessRule rule, string? successJsonPath, CancellationToken ct) =>
        Task.FromResult(Send(connector, request, rule, successJsonPath, null));

    public Task<ConnectorCallResult> SendAsync(
        Connector connector, ComposedRequest request, SuccessRule rule, string? successJsonPath,
        ConnectorDeliveryContext delivery, CancellationToken ct) =>
        Task.FromResult(Send(connector, request, rule, successJsonPath, delivery));

    public Task<ConnectorFetchResult> FetchAsync(Connector? connector, ComposedRequest request, int maxBytes, CancellationToken ct)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(maxBytes, 1);

        if (connector is { DeletedAt: not null })
        {
            return Task.FromResult(new ConnectorFetchResult(false, null, 0, ConnectorLife.DeletedRefusal(connector), null));
        }

        if (Refusal(request) is { } refusal)
        {
            return Task.FromResult(new ConnectorFetchResult(false, null, 0, refusal, null));
        }

        Record("fetch", connector, request, null, Secrets(request, null));

        var answer = capture.ResponseFor(connector?.Slug ?? "fetch");
        var body = answer.Body ?? string.Empty;
        if (Encoding.UTF8.GetByteCount(body) > maxBytes)
        {
            return Task.FromResult(new ConnectorFetchResult(false, answer.Status, 0, $"The response was longer than {maxBytes} bytes.", null));
        }

        return Task.FromResult(IsSuccess(answer)
            ? new ConnectorFetchResult(true, answer.Status, 0, null, body)
            : new ConnectorFetchResult(false, answer.Status, 0, $"The provider answered {answer.Status}.", null));
    }

    private ConnectorCallResult Send(
        Connector connector, ComposedRequest request, SuccessRule rule, string? successJsonPath, ConnectorDeliveryContext? delivery)
    {
        if (connector.DeletedAt is not null)
        {
            return Failed(ConnectorLife.DeletedRefusal(connector));
        }

        if (Refusal(request) is { } refusal)
        {
            return Failed(refusal);
        }

        var secrets = Secrets(request, delivery?.Secrets);
        Record("request", connector, request, delivery?.RequestSlug, secrets);

        var answer = capture.ResponseFor(delivery?.RequestSlug ?? connector.Slug);
        if (!SuccessEvaluator.Succeeded(rule, answer.Status, answer.Body, successJsonPath))
        {
            return new ConnectorCallResult(false, answer.Status, 0, $"The provider answered {answer.Status} and the success rule was not met.");
        }

        if (delivery?.Capture is not { } outputs)
        {
            return new ConnectorCallResult(true, answer.Status, 0, null);
        }

        var (values, problem) = ResponseOutputs.Extract(answer.Body, outputs, secrets);
        return problem is null
            ? new ConnectorCallResult(true, answer.Status, 0, null) { Outputs = values }
            : new ConnectorCallResult(false, answer.Status, 0, problem) { OutputsFailed = true };
    }

    private void Record(string kind, Connector? connector, ComposedRequest request, string? requestSlug, IReadOnlyCollection<string> secrets) =>
        capture.Record(kind, new Dictionary<string, string?>
        {
            ["request"] = requestSlug,
            ["connector"] = connector?.Slug,
            ["method"] = request.Method,
            ["url"] = SafeUrl(request.Url, secrets),
            ["headers"] = Headers(request, secrets),
            ["body"] = request.Body is null ? null : Withhold(request.Body, secrets),
        });

    /// <summary>Why the real sender would not send this request, with the words it uses, or null when it would.</summary>
    private static string? Refusal(ComposedRequest request)
    {
        if (!request.Ok)
        {
            return request.Refusal;
        }

        return Uri.TryCreate(request.Url, UriKind.Absolute, out var target)
               && (target.Scheme == Uri.UriSchemeHttp || target.Scheme == Uri.UriSchemeHttps)
            ? null
            : "The composed URL is not an absolute http or https URL.";
    }

    private static ConnectorCallResult Failed(string error) => new(false, null, 0, error);

    private static bool IsSuccess(CannedResponse answer) => answer.Status is >= 200 and <= 299;

    /// <summary>Every value of the request that an answer or a record must not quote.</summary>
    private static HashSet<string> Secrets(ComposedRequest request, IReadOnlyCollection<string>? known)
    {
        var secrets = ConnectorDeliveryRedaction.RequestSecrets(request);
        secrets.UnionWith((known ?? []).Where(value => !string.IsNullOrWhiteSpace(value)));

        foreach (var (name, value) in request.Headers)
        {
            if (WithheldHeader(request, name) && !string.IsNullOrWhiteSpace(value))
            {
                ConnectorDeliveryRedaction.AddCredentialValue(secrets, value);
            }
        }

        return secrets;
    }

    private static bool WithheldHeader(ComposedRequest request, string name) =>
        ConnectorDeliveryRedaction.IsCredentialHeader(name)
        || request.RedactedHeaders.Contains(name, StringComparer.OrdinalIgnoreCase);

    /// <summary>One <c>Name: value</c> line for each header, a withheld header with the marker for its value.</summary>
    private static string Headers(ComposedRequest request, IReadOnlyCollection<string> secrets) =>
        string.Join("\n", request.Headers.Select(header =>
            $"{header.Key}: {(WithheldHeader(request, header.Key) ? ConnectorDeliveryRedaction.Marker : Withhold(header.Value, secrets))}"));

    private static string Withhold(string text, IReadOnlyCollection<string> secrets)
    {
        foreach (var secret in secrets.Where(value => value.Length > 0).OrderByDescending(value => value.Length))
        {
            text = text.Replace(secret, ConnectorDeliveryRedaction.Marker, StringComparison.Ordinal);
        }

        return text;
    }

    /// <summary>
    /// The address without its user info and fragment, and with the value of each query parameter under a credential's
    /// name taken out.
    /// </summary>
    private static string SafeUrl(string url, IReadOnlyCollection<string> secrets)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var parsed))
        {
            return ConnectorDeliveryRedaction.Marker;
        }

        var bare = new UriBuilder(parsed) { UserName = string.Empty, Password = string.Empty, Query = string.Empty, Fragment = string.Empty };
        var text = bare.Uri.GetLeftPart(UriPartial.Path);

        var pairs = parsed.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries).Select(pair =>
        {
            var split = pair.IndexOf('=');
            return split > 0 && ConnectorDeliveryRedaction.IsCredentialHeader(Uri.UnescapeDataString(pair[..split].Replace('+', ' ')))
                ? $"{pair[..split]}={ConnectorDeliveryRedaction.Marker}"
                : pair;
        }).ToList();

        return Withhold(pairs.Count == 0 ? text : $"{text}?{string.Join('&', pairs)}", secrets);
    }
}
