using barakoCMS.Infrastructure.Logging;
using FluentAssertions;
using Serilog;
using Serilog.Core;
using Serilog.Events;
using Xunit;

namespace BarakoCMS.Tests.Infrastructure;

public class RequestPathEnricherTests
{
    private const string Id = "ak38cmDz06lsQ1aTnPz2u4v9XbYw7Rk5eHc3JdFgLoM";

    private sealed class Capture : ILogEventSink
    {
        public LogEvent? Last { get; private set; }

        public void Emit(LogEvent logEvent) => Last = logEvent;
    }

    /// <summary>The event written with the property set before the enricher runs, as the hosting scope sets RequestPath.</summary>
    private static LogEvent Written(string name, string value)
    {
        var capture = new Capture();
        using var log = new LoggerConfiguration()
            .Enrich.WithProperty(name, value)
            .Enrich.With<RequestPathEnricher>()
            .WriteTo.Sink(capture)
            .CreateLogger();

        log.Information("a line");
        return capture.Last!;
    }

    private static string? Text(LogEvent e, string name) => (e.Properties[name] as ScalarValue)?.Value as string;

    [Theory]
    [InlineData($"/api/workflow-callbacks/default/{Id}", "/api/workflow-callbacks/default/{id}")]
    [InlineData($"/api/workflow-callbacks/default/{Id}/", "/api/workflow-callbacks/default/{id}")]
    [InlineData($"/API/Workflow-Callbacks/default/{Id}", "/api/workflow-callbacks/default/{id}")]
    [InlineData($"/api/workflow-callbacks/{Id}", "/api/workflow-callbacks/{id}")]
    [InlineData($"/base/api/workflow-callbacks/default/{Id}", "/base/api/workflow-callbacks/default/{id}")]
    [InlineData($"/Base/Path/API/Workflow-Callbacks/default/{Id}/", "/Base/Path/api/workflow-callbacks/default/{id}")]
    public void A_callback_address_in_RequestPath_loses_its_id(string raw, string expected)
    {
        var written = Written("RequestPath", raw);

        Text(written, "RequestPath").Should().Be(expected);
        written.Properties.Values.Should().NotContain(v => v.ToString().Contains(Id));
    }

    [Theory]
    [InlineData($"/api/public/action-links/{Id}", "/api/public/action-links/{token}")]
    [InlineData($"/API/Public/Action-Links/{Id}", "/api/public/action-links/{token}")]
    [InlineData($"/base/api/public/action-links/{Id}", "/base/api/public/action-links/{token}")]
    public void An_action_link_in_RequestPath_loses_its_token(string raw, string expected)
    {
        var written = Written("RequestPath", raw);

        Text(written, "RequestPath").Should().Be(expected);
        written.Properties.Values.Should().NotContain(v => v.ToString().Contains(Id));
    }

    [Fact]
    public void The_path_the_request_log_writes_holds_no_action_link_token()
    {
        LogSafe.Path($"/api/public/action-links/{Id}").Should().Be("/api/public/action-links/{token}");
        LogSafe.Path($"/api/workflow-callbacks/default/{Id}").Should().Be("/api/workflow-callbacks/default/{id}");
    }

    [Fact]
    public void A_path_that_is_not_a_callback_is_left_exactly_as_it_was()
    {
        var longPath = "/" + new string('x', 400);
        var odd = "/a\nFATAL bogus";

        Text(Written("RequestPath", "/api/contents/abc"), "RequestPath").Should().Be("/api/contents/abc");
        Text(Written("RequestPath", odd), "RequestPath").Should().Be(odd);
        Text(Written("RequestPath", longPath), "RequestPath").Should().Be(longPath);
        Text(Written("RequestPath", "/api/workflow-callbacksx/default/abc"), "RequestPath").Should().Be("/api/workflow-callbacksx/default/abc");
        Text(Written("RequestPath", "/api/public/action-linksx/abc"), "RequestPath").Should().Be("/api/public/action-linksx/abc");
    }

    [Fact]
    public void MaskCallback_returns_the_same_string_for_a_path_with_no_callback_address()
    {
        var path = new string("/api/contents/abc".AsSpan());

        ReferenceEquals(barakoCMS.Infrastructure.Logging.LogSafe.MaskCallback(path), path).Should().BeTrue();
        ReferenceEquals(barakoCMS.Infrastructure.Logging.LogSafe.MaskSecrets(path), path).Should().BeTrue();
    }

    [Fact]
    public void A_Path_property_is_rewritten_only_when_it_holds_a_callback_address()
    {
        Text(Written("Path", $"/api/workflow-callbacks/default/{Id}"), "Path").Should().Be("/api/workflow-callbacks/default/{id}");
        Text(Written("Path", "/var/data/file\nname"), "Path").Should().Be("/var/data/file\nname");
    }

    [Theory]
    [InlineData($"/api/auth/facebook/data-deletion/status/{Id}", "/api/auth/facebook/data-deletion/status/{code}")]
    [InlineData($"/API/Auth/Facebook/Data-Deletion/Status/{Id}", "/api/auth/facebook/data-deletion/status/{code}")]
    public void A_data_deletion_status_path_loses_its_code(string raw, string expected)
    {
        LogSafe.Path(raw).Should().Be(expected);
        Text(Written("RequestPath", raw), "RequestPath").Should().Be(expected);
    }

