using BarakoCMS.AI;
using FluentAssertions;
using Marten;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Npgsql;
using Xunit;

namespace BarakoCMS.Tests;

/// <summary>
/// The AI module's start check runs its <c>pg_extension</c> query through a real Marten session
/// (issue #621). <c>AiVectorExtensionCheckTests</c> fakes the query; this one runs it.
/// </summary>
[Collection("Integration2")]
public class AiVectorExtensionCheckDatabaseTests(IntegrationTestFixture factory)
{
    private sealed class RecordingLogger : ILogger
    {
        public List<LogLevel> Levels { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter) => Levels.Add(logLevel);
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task The_query_reads_the_extension_through_a_real_session_absent_and_present()
    {
        // The vectors tables depend on the extension, so a drop fails while one is there.
        await VectorTestSupport.DropExtensionAsync(factory.ConnectionString);
        try
        {
            var absent = await RunAsync();
            absent.Result.Should().BeFalse();
            absent.Levels.Should().Equal(LogLevel.Information);

            await ExecuteAsync("CREATE EXTENSION vector SCHEMA public");

            var present = await RunAsync();
            present.Result.Should().BeTrue();
            present.Levels.Should().Equal(LogLevel.Information);
        }
        finally
        {
            await VectorTestSupport.DropExtensionAsync(factory.ConnectionString);
        }
    }

    private async Task<(bool? Result, List<LogLevel> Levels)> RunAsync()
    {
        using var scope = factory.Services.CreateScope();
        var session = scope.ServiceProvider.GetRequiredService<IQuerySession>();
        var logger = new RecordingLogger();
        var result = await VectorExtensionCheck.RunAsync(session, logger, Ct);
        return (result, logger.Levels);
    }

    private async Task ExecuteAsync(string sql)
    {
        await using var connection = new NpgsqlConnection(factory.ConnectionString);
        await connection.OpenAsync(Ct);
        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync(Ct);
    }
}
