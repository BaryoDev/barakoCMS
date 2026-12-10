using System.Globalization;

namespace BarakoCMS.Service.Conformance;

/// <summary>
/// What one check works with: the client, the options, the fake barakoCMS, and the ways to build a
/// delivery and to judge a reply. A check gets a new one, so the message time is the same through it.
/// </summary>
internal sealed class Run(HttpClient http, ConformanceOptions options, CancellationToken ct)
{
    public ConformanceOptions Options { get; } = options;
    public FakeBarako Sink { get; } = options.Sink;
    public CancellationToken Ct { get; } = ct;

    private readonly DateTimeOffset _createdAt = options.Clock.GetUtcNow();

    public long NowSeconds => Options.Clock.GetUtcNow().ToUnixTimeSeconds();

    /// <summary>A delivery signed with the service's secret at <paramref name="at"/> (now by default).</summary>
    public Delivery Valid(
        Guid id, string what, long? at = null, string? bodyTenant = null, IReadOnlyDictionary<string, string>? payload = null, byte[]? body = null)
    {
        var tenant = bodyTenant ?? Options.Tenant;
        var bytes = body ?? Envelope.Compact(id, _createdAt, Options.MessageType, tenant, payload ?? Options.Payload);
        var timestamp = (at ?? NowSeconds).ToString(CultureInfo.InvariantCulture);
        return new Delivery(id, bytes, timestamp, null, Options.Tenant, Options.MessageType, what).SignedWith(Options.Secret);
    }

    public Delivery Pretty(Guid id, string what)
    {
        var body = Envelope.Pretty(id, _createdAt, Options.MessageType, Options.Tenant, Options.Payload);
        return Valid(id, what, body: body);
    }

    public Delivery Oversized(Guid id, string what, int size)
    {
        var body = Envelope.Oversized(id, _createdAt, Options.MessageType, Options.Tenant, Options.Payload, size);
        return Valid(id, what, body: body);
    }

    /// <summary>Sends the delivery and reads the reply the way barakoCMS does. A reply later than the attempt timeout is no reply.</summary>
    public async Task<Reply> SendAsync(Delivery delivery)
    {
        var sent = $"POST {Options.Path} ({delivery.What})";
        using var request = delivery.ToRequest(Options.Path);
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        limit.CancelAfter(Options.AttemptTimeout);

        try
        {
            using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, limit.Token);
            var status = (int)response.StatusCode;
            return new Reply(Reply.Classify(status), status, sent, null);
        }
        catch (OperationCanceledException) when (!Ct.IsCancellationRequested)
        {
            var seconds = Options.AttemptTimeout.TotalSeconds.ToString("0.##", CultureInfo.InvariantCulture);
            return new Reply(Answer.None, null, sent, limit.IsCancellationRequested
                ? $"no answer within {seconds} seconds"
                : $"the HttpClient's own Timeout ended the wait, and it is shorter than AttemptTimeout ({seconds} seconds). Give the client a Timeout of at least AttemptTimeout");
        }
        catch (HttpRequestException error)
        {
            return new Reply(Answer.None, null, sent, error.Message);
        }
    }

    /// <summary>Null when the reply is a 2xx, else what went wrong.</summary>
    public static string? Accepted(Reply reply, string why) =>
        reply.Kind == Answer.Accepted
            ? null
            : $"{reply.Describe()}. {why} A delivery like that has to be answered with a 2xx, so barakoCMS counts it delivered.";

    /// <summary>Null when the reply is a retryable status, else what went wrong.</summary>
    public static string? Retryable(Reply reply, string why) =>
        reply.Kind == Answer.Retryable
            ? null
            : $"{reply.Describe()}. {why} It has to be answered with a retryable status (a 5xx, 408, 425 or 429, such as 503), so barakoCMS sends it again.";

    /// <summary>Null when the reply is a permanent refusal and nothing was written, else what went wrong.</summary>
    public string? Refused(Reply reply, string why)
    {
        if (reply.Kind != Answer.Refused)
        {
            return $"{reply.Describe()}. {why} It has to be refused with a 4xx other than 408, 425 and 429 (401 or 403, 413 for a body that is too big), so barakoCMS does not send it again.";
        }

        var writes = Sink.Writes().Count;
        return writes == 0
            ? null
            : $"{reply.Describe()}, but the service still wrote {writes} result(s) to barakoCMS. {why} A refused delivery must not be handled.";
    }

    /// <summary>Null when the sink saw exactly <paramref name="expected"/> writes, whatever came of them.</summary>
    public string? Writes(Reply reply, int expected, string why)
    {
        var seen = Sink.Writes().Count;
        return seen == expected
            ? null
            : $"{reply.Describe()}, and the sink saw {seen} write(s) to POST /api/contents, not {expected}. {why}";
    }

    /// <summary>Null when the sink saw exactly <paramref name="expected"/> successful writes.</summary>
    public string? SuccessfulWrites(Reply reply, int expected, string why)
    {
        var seen = Sink.SuccessfulWrites();
        return seen == expected
            ? null
            : $"{reply.Describe()}, and the sink saw {seen} successful write(s) to POST /api/contents, not {expected}. {why}";
    }
}
