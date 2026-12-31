using JobRadar.Core.Facts;
using JobRadar.Core.Ingest;
using JobRadar.Core.Text;
using JobRadar.Data;
using JobRadar.Data.Entities;
using JobRadar.Ingest;
using JobRadar.Tests.Data;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;

namespace JobRadar.Tests.Ingest;

public sealed class FactsStorageTests : IClassFixture<SqlFixture>, IDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private static readonly string[] Phrases = ["work from home", "fully remote"];
    private static readonly string Lexicon = RemoteSignals.LexiconHash(Phrases);
    private static readonly DateTimeOffset Now = new(2026, 11, 20, 12, 0, 0, TimeSpan.Zero);
    private const string TexasText = "We can only hire remote employees in Texas.";

    private readonly SqlFixture _db;
    private readonly MergeHarness _h;
    private readonly string _dir = Directory.CreateTempSubdirectory("jr-facts-").FullName;

    public FactsStorageTests(SqlFixture db)
    {
        _db = db;
        _h = new MergeHarness(db.ConnectionString);
        using var ctx = db.NewContext();
        ctx.Database.ExecuteSql($"DELETE FROM VerdictChanges; DELETE FROM Verdicts; DELETE FROM JobDescriptions; DELETE FROM Jobs; DELETE FROM Decisions;");
        new Staging(db.ConnectionString).TruncateAllAsync(CancellationToken.None).GetAwaiter().GetResult();
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, true); } catch (IOException) { }
    }

    private static StapplyRow Row(string id, string md5 = "c") => StageRow.Make(id) with { DescriptionMd5 = new string(md5[0], 32) };

    private SliceReader Reader() => new(new FolderStapplySource(_dir), new IngestOptions
    {
        DuckDbTempDirectory = Path.Combine(_dir, "tmp"), DuckDbThreads = 1, DuckDbMemoryLimit = "256MB",
    });

    private static IReadOnlyDictionary<string, SliceInfo> Slices() => new Dictionary<string, SliceInfo>
    {
        ["greenhouse"] = new("greenhouse", "https://storage.example.test/jobs/v1/greenhouse.parquet", "", 0, 0),
    };

    private void WriteSlice(params (string Id, string? Description)[] rows)
        => ParquetFixture.Write(Path.Combine(_dir, "greenhouse.parquet"), rows.Select(r => (IReadOnlyDictionary<string, object?>)new Dictionary<string, object?>
        {
            ["ats_type"] = "greenhouse", ["ats_id"] = r.Id, ["description"] = r.Description,
        }));

    private async Task MergeDescriptionsAsync(long run)
    {
        await using var conn = new SqlConnection(_db.ConnectionString);
        await conn.OpenAsync(Ct);
        await using var tx = (SqlTransaction)await conn.BeginTransactionAsync(Ct);
        await DescriptionMerger.MergeAsync(conn, tx, run, Now, Ct);
        await tx.CommitAsync(Ct);
    }

    private async Task<Dictionary<string, long>> JobIdsAsync()
    {
        await using var db = _db.NewContext();
        return await db.Jobs.AsNoTracking().ToDictionaryAsync(j => j.AtsId, j => j.Id, Ct);
    }

    private async Task AddDescriptionAsync(long jobId, string text, int? factsVersion, string? factsJson)
    {
        await using var db = _db.NewContext();
        db.JobDescriptions.Add(new JobDescriptionRow
        {
            JobId = jobId, Compressed = DescriptionCompression.Compress(text), Length = text.Length,
            DescriptionHash = new string('a', 64), SourceMd5 = new string('c', 32), LexiconHash = Lexicon,
            FactsVersion = factsVersion, FactsJson = factsJson, FetchedAt = Now,
        });
        await db.SaveChangesAsync(Ct);
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Fetched_description_stores_facts()
    {
        await _h.MergeAsync(MergeHarness.Snap(1), [Row("1"), Row("2"), Row("3")], ct: Ct);
        WriteSlice(("1", "Base salary: $120,000 - $150,000"), ("2", null));
        await new Staging(_db.ConnectionString).WriteRowsAsync(500, [Row("1"), Row("2"), Row("3")], Ct);

        await new DescriptionFetcher(_db.ConnectionString, Phrases)
            .FetchAsync(Reader(), Slices(), [("greenhouse", "1"), ("greenhouse", "2"), ("greenhouse", "3")], 500, Ct);
        await MergeDescriptionsAsync(500);

        var ids = await JobIdsAsync();
        await using var db = _db.NewContext();
        var one = await db.JobDescriptions.AsNoTracking().SingleAsync(d => d.JobId == ids["1"], Ct);
        Assert.Equal(JobFacts.CurrentVersion, one.FactsVersion);
        var facts = JobFacts.FromJson(one.FactsJson);
        Assert.NotNull(facts);
        Assert.Single(facts.Pay);

        var empty = await db.JobDescriptions.AsNoTracking().SingleAsync(d => d.JobId == ids["2"], Ct);
        Assert.Equal(JobFacts.CurrentVersion, empty.FactsVersion);
        Assert.Empty(JobFacts.FromJson(empty.FactsJson)!.Pay);

        var failed = await db.JobDescriptions.AsNoTracking().SingleAsync(d => d.JobId == ids["3"], Ct);
        Assert.True(failed.FetchFailed);
        Assert.Null(failed.FactsJson);
        Assert.Null(failed.FactsVersion);
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Stale_facts_version_is_recomputed_without_a_fetch()
    {
        await _h.MergeAsync(MergeHarness.Snap(1), [Row("1"), Row("2"), Row("3")], ct: Ct);
        var ids = await JobIdsAsync();
        await AddDescriptionAsync(ids["1"], "text", 0, "{}");
        await AddDescriptionAsync(ids["2"], "text", JobFacts.CurrentVersion, "{}");
        await AddDescriptionAsync(ids["3"], "text", null, null);
        await new Staging(_db.ConnectionString).WriteRowsAsync(600, [Row("1"), Row("2"), Row("3")], Ct);

        var work = await DescriptionFetchSet.SelectAsync(
            _db.ConnectionString, 600, [("greenhouse", "1"), ("greenhouse", "2"), ("greenhouse", "3")], Lexicon,
            JobFacts.CurrentVersion, Ct);

        Assert.Empty(work.Fetch);
        Assert.Equal(["1", "3"], work.Recompute.Select(w => w.AtsId).Order(StringComparer.Ordinal));
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Backfill_updates_only_stale_rows_and_skips_null_text()
    {
        await _h.MergeAsync(MergeHarness.Snap(1), [Row("current"), Row("stale"), Row("nulltext")], ct: Ct);
        var ids = await JobIdsAsync();
        const string Sentinel = "{\"sentinel\":true}";
        await AddDescriptionAsync(ids["current"], "Base salary: $120,000 - $150,000", JobFacts.CurrentVersion, Sentinel);
        await AddDescriptionAsync(ids["stale"], "Base salary: $120,000 - $150,000", 0, null);
        await using (var db = _db.NewContext())
        {
            db.JobDescriptions.Add(new JobDescriptionRow { JobId = ids["nulltext"], Compressed = null, FetchFailed = false, FactsVersion = null, FetchedAt = Now });
            await db.SaveChangesAsync(Ct);
        }

        var n = await FactsBackfill.RunAsync(_db.ConnectionString, TimeProvider.System, Ct);

        Assert.Equal(new FactsBackfillResult(1, 0), n);
        await using var read = _db.NewContext();
        var current = await read.JobDescriptions.AsNoTracking().SingleAsync(d => d.JobId == ids["current"], Ct);
        Assert.Equal(Sentinel, current.FactsJson);
        var stale = await read.JobDescriptions.AsNoTracking().SingleAsync(d => d.JobId == ids["stale"], Ct);
        Assert.Equal(JobFacts.CurrentVersion, stale.FactsVersion);
        Assert.Single(JobFacts.FromJson(stale.FactsJson)!.Pay);
        var nulled = await read.JobDescriptions.AsNoTracking().SingleAsync(d => d.JobId == ids["nulltext"], Ct);
        Assert.Null(nulled.FactsVersion);
        Assert.Null(nulled.FactsJson);
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Backfill_stores_empty_facts_for_unreadable_text_and_counts_it()
    {
        await _h.MergeAsync(MergeHarness.Snap(1), [Row("good"), Row("corrupt")], ct: Ct);
        var ids = await JobIdsAsync();
        await AddDescriptionAsync(ids["good"], "Base salary: $120,000 - $150,000", 0, null);
        await using (var db = _db.NewContext())
        {
            db.JobDescriptions.Add(new JobDescriptionRow
            {
                JobId = ids["corrupt"], Compressed = [1, 2, 3, 4, 5], Length = 5,
                DescriptionHash = new string('a', 64), SourceMd5 = new string('c', 32), LexiconHash = Lexicon,
                FactsVersion = null, FactsJson = null, FetchedAt = Now,
            });
            await db.SaveChangesAsync(Ct);
        }

        var (code, output, _) = TestCli.Run("facts", "backfill", "--connection", _db.ConnectionString);

        Assert.Equal(0, code);
        Assert.Contains("Facts updated: 2" + Environment.NewLine + "Extraction failures: 1", output);
        await using var read = _db.NewContext();
        var corrupt = await read.JobDescriptions.AsNoTracking().SingleAsync(d => d.JobId == ids["corrupt"], Ct);
        Assert.Equal(JobFacts.CurrentVersion, corrupt.FactsVersion);
        var facts = JobFacts.FromJson(corrupt.FactsJson)!;
        Assert.Empty(facts.Pay);
        Assert.Null(facts.Remote);

        // Stored at the current version, the row is not read again.
        Assert.Equal(new FactsBackfillResult(0, 0), await FactsBackfill.RunAsync(_db.ConnectionString, TimeProvider.System, Ct));
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Backfill_exits_busy_when_the_run_lock_is_held()
    {
        await using var held = await RunLock.TryAcquireAsync(_db.ConnectionString, Ct);
        Assert.NotNull(held);

        await Assert.ThrowsAsync<RunBusyException>(() => FactsBackfill.RunAsync(_db.ConnectionString, TimeProvider.System, Ct));

        var (code, _, err) = TestCli.Run("facts", "backfill", "--connection", _db.ConnectionString);
        Assert.Equal(1, code);
        Assert.Contains(IngestRun.BusyMessage, err);
    }

    private async Task<JobRow> AddRemoteJobAsync(string id)
    {
        var job = new JobRow
        {
            AtsType = "greenhouse", AtsId = id, Tenant = "example", Url = "https://careers.example.com/jobs?gh_jid=" + id,
            Company = "Example Co", CompanyNorm = Normalize.Company("Example Co"), Title = "Senior Software Engineer",
            TitleNorm = Normalize.Title("Senior Software Engineer"), Location = "Remote",
            LocationCountriesJson = "[\"US\"]", CountryIso = "US", Workplace = Workplace.Remote,
            FirstSeen = Now.AddDays(-3), StapplyLastSeen = Now, StapplyLastSeenSnapshot = Now, Status = JobStatus.Open,
            RowHash = new string('0', 64),
        };
        await using var db = _db.NewContext();
        db.Jobs.Add(job);
        await db.SaveChangesAsync(Ct);
        return job;
    }

    private async Task<VerdictRow> PrefilterAsync(long jobId)
    {
        await using var conn = new SqlConnection(_db.ConnectionString);
        await conn.OpenAsync(Ct);
        await using var tx = (SqlTransaction)await conn.BeginTransactionAsync(Ct);
        await PrefilterService.RunAsync(conn, tx, 42,
            new PrefilterRunInputs(TestProfiles.LoadFixture(), new HashSet<(string, string)>(), Now), Ct);
        await tx.CommitAsync(Ct);
        await using var read = _db.NewContext();
        return await read.Verdicts.AsNoTracking().SingleAsync(x => x.JobId == jobId, Ct);
    }

    private static string TexasFactsJson() => TextFacts.From(TexasText).ToJson();

    [Fact, Trait("Category", "Integration")]
    public async Task Prefilter_reads_facts()
    {
        var job = await AddRemoteJobAsync("pf-1");
        await AddDescriptionAsync(job.Id, TexasText, JobFacts.CurrentVersion, TexasFactsJson());

        var v = await PrefilterAsync(job.Id);

        Assert.Equal(VerdictValues.StateRemoved, v.State);
        Assert.Equal("remote_state", v.RemovedBy);
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Old_facts_of_a_failed_refetch_are_ignored()
    {
        var job = await AddRemoteJobAsync("pf-2");
        await AddDescriptionAsync(job.Id, TexasText, JobFacts.CurrentVersion, TexasFactsJson());

        // A refetch fails: the merger keeps the stored text and facts but flags the row.
        await new Staging(_db.ConnectionString).WriteRowsAsync(700, [Row("pf-2")], Ct);
        await using (var conn = new SqlConnection(_db.ConnectionString))
        {
            await conn.OpenAsync(Ct);
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = "INSERT INTO IngestStageDescriptions (RunId, AtsType, AtsId, Length, RemotePhraseHit, FetchFailed, FetchedAt) VALUES (700, 'greenhouse', 'pf-2', 0, 0, 1, SYSDATETIMEOFFSET())";
            await cmd.ExecuteNonQueryAsync(Ct);
        }
        await MergeDescriptionsAsync(700);

        await using (var db = _db.NewContext())
        {
            var d = await db.JobDescriptions.AsNoTracking().SingleAsync(x => x.JobId == job.Id, Ct);
            Assert.True(d.FetchFailed);
            Assert.NotNull(d.FactsJson);
        }

        var v = await PrefilterAsync(job.Id);
        Assert.NotEqual("remote_state", v.RemovedBy);
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Facts_of_an_old_version_are_ignored()
    {
        var job = await AddRemoteJobAsync("pf-3");
        await AddDescriptionAsync(job.Id, TexasText, 0, TexasFactsJson());

        var v = await PrefilterAsync(job.Id);

        Assert.NotEqual("remote_state", v.RemovedBy);
    }
}
