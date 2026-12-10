using System.Net.Http.Headers;

namespace BarakoCMS.Service.Conformance;

/// <summary>One delivery as it is put on the wire. A null timestamp or signature leaves that header out.</summary>
internal sealed record Delivery(
    Guid Id, byte[] Body, string? Timestamp, string? Signature, string HeaderTenant, string MessageType, string What)
{
    public HttpRequestMessage ToRequest(string path)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, path)
        {
            Content = new ByteArrayContent(Body)
            {
                Headers = { ContentType = new MediaTypeHeaderValue("application/json") { CharSet = "utf-8" } },
            },
        };

        request.Headers.TryAddWithoutValidation(Signer.DeliveryHeader, Id.ToString());
        request.Headers.TryAddWithoutValidation(Signer.IdempotencyKeyHeader, Id.ToString());
        request.Headers.TryAddWithoutValidation(Signer.TenantHeader, HeaderTenant);
        request.Headers.TryAddWithoutValidation(Signer.TopicHeader, Envelope.Topic);
        request.Headers.TryAddWithoutValidation(Signer.MessageTypeHeader, MessageType);
        if (Timestamp is not null)
        {
            request.Headers.TryAddWithoutValidation(Signer.TimestampHeader, Timestamp);
        }
        if (Signature is not null)
        {
            request.Headers.TryAddWithoutValidation(Signer.SignatureHeader, Signature);
        }
        return request;
    }

    /// <summary>The same delivery signed with <paramref name="secret"/> over its own timestamp and body.</summary>
    public Delivery SignedWith(string secret) => this with { Signature = Signer.Sign(secret, Timestamp!, Body) };
}
