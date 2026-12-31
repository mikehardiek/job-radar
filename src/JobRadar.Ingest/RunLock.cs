using System.Data;
using Microsoft.Data.SqlClient;

namespace JobRadar.Ingest;

/// <summary>
/// The run lock: a dedicated open connection holding <c>sp_getapplock 'jobradar-run' Exclusive Session</c>. Disposing
/// releases the lock and closes the connection. The connection is not pooled, so a crashed process never leaves the
/// lock held by an idle pooled session.
/// </summary>
public sealed class RunLock : IAsyncDisposable
{
    public const string Resource = "jobradar-run";

    private readonly SqlConnection _conn;

    private RunLock(SqlConnection conn) => _conn = conn;

    /// <summary>Takes the lock without waiting. Returns null when another session holds it.</summary>
    public static async Task<RunLock?> TryAcquireAsync(string connectionString, CancellationToken ct = default)
    {
        var builder = new SqlConnectionStringBuilder(connectionString) { Pooling = false };
        var conn = new SqlConnection(builder.ConnectionString);
        try
        {
            await conn.OpenAsync(ct);
            await using var cmd = conn.CreateCommand();
            cmd.CommandTimeout = JobMerger.CommandTimeoutSeconds;
            cmd.CommandText = "sp_getapplock";
            cmd.CommandType = CommandType.StoredProcedure;
            cmd.Parameters.Add("@Resource", SqlDbType.NVarChar, 255).Value = Resource;
            cmd.Parameters.Add("@LockMode", SqlDbType.VarChar, 32).Value = "Exclusive";
            cmd.Parameters.Add("@LockOwner", SqlDbType.VarChar, 32).Value = "Session";
            cmd.Parameters.Add("@LockTimeout", SqlDbType.Int).Value = 0;
            var result = cmd.Parameters.Add("@Result", SqlDbType.Int);
            result.Direction = ParameterDirection.ReturnValue;
            await cmd.ExecuteNonQueryAsync(ct);
            if ((int)result.Value >= 0) return new RunLock(conn);
        }
        catch
        {
            await conn.DisposeAsync();
            throw;
        }
        await conn.DisposeAsync();
        return null;
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            if (_conn.State == ConnectionState.Open)
            {
                await using var cmd = _conn.CreateCommand();
                cmd.CommandText = "sp_releaseapplock";
                cmd.CommandType = CommandType.StoredProcedure;
                cmd.Parameters.Add("@Resource", SqlDbType.NVarChar, 255).Value = Resource;
                cmd.Parameters.Add("@LockOwner", SqlDbType.VarChar, 32).Value = "Session";
                await cmd.ExecuteNonQueryAsync();
            }
        }
        catch (SqlException)
        {
            // Closing the unpooled session below releases the lock anyway.
        }
        await _conn.DisposeAsync();
    }
}
