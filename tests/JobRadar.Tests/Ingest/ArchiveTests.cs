using DuckDB.NET.Data;
using JobRadar.Core.Ingest;
using JobRadar.Data.Files;
using JobRadar.Ingest;

namespace JobRadar.Tests.Ingest;

public sealed class ArchiveTests : IDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private static readonly DateTimeOffset At = new(2026, 11, 20, 15, 30, 3, TimeSpan.Zero);
    private readonly string _dir = Directory.CreateTempSubdirectory("jr-archive-").FullName;

    public void Dispose()
    {
        try { Directory.Delete(_dir, true); } catch (IOException) { }
    }

    [Fact]
    public async Task Writes_rows_tenant_status_and_manifest_under_the_snapshot_folder_and_prunes_old_folders()
    {
        var store = new FolderFileStore(_dir);
        await store.WriteAsync($"{Archive.Folder(At.AddDays(-91))}/manifest.json", new MemoryStream([1]), Ct);
        await store.WriteAsync($"{Archive.Folder(At.AddDays(-89))}/manifest.json", new MemoryStream([1]), Ct);

        var rows = new[] { StageRow.Make("a1"), StageRow.Make("a2", title: "Backend Engineer") };
        await Archive.WriteAsync(store, At, rows, [new TenantStatusRow("greenhouse", "example", "Example Co", "ok")], "{\"m\":1}", Ct, archiveDays: 90);

        Assert.Equal("archive/20261120T153003Z", Archive.Folder(At));
        Assert.True(await Archive.ExistsAsync(store, At, Ct));
        Assert.False(await store.ExistsAsync($"{Archive.Folder(At.AddDays(-91))}/manifest.json", Ct));
        Assert.True(await store.ExistsAsync($"{Archive.Folder(At.AddDays(-89))}/manifest.json", Ct));

        var path = Path.Combine(_dir, "archive", "20261120T153003Z", Archive.RowsFile).Replace("'", "''");
        using var conn = new DuckDBConnection("Data Source=:memory:");
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = $"SELECT string_agg(ats_id, ',' ORDER BY ats_id), max(title) FROM read_parquet('{path}')";
        using (var r = cmd.ExecuteReader())
        {
            Assert.True(r.Read());
            Assert.Equal(("a1,a2", "Senior Software Engineer"), (r.GetString(0), r.GetString(1)));
        }
        cmd.CommandText = $"SELECT DISTINCT compression FROM parquet_metadata('{path}')";
        using (var r = cmd.ExecuteReader())
        {
            Assert.True(r.Read());
            Assert.Equal("ZSTD", r.GetString(0), ignoreCase: true);
        }
    }
}
