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
            new { messageId = id, topic = Topic, messageType, tenant, createdAt = createdAt.UtcDateTime, payload }, Web);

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
            $"  \"createdAt\": {Quote(createdAt.UtcDateTime.ToString("O", CultureInfo.InvariantCulture))},",
            "  \"payload\": {",
            string.Join(",\r\n", payload.Select(p => $"    {Quote(p.Key)}: {Quote(p.Value)}")),
            "  }",
            "}",
        };
        return Encoding.UTF8.GetBytes(string.Join("\r\n", lines));
    }

    /// <summary>A valid message padded, inside the payload, to exactly <paramref name="size"/> bytes (or its own size if that is larger).</summary>
    public static byte[] Oversized(Guid id, DateTimeOffset createdAt, string messageType, string tenant, IReadOnlyDictionary<string, string> payload, int size)
    {
        var padded = new Dictionary<string, string>(payload) { ["padding"] = "" };
        var bare = Compact(id, createdAt, messageType, tenant, padded).Length;
        padded["padding"] = new string('a', Math.Max(0, size - bare));
        return Compact(id, createdAt, messageType, tenant, padded);
    }

    /// <summary>
    /// The payload with one letter or digit changed to another of its kind, so the result is as valid
    /// as the original and only the signature can tell them apart. Null when it has none to change.
    /// </summary>
    public static Dictionary<string, string>? Tampered(IReadOnlyDictionary<string, string> payload)
    {
        foreach (var (key, value) in payload.Reverse())
        {
            for (var at = value.Length - 1; at >= 0; at--)
            {
                if (!char.IsAsciiLetterOrDigit(value[at]))
                {
                    continue;
                }

                return new Dictionary<string, string>(payload) { [key] = value[..at] + Next(value[at]) + value[(at + 1)..] };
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
