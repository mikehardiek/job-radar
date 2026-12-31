using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using JobRadar.Data.Entities;
using JobRadar.Data.Files;
using JobRadar.Ingest;
using JobRadar.Tests.Data;
using Microsoft.EntityFrameworkCore;

namespace JobRadar.Tests.Ingest;

/// <summary>A clock the test moves by hand.</summary>
internal sealed class ManualClock(DateTimeOffset now) : TimeProvider
{
    public DateTimeOffset Now { get; set; } = now;
    public override DateTimeOffset GetUtcNow() => Now;
}

/// <summary>One synthetic posting in a generated slice.</summary>
internal sealed record FixtureJob(
    string Id,
    string Title = "Senior Software Engineer",
    string Company = "Example Co",
    string Slug = "example",
    string? Location = "Remote - US",
    string? CountryIso = "US",
    string? Workplace = "remote",
    string? Description = null,
    string? Req = null,
    bool IsStale = false,
    string? PostedAt = null,
    double? SalaryMin = null,
    double? SalaryMax = null,
    string? SalaryCurrency = null,
    string? SalaryPeriod = null)
{
    /// <summary>A long description (over 800 characters and 50 words) whose words are unique to the job, so no two jobs group.</summary>
    public static string TextFor(string id, string extra = "")
        => $"About the role {id}. " + string.Join(' ', Enumerable.Range(0, 160).Select(i => $"w{id}x{i}")) + " " + extra;

    public IReadOnlyDictionary<string, object?> ToRow(string ats) => new Dictionary<string, object?>
    {
        ["ats_type"] = ats,
        ["ats_id"] = Id,
        ["url"] = ats switch
        {
            "lever" => $"https://jobs.lever.co/{Slug}/{Id}",
            "ashby" => $"https://jobs.ashbyhq.com/{Slug}/{Id}",
            "workday" => $"https://{Slug}.wd1.myworkdayjobs.com/Careers/job/City/Engineer_{Id}",
            _ => $"https://boards.greenhouse.io/{Slug}/jobs/{Id}",
        },
        ["company"] = Company,
        ["title"] = Title,
        ["location"] = Location,
        ["country_iso"] = CountryIso,
        ["workplace_type"] = Workplace,
        ["description"] = Description ?? TextFor(Id),
        ["requisition_id"] = Req,
        ["is_stale"] = IsStale,
        ["posted_at"] = PostedAt,
        ["salary_min"] = SalaryMin,
        ["salary_max"] = SalaryMax,
        ["salary_currency"] = SalaryCurrency,
        ["salary_period"] = SalaryPeriod,
        ["raw"] = "{}",
    };
}

/// <summary>
/// One snapshot as published: the slices per source, the tenant_status rows, and the manifest's stated row counts
/// (<see cref="StatedRows"/>, 100 per source by default, so the guard's drop rules never fire unless a test means them to).
/// </summary>
internal sealed class FixtureSnapshot
{
    public required DateTimeOffset GeneratedAt { get; init; }
    public Dictionary<string, List<FixtureJob>> Slices { get; init; } = [];
    public List<(string Ats, string Slug, string Name, string Status)> TenantStatus { get; init; } = [];
    public List<string> StaleSources { get; init; } = [];
    public Dictionary<string, long> StatedRows { get; init; } = [];
    public List<string> AddedColumns { get; init; } = [];
    public List<string> RemovedColumns { get; init; } = [];

    public FixtureSnapshot With(DateTimeOffset generatedAt, Action<FixtureSnapshot>? change = null)
    {
        var copy = new FixtureSnapshot
        {
            GeneratedAt = generatedAt,
            Slices = Slices.ToDictionary(kv => kv.Key, kv => kv.Value.ToList()),
            TenantStatus = [.. TenantStatus],
            StaleSources = [.. StaleSources],
            StatedRows = new Dictionary<string, long>(StatedRows),
            AddedColumns = [.. AddedColumns],
            RemovedColumns = [.. RemovedColumns],
        };
        change?.Invoke(copy);
        return copy;
    }
}

/// <summary>
/// A LocalDB database, a source folder served by <see cref="FolderStapplySource"/>, a temp-folder archive store and a
/// manual clock, for <see cref="IngestRun"/> end-to-end tests. Synthetic companies only.
/// </summary>
internal sealed class IngestWorld : IDisposable
{
    public const string SourceHost = "https://storage.example.test/jobs/v1/";

    private readonly SqlFixture _db = new();

