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

public sealed class DescriptionFetcherTests : IClassFixture<SqlFixture>, IDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private static readonly string[] Phrases = ["work from home", "fully remote"];
    private static readonly string Lexicon = RemoteSignals.LexiconHash(Phrases);
    private static readonly DateTimeOffset Now = new(2026, 11, 20, 12, 0, 0, TimeSpan.Zero);

    private readonly SqlFixture _db;
    private readonly MergeHarness _h;
    private readonly string _dir = Directory.CreateTempSubdirectory("jr-desc-").FullName;

    public DescriptionFetcherTests(SqlFixture db)
    {
        _db = db;
        _h = new MergeHarness(db.ConnectionString);
        _h.ClearAsync(CancellationToken.None).GetAwaiter().GetResult();
        new Staging(db.ConnectionString).TruncateAllAsync(CancellationToken.None).GetAwaiter().GetResult();
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, true); } catch (IOException) { }
    }

    private static string LongText(string tail) => string.Join(' ', Enumerable.Range(0, 80).Select(i => "word" + i)) + " " + tail;

    private static StapplyRow Row(string id, string md5 = "c") => StageRow.Make(id) with { DescriptionMd5 = new string(md5[0], 32) };

    private SliceReader Reader() => new(new FolderStapplySource(_dir), new IngestOptions
    {
        DuckDbTempDirectory = Path.Combine(_dir, "tmp"),
        DuckDbThreads = 1,
        DuckDbMemoryLimit = "256MB",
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

    private async Task StageJobsAsync(long run, params StapplyRow[] rows)
        => await new Staging(_db.ConnectionString).WriteRowsAsync(run, rows, Ct);

    private async Task<List<IngestStageDescriptionRow>> StagedAsync(long run)
    {
        await using var db = _db.NewContext();
        return await db.IngestStageDescriptions.AsNoTracking().Where(r => r.RunId == run).OrderBy(r => r.AtsId).ToListAsync(Ct);
    }

    private async Task MergeDescriptionsAsync(long run, DateTimeOffset asOf)
    {
        await using var conn = new SqlConnection(_db.ConnectionString);
        await conn.OpenAsync(Ct);
        await using var tx = (SqlTransaction)await conn.BeginTransactionAsync(Ct);
        await DescriptionMerger.MergeAsync(conn, tx, run, asOf, Ct);
        await tx.CommitAsync(Ct);
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Fetch_stages_signals_and_marks_missing_ids_failed()
    {
        var remote = LongText("You can work from home.");
        WriteSlice(("1", remote), ("2", "Short text."), ("3", "ignored, not requested"));

        var result = await new DescriptionFetcher(_db.ConnectionString, Phrases)
            .FetchAsync(Reader(), Slices(), [("greenhouse", "1"), ("greenhouse", "2"), ("greenhouse", "gone")], 1000, Ct);
        Assert.Equal(new FetchResult(2, 1), result);

        var rows = await StagedAsync(1000);
        Assert.Equal(["1", "2", "gone"], rows.Select(r => r.AtsId));

        var one = rows[0];
        Assert.False(one.FetchFailed);
        Assert.Equal(remote, DescriptionCompression.Decompress(one.Compressed!));
        Assert.Equal(DescriptionHash.Compute(remote), one.DescriptionHash);
        Assert.Equal(remote.Length, one.Length);
        Assert.Equal(MinHash.ToBytes(MinHash.Compute(remote)!), one.MinHash);
        Assert.True(one.RemotePhraseHit);
        Assert.Equal(Lexicon, one.LexiconHash);

        var two = rows[1];
        Assert.Null(two.MinHash); // under 50 words
        Assert.False(two.RemotePhraseHit);

        var gone = rows[2];
        Assert.True(gone.FetchFailed);
        Assert.Null(gone.Compressed);
        Assert.Null(gone.DescriptionHash);
    }

    [Fact, Trait("Category", "Integration")]
    public async Task A_slice_that_is_not_in_the_manifest_fails_its_ids()
    {
        var result = await new DescriptionFetcher(_db.ConnectionString, Phrases)
            .FetchAsync(Reader(), Slices(), [("lever", "9")], 1001, Ct);
        Assert.Equal(new FetchResult(0, 1), result);
        Assert.True((await StagedAsync(1001)).Single().FetchFailed);
    }

    /// <summary>One run for job "g": choose the work, fetch what was chosen from the current slice, merge.</summary>
    private async Task<DescriptionWork> CycleAsync(long run)
    {
        await StageJobsAsync(run, Row("g"));
        var work = await DescriptionFetchSet.SelectAsync(_db.ConnectionString, run, [("greenhouse", "g")], Lexicon, JobFacts.CurrentVersion, Ct);
        await new DescriptionFetcher(_db.ConnectionString, Phrases, new FixedClock(Now)).FetchAsync(Reader(), Slices(), work.Fetch, run, Ct);
        await MergeDescriptionsAsync(run, Now);
        return work;
    }

    private async Task<int> FailuresAsync()
    {
        await using var db = _db.NewContext();
        return await (from j in db.Jobs join x in db.JobDescriptions on j.Id equals x.JobId where j.AtsId == "g" select x.FetchFailures).SingleAsync(Ct);
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Failed_fetch_is_retried_twice_then_given_up()
    {
        await _h.MergeAsync(MergeHarness.Snap(1), [Row("g")], ct: Ct);
        WriteSlice(("other", "Other."));
        for (var run = 8000; run < 8003; run++)
        {
            var w = await CycleAsync(run);
            Assert.Equal(["g"], w.Fetch.Select(x => x.AtsId));
            Assert.Equal(0, w.GivenUp);
        }
        Assert.Equal(DescriptionFetchSet.MaxFetchFailures, await FailuresAsync());

        var last = await CycleAsync(8003);
        Assert.Empty(last.Fetch);
        Assert.Empty(last.Recompute);
        Assert.Equal(1, last.GivenUp);
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Empty_description_is_retried_twice_then_given_up()
    {
        await _h.MergeAsync(MergeHarness.Snap(1), [Row("g")], ct: Ct);
        WriteSlice(("g", ""));
        for (var run = 8100; run < 8103; run++) Assert.Equal(["g"], (await CycleAsync(run)).Fetch.Select(x => x.AtsId));
        Assert.Equal(3, await FailuresAsync());
        var last = await CycleAsync(8103);
        Assert.Empty(last.Fetch);
        Assert.Equal(1, last.GivenUp);
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Success_after_failures_resets_the_count()
    {
        await _h.MergeAsync(MergeHarness.Snap(1), [Row("g")], ct: Ct);
        WriteSlice(("other", "Other."));
        await CycleAsync(8200);
        await CycleAsync(8201);
        Assert.Equal(2, await FailuresAsync());

        WriteSlice(("g", LongText("fully remote")));
        await CycleAsync(8202);
        Assert.Equal(0, await FailuresAsync());
        var next = await CycleAsync(8203);
        Assert.Empty(next.Fetch);
        Assert.Equal(0, next.GivenUp);
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Fetch_set_selects_each_of_the_four_triggers()
    {
        // Stored state: A has no description, B failed, C is current, D is current but with an old phrase list, E is current.
        await _h.MergeAsync(MergeHarness.Snap(1), [Row("A"), Row("B"), Row("C"), Row("D"), Row("E"), Row("F")], ct: Ct);
        await using (var db = _db.NewContext())
        {
            var ids = await db.Jobs.ToDictionaryAsync(j => j.AtsId, j => j.Id, Ct);
            JobDescriptionRow Stored(string id, bool failed = false, string? lexicon = null) => new()
            {
                JobId = ids[id], Compressed = failed ? null : DescriptionCompression.Compress("text"), FetchFailed = failed,
                DescriptionHash = failed ? null : new string('a', 64), SourceMd5 = failed ? null : new string('c', 32), Length = 4, LexiconHash = failed ? null : lexicon ?? Lexicon, FactsVersion = failed ? null : JobFacts.CurrentVersion,
                FetchedAt = Now,
            };
            db.JobDescriptions.AddRange(Stored("B", failed: true), Stored("C"), Stored("D", lexicon: new string('0', 64)), Stored("E"));
            await db.SaveChangesAsync(Ct);
        }

        // Staged: C's slice md5 changed; F is staged but not among the survivors.
        await StageJobsAsync(2000, Row("A"), Row("B"), Row("C", md5: "d"), Row("D"), Row("E"), Row("F"), Row("NEW"));
        var survivors = new[] { "A", "B", "C", "D", "E", "NEW" }.Select(id => ("greenhouse", id));

        var work = await DescriptionFetchSet.SelectAsync(_db.ConnectionString, 2000, survivors, Lexicon, JobFacts.CurrentVersion, Ct);

        Assert.Equal(["A", "B", "C", "NEW"], work.Fetch.Select(w => w.AtsId).Order(StringComparer.Ordinal));
        Assert.Equal(["D"], work.Recompute.Select(w => w.AtsId));
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Merge_stores_fetched_text_and_a_failure_keeps_the_old_text_but_flags_it()
    {
        await _h.MergeAsync(MergeHarness.Snap(1), [Row("1"), Row("2"), Row("3")], ct: Ct);
        var text = LongText("fully remote");
        WriteSlice(("1", text), ("2", "Second."), ("3", "Third."));
        await StageJobsAsync(3000, Row("1"), Row("2"), Row("3"));
        var fetcher = new DescriptionFetcher(_db.ConnectionString, Phrases, new FixedClock(Now));
        await fetcher.FetchAsync(Reader(), Slices(), [("greenhouse", "1"), ("greenhouse", "2"), ("greenhouse", "3")], 3000, Ct);
        await MergeDescriptionsAsync(3000, Now);

        await using (var db = _db.NewContext())
        {
            var d = await (from j in db.Jobs join x in db.JobDescriptions on j.Id equals x.JobId where j.AtsId == "1" select x).SingleAsync(Ct);
            Assert.Equal(text, DescriptionCompression.Decompress(d.Compressed!));
            Assert.Equal(DescriptionHash.Compute(text), d.DescriptionHash);
            Assert.Equal(MinHash.ByteLength, d.MinHash!.Length);
            Assert.True(d.RemotePhraseHit);
            Assert.Equal(Lexicon, d.LexiconHash);
            Assert.Equal(new string('c', 32), d.SourceMd5);
            Assert.False(d.FetchFailed);
            Assert.Equal(Now, d.FetchedAt);
            Assert.Equal(3, await db.JobDescriptions.CountAsync(Ct));
        }

        // The next fetch of "1" fails (id gone from the slice): the stored text stays, flagged for refetch.
        WriteSlice(("2", "Second."));
        await StageJobsAsync(3001, Row("1"));
        await fetcher.FetchAsync(Reader(), Slices(), [("greenhouse", "1")], 3001, Ct);
        await MergeDescriptionsAsync(3001, Now);

        await using var after = _db.NewContext();
        var kept = await (from j in after.Jobs join x in after.JobDescriptions on j.Id equals x.JobId where j.AtsId == "1" select x).SingleAsync(Ct);
        Assert.True(kept.FetchFailed);
        Assert.Equal(text, DescriptionCompression.Decompress(kept.Compressed!));
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Recompute_restages_stored_text_with_the_current_phrase_list()
    {
        await _h.MergeAsync(MergeHarness.Snap(1), [Row("1")], ct: Ct);
        var text = LongText("Work from home is fine.");
        WriteSlice(("1", text));
        await StageJobsAsync(4000, Row("1"));
        await StageJobsAsync(4001, Row("1"));
        await new DescriptionFetcher(_db.ConnectionString, ["fully remote"]).FetchAsync(Reader(), Slices(), [("greenhouse", "1")], 4000, Ct);
        await MergeDescriptionsAsync(4000, Now);

        var current = new DescriptionFetcher(_db.ConnectionString, Phrases);
        Assert.Equal(1, await current.RecomputeAsync([("greenhouse", "1")], 4001, Ct));
        await MergeDescriptionsAsync(4001, Now);

        await using var db = _db.NewContext();
        var d = await db.JobDescriptions.SingleAsync(Ct);
        Assert.True(d.RemotePhraseHit);
        Assert.Equal(Lexicon, d.LexiconHash);
        Assert.Equal(text, DescriptionCompression.Decompress(d.Compressed!));
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Retention_deletes_descriptions_61_days_after_close_and_keeps_open_and_recent()
    {
        await _h.MergeAsync(MergeHarness.Snap(1), [Row("old"), Row("recent"), Row("open")], ct: Ct);
        await using (var db = _db.NewContext())
        {
            foreach (var j in await db.Jobs.ToListAsync(Ct))
            {
                db.JobDescriptions.Add(new JobDescriptionRow
                {
                    JobId = j.Id, Compressed = DescriptionCompression.Compress("text"), DescriptionHash = new string('a', 64),
                    Length = 4, LexiconHash = Lexicon, FactsVersion = JobFacts.CurrentVersion, FetchedAt = Now,
                });
                if (j.AtsId == "open") continue;
                j.Status = JobStatus.Closed;
                j.ClosedReason = "test";
                j.ClosedAt = Now.AddDays(j.AtsId == "old" ? -61 : -59);
            }
            await db.SaveChangesAsync(Ct);
        }

        await MergeDescriptionsAsync(5000, Now);

        await using var after = _db.NewContext();
        var left = await (from j in after.Jobs join d in after.JobDescriptions on j.Id equals d.JobId select j.AtsId).ToListAsync(Ct);
        Assert.Equal(["open", "recent"], left.Order(StringComparer.Ordinal));
    }

    [Fact, Trait("Category", "Integration")]
    public async Task A_changed_md5_is_not_lost_when_the_job_was_not_a_survivor_in_between()
    {
        await _h.MergeAsync(MergeHarness.Snap(1), [Row("1")], ct: Ct);
        WriteSlice(("1", LongText("first version")));
        await StageJobsAsync(6000, Row("1"));
        await new DescriptionFetcher(_db.ConnectionString, Phrases).FetchAsync(Reader(), Slices(), [("greenhouse", "1")], 6000, Ct);
        await MergeDescriptionsAsync(6000, Now);

        // The posting is edited (md5 d) in a run where the job is dropped by a later step: Jobs.DescriptionMd5 advances, nothing is fetched.
        await _h.MergeAsync(MergeHarness.Snap(2), [Row("1", md5: "d")], ct: Ct);

        await StageJobsAsync(6002, Row("1", md5: "d"));
        var work = await DescriptionFetchSet.SelectAsync(_db.ConnectionString, 6002, [("greenhouse", "1")], Lexicon, JobFacts.CurrentVersion, Ct);
        Assert.Equal(["1"], work.Fetch.Select(w => w.AtsId));
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Null_md5_branches_and_reopen_after_retention()
    {
        await _h.MergeAsync(MergeHarness.Snap(1), [Row("nullstored"), Row("nullstaged"), Row("bothnull"), Row("reopened")], ct: Ct);
        await using (var db = _db.NewContext())
        {
            foreach (var j in await db.Jobs.ToListAsync(Ct))
            {
                db.JobDescriptions.Add(new JobDescriptionRow
                {
                    JobId = j.Id, Compressed = DescriptionCompression.Compress("text"), DescriptionHash = new string('a', 64),
                    SourceMd5 = j.AtsId == "nullstaged" ? new string('c', 32) : j.AtsId == "reopened" ? new string('c', 32) : null,
                    Length = 4, LexiconHash = Lexicon, FactsVersion = JobFacts.CurrentVersion, FetchedAt = Now,
                });
                if (j.AtsId != "reopened") continue;
                j.Status = JobStatus.Closed;
                j.ClosedReason = "test";
                j.ClosedAt = Now.AddDays(-61);
            }
            await db.SaveChangesAsync(Ct);
        }

        await MergeDescriptionsAsync(7000, Now); // retention drops the reopened job's row
        await using (var db = _db.NewContext())
        {
            Assert.Equal(3, await db.JobDescriptions.CountAsync(Ct));
            await db.Jobs.Where(j => j.AtsId == "reopened").ExecuteUpdateAsync(
                u => u.SetProperty(j => j.Status, JobStatus.Open).SetProperty(j => j.ClosedAt, (DateTimeOffset?)null).SetProperty(j => j.ClosedReason, (string?)null), Ct);
        }

        // Staged md5: non-null vs stored null, null vs stored non-null, null vs null (no work), reopened (no row).
        var nullMd5 = Row("nullstaged") with { DescriptionMd5 = null };
        await StageJobsAsync(7001, Row("nullstored"), nullMd5, Row("bothnull") with { DescriptionMd5 = null }, Row("reopened"));
        var survivors = new[] { "nullstored", "nullstaged", "bothnull", "reopened" }.Select(id => ("greenhouse", id));
        var work = await DescriptionFetchSet.SelectAsync(_db.ConnectionString, 7001, survivors, Lexicon, JobFacts.CurrentVersion, Ct);
        Assert.Equal(["nullstaged", "nullstored", "reopened"], work.Fetch.Select(w => w.AtsId).Order(StringComparer.Ordinal));
        Assert.Empty(work.Recompute);
    }

    [Fact, Trait("Category", "Integration")]
    public async Task A_null_or_empty_description_is_staged_as_empty_not_as_a_failed_fetch()
    {
        WriteSlice(("1", null), ("2", LongText("ok")), ("3", ""));
        var result = await new DescriptionFetcher(_db.ConnectionString, Phrases)
            .FetchAsync(Reader(), Slices(), [("greenhouse", "1"), ("greenhouse", "2"), ("greenhouse", "3")], 8000, Ct);
        Assert.Equal(new FetchResult(1, 0, 2), result);
        var rows = await StagedAsync(8000);
        Assert.All(rows, r => Assert.False(r.FetchFailed));
        foreach (var empty in new[] { rows[0], rows[2] })
        {
            Assert.Equal(0, empty.Length);
            Assert.Equal("", DescriptionCompression.Decompress(empty.Compressed!));
            Assert.Null(empty.MinHash);
            Assert.False(empty.RemotePhraseHit);
        }
    }

    private sealed class FixedClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }
}
