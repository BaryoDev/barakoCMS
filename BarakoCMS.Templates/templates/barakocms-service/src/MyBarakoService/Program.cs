using Microsoft.Extensions.Options;
using MyBarakoService;

// A health probe for the container: the runtime image has no shell or curl.
if (args.Contains("--health-probe"))
{
    try
    {
        using var probe = new HttpClient { Timeout = TimeSpan.FromSeconds(3) };
        var reply = await probe.GetAsync("http://localhost:8080/healthz");
        return reply.IsSuccessStatusCode ? 0 : 1;
    }
    catch (HttpRequestException)
    {
        return 1;
    }
}

var builder = WebApplication.CreateBuilder(args);

// The secret and the API key come from the environment (BarakoService__Secret, BarakoService__ApiKey).
// The service stops at start without the secret, so there is never a default one. The API key is
// checked when a message arrives, because the key can only be created once barakoCMS is running.
builder.Services.AddOptions<ServiceOptions>()
    .Bind(builder.Configuration.GetSection(ServiceOptions.Section))
    .Validate(o => !string.IsNullOrWhiteSpace(o.Secret), "BarakoService:Secret is not set. Set it to the secret the Publish step signs with.")
    .Validate(o => Uri.TryCreate(o.BarakoUrl, UriKind.Absolute, out _), "BarakoService:BarakoUrl is not set to an absolute URL.")
    .Validate(o => !string.IsNullOrWhiteSpace(o.Tenant), "BarakoService:Tenant is not set. Set it to the tenant this service answers for, or default for a site with one tenant.")
    .Validate(o => o.ToleranceSeconds > 0, "BarakoService:ToleranceSeconds must be above zero.")
    .Validate(o => o.MaxBodyBytes > 0, "BarakoService:MaxBodyBytes must be above zero.")
    .Validate(o => o.MaxRememberedMessages > 0, "BarakoService:MaxRememberedMessages must be above zero.")
    .Validate(o => o.WriteTimeoutSeconds > 0, "BarakoService:WriteTimeoutSeconds must be above zero.")
    .ValidateOnStart();

builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddSingleton(sp =>
{
    var o = sp.GetRequiredService<IOptions<ServiceOptions>>().Value;
    return new SeenMessages(sp.GetRequiredService<TimeProvider>(), TimeSpan.FromHours(o.RememberHours), o.MaxRememberedMessages);
});
builder.Services.AddBarakoWriteBack();
// Transient: they hold no state, and the typed HttpClient behind the writer should not outlive its
// handler rotation inside a singleton.
builder.Services.AddTransient<PayComputeHandler>();
builder.Services.AddTransient<MessageProcessor>();

var app = builder.Build();

app.MapGet("/healthz", () => Results.Ok());

// The body is read as bytes and verified before anything parses it: a body that went through a
// serializer and back is a different string and would not verify.
app.MapPost("/messages", async (HttpRequest request, MessageProcessor processor, IOptions<ServiceOptions> options, CancellationToken ct) =>
{
    // At most MaxBodyBytes plus one byte is read, so an oversized body is refused without buffering it.
    var max = options.Value.MaxBodyBytes;
    var buffer = new byte[max + 1];
    var length = 0;
    int read;
    while (length < buffer.Length && (read = await request.Body.ReadAsync(buffer.AsMemory(length), ct)) > 0)
        length += read;
    if (length > max) return Results.StatusCode(StatusCodes.Status413PayloadTooLarge);

    var outcome = await processor.ProcessAsync(
        request.Headers[DeliveryVerifier.TimestampHeader].FirstOrDefault(),
        request.Headers[DeliveryVerifier.SignatureHeader].FirstOrDefault(),
        buffer.AsMemory(0, length),
        ct);

    // A 2xx tells barakoCMS the message is done. A 4xx other than 408, 425 or 429 tells it the message
    // itself is wrong and is not sent again: that covers 401, 403, 413 and 422. A 5xx is retried.
    return outcome switch
    {
        Outcome.Handled or Outcome.Duplicate => Results.Ok(new { outcome = outcome.ToString() }),
        Outcome.Unauthorized => Results.Unauthorized(),
        Outcome.WrongTenant => Results.StatusCode(StatusCodes.Status403Forbidden),
        Outcome.BadMessage => Results.UnprocessableEntity(),
        Outcome.InFlight => Results.StatusCode(StatusCodes.Status503ServiceUnavailable),
        _ => Results.StatusCode(StatusCodes.Status502BadGateway),
    };
});

app.Run();
return 0;

/// <summary>Referenced by the test project's WebApplicationFactory.</summary>
public partial class Program;
