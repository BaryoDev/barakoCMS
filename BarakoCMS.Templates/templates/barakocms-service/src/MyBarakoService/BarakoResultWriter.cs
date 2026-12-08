using System.Net.Http.Headers;
using System.Net.Http.Json;
using Microsoft.Extensions.Options;

namespace MyBarakoService;

/// <summary>The write back: <c>POST /api/contents</c> with the message id as the <c>Idempotency-Key</c>.</summary>
public sealed class BarakoResultWriter(HttpClient http, IOptions<ServiceOptions> options) : IResultWriter
{
    public async Task WriteAsync(
        string contentType, IReadOnlyDictionary<string, object> data, Guid messageId, string tenant, CancellationToken ct)
    {
        var o = options.Value;
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/contents")
        {
            Content = JsonContent.Create(new { contentType, data }),
        };

        // The same key on every try of this message, and the same API key, because barakoCMS scopes
        // an idempotency key to the caller. The body must not change between tries either, so nothing
        // in `data` may be a clock reading or a random value.
        request.Headers.TryAddWithoutValidation("Idempotency-Key", messageId.ToString());
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", o.ApiKey);
        if (!string.Equals(tenant, "default", StringComparison.Ordinal))
            request.Headers.TryAddWithoutValidation("X-Tenant", tenant);

        using var response = await http.SendAsync(request, ct);
        response.EnsureSuccessStatusCode();
    }
}
