using System.Net;
using System.Security.Cryptography;
using JobRadar.Core.Ingest;
using JobRadar.Ingest;

namespace JobRadar.Tests.Ingest;

public class StapplySourceTests
{
    internal const string ManifestJson = """
    {
      "generated_at": "2026-11-20T15:30:03.504124+00:00",
      "generator": "ats-scrapers/0.4.0",
      "stale_sources": { "ashby": { "reason": "scrape failed" } },
      "stats": { "schema_version": "2.0", "schema_columns": ["id", "title", "company"] },
      "by_ats": {
        "greenhouse": { "csv": "a.csv", "parquet": "https://storage.example.test/jobs/v1/greenhouse.parquet",
          "parquet_sha256": "aa11", "parquet_size_bytes": 1000, "rows": 12, "sha256": "x", "size_bytes": 5 },
        "ashby": { "csv": "b.csv", "parquet": "https://storage.example.test/jobs/v1/ashby.parquet",
          "parquet_sha256": "bb22", "parquet_size_bytes": 2000, "rows": 7, "sha256": "y", "size_bytes": 6 }
      },
      "tenant_status": { "csv": "t.csv", "parquet": "https://storage.example.test/jobs/v1/tenant_status.parquet",
        "parquet_sha256": "cc33", "parquet_size_bytes": 300, "rows": 40, "sha256": "z", "size_bytes": 7 }
    }
    """;

    [Fact]
    public void Parse_maps_manifest_structure()
    {
        var m = SnapshotManifest.Parse(ManifestJson);
        Assert.Equal(new DateTime(2026, 11, 20, 15, 30, 3),
            new DateTime(m.GeneratedAt.UtcDateTime.Ticks / TimeSpan.TicksPerSecond * TimeSpan.TicksPerSecond));
        Assert.Equal("2.0", m.SchemaVersion);
        Assert.Equal(["id", "title", "company"], m.SchemaColumns);
        Assert.Contains("ashby", m.StaleSources);
        Assert.Equal(2, m.Slices.Count);
        Assert.Equal(new SliceInfo("greenhouse", "https://storage.example.test/jobs/v1/greenhouse.parquet", "aa11", 1000, 12), m.Slices["greenhouse"]);
        Assert.Equal(300, m.TenantStatus.ParquetSizeBytes);
        Assert.Equal(40, m.TenantStatus.Rows);
    }

    [Fact]
    public void Parse_empty_stale_sources_and_missing_field()
    {
        var m = SnapshotManifest.Parse(ManifestJson.Replace("""{ "ashby": { "reason": "scrape failed" } }""", "{}"));
        Assert.Empty(m.StaleSources);
        Assert.Throws<FormatException>(() => SnapshotManifest.Parse("""{"generated_at":"2026-11-20T00:00:00Z"}"""));
    }

    [Fact]
    public void Integrity_flags_size_difference_and_missing_head()
    {
        var m = SnapshotManifest.Parse(ManifestJson);
        var g = m.Slices["greenhouse"].ParquetUrl;
        var a = m.Slices["ashby"].ParquetUrl;
        var heads = new Dictionary<string, SliceHead> { [g] = new("\"e1\"", 1001) };
        Assert.Equal(["greenhouse", "ashby"], IntegrityCheck.Compare(m, ["greenhouse", "ashby"], heads));

        heads[g] = new("\"e1\"", 1000);
        heads[a] = new("\"e2\"", 2000);
        Assert.Empty(IntegrityCheck.Compare(m, ["greenhouse", "ashby"], heads));
    }

    [Fact]
    public async Task FolderSource_round_trip()
    {
        var dir = Directory.CreateTempSubdirectory("jr-folder-").FullName;
        try
        {
            byte[] bytes = [1, 2, 3, 4];
            File.WriteAllText(Path.Combine(dir, "manifest.json"), ManifestJson);
            File.WriteAllBytes(Path.Combine(dir, "greenhouse.parquet"), bytes);
            var src = new FolderStapplySource(dir);
            var m = SnapshotManifest.Parse(await src.GetManifestJsonAsync(TestContext.Current.CancellationToken));
            var slice = m.Slices["greenhouse"];

            Assert.Equal(Path.Combine(dir, "greenhouse.parquet"), src.ParquetLocation(slice));
            var heads = await src.HeadAsync([slice.ParquetUrl, m.Slices["ashby"].ParquetUrl], TestContext.Current.CancellationToken);
            Assert.Single(heads);
            Assert.Equal(4, heads[slice.ParquetUrl].ContentLength);
            var expected = "\"" + Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant() + "\"";
            Assert.Equal(expected, heads[slice.ParquetUrl].ETag);
        }
        finally { Directory.Delete(dir, true); }
    }

    private sealed class FakeHandler : HttpMessageHandler
    {
        public List<HttpRequestMessage> Requests { get; } = [];
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Requests.Add(request);
            if (request.RequestUri!.AbsolutePath.EndsWith("missing.parquet"))
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
            var resp = new HttpResponseMessage(HttpStatusCode.OK);
            if (request.Method == HttpMethod.Head)
            {
                resp.Headers.ETag = new System.Net.Http.Headers.EntityTagHeaderValue("\"abc-3\"");
                resp.Content = new ByteArrayContent([]);
                resp.Content.Headers.ContentLength = 1234;
            }
            else resp.Content = new StringContent(ManifestJson);
            return Task.FromResult(resp);
        }
    }

    [Fact]
    public async Task HttpSource_sets_user_agent_and_parses_head()
    {
        var handler = new FakeHandler();
        var src = new HttpStapplySource(new HttpClient(handler), new IngestOptions { HttpRetries = 1 });

        var json = await src.GetManifestJsonAsync(TestContext.Current.CancellationToken);
        Assert.Contains("generated_at", json);
        var heads = await src.HeadAsync(
            ["https://storage.example.test/a.parquet", "https://storage.example.test/missing.parquet"], TestContext.Current.CancellationToken);

        Assert.Single(heads);
        Assert.Equal(new SliceHead("\"abc-3\"", 1234), heads["https://storage.example.test/a.parquet"]);
        var ua = handler.Requests[0].Headers.UserAgent.ToString();
        Assert.Matches("^JobRadar/[^ ]+$", ua);
    }

    [Fact]
    public async Task HttpSource_does_not_retry_a_head_that_returns_404()
    {
        var handler = new FakeHandler();
        var src = new HttpStapplySource(new HttpClient(handler), new IngestOptions { HttpRetries = 3 });

        var heads = await src.HeadAsync(["https://storage.example.test/missing.parquet"], TestContext.Current.CancellationToken);

        Assert.Empty(heads);
        Assert.Single(handler.Requests);
    }
}
