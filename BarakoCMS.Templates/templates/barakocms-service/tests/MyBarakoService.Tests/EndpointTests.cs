using System.Net;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using MyBarakoService;
using Xunit;

namespace MyBarakoService.Tests;

/// <summary>The service as it runs: real routing, real options, and the raw request body.</summary>
public class EndpointTests
{
    private sealed class Factory(RecordingWriter writer, string? secret = Rig.Secret, string? tenant = "default", int? maxBodyBytes = null)
        : WebApplicationFactory<Program>
    {
        protected override void ConfigureWebHost(Microsoft.AspNetCore.Hosting.IWebHostBuilder builder)
        {
            if (secret is not null) builder.UseSetting("BarakoService:Secret", secret);
            if (tenant is not null) builder.UseSetting("BarakoService:Tenant", tenant);
            if (maxBodyBytes is { } max) builder.UseSetting("BarakoService:MaxBodyBytes", max.ToString());
            builder.UseSetting("BarakoService:ApiKey", Rig.ApiKey);
            builder.UseSetting("BarakoService:BarakoUrl", "http://barako.invalid");
            builder.ConfigureServices(services =>
            {
                services.RemoveAll<IResultWriter>();
                services.AddSingleton<IResultWriter>(writer);
            });
        }
    }

    private static HttpRequestMessage Post(byte[] body, string? timestamp, string? signature)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, "/messages") { Content = new ByteArrayContent(body) };
        if (timestamp is not null) request.Headers.TryAddWithoutValidation(DeliveryVerifier.TimestampHeader, timestamp);
        if (signature is not null) request.Headers.TryAddWithoutValidation(DeliveryVerifier.SignatureHeader, signature);
        return request;
    }

    private static HttpRequestMessage SignedPost(Guid id, long? timestamp = null, string secret = Rig.Secret)
    {
        var body = Rig.Body(id);
        var ts = timestamp ?? DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        return Post(body, ts.ToString(), DeliveryVerifier.Sign(secret, ts, body));
    }

    [Fact]
    public async Task A_signed_delivery_is_answered_200_and_writes_once_even_when_sent_twice()
    {
        var writer = new RecordingWriter();
        using var factory = new Factory(writer);
        using var client = factory.CreateClient();
        var id = Guid.NewGuid();

        var first = await client.SendAsync(SignedPost(id), TestContext.Current.CancellationToken);
        var second = await client.SendAsync(SignedPost(id), TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        Assert.Equal(HttpStatusCode.OK, second.StatusCode);
        Assert.Equal(id, Assert.Single(writer.Writes).MessageId);
    }

    [Fact]
    public async Task A_delivery_with_a_wrong_signature_is_answered_401()
    {
        var writer = new RecordingWriter();
        using var factory = new Factory(writer);
        using var client = factory.CreateClient();

        var response = await client.SendAsync(SignedPost(Guid.NewGuid(), secret: "whsec_some_other_secret"), TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Empty(writer.Writes);
    }

    [Fact]
    public async Task A_delivery_with_a_stale_timestamp_is_answered_401()
    {
        var writer = new RecordingWriter();
        using var factory = new Factory(writer);
        using var client = factory.CreateClient();
        var stale = DateTimeOffset.UtcNow.ToUnixTimeSeconds() - 3600;

        var response = await client.SendAsync(SignedPost(Guid.NewGuid(), timestamp: stale), TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Empty(writer.Writes);
    }

    [Fact]
    public async Task The_service_does_not_start_without_a_secret()
    {
        await AssertStartFailsNaming("BarakoService:Secret", secret: null, tenant: "default");
    }

    [Fact]
    public async Task The_service_does_not_start_without_a_tenant()
    {
        // Unset, a holder of the secret could post a body naming any tenant and be believed.
        await AssertStartFailsNaming("BarakoService:Tenant", secret: Rig.Secret, tenant: null);
    }

    [Fact]
    public async Task A_body_over_the_cap_is_answered_413_without_being_read_into_a_message()
    {
        var writer = new RecordingWriter();
        using var factory = new Factory(writer);
        using var client = factory.CreateClient();
        var body = new byte[64 * 1024 + 1];

        var response = await client.SendAsync(Post(body, "1700000000", "sha256=00"), TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, response.StatusCode);
        Assert.Empty(writer.Writes);
    }

    [Fact]
    public async Task The_body_cap_is_a_setting()
    {
        var writer = new RecordingWriter();
        using var factory = new Factory(writer, maxBodyBytes: 64);
        using var client = factory.CreateClient();

        var response = await client.SendAsync(SignedPost(Guid.NewGuid()), TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, response.StatusCode);
    }

    [Fact]
    public async Task A_copy_of_a_message_still_running_is_answered_503_which_barakoCMS_retries()
    {
        var writer = new RecordingWriter { Gate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously) };
        using var factory = new Factory(writer);
        using var client = factory.CreateClient();
        var id = Guid.NewGuid();

        var first = client.SendAsync(SignedPost(id), TestContext.Current.CancellationToken);
        await writer.Started.Task.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);

        var second = await client.SendAsync(SignedPost(id), TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, second.StatusCode);

        writer.Gate!.SetResult(false);
        Assert.Equal(HttpStatusCode.OK, (await first).StatusCode);
    }

    // Not through WebApplicationFactory: when the host fails to start there, the entry point disposes
    // the provider while the factory is still reading from it, so the exception that reaches the test
    // is sometimes an ObjectDisposedException and not the start failure. The same options registration
    // Program uses is started on a plain host here, so the failure arrives as thrown.
    private static async Task AssertStartFailsNaming(string setting, string? secret, string? tenant)
    {
        var values = new Dictionary<string, string?>
        {
            ["BarakoService:Secret"] = secret,
            ["BarakoService:Tenant"] = tenant,
            ["BarakoService:ApiKey"] = Rig.ApiKey,
            ["BarakoService:BarakoUrl"] = "http://barako.invalid",
        };
        var builder = new HostApplicationBuilder(new HostApplicationBuilderSettings { DisableDefaults = true });
        builder.Configuration.AddInMemoryCollection(values);
        builder.Services.AddServiceOptions(builder.Configuration);
        using var host = builder.Build();

        var error = await Record.ExceptionAsync(() => host.StartAsync(TestContext.Current.CancellationToken));

        Assert.NotNull(error);
        Assert.True(Names(error, setting), $"No exception in the chain names {setting}: {error}");
    }

    private static bool Names(Exception? error, string setting) => error switch
    {
        null => false,
        AggregateException all => all.Message.Contains(setting) || all.InnerExceptions.Any(e => Names(e, setting)),
        _ => error.Message.Contains(setting) || Names(error.InnerException, setting),
    };
}
