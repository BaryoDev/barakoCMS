using System.Globalization;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using BarakoCMS.Service.Conformance;
using Microsoft.AspNetCore.Hosting;

namespace BarakoCMS.Tests;

/// <summary>The one thing wrong with a <see cref="ReferenceService"/>. <see cref="None"/> is a service that keeps every rule.</summary>
public enum ServiceDefect
{
    None,
    RefuseEveryDelivery,
    ReserialiseBeforeVerifying,
    SkipSignatureCheck,
    AcceptMissingSignature,
    AcceptMissingTimestamp,
    AcceptStaleTimestamps,
    AcceptFutureTimestamps,
    NarrowWindow,
    SkipTenantCheck,
    HandleEveryCopy,
    AnswerCopyInProgress,
    IgnoreWriteStatus,
    RememberBeforeWrite,
    NoWriteTimeout,
    DropIdempotencyKey,
    DropBearer,
    NoBodyCap,
    AcceptUnparseableTimestamp,
    RefuseDuplicates,
    NoWrite,
    WriteTwice,
    RefuseCopyInProgress,
    RejectRepeatedSignature,
    VaryWriteBody,
    StrictNoCap,
}

/// <summary>
/// A service that receives Publish messages, small enough to read in one go, with one rule it can be
/// told to break. It is what the conformance pack is run against to show that each check can fail.
/// It does not share code with the pack: it signs and verifies on its own, as a service would.
/// </summary>
internal sealed class ReferenceService : IAsyncDisposable
{
    public const string Secret = "whsec_reference_not_a_real_secret";
    public const string Tenant = "default";
    public const int BodyCap = 64 * 1024;

    private enum State
    {
        InFlight,
        Done,
    }

    private static readonly string[] KnownPayloadKeys = ["entryId", "hours", "rate"];

    private sealed record Message(Guid MessageId, string Tenant, Dictionary<string, string>? Payload);

    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    private readonly WebApplication _app;
    private readonly ServiceDefect _defect;
    private readonly HttpClient _sink;
    private readonly object _gate = new();
    private readonly Dictionary<Guid, State> _seen = new();
    private readonly HashSet<string> _signatures = new();

    private ReferenceService(WebApplication app, ServiceDefect defect, HttpClient sink, HttpClient client)
    {
        _app = app;
        _defect = defect;
        _sink = sink;
        Client = client;
    }

    /// <summary>A client for the service, with its address as the base address.</summary>
    public HttpClient Client { get; }

    public static async Task<ReferenceService> StartAsync(FakeBarako sink, ServiceDefect defect)
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Services.Configure<HostOptions>(o => o.ShutdownTimeout = TimeSpan.FromSeconds(2));
        var app = builder.Build();

        var sinkClient = new HttpClient
        {
            BaseAddress = sink.Url,
            Timeout = defect == ServiceDefect.NoWriteTimeout ? Timeout.InfiniteTimeSpan : TimeSpan.FromSeconds(2),
        };

        ReferenceService? service = null;
        app.MapPost("/messages", async (HttpContext context) =>
        {
            context.Response.StatusCode = await service!.HandleAsync(context);
        });
        await app.StartAsync();