    public IngestWorld(DateTimeOffset start)
    {
        Root = Directory.CreateTempSubdirectory("jr-run-").FullName;
        Directory.CreateDirectory(SourceDir);
        Clock = new ManualClock(start);
        Store = new FolderFileStore(ArchiveDir);
    }

    public string Root { get; }
    public string SourceDir => Path.Combine(Root, "src");
    public string ArchiveDir => Path.Combine(Root, "store");
    public ManualClock Clock { get; }
    public IFileStore Store { get; }
    public string ConnectionString => _db.ConnectionString;

    public IngestOptions Options => new()
    {
        DuckDbTempDirectory = Path.Combine(Root, "duckdb-tmp"),
        DuckDbThreads = 1,
        DuckDbMemoryLimit = "256MB",
        SourceFolder = SourceDir,
        ArchiveFolder = ArchiveDir,
    };

    public JobRadar.Data.JobRadarDbContext Db() => _db.NewContext();

    public static string FixtureProfileJson() => TestProfiles.FixtureJson();

    /// <summary>The test profile with one extra title removal rule.</summary>
    public static string ProfileWithRemoval(string category, string pattern)
    {
        var node = JsonNode.Parse(FixtureProfileJson())!;
        node["titles"]!["removals"]!.AsArray().Add(new JsonObject
        {
            ["category"] = category, ["pattern"] = pattern, ["rescueTokens"] = new JsonArray(),
        });
        return node.ToJsonString();
    }

    public async Task SeedProfileAsync(string? json = null, CancellationToken ct = default)
    {
        await using var db = Db();
        var row = await db.Profiles.FindAsync([1], ct);
        if (row is null) db.Profiles.Add(new ProfileRow { Id = 1, Json = json ?? FixtureProfileJson(), UpdatedAtUtc = DateTime.UtcNow });
        else row.Json = json ?? FixtureProfileJson();
        await db.SaveChangesAsync(ct);
    }

    /// <summary>
    /// A run; <paramref name="lookup"/>, <paramref name="screening"/> and <paramref name="recheck"/> null (the defaults)
    /// leave the Workday lookup, the role check and the recheck before each prefilter pass off.
    /// </summary>
    public IngestRun NewRun(IFileStore? store = null, Func<string, CancellationToken, Task>? hook = null, WorkdayLookupService? lookup = null,
        ScreeningStep? screening = null, RecheckStep? recheck = null)
        => new(new FolderStapplySource(SourceDir), Options, ConnectionString, store ?? Store, Clock, lookup, screening, recheck: recheck) { Hook = hook };

    /// <summary>
    /// A recheck step that counts its calls in <paramref name="calls"/> and adds a line to <paramref name="problems"/> when
    /// it runs without the run lock held, or while another connection holds locks on Jobs or Verdicts (a run transaction).
    /// </summary>
    public RecheckStep ProbingRecheck(List<string> calls, List<string> problems) => async (_, ct) =>
    {
        lock (calls) calls.Add("recheck");
        await using (var other = await RunLock.TryAcquireAsync(ConnectionString, ct))
            if (other is not null) problems.Add("the recheck ran without the run lock");
        await using var conn = new Microsoft.Data.SqlClient.SqlConnection(ConnectionString);
        await conn.OpenAsync(ct);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "SET LOCK_TIMEOUT 2000; SELECT COUNT(*) FROM Jobs; SELECT COUNT(*) FROM Verdicts;";
        try
        {
            await using var r = await cmd.ExecuteReaderAsync(ct);
            do { while (await r.ReadAsync(ct)) { } } while (await r.NextResultAsync(ct));
        }
        catch (Microsoft.Data.SqlClient.SqlException ex) when (ex.Number == 1222)
        {
            problems.Add("the recheck ran inside a run transaction");
        }
        return 0;
    };

    public Task<RunOutcome> RunAsync(string trigger = RunValues.TriggerOnDemand, IFileStore? store = null,
        Func<string, CancellationToken, Task>? hook = null, CancellationToken ct = default)
        => NewRun(store, hook).ExecuteAsync(new RunRequest(trigger), ct);

