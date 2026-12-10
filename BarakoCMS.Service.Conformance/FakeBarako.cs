using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace BarakoCMS.Service.Conformance;

/// <summary>
/// A stand-in for barakoCMS that a service writes its result to. It listens on a loopback port, records
/// every request, and answers <c>POST /api/contents</c> with 201. The pack reads what was recorded to
/// count writes and to look at their headers. Point the service's barakoCMS URL at <see cref="Url"/>.
/// </summary>
/// <remarks>
/// It does not replay a write for a repeated <c>Idempotency-Key</c>, so two writes for one message id
/// are two writes here. A real barakoCMS would fold them into one, which is why the pack counts them.
/// </remarks>
public sealed class FakeBarako : IAsyncDisposable
{
    private const int AbortedStatus = -1;
    internal const string WritePath = "/api/contents";

    private readonly WebApplication _app;
    private readonly object _gate = new();
    private readonly List<SinkRequest> _requests = [];
    private readonly Queue<int> _failures = new();
    private bool _holdNext;
    private TaskCompletionSource<int>? _held;

    private FakeBarako(WebApplication app, Uri url)
    {
        _app = app;
        Url = url;
    }

    /// <summary>Where it listens, for example <c>http://127.0.0.1:50321</c>.</summary>
    public Uri Url { get; }

    public static async Task<FakeBarako> StartAsync()
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Services.Configure<HostOptions>(o => o.ShutdownTimeout = TimeSpan.FromSeconds(2));

        var app = builder.Build();
        FakeBarako? sink = null;
        app.Run(context => sink!.HandleAsync(context));
        await app.StartAsync();

        sink = new FakeBarako(app, new Uri(app.Urls.First()));
        return sink;
    }

    /// <summary>Answers the next write with <paramref name="status"/> instead of 201.</summary>
    public void FailNext(int status = 503)
    {
        lock (_gate)
        {
            _failures.Enqueue(status);
        }
    }

    /// <summary>Takes the next write and does not answer it until <see cref="Release"/>, or until the caller gives up on it.</summary>
    public void HoldNext()
    {
        lock (_gate)
        {
            _holdNext = true;
        }
    }

    /// <summary>Answers the write held by <see cref="HoldNext"/>. Does nothing when none is held.</summary>
    public void Release(int status = 201)
    {
        TaskCompletionSource<int>? held;
        lock (_gate)
        {
            held = _held;
        }
        held?.TrySetResult(status);
    }

    /// <summary>Forgets every recorded request and every scripted answer. A held write is answered 503.</summary>
    public void Reset()
    {
        TaskCompletionSource<int>? held;
        lock (_gate)
        {
            held = _held;
            _held = null;
            _holdNext = false;
            _failures.Clear();
            _requests.Clear();
        }

        held?.TrySetResult(503);
    }

    public async ValueTask DisposeAsync()
    {
        Release(AbortedStatus);
        await _app.StopAsync();
        await _app.DisposeAsync();
    }

    /// <summary>Every write received since the last <see cref="Reset"/>, failed, held and answered ones alike.</summary>
    internal IReadOnlyList<SinkRequest> Writes()
    {
        lock (_gate)
        {
            return _requests.Where(r => r.IsWrite).ToList();
        }
    }

    /// <summary>Writes that were answered 2xx.</summary>
    internal int SuccessfulWrites() => Writes().Count(r => r.Status is >= 200 and < 300);

    /// <summary>Waits until a write is being held, the task given ends, or the time runs out. True when one is held.</summary>
    internal async Task<bool> WaitForHeldAsync(Task stopWhen, TimeSpan timeout, CancellationToken ct)
    {
        var until = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < until && !stopWhen.IsCompleted)
        {
            if (Writes().Any(r => r.Held && r.Status is null && !r.Aborted))
            {
                return true;
            }
            await Task.Delay(10, ct);
        }

        return Writes().Any(r => r.Held && r.Status is null && !r.Aborted);
    }

    private async Task HandleAsync(HttpContext context)
    {
        using var buffer = new MemoryStream();
        await context.Request.Body.CopyToAsync(buffer, context.RequestAborted);

        var auth = context.Request.Headers.Authorization.ToString();
        var request = new SinkRequest(
            context.Request.Method,
            context.Request.Path.Value ?? "",
            context.Request.Headers["Idempotency-Key"].FirstOrDefault(),
            auth.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase) && auth.Length > "Bearer ".Length,
            buffer.ToArray());

        TaskCompletionSource<int>? hold = null;
        int? scripted = null;
        lock (_gate)
        {
            _requests.Add(request);
            if (request.IsWrite && _holdNext)
            {
                _holdNext = false;
                request.Held = true;
                hold = _held = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
            }
            else if (request.IsWrite && _failures.TryDequeue(out var status))
            {
                scripted = status;
            }
        }

        var answer = scripted ?? (request.IsWrite ? StatusCodes.Status201Created : StatusCodes.Status404NotFound);
        if (hold is not null)
        {
            using var registration = context.RequestAborted.Register(() => hold.TrySetResult(AbortedStatus));
            answer = await hold.Task;
        }

        if (answer == AbortedStatus)
        {
            lock (_gate)
            {
                request.Aborted = true;
            }
            return;
        }

        lock (_gate)
        {
            request.Status = answer;
        }
        context.Response.StatusCode = answer;
    }
}

/// <summary>One request the fake barakoCMS received.</summary>
internal sealed class SinkRequest(string method, string path, string? idempotencyKey, bool hasBearer, byte[] body)
{
    public string Method { get; } = method;
    public string Path { get; } = path;
    public string? IdempotencyKey { get; } = idempotencyKey;
    public bool HasBearer { get; } = hasBearer;
    public byte[] Body { get; } = body;

    /// <summary>The status it was answered with. Null while it waits, or when the caller gave up on it.</summary>
    public int? Status { get; set; }

    public bool Held { get; set; }
    public bool Aborted { get; set; }

    public bool IsWrite => Method == "POST" && Path == FakeBarako.WritePath;
}
