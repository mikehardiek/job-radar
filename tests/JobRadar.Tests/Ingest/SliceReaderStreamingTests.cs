using DuckDB.NET.Data;
using JobRadar.Ingest;

namespace JobRadar.Tests.Ingest;

/// <summary>The slice readers stream DuckDB results instead of materializing them.</summary>
public sealed class SliceReaderStreamingTests
{
    private CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_streaming_command_returns_the_first_row_before_the_result_is_complete()
    {
        await using var conn = new DuckDBConnection("Data Source=:memory:");
        await conn.OpenAsync(Ct);
        foreach (var sql in new[] { "SET threads = 1", SliceReader.StreamingBufferSetting })
        {
            await using var set = conn.CreateCommand();
            set.CommandText = sql;
            await set.ExecuteNonQueryAsync(Ct);
        }

        // Row 30,000 (about 150 MB of 5 KB strings in) raises an error. A materialized result, or a stream whose buffer
        // runs that far ahead, fails before the first row arrives; a streamed one hands out the first row and fails
        // only when the reader reaches the bad row.
        await using var cmd = SliceReader.StreamingCommand(conn,
            "SELECT CASE WHEN i < 30000 THEN repeat('x', 5000) ELSE error('late row ' || i) END FROM range(100000) t(i)");
        await using var r = await cmd.ExecuteReaderAsync(Ct);
        Assert.True(await r.ReadAsync(Ct));
        Assert.Equal(5000, r.GetString(0).Length);
        var ex = await Assert.ThrowsAnyAsync<Exception>(async () => { while (await r.ReadAsync(Ct)) { } });
        Assert.Contains("late row", ex.Message);
    }
}
