using BarakoCMS.AI;
using FluentAssertions;
using Microsoft.Extensions.Logging;
using Xunit;

namespace BarakoCMS.Tests;

/// <summary>
/// The AI module's start check (issue #621) logs whether pgvector is installed. The query result is
/// faked here; <c>DbAppRoleScriptTests</c> runs the real query against a database with and without the extension.
/// </summary>
public class AiVectorExtensionCheckTests
{
    private sealed class RecordingLogger : ILogger
    {
        public List<(LogLevel Level, string Message)> Entries { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter) => Entries.Add((logLevel, formatter(state, exception)));
    }

    [Fact]
    public async Task It_reports_available_at_information_level_when_the_extension_exists()
    {
        var logger = new RecordingLogger();

        var result = await VectorExtensionCheck.RunAsync(_ => Task.FromResult(true), logger, Ct);

        result.Should().BeTrue();
        logger.Entries.Should().ContainSingle().Which.Should().Match<(LogLevel Level, string Message)>(
            e => e.Level == LogLevel.Information && e.Message.Contains("available"));
    }

    [Fact]
    public async Task It_says_at_information_level_and_names_the_pgvector_image_when_the_extension_is_missing()
    {
        var logger = new RecordingLogger();

        var result = await VectorExtensionCheck.RunAsync(_ => Task.FromResult(false), logger, Ct);

        result.Should().BeFalse();
        var entry = logger.Entries.Should().ContainSingle().Subject;
        entry.Level.Should().Be(LogLevel.Information, "search falls back to ranking in the application without it");
        entry.Message.Should().Contain("unavailable").And.Contain("pgvector/pgvector:pg16").And.Contain("Semantic search keeps its current path");
    }

    [Fact]
    public async Task A_failed_read_is_a_warning_and_does_not_throw()
    {
        var logger = new RecordingLogger();

        var result = await VectorExtensionCheck.RunAsync(
            _ => throw new InvalidOperationException("no connection"), logger, Ct);

        result.Should().BeNull();
        logger.Entries.Should().ContainSingle().Which.Level.Should().Be(LogLevel.Warning);
    }

    [Fact]
    public async Task A_cancelled_read_is_not_swallowed()
    {
        var act = () => VectorExtensionCheck.RunAsync(
            _ => throw new OperationCanceledException(), new RecordingLogger(), Ct);

        await act.Should().ThrowAsync<OperationCanceledException>();
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;
}
