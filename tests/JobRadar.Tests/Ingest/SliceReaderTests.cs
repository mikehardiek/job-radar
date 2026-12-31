using JobRadar.Core.Ingest;
using JobRadar.Ingest;

namespace JobRadar.Tests.Ingest;

public sealed class SliceReaderTests : IDisposable
{
    private static readonly string[] Terms = ["engineer", "developer", "programmer", "architect", "technical staff"];
    private static readonly string LongDescription = new('d', 25_000);
    private static readonly string TruncatedRaw =
        ("""{"internal_job_id": 4000002, "metadata":[{"name":"Remote","value":true},{"name":"Notes","value":" """
         + new string('n', 6000))[..5000];

    private readonly string _dir = Directory.CreateTempSubdirectory("jr-slice-").FullName;
    private readonly SliceReader _reader;
    private CancellationToken Ct => TestContext.Current.CancellationToken;

    private static Dictionary<string, object?> R(params (string Key, object? Value)[] values)
        => values.ToDictionary(v => v.Key, v => v.Value);

    private static readonly Dictionary<string, object?>[] GreenhouseRows =
    [
        R(("ats_type", "greenhouse"), ("ats_id", "5000000001"), ("global_id", "greenhouse:5000000001"),
          ("url", "https://job-boards.greenhouse.io/acmewidgets/jobs/5000000001"), ("company", "Acme Widgets"),
          ("title", "Software Engineer"), ("location", "Denver, CO"), ("country_iso", "US"),
          ("posted_at", "2026-10-08T10:10:24-04:00"), ("source_updated_at", "2026-11-01T09:00:00-04:00"),
          ("fetched_at", "2026-11-20T03:00:00+00:00"), ("is_stale", false), ("requisition_id", "REQ-1"),
          ("raw", """{"internal_job_id": 4000001, "metadata":[{"name":"Remote","value":true}]}"""),
          ("description", "Build services.")),
        R(("ats_type", "greenhouse"), ("ats_id", "5000000002"), ("url", "https://careers.example.com/jobs?gh_jid=5000000002"),
          ("company", "Example Robotics"), ("title", "Senior Developer"), ("country_iso", ""),
          ("posted_at", "not a date"), ("locations", "[]"), ("raw", TruncatedRaw), ("description", LongDescription),
          ("is_stale", true)),
        R(("ats_type", "greenhouse"), ("ats_id", "5000000003"), ("url", "https://job-boards.greenhouse.io/acmewidgets/jobs/5000000003"),
          ("company", "Acme Widgets"), ("title", "Account Executive"), ("description", "Sell things.")),
        R(("ats_type", "greenhouse"), ("ats_id", "5000000004"), ("url", "https://careers.example.org/jobs?gh_jid=5000000004"),
          ("company", "Twin Boards Inc"), ("title", "Platform Engineer"), ("locations", "{\"label\": \"Remo")),
    ];

    private static readonly Dictionary<string, object?>[] AshbyRows =
    [
        R(("ats_type", "ashby"), ("ats_id", "00000000-0000-4000-8000-000000000001"),
          ("url", "https://jobs.ashbyhq.com/example%20co/00000000-0000-4000-8000-000000000001"),
          ("apply_url", "https://jobs.ashbyhq.com/example%20co/00000000-0000-4000-8000-000000000001/application"),
          ("company", "Example Co"), ("title", "Backend Engineer"), ("location", "Remote"), ("country_iso", " de "),
          ("locations", """[{"label":"Remote, United States","country_iso":"US"},{"label":"Berlin","country_iso":null}]"""),
          ("workplace_type", "hybrid"), ("is_remote", true), ("salary_min", 120000.0), ("salary_max", 300000.0),
          ("salary_currency", "USD"), ("salary_period", "YEAR"), ("salary_summary", "$120K – $300K • Offers Equity"),
          ("posted_at", "2026-11-18T12:00:00.123456+00:00"), ("description", "Remote-friendly team.")),
        R(("ats_type", "ashby"), ("ats_id", "00000000-0000-4000-8000-000000000002"),
          ("url", "https://jobs.ashbyhq.com/caf%E9/00000000-0000-4000-8000-000000000002"),
          ("company", "Example Cafe"), ("title", "Shift Lead")),
    ];

