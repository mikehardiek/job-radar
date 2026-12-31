using System.Collections.Concurrent;
using System.Data;
using System.Runtime.ExceptionServices;
using System.Threading.Channels;
using JobRadar.Data.Entities;
using Microsoft.Data.SqlClient;

namespace JobRadar.Screening;

/// <summary>
/// The single consumer that stores screening results: each row added is inserted (and so committed) on the writer's own
/// connection as soon as it arrives, so a paid result never waits in memory for the rest of the run. Rows already added
/// are written even after the caller's cancellation. If an insert fails, the consumer stops and <c>onFault</c> runs (the
/// service uses it to stop starting calls; calls in flight still finish and add their rows). <see cref="Add"/> never
/// throws. <see cref="CompleteAsync"/> gathers the failed row, every row queued behind it and every row added after the
/// fault, inserts each once more on a new connection, and throws the original insert exception if any is still unsaved.
/// </summary>
public sealed class ScreeningWriter
{
    private const int StopReasonMax = 30;

    private readonly string connectionString;
    private readonly Action? onFault;
    private readonly Channel<ScreeningRow> channel =
        Channel.CreateUnbounded<ScreeningRow>(new UnboundedChannelOptions { SingleReader = true });
    private readonly ConcurrentQueue<ScreeningRow> late = new();
    private readonly Task consumer;
    private ScreeningRow? failedRow;
    private ExceptionDispatchInfo? fault;
    private int written;

