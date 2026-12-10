using System.Globalization;
using System.Text;
using System.Text.Json;

namespace BarakoCMS.Service.Conformance;

/// <summary>The body of a delivery: the <c>PublishAction</c> envelope, as bytes.</summary>
internal static class Envelope
{
    public const string Topic = "conformance";

    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    /// <summary>Compact JSON in web casing, which is how a Publish step writes it.</summary>
    public static byte[] Compact(Guid id, DateTimeOffset createdAt, string messageType, string tenant, IReadOnlyDictionary<string, string> payload) =>
        JsonSerializer.SerializeToUtf8Bytes(
            new { messageId = id, topic = Topic, messageType, tenant, createdAt, payload }, Web);

    /// <summary>
    /// The same message indented, with CRLF line ends and a <c>\u00e9</c> escape. A receiver that parses
    /// the body and writes it back out gets different bytes than the ones that were signed.
    /// </summary>
    public static byte[] Pretty(Guid id, DateTimeOffset createdAt, string messageType, string tenant, IReadOnlyDictionary<string, string> payload)
    {
        var lines = new List<string>
        {
            "{",
            $"  \"messageId\": \"{id}\",",
            "  \"topic\": \"caf\\u00e9\",",
            $"  \"messageType\": {Quote(messageType)},",
            $"  \"tenant\": {Quote(tenant)},",
            $"  \"createdAt\": {Quote(createdAt.ToString("O", CultureInfo.InvariantCulture))},",
            "  \"payload\": {",
            string.Join(",\r\n", payload.Select(p => $"    {Quote(p.Key)}: {Quote(p.Value)}")),
            "  }",
            "}",
        };
        return Encoding.UTF8.GetBytes(string.Join("\r\n", lines));
    }

    /// <summary>
    /// A valid message padded with spaces before its closing brace, so the message is the same and the
    /// body is exactly <paramref name="size"/> bytes (or its own size if that is larger).
    /// </summary>
    public static byte[] Oversized(Guid id, DateTimeOffset createdAt, string messageType, string tenant, IReadOnlyDictionary<string, string> payload, int size)
    {
        var bare = Compact(id, createdAt, messageType, tenant, payload);
        var padding = Math.Max(0, size - bare.Length);
        var padded = new byte[bare.Length + padding];
        bare.AsSpan(0, bare.Length - 1).CopyTo(padded);
        padded.AsSpan(bare.Length - 1, padding).Fill((byte)' ');
        padded[^1] = bare[^1];
        return padded;
    }

    /// <summary>
    /// The body with the last digit of <c>createdAt</c> changed, so it is as valid as the original (no
    /// handler checks that value) and only the signature can tell them apart. Null when there is none.
    /// </summary>
    public static byte[]? Tampered(byte[] body)
    {
        const string marker = "\"createdAt\":\"";
        var text = Encoding.UTF8.GetString(body);
        var start = text.IndexOf(marker, StringComparison.Ordinal);
        if (start < 0)
        {
            return null;
        }

        start += marker.Length;
        for (var at = text.IndexOf('"', start) - 1; at >= start; at--)
        {
            if (char.IsAsciiDigit(text[at]))
            {
                return Encoding.UTF8.GetBytes(text[..at] + Next(text[at]) + text[(at + 1)..]);
            }
        }

        return null;
    }

    private static char Next(char c) => c switch
    {
        '9' => '0',
        'z' => 'a',
        'Z' => 'A',
        _ => (char)(c + 1),
    };

    private static string Quote(string text) => JsonSerializer.Serialize(text);
}