    public SliceReaderTests()
    {
        ParquetFixture.Write(Path.Combine(_dir, "greenhouse.parquet"), GreenhouseRows);
        ParquetFixture.Write(Path.Combine(_dir, "ashby.parquet"), AshbyRows);
        _reader = new SliceReader(new FolderStapplySource(_dir), new IngestOptions
        {
            DuckDbTempDirectory = Path.Combine(_dir, "tmp"),
            DuckDbThreads = 1,
            DuckDbMemoryLimit = "256MB",
        });
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, true); } catch (IOException) { }
    }

    private static SliceInfo Slice(string name, string ats) => new(ats, $"https://storage.example.test/jobs/v1/{name}.parquet", "", 0, 0);

    private async Task<List<StapplyRow>> Candidates(SliceInfo s, IReadOnlyDictionary<string, string>? map = null)
    {
        var list = new List<StapplyRow>();
        await foreach (var r in _reader.ReadCandidatesAsync(s, Terms, map ?? TenantDeriverTests.NameMap, Ct)) list.Add(r);
        return list;
    }

    [Fact]
    public async Task Candidates_are_title_filtered_and_mapped()
    {
        var rows = await Candidates(Slice("greenhouse", "greenhouse"));
        Assert.Equal(["5000000001", "5000000002", "5000000004"], rows.Select(r => r.AtsId).Order());

        var r1 = rows.Single(r => r.AtsId == "5000000001");
        Assert.Equal("greenhouse", r1.AtsType);
        Assert.Equal("acmewidgets", r1.Tenant);
        Assert.Equal("Acme Widgets", r1.Company);
        Assert.Equal("Denver, CO", r1.Location);
        Assert.Equal("US", r1.CountryIso);
        Assert.Equal(Workplace.Remote, r1.Workplace);
        Assert.Equal(new DateTimeOffset(2026, 10, 8, 10, 10, 24, TimeSpan.FromHours(-4)), r1.PostedAt);
        Assert.Equal(new DateTimeOffset(2026, 11, 1, 13, 0, 0, TimeSpan.Zero), r1.SourceUpdatedAt);
        Assert.Equal(new DateTimeOffset(2026, 11, 20, 3, 0, 0, TimeSpan.Zero), r1.FetchedAt);
        Assert.False(r1.IsStale);
        Assert.Equal("REQ-1", r1.RequisitionId);
        Assert.Equal("4000001", r1.InternalJobId);
        Assert.Null(r1.ApplyUrl);
        Assert.Equal("Build services.".Length, r1.DescriptionLength);
        Assert.Equal(Convert.ToHexString(System.Security.Cryptography.MD5.HashData("Build services."u8)).ToLowerInvariant(), r1.DescriptionMd5);

        Assert.Null(rows.Single(r => r.AtsId == "5000000004").Tenant); // ambiguous custom-domain name
    }

    [Fact]
    public async Task Odd_values_do_not_throw()
    {
        var rows = await Candidates(Slice("greenhouse", "greenhouse"));
        var odd = rows.Single(r => r.AtsId == "5000000002");
        Assert.Equal("examplecareers", odd.Tenant);         // custom domain resolved through the unique name
        Assert.Null(odd.PostedAt);                          // unparsable posted_at
        Assert.Null(odd.CountryIso);                        // '' is no code
        Assert.Empty(odd.LocationLabels);                   // empty locations
        Assert.Empty(odd.LocationCountries);
        Assert.Equal(Workplace.Unknown, odd.Workplace);     // truncated raw
        Assert.Equal("4000002", odd.InternalJobId);         // recovered from the truncated text
        Assert.Equal(25_000, odd.DescriptionLength);
        Assert.True(odd.IsStale);

        var badLocations = rows.Single(r => r.AtsId == "5000000004");
        Assert.Empty(badLocations.LocationCountries);       // truncated locations JSON
    }

    [Fact]
    public async Task Ashby_row_maps_locations_salary_and_workplace()
    {
        var r = Assert.Single(await Candidates(Slice("ashby", "ashby")));
        Assert.Equal("example co", r.Tenant);
        Assert.EndsWith("/application", r.ApplyUrl);
        Assert.Equal("DE", r.CountryIso);
        Assert.Equal(["Remote, United States", "Berlin"], r.LocationLabels);
        Assert.Equal(["US", null], r.LocationCountries);
        Assert.Equal(Workplace.Hybrid, r.Workplace);
        Assert.Equal(120000.0, r.SalaryMin);
        Assert.Equal(300000.0, r.SalaryMax);
        Assert.Equal("USD", r.SalaryCurrency);
        Assert.Equal("YEAR", r.SalaryPeriod);
        Assert.StartsWith("$120K", r.SalarySummary);
        Assert.Null(r.InternalJobId);
        Assert.True(new IngestFilter(Terms).Passes(r, out _)); // DE code, but a US location entry
    }

    [Fact]
    public async Task Missing_mapped_column_throws_schema_mismatch()
    {
        ParquetFixture.Write(Path.Combine(_dir, "missing.parquet"), GreenhouseRows, "SELECT * EXCLUDE (workplace_type) FROM t");
        var ex = await Assert.ThrowsAsync<SchemaMismatchException>(() => Candidates(Slice("missing", "greenhouse")));
        Assert.Equal("workplace_type", ex.Column);
    }

    [Fact]
    public async Task Retyped_mapped_column_throws_schema_mismatch()
    {
        ParquetFixture.Write(Path.Combine(_dir, "retyped.parquet"), GreenhouseRows,
            "SELECT * REPLACE (CAST(is_stale AS VARCHAR) AS is_stale) FROM t");
        var ex = await Assert.ThrowsAsync<SchemaMismatchException>(() => Candidates(Slice("retyped", "greenhouse")));
        Assert.Equal("is_stale", ex.Column);
    }

    [Fact]
    public async Task Extra_unmapped_column_is_fine()
    {
        ParquetFixture.Write(Path.Combine(_dir, "extra.parquet"), GreenhouseRows, "SELECT *, 'x' AS brand_new_column FROM t");
        Assert.Equal(3, (await Candidates(Slice("extra", "greenhouse"))).Count);
    }

    [Fact]
    public async Task Present_ids_semi_join_the_whole_slice()
    {
        var present = await _reader.PresentIdsAsync(Slice("greenhouse", "greenhouse"),
            ["5000000001", "5000000003", "5999999999"], Ct);
        Assert.Equal(["5000000001", "5000000003"], present.Order());
        Assert.Empty(await _reader.PresentIdsAsync(Slice("greenhouse", "greenhouse"), [], Ct));
    }

    [Fact]
    public async Task Tenant_totals_cover_the_whole_slice()
    {
        var totals = await _reader.TenantTotalsAsync(Slice("greenhouse", "greenhouse"), Ct);
        Assert.Equal(2, totals["acmewidgets"]); // includes the row the title filter drops
        Assert.Equal(1, totals["name:example robotics"]);
        Assert.Equal(1, totals["name:twin boards inc"]);
        Assert.Equal(3, totals.Count);
        Assert.Equal("examplecareers", TenantDeriver.ResolveSqlKey("name:example robotics", TenantDeriverTests.NameMap));
    }

    [Fact]
    public async Task Company_totals_group_by_lower_trimmed_company_and_normalize_to_company_keys()
    {
        ParquetFixture.Write(Path.Combine(_dir, "workable.parquet"),
        [
            R(("ats_type", "workable"), ("ats_id", "W1"), ("company", "Example Labs"), ("title", "Engineer")),
            R(("ats_type", "workable"), ("ats_id", "W2"), ("company", "  example labs "), ("title", "Sales")),
            R(("ats_type", "workable"), ("ats_id", "W3"), ("company", "Example Labs, Inc."), ("title", "Engineer")),
            R(("ats_type", "workable"), ("ats_id", "W4"), ("company", null), ("title", "Engineer")),
            R(("ats_type", "workable"), ("ats_id", "W5"), ("company", "Other Co"), ("title", "Engineer")),
        ]);
        var raw = await _reader.CompanyTotalsAsync(Slice("workable", "workable"), Ct);
        Assert.Equal(2, raw["example labs"]);
        Assert.Equal(1, raw["example labs, inc."]);
        Assert.Equal(3, raw.Count);

        var totals = TenantKeys.CompanyTotals(raw);
        Assert.Equal(3, totals["company:example labs"]);
        Assert.Equal(1, totals["company:other"]);
        Assert.Equal(2, totals.Count);
    }

    [Fact]
    public async Task Tenant_totals_survive_escapes_that_are_not_utf8()
    {
        var totals = await _reader.TenantTotalsAsync(Slice("ashby", "ashby"), Ct);
        Assert.Equal(1, totals["example co"]);
        Assert.Equal(1, totals["caf%e9"]);
    }

    [Fact]
    public async Task Uniqueness_counts_rows_and_distinct_ids()
    {
        Assert.Equal((4L, 4L), await _reader.UniquenessAsync(Slice("greenhouse", "greenhouse"), Ct));
        ParquetFixture.Write(Path.Combine(_dir, "dupes.parquet"), [.. GreenhouseRows, GreenhouseRows[0]]);
        Assert.Equal((5L, 4L), await _reader.UniquenessAsync(Slice("dupes", "greenhouse"), Ct));
    }

    [Fact]
    public async Task Descriptions_are_streamed_for_the_given_ids()
    {
        var got = new Dictionary<string, int>();
        await foreach (var (id, text) in _reader.ReadDescriptionsAsync(Slice("greenhouse", "greenhouse"),
                           ["5000000001", "5000000002", "5000000004"], Ct))
            got[id] = text.Length;
        Assert.Equal(3, got.Count);
        Assert.Equal("Build services.".Length, got["5000000001"]);
        Assert.Equal(25_000, got["5000000002"]);
        Assert.Equal(0, got["5000000004"]); // null description
    }

    [Fact]
    public async Task Tenant_status_is_normalized()
    {
        ParquetFixture.WriteTenantStatus(Path.Combine(_dir, "tenant_status.parquet"),
        [
            ("greenhouse", "examplecareers", "Example Robotics", "ok"),
            ("ashby", "Example%20Co", "Example Co", "ok"),
            ("workday", "https://examplecorp.wd5.myworkdayjobs.com/ExampleCareers", "Example Corp", "blocked"),
        ]);
        var rows = await _reader.ReadTenantStatusAsync(Slice("tenant_status", "tenant_status"), Ct);
        Assert.Equal(
        [
            new TenantStatusRow("greenhouse", "examplecareers", "Example Robotics", "ok"),
            new TenantStatusRow("ashby", "example co", "Example Co", "ok"),
            new TenantStatusRow("workday", "examplecorp.wd5.myworkdayjobs.com/examplecareers", "Example Corp", "blocked"),
        ], rows.OrderBy(r => r.Ats == "greenhouse" ? 0 : r.Ats == "ashby" ? 1 : 2));
        Assert.Equal("examplecareers", TenantDeriver.BuildGreenhouseNameMap(rows)["example robotics"]);
    }
}