    [Theory]
    [InlineData($"/api/auth/magic-link/confirm?token={Id}", "/api/auth/magic-link/confirm?token={secret}")]
    [InlineData($"/hub?x=1&access_token={Id}&y=2", "/hub?x=1&access_token={secret}&y=2")]
    [InlineData($"/api/auth/callback?Code={Id}&State={Id}", "/api/auth/callback?Code={secret}&State={secret}")]
    [InlineData($"/api/public/action-links/{Id}?token={Id}", "/api/public/action-links/{token}?token={secret}")]
    [InlineData($"/a?%74oken={Id}", "/a?%74oken={secret}")]
    [InlineData($"/api/public/x/y?preview={Id}", "/api/public/x/y?preview={secret}")]
    public void A_credential_in_the_query_loses_its_value(string raw, string expected)
    {
        LogSafe.MaskSecrets(raw).Should().Be(expected);
        Text(Written("QueryString", raw), "QueryString").Should().Be(expected);
    }

    [Fact]
    public void A_query_with_no_credential_is_left_exactly_as_it_was()
    {
        var query = new string("/api/contents?type=post&page=2&tokens".AsSpan());

        ReferenceEquals(LogSafe.MaskSecrets(query), query).Should().BeTrue();
        Text(Written("QueryString", "?type=post"), "QueryString").Should().Be("?type=post");
    }

    [Theory]
    [InlineData($"/hubs/realtime?id={Id}", null, $"/hubs/realtime?id={{secret}}")]
    [InlineData($"/hubs/realtime/negotiate?negotiateVersion=1&id={Id}", null, $"/hubs/realtime/negotiate?negotiateVersion=1&id={{secret}}")]
    [InlineData($"/Base/Hubs/Realtime?ID={Id}", null, $"/Base/Hubs/Realtime?ID={{secret}}")]
    [InlineData($"?id={Id}", "/hubs/realtime", "?id={secret}")]
    public void The_hubs_connection_id_in_the_query_loses_its_value(string raw, string? route, string expected)
    {
        LogSafe.MaskSecrets(raw, route).Should().Be(expected);
    }

    [Theory]
    [InlineData($"/api/contents?id={Id}", null)]
    [InlineData($"/hubs/realtimes?id={Id}", null)]
    [InlineData($"?id={Id}", "/api/contents")]
    [InlineData($"?id={Id}", null)]
    public void An_id_in_the_query_of_any_other_route_is_left_as_it_was(string raw, string? route)
    {
        var query = new string(raw.AsSpan());

        ReferenceEquals(LogSafe.MaskSecrets(query, route), query).Should().BeTrue();
    }

    [Fact]
    public void The_query_of_a_hosting_event_is_judged_by_the_path_in_the_same_event()
    {
        var capture = new Capture();
        using var log = new LoggerConfiguration()
            .Enrich.WithProperty("Path", "/hubs/realtime")
            .Enrich.WithProperty("QueryString", $"?id={Id}&x=1")
            .Enrich.With<RequestPathEnricher>()
            .WriteTo.Sink(capture)
            .CreateLogger();

        log.Information("a line");

        Text(capture.Last!, "QueryString").Should().Be("?id={secret}&x=1");
    }

    /// <summary>
    /// Every word the classifier reads as a credential name, and every whole name it reads only for a query, so a
    /// name added to either is covered without a new test. The three token names are spellings the word "token" covers.
    /// </summary>
    public static TheoryData<string> EveryCredentialName() =>
        new(barakoCMS.Infrastructure.Security.CredentialNames.Words.Concat(barakoCMS.Infrastructure.Security.CredentialNames.WholeNames).Concat(["access_token", "id_token", "refresh_token"]));

    [Theory]
    [MemberData(nameof(EveryCredentialName))]
    public void Every_credential_name_loses_its_value_in_a_query_in_any_casing_and_spelling(string name)
    {
        foreach (var spelled in new[] { name, name.ToUpperInvariant(), name + "+", "%20" + name })
        {
            LogSafe.MaskSecrets($"/a?x=1&{spelled}={Id}&y=2")
                .Should().Be($"/a?x=1&{spelled}={{secret}}&y=2", $"'{spelled}' spells a credential name");
            Text(Written("QueryString", $"?{spelled}={Id}"), "QueryString").Should().Be($"?{spelled}={{secret}}");
        }
    }

    [Fact]
    public void A_query_is_judged_by_the_request_path_when_the_event_has_no_path_property()
    {
        var capture = new Capture();
        using var log = new LoggerConfiguration()
            .Enrich.WithProperty("RequestPath", "/hubs/realtime")
            .Enrich.WithProperty("QueryString", $"?id={Id}")
            .Enrich.With<RequestPathEnricher>()
            .WriteTo.Sink(capture)
            .CreateLogger();

        log.Information("a line");

        Text(capture.Last!, "QueryString").Should().Be("?id={secret}");
    }

    [Fact]
    public void The_extension_every_host_calls_masks_the_path_the_query_and_the_request_path_of_a_line()
    {
        var capture = new Capture();
        using var log = new LoggerConfiguration()
            .Enrich.WithProperty("RequestPath", $"/api/public/action-links/{Id}")
            .Enrich.WithProperty("Path", $"/api/workflow-callbacks/default/{Id}")
            .Enrich.WithProperty("QueryString", $"?token={Id}")
            .MaskRequestCredentials()
            .WriteTo.Sink(capture)
            .CreateLogger();

        log.Information("a line");

        Text(capture.Last!, "RequestPath").Should().Be("/api/public/action-links/{token}");
        Text(capture.Last!, "Path").Should().Be("/api/workflow-callbacks/default/{id}");
        Text(capture.Last!, "QueryString").Should().Be("?token={secret}");
        capture.Last!.Properties.Values.Should().NotContain(v => v.ToString().Contains(Id));
    }
}
