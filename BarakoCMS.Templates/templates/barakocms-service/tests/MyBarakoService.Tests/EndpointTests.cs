using System.Net;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using MyBarakoService;
using Xunit;

namespace MyBarakoService.Tests;

/// <summary>The service as it runs: real routing, real options, and the raw request body.</summary>
public class EndpointTests
{
    private sealed class Factory(RecordingWriter writer, string? secret = Rig.Secret) : WebApplicationFactory<Program>
    {
        protected override void ConfigureWebHost(Microsoft.AspNetCore.Hosting.IWebHostBuilder builder)
        {
            if (secret is not null) builder.UseSetting("BarakoService:Secret", secret);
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
        using var factory = new Factory(new RecordingWriter(), secret: null);

        var error = Record.Exception(() => factory.CreateClient());

        Assert.NotNull(error);
        for (var e = error; ; e = e.InnerException)
        {
            if (e is null) Assert.Fail("No exception in the chain names BarakoService:Secret: " + error);
            if (e.Message.Contains("BarakoService:Secret")) break;
        }
    }
}