        service = new ReferenceService(app, defect, sinkClient, new HttpClient { BaseAddress = new Uri(app.Urls.First()) });
        return service;
    }

    public async ValueTask DisposeAsync()
    {
        Client.Dispose();
        await _app.StopAsync();
        await _app.DisposeAsync();
        _sink.Dispose();
    }

    private async Task<int> HandleAsync(HttpContext context)
    {
        var body = await ReadBodyAsync(context.Request);
        if (body is null)
        {
            return 413;
        }

        if (_defect == ServiceDefect.RefuseEveryDelivery)
        {
            return 403;
        }

        if (!Authentic(context.Request.Headers, body))
        {
            return 401;
        }

        var message = JsonSerializer.Deserialize<Message>(body, Web);
        if (message is null || message.MessageId == Guid.Empty)
        {
            return 422;
        }

        if (_defect != ServiceDefect.SkipTenantCheck && message.Tenant != Tenant)
        {
            return 403;
        }

        if (_defect == ServiceDefect.StrictNoCap && message.Payload?.Keys.Any(key => !KnownPayloadKeys.Contains(key)) == true)
        {
            return 422;
        }

        return await HandleOnceAsync(message.MessageId, context.RequestAborted);
    }

    private async Task<byte[]?> ReadBodyAsync(HttpRequest request)
    {
        var cap = _defect is ServiceDefect.NoBodyCap or ServiceDefect.StrictNoCap ? int.MaxValue : BodyCap;
        using var buffer = new MemoryStream();
        var chunk = new byte[8192];
        int read;
        while ((read = await request.Body.ReadAsync(chunk)) > 0)
        {
            if (buffer.Length + read > cap)
            {
                return null;
            }

            buffer.Write(chunk, 0, read);
        }

        return buffer.ToArray();
    }

    private bool Authentic(IHeaderDictionary headers, byte[] body)
    {
        var timestamp = headers["X-Barako-Timestamp"].FirstOrDefault();
        var signature = headers["X-Barako-Signature"].FirstOrDefault();

        if (string.IsNullOrEmpty(timestamp))
        {
            return _defect == ServiceDefect.AcceptMissingTimestamp;
        }

        if (!long.TryParse(timestamp, NumberStyles.None, CultureInfo.InvariantCulture, out var seconds))
        {
            if (_defect != ServiceDefect.AcceptUnparseableTimestamp)
            {
                return false;
            }
        }
        else if (!InWindow(DateTimeOffset.UtcNow.ToUnixTimeSeconds() - seconds))
        {
            return false;
        }

        if (_defect == ServiceDefect.SkipSignatureCheck)
        {
            return true;
        }

        if (string.IsNullOrEmpty(signature))
        {
            return _defect == ServiceDefect.AcceptMissingSignature;
        }

        var checkedBody = _defect == ServiceDefect.ReserialiseBeforeVerifying ? Reserialise(body) : body;
        var expected = "sha256=" + Convert.ToHexStringLower(
            HMACSHA256.HashData(Encoding.UTF8.GetBytes(Secret), Encoding.UTF8.GetBytes(timestamp + ".").Concat(checkedBody).ToArray()));
        if (!CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(expected), Encoding.UTF8.GetBytes(signature)))
        {
            return false;
        }

        // A repeated signature is a replay to this service, though barakoCMS resends the same request after a 503.
        lock (_gate)
        {
            return _defect != ServiceDefect.RejectRepeatedSignature || _signatures.Add(signature);
        }
    }

    /// <summary>Positive when the timestamp is in the past.</summary>
    private bool InWindow(long skew) => _defect switch
    {
        ServiceDefect.AcceptStaleTimestamps => skew >= -300,
        ServiceDefect.AcceptFutureTimestamps => skew <= 300,
        ServiceDefect.NarrowWindow => Math.Abs(skew) <= 60,
        _ => Math.Abs(skew) <= 300,
    };

    private static byte[] Reserialise(byte[] body) =>
        JsonSerializer.SerializeToUtf8Bytes(
            JsonSerializer.Deserialize<JsonElement>(body),
            new JsonSerializerOptions { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping });

    private async Task<int> HandleOnceAsync(Guid id, CancellationToken ct)
    {
        if (_defect != ServiceDefect.HandleEveryCopy)
        {
            lock (_gate)
            {
                if (_seen.TryGetValue(id, out var state))
                {
                    return state == State.Done ? (_defect == ServiceDefect.RefuseDuplicates ? 409 : 200) : AnswerCopyInFlight();
                }

                _seen[id] = _defect == ServiceDefect.RememberBeforeWrite ? State.Done : State.InFlight;
            }
        }

        try
        {
            if (_defect != ServiceDefect.NoWrite)
            {
                await WriteAsync(id, _defect == ServiceDefect.NoWriteTimeout ? CancellationToken.None : ct);
            }

            lock (_gate)
            {
                _seen[id] = State.Done;
            }

            return 200;
        }
        catch (Exception error) when (error is HttpRequestException or OperationCanceledException)
        {
            if (_defect != ServiceDefect.RememberBeforeWrite)
            {
                lock (_gate)
                {
                    _seen.Remove(id);
                }
            }

            return 502;
        }
    }

    private int AnswerCopyInFlight() => _defect switch
    {
        ServiceDefect.AnswerCopyInProgress => 200,
        ServiceDefect.RefuseCopyInProgress => 409,
        _ => 503,
    };

    private async Task WriteAsync(Guid id, CancellationToken ct)
    {
        for (var attempt = 0; attempt < (_defect == ServiceDefect.WriteTwice ? 2 : 1); attempt++)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, "/api/contents")
            {
                Content = JsonContent.Create(new { contentType = "payResult", data = new { EntryId = "e-1", Note = _defect == ServiceDefect.VaryWriteBody ? Guid.NewGuid().ToString() : "" } }),
            };
            if (_defect != ServiceDefect.DropIdempotencyKey)
            {
                request.Headers.TryAddWithoutValidation("Idempotency-Key", id.ToString());
            }

            if (_defect != ServiceDefect.DropBearer)
            {
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", "bcms_reference_not_a_real_key");
            }

            using var response = await _sink.SendAsync(request, ct);
            if (_defect != ServiceDefect.IgnoreWriteStatus)
            {
                response.EnsureSuccessStatusCode();
            }
        }
    }
}
