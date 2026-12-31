using System.Text.Json;
using JobRadar.Core.Ingest;
using JobRadar.Core.Text;
using JobRadar.Data;
using JobRadar.Data.Backup;
using JobRadar.Data.Entities;
using JobRadar.Data.Files;
using JobRadar.Data.Maintenance;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;

namespace JobRadar.Tests.Data;

/// <summary>Seeds synthetic Jobs rows for the ingest schema tests.</summary>
internal static class JobSeed
{
    public static JobRow Job(string atsId, string company = "Example Co", string title = "Senior Software Engineer") => new()
    {
        AtsType = "greenhouse",
        AtsId = atsId,
        Tenant = "example",
        Url = $"https://careers.example.com/jobs?gh_jid={atsId}",
        Company = company,
        CompanyNorm = Normalize.Company(company),
        Title = title,
        TitleNorm = Normalize.Title(title),
        Location = "Minneapolis, MN",
        LocationLabelsJson = "[\"Minneapolis, MN\"]",
        LocationCountriesJson = "[\"US\"]",
        CountryIso = "US",
        Workplace = Workplace.Hybrid,
        FirstSeen = new DateTimeOffset(2026, 11, 1, 0, 0, 0, TimeSpan.Zero),
        StapplyLastSeen = new DateTimeOffset(2026, 11, 2, 3, 0, 0, TimeSpan.Zero),
        StapplyLastSeenSnapshot = new DateTimeOffset(2026, 11, 2, 15, 30, 0, TimeSpan.Zero),
        Status = JobStatus.Open,
        RowHash = new string('a', 64),
        DescriptionMd5 = new string('b', 32),
    };

    /// <summary>Inserts <paramref name="count"/> jobs set-based (ids job-1..job-N) with current norms.</summary>
    public static async Task InsertManyAsync(string connectionString, int count, CancellationToken ct)
    {
        const string company = "Example Co";
        const string title = "Senior Software Engineer";
        await using var conn = new SqlConnection(connectionString);
        await conn.OpenAsync(ct);
        await using var cmd = conn.CreateCommand();
        cmd.CommandTimeout = 600;
        cmd.CommandText =
            """
            WITH n AS (SELECT TOP (@count) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS i
                       FROM sys.all_objects a CROSS JOIN sys.all_objects b)
            INSERT INTO Jobs (AtsType, AtsId, Tenant, Url, ApplyUrl, Company, CompanyNorm, Title, TitleNorm, Location,
                LocationLabelsJson, LocationCountriesJson, CountryIso, Workplace, RequisitionId, SalaryMin, SalaryMax,
                SalaryCurrency, SalaryPeriod, SalarySummary, PostedAt, IsStale, FirstSeen, AgeUnknown, StapplyLastSeen,
                StapplyLastSeenSnapshot, StapplyMisses, Status, IsGroupKeeper, RowHash, DescriptionMd5)
            SELECT 'greenhouse', CONCAT('job-', i), 'example', CONCAT('https://careers.example.com/jobs?gh_jid=', i),
                CONCAT('https://careers.example.com/apply?gh_jid=', i), @company, @companyNorm, @title, @titleNorm,
                REPLICATE(N'Minneapolis, MN; Saint Paul, MN; ', 10), N'["Minneapolis, MN","Saint Paul, MN"]', N'["US","US"]',
                'US', 'Remote', CONCAT('R-', i), 120000, 300000, N'USD', N'YEAR', REPLICATE(N'Salary summary text. ', 10),
                DATEADD(day, -(i % 300), CAST('2026-11-01T09:30:00-04:00' AS datetimeoffset)), 0,
                '2026-11-01T00:00:00+00:00', 0, '2026-11-02T03:00:00+00:00', '2026-11-02T15:30:00+00:00', 0, 'open', 1,
                REPLICATE('a', 64), REPLICATE('b', 32)
            FROM n;
            """;
        cmd.Parameters.AddWithValue("@count", count);
        cmd.Parameters.AddWithValue("@company", company);
        cmd.Parameters.AddWithValue("@companyNorm", Normalize.Company(company));
        cmd.Parameters.AddWithValue("@title", title);
        cmd.Parameters.AddWithValue("@titleNorm", Normalize.Title(title));
        await cmd.ExecuteNonQueryAsync(ct);
    }
}

