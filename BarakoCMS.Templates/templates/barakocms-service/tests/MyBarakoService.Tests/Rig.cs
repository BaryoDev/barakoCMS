using System.Text;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using MyBarakoService;

namespace MyBarakoService.Tests;

/// <summary>A clock that stands still until a test moves it, so a timestamp's distance from "now" is exact.</summary>
public sealed class FixedClock(DateTimeOffset now) : TimeProvider
{
    public DateTimeOffset Now { get; set; } = now;

    public override DateTimeOffset GetUtcNow() => Now;
}

public sealed record Write(string ContentType, IReadOnlyDictionary<string, object> Data, Guid MessageId, string Tenant);

/// <summary>Stands in for barakoCMS: records what the handler wrote, and can be told to fail.</summary>
public sealed class RecordingWriter : IResultWriter
{
    public List<Write> Writes { get; } = [];

    /// <summary>The next this-many writes throw, as a barakoCMS that is down would.</summary>
    public int FailNext { get; set; }

    /// <summary>The next this-many writes throw something the service does not expect.</summary>
    public int UnexpectedNext { get; set; }

    /// <summary>
    /// When set, a write waits here after signalling <see cref="Started"/>. Completing it with true makes
    /// the write fail, with false lets it succeed. For a test that needs a write to be in progress.
    /// </summary>
    public TaskCompletionSource<bool>? Gate { get; set; }

    /// <summary>Completed when a write has begun and is waiting at <see cref="Gate"/>.</summary>
    public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public async Task WriteAsync(string contentType, IReadOnlyDictionary<string, object> data, Guid messageId, string tenant, CancellationToken ct)
    {
        if (Gate is { } gate)
        {
            Started.TrySetResult();
            if (await gate.Task.WaitAsync(TimeSpan.FromSeconds(10), ct))
                throw new HttpRequestException("barakoCMS is not reachable");
        }

        if (UnexpectedNext > 0)
        {
            UnexpectedNext--;
            throw new InvalidOperationException("something nobody planned for");
        }

        if (FailNext > 0)
        {
            FailNext--;
            throw new HttpRequestException("barakoCMS is not reachable");
        }

        Writes.Add(new Write(contentType, data, messageId, tenant));
    }
}

/// <summary>A processor with a fixed clock, a recording writer and a secret that is not a real one.</summary>
public sealed class Rig
{
    public const string Secret = "whsec_test_not_a_real_secret";
    public const string ApiKey = "bcms_test_not_a_real_key";

    /// <summary>1700000000, the timestamp the signature vector in <see cref="DeliveryVerifierTests"/> uses.</summary>
    public static readonly DateTimeOffset Now = DateTimeOffset.FromUnixTimeSeconds(1_700_000_000);

    public RecordingWriter Writer { get; } = new();
    public MessageProcessor Processor { get; }

    public Rig(string tenant = "default", string? apiKey = ApiKey)
    {
        var clock = new FixedClock(Now);
        var options = Options.Create(new ServiceOptions { Secret = Secret, ApiKey = apiKey, Tenant = tenant });
        Processor = new MessageProcessor(
            options, new PayComputeHandler(Writer), new SeenMessages(clock, TimeSpan.FromHours(24)), clock, NullLogger<MessageProcessor>.Instance);
    }

    /// <summary>The body as barakoCMS sends it. Built as text so the bytes are exactly these.</summary>
    public static byte[] Body(Guid id, string type = "pay.compute", string tenant = "default", string hours = "10", string rate = "100") =>
        Encoding.UTF8.GetBytes(
            $$$"""{"messageId":"{{{id}}}","topic":"pay","messageType":"{{{type}}}","tenant":"{{{tenant}}}","createdAt":"2023-11-14T22:13:20Z","payload":{"entryId":"e-1","hours":"{{{hours}}}","rate":"{{{rate}}}"}}""");

    /// <summary>Signs <paramref name="body"/> at <paramref name="timestamp"/> with <paramref name="secret"/>, as the sender does.</summary>
    public static (string Timestamp, string Signature) Sign(byte[] body, long? timestamp = null, string secret = Secret)
    {
        var ts = timestamp ?? Now.ToUnixTimeSeconds();
        return (ts.ToString(System.Globalization.CultureInfo.InvariantCulture), DeliveryVerifier.Sign(secret, ts, body));
    }

    public Task<Outcome> SendAsync(byte[] body, long? timestamp = null, string secret = Secret)
    {
        var (ts, signature) = Sign(body, timestamp, secret);
        return Processor.ProcessAsync(ts, signature, body, CancellationToken.None);
    }
}
