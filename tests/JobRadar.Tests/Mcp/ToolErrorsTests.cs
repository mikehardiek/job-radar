using JobRadar.App.Applications;
using JobRadar.Mcp;
using JobRadar.Tests.Data;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging;
using ModelContextProtocol;

namespace JobRadar.Tests.Mcp;

public sealed class ToolErrorsTests
{
    private readonly ListLogger _log = new();

    private Task<int> Run(Exception e) => ToolErrors.RunAsync<int>(() => throw e, _log);

    [Fact]
    public async Task Result_is_returned()
        => Assert.Equal(7, await ToolErrors.RunAsync(() => Task.FromResult(7), _log));

    [Fact]
    public async Task McpException_passes_unchanged()
    {
        var original = new McpException("The database is unreachable. Is LocalDB running?");
        var e = await Assert.ThrowsAsync<McpException>(() => Run(original));
        Assert.Same(original, e);
    }

    [Fact]
    public async Task ArgumentException_becomes_McpException()
    {
        var e = await Assert.ThrowsAsync<McpException>(() => Run(new ArgumentException("Company is required.")));
        Assert.Equal("Company is required.", e.Message);
    }

    [Fact]
    public async Task ArgumentException_message_without_parameter_suffix()
    {
        var e = await Assert.ThrowsAsync<McpException>(() => Run(new ArgumentException("Title is too long.", "title")));
        Assert.Equal("Title is too long.", e.Message);
    }

    [Fact]
    public async Task KeyNotFoundException_becomes_McpException()
    {
        var e = await Assert.ThrowsAsync<McpException>(() => Run(new KeyNotFoundException("No application 42.")));
        Assert.Equal("No application 42.", e.Message);
    }

    [Fact]
    public async Task TrackerRuleException_becomes_McpException()
    {
        var e = await Assert.ThrowsAsync<McpException>(() => Run(new TrackerRuleException("A rejected application cannot move to offer.")));
        Assert.Equal("A rejected application cannot move to offer.", e.Message);
    }

    [Fact]
    public async Task Unexpected_exception_is_generic_and_logged()
    {
        var e = await Assert.ThrowsAsync<McpException>(() => Run(new InvalidOperationException("secret detail")));

        Assert.Equal("Internal error. See the Job Radar MCP log.", e.Message);
        var entry = Assert.Single(_log.Entries);
        Assert.Equal(LogLevel.Error, entry.Level);
        Assert.IsType<InvalidOperationException>(entry.Exception);
    }

    [Fact]
    public async Task Cancellation_passes_unchanged()
        => await Assert.ThrowsAsync<OperationCanceledException>(() => Run(new OperationCanceledException()));

    [Fact]
    [Trait("Category", "Integration")]
    public async Task Lock_timeout_is_busy()
    {
        var e = await Assert.ThrowsAsync<McpException>(() => ToolErrors.RunAsync(() => ThrowSql(50001), _log));
        Assert.Equal("The application is busy. Try again.", e.Message);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task Other_sql_error_is_generic_and_logged()
    {
        var e = await Assert.ThrowsAsync<McpException>(() => ToolErrors.RunAsync(() => ThrowSql(50002), _log));
        Assert.Equal("Internal error. See the Job Radar MCP log.", e.Message);
        Assert.IsType<SqlException>(Assert.Single(_log.Entries).Exception);
    }

    /// <summary>A real SqlException with the given number, raised by LocalDB's master database (nothing is created).</summary>
    private static async Task<int> ThrowSql(int number)
    {
        var builder = new SqlConnectionStringBuilder(SqlFixture.NewDatabaseConnectionString()) { InitialCatalog = "master" };
        await using var connection = new SqlConnection(builder.ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = $"THROW {number}, 'Could not lock the application.', 1;";
        return await command.ExecuteNonQueryAsync();
    }
}

internal sealed class ListLogger : ILogger
{
    public sealed record Entry(LogLevel Level, string Message, Exception? Exception);

    public List<Entry> Entries { get; } = [];

    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

    public bool IsEnabled(LogLevel logLevel) => true;

    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        => Entries.Add(new Entry(logLevel, formatter(state, exception), exception));
}
