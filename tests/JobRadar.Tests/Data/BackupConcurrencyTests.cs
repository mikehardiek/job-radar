using JobRadar.App.Actions;
using JobRadar.Data.Backup;
using JobRadar.Data.Entities;
using JobRadar.Data.Files;
using JobRadar.Tests.App;
using Microsoft.EntityFrameworkCore;

namespace JobRadar.Tests.Data;

/// <summary>A backup export runs while the user sorts on the phone: the marks must not wait for it, nor deadlock with it.</summary>
public sealed class BackupConcurrencyTests : AppWorldBase, IClassFixture<SqlFixture>, IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "jobradar-bkc-" + Guid.NewGuid().ToString("N"));

    public BackupConcurrencyTests(SqlFixture db) : base(db)
    {
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    /// <summary>A folder store that stops the export when it starts writing <c>JobActions.json</c>, until released.</summary>
    private sealed class PausingStore(string root) : IFileStore
    {
        private readonly FolderFileStore _inner = new(root);

        public TaskCompletionSource Reached { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task<Stream> OpenWriteAsync(string path, CancellationToken ct)
        {
            if (path.EndsWith("/JobActions.json", StringComparison.Ordinal))
            {
                Reached.TrySetResult();
                await Release.Task.WaitAsync(ct);
            }

            return await _inner.OpenWriteAsync(path, ct);
        }

        public Task WriteAsync(string path, Stream content, CancellationToken ct) => _inner.WriteAsync(path, content, ct);
        public Task<Stream> OpenReadAsync(string path, CancellationToken ct) => _inner.OpenReadAsync(path, ct);
        public Task<IReadOnlyList<string>> ListAsync(string prefix, CancellationToken ct) => _inner.ListAsync(prefix, ct);
        public Task<bool> ExistsAsync(string path, CancellationToken ct) => _inner.ExistsAsync(path, ct);
        public Task DeleteAsync(string path, CancellationToken ct) => _inner.DeleteAsync(path, ct);
    }

    [Fact, Trait("Category", "Integration")]
    public async Task A_mark_completes_while_an_export_is_open_and_the_export_stays_one_consistent_read()
    {
        var job = await AddKeptAsync(company: "Acme Widgets", hash: "bc1");
        var store = new PausingStore(_root);
        var export = Task.Run(() => new BackupService(Db.NewContext).ExportAsync(store, "bk", Ct), Ct);
        try
        {
            // The export has read Decisions, Jobs and the rest under its transaction and holds it open.
            await store.Reached.Task.WaitAsync(TimeSpan.FromSeconds(60), Ct);

            // "Pass, never show this company" writes Decisions (already read by the export) and JobActions (not yet read).
            var pass = new ActionService(Db.ConnectionString, Clock).PassAsync(job, true, Ct);
            var first = await Task.WhenAny(pass, Task.Delay(TimeSpan.FromSeconds(10), Ct));
            Assert.Same(pass, first);
            await pass;
        }
        finally
        {
            store.Release.TrySetResult();
        }

        var manifest = await export;
        // The export saw the database as it was when it started: neither the mark nor its decision.
        Assert.Equal(0, manifest.Tables.Single(t => t.Name == "JobActions").Rows);
        Assert.Equal(0, manifest.Tables.Single(t => t.Name == "Decisions").Rows);
        await using var db = Db.NewContext();
        Assert.Equal(JobActionKinds.Passed, (await db.JobActions.SingleAsync(Ct)).Action);
    }
}
