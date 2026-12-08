using System.Net;
using System.Text.Json;
using Microsoft.Extensions.Options;
using MyBarakoService;
using Xunit;

namespace MyBarakoService.Tests;

public class BarakoResultWriterTests
{
    private sealed class Capture : HttpMessageHandler
    {
        public HttpRequestMessage? Request { get; private set; }
        public string? Body { get; private set; }
        public HttpStatusCode Status { get; set; } = HttpStatusCode.OK;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Request = request;
            Body = request.Content is null ? null : await request.Content.ReadAsStringAsync(ct);
            return new HttpResponseMessage(Status);
        }
    }

    private static (BarakoResultWriter Writer, Capture Capture) Make()
    {
        var capture = new Capture();
        var http = new HttpClient(capture) { BaseAddress = new Uri("http://app:8080") };
        var options = Options.Create(new ServiceOptions { ApiKey = Rig.ApiKey });
        return (new BarakoResultWriter(http, options), capture);
    }

    [Fact]
    public async Task The_write_carries_the_message_id_as_the_Idempotency_Key()
    {
        var (writer, capture) = Make();
        var id = Guid.NewGuid();

        await writer.WriteAsync("payResult", new Dictionary<string, object> { ["EntryId"] = "e-1" }, id, "default", CancellationToken.None);

        var request = capture.Request!;
        Assert.Equal(HttpMethod.Post, request.Method);
        Assert.Equal("/api/contents", request.RequestUri!.AbsolutePath);
        Assert.Equal(id.ToString(), Assert.Single(request.Headers.GetValues("Idempotency-Key")));
        Assert.Equal("Bearer", request.Headers.Authorization!.Scheme);
        Assert.Equal(Rig.ApiKey, request.Headers.Authorization.Parameter);
        Assert.False(request.Headers.Contains("X-Tenant"));

        using var body = JsonDocument.Parse(capture.Body!);
        Assert.Equal("payResult", body.RootElement.GetProperty("contentType").GetString());
        Assert.Equal("e-1", body.RootElement.GetProperty("data").GetProperty("EntryId").GetString());
    }

    [Fact]
    public async Task A_write_for_another_tenant_names_it()
    {
        var (writer, capture) = Make();

        await writer.WriteAsync("payResult", new Dictionary<string, object> { ["EntryId"] = "e-1" }, Guid.NewGuid(), "acme", CancellationToken.None);

        Assert.Equal("acme", Assert.Single(capture.Request!.Headers.GetValues("X-Tenant")));
    }

    [Fact]
    public async Task A_refused_write_throws_so_the_message_is_not_marked_handled()
    {
        var (writer, capture) = Make();
        capture.Status = HttpStatusCode.ServiceUnavailable;

        await Assert.ThrowsAsync<HttpRequestException>(() =>
            writer.WriteAsync("payResult", new Dictionary<string, object> { ["EntryId"] = "e-1" }, Guid.NewGuid(), "default", CancellationToken.None));
    }
}