    public ScreeningWriter(string connectionString, Action? onFault = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);
        this.connectionString = connectionString;
        this.onFault = onFault;
        consumer = Task.Run(ConsumeAsync);
    }

    /// <summary>Rows inserted so far.</summary>
    public int Written => Volatile.Read(ref written);

    /// <summary>
    /// Queues a row for insert. Never throws: a row added after a fault, or while <see cref="CompleteAsync"/> is still
    /// draining, is kept for its final insert. A row added after <see cref="CompleteAsync"/> has drained is dropped (no
    /// caller adds rows after completing the writer).
    /// </summary>
    public void Add(ScreeningRow row)
    {
        ArgumentNullException.ThrowIfNull(row);
        if (!channel.Writer.TryWrite(row)) late.Enqueue(row);
    }

    /// <summary>
    /// Stops taking rows, waits until every queued row is stored, inserts once more any row left by an insert failure,
    /// and throws the insert exception if a row is still unsaved.
    /// </summary>
    public async Task CompleteAsync()
    {
        channel.Writer.TryComplete();
        await consumer;

        var pending = new List<ScreeningRow>();
        if (failedRow is not null) pending.Add(failedRow);
        while (channel.Reader.TryRead(out var queued)) pending.Add(queued);
        while (late.TryDequeue(out var added)) pending.Add(added);
        if (pending.Count == 0) return;

        // One more try for each row, on a new connection; the original failure wins if any row is still unsaved.
        var unsaved = pending.Count;
        ExceptionDispatchInfo? firstError = null;
        try
        {
            await using var conn = new SqlConnection(connectionString);
            await conn.OpenAsync(CancellationToken.None);
            foreach (var row in pending)
            {
                try
                {
                    await InsertAsync(conn, row);
                    Interlocked.Increment(ref written);
                    unsaved--;
                }
                catch (Exception e)
                {
                    firstError ??= ExceptionDispatchInfo.Capture(e);
                }
            }
        }
        catch (Exception e)
        {
            firstError ??= ExceptionDispatchInfo.Capture(e);
        }
        if (unsaved > 0) (fault ?? firstError)!.Throw();
    }

    private async Task ConsumeAsync()
    {
        SqlConnection? conn = null;
        ScreeningRow? current = null;
        try
        {
            // Never the caller's token: a row that reached the writer has been paid for and is stored.
            while (await channel.Reader.WaitToReadAsync(CancellationToken.None))
            {
                while (channel.Reader.TryRead(out current))
                {
                    if (conn is null)
                    {
                        conn = new SqlConnection(connectionString);
                        await conn.OpenAsync(CancellationToken.None);
                    }
                    await InsertAsync(conn, current);
                    Interlocked.Increment(ref written);
                    current = null;
                }
            }
        }
        catch (Exception e)
        {
            failedRow = current;
            fault = ExceptionDispatchInfo.Capture(e);
            channel.Writer.TryComplete();
            onFault?.Invoke();
        }
        finally
        {
            if (conn is not null) await conn.DisposeAsync();
        }
    }

    private static async Task InsertAsync(SqlConnection conn, ScreeningRow row)
    {
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            INSERT INTO Screenings (JobId, Kind, [Rule], DescriptionHash, Model, PromptVersion, State, Reason, CountsAsAttempt,
                StopReason, ResultJson, QuoteVerified, ChecksJson, FieldsHash, Transport, RunId, Attempt, InputTokens, OutputTokens, CacheWriteTokens,
                CacheReadTokens, CostUsd, CreatedAt)
            VALUES (@jobId, @kind, @rule, @hash, @model, @version, @state, @reason, @counts, @stop, @json, @quote, @checks, @fieldsHash, @transport,
                @runId, @attempt, @input, @output, @cacheWrite, @cacheRead, @cost, @createdAt);
            """;
        object Db(object? v) => v ?? DBNull.Value;
        cmd.Parameters.Add("@jobId", SqlDbType.BigInt).Value = row.JobId;
        cmd.Parameters.Add("@kind", SqlDbType.VarChar, 20).Value = row.Kind;
        cmd.Parameters.Add("@rule", SqlDbType.VarChar, 40).Value = Db(row.Rule);
        cmd.Parameters.Add("@hash", SqlDbType.VarChar, 64).Value = row.DescriptionHash;
        cmd.Parameters.Add("@model", SqlDbType.VarChar, 50).Value = row.Model;
        cmd.Parameters.Add("@version", SqlDbType.VarChar, 30).Value = row.PromptVersion;
        cmd.Parameters.Add("@state", SqlDbType.VarChar, 20).Value = row.State;
        cmd.Parameters.Add("@reason", SqlDbType.NVarChar, 400).Value = Db(row.Reason);
        cmd.Parameters.Add("@counts", SqlDbType.Bit).Value = row.CountsAsAttempt;
        cmd.Parameters.Add("@stop", SqlDbType.VarChar, StopReasonMax).Value =
            row.StopReason.Length > StopReasonMax ? row.StopReason[..StopReasonMax] : row.StopReason;
        cmd.Parameters.Add("@json", SqlDbType.NVarChar, -1).Value = Db(row.ResultJson);
        cmd.Parameters.Add("@quote", SqlDbType.Bit).Value = Db(row.QuoteVerified);
        cmd.Parameters.Add("@checks", SqlDbType.NVarChar, -1).Value = Db(row.ChecksJson);
        cmd.Parameters.Add("@fieldsHash", SqlDbType.VarChar, 16).Value = Db(row.FieldsHash);
        cmd.Parameters.Add("@transport", SqlDbType.VarChar, 10).Value = row.Transport;
        cmd.Parameters.Add("@runId", SqlDbType.BigInt).Value = Db(row.RunId);
        cmd.Parameters.Add("@attempt", SqlDbType.Int).Value = row.Attempt;
        cmd.Parameters.Add("@input", SqlDbType.BigInt).Value = row.InputTokens;
        cmd.Parameters.Add("@output", SqlDbType.BigInt).Value = row.OutputTokens;
        cmd.Parameters.Add("@cacheWrite", SqlDbType.BigInt).Value = row.CacheWriteTokens;
        cmd.Parameters.Add("@cacheRead", SqlDbType.BigInt).Value = row.CacheReadTokens;
        var cost = cmd.Parameters.Add("@cost", SqlDbType.Decimal);
        cost.Precision = 10;
        cost.Scale = 6;
        cost.Value = row.CostUsd;
        cmd.Parameters.Add("@createdAt", SqlDbType.DateTimeOffset).Value = row.CreatedAt;
        await cmd.ExecuteNonQueryAsync(CancellationToken.None);
    }
}