    /// <summary>Writes every slice, tenant_status and manifest.json of the snapshot into the source folder.</summary>
    public void Publish(FixtureSnapshot s)
    {
        foreach (var f in Directory.GetFiles(SourceDir)) File.Delete(f);
        var columns = ParquetFixture.Columns.Select(c => c.Name).Where(c => !s.RemovedColumns.Contains(c)).Concat(s.AddedColumns).ToList();
        var select = "SELECT " + string.Join(", ",
            ParquetFixture.Columns.Select(c => c.Name).Where(c => !s.RemovedColumns.Contains(c))
                .Concat(s.AddedColumns.Select(a => $"'x' AS {a}"))) + " FROM t";

        var byAts = new JsonObject();
        foreach (var (ats, jobs) in s.Slices)
        {
            WriteSlice(ats, jobs, select);
            byAts[ats] = SliceJson(ats, s.StatedRows.TryGetValue(ats, out var n) ? n : 100);
        }

        ParquetFixture.WriteTenantStatus(Path.Combine(SourceDir, "tenant_status.parquet"), s.TenantStatus);
        var stale = new JsonObject();
        foreach (var source in s.StaleSources) stale[source] = new JsonObject { ["reason"] = "scrape failed" };

        var manifest = new JsonObject
        {
            ["generated_at"] = s.GeneratedAt.ToString("yyyy-MM-dd'T'HH:mm:ss.ffffffzzz", CultureInfo.InvariantCulture),
            ["generator"] = "ats-scrapers/0.4.0",
            ["stale_sources"] = stale,
            ["stats"] = new JsonObject
            {
                ["schema_version"] = "2.0",
                ["schema_columns"] = new JsonArray([.. columns.Select(c => (JsonNode)JsonValue.Create(c)!)]),
            },
            ["by_ats"] = byAts,
            ["tenant_status"] = SliceJson("tenant_status", s.TenantStatus.Count),
        };
        File.WriteAllText(Path.Combine(SourceDir, "manifest.json"), manifest.ToJsonString());
    }

    /// <summary>Rewrites one slice without touching the manifest (a republish during the run).</summary>
    public void WriteSlice(string ats, IEnumerable<FixtureJob> jobs, string select = "SELECT * FROM t")
        => ParquetFixture.Write(Path.Combine(SourceDir, $"{ats}.parquet"), jobs.Select(j => j.ToRow(ats)), select);

    private JsonObject SliceJson(string name, long rows)
    {
        var path = Path.Combine(SourceDir, $"{name}.parquet");
        var bytes = File.ReadAllBytes(path);
        return new JsonObject
        {
            ["csv"] = $"{name}.csv",
            ["parquet"] = SourceHost + $"{name}.parquet",
            ["parquet_sha256"] = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant(),
            ["parquet_size_bytes"] = bytes.LongLength,
            ["rows"] = rows,
        };
    }

    /// <summary>Jobs, verdicts and descriptions, serialized, to prove a failed run changed nothing.</summary>
    public async Task<string> DumpAsync(CancellationToken ct = default)
    {
        await using var db = Db();
        var jobs = await db.Jobs.AsNoTracking().OrderBy(j => j.Id).ToListAsync(ct);
        var verdicts = await db.Verdicts.AsNoTracking().OrderBy(v => v.JobId).ToListAsync(ct);
        var descriptions = await db.JobDescriptions.AsNoTracking().OrderBy(d => d.JobId).ToListAsync(ct);
        var changes = await db.VerdictChanges.AsNoTracking().CountAsync(ct);
        var counts = await db.TenantCounts.AsNoTracking().CountAsync(ct);
        return JsonSerializer.Serialize(new { jobs, verdicts, descriptions, changes, counts });
    }

    public async Task<int> StagedRowsAsync(CancellationToken ct = default)
    {
        await using var db = Db();
        return await db.IngestStageJobs.CountAsync(ct) + await db.IngestStagePresence.CountAsync(ct)
               + await db.IngestStageDescriptions.CountAsync(ct);
    }

    public void Dispose()
    {
        _db.Dispose();
        try { Directory.Delete(Root, true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }
}

/// <summary>A file store whose writes always fail (stage C fault).</summary>
internal sealed class FailingStore : IFileStore
{
    public Task WriteAsync(string path, Stream content, CancellationToken ct) => throw new IOException("store unavailable");
    public Task<Stream> OpenWriteAsync(string path, CancellationToken ct) => throw new IOException("store unavailable");
    public Task<Stream> OpenReadAsync(string path, CancellationToken ct) => throw new IOException("store unavailable");
    public Task<IReadOnlyList<string>> ListAsync(string prefix, CancellationToken ct) => Task.FromResult<IReadOnlyList<string>>([]);
    public Task<bool> ExistsAsync(string path, CancellationToken ct) => Task.FromResult(false);
    public Task DeleteAsync(string path, CancellationToken ct) => Task.CompletedTask;
}