public sealed class IngestSchemaTests : IClassFixture<SqlFixture>, IDisposable
{
    private readonly SqlFixture _a;
    private readonly string _root = Path.Combine(Path.GetTempPath(), "jobradar-ingest-bk-" + Guid.NewGuid().ToString("N"));

    public IngestSchemaTests(SqlFixture a) => _a = a;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private FolderFileStore Store => new(_root);

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    private async Task ClearAsync(SqlFixture f)
    {
        await using var db = f.NewContext();
        await db.Screenings.ExecuteDeleteAsync(Ct);
        await db.VerdictChanges.ExecuteDeleteAsync(Ct);
        await db.Verdicts.ExecuteDeleteAsync(Ct);
        await db.JobDescriptions.ExecuteDeleteAsync(Ct);
        await db.Jobs.ExecuteDeleteAsync(Ct);
        await db.Runs.ExecuteDeleteAsync(Ct);
        await db.GuardBaselines.ExecuteDeleteAsync(Ct);
        await db.Applications.ExecuteDeleteAsync(Ct);
        await db.Decisions.ExecuteDeleteAsync(Ct);
        await db.Profiles.ExecuteDeleteAsync(Ct);
    }

    private async Task<byte[]> ReadAsync(string path)
    {
        await using var s = await Store.OpenReadAsync(path, Ct);
        using var ms = new MemoryStream();
        await s.CopyToAsync(ms, Ct);
        return ms.ToArray();
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Phase2Ingest_migration_applies_and_creates_every_table()
    {
        await using var db = _a.NewContext();
        var applied = await db.Database.GetAppliedMigrationsAsync(Ct);
        Assert.Contains(applied, m => m.EndsWith("_Phase2Ingest"));
        Assert.Contains(applied, m => m.EndsWith("_Phase3aRemoteState"));
        Assert.Equal(db.Database.GetMigrations().Last(), applied.Last());

        var tables = await db.Database.SqlQuery<string>($"SELECT name AS Value FROM sys.tables").ToListAsync(Ct);
        foreach (var name in new[]
                 {
                     "Jobs", "JobDescriptions", "Runs", "IngestStatus", "Verdicts", "VerdictChanges", "GuardBaselines",
                     "TenantCounts", "IngestStageJobs", "IngestStageDescriptions", "IngestStagePresence",
                 })
        {
            Assert.Contains(name, tables);
        }

        // AtsId, Tenant and TenantKey are binary UTF-8 varchar everywhere: Jobs, TenantCounts and staging.
        var columns = await db.Database.SqlQuery<string>(
            $"""
            SELECT CONCAT(t.name, '.', c.name, ' ', ty.name, ' ', c.collation_name) AS Value
            FROM sys.columns c JOIN sys.tables t ON t.object_id = c.object_id JOIN sys.types ty ON ty.user_type_id = c.user_type_id
            WHERE c.name IN ('AtsId', 'Tenant', 'TenantKey')
            """).ToListAsync(Ct);
        Assert.Equal(7, columns.Count);
        Assert.All(columns, c => Assert.EndsWith(" varchar Latin1_General_100_BIN2_UTF8", c));
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Non_latin_ats_ids_round_trip_unchanged_and_coexist()
    {
        await ClearAsync(_a);
        const string tokyo = "example.wd5/job/東京/R1";
        const string osaka = "example.wd5/job/大阪/R1";
        await using (var db = _a.NewContext())
        {
            var first = JobSeed.Job(tokyo);
            first.Tenant = "example.wd5/café-東京";
            db.Jobs.AddRange(first, JobSeed.Job(osaka));
            await db.SaveChangesAsync(Ct);
        }

        await using (var db = _a.NewContext())
        {
            Assert.Equal([osaka, tokyo], (await db.Jobs.Select(j => j.AtsId).ToListAsync(Ct)).Order(StringComparer.Ordinal));
            // A variable, so EF sends a Unicode parameter. (An inlined C# const becomes a non-N varchar literal,
            // which the server reads in the code page: query non-ASCII ids with parameters, never literals.)
            var tokyoId = tokyo;
            Assert.Equal("example.wd5/café-東京", await db.Jobs.Where(j => j.AtsId == tokyoId).Select(j => j.Tenant).SingleAsync(Ct));
            Assert.Equal(1, await db.Database.SqlQuery<int>($"SELECT COUNT(*) AS Value FROM Jobs WHERE AtsId = {tokyo}").SingleAsync(Ct));
            var raw = await db.Database.SqlQuery<string>($"SELECT CAST(AtsId AS nvarchar(900)) AS Value FROM Jobs").ToListAsync(Ct);
            Assert.Contains(tokyo, raw);
            Assert.Contains(osaka, raw);
        }

        // Staging is written with SqlBulkCopy: it must keep UTF-8 ids byte-exact too.
        await using (var conn = new SqlConnection(_a.ConnectionString))
        {
            await conn.OpenAsync(Ct);
            var table = new System.Data.DataTable();
            table.Columns.Add("RunId", typeof(long));
            table.Columns.Add("AtsType", typeof(string));
            table.Columns.Add("AtsId", typeof(string));
            table.Rows.Add(1L, "workday", tokyo);
            table.Rows.Add(1L, "workday", osaka);
            using var bulk = new SqlBulkCopy(conn) { DestinationTableName = "IngestStagePresence", BulkCopyTimeout = 0 };
            foreach (var c in new[] { "RunId", "AtsType", "AtsId" })
            {
                bulk.ColumnMappings.Add(c, c);
            }

            await bulk.WriteToServerAsync(table, Ct);
        }

        await using (var db = _a.NewContext())
        {
            var staged = await db.IngestStagePresence.Select(p => p.AtsId).ToListAsync(Ct);
            Assert.Equal([osaka, tokyo], staged.Order(StringComparer.Ordinal));
            await db.IngestStagePresence.ExecuteDeleteAsync(Ct);
        }
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Jobs_tenant_joins_TenantCounts_key_without_a_collation_conflict_and_case_sensitively()
    {
        await ClearAsync(_a);
        await using var db = _a.NewContext();
        await db.TenantCounts.ExecuteDeleteAsync(Ct);
        var lower = JobSeed.Job("t-1");
        lower.Tenant = "example";
        var upper = JobSeed.Job("t-2");
        upper.Tenant = "Example";
        db.Jobs.AddRange(lower, upper);
        db.TenantCounts.Add(new TenantCountRow { AtsType = "greenhouse", TenantKey = "example", SnapshotGeneratedAt = DateTimeOffset.UtcNow, JobCount = 1 });
        await db.SaveChangesAsync(Ct);

        var matched = await db.Database.SqlQuery<string>(
            $"SELECT j.AtsId AS Value FROM Jobs j JOIN TenantCounts tc ON tc.AtsType = j.AtsType AND tc.TenantKey = j.Tenant").ToListAsync(Ct);
        Assert.Equal(["t-1"], matched);
        await db.TenantCounts.ExecuteDeleteAsync(Ct);
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Descriptions_compressed_in_CSharp_are_readable_by_SQL_DECOMPRESS_and_back()
    {
        var text = "Remote-friendly role é東京 \U0001F600\r\n" + new string('x', 25_000);
        var compressed = DescriptionCompression.Compress(text);
        await using var db = _a.NewContext();
        var viaSql = await db.Database
            .SqlQuery<string>($"SELECT CAST(DECOMPRESS({compressed}) AS nvarchar(max)) AS Value").SingleAsync(Ct);
        Assert.Equal(text, viaSql);

        var fromSql = await db.Database.SqlQuery<byte[]>($"SELECT COMPRESS({text}) AS Value").SingleAsync(Ct);
        Assert.Equal(text, DescriptionCompression.Decompress(fromSql));
    }

    [Fact, Trait("Category", "Integration")]
    public void Db_migrate_to_Initial_on_a_new_database_applies_only_Initial()
    {
        var connection = SqlFixture.NewDatabaseConnectionString();
        try
        {
            var (code, _, err) = TestCli.Run("db", "migrate", "--to", "20261119205137_Initial", "--connection", connection);
            Assert.True(code == 0, err);
            using var db = new JobRadarDbContext(new DbContextOptionsBuilder<JobRadarDbContext>().UseSqlServer(connection).Options);
            Assert.Equal(["20261119205137_Initial"], db.Database.GetAppliedMigrations());
            Assert.Equal(0, db.Database.SqlQuery<int>($"SELECT COUNT(*) AS Value FROM sys.tables WHERE name = 'Jobs'").Single());
        }
        finally
        {
            SqlFixture.Drop(connection);
        }
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Restore_of_a_backup_from_an_older_schema_gives_the_schema_guidance_first()
    {
        await ClearAsync(_a);
        using var b = new SqlFixture();
        await new BackupService(_a.NewContext).ExportAsync(Store, "bk", Ct);

        // What a build at the first migration wrote: schema Initial, with only its three tables.
        var manifestPath = Path.Combine(_root, "bk", "manifest.json");
        var node = System.Text.Json.Nodes.JsonNode.Parse(await File.ReadAllTextAsync(manifestPath, Ct))!.AsObject();
        node["SchemaMigration"] = "20261119205137_Initial";
        var tables = node["Tables"]!.AsArray();
        foreach (var t in tables.Where(t => (string?)t!["Name"] is "Jobs" or "Runs" or "GuardBaselines").ToList())
        {
            tables.Remove(t);
        }

        await File.WriteAllTextAsync(manifestPath, node.ToJsonString(), Ct);

        var (code, _, err) = TestCli.Run("backup", "restore", "--from", _root, "--name", "bk", "--connection", b.ConnectionString);

        Assert.Equal(1, code);
        Assert.Contains("Schema mismatch", err);
        Assert.Contains("20261119205137_Initial", err);
        Assert.Contains("docs/backup-restore.md", err);
        Assert.DoesNotContain("no entry", err);
        await using var check = b.NewContext();
        Assert.Equal(0, await check.Profiles.CountAsync(Ct) + await check.Decisions.CountAsync(Ct) + await check.Applications.CountAsync(Ct));
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Stale_count_can_skip_jobs()
    {
        await ClearAsync(_a);
        await using var db = _a.NewContext();
        var job = JobSeed.Job("s-1");
        job.CompanyNorm = "stale co";
        db.Jobs.Add(job);
        await db.SaveChangesAsync(Ct);

        Assert.Equal(1, (await Renormalizer.CountStaleAsync(db, Ct)).Jobs);
        Assert.Equal(0, (await Renormalizer.CountStaleAsync(db, Ct, includeJobs: false)).Jobs);
        await ClearAsync(_a);
    }

    [Fact, Trait("Category", "Integration")]
    public async Task AtsId_uniqueness_is_binary_so_a_and_A_coexist()
    {
        await ClearAsync(_a);
        await using (var db = _a.NewContext())
        {
            db.Jobs.AddRange(JobSeed.Job("a"), JobSeed.Job("A"));
            await db.SaveChangesAsync(Ct);
        }

        await using (var db = _a.NewContext())
        {
            Assert.Equal(2, await db.Jobs.CountAsync(Ct));
            db.Jobs.Add(JobSeed.Job("a"));
            await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync(Ct));
        }
    }

    [Theory, Trait("Category", "Integration")]
    [InlineData("title", "")]
    [InlineData("title", "   ")]
    [InlineData("title", null)]
    [InlineData("title", "\t")]
    [InlineData("title", " \r\n\t ")]
    [InlineData("bogus", "a reason")]
    [InlineData("TITLE", "a reason")]
    [InlineData("Title", "a reason")]
    [InlineData(null, "a reason")]
    public async Task Verdict_constraint_rejects_a_removal_without_a_known_by_and_a_reason(string? removedBy, string? reason)
    {
        await ClearAsync(_a);
        long jobId;
        await using (var db = _a.NewContext())
        {
            var job = JobSeed.Job("v-1");
            db.Jobs.Add(job);
            await db.SaveChangesAsync(Ct);
            jobId = job.Id;
        }

        await using (var db = _a.NewContext())
        {
            db.Verdicts.Add(new VerdictRow { JobId = jobId, State = VerdictValues.StateRemoved, RemovedBy = removedBy, RemovedReason = reason, UpdatedAt = DateTimeOffset.UtcNow });
            await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync(Ct));
        }

        await using (var db = _a.NewContext())
        {
            db.Verdicts.Add(new VerdictRow { JobId = jobId, State = VerdictValues.StateRemoved, RemovedBy = "title", RemovedReason = "\ttitle: sales\r\n", UpdatedAt = DateTimeOffset.UtcNow });
            await db.SaveChangesAsync(Ct);
        }
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Every_RemovedBy_in_the_closed_set_is_accepted()
    {
        await ClearAsync(_a);
        await using var db = _a.NewContext();
        foreach (var by in VerdictValues.RemovedBy)
        {
            var job = JobSeed.Job("set-" + by);
            db.Jobs.Add(job);
            await db.SaveChangesAsync(Ct);
            db.Verdicts.Add(new VerdictRow { JobId = job.Id, State = VerdictValues.StateRemoved, RemovedBy = by, RemovedReason = "r", UpdatedAt = DateTimeOffset.UtcNow });
            await db.SaveChangesAsync(Ct);
        }

        Assert.Equal(VerdictValues.RemovedBy.Count, await db.Verdicts.CountAsync(Ct));
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Backup_round_trips_jobs_runs_and_baselines_without_DescriptionMd5()
    {
        await ClearAsync(_a);
        var posted = new DateTimeOffset(2026, 10, 30, 9, 15, 30, TimeSpan.FromHours(-4)).AddTicks(1234);
        await using (var db = _a.NewContext())
        {
            var first = JobSeed.Job("1");
            first.PostedAt = posted;
            first.SourceUpdatedAt = new DateTimeOffset(2026, 10, 31, 12, 0, 0, TimeSpan.FromHours(5.5));
            first.SalaryMin = 120000;
            first.SalaryMax = 300000.5;
            first.SalaryCurrency = "USD";
            first.SalaryPeriod = "YEAR";
            first.SalarySummary = "$120,000 - $300,000";
            first.RequisitionId = "R-1";
            first.InternalJobId = "4001";
            first.PostingGroupId = 77;
            first.IsGroupKeeper = true;
            first.AgeUnknown = true;
            first.StapplyMisses = 1;
            first.LastMissSnapshot = new DateTimeOffset(2026, 11, 3, 15, 30, 0, TimeSpan.Zero);
            var second = JobSeed.Job("2", "Example AI", "Staff Engineer");
            second.Status = JobStatus.Closed;
            second.ClosedAt = new DateTimeOffset(2026, 11, 4, 15, 30, 0, TimeSpan.Zero);
            second.ClosedReason = "missing from 2 snapshots";
            second.Workplace = Workplace.Unknown;
            second.Tenant = null;
            second.LocationCountriesJson = "[null]";
            second.PredecessorJobId = 1;
            second.RepostOfId = 1;
            db.Jobs.AddRange(first, second);
            db.Runs.Add(new RunRow
            {
                Kind = RunValues.KindNightly, Trigger = RunValues.TriggerSchedule, StartedAt = posted, FinishedAt = posted.AddMinutes(5),
                State = RunValues.StateSucceeded, SnapshotGeneratedAt = new DateTimeOffset(2026, 11, 2, 15, 30, 0, TimeSpan.Zero),
                SliceETagsJson = "{\"greenhouse\":\"\\\"abc\\\"\"}", ManifestCountsJson = "{\"greenhouse\":10}", SchemaVersion = "2.0",
                SchemaColumnsJson = "[\"ats_id\"]", CountsJson = "{}", ArchivePending = true, DataSizeMb = 12.34m,
            });
            db.GuardBaselines.AddRange(
                new GuardBaselineRow { Kind = GuardBaselineKind.Source, Source = "greenhouse", RowCount = 10, AcceptedAt = posted },
                new GuardBaselineRow { Kind = GuardBaselineKind.Schema, SchemaVersion = "2.0", SchemaColumnsJson = "[\"ats_id\"]", AcceptedAt = posted });
            await db.SaveChangesAsync(Ct);
            db.JobDescriptions.Add(new JobDescriptionRow { JobId = first.Id, Length = 10, FetchedAt = posted, DescriptionHash = new string('c', 64) });
            db.Verdicts.Add(new VerdictRow { JobId = first.Id, State = VerdictValues.StateNotScreened, NotScreenedReason = "awaiting_screen", UpdatedAt = posted });
            await db.SaveChangesAsync(Ct);
        }

        using var b = new SqlFixture();
        await new BackupService(_a.NewContext).ExportAsync(Store, "first", Ct);
        var manifest = await new BackupService(b.NewContext).RestoreAsync(Store, "first", Ct);
        await new BackupService(b.NewContext).ExportAsync(Store, "second", Ct);

        Assert.Equal(2, manifest.Tables.Single(t => t.Name == "Jobs").Rows);
        Assert.Equal(1, manifest.Tables.Single(t => t.Name == "Runs").Rows);
        Assert.Equal(2, manifest.Tables.Single(t => t.Name == "GuardBaselines").Rows);
        foreach (var def in BackupTables.Ordered)
        {
            Assert.Equal(await ReadAsync($"first/{def.FileName}"), await ReadAsync($"second/{def.FileName}"));
        }

        var jobsJson = System.Text.Encoding.UTF8.GetString(await ReadAsync("first/Jobs.json"));
        Assert.DoesNotContain("DescriptionMd5", jobsJson);
        Assert.Contains("\"PredecessorJobId\":1", jobsJson);

        await using var restored = b.NewContext();
        var jobs = await restored.Jobs.OrderBy(j => j.Id).ToListAsync(Ct);
        Assert.Equal(2, jobs.Count);
        Assert.All(jobs, j => Assert.Null(j.DescriptionMd5));
        Assert.Equal(posted, jobs[0].PostedAt);
        Assert.Equal(TimeSpan.FromHours(-4), jobs[0].PostedAt!.Value.Offset);
        Assert.Equal(TimeSpan.FromHours(5.5), jobs[0].SourceUpdatedAt!.Value.Offset);
        Assert.Equal(300000.5, jobs[0].SalaryMax);
        Assert.Equal(JobStatus.Closed, jobs[1].Status);
        Assert.Equal(Workplace.Unknown, jobs[1].Workplace);
        Assert.Equal(12.34m, (await restored.Runs.SingleAsync(Ct)).DataSizeMb);
        Assert.Equal(0, await restored.JobDescriptions.CountAsync(Ct));
        Assert.Equal(0, await restored.Verdicts.CountAsync(Ct));
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Restore_rejects_a_DescriptionMd5_field_in_the_jobs_file()
    {
        await ClearAsync(_a);
        await using (var db = _a.NewContext())
        {
            db.Jobs.Add(JobSeed.Job("1"));
            await db.SaveChangesAsync(Ct);
        }

        using var b = new SqlFixture();
        await new BackupService(_a.NewContext).ExportAsync(Store, "bk", Ct);
        var path = Path.Combine(_root, "bk", "Jobs.json");
        var bytes = System.Text.Encoding.UTF8.GetBytes(
            (await File.ReadAllTextAsync(path, Ct)).Replace("{\"Id\":", "{\"DescriptionMd5\":\"" + new string('b', 32) + "\",\"Id\":"));
        await File.WriteAllBytesAsync(path, bytes, Ct);
        var manifestPath = Path.Combine(_root, "bk", "manifest.json");
        var node = System.Text.Json.Nodes.JsonNode.Parse(await File.ReadAllTextAsync(manifestPath, Ct))!.AsObject();
        foreach (var t in node["Tables"]!.AsArray())
        {
            if ((string?)t!["Name"] == "Jobs")
            {
                t["Sha256"] = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(bytes));
            }
        }

        await File.WriteAllTextAsync(manifestPath, node.ToJsonString(), Ct);

        var ex = await Assert.ThrowsAsync<BackupException>(() => new BackupService(b.NewContext).RestoreAsync(Store, "bk", Ct));
        Assert.Contains("Jobs.json is not valid", ex.Message);
        Assert.Contains("DescriptionMd5", ex.Message);
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Streamed_table_files_match_the_whole_list_serialization()
    {
        await ClearAsync(_a);
        await using (var db = _a.NewContext())
        {
            db.Decisions.AddRange(
                new DecisionRow { Scope = DecisionScope.Company, Company = "Example Co", CompanyNorm = "example co", Kind = DecisionKind.Exclude, Reason = "synthetic \"q\" é", Date = new DateOnly(2026, 11, 2) },
                new DecisionRow { Scope = DecisionScope.Req, Company = "Example AI", CompanyNorm = "example ai", Title = "Engineer", TitleNorm = "engineer", Kind = DecisionKind.Fit, Reason = "fit <&>" });
            db.Applications.Add(new ApplicationRow { Company = "Example Co", CompanyNorm = "example co", Title = "Engineer", TitleNorm = "engineer", Status = ApplicationStatus.Applied, Notes = "ü \U0001F600", Source = "ui" });
            await db.SaveChangesAsync(Ct);
        }

        await new BackupService(_a.NewContext).ExportAsync(Store, "bk", Ct);

        await using var read = _a.NewContext();
        var decisions = await read.Decisions.AsNoTracking().OrderBy(x => x.Id).ToListAsync(Ct);
        var applications = await read.Applications.AsNoTracking().OrderBy(x => x.Id).ToListAsync(Ct);
        var options = (JsonSerializerOptions)typeof(BackupTables)
            .GetProperty("JsonOptions", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!.GetValue(null)!;
        Assert.Equal(JsonSerializer.SerializeToUtf8Bytes(decisions, options), await ReadAsync("bk/Decisions.json"));
        Assert.Equal(JsonSerializer.SerializeToUtf8Bytes(applications, options), await ReadAsync("bk/Applications.json"));
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Renormalize_updates_stale_jobs_norms_in_batches()
    {
        await ClearAsync(_a);
        await JobSeed.InsertManyAsync(_a.ConnectionString, 25_000, Ct);
        await using (var db = _a.NewContext())
        {
            var ids = await db.Jobs.OrderBy(j => j.Id).Select(j => j.Id).ToListAsync(Ct);
            var stale = new[] { ids[0], ids[10_000], ids[24_999] };
            await db.Jobs.Where(j => stale.Contains(j.Id)).ExecuteUpdateAsync(s => s.SetProperty(j => j.CompanyNorm, "stale co").SetProperty(j => j.TitleNorm, "stale title"), Ct);
        }

        await using (var db = _a.NewContext())
        {
            Assert.Equal(3, (await Renormalizer.CountStaleAsync(db, Ct)).Jobs);
            var dry = await Renormalizer.RunAsync(db, dryRun: true, Ct);
            Assert.Equal(3, dry.JobsChanged);
            Assert.False(dry.Written);
        }

        await using (var db = _a.NewContext())
        {
            Assert.Equal(3, await db.Jobs.CountAsync(j => j.CompanyNorm == "stale co", Ct));
            var result = await Renormalizer.RunAsync(db, dryRun: false, Ct);
            Assert.Empty(result.Errors);
            Assert.Equal(3, result.JobsChanged);
            Assert.True(result.Written);
        }

        await using (var db = _a.NewContext())
        {
            Assert.Equal(0, await db.Jobs.CountAsync(j => j.CompanyNorm != Normalize.Company("Example Co") || j.TitleNorm != Normalize.Title("Senior Software Engineer"), Ct));
            Assert.Equal(0, (await Renormalizer.CountStaleAsync(db, Ct)).Jobs);
            var again = await Renormalizer.RunAsync(db, dryRun: false, Ct);
            Assert.Equal(0, again.JobsChanged);
        }

        await ClearAsync(_a);
    }
}

[CollectionDefinition(nameof(MemoryMeasurementCollection), DisableParallelization = true)]
public sealed class MemoryMeasurementCollection;

/// <summary>Runs alone: GC.GetTotalAllocatedBytes is process-wide, so parallel tests would inflate the delta.</summary>
[Collection(nameof(MemoryMeasurementCollection))]
public sealed class BackupVolumeTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "jobradar-volume-bk-" + Guid.NewGuid().ToString("N"));

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Exporting_20000_jobs_stays_under_200_MB_of_allocations_and_restores_in_batches()
    {
        using var a = new SqlFixture();
        using var b = new SqlFixture();
        await JobSeed.InsertManyAsync(a.ConnectionString, 20_000, Ct);
        var store = new FolderFileStore(_root);

        GC.Collect();
        var before = GC.GetTotalAllocatedBytes(precise: true);
        var manifest = await new BackupService(a.NewContext).ExportAsync(store, "bk", Ct);
        var allocated = GC.GetTotalAllocatedBytes(precise: true) - before;

        Assert.Equal(20_000, manifest.Tables.Single(t => t.Name == "Jobs").Rows);
        Assert.True(new FileInfo(Path.Combine(_root, "bk", "Jobs.json")).Length > 20_000 * 1_000L);
        Assert.True(allocated < 200L * 1024 * 1024, $"export allocated {allocated / (1024 * 1024)} MB");

        await new BackupService(b.NewContext).RestoreAsync(store, "bk", Ct);
        await using var db = b.NewContext();
        Assert.Equal(20_000, await db.Jobs.CountAsync(Ct));
        Assert.Equal(0, await db.Jobs.CountAsync(j => j.DescriptionMd5 != null, Ct));
    }
}
