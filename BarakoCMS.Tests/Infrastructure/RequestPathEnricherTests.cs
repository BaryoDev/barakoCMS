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
    public void A_callback_address_in_RequestPath_loses_its_id(string raw, string expected)
    {
        var written = Written("RequestPath", raw);

        Text(written, "RequestPath").Should().Be(expected);
        written.Properties.Values.Should().NotContain(v => v.ToString().Contains(Id));
    }

    [Fact]
    public void A_path_that_is_not_a_callback_keeps_its_text_and_loses_control_characters_in_RequestPath()
    {
        Text(Written("RequestPath", "/api/contents/abc"), "RequestPath").Should().Be("/api/contents/abc");
        Text(Written("RequestPath", "/a\nFATAL bogus"), "RequestPath").Should().Be("/a FATAL bogus");
    }

    [Fact]
    public void A_Path_property_is_rewritten_only_when_it_holds_a_callback_address()
    {
        Text(Written("Path", $"/api/workflow-callbacks/default/{Id}"), "Path").Should().Be("/api/workflow-callbacks/default/{id}");
        Text(Written("Path", "/var/data/file\nname"), "Path").Should().Be("/var/data/file\nname");
    }
}
